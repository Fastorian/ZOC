using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Zoc.App.Services;

namespace Zoc.App.Controls;

/// <summary>
/// Мягкое увеличение при наведении и пружинистая анимация нажатия
/// для кнопок плеера и действий над обложкой.
/// </summary>
public static class ButtonMotion
{
    private const double HoverScale = 1.12;
    private const double PressScale = 0.84;

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(ButtonMotion),
        new PropertyMetadata(false, OnIsEnabledChanged));

    /// <summary>Множитель амплитуды анимации: 1 — полная, 0.4 — деликатная для крупных кнопок и вкладок.</summary>
    public static readonly DependencyProperty StrengthProperty = DependencyProperty.RegisterAttached(
        "Strength",
        typeof(double),
        typeof(ButtonMotion),
        new PropertyMetadata(1.0));

    public static bool GetIsEnabled(DependencyObject element) =>
        (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) =>
        element.SetValue(IsEnabledProperty, value);

    public static double GetStrength(DependencyObject element) =>
        (double)element.GetValue(StrengthProperty);

    public static void SetStrength(DependencyObject element, double value) =>
        element.SetValue(StrengthProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }

        element.MouseEnter -= OnMouseEnter;
        element.MouseLeave -= OnMouseLeave;
        element.PreviewMouseLeftButtonDown -= OnMouseDown;
        element.PreviewMouseLeftButtonUp -= OnMouseUp;

        if ((bool)e.NewValue)
        {
            element.RenderTransformOrigin = new Point(0.5, 0.5);
            if (element.RenderTransform is not ScaleTransform)
            {
                element.RenderTransform = new ScaleTransform(1, 1);
            }

            element.MouseEnter += OnMouseEnter;
            element.MouseLeave += OnMouseLeave;
            element.PreviewMouseLeftButtonDown += OnMouseDown;
            element.PreviewMouseLeftButtonUp += OnMouseUp;
        }
        else
        {
            ResetScale(element);
        }
    }

    private static void OnMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement element && element.IsEnabled)
        {
            Animate(element, HoverScale, 130, CreateEase());
        }
    }

    private static void OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            Animate(element, 1.0, 170, CreateEase());
        }
    }

    private static void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement element && element.IsEnabled)
        {
            Animate(element, PressScale, 70, CreateEase());
        }
    }

    private static void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element)
        {
            return;
        }

        if (element.IsEnabled && element.IsMouseOver)
        {
            // Пружинистый возврат: слегка проскакивает целевой масштаб и оседает.
            Animate(element, HoverScale, 260, new BackEase
            {
                EasingMode = EasingMode.EaseOut,
                Amplitude = 0.5,
            });
        }
        else
        {
            Animate(element, 1.0, 150, CreateEase());
        }
    }

    private static CubicEase CreateEase() => new()
    {
        EasingMode = EasingMode.EaseOut,
    };

    private static void Animate(FrameworkElement element, double to, int milliseconds, IEasingFunction ease)
    {
        if (UiAnimationSettings.ReduceAnimations)
        {
            ResetScale(element);
            return;
        }

        if (element.RenderTransform is not ScaleTransform scale)
        {
            scale = new ScaleTransform(1, 1);
            element.RenderTransformOrigin = new Point(0.5, 0.5);
            element.RenderTransform = scale;
        }

        var strength = Math.Clamp(GetStrength(element), 0.0, 2.0);
        if (Math.Abs(strength - 1.0) > 0.001)
        {
            to = 1.0 + (to - 1.0) * strength;
        }

        var duration = TimeSpan.FromMilliseconds(milliseconds);
        var animationX = new DoubleAnimation(to, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd,
        };
        var animationY = new DoubleAnimation(to, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd,
        };

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, animationX);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, animationY);
    }

    private static void ResetScale(FrameworkElement element)
    {
        if (element.RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1;
            scale.ScaleY = 1;
        }
    }
}
