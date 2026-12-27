using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Zoc.App.Services;

namespace Zoc.App.ViewModels;

public sealed class NetworkProcessRow : ObservableObject
{
    private double _downBytesPerSecond;
    private double _upBytesPerSecond;
    private double _peakDownBytesPerSecond;
    private double _peakUpBytesPerSecond;
    private string _name;
    private string _path;
    private ImageSource? _icon;
    private bool _iconLoading;

    public NetworkProcessRow(int pid, string name, string path)
    {
        Pid = pid;
        _name = name;
        _path = path;
        QueueIconLoad();
    }

    public int Pid { get; }

    public string Name
    {
        get => _name;
        private set => Set(ref _name, value);
    }

    public string Path
    {
        get => _path;
        private set => Set(ref _path, value);
    }

    public ImageSource? Icon
    {
        get => _icon;
        private set => Set(ref _icon, value);
    }


    public double DownBytesPerSecond
    {
        get => _downBytesPerSecond;
        set
        {
            if (Set(ref _downBytesPerSecond, value))
            {
                OnPropertyChanged(nameof(DownText));
                OnPropertyChanged(nameof(TotalBytesPerSecond));
            }
        }
    }

    public double UpBytesPerSecond
    {
        get => _upBytesPerSecond;
        set
        {
            if (Set(ref _upBytesPerSecond, value))
            {
                OnPropertyChanged(nameof(UpText));
                OnPropertyChanged(nameof(TotalBytesPerSecond));
            }
        }
    }

    /// <summary>Максимальная скорость загрузки за текущий запуск ZOC.</summary>
    public double PeakDownBytesPerSecond
    {
        get => _peakDownBytesPerSecond;
        private set
        {
            if (Set(ref _peakDownBytesPerSecond, value))
            {
                OnPropertyChanged(nameof(PeakDownText));
            }
        }
    }

    /// <summary>Максимальная скорость отдачи за текущий запуск ZOC.</summary>
    public double PeakUpBytesPerSecond
    {
        get => _peakUpBytesPerSecond;
        private set
        {
            if (Set(ref _peakUpBytesPerSecond, value))
            {
                OnPropertyChanged(nameof(PeakUpText));
            }
        }
    }

    public string DownText => FormatRate(_downBytesPerSecond);
    public string UpText => FormatRate(_upBytesPerSecond);
    public string PeakDownText => FormatRate(_peakDownBytesPerSecond);
    public string PeakUpText => FormatRate(_peakUpBytesPerSecond);
    public double TotalBytesPerSecond => _downBytesPerSecond + _upBytesPerSecond;
    public string PidText => Pid.ToString();
    public string ToolTip => string.IsNullOrWhiteSpace(Path) ? Name : Path;

    public void Update(double down, double up)
    {
        // Обновляем обе скорости пакетно, чтобы live-сортировка не
        // пересчитывалась дважды на строку за тик.
        var downChanged = false;
        var upChanged = false;
        if (Math.Abs(_downBytesPerSecond - down) > 0.0001)
        {
            _downBytesPerSecond = down;
            downChanged = true;
            OnPropertyChanged(nameof(DownBytesPerSecond));
            OnPropertyChanged(nameof(DownText));
        }

        if (Math.Abs(_upBytesPerSecond - up) > 0.0001)
        {
            _upBytesPerSecond = up;
            upChanged = true;
            OnPropertyChanged(nameof(UpBytesPerSecond));
            OnPropertyChanged(nameof(UpText));
        }

        if (downChanged || upChanged)
        {
            OnPropertyChanged(nameof(TotalBytesPerSecond));
        }

        if (down > _peakDownBytesPerSecond)
        {
            PeakDownBytesPerSecond = down;
        }

        if (up > _peakUpBytesPerSecond)
        {
            PeakUpBytesPerSecond = up;
        }

    }

    public void UpdateMeta(string name, string path)
    {
        var pathChanged = !string.Equals(_path, path, StringComparison.OrdinalIgnoreCase);
        Name = name;
        Path = path;
        OnPropertyChanged(nameof(ToolTip));

        if (pathChanged)
        {
            _iconLoading = false;
            QueueIconLoad();
        }
    }

    private void QueueIconLoad()
    {
        if (_iconLoading)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(_path))
        {
            Icon = ProcessIconService.Fallback;
            return;
        }

        _iconLoading = true;
        var path = _path;
        _ = Task.Run(() =>
        {
            var icon = ProcessIconService.Get(path);
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return;
            }

            dispatcher.BeginInvoke(new Action(() => Icon = icon));
        });
    }

    public static string FormatRate(double bytesPerSecond)
    {
        if (bytesPerSecond < 1)
        {
            return "0 Б/с";
        }

        if (bytesPerSecond < 1024)
        {
            return $"{bytesPerSecond:F0} Б/с";
        }

        if (bytesPerSecond < 1024d * 1024)
        {
            return $"{bytesPerSecond / 1024:F1} КБ/с";
        }

        return $"{bytesPerSecond / (1024d * 1024):F2} МБ/с";
    }
}
