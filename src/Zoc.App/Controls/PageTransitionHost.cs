using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Zoc.App.Services;

namespace Zoc.App.Controls;

/// <summary>
/// Контейнер страниц с плавным кроссфейдом. Каждая посещённая страница остаётся
/// в визуальном дереве и сохраняет layout, поэтому повторные переключения
/// не пересобирают тяжёлые экраны заново.
/// </summary>
public sealed class PageTransitionHost : Grid
{
    private static readonly Duration FadeInDuration = new(TimeSpan.FromMilliseconds(190));
    private static readonly Duration FadeOutDuration = new(TimeSpan.FromMilliseconds(130));
    private static readonly Duration MimoseFadeInDuration = new(TimeSpan.FromMilliseconds(260));
    private static readonly Duration MimoseFadeOutDuration = new(TimeSpan.FromMilliseconds(170));

    public static readonly DependencyProperty ContentProperty =
        DependencyProperty.Register(
            nameof(Content),
            typeof(object),
            typeof(PageTransitionHost),
            new PropertyMetadata(null, OnContentChanged));

    private readonly Dictionary<object, FrameworkElement> _views = new();
    private readonly Dictionary<object, ContentPresenter> _presenters = new();
    private ContentPresenter? _active;
    private object? _currentValue;
    private int _generation;

    public PageTransitionHost()
    {
        ClipToBounds = true;
    }

    public object? Content
    {
        get => GetValue(ContentProperty);
        set => SetValue(ContentProperty, value);
    }

    /// <summary>Корень активной страницы — для поиска ScrollViewer и колеса мыши.</summary>
    public FrameworkElement? ActiveView => _active?.Content as FrameworkElement;

    /// <summary>Началась анимация перехода между страницами.</summary>
    public event EventHandler? TransitionStarted;

    /// <summary>
    /// Прогревает страницу до первого показа: создаёт View и считает layout.
    /// </summary>
    public void Preload(object? value, Size size)
    {
        if (value is null || _presenters.ContainsKey(value))
        {
            return;
        }

        try
        {
            var view = ResolveView(value);
            if (view.Parent is not null)
            {
                return;
            }

            var width = Math.Max(320, size.Width);
            var height = Math.Max(240, size.Height);
            view.Measure(new Size(width, height));
            view.Arrange(new Rect(0, 0, width, height));
            view.UpdateLayout();
        }
        catch (Exception)
        {
            // Прогрев не должен ломать приложение: страница загрузится при переходе.
        }
    }

    private static ContentPresenter CreatePresenter(FrameworkElement view) =>
        new()
        {
            Content = view,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Opacity = 0,
            Visibility = Visibility.Hidden,
            IsHitTestVisible = false,
            RenderTransform = new TranslateTransform(),
        };

    private static void OnContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PageTransitionHost host)
        {
            host.SwapContent(e.NewValue);
        }
    }

    private void SwapContent(object? value)
    {
        if (ReferenceEquals(value, _currentValue))
        {
            return;
        }

        _currentValue = value;

        if (value is null)
        {
            HideAll();
            return;
        }

        var view = ResolveView(value);
        if (!_presenters.TryGetValue(value, out var presenter))
        {
            presenter = CreatePresenter(view);
            _presenters[value] = presenter;
            Children.Add(presenter);
        }

        var previous = _active;
        var generation = ++_generation;

        // Все страницы, кроме предыдущей и новой, не должны участвовать в кадре.
        foreach (var pair in _presenters)
        {
            var candidate = pair.Value;
            if (ReferenceEquals(candidate, presenter) || ReferenceEquals(candidate, previous))
            {
                continue;
            }

            StopAnimation(candidate);
            candidate.Opacity = 0;
            candidate.Visibility = Visibility.Collapsed;
            candidate.IsHitTestVisible = false;
        }

        presenter.Visibility = Visibility.Visible;
        presenter.IsHitTestVisible = true;
        Panel.SetZIndex(presenter, 1);
        _active = presenter;

        if (previous is not null && !ReferenceEquals(previous, presenter))
        {
            previous.Visibility = Visibility.Visible;
            previous.IsHitTestVisible = false;
            Panel.SetZIndex(previous, 0);
        }

        if (UiAnimationSettings.ReduceAnimations
            || !SystemParameters.ClientAreaAnimation
            || previous is null
            || ReferenceEquals(previous, presenter))
        {
            presenter.Opacity = 1;
            if (presenter.RenderTransform is TranslateTransform currentShift)
            {
                currentShift.BeginAnimation(TranslateTransform.YProperty, null);
                currentShift.Y = 0;
            }

            if (previous is not null && !ReferenceEquals(previous, presenter))
            {
                StopAnimation(previous);
                previous.Opacity = 0;
                previous.Visibility = Visibility.Collapsed;
            }

            return;
        }

        StopAnimation(presenter);
        StopAnimation(previous);
        TransitionStarted?.Invoke(this, EventArgs.Empty);

        presenter.Opacity = 1;
        previous.Opacity = 1;

        var mimose = string.Equals(ThemeService.Current, "mimose", StringComparison.OrdinalIgnoreCase);
        var fadeIn = mimose ? MimoseFadeInDuration : FadeInDuration;
        var fadeOut = mimose ? MimoseFadeOutDuration : FadeOutDuration;
        var slideIn = mimose ? 12.0 : 16.0;
        var easeIn = new CubicEase { EasingMode = EasingMode.EaseOut };
        var easeOut = new QuadraticEase { EasingMode = EasingMode.EaseIn };

        presenter.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, fadeIn)
            {
                EasingFunction = easeIn,
                FillBehavior = FillBehavior.Stop,
            });

        // Лёгкий подъём новой страницы и мягкий уход старой — единый премиальный переход
        // для всех тем, а не только для Contrast.
        if (presenter.RenderTransform is TranslateTransform incomingShift)
        {
            incomingShift.Y = 0;
            incomingShift.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(slideIn, 0, fadeIn)
                {
                    EasingFunction = easeIn,
                    FillBehavior = FillBehavior.Stop,
                });
        }

        if (previous.RenderTransform is TranslateTransform outgoingShift)
        {
            outgoingShift.Y = 0;
            outgoingShift.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(0, mimose ? -6 : -8, fadeOut)
                {
                    EasingFunction = easeOut,
                    FillBehavior = FillBehavior.Stop,
                });
        }

        var oldAnimation = new DoubleAnimation(1, 0, fadeOut)
        {
            EasingFunction = easeOut,
            FillBehavior = FillBehavior.Stop,
        };
        oldAnimation.Completed += (_, _) =>
        {
            if (generation != _generation)
            {
                return;
            }

            previous.BeginAnimation(OpacityProperty, null);
            previous.Opacity = 0;
            previous.Visibility = Visibility.Collapsed;
            if (previous.RenderTransform is TranslateTransform finishedShift)
            {
                finishedShift.BeginAnimation(TranslateTransform.YProperty, null);
                finishedShift.Y = 0;
            }
        };
        previous.BeginAnimation(OpacityProperty, oldAnimation);
    }

    private void HideAll()
    {
        _active = null;
        foreach (var presenter in _presenters.Values)
        {
            StopAnimation(presenter);
            presenter.Opacity = 0;
            presenter.Visibility = Visibility.Collapsed;
            presenter.IsHitTestVisible = false;
        }
    }

    private FrameworkElement ResolveView(object value)
    {
        if (value is FrameworkElement element)
        {
            return element;
        }

        if (_views.TryGetValue(value, out var cached))
        {
            return cached;
        }

        var template = Application.Current?.TryFindResource(new DataTemplateKey(value.GetType()))
            as DataTemplate;
        var view = template?.LoadContent() as FrameworkElement;

        if (view is null)
        {
            view = new ContentControl { Content = value };
        }
        else
        {
            view.DataContext = value;
        }

        _views[value] = view;
        return view;
    }

    private static void StopAnimation(ContentPresenter presenter)
    {
        presenter.BeginAnimation(OpacityProperty, null);
        if (presenter.RenderTransform is TranslateTransform shift)
        {
            shift.BeginAnimation(TranslateTransform.YProperty, null);
            shift.Y = 0;
        }
    }
}
