using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed class StorageCategory : ObservableObject
{
    private bool _isSelected;
    private long _bytes;
    private double _sharePercent;

    public StorageCategory(string key, string title, string description)
    {
        Key = key;
        Title = title;
        Description = description;
    }

    public string Key { get; }
    public string Title { get; }
    public string Description { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    public long Bytes
    {
        get => _bytes;
        set
        {
            if (Set(ref _bytes, value))
            {
                OnPropertyChanged(nameof(SizeText));
            }
        }
    }

    public double SharePercent
    {
        get => _sharePercent;
        set => Set(ref _sharePercent, Math.Clamp(value, 0, 100));
    }

    public string SizeText => FormatSize(Bytes);

    internal static string FormatSize(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 Б";
        }

        string[] units = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return value >= 100
            ? $"{value:0} {units[unit]}"
            : value >= 10
                ? $"{value:0.0} {units[unit]}"
                : $"{value:0.00} {units[unit]}";
    }
}

public sealed class StorageLimitOption : ObservableObject
{
    private bool _isSelected;

    public StorageLimitOption(int gb)
    {
        Gb = gb;
        Label = gb == 1 ? "1 ГБ" : $"{gb} ГБ";
    }

    public int Gb { get; }
    public string Label { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }
}

public sealed class StorageViewModel : ObservableObject
{
    private static readonly int[] LimitChoices = { 1, 2, 4, 6, 10 };
    private static readonly string DataDir = AppPaths.DataDir;
    private static readonly string CacheDir = Path.Combine(DataDir, "cache");
    private static readonly string TracksDir = Path.Combine(CacheDir, "music");
    private static readonly string CoversDir = Path.Combine(CacheDir, "covers");
    private static readonly string ProfileCoversDir = Path.Combine(DataDir, "covers");
    private static readonly string PlaylistCoversDir = Path.Combine(DataDir, "playlist-covers");
    private static readonly string ModsDir = Path.Combine(DataDir, "mods");
    private static readonly string CoopDir = Path.Combine(DataDir, "coop");
    private static readonly string ResultsDir = Path.Combine(DataDir, "results");
    private static readonly string UpdatesDir = Path.Combine(DataDir, "updates");

    private readonly AppSettings _settings;
    private bool _isBusy;
    private string _statusText = string.Empty;
    private long _totalBytes;
    private long _tracksBytes;
    private int _limitGb;
    private int _refreshGeneration;
    private CancellationTokenSource? _refreshCts;
    private DateTime _lastRefreshUtc = DateTime.MinValue;

    public StorageViewModel(AppSettings settings)
    {
        _settings = settings;
        _limitGb = settings.MusicCacheLimitGb is 1 or 2 or 4 or 6 or 10
            ? settings.MusicCacheLimitGb
            : 2;
        if (settings.MusicCacheLimitGb != _limitGb)
        {
            settings.MusicCacheLimitGb = _limitGb;
            SettingsStore.Save(settings);
        }

        VkMusicService.SetPlaybackCacheLimit(LimitBytes);

        Categories = new ObservableCollection<StorageCategory>
        {
            new("tracks", "Треки", "Кэш прослушанных треков"),
            new("covers", "Обложки", "Обложки треков, плейлистов и профилей"),
            new("mods", "Моды", "Библиотека установленных модов"),
            new("coop", "Кооп-моды", "Файлы кооперативных модов"),
            new("other", "Прочее", "Временные файлы, обновления и результаты"),
        };

        LimitOptions = new ObservableCollection<StorageLimitOption>(
            LimitChoices.Select(gb => new StorageLimitOption(gb)));
        UpdateLimitOptions();

        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync(force: true));
        ClearSelectedCommand = new AsyncRelayCommand(ClearSelectedAsync);
        OpenFolderCommand = new RelayCommand(OpenFolder);
        SelectLimitCommand = new AsyncRelayCommand(SelectLimitAsync);
        // Скан кэша запускается при входе в раздел, а не на старте приложения.
    }

    public ObservableCollection<StorageCategory> Categories { get; }
    public ObservableCollection<StorageLimitOption> LimitOptions { get; }
    public ICommand RefreshCommand { get; }
    public ICommand ClearSelectedCommand { get; }
    public ICommand OpenFolderCommand { get; }
    public ICommand SelectLimitCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(ShowSkeleton));
            }
        }
    }

    public bool ShowSkeleton => IsBusy && TotalBytes == 0;

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public long TotalBytes
    {
        get => _totalBytes;
        private set
        {
            if (Set(ref _totalBytes, value))
            {
                OnPropertyChanged(nameof(TotalText));
                OnPropertyChanged(nameof(TotalBadgeText));
                OnPropertyChanged(nameof(ShowSkeleton));
            }
        }
    }

    public long TracksBytes
    {
        get => _tracksBytes;
        private set
        {
            if (Set(ref _tracksBytes, value))
            {
                OnPropertyChanged(nameof(TracksText));
                OnPropertyChanged(nameof(UsagePercent));
                OnPropertyChanged(nameof(UsageText));
                OnPropertyChanged(nameof(IsNearLimit));
                OnPropertyChanged(nameof(RingCaption));
            }
        }
    }

    public long LimitBytes => _limitGb * 1024L * 1024L * 1024L;
    public string TotalText => StorageCategory.FormatSize(TotalBytes);
    public string TotalBadgeText => $"Всего: {TotalText}";
    public string TracksText => StorageCategory.FormatSize(TracksBytes);
    public string LimitText => $"из {_limitGb} ГБ";
    public double UsagePercent => LimitBytes <= 0
        ? 0
        : Math.Clamp(TracksBytes * 100.0 / LimitBytes, 0, 100);
    public string UsageText => $"{UsagePercent:0}%";
    public bool IsNearLimit => UsagePercent >= 85;
    public string RingCaption => IsNearLimit ? "Почти заполнено" : "Аудиокэш";

    public async Task RefreshAsync(bool force = false)
    {
        if (IsBusy && !force)
        {
            return;
        }

        if (!force && DateTime.UtcNow - _lastRefreshUtc < TimeSpan.FromSeconds(10))
        {
            // Не пересканируем весь кэш при каждом быстром возврате в раздел.
            return;
        }

        var generation = ++_refreshGeneration;
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = new CancellationTokenSource();
        var token = _refreshCts.Token;
        IsBusy = true;
        StatusText = "Считаем занятое место…";
        try
        {
            var sizes = await Task.Run(() => CalculateSizes(token), token).ConfigureAwait(true);
            if (generation != _refreshGeneration)
            {
                return;
            }

            var total = 0L;
            foreach (var category in Categories)
            {
                category.Bytes = sizes.TryGetValue(category.Key, out var bytes) ? bytes : 0;
                total += category.Bytes;
            }

            TotalBytes = total;
            foreach (var category in Categories)
            {
                category.SharePercent = total > 0 ? category.Bytes * 100.0 / total : 0;
            }

            TracksBytes = Categories
                .FirstOrDefault(category => category.Key == "tracks")?.Bytes ?? 0;
            StatusText = $"Всего занято {TotalText}";
            _lastRefreshUtc = DateTime.UtcNow;
        }
        catch (OperationCanceledException)
        {
            // Новый запрос отменил предыдущий подсчёт.
        }
        catch (Exception ex)
        {
            StatusText = "Не удалось посчитать размер: " + ex.Message;
        }
        finally
        {
            if (generation == _refreshGeneration)
            {
                IsBusy = false;
                _refreshCts?.Dispose();
                _refreshCts = null;
            }
        }
    }

    private async Task SelectLimitAsync(object? parameter)
    {
        if (parameter is not StorageLimitOption option || option.Gb == _limitGb)
        {
            return;
        }

        _limitGb = option.Gb;
        _settings.MusicCacheLimitGb = _limitGb;
        SettingsStore.Save(_settings);
        VkMusicService.SetPlaybackCacheLimit(LimitBytes);
        UpdateLimitOptions();
        OnPropertyChanged(nameof(LimitText));
        OnPropertyChanged(nameof(UsagePercent));
        OnPropertyChanged(nameof(UsageText));
        OnPropertyChanged(nameof(IsNearLimit));
        OnPropertyChanged(nameof(RingCaption));
        StatusText = $"Лимит аудиокэша: {_limitGb} ГБ. Проверяем место…";

        await Task.Run(() => VkMusicService.PrunePlaybackCache()).ConfigureAwait(true);
        await RefreshAsync(force: true).ConfigureAwait(true);
    }

    private void UpdateLimitOptions()
    {
        foreach (var option in LimitOptions)
        {
            option.IsSelected = option.Gb == _limitGb;
        }
    }

    private async Task ClearSelectedAsync()
    {
        var selected = Categories.Where(category => category.IsSelected).ToList();
        if (selected.Count == 0)
        {
            StatusText = "Отметьте, что нужно очистить.";
            return;
        }

        var answer = ZocMessageBox.Show(
            "Удалить выбранные данные? Это действие нельзя отменить.",
            "Очистка хранилища",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        IsBusy = true;
        StatusText = "Очищаем…";
        try
        {
            await Task.Run(() =>
            {
                foreach (var category in selected)
                {
                    ClearCategory(category.Key);
                }
            }).ConfigureAwait(true);

            IsBusy = false;
            await RefreshAsync(force: true).ConfigureAwait(true);
            StatusText = $"Готово. Сейчас занято {TotalText}.";
        }
        catch (Exception ex)
        {
            StatusText = "Ошибка очистки: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(DataDir)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusText = "Не удалось открыть папку: " + ex.Message;
        }
    }

    private static Dictionary<string, long> CalculateSizes(CancellationToken token)
    {
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var tracks = DirectorySize(TracksDir, token);
        var cacheCovers = DirectorySize(CoversDir, token);
        var covers = cacheCovers
                     + DirectorySize(ProfileCoversDir, token)
                     + DirectorySize(PlaylistCoversDir, token);
        var cacheTotal = DirectorySize(CacheDir, token);
        var other = Math.Max(0, cacheTotal - tracks - cacheCovers)
                    + DirectorySize(ResultsDir, token)
                    + DirectorySize(UpdatesDir, token);

        result["tracks"] = tracks;
        result["covers"] = covers;
        result["mods"] = DirectorySize(ModsDir, token);
        result["coop"] = DirectorySize(CoopDir, token);
        result["other"] = other;
        return result;
    }

    private static long DirectorySize(string path, CancellationToken token)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return 0;
            }

            long total = 0;
            var visited = 0;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                if ((visited++ & 127) == 0)
                {
                    token.ThrowIfCancellationRequested();
                }

                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (Exception)
                {
                    // File disappeared or is locked; skip it.
                }
            }

            return total;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static void ClearCategory(string key)
    {
        switch (key)
        {
            case "tracks":
                ClearDirectory(TracksDir);
                break;
            case "covers":
                ClearDirectory(CoversDir);
                // Пользовательские обложки игр лежат в data/covers как game_<hash>.* —
                // их не удаляем, чтобы не ломать сохранённые профили игр.
                ClearDirectoryExceptGameCovers(ProfileCoversDir);
                ClearDirectory(PlaylistCoversDir);
                break;
            case "mods":
                ClearDirectory(ModsDir);
                break;
            case "coop":
                ClearDirectory(CoopDir);
                break;
            case "other":
                ClearCacheExceptKnown();
                ClearDirectory(ResultsDir);
                ClearDirectory(UpdatesDir);
                break;
        }
    }

    private static void ClearDirectoryExceptGameCovers(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(path))
            {
                if (!Path.GetFileName(file).StartsWith("game_", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(file);
                }
            }

            foreach (var directory in Directory.EnumerateDirectories(path))
            {
                TryDeleteDirectory(directory);
            }
        }
        catch (Exception)
        {
            // Best-effort cleanup.
        }
    }

    private static void ClearDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(path))
            {
                TryDeleteFile(file);
            }

            foreach (var directory in Directory.EnumerateDirectories(path))
            {
                TryDeleteDirectory(directory);
            }
        }
        catch (Exception)
        {
            // Best-effort cleanup.
        }
    }

    private static void ClearCacheExceptKnown()
    {
        try
        {
            if (!Directory.Exists(CacheDir))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(CacheDir))
            {
                TryDeleteFile(file);
            }

            foreach (var directory in Directory.EnumerateDirectories(CacheDir))
            {
                var name = Path.GetFileName(directory);
                if (name.Equals("music", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("covers", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("webview2", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                TryDeleteDirectory(directory);
            }
        }
        catch (Exception)
        {
            // Best-effort cleanup.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // A playing track or a locked file can stay.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception)
        {
            // Best-effort cleanup.
        }
    }
}
