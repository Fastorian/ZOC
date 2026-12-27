using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using SharpCompress.Archives;
using Zoc.App.Native;
using Zoc.Core;

namespace Zoc.App.Services;

/// <summary>Executes the slices of the live converter wheel.</summary>
public sealed class ConverterOperationRunner
{
    private readonly AppSettings _settings;
    private readonly ConverterToolLocator _tools;
    private readonly Journal _journal;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly Dictionary<string, TimeSpan?> _durationCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex DurationRegex = new(
        @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)",
        RegexOptions.Compiled);
    private string? _lastOutput;
    private CancellationToken _token = CancellationToken.None;

    public ConverterOperationRunner(
        AppSettings settings,
        ConverterToolLocator tools,
        Journal journal)
    {
        _settings = settings;
        _tools = tools;
        _journal = journal;
    }

    public async Task RunAsync(string id, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        if (!_runGate.Wait(0))
        {
            _journal.Muted("Конвертер: уже выполняется другая операция.");
            return;
        }

        OperationManager.OperationScope? scope = null;
        var success = false;
        var showProgress = !id.StartsWith("file.", StringComparison.Ordinal)
                           && !OperationManager.Current.IsBusy;
        try
        {
            scope = OperationManager.Current.Begin("Конвертер");
            if (showProgress)
            {
                try
                {
                    ConverterProgressWindow.TryShow();
                }
                catch (Exception ex)
                {
                    _journal.Warn("Окно прогресса: " + ex.Message);
                }
            }

            _token = OperationManager.Current.Token;

            // Let the wheel window disappear before any modal dialog appears.
            await Task.Yield();
            _lastOutput = null;

            if (id.StartsWith("preset.", StringComparison.Ordinal))
            {
                await RunPresetAsync(id, paths);
            }
            else if (id.StartsWith("file.", StringComparison.Ordinal))
            {
                await RunActionAsync(id, paths);
            }
            else if (id.StartsWith("image.", StringComparison.Ordinal))
            {
                await RunImageAsync(id, paths);
            }
            else if (id.StartsWith("video.", StringComparison.Ordinal)
                     || id.StartsWith("audio.", StringComparison.Ordinal))
            {
                await RunMediaAsync(id, paths);
            }
            else if (id.StartsWith("archive.", StringComparison.Ordinal))
            {
                await RunArchiveAsync(id, paths);
            }
            else if (id.StartsWith("subs.", StringComparison.Ordinal))
            {
                await RunSubtitlesAsync(id, paths);
            }
            else if (id is "pdf.merge" or "pdf.split" or "pdf.rotate" or "pdf.optimize")
            {
                await RunPdfToolAsync(id, paths);
            }
            else if (id.StartsWith("pdf.", StringComparison.Ordinal)
                     || id.StartsWith("doc.", StringComparison.Ordinal)
                     || id.StartsWith("slides.", StringComparison.Ordinal)
                     || id.StartsWith("sheet.", StringComparison.Ordinal))
            {
                await RunOfficeAsync(id, paths);
            }
            else
            {
                throw new NotSupportedException("Действие пока не поддерживается: " + id);
            }

            if (_token.IsCancellationRequested)
            {
                throw new OperationCanceledException(_token);
            }

            success = true;
            _journal.Ok("Конвертер: готово: " + id);

            // If the user asked to reveal the result, do it now and then wait for
            // Explorer to release the file (it reads the thumbnail/properties).
            if (_settings.Converter.RevealResult && _lastOutput is not null)
            {
                Reveal(_lastOutput);
            }

            // Explorer (Runtime Broker) may briefly keep the fresh result open to
            // read its thumbnail/properties. Wait until it lets go, otherwise the
            // user immediately sees "file is used by Runtime Broker" when deleting.
            // File actions (copy/move/...) are not converter outputs; leave them alone.
            if (_lastOutput is not null
                && !id.StartsWith("file.", StringComparison.Ordinal))
            {
                await ReleaseFileAsync(_lastOutput);
            }
        }
        catch (OperationCanceledException)
        {
            _journal.Muted("Конвертер: действие отменено: " + id);
        }
        catch (Exception ex)
        {
            ConverterProgressWindow.CloseCurrent();
            _journal.Error("Конвертер: " + id + " — " + ex.Message);
            ZocMessageBox.Show(
                "Не удалось выполнить действие:\n" + ex.Message,
                "Конвертер",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        finally
        {
            try
            {
                scope?.Complete(success);
            }
            finally
            {
                try
                {
                    ConverterProgressWindow.CloseCurrent();
                }
                finally
                {
                    _token = CancellationToken.None;
                    _runGate.Release();
                }
            }
        }
    }

    private async Task ReleaseFileAsync(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            OperationManager.Current.Report(100, "Освобождаю файл…");

            // Wait until Explorer has finished reading the fresh file. The output
            // is moved into place only when it is complete, so Explorer sees a
            // finished file; if Runtime Broker still keeps it open, the fallback
            // below restarts that process.
            var stopwatch = Stopwatch.StartNew();
            var freeSince = TimeSpan.Zero;
            while (stopwatch.Elapsed < TimeSpan.FromSeconds(8))
            {
                if (_token.IsCancellationRequested)
                {
                    return;
                }

                var free = CanDelete(path);
                var now = stopwatch.Elapsed;
                if (free)
                {
                    if (freeSince == TimeSpan.Zero)
                    {
                        freeSince = now;
                    }

                    if (now - freeSince >= TimeSpan.FromMilliseconds(500))
                    {
                        return;
                    }
                }
                else
                {
                    freeSince = TimeSpan.Zero;
                }

                await Task.Delay(100).ConfigureAwait(false);
            }

            if (!_token.IsCancellationRequested && ReleaseRuntimeBrokerIfHolding(path))
            {
                // The broker is restarted on demand; give it a moment to let go.
                await Task.Delay(600).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Best effort: never fail a finished conversion because of a lock.
        }
    }

    private bool ReleaseRuntimeBrokerIfHolding(string path)
    {
        try
        {
            var sessionKey = new StringBuilder(256);
            var start = RmStartSession(out var session, 0, sessionKey);
            if (start != 0)
            {
                return false;
            }

            try
            {
                if (RmRegisterResources(
                        session,
                        1,
                        new[] { path },
                        0,
                        null,
                        0,
                        null) != 0)
                {
                    return false;
                }

                uint needed = 0;
                uint count = 0;
                var result = RmGetList(session, out needed, ref count, null, out _);
                if (needed == 0 || (result != 0 && result != ErrorMoreData))
                {
                    return false;
                }

                var processes = new RmProcessInfo[needed];
                count = needed;
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    result = RmGetList(session, out needed, ref count, processes, out _);
                    if (result != ErrorMoreData)
                    {
                        break;
                    }

                    processes = new RmProcessInfo[needed];
                    count = needed;
                }

                if (result != 0)
                {
                    return false;
                }

                var killed = false;
                using var currentProcess = Process.GetCurrentProcess();
                var sessionId = currentProcess.SessionId;
                var runtimeBrokerPath = Path.Combine(
                    Environment.SystemDirectory,
                    "RuntimeBroker.exe");
                for (var index = 0; index < count; index++)
                {
                    var processId = processes[index].Process.ProcessId;
                    if (processId <= 0)
                    {
                        continue;
                    }

                    try
                    {
                        using var process = Process.GetProcessById(processId);
                        if (process.SessionId != sessionId)
                        {
                            continue;
                        }

                        var startTime = processes[index].Process.ProcessStartTime;
                        var expectedStart = ((long)(uint)startTime.dwHighDateTime << 32)
                                            | (uint)startTime.dwLowDateTime;
                        var actualStart = process.StartTime.ToUniversalTime().ToFileTime();
                        if (Math.Abs(actualStart - expectedStart) > TimeSpan.TicksPerSecond * 2)
                        {
                            continue;
                        }

                        if (!string.Equals(
                                process.ProcessName,
                                "RuntimeBroker",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var executable = process.MainModule?.FileName;
                        if (string.IsNullOrWhiteSpace(executable)
                            || !string.Equals(
                                executable,
                                runtimeBrokerPath,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        _journal.Warn(
                            $"Конвертер: Runtime Broker (PID {processId}) удерживал файл, перезапускаю его.");
                        process.Kill();
                        killed = true;
                    }
                    catch (Exception)
                    {
                        // Protected, already exited or not accessible.
                    }
                }

                return killed;
            }
            finally
            {
                RmEndSession(session);
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    private const int ErrorMoreData = 234;

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int ProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string AppName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string ServiceName;

        public int ApplicationType;
        public uint AppStatus;
        public uint SessionId;

        [MarshalAs(UnmanagedType.Bool)]
        public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(
        out uint sessionHandle,
        int sessionFlags,
        StringBuilder sessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint sessionHandle,
        uint fileCount,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] fileNames,
        uint applicationCount,
        RmUniqueProcess[]? applications,
        uint serviceCount,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[]? serviceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(
        uint sessionHandle,
        out uint needed,
        ref uint count,
        [In, Out] RmProcessInfo[]? processes,
        out uint rebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint sessionHandle);


    // ------------------------------------------------------------------ actions

    private async Task RunActionAsync(string id, IReadOnlyList<string> paths)
    {
        switch (id)
        {
            case "file.copy":
            case "file.move":
            {
                var target = PickFolder();
                if (string.IsNullOrWhiteSpace(target))
                {
                    throw new OperationCanceledException();
                }

                await Task.Run(() =>
                {
                    foreach (var path in paths)
                    {
                        _token.ThrowIfCancellationRequested();
                        var destination = UniquePath(target, NameOf(path), IsDirectorySafe(path));
                        if (Directory.Exists(path) && IsInside(destination, path))
                        {
                            throw new InvalidOperationException(
                                "Папку нельзя переместить внутрь самой себя.");
                        }

                        if (id == "file.copy")
                        {
                            if (Directory.Exists(path))
                            {
                                CopyDirectory(path, destination);
                            }
                            else
                            {
                                File.Copy(path, destination, overwrite: false);
                            }
                        }
                        else
                        {
                            if (Directory.Exists(path))
                            {
                                Directory.Move(path, destination);
                            }
                            else
                            {
                                File.Move(path, destination);
                            }
                        }

                        _lastOutput ??= destination;
                    }
                }, _token);
                break;
            }

            case "file.copyPath":
                Clipboard.SetText(string.Join("\r\n", paths));
                _journal.Ok("Пути скопированы в буфер обмена.");
                break;

            case "file.terminal":
            {
                var directory = Directory.Exists(paths[0])
                    ? paths[0]
                    : Path.GetDirectoryName(paths[0]) ?? Environment.CurrentDirectory;
                OpenTerminal(directory);
                break;
            }

            case "file.openFolder":
                // Для ярлыка показываем его цель, для обычного файла или папки —
                // сам элемент. Если в выделении несколько объектов, берём первый
                // существующий.
                foreach (var path in paths)
                {
                    if (TryResolveShortcut(path, out var shortcutTarget)
                        && (File.Exists(shortcutTarget) || Directory.Exists(shortcutTarget)))
                    {
                        Reveal(shortcutTarget);
                        break;
                    }

                    if (File.Exists(path) || Directory.Exists(path))
                    {
                        Reveal(path);
                        break;
                    }
                }
                break;

            case "file.properties":
            {
                var info = new Win32.SHELLEXECUTEINFO
                {
                    cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.SHELLEXECUTEINFO>(),
                    fMask = Win32.SEE_MASK_INVOKEIDLIST,
                    lpVerb = "properties",
                    lpFile = paths[0],
                    nShow = Win32.SW_SHOW,
                };
                if (!Win32.ShellExecuteEx(ref info))
                {
                    throw new InvalidOperationException(
                        "Windows не смог открыть свойства файла (код "
                        + System.Runtime.InteropServices.Marshal.GetLastWin32Error() + ").");
                }
                break;
            }

            default:
                throw new NotSupportedException("Действие пока не поддерживается: " + id);
        }
    }

    // ------------------------------------------------------------------ images

    private async Task RunImageAsync(string id, IReadOnlyList<string> paths)
    {
        if (id == "image.merge.pdf")
        {
            await MergeImagesToPdfAsync(paths);
            return;
        }

        if (id == "image.ocr")
        {
            await OcrImagesAsync(paths);
            return;
        }

        if (id == "image.strip")
        {
            await StripMetadataAsync(paths);
            return;
        }

        int? compression = null;
        if (id == "image.compress")
        {
            var blocked = paths
                .Where(path =>
                {
                    var format = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
                    return format is "bmp" or "gif" or "tif" or "tiff" or "svg";
                })
                .Select(Path.GetFileName)
                .ToList();
            if (blocked.Count > 0)
            {
                throw new InvalidOperationException(
                    "Сжать можно JPEG, PNG, WebP и AVIF. Неподдерживаемые файлы: "
                    + string.Join(", ", blocked));
            }

            compression = ConverterCompressDialog.Ask(
                "Сжатие изображения",
                "Выберите степень сжатия изображения.",
                100 - _settings.Converter.CompressQuality);
            if (compression is null)
            {
                throw new OperationCanceledException();
            }
        }

        var compressQuality = compression is { } strength
            ? Math.Clamp((int)Math.Round(100 - strength * 0.6), 10, 100)
            : _settings.Converter.CompressQuality;
        var processed = 0;

        var targetFormat = id.StartsWith("image.to.", StringComparison.Ordinal)
            ? id[9..]
            : string.Empty;

        if (targetFormat == "pdf")
        {
            await MergeImagesToPdfAsync(paths);
            return;
        }

        if (targetFormat is "mp4" or "webm")
        {
            var ffmpeg = await EnsureToolAsync(ConverterTool.Ffmpeg, "FFmpeg");
            var index = 0;
            foreach (var path in paths)
            {
                var output = UniqueOutput(path, targetFormat);
                var args = new List<string>
                {
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-loop", "1", "-i", path, "-t", "3",
                    "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
                };
                if (targetFormat == "webm")
                {
                    args.AddRange(
                    [
                        "-c:v", "libvpx-vp9", "-crf", "32", "-b:v", "0",
                        "-deadline", "realtime", "-cpu-used", "8", "-row-mt", "1",
                        "-pix_fmt", "yuv420p",
                    ]);
                }
                else
                {
                    args.AddRange(["-c:v", "libx264", "-pix_fmt", "yuv420p", "-r", "30", "-movflags", "+faststart"]);
                }

                try
                {
                    await RunFfmpegToOutputAsync(
                        ffmpeg,
                        args,
                        output,
                        targetFormat,
                        percent => ReportFileProgress(path, targetFormat, index, paths.Count, percent),
                        TimeSpan.FromSeconds(3),
                        _token);
                }
                catch (Exception)
                {
                    TryDelete(output);
                    throw;
                }

                _lastOutput = output;
                index++;
            }

            return;
        }

        if (targetFormat is "webp" or "avif")
        {
            var ffmpeg = await EnsureToolAsync(ConverterTool.Ffmpeg, "FFmpeg");
            foreach (var path in paths)
            {
                var output = UniqueOutput(path, targetFormat);
                var quality = Math.Clamp(_settings.Converter.JpegQuality, 1, 100);
                var args = targetFormat == "webp"
                    ? new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-i", path, "-frames:v", "1", "-c:v", "libwebp", "-quality", quality.ToString(), output }
                    : new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-i", path, "-frames:v", "1", "-c:v", "libaom-av1", "-crf", "30", "-still-picture", "1", output };
                try
                {
                    await RunProcessAsync(ffmpeg, args, _token);
                    EnsureProduced(output);
                }
                catch (Exception)
                {
                    TryDelete(output);
                    throw;
                }

                _lastOutput = output;
                processed++;
                OperationManager.Current.Report(
                    processed * 100.0 / paths.Count,
                    Path.GetFileName(output));
            }

            return;
        }

        var unsupported = new List<string>();
        foreach (var path in paths)
        {
            var format = targetFormat;
            if (string.IsNullOrEmpty(format))
            {
                format = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            }

            if (!IsWpfImagePath(path) || !IsWpfImageFormat(format)
                || (id == "image.compress" && format == "png"))
            {
                unsupported.Add(path);
            }
        }

        if (unsupported.Count > 0)
        {
            var ffmpeg = await EnsureToolAsync(ConverterTool.Ffmpeg, "FFmpeg");
            foreach (var path in unsupported)
            {
                if (id == "image.removebg")
                {
                    var tempPng = Path.Combine(
                        Path.GetTempPath(),
                        "zoc-removebg-" + Guid.NewGuid().ToString("N") + ".png");
                    var bgOutput = UniqueOutput(path, "png");
                    try
                    {
                        await RunProcessAsync(
                            ffmpeg,
                            new List<string>
                            {
                                "-y", "-hide_banner", "-loglevel", "error",
                                "-i", path, "-frames:v", "1", tempPng,
                            },
                            _token);
                        var source = LoadImage(tempPng);
                        SaveImage(
                            RemoveBackground(source),
                            bgOutput,
                            "png",
                            _settings.Converter.JpegQuality);
                        EnsureProduced(bgOutput);
                    }
                    catch (Exception)
                    {
                        TryDelete(bgOutput);
                        throw;
                    }
                    finally
                    {
                        TryDelete(tempPng);
                    }

                    _lastOutput = bgOutput;
                    processed++;
                    OperationManager.Current.Report(
                        processed * 100.0 / paths.Count,
                        Path.GetFileName(bgOutput));
                    continue;
                }

                var format = targetFormat;
                if (string.IsNullOrEmpty(format))
                {
                    format = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
                }

                if (string.IsNullOrEmpty(targetFormat)
                    && format is "heic" or "heif"
                    or "dng" or "cr2" or "cr3" or "nef" or "arw" or "raf" or "orf" or "rw2")
                {
                    format = "jpg";
                }

                if (format is "jpe" or "jfif")
                {
                    format = "jpg";
                }

                if (id == "image.removebg")
                {
                    format = "png";
                }

                var output = UniqueOutput(path, format);
                var quality = id == "image.compress"
                    ? compressQuality
                    : _settings.Converter.JpegQuality;
                var args = BuildImageFfmpegArguments(
                    id, path, output, format, quality, compression ?? 50);
                try
                {
                    await RunProcessAsync(ffmpeg, args, _token);
                    if (id == "image.compress")
                    {
                        EnsureSmaller(path, output);
                    }
                    else
                    {
                        EnsureProduced(output);
                    }
                }
                catch (Exception)
                {
                    TryDelete(output);
                    throw;
                }

                _lastOutput = output;
                processed++;
                OperationManager.Current.Report(
                    processed * 100.0 / paths.Count,
                    Path.GetFileName(output));
            }
        }

        var wpfPaths = paths.Where(path => !unsupported.Contains(path)).ToList();
        if (wpfPaths.Count == 0)
        {
            return;
        }

        await Task.Run(() =>
        {
            for (var index = 0; index < wpfPaths.Count; index++)
            {
                _token.ThrowIfCancellationRequested();
                var path = wpfPaths[index];
                var source = LoadImage(path);
                var format = targetFormat;
                var transform = id switch
                {
                    "image.half" => Scale(source, 0.5),
                    "image.max1920" => MaxSide(source, 1920),
                    "image.rotate.right" => Rotate(source, 90),
                    "image.rotate.left" => Rotate(source, -90),
                    "image.flip" => Flip(source),
                    "image.square" => Square(source),
                    "image.grayscale" => Grayscale(source),
                    "image.removebg" => RemoveBackground(source),
                    _ => source,
                };

                if (string.IsNullOrEmpty(format))
                {
                    format = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
                }

                if (format is "jpeg" or "jpe")
                {
                    format = "jpg";
                }

                if (id == "image.removebg")
                {
                    format = "png";
                }

                var quality = id switch
                {
                    "image.compress" => compressQuality,
                    "image.to.jpg" or "image.to.jpeg" => _settings.Converter.JpegQuality,
                    _ => _settings.Converter.JpegQuality,
                };
                var output = UniqueOutput(path, format);
                SaveImage(transform, output, format, quality);
                if (id == "image.compress")
                {
                    if (format is "jpg" or "jpeg")
                    {
                        var retryQuality = quality;
                        while (new FileInfo(output).Length >= new FileInfo(path).Length
                               && retryQuality > 25)
                        {
                            retryQuality = Math.Max(25, retryQuality - 15);
                            SaveImage(transform, output, format, retryQuality);
                        }
                    }

                    EnsureSmaller(path, output);
                }

                _lastOutput = output;
                processed++;
                OperationManager.Current.Report(
                    processed * 100.0 / paths.Count,
                    Path.GetFileName(path));
            }
        }, _token);
    }

    private static bool IsWpfImagePath(string path) =>
        IsWpfImageFormat(Path.GetExtension(path).TrimStart('.').ToLowerInvariant());

    private static bool IsWpfImageFormat(string format) =>
        format is "jpg" or "jpeg" or "png" or "bmp" or "gif" or "tif" or "tiff";

    private static List<string> BuildImageFfmpegArguments(
        string id,
        string input,
        string output,
        string format,
        int qualityValue,
        int compression = 50)
    {
        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-i", input, "-map_metadata", "-1" };
        string? filter = id switch
        {
            "image.half" => "scale=iw/2:-1",
            "image.max1920" => "scale='min(1920,iw)':'min(1920,ih)':force_original_aspect_ratio=decrease",
            "image.rotate.right" => "transpose=1",
            "image.rotate.left" => "transpose=2",
            "image.flip" => "hflip",
            "image.square" => "crop='min(iw,ih)':'min(iw,ih)'",
            "image.grayscale" => "hue=s=0",
            _ => null,
        };
        if (id == "image.compress" && format == "png")
        {
            var colors = Math.Clamp(256 - compression * 2, 32, 256);
            filter = $"split[a][b];[a]palettegen=max_colors={colors}:reserve_transparent=1[p];[b][p]paletteuse=dither=none";
        }
        if (filter is not null)
        {
            args.AddRange(["-vf", filter]);
        }

        var quality = Math.Clamp(qualityValue, 1, 100);
        switch (format)
        {
            case "webp":
                args.AddRange(["-frames:v", "1", "-c:v", "libwebp", "-quality", quality.ToString()]);
                break;
            case "avif":
                var avifCrf = Math.Clamp(18 + (int)Math.Round(compression * 0.25), 18, 45);
                args.AddRange(["-frames:v", "1", "-c:v", "libaom-av1", "-crf", avifCrf.ToString(), "-still-picture", "1"]);
                break;
            case "jpg":
            case "jpeg":
                args.AddRange(["-frames:v", "1", "-q:v", JpegScale(quality).ToString()]);
                break;
            case "png":
                args.AddRange(["-frames:v", "1", "-c:v", "png"]);
                break;
            case "ico":
                args.AddRange(
                [
                    "-vf", "scale='min(256,iw)':'min(256,ih)':force_original_aspect_ratio=decrease",
                    "-frames:v", "1",
                ]);
                break;
            default:
                args.AddRange(["-frames:v", "1"]);
                break;
        }

        args.Add(output);
        return args;
    }

    private static int JpegScale(int quality) => quality switch
    {
        >= 95 => 2,
        >= 90 => 3,
        >= 85 => 4,
        >= 80 => 5,
        >= 75 => 6,
        >= 70 => 7,
        >= 65 => 8,
        >= 60 => 9,
        >= 55 => 10,
        >= 50 => 12,
        >= 45 => 14,
        >= 40 => 16,
        >= 35 => 18,
        >= 30 => 20,
        _ => 23,
    };

    private static BitmapSource LoadImage(string path)
    {
        using var stream = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(
            stream,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        return ApplyOrientation(decoder.Frames[0]);
    }

    private static BitmapSource ApplyOrientation(BitmapFrame frame)
    {
        var orientation = 1;
        try
        {
            if (frame.Metadata is BitmapMetadata metadata
                && metadata.ContainsQuery("/app1/ifd/{ushort=274}"))
            {
                orientation = Convert.ToInt32(
                    metadata.GetQuery("/app1/ifd/{ushort=274}") ?? 1,
                    CultureInfo.InvariantCulture);
            }
        }
        catch (Exception)
        {
            orientation = 1;
        }

        return orientation switch
        {
            3 => new TransformedBitmap(frame, new RotateTransform(180)),
            6 => new TransformedBitmap(frame, new RotateTransform(90)),
            8 => new TransformedBitmap(frame, new RotateTransform(270)),
            _ => frame,
        };
    }

    /// <summary>Composites transparency on white before encoders that drop alpha.</summary>
    private static BitmapSource FlattenToWhite(BitmapSource source)
    {
        var width = source.PixelWidth;
        var height = source.PixelHeight;
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = width * 4;
        var pixels = new byte[stride * height];
        converted.CopyPixels(pixels, stride, 0);
        var rgb = new byte[width * height * 3];
        for (int index = 0, target = 0; index < pixels.Length; index += 4, target += 3)
        {
            var alpha = pixels[index + 3];
            var inverse = 255 - alpha;
            rgb[target] = (byte)((pixels[index + 2] * alpha + 255 * inverse) / 255);
            rgb[target + 1] = (byte)((pixels[index + 1] * alpha + 255 * inverse) / 255);
            rgb[target + 2] = (byte)((pixels[index] * alpha + 255 * inverse) / 255);
        }

        var result = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgr24,
            null,
            rgb,
            width * 3);
        result.Freeze();
        return result;
    }

    private static BitmapSource Rotate(BitmapSource source, double angle) =>
        new TransformedBitmap(source, new RotateTransform(angle));

    private static BitmapSource Flip(BitmapSource source) =>
        new TransformedBitmap(source, new ScaleTransform(-1, 1));

    private static BitmapSource Scale(BitmapSource source, double scale) =>
        new TransformedBitmap(source, new ScaleTransform(scale, scale));

    private static BitmapSource MaxSide(BitmapSource source, int maxSide)
    {
        var largest = Math.Max(source.PixelWidth, source.PixelHeight);
        if (largest <= maxSide)
        {
            return source;
        }

        var scale = maxSide / (double)largest;
        return new TransformedBitmap(source, new ScaleTransform(scale, scale));
    }

    private static BitmapSource Square(BitmapSource source)
    {
        var side = Math.Min(source.PixelWidth, source.PixelHeight);
        return new CroppedBitmap(
            source,
            new Int32Rect(
                (source.PixelWidth - side) / 2,
                (source.PixelHeight - side) / 2,
                side,
                side));
    }

    private static BitmapSource Grayscale(BitmapSource source) =>
        new FormatConvertedBitmap(source, PixelFormats.Gray8, null, 0);

    /// <summary>
    /// Удаляет фон любого цвета, связанный с краями изображения, и сохраняет
    /// прозрачность в PNG. Цвет фона определяется по пикселям рамки.
    /// </summary>
    private static BitmapSource RemoveBackground(BitmapSource source)
    {
        var width = source.PixelWidth;
        var height = source.PixelHeight;
        if (width <= 0 || height <= 0)
        {
            return source;
        }

        var bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = width * 4;
        var pixels = new byte[stride * height];
        bgra.CopyPixels(pixels, stride, 0);

        var bins = new Dictionary<int, (int Count, long R, long G, long B)>();
        var borderTotal = 0;

        void AddBorder(int x, int y)
        {
            var p = (y * width + x) * 4;
            if (pixels[p + 3] < 16)
            {
                return;
            }

            var b = pixels[p];
            var g = pixels[p + 1];
            var r = pixels[p + 2];
            var key = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
            if (bins.TryGetValue(key, out var entry))
            {
                bins[key] = (entry.Count + 1, entry.R + r, entry.G + g, entry.B + b);
            }
            else
            {
                bins[key] = (1, r, g, b);
            }

            borderTotal++;
        }

        for (var x = 0; x < width; x++)
        {
            AddBorder(x, 0);
            AddBorder(x, height - 1);
        }

        for (var y = 0; y < height; y++)
        {
            AddBorder(0, y);
            AddBorder(width - 1, y);
        }

        var models = bins
            .OrderByDescending(pair => pair.Value.Count)
            .Take(4)
            .Where(pair => borderTotal > 0 && pair.Value.Count * 20 >= borderTotal)
            .Select(pair => (
                R: (int)(pair.Value.R / pair.Value.Count),
                G: (int)(pair.Value.G / pair.Value.Count),
                B: (int)(pair.Value.B / pair.Value.Count)))
            .ToList();
        if (models.Count == 0)
        {
            return source;
        }

        const int tolerance = 60;
        const int toleranceSq = tolerance * tolerance;

        int BackgroundDistanceSq(byte b, byte g, byte r)
        {
            var best = int.MaxValue;
            foreach (var model in models)
            {
                var dr = r - model.R;
                var dg = g - model.G;
                var db = b - model.B;
                var distance = dr * dr + dg * dg + db * db;
                if (distance < best)
                {
                    best = distance;
                }
            }

            return best;
        }

        var count = width * height;
        var mask = new byte[count];
        var queue = ArrayPool<int>.Shared.Rent(count);
        try
        {
            var head = 0;
            var tail = 0;

            void Enqueue(int index)
            {
                if (mask[index] != 0)
                {
                    return;
                }

                var p = index * 4;
                if (pixels[p + 3] >= 16
                    && BackgroundDistanceSq(pixels[p], pixels[p + 1], pixels[p + 2]) > toleranceSq)
                {
                    mask[index] = 2;
                    return;
                }

                mask[index] = 1;
                queue[tail++] = index;
            }

            for (var x = 0; x < width; x++)
            {
                Enqueue(x);
                Enqueue((height - 1) * width + x);
            }

            for (var y = 0; y < height; y++)
            {
                Enqueue(y * width);
                Enqueue(y * width + width - 1);
            }

            while (head < tail)
            {
                var index = queue[head++];
                var x = index % width;
                var y = index / width;
                if (x > 0) Enqueue(index - 1);
                if (x + 1 < width) Enqueue(index + 1);
                if (y > 0) Enqueue(index - width);
                if (y + 1 < height) Enqueue(index + width);
            }

            for (var index = 0; index < count; index++)
            {
                if (mask[index] == 1)
                {
                    pixels[index * 4 + 3] = 0;
                }
            }

            // Мягко убираем цветной ореол на границе объекта.
            const int featherDistance = 120;
            const int featherDistanceSq = featherDistance * featherDistance;
            for (var y = 1; y < height - 1; y++)
            {
                for (var x = 1; x < width - 1; x++)
                {
                    var index = y * width + x;
                    if (mask[index] == 1)
                    {
                        continue;
                    }

                    if (mask[index - 1] != 1
                        && mask[index + 1] != 1
                        && mask[index - width] != 1
                        && mask[index + width] != 1)
                    {
                        continue;
                    }

                    var p = index * 4;
                    var distanceSq = BackgroundDistanceSq(
                        pixels[p],
                        pixels[p + 1],
                        pixels[p + 2]);
                    if (distanceSq > featherDistanceSq)
                    {
                        continue;
                    }

                    var distance = Math.Sqrt(distanceSq);
                    var feather = (byte)Math.Clamp(
                        (distance - tolerance) * 255 / (featherDistance - tolerance),
                        0,
                        255);
                    if (feather < pixels[p + 3])
                    {
                        pixels[p + 3] = feather;
                    }
                }
            }

            var result = BitmapSource.Create(
                width,
                height,
                source.DpiX > 0 ? source.DpiX : 96,
                source.DpiY > 0 ? source.DpiY : 96,
                PixelFormats.Bgra32,
                null,
                pixels,
                stride);
            result.Freeze();
            return result;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(queue);
        }
    }

    private static void SaveImage(BitmapSource source, string path, string format, int quality)
    {
        BitmapEncoder encoder = format switch
        {
            "png" => new PngBitmapEncoder(),
            "bmp" => new BmpBitmapEncoder(),
            "tif" or "tiff" => new TiffBitmapEncoder(),
            "gif" => new GifBitmapEncoder(),
            "jpg" or "jpeg" => new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 10, 100) },
            _ => throw new NotSupportedException(
                $"Формат {format.ToUpperInvariant()} требует FFmpeg. Установите его в «Доп. программы»."),
        };
        var frame = format is "jpg" or "jpeg" or "bmp" or "gif"
            ? FlattenToWhite(source)
            : source;
        encoder.Frames.Add(BitmapFrame.Create(frame));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void EnsureSmaller(string input, string output)
    {
        var inputSize = new FileInfo(input).Length;
        var outputSize = new FileInfo(output).Length;
        if (outputSize <= 0)
        {
            TryDelete(output);
            throw new InvalidOperationException("Инструмент создал пустой файл результата.");
        }

        if (outputSize >= inputSize)
        {
            try
            {
                File.Delete(output);
            }
            catch (Exception)
            {
                // Leave the file for the user if it cannot be removed.
            }

            throw new InvalidOperationException(
                $"Не удалось уменьшить файл: результат {outputSize / 1024.0:0.0} КБ "
                + $"больше исходного {inputSize / 1024.0:0.0} КБ.");
        }
    }

    private async Task StripMetadataAsync(IReadOnlyList<string> paths)
    {
        var ffmpeg = _tools.Find(ConverterTool.Ffmpeg);
        foreach (var path in paths)
        {
            var format = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            if (format is "jpeg" or "jpe" or "jfif")
            {
                format = "jpg";
            }
            else if (format == "apng")
            {
                format = "png";
            }

            var output = UniqueOutput(path, format);
            var stripped = false;
            if (ffmpeg is not null)
            {
                try
                {
                    var args = new List<string>
                    {
                        "-y", "-hide_banner", "-loglevel", "error",
                        "-i", path, "-map_metadata", "-1",
                    };
                    switch (format)
                    {
                        case "jpg":
                        case "jpeg":
                            args.AddRange(["-c:v", "mjpeg", "-q:v", "2"]);
                            break;
                        case "png":
                            args.AddRange(["-c:v", "png"]);
                            break;
                        case "webp":
                            args.AddRange(["-c:v", "libwebp", "-quality", "80"]);
                            break;
                        case "avif":
                            args.AddRange(["-c:v", "libaom-av1", "-crf", "20", "-still-picture", "1"]);
                            break;
                        case "gif":
                            args.AddRange(["-c:v", "gif"]);
                            break;
                        case "tif":
                        case "tiff":
                            args.AddRange(["-c:v", "tiff"]);
                            break;
                        default:
                            args.AddRange(["-c:v", "copy"]);
                            break;
                    }

                    args.Add(output);
                    await RunProcessAsync(ffmpeg, args, _token);
                    EnsureProduced(output);
                    stripped = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    try
                    {
                        if (File.Exists(output))
                        {
                            File.Delete(output);
                        }
                    }
                    catch (Exception)
                    {
                        // Fall back to WPF below.
                    }
                }
            }

            if (!stripped)
            {
                var source = LoadImage(path);
                SaveImage(source, output, format, _settings.Converter.JpegQuality);
            }

            _lastOutput = output;
        }
    }

    private async Task MergeImagesToPdfAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            throw new InvalidOperationException("Нечего объединять.");
        }

        var output = UniqueOutput(paths[0], "pdf");
        var progress = new Progress<double>(percent =>
            OperationManager.Current.Report(percent, "Собираю PDF…"));
        try
        {
            await Task.Run(
                () => ImagePdfWriter.Write(paths, output, progress, _token),
                _token);
            EnsureProduced(output);
        }
        catch (Exception)
        {
            TryDelete(output);
            throw;
        }

        _lastOutput = output;
    }

    private async Task OcrImagesAsync(IReadOnlyList<string> paths)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "ZOC");
        Directory.CreateDirectory(tempRoot);
        var script = Path.Combine(
            tempRoot,
            "ocr-" + Guid.NewGuid().ToString("N")[..8] + ".ps1");
        await File.WriteAllTextAsync(script, OcrScript, new UTF8Encoding(false), _token);
        var powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        // Английский и русский движки распознают «чужой» текст плохо, поэтому
        // запускаем оба и выбираем лучший вариант построчно.
        var languages = new[] { "ru", "en-US" };
        var index = 0;
        try
        {
            foreach (var path in paths)
            {
                OperationManager.Current.ReportIndeterminate(
                    $"Распознаю {Path.GetFileName(path)}…");
                var output = UniqueOutput(path, "txt");
                var results = new List<string[]>();
                var temporaries = new List<string>();
                var (ocrInput, converted) = await PrepareOcrInputAsync(path);
                try
                {
                    foreach (var language in languages)
                    {
                        var temporary = Path.Combine(
                            tempRoot,
                            "ocr-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
                        temporaries.Add(temporary);
                        try
                        {
                            await RunProcessAsync(
                                File.Exists(powershell) ? powershell : "powershell.exe",
                                new List<string>
                                {
                                    "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                                    ocrInput, temporary, language,
                                },
                                _token);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _journal.Warn($"OCR {language}: {ex.Message}");
                            continue;
                        }

                        if (File.Exists(temporary) && new FileInfo(temporary).Length > 0)
                        {
                            results.Add(await File.ReadAllLinesAsync(temporary, _token));
                        }
                    }

                    if (results.Count == 0)
                    {
                        throw new InvalidOperationException(
                            "Windows OCR не распознал текст. Убедитесь, что язык установлен в параметрах Windows.");
                    }

                    var merged = MergeOcrResults(results);
                    if (string.IsNullOrWhiteSpace(merged))
                    {
                        throw new InvalidOperationException(
                            "Windows OCR не распознал текст. Убедитесь, что язык установлен в параметрах Windows.");
                    }

                    await File.WriteAllTextAsync(output, merged, new UTF8Encoding(false), _token);
                }
                finally
                {
                    if (converted is not null)
                    {
                        TryDelete(converted);
                    }

                    foreach (var temporary in temporaries)
                    {
                        TryDelete(temporary);
                    }
                }

                _lastOutput = output;
                index++;
                OperationManager.Current.Report(
                    index * 100.0 / paths.Count,
                    Path.GetFileName(output));
            }
        }
        finally
        {
            TryDelete(script);
        }
    }

    private async Task<(string Path, string? Converted)> PrepareOcrInputAsync(string path)
    {
        var extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        if (extension is not ("webp" or "avif" or "heic" or "heif" or "svg"))
        {
            return (path, null);
        }

        var ffmpeg = await EnsureToolAsync(ConverterTool.Ffmpeg, "FFmpeg");
        var converted = Path.Combine(
            Path.GetTempPath(),
            "ZOC",
            "ocr-" + Guid.NewGuid().ToString("N")[..8] + ".png");
        Directory.CreateDirectory(Path.GetDirectoryName(converted)!);
        try
        {
            await RunProcessAsync(
                ffmpeg,
                new List<string>
                {
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-i", path, "-frames:v", "1", converted,
                },
                _token);
        }
        catch (OperationCanceledException)
        {
            TryDelete(converted);
            throw;
        }
        catch (Exception)
        {
            TryDelete(converted);
            throw new InvalidOperationException(
                "Не удалось прочитать изображение для OCR: " + Path.GetFileName(path));
        }

        return (converted, converted);
    }

    private static string MergeOcrResults(IReadOnlyList<string[]> results)
    {
        var count = results.Max(lines => lines.Length);
        var merged = new List<string>(count);
        for (var index = 0; index < count; index++)
        {
            string? best = null;
            var bestScore = double.NegativeInfinity;
            foreach (var lines in results)
            {
                if (index >= lines.Length)
                {
                    continue;
                }

                var candidate = lines[index];
                var score = ScoreOcrLine(candidate);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }

            merged.Add(best ?? string.Empty);
        }

        return string.Join(Environment.NewLine, merged);
    }

    /// <summary>
    /// Rough quality score for one OCR line: penalises words that mix scripts,
    /// digits inside words, separators inside words and suspicious all-caps starts.
    /// </summary>
    private static double ScoreOcrLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return -1000;
        }

        var score = 0.0;
        foreach (var raw in line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var cyrillic = 0;
            var latin = 0;
            var digits = 0;
            var separators = 0;
            var leadingUpper = 0;
            var hasLower = false;
            var seenNonUpper = false;
            foreach (var ch in raw)
            {
                if (ch >= '\u0400' && ch <= '\u04FF')
                {
                    cyrillic++;
                    seenNonUpper = true;
                }
                else if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z'))
                {
                    if (ch >= 'a' && ch <= 'z')
                    {
                        hasLower = true;
                        seenNonUpper = true;
                    }
                    else if (!seenNonUpper)
                    {
                        leadingUpper++;
                    }

                    latin++;
                }
                else if (char.IsDigit(ch))
                {
                    digits++;
                }
                else if (ch is '/' or '\\' or '|' or '~' or '^' or '_' or '=' or '+')
                {
                    separators++;
                }
            }

            var letters = cyrillic + latin;
            if (letters == 0)
            {
                continue;
            }

            if (cyrillic > 0 && latin > 0)
            {
                score -= 3;
            }

            if (digits > 0 && letters > 0)
            {
                score -= 1.5;
            }

            if (separators > 0)
            {
                score -= 2.5;
            }

            if (leadingUpper >= 2 && hasLower)
            {
                score -= 1.5;
            }

            score += Math.Max(cyrillic, latin) * 0.1;
        }

        return score;
    }

    private const string OcrScript =
        """
        $ErrorActionPreference = 'Stop'
        Add-Type -AssemblyName System.Runtime.WindowsRuntime
        $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]
        $null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Foundation, ContentType=WindowsRuntime]
        $null = [Windows.Storage.StorageFile, Windows.Foundation, ContentType=WindowsRuntime]
        $asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() |
          Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
            $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
        function Await($operation, $type) {
          $task = $asTask.MakeGenericMethod($type).Invoke($null, @($operation))
          $task.Wait(-1) | Out-Null
          $task.Result
        }
        $inputPath = $args[0]
        $outputPath = $args[1]
        $langTag = if ($args.Count -ge 3) { [string]$args[2] } else { '' }
        $file = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync($inputPath)) ([Windows.Storage.StorageFile])
        $stream = Await ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
        $decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
        $bitmap = Await ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
        if ($langTag.Length -gt 0) {
          $null = [Windows.Globalization.Language, Windows.Foundation, ContentType=WindowsRuntime]
          $language = New-Object Windows.Globalization.Language($langTag)
          $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($language)
        } else {
          $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
        }
        if ($null -eq $engine) { exit 0 }
        $result = Await ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
        $lines = @()
        foreach ($line in $result.Lines) { $lines += $line.Text }
        [IO.File]::WriteAllText($outputPath, ($lines -join [Environment]::NewLine), [Text.Encoding]::UTF8)
        """;

    // ------------------------------------------------------------------ video / audio
    private async Task RunMediaAsync(string id, IReadOnlyList<string> paths)
    {
        if (id is "video.trim" or "audio.trim")
        {
            await TrimMediaAsync(id == "audio.trim", paths);
            return;
        }

        if (id == "audio.concat")
        {
            await ConcatAudioAsync(paths);
            return;
        }

        int? compression = null;
        if (id is "video.compress" or "audio.compress")
        {
            compression = ConverterCompressDialog.Ask(
                id == "video.compress" ? "Сжатие видео" : "Сжатие аудио",
                "Выберите степень сжатия файла.");
            if (compression is null)
            {
                throw new OperationCanceledException();
            }
        }

        var ffmpeg = await EnsureToolAsync(ConverterTool.Ffmpeg, "FFmpeg");
        var index = 0;
        foreach (var path in paths)
        {
            var (format, args) = BuildMediaArguments(id, path, compression ?? 50);
            var output = UniqueOutput(path, format);
            OperationManager.Current.ReportIndeterminate(
                $"Кодируем {Path.GetFileName(path)} → {format.ToUpperInvariant()}…");
            var duration = await ProbeDurationAsync(ffmpeg, path);
            if (id == "video.speed2" && duration is { } half)
            {
                duration = half / 2;
            }

            try
            {
                await RunFfmpegToOutputAsync(
                    ffmpeg,
                    args,
                    output,
                    format,
                    percent => ReportFileProgress(path, format, index, paths.Count, percent),
                    duration,
                    _token);
            }
            catch (Exception)
            {
                TryDelete(output);
                throw;
            }

            _lastOutput = output;
            index++;
            OperationManager.Current.Report(
                index * 100.0 / paths.Count,
                Path.GetFileName(output));
        }
    }

    private static void ReportFileProgress(
        string path,
        string format,
        int index,
        int count,
        double filePercent)
    {
        var overall = (index * 100.0 + filePercent) / count;
        var position = count > 1 ? $" ({index + 1}/{count})" : string.Empty;
        OperationManager.Current.Report(
            overall,
            $"Кодируем {Path.GetFileName(path)}{position} → {format.ToUpperInvariant()} · {filePercent:0}%");
    }

    private static void TryDelete(string path)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return;
                }

                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
                return;
            }
            catch (Exception)
            {
                // File may still be held briefly; retry.
                Thread.Sleep(150);
            }
        }
    }

    private (string Format, List<string> Args) BuildMediaArguments(
        string id,
        string input,
        int compression = 50)
    {
        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-i", input };

        if (id.StartsWith("video.to.", StringComparison.Ordinal))
        {
            var format = id[9..];
            switch (format)
            {
                case "mp4":
                    args.AddRange(["-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", "-c:v", "libx264", "-preset", "medium", "-crf", "23", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "160k", "-movflags", "+faststart"]);
                    break;
                case "mov":
                    args.AddRange(["-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", "-c:v", "libx264", "-crf", "23", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "160k"]);
                    break;
                case "mkv":
                    args.AddRange(["-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", "-c:v", "libx264", "-crf", "23", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "160k"]);
                    break;
                case "webm":
                    args.AddRange(
                    [
                        "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2",
                        "-c:v", "libvpx-vp9", "-crf", "32", "-b:v", "0",
                        "-deadline", "realtime", "-cpu-used", "8", "-row-mt", "1",
                        "-pix_fmt", "yuv420p",
                        "-c:a", "libopus", "-b:a", "128k",
                    ]);
                    break;
                case "gif":
                    args.AddRange(["-vf", "fps=12,scale=640:-1:flags=lanczos", "-loop", "0"]);
                    break;
                case "mp3":
                    args.AddRange(["-vn", "-c:a", "libmp3lame", "-b:a", "192k"]);
                    break;
                default:
                    throw new NotSupportedException("Формат пока не поддерживается: " + format);
            }

            return (format, args);
        }

        if (id.StartsWith("audio.to.", StringComparison.Ordinal))
        {
            var format = id[9..];
            args.AddRange(CodecForAudio(format));
            return (format, args);
        }

        var strength = Math.Clamp(compression, 10, 90);
        var videoCrf = ((int)Math.Round(18 + strength * 0.2)).ToString(CultureInfo.InvariantCulture);
        var audioBitrate = (int)Math.Round(Math.Clamp(320 - strength * 2.4, 64, 320));
        return id switch
        {
            "video.compress" => ("mp4", Add(args, "-vf", "scale='trunc(min(1280,iw)/2)*2':-2", "-c:v", "libx264", "-preset", "veryfast", "-crf", videoCrf, "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", $"{Math.Min(audioBitrate, 192)}k", "-movflags", "+faststart")),
            "video.720p" => ("mp4", Add(args, "-vf", "scale=-2:'trunc(min(720,ih)/2)*2'", "-c:v", "libx264", "-preset", "medium", "-crf", "24", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "160k", "-movflags", "+faststart")),
            "video.mute" => ("mp4", Add(args, "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", "-an", "-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-pix_fmt", "yuv420p", "-movflags", "+faststart")),
            "video.rotate" => ("mp4", Add(args, "-vf", "transpose=1,scale=trunc(iw/2)*2:trunc(ih/2)*2", "-c:v", "libx264", "-crf", "23", "-pix_fmt", "yuv420p", "-c:a", "aac", "-movflags", "+faststart")),
            "video.speed2" => ("mp4", Add(args, "-vf", "setpts=0.5*PTS,scale=trunc(iw/2)*2:trunc(ih/2)*2", "-an", "-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-pix_fmt", "yuv420p", "-movflags", "+faststart")),
            "video.thumbnail" => ("png", Add(args, "-ss", "0", "-frames:v", "1")),
            "audio.compress" => ("mp3", Add(args, "-vn", "-c:a", "libmp3lame", "-b:a", $"{audioBitrate}k")),
            "audio.normalize" => ("mp3", Add(args, "-vn", "-af", "loudnorm=I=-16:TP=-1.5:LRA=11", "-c:a", "libmp3lame", "-b:a", "192k")),
            _ => throw new NotSupportedException("Действие пока не поддерживается: " + id),
        };

        static List<string> Add(List<string> list, params string[] values)
        {
            list.AddRange(values);
            return list;
        }
    }

    private async Task TrimMediaAsync(bool audio, IReadOnlyList<string> paths)
    {
        var dialog = new ConverterTrimDialog(
            audio ? "Обрезка аудио" : "Обрезка видео",
            audio);
        EnsureDialogVisible(dialog);
        OperationManager.Current.ReportIndeterminate("Выберите начало и конец обрезки…");
        if (dialog.ShowDialog() != true)
        {
            throw new OperationCanceledException();
        }

        var ffmpeg = await EnsureToolAsync(ConverterTool.Ffmpeg, "FFmpeg");
        var index = 0;
        foreach (var path in paths)
        {
            var output = UniqueOutput(path, audio ? "mp3" : "mp4");
            var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };
            if (dialog.Start > TimeSpan.Zero)
            {
                args.AddRange(["-ss", dialog.Start.ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture)]);
            }

            args.AddRange(["-i", path]);
            var inputDuration = await ProbeDurationAsync(ffmpeg, path);
            TimeSpan? expected = inputDuration is { } total ? total - dialog.Start : null;
            if (dialog.End is { } end)
            {
                var duration = end - dialog.Start;
                if (duration <= TimeSpan.Zero)
                {
                    throw new InvalidOperationException("Конец обрезки должен быть больше начала.");
                }

                expected = duration;
                args.AddRange(["-t", duration.ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture)]);
            }

            if (audio)
            {
                args.AddRange(["-vn", "-c:a", "libmp3lame", "-b:a", "192k"]);
            }
            else
            {
                args.AddRange(["-c:v", "libx264", "-crf", "23", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "160k", "-movflags", "+faststart"]);
            }

            var format = audio ? "mp3" : "mp4";
            try
            {
                await RunFfmpegToOutputAsync(
                    ffmpeg,
                    args,
                    output,
                    format,
                    percent => ReportFileProgress(path, format, index, paths.Count, percent),
                    expected,
                    _token);
            }
            catch (Exception)
            {
                TryDelete(output);
                throw;
            }

            _lastOutput = output;
            index++;
        }
    }

    private async Task ConcatAudioAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count < 2)
        {
            throw new InvalidOperationException(
                "Для объединения аудио нужно выделить минимум два файла.");
        }

        var ffmpeg = await EnsureToolAsync(ConverterTool.Ffmpeg, "FFmpeg");
        var list = Path.Combine(
            Path.GetTempPath(),
            "ZOC",
            "concat-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
        Directory.CreateDirectory(Path.GetDirectoryName(list)!);
        try
        {
            var builder = new StringBuilder();
            foreach (var path in paths)
            {
                builder.Append("file '")
                    .Append(Path.GetFullPath(path).Replace("'", "'\\''", StringComparison.Ordinal))
                    .AppendLine("'");
            }

            await File.WriteAllTextAsync(list, builder.ToString(), new UTF8Encoding(false), _token);
            var output = UniqueOutput(paths[0], "mp3");
            var totalDuration = TimeSpan.Zero;
            foreach (var path in paths)
            {
                if (await ProbeDurationAsync(ffmpeg, path) is { } duration)
                {
                    totalDuration += duration;
                }
            }

            try
            {
                await RunFfmpegToOutputAsync(
                    ffmpeg,
                    new List<string>
                    {
                        "-y", "-hide_banner", "-loglevel", "error",
                        "-f", "concat", "-safe", "0", "-i", list,
                        "-vn", "-ar", "48000", "-ac", "2", "-c:a", "libmp3lame", "-b:a", "192k",
                    },
                    output,
                    "mp3",
                    percent => OperationManager.Current.Report(
                        percent,
                        $"Объединяю аудио · {percent:0}%"),
                    totalDuration > TimeSpan.Zero ? totalDuration : null,
                    _token);
            }
            catch (Exception)
            {
                TryDelete(output);
                throw;
            }

            _lastOutput = output;
        }
        finally
        {
            try
            {
                File.Delete(list);
            }
            catch (Exception)
            {
                // Temp file is cleaned later.
            }
        }
    }

    private static string[] CodecForAudio(string format) => format switch    {
        "mp3" => ["-vn", "-c:a", "libmp3lame", "-b:a", "192k"],
        "m4a" => ["-vn", "-c:a", "aac", "-b:a", "192k"],
        "wav" => ["-vn", "-c:a", "pcm_s16le"],
        "flac" => ["-vn", "-c:a", "flac"],
        "ogg" => ["-vn", "-c:a", "libvorbis", "-q:a", "5"],
        "opus" => ["-vn", "-c:a", "libopus", "-b:a", "128k"],
        "aiff" => ["-vn", "-c:a", "pcm_s16be"],
        _ => throw new NotSupportedException("Аудиоформат пока не поддерживается: " + format),
    };

    // ------------------------------------------------------------------ archives

    private async Task RunArchiveAsync(string id, IReadOnlyList<string> paths)
    {
        if (id == "archive.extract")
        {
            await Task.Run(() =>
            {
                foreach (var path in paths)
                {
                    _token.ThrowIfCancellationRequested();
                    var directory = UniquePath(
                        OutputDirectoryFor(path),
                        Path.GetFileNameWithoutExtension(path),
                        isDirectory: true);
                    Directory.CreateDirectory(directory);
                    Extract(path, directory);
                    _lastOutput = directory;
                }
            }, _token);
            return;
        }

        var format = id switch
        {
            "archive.tools.zip" => "zip",
            "archive.tools.tar.gz" => "tar.gz",
            _ => id["archive.to.".Length..],
        };
        await Task.Run(() =>
        {
            var output = UniqueOutput(paths[0], format);
            switch (format)
            {
                case "zip":
                    CreateZip(output, paths);
                    break;
                case "tar":
                case "tar.gz":
                    CreateTar(output, paths, format == "tar.gz");
                    break;
                default:
                    throw new NotSupportedException("Формат архива пока не поддерживается: " + format);
            }

            _lastOutput = output;
        }, _token);
    }

    private static void Extract(string path, string directory)
    {
        var name = Path.GetFileName(path);
        try
        {
            if (name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
            {
                TarFile.ExtractToDirectory(path, directory, overwriteFiles: true);
                return;
            }

            if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            {
                var target = Path.Combine(directory, Path.GetFileNameWithoutExtension(path));
                using var input = File.OpenRead(path);
                using var gzip = new GZipStream(input, CompressionMode.Decompress);
                using var output = File.Create(target);
                gzip.CopyTo(output);
                return;
            }

            ZipFile.ExtractToDirectory(path, directory, overwriteFiles: true);
        }
        catch (InvalidDataException ex)
        {
            ExtractWithSharpCompress(path, directory, ex);
        }
    }

    private static void ExtractWithSharpCompress(string path, string directory, Exception original)
    {
        try
        {
            var root = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            using var archive = ArchiveFactory.OpenArchive(path);
            foreach (var entry in archive.Entries)
            {
                if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key))
                {
                    continue;
                }

                var destination = Path.GetFullPath(Path.Combine(directory, entry.Key));
                if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using var source = entry.OpenEntryStream();
                using var target = File.Create(destination);
                source.CopyTo(target);
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "Не удалось распаковать архив. " + original.Message + " " + ex.Message);
        }
    }

    private static void CreateZip(string output, IReadOnlyList<string> paths)
    {
        using var archive = ZipFile.Open(output, ZipArchiveMode.Create);
        foreach (var path in paths)
        {
            var root = Path.GetFileName(path.TrimEnd('\\', '/'));
            if (File.Exists(path))
            {
                archive.CreateEntryFromFile(path, root, CompressionLevel.Optimal);
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(path, file);
                archive.CreateEntryFromFile(
                    file,
                    Path.Combine(root, relative).Replace('\\', '/'),
                    CompressionLevel.Optimal);
            }
        }
    }

    private static void CreateTar(string output, IReadOnlyList<string> paths, bool gzip)
    {
        using var file = File.Create(output);
        Stream stream = gzip
            ? new GZipStream(file, CompressionLevel.SmallestSize)
            : file;
        try
        {
            using var tar = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true);
            foreach (var path in paths)
            {
                if (File.Exists(path))
                {
                    tar.WriteEntry(path, Path.GetFileName(path));
                    continue;
                }

                var root = Path.GetFileName(path.TrimEnd('\\', '/'));
                foreach (var entry in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(path, entry);
                    tar.WriteEntry(entry, Path.Combine(root, relative).Replace('\\', '/'));
                }
            }
        }
        finally
        {
            if (gzip)
            {
                stream.Dispose();
            }
        }
    }

    // ------------------------------------------------------------------ subtitles

    private async Task RunSubtitlesAsync(string id, IReadOnlyList<string> paths)
    {
        var format = id["subs.to.".Length..];
        await Task.Run(() =>
        {
            foreach (var path in paths)
            {
                _token.ThrowIfCancellationRequested();
                var cues = ParseSubtitles(File.ReadAllText(path));
                var output = UniqueOutput(path, format);
                var builder = new StringBuilder();
                if (format == "vtt")
                {
                    builder.AppendLine("WEBVTT").AppendLine();
                }

                var index = 1;
                foreach (var cue in cues)
                {
                    if (format == "srt")
                    {
                        builder.AppendLine(index.ToString());
                        builder.AppendLine($"{Time(cue.Start, ',')} --> {Time(cue.End, ',')}");
                    }
                    else if (format == "vtt")
                    {
                        builder.AppendLine($"{Time(cue.Start, '.')} --> {Time(cue.End, '.')}");
                    }

                    if (format == "txt")
                    {
                        builder.AppendLine(cue.Text);
                        builder.AppendLine();
                    }
                    else
                    {
                        builder.AppendLine(cue.Text);
                        builder.AppendLine();
                    }

                    index++;
                }

                File.WriteAllText(output, builder.ToString(), new UTF8Encoding(false));
                _lastOutput = output;
            }
        }, _token);
    }

    private sealed record Cue(TimeSpan Start, TimeSpan End, string Text);

    private static IReadOnlyList<Cue> ParseSubtitles(string text)
    {
        var cues = new List<Cue>();
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var blocks = normalized.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        foreach (var block in blocks)
        {
            var lines = block.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var timestampIndex = Array.FindIndex(lines, line => line.Contains("-->", StringComparison.Ordinal));
            if (timestampIndex < 0)
            {
                continue;
            }

            var parts = lines[timestampIndex].Split("-->", 2);
            if (parts.Length != 2)
            {
                continue;
            }

            if (!TryParseTime(parts[0], out var start) || !TryParseTime(parts[1], out var end))
            {
                continue;
            }

            var content = string.Join("\n", lines.Skip(timestampIndex + 1));
            cues.Add(new Cue(start, end, content));
        }

        return cues;
    }

    private static bool TryParseTime(string value, out TimeSpan result)
    {
        var match = Regex.Match(
            value.Trim(),
            @"(?:(\d+):)?(\d{1,2}):(\d{2})[,.](\d{3})");
        if (!match.Success)
        {
            result = default;
            return false;
        }

        result = new TimeSpan(
            0,
            match.Groups[1].Success ? int.Parse(match.Groups[1].Value) : 0,
            int.Parse(match.Groups[2].Value),
            int.Parse(match.Groups[3].Value),
            int.Parse(match.Groups[4].Value));
        return true;
    }

    private static string Time(TimeSpan time, char separator) =>
        $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}{separator}{time.Milliseconds:000}";

    // ------------------------------------------------------------------ office documents

    private async Task RunPdfToolAsync(string id, IReadOnlyList<string> paths)
    {
        var qpdf = await EnsureToolAsync(ConverterTool.Qpdf, "QPDF");
        switch (id)
        {
            case "pdf.merge":
            {
                if (paths.Count < 2)
                {
                    throw new InvalidOperationException(
                        "Для объединения PDF нужно выделить минимум два файла.");
                }

                var output = UniqueOutput(paths[0], "pdf");
                var args = new List<string> { "--empty", "--pages" };
                args.AddRange(paths);
                args.Add("--");
                args.Add(output);
                try
                {
                    await RunProcessAsync(qpdf, args, _token);
                    EnsureProduced(output);
                }
                catch (Exception)
                {
                    TryDelete(output);
                    throw;
                }

                _lastOutput = output;
                break;
            }
            case "pdf.split":
            {
                foreach (var path in paths)
                {
                    var directory = UniquePath(
                        OutputDirectoryFor(path),
                        Path.GetFileNameWithoutExtension(path) + "-pages",
                        isDirectory: true);
                    Directory.CreateDirectory(directory);
                    await RunProcessAsync(
                        qpdf,
                        new List<string>
                        {
                            "--split-pages",
                            path,
                            Path.Combine(directory, "page-%d.pdf"),
                        },
                        _token);
                    if (!Directory.EnumerateFiles(directory, "page-*.pdf").Any())
                    {
                        throw new InvalidOperationException(
                            "QPDF не создал страницы для " + Path.GetFileName(path) + ".");
                    }

                    _lastOutput = directory;
                }
                break;
            }
            case "pdf.rotate":
            {
                foreach (var path in paths)
                {
                    var output = UniqueOutput(path, "pdf");
                    try
                    {
                        await RunProcessAsync(
                            qpdf,
                            new List<string> { "--rotate=+90", path, output },
                            _token);
                        EnsureProduced(output);
                    }
                    catch (Exception)
                    {
                        TryDelete(output);
                        throw;
                    }

                    _lastOutput = output;
                }
                break;
            }
            case "pdf.optimize":
            {
                foreach (var path in paths)
                {
                    var output = UniqueOutput(path, "pdf");
                    try
                    {
                        await RunProcessAsync(
                            qpdf,
                            new List<string>
                            {
                                "--linearize", "--object-streams=generate", path, output,
                            },
                            _token);
                        EnsureProduced(output);
                    }
                    catch (Exception)
                    {
                        TryDelete(output);
                        throw;
                    }

                    _lastOutput = output;
                }
                break;
            }
            default:
                throw new NotSupportedException("PDF-действие пока не поддерживается: " + id);
        }
    }

    private async Task RunOfficeAsync(string id, IReadOnlyList<string> paths)    {
        var target = id[(id.LastIndexOf('.') + 1)..];
        var usePandoc = id.StartsWith("doc.", StringComparison.Ordinal)
                        && target is "docx" or "odt" or "md" or "html" or "txt" or "epub" or "rtf";

        if (usePandoc)
        {
            var pandoc = await EnsureToolAsync(ConverterTool.Pandoc, "Pandoc");
            foreach (var path in paths)
            {
                var output = UniqueOutput(path, target);
                await RunProcessAsync(
                    pandoc,
                    new List<string> { path, "-o", output },
                    _token);
                _lastOutput = output;
            }

            return;
        }

        var soffice = await EnsureToolAsync(ConverterTool.LibreOffice, "LibreOffice");
        foreach (var path in paths)
        {
            if (id == "pdf.to.md")
            {
                var produced = await ConvertWithLibreOfficeAsync(soffice, path, "txt");
                var output = UniqueOutput(path, "md");
                File.Move(produced, output, overwrite: true);
                _lastOutput = output;
                continue;
            }

            if (id == "sheet.to.tsv")
            {
                var filter = "csv:Text - txt - csv (StarCalc):9,34,76,1,,0,false,true,false,false,false,-1";
                _lastOutput = await ConvertWithLibreOfficeFilterAsync(soffice, path, filter, "tsv");
                continue;
            }

            if (id == "sheet.to.csv")
            {
                var filter = "csv:Text - txt - csv (StarCalc):44,34,76,1,,0,false,true,false,false,false,-1";
                _lastOutput = await ConvertWithLibreOfficeFilterAsync(soffice, path, filter, "csv");
                continue;
            }

            var converted = await ConvertWithLibreOfficeAsync(soffice, path, target);
            _lastOutput = converted;
        }
    }

    private async Task<string> ConvertWithLibreOfficeFilterAsync(
        string soffice,
        string input,
        string filter,
        string outputExtension)
    {
        var tempOut = Path.Combine(Path.GetTempPath(), "ZOC", "convert-" + Guid.NewGuid().ToString("N")[..8]);
        var profile = Path.Combine(Path.GetTempPath(), "ZOC", "lo-profile-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempOut);
        Directory.CreateDirectory(profile);
        try
        {
            var profileUri = new Uri(profile.EndsWith(Path.DirectorySeparatorChar.ToString())
                ? profile
                : profile + Path.DirectorySeparatorChar).AbsoluteUri;
            await RunProcessAsync(
                soffice,
                new List<string>
                {
                    "-env:UserInstallation=" + profileUri,
                    "--headless",
                    "--norestore",
                    "--convert-to",
                    filter,
                    "--outdir",
                    tempOut,
                    input,
                },
                _token);
            var produced = Directory.EnumerateFiles(tempOut).FirstOrDefault();
            if (produced is null)
            {
                throw new InvalidOperationException("LibreOffice не создал файл.");
            }

            var output = UniqueOutput(input, outputExtension);
            File.Move(produced, output, overwrite: true);
            return output;
        }
        finally
        {
            try
            {
                Directory.Delete(tempOut, recursive: true);
                Directory.Delete(profile, recursive: true);
            }
            catch (Exception)
            {
                // Best effort.
            }
        }
    }

    private async Task<string> ConvertWithLibreOfficeAsync(
        string soffice,
        string input,
        string target)
    {
        var tempOut = Path.Combine(Path.GetTempPath(), "ZOC", "convert-" + Guid.NewGuid().ToString("N")[..8]);
        var profile = Path.Combine(Path.GetTempPath(), "ZOC", "lo-profile-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempOut);
        Directory.CreateDirectory(profile);
        try
        {
            var profileUri = new Uri(profile.EndsWith(Path.DirectorySeparatorChar.ToString())
                ? profile
                : profile + Path.DirectorySeparatorChar).AbsoluteUri;
            var args = new List<string>
            {
                "-env:UserInstallation=" + profileUri,
                "--headless",
                "--norestore",
                "--convert-to",
                target,
                "--outdir",
                tempOut,
                input,
            };
            await RunProcessAsync(soffice, args, _token);
            var produced = Directory
                .EnumerateFiles(tempOut)
                .FirstOrDefault(file =>
                    string.Equals(
                        Path.GetExtension(file).TrimStart('.'),
                        target,
                        StringComparison.OrdinalIgnoreCase));
            if (produced is null)
            {
                throw new InvalidOperationException(
                    "LibreOffice не создал файл формата " + target + ".");
            }

            var output = UniqueOutput(input, target);
            File.Move(produced, output, overwrite: true);
            return output;
        }
        finally
        {
            try
            {
                Directory.Delete(tempOut, recursive: true);
                Directory.Delete(profile, recursive: true);
            }
            catch (Exception)
            {
                // Temporary files will be cleaned by Windows later.
            }
        }
    }

    // ------------------------------------------------------------------ presets

    private async Task RunPresetAsync(string id, IReadOnlyList<string> paths)
    {
        var presetId = id["preset.".Length..];
        var preset = _settings.Converter.Presets.FirstOrDefault(item =>
            string.Equals(item.Id, presetId, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
        {
            throw new InvalidOperationException("Пресет не найден.");
        }

        switch (preset.Kind)
        {
            case ConverterPresetKind.Image:
                await RunImagePresetAsync(preset, paths);
                break;
            case ConverterPresetKind.Video:
                await RunVideoPresetAsync(preset, paths);
                break;
            case ConverterPresetKind.Audio:
                await RunAudioPresetAsync(preset, paths);
                break;
            default:
                throw new NotSupportedException("Этот тип пресета пока не поддерживается.");
        }
    }

    private async Task RunImagePresetAsync(ConverterPreset preset, IReadOnlyList<string> paths)
    {
        if (preset.Format is "webp" or "avif")
        {
            var ffmpeg = await EnsureToolAsync(ConverterTool.Ffmpeg, "FFmpeg");
            foreach (var path in paths)
            {
                var output = UniqueOutput(path, preset.Format);
                var args = new List<string>
                {
                    "-y", "-hide_banner", "-loglevel", "error", "-i", path,
                };
                var filters = new List<string>();
                if (preset.MaxSide is { } maxSide)
                {
                    filters.Add(
                        $"scale='min({maxSide},iw)':'min({maxSide},ih)':force_original_aspect_ratio=decrease");
                }
                else if (preset.Percent is { } percent)
                {
                    var factor = Math.Clamp(percent, 1, 100) / 100.0;
                    filters.Add(
                        $"scale=trunc(iw*{factor.ToString(CultureInfo.InvariantCulture)}/2)*2:trunc(ih*{factor.ToString(CultureInfo.InvariantCulture)}/2)*2");
                }

                if (preset.Grayscale)
                {
                    filters.Add("format=gray");
                }

                if (filters.Count > 0)
                {
                    args.AddRange(["-vf", string.Join(",", filters)]);
                }

                args.AddRange(["-frames:v", "1"]);
                if (preset.Format == "webp")
                {
                    args.AddRange(["-c:v", "libwebp", "-quality", preset.Quality.ToString()]);
                }
                else
                {
                    args.AddRange(["-c:v", "libaom-av1", "-crf", "30", "-still-picture", "1"]);
                }

                if (preset.StripMetadata)
                {
                    args.AddRange(["-map_metadata", "-1"]);
                }

                args.Add(output);
                await RunProcessAsync(ffmpeg, args, _token);
                EnsureProduced(output);
                _lastOutput = output;
            }

            return;
        }

        await Task.Run(() =>
        {
            foreach (var path in paths)
            {
                _token.ThrowIfCancellationRequested();
                var source = LoadImage(path);
                var format = preset.Format == ConverterPreset.SameFormat
                    ? Path.GetExtension(path).TrimStart('.').ToLowerInvariant()
                    : preset.Format;
                if (preset.MaxSide is { } maxSide)
                {
                    source = MaxSide(source, maxSide);
                }
                else if (preset.Percent is { } percent)
                {
                    source = Scale(source, Math.Clamp(percent, 1, 100) / 100.0);
                }

                if (preset.Grayscale)
                {
                    source = Grayscale(source);
                }

                var output = UniqueOutput(path, format);
                SaveImage(source, output, format, preset.Quality);
                _lastOutput = output;
            }
        }, _token);
    }

    private async Task RunVideoPresetAsync(ConverterPreset preset, IReadOnlyList<string> paths)
    {
        var ffmpeg = await EnsureToolAsync(ConverterTool.Ffmpeg, "FFmpeg");
        var index = 0;
        foreach (var path in paths)
        {
            var format = preset.Format == ConverterPreset.SameFormat ? "mp4" : preset.Format;
            var output = UniqueOutput(path, format);
            var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-i", path };
            if (preset.Height is { } height)
            {
                args.AddRange(["-vf", $"scale=-2:'min({height},ih)'"]);
            }

            var crf = preset.VideoQuality switch
            {
                ConverterVideoQuality.High => "20",
                ConverterVideoQuality.Small => "29",
                _ => "24",
            };
            if (format == "webm")
            {
                if (preset.Height is null)
                {
                    args.AddRange(["-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2"]);
                }

                args.AddRange(
                [
                    "-c:v", "libvpx-vp9", "-crf", crf, "-b:v", "0",
                    "-deadline", "realtime", "-cpu-used", "8", "-row-mt", "1",
                    "-pix_fmt", "yuv420p",
                    "-c:a", "libopus", "-b:a", "128k",
                ]);
            }
            else
            {
                args.AddRange(
                [
                    "-c:v", "libx264", "-crf", crf, "-preset", "medium",
                    "-pix_fmt", "yuv420p", "-movflags", "+faststart",
                    "-c:a", "aac", "-b:a", "160k",
                ]);
            }

            if (preset.StripMetadata)
            {
                args.AddRange(["-map_metadata", "-1"]);
            }

            if (preset.Mute)
            {
                args.Add("-an");
            }

            OperationManager.Current.ReportIndeterminate(
                $"Кодируем {Path.GetFileName(path)} → {format.ToUpperInvariant()}…");
            var duration = await ProbeDurationAsync(ffmpeg, path);
            try
            {
                await RunFfmpegToOutputAsync(
                    ffmpeg,
                    args,
                    output,
                    format,
                    percent => ReportFileProgress(path, format, index, paths.Count, percent),
                    duration,
                    _token);
            }
            catch (Exception)
            {
                TryDelete(output);
                throw;
            }

            _lastOutput = output;
            index++;
        }
    }

    private async Task RunAudioPresetAsync(ConverterPreset preset, IReadOnlyList<string> paths)
    {
        var ffmpeg = await EnsureToolAsync(ConverterTool.Ffmpeg, "FFmpeg");
        var index = 0;
        foreach (var path in paths)
        {
            var format = preset.Format == ConverterPreset.SameFormat ? "mp3" : preset.Format;
            var output = UniqueOutput(path, format);
            var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-i", path };
            args.AddRange(format switch
            {
                "mp3" => ["-vn", "-c:a", "libmp3lame", "-b:a", $"{preset.Bitrate}k"],
                "m4a" => ["-vn", "-c:a", "aac", "-b:a", $"{preset.Bitrate}k"],
                "ogg" => ["-vn", "-c:a", "libvorbis", "-b:a", $"{preset.Bitrate}k"],
                "opus" => ["-vn", "-c:a", "libopus", "-b:a", $"{preset.Bitrate}k"],
                "wav" => ["-vn", "-c:a", "pcm_s16le"],
                "flac" => ["-vn", "-c:a", "flac"],
                "aiff" => ["-vn", "-c:a", "pcm_s16be"],
                _ => throw new NotSupportedException("Аудиоформат пока не поддерживается: " + format),
            });
            if (preset.StripMetadata)
            {
                args.AddRange(["-map_metadata", "-1"]);
            }

            OperationManager.Current.ReportIndeterminate(
                $"Кодируем {Path.GetFileName(path)} → {format.ToUpperInvariant()}…");
            var duration = await ProbeDurationAsync(ffmpeg, path);
            try
            {
                await RunFfmpegToOutputAsync(
                    ffmpeg,
                    args,
                    output,
                    format,
                    percent => ReportFileProgress(path, format, index, paths.Count, percent),
                    duration,
                    _token);
            }
            catch (Exception)
            {
                TryDelete(output);
                throw;
            }

            _lastOutput = output;
            index++;
        }
    }

    // ------------------------------------------------------------------ helpers

    private async Task<string> EnsureToolAsync(ConverterTool tool, string displayName)
    {
        var path = _tools.Find(tool);
        if (path is not null)
        {
            return path;
        }

        OperationManager.Current.ReportIndeterminate($"Нужен {displayName}…");
        var answer = ZocMessageBox.Show(
            $"Для работы нужен {displayName}. Установить его сейчас?",
            "Конвертер",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);        if (answer != MessageBoxResult.Yes)
        {
            throw new OperationCanceledException();
        }

        var progress = new Progress<string>(text => OperationManager.Current.ReportIndeterminate(text));
        await ConverterInstaller.InstallAsync(tool, progress, _token);
        _tools.Refresh();
        return _tools.Find(tool)
               ?? throw new InvalidOperationException(
                   $"{displayName} установлен, но не найден. Перезапустите ZOC.");
    }

    private string OutputDirectoryFor(string source)
    {
        var configured = _settings.Converter.OutputDirectory;
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured))
        {
            return configured;
        }

        var directory = Directory.Exists(source)
            ? Path.GetDirectoryName(source.TrimEnd('\\', '/'))
            : Path.GetDirectoryName(source);
        return string.IsNullOrWhiteSpace(directory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            : directory;
    }

    private string UniqueOutput(string source, string extension)
    {
        var directory = OutputDirectoryFor(source);
        Directory.CreateDirectory(directory);
        var name = NameOf(source);
        var baseName = Directory.Exists(source)
            ? name
            : Path.GetFileNameWithoutExtension(name);
        return UniquePath(directory, baseName, isDirectory: false, extension);
    }

    private static string UniquePath(
        string directory,
        string baseName,
        bool isDirectory,
        string? extension = null)
    {
        var suffix = extension is null ? string.Empty : "." + extension.TrimStart('.');
        var candidate = Path.Combine(directory, baseName + suffix);
        for (var index = 2;
             isDirectory ? Directory.Exists(candidate) || File.Exists(candidate) : File.Exists(candidate) || Directory.Exists(candidate);
             index++)
        {
            candidate = Path.Combine(directory, $"{baseName} ({index}){suffix}");
        }

        return candidate;
    }

    private static string NameOf(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? "result" : name;
    }

    private static bool IsDirectorySafe(string path)
    {
        try
        {
            return Directory.Exists(path);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void EnsureDialogVisible(Window dialog)
    {
        var owner = Application.Current?.MainWindow;
        if (owner is not null
            && !ReferenceEquals(owner, dialog)
            && owner.IsVisible
            && owner.WindowState != WindowState.Minimized)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            // The converter wheel works when ZOC is minimised to the tray.
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        dialog.Topmost = true;
    }

    private string? PickFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Выберите папку",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        };
        OperationManager.Current.ReportIndeterminate("Выберите папку…");
        var owner = Application.Current?.MainWindow;
        var showOwner = owner is { IsVisible: true, WindowState: not WindowState.Minimized }
            ? owner
            : null;
        return dialog.ShowDialog(showOwner) == true
            ? dialog.FolderName
            : null;
    }

    private static void OpenTerminal(string directory)
    {
        try
        {
            Process.Start(new ProcessStartInfo("wt.exe")
            {
                UseShellExecute = true,
                ArgumentList = { "-d", directory },
            });
        }
        catch (Exception)
        {
            Process.Start(new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = true,
                WorkingDirectory = directory,
            });
        }
    }

    private async Task RunFfmpegToOutputAsync(
        string ffmpeg,
        List<string> arguments,
        string output,
        string format,
        Action<double>? onProgress,
        TimeSpan? progressDuration,
        CancellationToken cancellationToken)
    {
        if (arguments.Count == 0)
        {
            throw new InvalidOperationException("Не заданы аргументы FFmpeg.");
        }

        // Never let Explorer/realtime protection see a half-written media file:
        // write into %TEMP% and move the finished file into place. Runtime Broker
        // then has nothing to open until the result is complete.
        var tempRoot = Path.Combine(Path.GetTempPath(), "ZOC", "output");
        Directory.CreateDirectory(tempRoot);
        var extension = format.TrimStart('.');
        var temporary = Path.Combine(
            tempRoot,
            Guid.NewGuid().ToString("N") + (extension.Length > 0 ? "." + extension : string.Empty));
        var finalArguments = new List<string>(arguments)
        {
            temporary,
        };
        try
        {
            await RunProcessAsync(
                    ffmpeg,
                    finalArguments,
                    cancellationToken,
                    onProgress: onProgress,
                    progressDuration: progressDuration)
                .ConfigureAwait(false);
            EnsureProduced(temporary);
            MoveOutput(temporary, output);
        }
        catch (Exception)
        {
            TryDelete(temporary);
            throw;
        }
    }

    private static void MoveOutput(string source, string destination)
    {
        var sameVolume = string.Equals(
            Path.GetPathRoot(Path.GetFullPath(source)),
            Path.GetPathRoot(Path.GetFullPath(destination)),
            StringComparison.OrdinalIgnoreCase);
        if (sameVolume)
        {
            File.Move(source, destination);
            return;
        }

        // Different volume: copy to an unknown extension next to the final file
        // (Explorer will not try to thumbnail it), then rename atomically.
        var temporary = destination + ".zoc-tmp";
        try
        {
            File.Copy(source, temporary, overwrite: true);
            File.Move(temporary, destination);
            TryDelete(source);
        }
        catch (Exception)
        {
            TryDelete(temporary);
            throw;
        }
    }

    private static async Task RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        Action<double>? onProgress = null,
        TimeSpan? progressDuration = null)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        var isFfmpeg = string.Equals(
            Path.GetFileNameWithoutExtension(fileName),
            "ffmpeg",
            StringComparison.OrdinalIgnoreCase);
        if (isFfmpeg)
        {
            // Не даём ffmpeg ждать ввод и зависать на интерактивных запросах.
            startInfo.ArgumentList.Add("-nostdin");
        }

        if (onProgress is not null && isFfmpeg)
        {
            startInfo.ArgumentList.Add("-progress");
            startInfo.ArgumentList.Add("pipe:1");
            startInfo.ArgumentList.Add("-nostats");
        }

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("Не удалось запустить " + fileName);
        try
        {
            process.StandardInput.Close();
        }
        catch (Exception)
        {
            // The tool may not use stdin.
        }

        // Job Object убьёт дочерний процесс, даже если ZOC аварийно закроется.
        using var job = JobObject.TryAssign(process);
        var effectiveTimeout = timeout ?? TimeSpan.FromHours(2);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(effectiveTimeout);
        var stdout = onProgress is null
            ? process.StandardOutput.ReadToEndAsync(timeoutCts.Token)
            : PumpProgressAsync(process.StandardOutput, progressDuration, onProgress, timeoutCts.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeoutCts.Token);
        try
        {
            await Task.WhenAll(
                    process.WaitForExitAsync(timeoutCts.Token),
                    stdout,
                    stderr)
                .ConfigureAwait(false);
            if (onProgress is not null && process.ExitCode == 0)
            {
                onProgress(100);
            }
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            await WaitExitAsync(process).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException(
                $"{Path.GetFileName(fileName)} не завершился за "
                + $"{effectiveTimeout.TotalMinutes:0} мин.");
        }
        catch (Exception)
        {
            TryKill(process);
            await WaitExitAsync(process).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (!process.HasExited)
            {
                TryKill(process);
                await WaitExitAsync(process).ConfigureAwait(false);
            }
        }

        if (process.ExitCode != 0)
        {
            var message = (await stderr.ConfigureAwait(false)).Trim();
            if (message.Length > 800)
            {
                message = message[^800..];
            }

            if (message.Length == 0)
            {
                message = (await stdout.ConfigureAwait(false)).Trim();
            }

            throw new InvalidOperationException(
                $"{Path.GetFileName(fileName)} завершился с кодом {process.ExitCode}."
                + (message.Length > 0 ? "\n" + message : string.Empty));
        }
    }

    private static async Task<string> PumpProgressAsync(
        StreamReader reader,
        TimeSpan? duration,
        Action<double> report,
        CancellationToken cancellationToken)
    {
        var buffer = new StringBuilder();
        var lastPercent = -1.0;
        var lastReport = Stopwatch.StartNew();
        string? line;
        while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is not null)
        {
            buffer.AppendLine(line);
            if (line == "progress=end")
            {
                report(100);
                continue;
            }

            double? seconds = null;
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                && long.TryParse(line[12..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var microseconds))
            {
                seconds = microseconds / 1_000_000.0;
            }
            else if (line.StartsWith("out_time_ms=", StringComparison.Ordinal)
                     && long.TryParse(line[12..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var millis))
            {
                seconds = millis / 1_000_000.0;
            }
            else if (line.StartsWith("out_time=", StringComparison.Ordinal)
                     && TimeSpan.TryParse(line[9..], CultureInfo.InvariantCulture, out var time))
            {
                seconds = time.TotalSeconds;
            }

            if (seconds is { } value && duration is { TotalSeconds: > 0 } total)
            {
                var percent = Math.Clamp(value / total.TotalSeconds * 100, 0, 99.5);
                if (percent >= lastPercent + 1 || lastReport.ElapsedMilliseconds >= 300)
                {
                    lastPercent = percent;
                    lastReport.Restart();
                    report(percent);
                }
            }
        }

        return buffer.ToString();
    }

    private async Task<TimeSpan?> ProbeDurationAsync(string ffmpeg, string input)
    {
        if (_durationCache.TryGetValue(input, out var cached))
        {
            return cached;
        }

        TimeSpan? result = null;
        var completed = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var startInfo = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8,
            };
            startInfo.ArgumentList.Add("-hide_banner");
            startInfo.ArgumentList.Add("-nostdin");
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(input);
            using var process = Process.Start(startInfo);
            if (process is not null)
            {
                using var job = JobObject.TryAssign(process);
                var stderr = await process.StandardError
                    .ReadToEndAsync(timeout.Token)
                    .ConfigureAwait(false);
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                var match = DurationRegex.Match(stderr);
                if (match.Success
                    && int.TryParse(match.Groups[1].Value, out var hours)
                    && int.TryParse(match.Groups[2].Value, out var minutes)
                    && double.TryParse(match.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                {
                    result = TimeSpan.FromHours(hours)
                             + TimeSpan.FromMinutes(minutes)
                             + TimeSpan.FromSeconds(seconds);
                }
            }

            completed = true;
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            result = null;
            completed = true;
        }

        if (completed)
        {
            _durationCache[input] = result;
        }

        return result;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            // Already exited.
        }
    }

    private static async Task WaitExitAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best effort.
        }
    }

    private static void EnsureProduced(string output)
    {
        if (!File.Exists(output))
        {
            throw new InvalidOperationException("Инструмент не создал файл результата.");
        }

        if (new FileInfo(output).Length == 0)
        {
            TryDelete(output);
            throw new InvalidOperationException("Инструмент создал пустой файл результата.");
        }
    }

    private static bool CanDelete(string path)
    {
        var handle = CreateFileW(
            path,
            DeleteAccess,
            ShareReadWriteDelete,
            IntPtr.Zero,
            OpenExisting,
            FileAttributeNormal,
            IntPtr.Zero);
        if (handle == new IntPtr(-1))
        {
            var error = Marshal.GetLastWin32Error();
            // Sharing/lock violation means someone keeps the file open without
            // FILE_SHARE_DELETE. Access denied means waiting will not help.
            return error is 2 or 3 or 5;
        }

        CloseHandle(handle);
        return true;
    }

    private const uint DeleteAccess = 0x00010000;
    private const uint ShareReadWriteDelete = 0x00000007;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x80;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static bool TryResolveShortcut(string path, out string target)
    {
        target = string.Empty;
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(path))
        {
            return false;
        }

        object? shell = null;
        object? shortcut = null;
        try
        {
            var shellType = Type.GetTypeFromCLSID(
                new Guid("72C24DD5-D70A-438B-8A42-98424B88AFB8"));
            if (shellType is null)
            {
                return false;
            }

            shell = Activator.CreateInstance(shellType);
            if (shell is null)
            {
                return false;
            }

            shortcut = shellType.InvokeMember(
                "CreateShortcut",
                BindingFlags.InvokeMethod,
                null,
                shell,
                new object[] { path });
            if (shortcut is null)
            {
                return false;
            }

            var value = shortcut.GetType().InvokeMember(
                "TargetPath",
                BindingFlags.GetProperty,
                null,
                shortcut,
                null) as string;
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            value = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"').Trim());
            if (value.Length >= 2 && value[0] == '\\' && value[1] != '\\' && !Path.IsPathRooted(value[1..]))
            {
                // Windows shortcuts may store drive-relative paths like \folder\file.
                value = (Path.GetPathRoot(path) ?? string.Empty) + value.TrimStart('\\');
            }

            if (!Path.IsPathRooted(value))
            {
                value = Path.GetFullPath(
                    Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, value));
            }

            target = value;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            try
            {
                if (shortcut is not null && System.Runtime.InteropServices.Marshal.IsComObject(shortcut))
                {
                    System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut);
                }
            }
            catch (Exception)
            {
                // COM release is best-effort.
            }

            try
            {
                if (shell is not null && System.Runtime.InteropServices.Marshal.IsComObject(shell))
                {
                    System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
                }
            }
            catch (Exception)
            {
                // COM release is best-effort.
            }
        }
    }

    private static void Reveal(string path)
    {
        try
        {
            var explorer = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "explorer.exe");
            if (Directory.Exists(path))
            {
                using var process = Process.Start(new ProcessStartInfo(explorer)
                {
                    UseShellExecute = true,
                    ArgumentList = { path },
                });
                return;
            }

            using var select = Process.Start(new ProcessStartInfo(explorer)
            {
                UseShellExecute = true,
                Arguments = $"/select,\"{path}\"",
            });
        }
        catch (Exception)
        {
            // Opening Explorer is best-effort.
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            var attributes = File.GetAttributes(directory);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }

    private static bool IsInside(string candidate, string parent)
    {
        try
        {
            var fullCandidate = Path.GetFullPath(candidate)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullParent = Path.GetFullPath(parent)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return fullCandidate.StartsWith(
                fullParent + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private sealed class JobObject : IDisposable
    {
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x2000;

        private IntPtr _handle;

        private JobObject(IntPtr handle)
        {
            _handle = handle;
        }

        public static JobObject? TryAssign(Process process)
        {
            var handle = CreateJobObject(IntPtr.Zero, null);
            if (handle == IntPtr.Zero)
            {
                return null;
            }

            var info = new JobObjectExtendedLimitInformationData();
            info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
            var size = (uint)Marshal.SizeOf<JobObjectExtendedLimitInformationData>();
            if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ref info, size)
                || !AssignProcessToJobObject(handle, process.Handle))
            {
                CloseHandle(handle);
                return null;
            }

            return new JobObject(handle);
        }

        public void Dispose()
        {
            if (_handle == IntPtr.Zero)
            {
                return;
            }

            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformationData
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCountersData
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformationData
        {
            public JobObjectBasicLimitInformationData BasicLimitInformation;
            public IoCountersData IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr securityAttributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(
            IntPtr job,
            int infoClass,
            ref JobObjectExtendedLimitInformationData info,
            uint infoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}


