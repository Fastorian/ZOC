using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Zoc.App.Services;

/// <summary>
/// Единые анимации окон: мягкое появление, закрытие, сворачивание
/// и восстановление после сворачивания или разворачивания.
/// </summary>
public static class WindowAnimations
{
    private static readonly ConditionalWeakTable<Window, AnimationState> States = new();

    private sealed class AnimationState
    {
        public bool Enabled;
        public bool Closing;
        public bool SuppressClose;
        public bool WasMinimized;
        public ScaleTransform? Scale;
    }

    public static void Enable(Window window, bool animateClose = true, bool animateOpen = true)
    {
        if (window is TrayPopupWindow)
        {
            return;
        }

        var state = States.GetOrCreateValue(window);
        if (state.Enabled)
        {
            return;
        }

        state.Enabled = true;
        if (animateOpen)
        {
            window.Opacity = 0;
            window.Loaded += (_, _) => PlayOpen(window, state);
        }
        else
        {
            window.Opacity = 1;
        }

        window.StateChanged += (_, _) => HandleStateChanged(window, state);
        if (animateClose)
        {
            window.Closing += (_, e) => HandleClosing(window, state, e);
        }
    }

    public static void Minimize(Window window)
    {
        var state = States.GetOrCreateValue(window);
        var content = window.Content as FrameworkElement;
        if (content is null)
        {
            window.WindowState = WindowState.Minimized;
            return;
        }

        state.WasMinimized = true;
        var scale = EnsureScale(content, state);
        content.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(content.Opacity, 0, TimeSpan.FromMilliseconds(120))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            });
        scale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(scale.ScaleX, 0.97, TimeSpan.FromMilliseconds(120)));
        scale.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation(scale.ScaleY, 0.97, TimeSpan.FromMilliseconds(120)));

        _ = MinimizeAfterDelayAsync(window);
    }

    public static void ShowWithAnimation(Window window)
    {
        var state = States.GetOrCreateValue(window);
        window.Opacity = 1;
        window.Show();
        PlayOpen(window, state);
    }

    public static void HideWithAnimation(Window window, Action? afterHide = null)
    {
        if (!window.IsVisible)
        {
            afterHide?.Invoke();
            return;
        }

        _ = HideAfterDelayAsync(window, afterHide);
    }

    public static void FadeOutWindow(Window window, Action? afterFade = null)
    {
        if (!window.IsVisible)
        {
            afterFade?.Invoke();
            return;
        }

        _ = FadeOutAsync(window, afterFade);
    }

    private static async Task MinimizeAfterDelayAsync(Window window)
    {
        await Task.Delay(130);
        window.WindowState = WindowState.Minimized;
    }

    private static async Task HideAfterDelayAsync(Window window, Action? afterHide)
    {
        var content = window.Content as FrameworkElement;
        if (content is not null)
        {
            var state = States.GetOrCreateValue(window);
            var scale = EnsureScale(content, state);
            content.BeginAnimation(
                UIElement.OpacityProperty,
                new DoubleAnimation(content.Opacity, 0, TimeSpan.FromMilliseconds(140))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
                });
            scale.BeginAnimation(
                ScaleTransform.ScaleXProperty,
                new DoubleAnimation(scale.ScaleX, 0.97, TimeSpan.FromMilliseconds(140)));
            scale.BeginAnimation(
                ScaleTransform.ScaleYProperty,
                new DoubleAnimation(scale.ScaleY, 0.97, TimeSpan.FromMilliseconds(140)));
        }

        await Task.Delay(150);
        afterHide?.Invoke();
    }

    private static async Task FadeOutAsync(Window window, Action? afterFade)
    {
        window.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(window.Opacity, 0, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            });
        await Task.Delay(170);
        afterFade?.Invoke();
    }

    private static void HandleClosing(Window window, AnimationState state, CancelEventArgs e)
    {
        if (state.SuppressClose || e.Cancel)
        {
            return;
        }

        if (!window.IsVisible)
        {
            return;
        }

        // Модальные диалоги должны закрываться сразу: иначе ShowDialog()
        // вернёт false, даже если был установлен DialogResult = true.
        if (HasDialogResult(window))
        {
            return;
        }

        state.Closing = true;
        e.Cancel = true;
        _ = AnimateCloseAsync(window, state);
    }

    private static bool HasDialogResult(Window window)
    {
        try
        {
            return window.DialogResult.HasValue;
        }
        catch (InvalidOperationException)
        {
            // Окно показано через Show(), а не ShowDialog().
            return false;
        }
    }

    private static async Task AnimateCloseAsync(Window window, AnimationState state)
    {
        var content = window.Content as FrameworkElement;
        if (content is not null)
        {
            var scale = EnsureScale(content, state);
            content.BeginAnimation(
                UIElement.OpacityProperty,
                new DoubleAnimation(content.Opacity, 0, TimeSpan.FromMilliseconds(150))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
                });
            scale.BeginAnimation(
                ScaleTransform.ScaleXProperty,
                new DoubleAnimation(scale.ScaleX, 0.97, TimeSpan.FromMilliseconds(150)));
            scale.BeginAnimation(
                ScaleTransform.ScaleYProperty,
                new DoubleAnimation(scale.ScaleY, 0.97, TimeSpan.FromMilliseconds(150)));
        }

        window.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(window.Opacity, 0, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            });

        await Task.Delay(170);
        if (!state.Closing)
        {
            return;
        }

        state.Closing = false;
        state.SuppressClose = true;
        try
        {
            window.Close();
        }
        finally
        {
            state.SuppressClose = false;
            if (window.IsVisible)
            {
                PlayOpen(window, state);
            }
        }
    }

    private static void HandleStateChanged(Window window, AnimationState state)
    {
        if (window.WindowState == WindowState.Minimized)
        {
            state.WasMinimized = true;
            return;
        }

        if (!window.IsVisible)
        {
            return;
        }

        if (state.WasMinimized)
        {
            state.WasMinimized = false;
            PlayRestore(window, state, fromMinimize: true);
            return;
        }

        PlayRestore(window, state, fromMinimize: false);
    }

    private static void PlayOpen(Window window, AnimationState state)
    {
        window.BeginAnimation(UIElement.OpacityProperty, null);
        window.Opacity = 1;
        window.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            });

        if (window.Content is not FrameworkElement content)
        {
            return;
        }

        var scale = EnsureScale(content, state);
        content.BeginAnimation(UIElement.OpacityProperty, null);
        content.Opacity = 1;
        scale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.98, 1, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            });
        scale.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.98, 1, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            });
    }

    private static void PlayRestore(Window window, AnimationState state, bool fromMinimize)
    {
        if (window.Content is not FrameworkElement content)
        {
            return;
        }

        var scale = EnsureScale(content, state);
        var startOpacity = fromMinimize ? 0d : 0.82d;
        var startScale = fromMinimize ? 0.97d : 0.985d;
        content.BeginAnimation(UIElement.OpacityProperty, null);
        content.Opacity = 1;
        content.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(startOpacity, 1, TimeSpan.FromMilliseconds(190))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            });
        scale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(startScale, 1, TimeSpan.FromMilliseconds(210))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            });
        scale.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation(startScale, 1, TimeSpan.FromMilliseconds(210))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            });
    }

    private static ScaleTransform EnsureScale(FrameworkElement content, AnimationState state)
    {
        if (state.Scale is not null)
        {
            return state.Scale;
        }

        if (content.RenderTransform is ScaleTransform scale)
        {
            state.Scale = scale;
            content.RenderTransformOrigin = new Point(0.5, 0.5);
            return scale;
        }

        scale = new ScaleTransform(1, 1);
        content.RenderTransform = scale;
        content.RenderTransformOrigin = new Point(0.5, 0.5);
        state.Scale = scale;
        return scale;
    }
}
