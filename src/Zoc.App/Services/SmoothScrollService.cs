using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Zoc.App.Services;

/// <summary>
/// Плавная прокрутка колесом для всех ScrollViewer и таблиц.
/// Не перезапускает анимацию на каждый щелчок: несколько щелчков
/// складываются в одну цель, а кадры догоняют её без рывков.
/// </summary>
public static class SmoothScrollService
{
    private sealed class ScrollState
    {
        public ScrollState(ScrollViewer viewer, bool horizontal = false)
        {
            Viewer = viewer;
            Horizontal = horizontal;
        }

        public ScrollViewer Viewer { get; }
        public bool Horizontal { get; }
        public double Current { get; set; }
        public double Target { get; set; }
        public bool Active { get; set; }
    }

    private static readonly ConditionalWeakTable<ScrollViewer, ScrollState> States = new();
    private static readonly ConditionalWeakTable<ScrollViewer, ScrollState> HorizontalStates = new();
    private static readonly HashSet<ScrollState> Active = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static TimeSpan _lastFrame;
    private static bool _attached;
    private static bool _rendering;

    public static void Attach()
    {
        if (_attached)
        {
            return;
        }

        _attached = true;
        EventManager.RegisterClassHandler(
            typeof(ScrollViewer),
            UIElement.MouseWheelEvent,
            new MouseWheelEventHandler(OnClassMouseWheel));
    }

    private static void StartRendering()
    {
        if (_rendering)
        {
            return;
        }

        _rendering = true;
        _lastFrame = Clock.Elapsed;
        CompositionTarget.Rendering += OnRendering;
    }

    private static void StopRendering()
    {
        if (!_rendering)
        {
            return;
        }

        _rendering = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private static void OnClassMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || sender is not ScrollViewer viewer || e.Delta == 0)
        {
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            return;
        }

        if (Scroll(viewer, e.Delta))
        {
            e.Handled = true;
        }
    }

    /// <summary>Добавляет один шаг колеса к цели прокрутки.</summary>
    public static bool Scroll(ScrollViewer viewer, int delta)
    {
        if (delta == 0 || viewer.ScrollableHeight <= 0.5)
        {
            return false;
        }

        var state = States.GetValue(viewer, value => new ScrollState(value));
        var current = state.Active ? state.Current : viewer.VerticalOffset;
        var step = GetStep(viewer, delta);
        var target = Math.Clamp(
            (state.Active ? state.Target : viewer.VerticalOffset)
            + (delta > 0 ? -step : step),
            0,
            viewer.ScrollableHeight);

        if (Math.Abs(target - (state.Active ? state.Target : viewer.VerticalOffset)) < 0.5)
        {
            return false;
        }

        if (UiAnimationSettings.ReduceAnimations)
        {
            viewer.ScrollToVerticalOffset(target);
            return true;
        }

        state.Current = current;
        state.Target = target;
        state.Active = true;
        Active.Add(state);
        StartRendering();
        return true;
    }

    /// <summary>Добавляет шаг колеса к плавной горизонтальной прокрутке ленты.</summary>
    public static bool ScrollHorizontal(ScrollViewer viewer, int delta)
    {
        if (delta == 0 || viewer.ScrollableWidth <= 0.5)
        {
            return false;
        }

        var state = HorizontalStates.GetValue(
            viewer,
            value => new ScrollState(value, horizontal: true));
        var current = state.Active ? state.Current : viewer.HorizontalOffset;
        var step = GetHorizontalStep(viewer, delta);
        var baseTarget = state.Active ? state.Target : viewer.HorizontalOffset;
        var target = Math.Clamp(
            baseTarget + (delta > 0 ? -step : step),
            0,
            viewer.ScrollableWidth);

        if (Math.Abs(target - baseTarget) < 0.5)
        {
            return false;
        }

        if (UiAnimationSettings.ReduceAnimations)
        {
            viewer.ScrollToHorizontalOffset(target);
            return true;
        }

        state.Current = current;
        state.Target = target;
        state.Active = true;
        Active.Add(state);
        StartRendering();
        return true;
    }

    /// <summary>Останавливает текущую анимацию прокрутки указанного ScrollViewer.</summary>
    public static void Cancel(ScrollViewer viewer)
    {
        if (States.TryGetValue(viewer, out var state))
        {
            state.Active = false;
            Active.Remove(state);
        }

        if (HorizontalStates.TryGetValue(viewer, out var horizontalState))
        {
            horizontalState.Active = false;
            Active.Remove(horizontalState);
        }
    }

    private static double GetStep(ScrollViewer viewer, int delta)
    {
        var lines = SystemParameters.WheelScrollLines;
        if (lines <= 0)
        {
            return Math.Max(40, viewer.ViewportHeight * 0.85);
        }

        var pixelStep = Math.Abs(delta) / 120.0
                        * Math.Max(1, lines)
                        * Math.Max(16, viewer.FontSize * 1.2);
        return Math.Clamp(pixelStep, 1, 180);
    }

    private static double GetHorizontalStep(ScrollViewer viewer, int delta)
    {
        // Для горизонтальных лент шаг привязан к ширине ленты, чтобы один щелчок
        // колеса плавно пролистывал примерно одну карточку.
        var perNotch = Math.Clamp(viewer.ViewportWidth * 0.11, 96, 180);
        return Math.Abs(delta) / 120.0 * perNotch;
    }

    private static void OnRendering(object? sender, EventArgs e)
    {
        if (Active.Count == 0)
        {
            StopRendering();
            return;
        }

        var now = Clock.Elapsed;
        var elapsed = _lastFrame == TimeSpan.Zero ? 0.016 : (now - _lastFrame).TotalSeconds;
        _lastFrame = now;
        elapsed = Math.Clamp(elapsed, 0.005, 0.05);

        // Экспоненциальное сглаживание: быстрый старт и мягкое торможение.
        // Коэффициент 30 и порог 0.8 сокращают «хвост» на несколько кадров.
        var factor = 1.0 - Math.Exp(-elapsed * 30.0);
        var finished = new List<ScrollState>();
        foreach (var state in Active)
        {
            var distance = state.Target - state.Current;
            if (Math.Abs(distance) < 0.8)
            {
                state.Current = state.Target;
                state.Active = false;
                finished.Add(state);
            }
            else
            {
                state.Current += distance * factor;
            }

            try
            {
                if (state.Horizontal)
                {
                    state.Viewer.ScrollToHorizontalOffset(state.Current);
                }
                else
                {
                    state.Viewer.ScrollToVerticalOffset(state.Current);
                }
            }
            catch (Exception)
            {
                state.Active = false;
                finished.Add(state);
            }
        }

        foreach (var state in finished)
        {
            Active.Remove(state);
        }

        if (Active.Count == 0)
        {
            StopRendering();
        }
    }
}
