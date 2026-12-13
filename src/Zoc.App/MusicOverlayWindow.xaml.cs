using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Zoc.App.Controls;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class MusicOverlayWindow : Window
{
    private readonly MusicPlayerViewModel _player;
    private bool _hideRequested;
    private bool _spectrumEnabled;
    private bool _positionInitialized;
    private bool _resizing;
    private bool _compact;
    private string _resizeEdge = string.Empty;
    private Point _resizeStartCursor;
    private Rect _resizeStartBounds;
    private const double ExpandedWidth = 400;
    private const double CompactWidth = 320;

    public MusicOverlayWindow(MusicViewModel music)
    {
        InitializeComponent();
        _player = music.Player;
        DataContext = music;

        // Автоматическое сворачивание в компактный режим отключено:
        // оверлей всегда остаётся в полном размере.
        CompactShell.Visibility = Visibility.Collapsed;

        Loaded += Window_Loaded;
        Closed += Window_Closed;
    }

    public void Toggle()
    {
        if (IsVisible && !_hideRequested)
        {
            HideOverlay();
        }
        else
        {
            ShowOverlay();
        }
    }

    public void ShowOverlay()
    {
        _hideRequested = false;
        EnableSpectrum();

        if (!IsVisible)
        {
            Show();
        }

        if (!_positionInitialized)
        {
            PositionWindow();
            _positionInitialized = true;
        }

        ShellShift.Y = -10;
        Shell.BeginAnimation(OpacityProperty, null);
        Shell.Opacity = 0;
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        Shell.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        ShellShift.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        ResetCompactTimer();
    }

    public void HideOverlay()
    {
        if (!IsVisible || _hideRequested)
        {
            return;
        }

        _hideRequested = true;
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(Shell.Opacity, 0, TimeSpan.FromMilliseconds(130))
        {
            EasingFunction = ease,
        };
        fade.Completed += (_, _) =>
        {
            if (!_hideRequested)
            {
                return;
            }

            Hide();
            DisableSpectrum();
        };
        Shell.BeginAnimation(OpacityProperty, fade);
        ShellShift.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(ShellShift.Y, -10, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = ease,
            });
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        EnableSpectrum();
        if (!_positionInitialized)
        {
            PositionWindow();
            _positionInitialized = true;
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        DisableSpectrum();
    }

    private void PositionWindow()
    {
        var work = SystemParameters.WorkArea;
        var width = ActualWidth > 0 ? ActualWidth : Width;
        Left = Math.Round(work.Left + (work.Width - width) / 2);
        Top = Math.Round(work.Top + 10);
    }

    private Point CursorPoint(Point local)
    {
        var screen = PointToScreen(local);
        var dpi = VisualTreeHelper.GetDpi(this);
        return new Point(screen.X / dpi.DpiScaleX, screen.Y / dpi.DpiScaleY);
    }

    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var source = e.OriginalSource as DependencyObject;
        if (IsResizeHandle(source) || IsInteractive(source))
        {
            return;
        }

        try
        {
            Activate();
            DragMove();
            _positionInitialized = true;
        }
        catch (InvalidOperationException)
        {
            // Перетаскивание уже завершено или окно ещё не готово.
        }

        e.Handled = true;
    }

    private static bool IsResizeHandle(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is FrameworkElement { Tag: string tag }
                && tag is "L" or "R" or "T" or "B" or "TL" or "TR" or "BL" or "BR")
            {
                return true;
            }

            element = VisualTreeHelper.GetParent(element);
        }

        return false;
    }

    private static bool IsInteractive(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is ButtonBase or Slider or TextBoxBase or ScrollBar or Thumb
                or AudioWaveform or HorizontalDotVolume or SpectrumSeekBar or WaveSeekBar
                or MinimalSeekBar or SnakeSeekBar)
            {
                return true;
            }

            if (element is Border { Tag: Slider })
            {
                return true;
            }

            element = element is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }

        return false;
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || IsWheelTarget(e.OriginalSource as DependencyObject))
        {
            return;
        }

        _player.AdjustVolume(Math.Sign(e.Delta) * 2);
        e.Handled = true;
    }

    private static bool IsWheelTarget(DependencyObject? element)
    {
        while (element is not null)
        {
            if (element is HorizontalDotVolume or Slider or AudioWaveform
                or SpectrumSeekBar or WaveSeekBar or MinimalSeekBar or SnakeSeekBar
                || element is Border { Tag: Slider })
            {
                return true;
            }

            element = element is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }

        return false;
    }

    private void Shell_MouseEnter(object sender, MouseEventArgs e)
    {
        ResetCompactTimer();
        ExitCompactMode();
    }

    private void Shell_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_compact)
        {
            ResetCompactTimer();
        }
    }

    private void Shell_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_resizing)
        {
            ResetCompactTimer();
        }
    }

    private void CompactShell_MouseEnter(object sender, MouseEventArgs e)
    {
        ExitCompactMode();
        ResetCompactTimer();
    }

    private void ResetCompactTimer()
    {
        // Автосворачивание отключено.
    }

    private void EnterCompactMode()
    {
        if (!IsVisible || _compact || IsMouseOver || _resizing)
        {
            return;
        }

        _compact = true;
        MinWidth = CompactWidth;
        MinHeight = 64;
        CompactShell.Visibility = Visibility.Visible;
        CompactShell.Opacity = 0;
        Animate(CompactShell, UIElement.OpacityProperty, 0, 1, 220);
        var targetLeft = Left + (ExpandedWidth - CompactWidth) / 2;
        AnimateWindowWidth(CompactWidth, targetLeft);
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
        };
        fade.Completed += (_, _) =>
        {
            if (_compact)
            {
                Shell.Visibility = Visibility.Collapsed;
            }
        };
        Shell.BeginAnimation(OpacityProperty, fade);
        _positionInitialized = true;
    }

    private void ExitCompactMode()
    {
        if (!_compact)
        {
            return;
        }

        _compact = false;
        MinWidth = 360;
        MinHeight = 168;
        Shell.Visibility = Visibility.Visible;
        Shell.Opacity = 0;
        Animate(Shell, UIElement.OpacityProperty, 0, 1, 240);
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(120))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
        };
        fade.Completed += (_, _) =>
        {
            if (!_compact)
            {
                CompactShell.Visibility = Visibility.Collapsed;
            }
        };
        CompactShell.BeginAnimation(OpacityProperty, fade);
        var targetLeft = Left - (ExpandedWidth - CompactWidth) / 2;
        AnimateWindowWidth(ExpandedWidth, targetLeft);
        _positionInitialized = true;
    }

    private void AnimateWindowWidth(double width, double left)
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var startWidth = ActualWidth > 0 ? ActualWidth : Width;
        var startLeft = Left;
        Width = width;
        Left = left;
        BeginAnimation(
            WidthProperty,
            new DoubleAnimation(startWidth, width, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            });
        BeginAnimation(
            LeftProperty,
            new DoubleAnimation(startLeft, left, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop,
            });
    }

    private static void Animate(
        UIElement element,
        DependencyProperty property,
        double from,
        double to,
        int milliseconds)
    {
        element.BeginAnimation(
            property,
            new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(milliseconds))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            });
    }

    private bool _overlayVolumeDragging;

    private void OverlayVolume_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border border)
        {
            return;
        }

        _overlayVolumeDragging = true;
        border.CaptureMouse();
        SetOverlayVolume(border, e.GetPosition(border));
        e.Handled = true;
    }

    private void OverlayVolume_MouseMove(object sender, MouseEventArgs e)
    {
        if (_overlayVolumeDragging && sender is Border border)
        {
            SetOverlayVolume(border, e.GetPosition(border));
            e.Handled = true;
        }
    }

    private void OverlayVolume_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _overlayVolumeDragging = false;
        if (sender is Border border)
        {
            border.ReleaseMouseCapture();
        }

        e.Handled = true;
    }

    private void SetOverlayVolume(Border border, Point point)
    {
        if (border.ActualWidth <= 0)
        {
            return;
        }

        _player.Volume = Math.Clamp(point.X / border.ActualWidth, 0, 1) * 100;
    }

    private void Resize_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed
            || sender is not FrameworkElement { Tag: string edge } handle)
        {
            return;
        }

        if (SizeToContent != SizeToContent.Manual)
        {
            SizeToContent = SizeToContent.Manual;
            if (ActualWidth > 0)
            {
                Width = ActualWidth;
            }

            if (ActualHeight > 0)
            {
                Height = ActualHeight;
            }
        }

        _resizing = true;
        _resizeEdge = edge;
        _resizeStartBounds = new Rect(Left, Top, Width, Height);
        _resizeStartCursor = CursorPoint(e.GetPosition(this));
        handle.CaptureMouse();
        e.Handled = true;
    }

    private void Resize_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_resizing || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        var cursor = CursorPoint(e.GetPosition(this));
        var dx = cursor.X - _resizeStartCursor.X;
        var dy = cursor.Y - _resizeStartCursor.Y;
        var left = _resizeStartBounds.Left;
        var top = _resizeStartBounds.Top;
        var width = _resizeStartBounds.Width;
        var height = _resizeStartBounds.Height;
        var minHeight = MinHeight > 0 ? MinHeight : 168;
        var minWidth = MinWidth > 0 ? MinWidth : 560;

        if (_resizeEdge.Contains('L'))
        {
            width -= dx;
            left += dx;
            if (width < minWidth)
            {
                left -= minWidth - width;
                width = minWidth;
            }
        }
        else if (_resizeEdge.Contains('R'))
        {
            width = Math.Max(minWidth, width + dx);
        }

        if (_resizeEdge.Contains('T'))
        {
            height -= dy;
            top += dy;
            if (height < minHeight)
            {
                top -= minHeight - height;
                height = minHeight;
            }
        }
        else if (_resizeEdge.Contains('B'))
        {
            height = Math.Max(minHeight, height + dy);
        }

        Left = Math.Round(left);
        Top = Math.Round(top);
        Width = Math.Round(width);
        Height = Math.Round(height);
        _positionInitialized = true;
        e.Handled = true;
    }

    private void Resize_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _resizing = false;
        _resizeEdge = string.Empty;
        if (sender is FrameworkElement handle)
        {
            handle.ReleaseMouseCapture();
        }

        e.Handled = true;
    }

    private void Resize_LostCapture(object sender, MouseEventArgs e)
    {
        _resizing = false;
        _resizeEdge = string.Empty;
    }

    private void EnableSpectrum()
    {
        if (_spectrumEnabled)
        {
            return;
        }

        _spectrumEnabled = true;
        _player.EnableSpectrum();
    }

    private void DisableSpectrum()
    {
        if (!_spectrumEnabled)
        {
            return;
        }

        _spectrumEnabled = false;
        _player.DisableSpectrum();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        if (PlaylistPopup.IsOpen)
        {
            PlaylistPopup.IsOpen = false;
        }
        else
        {
            HideOverlay();
        }

        e.Handled = true;
    }

    private void Hide_Click(object sender, RoutedEventArgs e) => HideOverlay();

    private void Waveform_SeekStart(object sender, MouseButtonEventArgs e) => _player.BeginSeek();

    private void Waveform_SeekEnd(object sender, MouseButtonEventArgs e) => _player.EndSeek();

    private void Waveform_LostMouseCapture(object sender, MouseEventArgs e) => _player.EndSeek();

    private void Playlist_Click(object sender, RoutedEventArgs e)
    {
        _ = _player.Owner.AddToPlaylistAsync(_player.Current);
    }

    private void Artist_Click(object sender, RoutedEventArgs e)
    {
        if (_player.Current is { } track)
        {
            _player.Owner.OpenArtistCommand.Execute(track);
        }

        HideOverlay();
        e.Handled = true;
    }

    private void PlaylistItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: VkPlaylist playlist })
        {
            _ = _player.AddToPlaylistAsync(playlist);
        }

        PlaylistPopup.IsOpen = false;
        e.Handled = true;
    }

}

