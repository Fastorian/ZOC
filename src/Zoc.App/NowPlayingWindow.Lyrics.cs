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
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class NowPlayingWindow : UserControl
{
    private void PlainLyricsScroll_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_plainLyricsPanning || PlainLyricsScroll is not { } viewer)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndPlainLyricsPan(viewer, releaseCapture: false);
            return;
        }

        var delta = e.GetPosition(viewer).Y - _plainLyricsPanStartY;
        var target = Math.Clamp(
            _plainLyricsPanStartOffset - delta,
            0,
            viewer.ScrollableHeight);
        _plainLyricsScrollTarget = target;
        _plainLyricsManualOffset = target - ComputePlainLyricsAutoTarget(viewer);
        viewer.ScrollToVerticalOffset(target);
        e.Handled = true;
    }

    private void PlainLyricsScroll_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_plainLyricsPanning && PlainLyricsScroll is { } viewer)
        {
            EndPlainLyricsPan(viewer, releaseCapture: true);
            e.Handled = true;
        }
    }

    private void PlainLyricsScroll_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_plainLyricsPanning && PlainLyricsScroll is { } viewer)
        {
            EndPlainLyricsPan(viewer, releaseCapture: false);
        }
    }

    private void EndPlainLyricsPan(ScrollViewer viewer, bool releaseCapture)
    {
        _plainLyricsPanning = false;
        _plainLyricsScrollTarget = viewer.VerticalOffset;
        _plainLyricsManualOffset = viewer.VerticalOffset - ComputePlainLyricsAutoTarget(viewer);

        if (releaseCapture && viewer.IsMouseCaptured)
        {
            viewer.ReleaseMouseCapture();
        }
    }

    /// <summary>
    /// Позиция автопрокрутки обычного текста: доля прошедшего времени трека × высота прокрутки.
    /// Ручной сдвиг пользователя хранится отдельно (<see cref="_plainLyricsManualOffset"/>)
    /// и прибавляется к этой позиции, поэтому текст не возвращается назад.
    /// </summary>
    private double ComputePlainLyricsAutoTarget(ScrollViewer viewer)
    {
        var scrollable = viewer.ScrollableHeight;
        if (scrollable <= 0.5)
        {
            return 0;
        }

        var duration = _player.DurationSeconds;
        var adjustedPosition = _player.PositionSeconds + _player.LyricsOffsetSeconds;
        var ratio = duration > 0.01
            ? Math.Clamp(adjustedPosition / duration, 0.0, 1.0)
            : 0.0;
        return ratio * scrollable;
    }

    private void EnsurePlainLyricsScrollLoop()
    {
        if (IsLoaded
            && IsVisible
            && _player.IsLyricsVisible
            && _player.HasPlainLyrics
            && PlainLyricsScroll is not null)
        {
            StartPlainLyricsScrollLoop();
        }
        else
        {
            StopPlainLyricsScrollLoop();
        }
    }

    private void StartPlainLyricsScrollLoop()
    {
        if (_plainLyricsScrollLoop)
        {
            return;
        }

        _plainLyricsScrollLoop = true;
        _plainLyricsScrollLastTicks = 99;
        CompositionTarget.Rendering += OnPlainLyricsScrollRendering;
    }

    private void StopPlainLyricsScrollLoop()
    {
        if (!_plainLyricsScrollLoop)
        {
            return;
        }

        _plainLyricsScrollLoop = false;
        _plainLyricsScrollLastTicks = 0;
        CompositionTarget.Rendering -= OnPlainLyricsScrollRendering;
    }

    private void OnPlainLyricsScrollRendering(object? sender, EventArgs e)
    {
        if (!_plainLyricsScrollLoop)
        {
            return;
        }

        if (!IsLoaded
            || !IsVisible
            || !_player.IsLyricsVisible
            || !_player.HasPlainLyrics
            || PlainLyricsScroll is not { } viewer)
        {
            StopPlainLyricsScrollLoop();
            return;
        }

        if (!viewer.IsVisible)
        {
            // Разметка/видимость ещё обновляются после смены трека — подождём следующий кадр.
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var dt = _plainLyricsScrollLastTicks == 99
            ? 1.0 / 60.0
            : Math.Clamp(
                (now - _plainLyricsScrollLastTicks) / (double)Stopwatch.Frequency,
                0.004,
                0.05);
        _plainLyricsScrollLastTicks = now;

        var scrollable = viewer.ScrollableHeight;
        if (scrollable <= 0.5)
        {
            _plainLyricsScrollTarget = 0;
            _plainLyricsManualOffset = 0;
            if (!_plainLyricsPanning && !_player.IsPlaying)
            {
                StopPlainLyricsScrollLoop();
            }

            return;
        }

        var autoTarget = ComputePlainLyricsAutoTarget(viewer);
        if (_plainLyricsPanning)
        {
            // Во время перетаскивания текст «прилипает» к курсору; после отпускания
            // продолжит движение от этой точки с той же скоростью.
            _plainLyricsScrollTarget = viewer.VerticalOffset;
            _plainLyricsManualOffset = _plainLyricsScrollTarget - autoTarget;
            return;
        }

        // Ручной сдвиг сохраняется: текст продолжает плавно идти дальше вместе с треком,
        // а не возвращается к позиции «время × высота».
        var rawTarget = autoTarget + _plainLyricsManualOffset;
        var target = Math.Clamp(rawTarget, 0, scrollable);
        if (Math.Abs(target - rawTarget) > 0.001)
        {
            // Упёрлись в край списка — подтягиваем смещение, чтобы оно не копилось.
            _plainLyricsManualOffset = target - autoTarget;
        }

        _plainLyricsScrollTarget = target;

        var current = viewer.VerticalOffset;
        var distance = target - current;
        if (Math.Abs(distance) < 0.25)
        {
            if (Math.Abs(distance) > 0.005)
            {
                viewer.ScrollToVerticalOffset(target);
            }

            // На паузе позиция трека не меняется — останавливаем цикл до продолжения,
            // следующей ручной прокрутки или перемотки.
            if (!_player.IsPlaying)
            {
                StopPlainLyricsScrollLoop();
            }

            return;
        }

        // Экспоненциальное сглаживание: движение мягкое, без рывков и без лишних анимаций.
        var factor = 1.0 - Math.Exp(-dt * 6.0);
        viewer.ScrollToVerticalOffset(current + distance * factor);
    }

    private void CenterLyricLine(LyricsLine line, bool animate = true)
    {
        if (LyricsScroll is null
            || LyricsList is null
            || LyricsLayer.Visibility != Visibility.Visible
            || !LyricsScroll.IsVisible
            || LyricsScroll.ViewportHeight <= 0)
        {
            return;
        }

        LyricsList.UpdateLayout();
        if (LyricsList.ItemContainerGenerator.ContainerFromItem(line) is not FrameworkElement container
            || container.ActualHeight <= 0)
        {
            return;
        }

        Point point;
        try
        {
            point = container.TransformToAncestor(LyricsScroll).Transform(new Point(0, 0));
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var target = LyricsScroll.VerticalOffset
                     + point.Y
                     - (LyricsScroll.ViewportHeight - container.ActualHeight) / 2;
        var clamped = Math.Clamp(target, 0, LyricsScroll.ScrollableHeight);
        if (animate)
        {
            AnimateLyricsScroll(LyricsScroll, clamped);
        }
        else
        {
            StopLyricsScrollAnimation();
            LyricsScroll.ScrollToVerticalOffset(clamped);
            _lyricsScrollTarget = clamped;
        }
    }

    /// <summary>
    /// Плавная прокрутка караоке, синхронизированная с кадрами монитора:
    /// экспоненциальное сглаживание без рывков и без перезапуска при новых щелчках колеса.
    /// </summary>
    private void AnimateLyricsScroll(ScrollViewer viewer, double target)
    {
        _lyricsScrollTarget = target;
        _lyricsScrollLastTicks = 0;
        if (_lyricsScrollAnimating)
        {
            return;
        }

        _lyricsScrollAnimating = true;
        CompositionTarget.Rendering += OnLyricsScrollRendering;
    }

    private void StopLyricsScrollAnimation()
    {
        if (!_lyricsScrollAnimating)
        {
            return;
        }

        _lyricsScrollAnimating = false;
        _lyricsScrollLastTicks = 0;
        CompositionTarget.Rendering -= OnLyricsScrollRendering;
    }

    private void OnLyricsScrollRendering(object? sender, EventArgs e)
    {
        if (!_lyricsScrollAnimating)
        {
            return;
        }

        if (LyricsScroll is null || !LyricsScroll.IsVisible || LyricsScroll.ScrollableHeight <= 0.5)
        {
            StopLyricsScrollAnimation();
            return;
        }

        _lyricsScrollTarget = Math.Clamp(_lyricsScrollTarget, 0, LyricsScroll.ScrollableHeight);
        var now = Stopwatch.GetTimestamp();
        var dt = _lyricsScrollLastTicks == 0
            ? 1.0 / 60.0
            : Math.Clamp((now - _lyricsScrollLastTicks) / (double)Stopwatch.Frequency, 0.004, 0.05);
        _lyricsScrollLastTicks = now;

        var current = LyricsScroll.VerticalOffset;
        var distance = _lyricsScrollTarget - current;
        if (Math.Abs(distance) < 0.35)
        {
            LyricsScroll.ScrollToVerticalOffset(_lyricsScrollTarget);
            StopLyricsScrollAnimation();
            return;
        }

        // Мягкий экспоненциальный догон: ~0.3 с до цели, середина движения самая быстрая.
        var factor = 1.0 - Math.Exp(-dt * 11.0);
        LyricsScroll.ScrollToVerticalOffset(current + distance * factor);
    }

    private void UpdateKaraokePanelHeight()
    {
        if (KaraokeSettingsPanel is not null && ActualHeight > 0)
        {
            KaraokeSettingsPanel.MaxHeight = Math.Max(240, ActualHeight - 68 - 24);
        }
    }

    /// <summary>Клик вне панели настроек караоке (в любое место плеера) скрывает панель.</summary>
    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;

        // Очередь скрывается кликом в любое место вне самой панели
        // (кнопка «Очередь» переключает её сама, клики внутри панели не закрывают).
        if (e.ChangedButton == MouseButton.Left
            && QueuePanel.Visibility == Visibility.Visible
            && !_queueClosing
            && (source is null
                || (!IsDescendantOf(source, QueuePanel) && !IsDescendantOf(source, QueueButton))))
        {
            ToggleQueuePanel();
        }

        if (!_karaokePanelOpen || _karaokeSliderDrag is not null)
        {
            return;
        }
        // Клик по дорожке ползунка (не по кружку) — начинаем перетаскивание из этой точки.
        if (e.ChangedButton == MouseButton.Left
            && source is not null
            && IsDescendantOf(source, KaraokeSettingsPanel)
            && FindAncestor<Thumb>(source) is null
            && FindAncestor<Slider>(source) is { } slider)
        {
            BeginKaraokeSliderDrag(slider);
            SetKaraokeSliderFromPoint(slider, e.GetPosition(slider));
            e.Handled = true;
            return;
        }

        // Выбор шрифта в раскрытом списке — взаимодействие с панелью, её не закрываем.
        if (KaraokeFontCombo.IsDropDownOpen)
        {
            return;
        }

        if (IsDescendantOf(source, KaraokeSettingsPanel) || IsDescendantOf(source, LyricsButton))
        {
            return;
        }

        // Клик в любом месте вне панели скрывает настройки.
        SetKaraokeSettingsPanelOpen(false);
        e.Handled = true;
    }

    // Ползунки настроек караоке: тянем за любое место дорожки (не только за кружок).
    private void KaraokeSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Slider slider)
        {
            return;
        }

        if (FindAncestor<Thumb>(e.OriginalSource as DependencyObject) is not null)
        {
            // Клик по самому бегунку — работает штатное перетаскивание Thumb.
            return;
        }

        _karaokeSliderDrag = slider;
        // Пытаемся захватить мышь, чтобы курсор можно было уводить за пределы дорожки;
        // даже если захват не удастся, движение отслеживается обработчиком окна.
        slider.CaptureMouse();
        slider.LostMouseCapture -= KaraokeSlider_LostMouseCapture;
        slider.LostMouseCapture += KaraokeSlider_LostMouseCapture;
        SetKaraokeSliderFromPoint(slider, e.GetPosition(slider));
        e.Handled = true;
    }

    private void BeginKaraokeSliderDrag(Slider slider)
    {
        _karaokeSliderDrag = slider;
        slider.CaptureMouse();
        slider.LostMouseCapture -= KaraokeSlider_LostMouseCapture;
        slider.LostMouseCapture += KaraokeSlider_LostMouseCapture;
    }

    private void KaraokeSlider_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(sender, _karaokeSliderDrag))
        {
            EndKaraokeSliderDrag();
        }
    }

    private void OnWindowPreviewMouseMove(object? sender, MouseEventArgs e)
    {
        if (_karaokeSliderDrag is not { } slider)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed && !slider.IsMouseCaptured)
        {
            EndKaraokeSliderDrag();
            return;
        }

        SetKaraokeSliderFromPoint(slider, e.GetPosition(slider));
    }

    private void OnWindowPreviewMouseLeftButtonUp(object? sender, MouseButtonEventArgs e)
    {
        if (_karaokeSliderDrag is not null && e.ChangedButton == MouseButton.Left)
        {
            EndKaraokeSliderDrag();
        }
    }

    private void EndKaraokeSliderDrag()
    {
        var slider = _karaokeSliderDrag;
        _karaokeSliderDrag = null;
        if (slider is not null)
        {
            slider.LostMouseCapture -= KaraokeSlider_LostMouseCapture;
            if (slider.IsMouseCaptured)
            {
                slider.ReleaseMouseCapture();
            }
        }
    }

    private static void SetKaraokeSliderFromPoint(Slider? slider, Point point)
    {
        if (slider is null)
        {
            return;
        }

        var width = slider.ActualWidth;
        if (width <= 1)
        {
            return;
        }

        // Центр бегунка ходит в пределах [thumbHalf; width-thumbHalf], поэтому учитываем половину его ширины.
        var thumbHalf = 7.0;
        if (slider.Template?.FindName("PART_Track", slider) is Track track
            && track.Thumb is { ActualWidth: > 0 } thumb)
        {
            thumbHalf = thumb.ActualWidth / 2.0;
        }

        var usable = Math.Max(1.0, width - thumbHalf * 2.0);
        var ratio = Math.Clamp((point.X - thumbHalf) / usable, 0.0, 1.0);
        var value = slider.Minimum + (slider.Maximum - slider.Minimum) * ratio;
        if (slider.IsSnapToTickEnabled && slider.TickFrequency > 0)
        {
            value = slider.Minimum
                    + Math.Round((value - slider.Minimum) / slider.TickFrequency) * slider.TickFrequency;
        }

        slider.Value = Math.Clamp(value, slider.Minimum, slider.Maximum);
    }

    private void LyricsButton_PreviewRightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Right)
        {
            return;
        }

        e.Handled = true;
        SetKaraokeSettingsPanelOpen(!_karaokePanelOpen);
    }

    private void KaraokeClose_Click(object sender, RoutedEventArgs e) =>
        SetKaraokeSettingsPanelOpen(false);

    private void KaraokeReset_Click(object sender, RoutedEventArgs e)
    {
        _player.ResetLyricsAppearance();
        if (KaraokeFontCombo.Items.Count > 0)
        {
            KaraokeFontCombo.SelectedIndex = 0;
        }

        RecenterCurrentLyric();
    }

    private void KaraokeFontCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_cleanedUp || KaraokeFontCombo.SelectedItem is not LyricsFontOption option)
        {
            return;
        }

        if (string.Equals(option.Family.Source, _player.LyricsFontFamily.Source, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _player.LyricsFontFamily = option.Family;
        RecenterCurrentLyric();
    }

    /// <summary>Плавное открытие/закрытие панели «Оформление текста» (ПКМ по микрофону).</summary>
    private void SetKaraokeSettingsPanelOpen(bool open, bool animate = true)
    {
        if (_cleanedUp || (_karaokePanelOpen == open && animate))
        {
            return;
        }

        _karaokePanelOpen = open;
        if (open)
        {
            UpdateKaraokeAccentResources();
        }

        var panel = KaraokeSettingsPanel;
        if (!animate || !IsLoaded)
        {
            panel.BeginAnimation(OpacityProperty, null);
            KaraokeSettingsShift.BeginAnimation(TranslateTransform.XProperty, null);
            KaraokeSettingsShift.X = 0;
            panel.Opacity = open ? 1 : 0;
            panel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            panel.IsHitTestVisible = open;
            return;
        }

        if (open)
        {
            panel.Visibility = Visibility.Visible;
            panel.IsHitTestVisible = true;
            panel.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(260),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                });
            KaraokeSettingsShift.BeginAnimation(
                TranslateTransform.XProperty,
                new DoubleAnimation
                {
                    From = 30,
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(340),
                    EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut },
                });
            return;
        }

        panel.IsHitTestVisible = false;
        var fade = new DoubleAnimation
        {
            From = Math.Clamp(panel.Opacity, 0, 1),
            To = 0,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        fade.Completed += (_, _) =>
        {
            if (!_karaokePanelOpen && !_cleanedUp)
            {
                KaraokeSettingsPanel.Visibility = Visibility.Collapsed;
            }
        };
        panel.BeginAnimation(OpacityProperty, fade);
        KaraokeSettingsShift.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation
            {
                From = KaraokeSettingsShift.X,
                To = 22,
                Duration = TimeSpan.FromMilliseconds(180),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            });
    }

    private void RecenterCurrentLyric(bool animate = true)
    {
        if (_player.LyricsLines.FirstOrDefault(line => line.IsCurrent) is not { } current)
        {
            return;
        }

        Dispatcher.BeginInvoke(
            new Action(() => CenterLyricLine(current, animate)),
            DispatcherPriority.Render);
    }

    private void LyricsLayer_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true)
        {
            // Караоке скрыто — останавливаем прокрутку и таймеры, чтобы они
            // не работали вхолостую по скрытому тексту.
            StopLyricsScrollAnimation();
            StopPlainLyricsScrollLoop();
            _lyricsRecenterTimer.Stop();
            _wheelAccumulator = 0;
            return;
        }

        LyricsLayer.Opacity = 0;
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        LyricsLayer.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = ease,
            });
        LyricsLayer.RenderTransform = new TranslateTransform(0, 12);
        ((TranslateTransform)LyricsLayer.RenderTransform).BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(300))
            {
                EasingFunction = ease,
            });

        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                if (_player.LyricsLines.FirstOrDefault(line => line.IsCurrent) is { } current)
                {
                    CenterLyricLine(current);
                }
            }),
            DispatcherPriority.Render);
        Dispatcher.BeginInvoke(
            new Action(EnsurePlainLyricsScrollLoop),
            DispatcherPriority.Loaded);
    }

    private void UpdateSpectrumState()
    {
        var shouldRun = IsLoaded
                        && IsVisible
                        && !IsHostMinimized
                        && (IsHostActive || !_player.Background.PauseAnimationsWhenInactive)
                        && (_hostWindow?.IsVisible ?? true)
                        && _chromeShown;
        if (shouldRun && !_spectrumActive)
        {
            _spectrumActive = true;
            _player.EnableSpectrum();
        }
        else if (!shouldRun && _spectrumActive)
        {
            _spectrumActive = false;
            _player.DisableSpectrum();
        }
    }

    private void Artist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ArtistLink link })
        {
            _player.Owner.OpenArtistCommand.Execute(link);
            RequestClose();
        }

        e.Handled = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseWithAnimation();

    private async void CloseWithAnimation()
    {
        if (_closeAnimationRunning || _closing)
        {
            return;
        }

        _closeAnimationRunning = true;
        try
        {
            if (IsLoaded)
            {
                var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
                PlayerContent.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(PlayerContent.Opacity, 0, TimeSpan.FromMilliseconds(130))
                    {
                        EasingFunction = ease,
                    });
                PlayerContentShift.BeginAnimation(
                    TranslateTransform.YProperty,
                    new DoubleAnimation(PlayerContentShift.Y, 10, TimeSpan.FromMilliseconds(130))
                    {
                        EasingFunction = ease,
                    });
                await Task.Delay(140);
            }
        }
        catch (Exception)
        {
            // Закрываем окно в любом случае.
        }

        if (!_closing)
        {
            RequestClose();
        }

        _closeAnimationRunning = false;
    }

    private void RequestClose()
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        CloseRequested?.Invoke();
    }

    private async void VideoButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ToggleYouTubeVideoAsync();
        }
        catch (Exception)
        {
            SuspendVideoPlayback();
        }
    }

    private async void PrefetchYouTubeVideo()
    {
        if (_player.Current is null)
        {
            return;
        }

        _videoPrefetchCts?.Cancel();
        _videoPrefetchCts?.Dispose();
        _videoPrefetchCts = new CancellationTokenSource();
        var token = _videoPrefetchCts.Token;
        try
        {
            // Текущий трек ищется при включении видео; заранее греем следующий.
            await PrefetchNextYouTubeVideoAsync(token).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // Кэш просто останется пустым до нажатия кнопки видео.
        }
    }

    private async Task PrefetchNextYouTubeVideoAsync(CancellationToken token)
    {
        var current = _player.Current;
        if (current is null)
        {
            return;
        }

        try
        {
            // Очередь обновляется чуть позже Current; ждём, пока в ней появится текущий трек.
            VkAudioTrack? next = null;
            for (var attempt = 0; attempt < 12; attempt++)
            {
                await Task.Delay(attempt == 0 ? 350 : 250, token).ConfigureAwait(true);
                var queue = _player.Queue;
                var index = -1;
                for (var i = 0; i < queue.Count; i++)
                {
                    if (string.Equals(queue[i].Key, current.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        index = i;
                        break;
                    }
                }

                if (index < 0)
                {
                    continue;
                }

                next = index + 1 < queue.Count ? queue[index + 1] : null;
                break;
            }

            if (next is null
                || string.Equals(next.Key, current.Key, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await VideoSearchService.FindAsync(
                next.DisplayArtist,
                next.DisplayTitle,
                next.Duration,
                token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Предзагрузка отменена сменой трека.
        }
        catch (Exception)
        {
            // Следующий трек предзагрузится позже.
        }
    }

    private async Task ToggleYouTubeVideoAsync()
    {
        if (_closing)
        {
            return;
        }

        if (_videoActive)
        {
            DisableVideo(discardPage: false);
            return;
        }
        if (_player.Current is null)
        {
            return;
        }

        _videoActive = true;
        _videoRetryCount = 0;
        _videoProcessFailures = 0;
        PrefetchYouTubeVideo();
        VideoChromeMask.Visibility = Visibility.Visible;
        VideoGlyph.Stroke = TryFindResource("AccentBrush") as Brush ?? VideoGlyph.Stroke;
        StartVideoBusy();
        UpdateLiveBackgroundState();
        UpdateVinylRendering();
        if (_player.Current is { } activeTrack
            && _videoId is not null
            && _videoInitialized
            && _videoCore is not null
            && _videoPageReady
            && string.Equals(_videoTrackKey, activeTrack.Key, StringComparison.OrdinalIgnoreCase))
        {
            var reusable = await ExecuteVideoScriptAsync(
                "(function(){var v=document.querySelector('video');"
                + "return (v&&v.readyState>=2&&v.videoWidth>0)?1:0;})()")
                .ConfigureAwait(true);
            if (reusable?.Trim().Trim('"') != "1")
            {
                InvalidateCurrentVideo();
                SuspendVideoPlayback();
                _ = LoadYouTubeVideoAsync();
                return;
            }

            PrepareVideoSurfaceForLoad();
            await ApplyVideoQualityAsync().ConfigureAwait(true);
            await SeekVideoAsync(VideoTargetSeconds(), _player.IsPlaying).ConfigureAwait(true);
            await HideYouTubeChromeAsync().ConfigureAwait(true);
            StopVideoBusy();
            ShowVideoSurface(animate: false);
            _videoSyncTimer.Start();
            _ = CheckVideoErrorAsync();
            return;
        }

        PrepareVideoSurfaceForLoad();
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        if (_closing)
        {
            DisableVideo();
            return;
        }

        if (!_videoActive)
        {
            _videoSyncTimer.Stop();
            return;
        }

        _videoSyncTimer.Start();
        await LoadYouTubeVideoAsync();
    }

}
