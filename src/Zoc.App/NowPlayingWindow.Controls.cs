using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class NowPlayingWindow : UserControl
{
    private async Task<string?> ExecuteVideoScriptAsync(string script)
    {
        if (!_videoInitialized || VideoBackground.CoreWebView2 is null)
        {
            return null;
        }

        try
        {
            return await VideoBackground.CoreWebView2
                .ExecuteScriptAsync(script)
                .ConfigureAwait(true);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void DisableVideo(bool keepStatus = false, bool discardPage = true)
    {
        _videoActive = false;
        _videoPausedForHostInactive = false;
        _videoGeneration++;
        _videoSearchCts?.Cancel();
        _videoSearchCts?.Dispose();
        _videoSearchCts = null;
        _videoPrefetchCts?.Cancel();
        _videoSyncTimer.Stop();
        StopVideoBusy();
        if (!keepStatus)
        {
            VideoStatusHost.Visibility = Visibility.Collapsed;
            _videoStatusTimer.Stop();
        }
        HideVideoSurface();
        VideoChromeMask.Visibility = Visibility.Collapsed;
        VideoGlyph.Stroke = TryFindResource("MutedBrush") as Brush ?? VideoGlyph.Stroke;
        _ = ExecuteVideoScriptAsync(
            "(function(){try{if(window.__zocScrubOff){window.__zocScrubOff();}}catch(e){}})()");
        if (discardPage)
        {
            _videoId = null;
            _videoTrackKey = null;
            _videoPageReady = false;
            _videoNavigationId = 0;
                try
            {
                VideoBackground.CoreWebView2?.Navigate("about:blank");
            }
            catch (Exception)
            {
                // WebView2 уже мог быть закрыт.
            }
        }
        else
        {
            _ = ExecuteVideoScriptAsync(
                "(function(){var v=document.querySelector('video');if(v){v.pause();}})()");
        }

        UpdateLiveBackgroundState();
        UpdateVinylRendering();
    }

    private void VideoQuality_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string quality })
        {
            return;
        }

        _videoQuality = NormalizeVideoQuality(quality);
        _player.Owner.Settings.NowPlayingVideoQuality = _videoQuality;
        _player.Owner.SaveSettings();
        UpdateVideoQualityChecks();
        if (_videoActive)
        {
            _ = ApplyVideoQualityAsync();
        }
    }

    private void UpdateVideoQualityChecks()
    {
        VideoQuality360.IsChecked = _videoQuality == "medium";
        VideoQuality720.IsChecked = _videoQuality == "hd720";
        VideoQuality1080.IsChecked = _videoQuality == "hd1080";
    }

    private static string NormalizeVideoQuality(string? value) => value switch
    {
        "medium" => "medium",
        "hd1080" => "hd1080",
        "hd720" => "hd720",
        _ => "hd720",
    };

    private void ShowVideoStatus(string text)
    {
        VideoStatusText.Text = text;
        VideoStatusHost.Visibility = Visibility.Visible;
        _videoStatusTimer.Stop();
        _videoStatusTimer.Start();
    }

    private void BrightnessButton_MouseEnter(object sender, MouseEventArgs e)
    {
        _brightnessCloseTimer.Stop();
        BrightnessPopup.IsOpen = true;
    }

    private void BrightnessButton_MouseLeave(object sender, MouseEventArgs e)
    {
        _brightnessCloseTimer.Stop();
        _brightnessCloseTimer.Start();
    }

    private void BrightnessPopup_MouseEnter(object sender, MouseEventArgs e)
    {
        _brightnessCloseTimer.Stop();
    }

    private void BrightnessPopup_MouseLeave(object sender, MouseEventArgs e)
    {
        _brightnessCloseTimer.Stop();
        _brightnessCloseTimer.Start();
    }

    private void BrightnessButton_Click(object sender, RoutedEventArgs e)
    {
        _brightnessCloseTimer.Stop();
        BrightnessPopup.IsOpen = !BrightnessPopup.IsOpen;
    }

    private void Background_Click(object sender, RoutedEventArgs e)
    {
        var picker = new BackgroundPickerWindow(_player.Background)
        {
            Owner = Window.GetWindow(this),
        };
        LiveBackground.IsPaused = true;
        try
        {
            picker.ShowDialog();
        }
        finally
        {
            UpdateLiveBackgroundState();
        }
    }

    private void DragStrip_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed
            || Window.GetWindow(this) is not MainWindow host)
        {
            return;
        }

        var needsRestoreDrag = host.WindowState == WindowState.Maximized || host.IsMaximizedForOverlay;
        host.TitleBar_MouseLeftButtonDown(this, e);
        if (needsRestoreDrag && e.ClickCount != 2)
        {
            DragStrip.CaptureMouse();
        }

        e.Handled = true;
    }

    private void OnVinylRendering(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        if (_vinylLastTicks == 0)
        {
            _vinylLastTicks = now;
            return;
        }

        var dt = (now - _vinylLastTicks) / (double)Stopwatch.Frequency;
        // Ограничиваем пластинку ~60–70 FPS: на 144–240 Гц не крутим её
        // каждый кадр монитора, плавность при этом сохраняется.
        if (dt < 0.03)
        {
            return;
        }

        _vinylLastTicks = now;

        if (!IsVisible
            || IsHostMinimized
            || (!IsHostActive && _player.Background.PauseAnimationsWhenInactive)
            || !_player.Background.IsVinyl
            || !_player.IsCoverSurfaceVisible
            || _player.IsLyricsVisible
            || !_chromeShown)
        {
            _vinylVelocity = 0;
            StopVinylRendering();
            return;
        }

        // Плавный разгон при воспроизведении и плавное затухание на паузе.
        var target = _player.IsPlaying ? 24.0 : 0.0;
        var speed = _player.IsPlaying ? 7.0 : 4.0;
        var blend = 1.0 - Math.Exp(-dt * speed);
        _vinylVelocity += (target - _vinylVelocity) * blend;
        if (!_player.IsPlaying && Math.Abs(_vinylVelocity) < 0.05)
        {
            _vinylVelocity = 0;
            StopVinylRendering();
            return;
        }

        _vinylAngle = (_vinylAngle + _vinylVelocity * dt) % 360.0;
        VinylRotate.Angle = _vinylAngle;
    }

    private void DragStrip_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || !DragStrip.IsMouseCaptured)
        {
            return;
        }

        if (Window.GetWindow(this) is MainWindow host)
        {
            host.TitleBar_MouseMove(this, e);
            e.Handled = true;
        }
    }

    private void DragStrip_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (DragStrip.IsMouseCaptured)
        {
            DragStrip.ReleaseMouseCapture();
        }

        if (Window.GetWindow(this) is MainWindow host)
        {
            host.TitleBar_MouseLeftButtonUp(this, e);
        }

        e.Handled = true;
    }

    private void DragStrip_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow host)
        {
            host.CancelOverlayRestoreDrag();
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        AttachHostWindow();
        UpdateMaximizeGlyph();
        UpdatePlayerScale();
        UpdateKaraokePanelHeight();
        if (_videoActive)
        {
            PrefetchYouTubeVideo();
        }

        _player.EnsureLyricsLoaded();
        UpdateSpectrumState();

        if (!_vinylRendering)
        {
            UpdateVinylRendering();
        }
        UpdateLiveBackgroundState();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        PlayerContent.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, System.TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        PlayerContentShift.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(18, 0, System.TimeSpan.FromMilliseconds(340)) { EasingFunction = ease });

        // Если караоке уже было открыто в прошлый раз, при повторном
        // открытии окна список должен сразу встать на текущую строку.
        Dispatcher.BeginInvoke(
            new Action(() => RecenterCurrentLyric(animate: false)),
            DispatcherPriority.Render);
    }

    private void Queue_Click(object sender, RoutedEventArgs e) => ToggleQueuePanel();

    private void QueueList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space)
            || e.OriginalSource is ButtonBase)
        {
            return;
        }

        if (sender is ListBox { SelectedItem: VkAudioTrack track })
        {
            _player.PlayQueueItemCommand.Execute(track);
            e.Handled = true;
        }
    }

    private void QueueList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left
            || e.ClickCount > 1
            || IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (item?.DataContext is VkAudioTrack track)
        {
            _player.PlayQueueItemCommand.Execute(track);
            e.Handled = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match)
            {
                return match;
            }

            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return null;
    }

    private void Player_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MusicPlayerViewModel.IsPlaying))
        {
            UpdateLiveBackgroundState();
            UpdateVinylRendering();
            if (_videoActive)
            {
                _ = SetVideoPlaybackAsync(_player.IsPlaying);
            }

            Dispatcher.BeginInvoke(new Action(EnsurePlainLyricsScrollLoop), DispatcherPriority.Loaded);
        }
        else if (e.PropertyName is nameof(MusicPlayerViewModel.Current))
        {
            if (_videoActive)
            {
                PrefetchYouTubeVideo();
            }

            var current = _player.Current;
            if (current is null)
            {
                if (_karaokePanelOpen)
                {
                    SetKaraokeSettingsPanelOpen(false, animate: false);
                }

                if (_focusMode)
                {
                    // Трек пропал (сброс/остановка) — не оставляем пустой экран без интерфейса.
                    ExitFocusMode();
                }

                _videoRetryCount = 0;
                _videoProcessFailures = 0;
                if (_videoActive)
                {
                    SuspendVideoPlayback();
                }
            }
            else if (_videoActive
                     && (!_videoPageReady
                         || !string.Equals(
                             _videoTrackKey,
                             current.Key,
                             StringComparison.OrdinalIgnoreCase)))
            {
                _videoRetryCount = 0;
                _videoProcessFailures = 0;
                _ = LoadYouTubeVideoAsync();
            }
        }
        else if (e.PropertyName is nameof(MusicPlayerViewModel.IsCoverSurfaceVisible))
        {
            UpdateVinylRendering();
        }
        else if (e.PropertyName is nameof(MusicPlayerViewModel.ShowCoverColumn))
        {
            // Минимальный стиль: без левой колонки убираем отступ у правой, чтобы плеер был по центру.
            PlayerInfoColumn.Margin = _player.ShowCoverColumn ? new Thickness(36, 0, 0, 0) : new Thickness(0);
            UpdateQueueShiftImmediate();
        }
        else if (e.PropertyName is nameof(MusicPlayerViewModel.IsLyricsVisible))
        {
            if (!_player.IsLyricsVisible)
            {
                // Караоке скрыто — останавливаем прокрутку и таймеры, чтобы они
                // не работали вхолостую по скрытому тексту.
                StopLyricsScrollAnimation();
                StopPlainLyricsScrollLoop();
                _lyricsRecenterTimer.Stop();
                _wheelAccumulator = 0;
            }
            else
            {
                Dispatcher.BeginInvoke(new Action(EnsurePlainLyricsScrollLoop), DispatcherPriority.Loaded);
            }

            if (!_player.IsLyricsVisible && _focusMode)
            {
                // Караоке выключили в режиме «только фон» — возвращаем весь интерфейс,
                // чтобы не оставаться на пустом экране.
                ExitFocusMode();
            }
            else
            {
                UpdateFocusColumnLayout(animate: true);
            }

            UpdateVinylRendering();
        }
        else if (e.PropertyName is nameof(MusicPlayerViewModel.Speed))
        {
            if (_videoActive)
            {
                _ = SetVideoPlaybackAsync(_player.IsPlaying);
            }
        }
        else if (e.PropertyName is nameof(MusicPlayerViewModel.HasLyricsLines)
                 or nameof(MusicPlayerViewModel.LyricsText)
                 or nameof(MusicPlayerViewModel.HasPlainLyrics))
        {
            Dispatcher.BeginInvoke(new Action(EnsurePlainLyricsScrollLoop), DispatcherPriority.Loaded);
        }
        else if (e.PropertyName is nameof(MusicPlayerViewModel.PositionSeconds)
                 or nameof(MusicPlayerViewModel.DurationSeconds))
        {
            if (!_player.IsPlaying)
            {
                // Перемотка на паузе возвращает текст к позиции трека.
                _plainLyricsManualOffset = 0;
            }

            EnsurePlainLyricsScrollLoop();
        }
        else if (e.PropertyName is nameof(MusicPlayerViewModel.LyricsFontSize)
                 or nameof(MusicPlayerViewModel.LyricsPlainFontSize)
                 or nameof(MusicPlayerViewModel.LyricsLineSpacing)
                 or nameof(MusicPlayerViewModel.LyricsMaxWidth)
                 or nameof(MusicPlayerViewModel.LyricsFontFamily)
                 or nameof(MusicPlayerViewModel.LyricsTextAlignment)
                 or nameof(MusicPlayerViewModel.LyricsOffsetSeconds))
        {
            Dispatcher.BeginInvoke(
                new Action(RefreshLyricsLayoutAfterAppearanceChange),
                DispatcherPriority.Render);
        }
    }

    private void RefreshLyricsLayoutAfterAppearanceChange()
    {
        if (_player.LyricsLines.Count > 0)
        {
            RecenterCurrentLyric();
            return;
        }

        if (!_player.HasPlainLyrics)
        {
            return;
        }

        // Сменились шрифт, ширина, отступ или выравнивание — высота текста другая,
        // поэтому ручной сдвиг сбрасываем и заново привязываемся к позиции трека.
        _plainLyricsManualOffset = 0;
        EnsurePlainLyricsScrollLoop();
    }

    private void Background_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MusicBackgroundViewModel.IsVinyl))
        {
            UpdateVinylRendering();
        }
        else if (e.PropertyName is nameof(MusicBackgroundViewModel.ProgressAccentBrush))
        {
            UpdateKaraokeAccentResources();
        }
        else if (e.PropertyName is nameof(MusicBackgroundViewModel.PauseAnimationsWhenInactive))
        {
            UpdateSpectrumState();
            UpdateLiveBackgroundState();
            UpdateVinylRendering();
            SyncVideoHostActivity();
        }
    }

    /// <summary>Можно ли продолжать анимации, когда фокус у другого приложения.</summary>
    private bool AnimationsRunWhenInactive => !_player.Background.PauseAnimationsWhenInactive;

    private void UpdateLiveBackgroundState()
    {
        var paused = IsHostMinimized
                     || !IsVisible
                     || !_player.IsPlaying
                     || (!IsHostActive && !AnimationsRunWhenInactive)
                     || _videoSurfaceVisible;
        LiveBackground.IsPaused = paused;
        AnimatedBackground.IsPaused = paused;
    }

    private void UpdateVinylRendering()
    {
        var hostAllowed = IsHostActive || AnimationsRunWhenInactive;
        var shouldRender = IsLoaded
                           && IsVisible
                           && hostAllowed
                           && !IsHostMinimized
                           && _chromeShown
                           && !_player.IsLyricsVisible
                           && _player.Background.IsVinyl
                           && _player.IsCoverSurfaceVisible
                           && _player.IsPlaying;
        if (shouldRender)
        {
            if (!_vinylRendering)
            {
                _vinylLastTicks = 0;
                CompositionTarget.Rendering += OnVinylRendering;
                _vinylRendering = true;
            }
        }
        else if (!_player.IsPlaying
                 && _vinylVelocity > 0.05
                 && hostAllowed
                 && IsVisible
                 && !IsHostMinimized
                 && _player.IsCoverSurfaceVisible
                 && _chromeShown
                 && !_player.IsLyricsVisible)
        {
            // Даём пластинке плавно остановиться, затем снимаем обработчик.
            if (!_vinylRendering)
            {
                _vinylLastTicks = 0;
                CompositionTarget.Rendering += OnVinylRendering;
                _vinylRendering = true;
            }
        }
        else
        {
            StopVinylRendering();
        }
    }

    private void StopVinylRendering()
    {
        if (!_vinylRendering)
        {
            return;
        }

        CompositionTarget.Rendering -= OnVinylRendering;
        _vinylRendering = false;
        _vinylLastTicks = 0;
    }

    private void UpdatePlayerScale()
    {
        if (!IsLoaded)
        {
            return;
        }

        // Двухколоночный плеер: обложка 460 + отступ 36 + информация 500.
        var widthScale = ActualWidth >= 1500
            ? 0.98
            : ActualWidth >= 1250
                ? 0.90
                : ActualWidth >= 1050
                    ? 0.82
                    : ActualWidth >= 900
                        ? 0.72
                        : 0.60;
        // Если контент шире окна (например, караоке с широкой строкой), дополнительно уменьшаем масштаб под доступную ширину.
        var contentWidth = PlayerContent.ActualWidth > 0
            ? PlayerContent.ActualWidth
            : (_player.ShowCoverColumn ? _player.KaraokeAreaWidth + 36 : 0) + 500;
        var fitWidthScale = Math.Max(200, ActualWidth - 80) / Math.Max(1, contentWidth);
        widthScale = Math.Min(widthScale, Math.Max(0.4, fitWidthScale));
        var heightScale = ActualHeight >= 980
            ? 0.98
            : ActualHeight >= 840
                ? 0.90
                : ActualHeight >= 720
                    ? 0.82
                    : ActualHeight >= 620
                        ? 0.72
                        : 0.60;
        var scale = Math.Min(widthScale, heightScale);
        // Плеер всегда по центру окна, в том числе в уменьшенном окне.
        PlayerContent.VerticalAlignment = VerticalAlignment.Center;
        if (Math.Abs(PlayerScale.ScaleX - scale) < 0.001)
        {
            return;
        }

        PlayerScale.ScaleX = scale;
        PlayerScale.ScaleY = scale;
    }

    private void UpdateQueueShiftImmediate()
    {
        if (QueuePanel.Visibility != Visibility.Visible
            || _queueClosing
            || ActualWidth <= 0
            || PlayerContent.ActualWidth <= 0)
        {
            return;
        }

        var playerWidth = PlayerContent.ActualWidth * PlayerScale.ScaleX;
        var queueLeft = ActualWidth - QueuePanel.Width - 36;
        var playerRight = (ActualWidth + playerWidth) / 2;
        var desired = queueLeft - 24 - playerRight;
        var minShift = 20 - (ActualWidth - playerWidth) / 2;
        PlayerContentShift.BeginAnimation(TranslateTransform.XProperty, null);
        PlayerContentShift.X = Math.Clamp(desired, minShift, 0);
    }

    private void ToggleQueuePanel()
    {
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var duration = System.TimeSpan.FromMilliseconds(180);
        double targetShift;
        if (QueuePanel.Visibility == Visibility.Visible)
        {
            targetShift = 0;
        }
        else
        {
            var playerWidth = PlayerContent.ActualWidth * PlayerScale.ScaleX;
            var queueLeft = ActualWidth - QueuePanel.Width - 36;
            var playerRight = (ActualWidth + playerWidth) / 2;
            var desired = queueLeft - 24 - playerRight;
            var minShift = 20 - (ActualWidth - playerWidth) / 2;
            targetShift = Math.Clamp(desired, minShift, 0);
        }
        PlayerContentShift.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(PlayerContentShift.X, targetShift, duration) { EasingFunction = ease });

        if (QueuePanel.Visibility == Visibility.Visible)
        {
            _queueClosing = true;
            QueuePanelShift.BeginAnimation(
                TranslateTransform.XProperty,
                new DoubleAnimation(QueuePanelShift.X, 40, duration) { EasingFunction = ease });
            var fade = new DoubleAnimation(QueuePanel.Opacity, 0, duration) { EasingFunction = ease };
            fade.Completed += (_, _) =>
            {
                QueuePanel.Visibility = Visibility.Collapsed;
                _queueClosing = false;
            };
            QueuePanel.BeginAnimation(OpacityProperty, fade);
            return;
        }

        _queueClosing = false;
        QueuePanel.Visibility = Visibility.Visible;
        QueuePanel.Opacity = 0;
        QueuePanelShift.X = 40;
        QueuePanel.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
        QueuePanelShift.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(40, 0, duration) { EasingFunction = ease });
    }

    private void Cover_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || _player.IsLyricsVisible)
        {
            return;
        }

        var step = e.Delta > 0 ? 4.0 : -4.0;
        _player.AdjustVolume(step);
        ShowVolumeOverlay(1);
        e.Handled = true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e) => HandlePreviewKey(e);

    internal void HandlePreviewKey(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_karaokePanelOpen)
            {
                SetKaraokeSettingsPanelOpen(false);
                e.Handled = true;
                return;
            }

            if (_focusMode)
            {
                ExitFocusMode();
            }
            else if (BrightnessPopup.IsOpen)
            {
                _brightnessCloseTimer.Stop();
                BrightnessPopup.IsOpen = false;
            }
            else if (QueuePanel.Visibility == Visibility.Visible)
            {
                ToggleQueuePanel();
            }
            else
            {
                CloseWithAnimation();
            }

            e.Handled = true;
        }
    }

    private void Waveform_SeekStart(object sender, MouseButtonEventArgs e) => _player.BeginSeek();

    private void Waveform_SeekEnd(object sender, MouseButtonEventArgs e) => _player.EndSeek();

    private void ProgressHost_LostMouseCapture(object sender, MouseEventArgs e) =>
        _player.EndSeek();

    private void Playlist_Click(object sender, RoutedEventArgs e)
    {
        _ = _player.AddCurrentToPlaylistAsync();
    }

    private void CoverVolume_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_player.IsLyricsVisible)
        {
            return;
        }

        ShowVolumeOverlay(1);
    }

    private void CoverVolume_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_volumeDragging)
        {
            ShowVolumeOverlay(0);
        }
    }

    private void CoverVolume_LostCapture(object sender, MouseEventArgs e) =>
        EndCoverVolumeDrag();

    private void CoverMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu
            && menu.Items.Count > 1
            && menu.Items[1] is MenuItem resetItem)
        {
            resetItem.IsEnabled = _player.Current is { } track
                                  && _player.Owner.HasTrackCoverOverride(track);
        }
    }

    private void ChooseCover_Click(object sender, RoutedEventArgs e)
    {
        if (_player.Current is not { } track)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Выберите обложку трека (фото, GIF или видео)",
            Filter = TrackCoverFiles.DialogFilter,
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            _player.Owner.SetTrackCover(track, dialog.FileName);
        }
    }

    private void ResetCover_Click(object sender, RoutedEventArgs e)
    {
        if (_player.Current is { } track)
        {
            _player.Owner.ResetTrackCover(track);
        }
    }

    private void CoverVolumeArea_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_player.IsLyricsVisible
            || !VolumeOverlay.IsHitTestVisible
            || !IsInsideVolumeOverlay(e.GetPosition(CoverSurface)))
        {
            return;
        }

        _volumeDragging = true;
        _volumeDragStartY = e.GetPosition(VolumeOverlay).Y;
        _volumeDragStartValue = _player.Volume;
        CoverSurface.CaptureMouse();
        e.Handled = true;
    }

    private void CoverVolumeArea_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_volumeDragging)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _volumeDragging = false;
            return;
        }

        var height = Math.Max(1, VolumeOverlay.ActualHeight);
        var y = e.GetPosition(VolumeOverlay).Y;
        _player.Volume = System.Math.Clamp(
            _volumeDragStartValue + (_volumeDragStartY - y) * (100.0 / height),
            0,
            100);
        e.Handled = true;
    }

    private void CoverVolumeArea_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_volumeDragging)
        {
            return;
        }

        _volumeDragging = false;
        if (CoverSurface.IsMouseCaptured)
        {
            CoverSurface.ReleaseMouseCapture();
        }

        e.Handled = true;
    }

    private bool IsInsideVolumeOverlay(Point point)
    {
        try
        {
            var origin = VolumeOverlay.TranslatePoint(new Point(0, 0), CoverSurface);
            return point.X >= origin.X
                   && point.X <= origin.X + VolumeOverlay.ActualWidth
                   && point.Y >= origin.Y
                   && point.Y <= origin.Y + VolumeOverlay.ActualHeight;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void EndCoverVolumeDrag()
    {
        if (!_volumeDragging)
        {
            return;
        }

        _volumeDragging = false;
        if (CoverSurface.IsMouseCaptured)
        {
            CoverSurface.ReleaseMouseCapture();
        }

        if (!CoverSurface.IsMouseOver)
        {
            ShowVolumeOverlay(0);
        }
    }

    private void ShowVolumeOverlay(double target)
    {
        VolumeOverlay.IsHitTestVisible = target > 0;
        VolumeOverlay.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(target, System.TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            });
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ButtonBase)
            {
                return true;
            }

            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return false;
    }
}
