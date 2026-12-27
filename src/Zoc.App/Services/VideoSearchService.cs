using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Zoc.App.Services;

/// <summary>
/// Параллельный поиск клипа на YouTube и Rutube. Оба сервиса стартуют одновременно;
/// выбирается лучший чистый клип (не кавер/караоке/лирик-видео/реакция), а при близком
/// качестве — тот, что ответил быстрее. Общий бюджет — около двух секунд.
/// </summary>
public static class VideoSearchService
{
    private const int StrongScore = 650;
    private const int MinScore = 350;
    private static readonly TimeSpan TotalBudget = TimeSpan.FromMilliseconds(1900);
    private static readonly TimeSpan StrongGrace = TimeSpan.FromMilliseconds(180);

    public static async Task<VideoCandidate?> FindAsync(
        string artist,
        string title,
        int durationSeconds,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var searchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        searchCts.CancelAfter(TotalBudget);
        var searchToken = searchCts.Token;

        // YouTube и Rutube ищут одновременно, не дожидаясь друг друга.
        var youtubeTask = YouTubeVideoService.FindAsync(artist, title, durationSeconds, searchToken);
        var rutubeTask = RutubeVideoService.FindAsync(artist, title, durationSeconds, searchToken);
        var pending = new List<Task<VideoCandidate?>> { youtubeTask, rutubeTask };
        var startTicks = Stopwatch.GetTimestamp();
        var strongTicks = 0L;
        VideoCandidate? best = null;
        VideoCandidate? firstStrong = null;
        try
        {
            while (pending.Count > 0)
            {
                TimeSpan wait;
                if (firstStrong is not null)
                {
                    // Уже есть отличный клип — даём второму источнику совсем немного,
                    // чтобы он успел предложить вариант получше, и запускаем видео.
                    wait = StrongGrace - ElapsedSince(strongTicks);
                }
                else
                {
                    wait = TotalBudget - ElapsedSince(startTicks);
                }

                if (wait <= TimeSpan.Zero)
                {
                    break;
                }

                var delay = Task.Delay(wait, cancellationToken);
                var done = await Task
                    .WhenAny(WithTimeout(pending, delay))
                    .ConfigureAwait(false);
                if (ReferenceEquals(done, delay))
                {
                    break;
                }

                var typed = (Task<VideoCandidate?>)done;
                pending.Remove(typed);
                var candidate = await ReadAsync(typed).ConfigureAwait(false);
                if (candidate is null || !IsAcceptable(candidate, title, durationSeconds))
                {
                    continue;
                }

                if (best is null || Better(candidate, best))
                {
                    best = candidate;
                }

                if (firstStrong is null && IsHighQuality(candidate, title, durationSeconds))
                {
                    firstStrong = candidate;
                    strongTicks = Stopwatch.GetTimestamp();
                }
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            searchCts.Cancel();
            Observe(youtubeTask);
            Observe(rutubeTask);
        }

        return !cancellationToken.IsCancellationRequested
               && best is not null
               && IsAcceptable(best, title, durationSeconds)
            ? best
            : null;
    }

    public static void Invalidate(
        string artist,
        string title,
        VideoSource source,
        string videoId)
    {
        if (source == VideoSource.Rutube)
        {
            RutubeVideoService.Invalidate(artist, title, videoId);
            return;
        }

        YouTubeVideoService.Invalidate(artist, title, videoId);
    }

    private static TimeSpan ElapsedSince(long startTicks) =>
        Stopwatch.GetElapsedTime(startTicks);

    private static bool IsHighQuality(VideoCandidate candidate, string trackTitle, int durationSeconds) =>
        candidate.Score >= StrongScore
        && IsAcceptable(candidate, trackTitle, durationSeconds);

    /// <summary>
    /// Пропускаем только клипы: отсекаем каверы, караоке, лирик-видео, реакции, чужие
    /// длительности и автогенерируемые аудиоканалы «- Topic» (там обложка, а не клип).
    /// </summary>
    private static bool IsAcceptable(VideoCandidate candidate, string trackTitle, int durationSeconds)
    {
        if (candidate.Score < MinScore)
        {
            return false;
        }

        if (VideoMatching.IsJunkTitle(candidate.Title)
            || !VideoMatching.IsCleanClipTitleFor(candidate.Title, trackTitle))
        {
            return false;
        }

        var channel = VideoMatching.Normalize(candidate.Channel);
        if (channel.EndsWith("topic", StringComparison.Ordinal))
        {
            return false;
        }

        if (durationSeconds > 0
            && candidate.DurationSeconds > 0
            && Math.Abs(durationSeconds - candidate.DurationSeconds) > 90)
        {
            return false;
        }

        return true;
    }

    private static bool Better(VideoCandidate candidate, VideoCandidate current)
    {
        if (candidate.Score != current.Score)
        {
            return candidate.Score > current.Score;
        }

        if (candidate.Official != current.Official)
        {
            return candidate.Official;
        }

        return candidate.Source == VideoSource.YouTube && current.Source != VideoSource.YouTube;
    }

    private static IEnumerable<Task> WithTimeout(
        IReadOnlyList<Task<VideoCandidate?>> pending,
        Task timeout)
    {
        foreach (var task in pending)
        {
            yield return task;
        }

        yield return timeout;
    }

    private static async Task<VideoCandidate?> ReadAsync(Task<VideoCandidate?> task)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void Observe(Task task)
    {
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
