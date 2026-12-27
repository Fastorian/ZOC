using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Zoc.App.Controls;

/// <summary>
/// Горизонтальный список подвкладок с плавно переезжающей подсветкой.
/// Подсветка позиционируется по фактическим границам выбранного элемента,
/// поэтому работает с любой темой, шрифтом и размером окна.
/// </summary>
public sealed class AnimatedSubTabList : ListBox
{
    private static readonly Duration HighlightDuration = new(TimeSpan.FromMilliseconds(220));

    private Canvas? _highlightLayer;
    private Border? _highlight;
    private bool _hasPosition;
    private bool _animating;
    private bool _selectionPending;
    private int _generation;
    private double _targetLeft;
    private double _targetTop;
    private double _targetWidth;
    private double _targetHeight;

    public AnimatedSubTabList()
    {
        Loaded += (_, _) =>
        {
            _selectionPending = false;
            UpdateHighlight(animate: false);
        };
        SelectionChanged += (_, _) =>
        {
            _selectionPending = true;
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    _selectionPending = false;
                    UpdateHighlight(animate: true);
                }),
                DispatcherPriority.Loaded);
        };
        SizeChanged += (_, _) =>
        {
            if (!_animating && !_selectionPending)
            {
                UpdateHighlight(animate: false);
            }
        };
        // Вместо LayoutUpdated (срабатывает на каждый layout всего окна)
        // обновляем подсветку только когда контейнеры реально созданы.
        ItemContainerGenerator.StatusChanged += (_, _) =>
        {
            if (!_animating
                && !_selectionPending
                && ItemContainerGenerator.Status == GeneratorStatus.ContainersGenerated)
            {
                UpdateHighlight(animate: false);
            }
        };
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _highlightLayer = GetTemplateChild("PART_HighlightLayer") as Canvas;
        _highlight = GetTemplateChild("PART_Highlight") as Border;
        _hasPosition = false;
        UpdateHighlight(animate: false);
    }

    private void UpdateHighlight(bool animate)
    {
        if (_highlight is null || _highlightLayer is null)
        {
            return;
        }

        if (SelectedItem is null
            || ItemContainerGenerator.ContainerFromItem(SelectedItem) is not ListBoxItem item
            || item.ActualWidth <= 0
            || item.ActualHeight <= 0)
        {
            _highlight.Visibility = Visibility.Collapsed;
            _hasPosition = false;
            return;
        }

        Point position;
        try
        {
            position = item.TransformToAncestor(this).Transform(new Point(0, 0));
        }
        catch (Exception)
        {
            return;
        }

        var left = position.X;
        var top = position.Y;
        var width = item.ActualWidth;
        var height = item.ActualHeight;

        var changed = !_hasPosition
                      || Math.Abs(_targetLeft - left) > 0.5
                      || Math.Abs(_targetTop - top) > 0.5
                      || Math.Abs(_targetWidth - width) > 0.5
                      || Math.Abs(_targetHeight - height) > 0.5;

        if (!changed)
        {
            _highlight.Visibility = Visibility.Visible;
            return;
        }

        var shouldAnimate = animate
                            && _hasPosition
                            && SystemParameters.ClientAreaAnimation;

        if (!shouldAnimate)
        {
            StopAnimations();
            _generation++;
            _animating = false;
            ApplyBounds(left, top, width, height);
            _highlight.Visibility = Visibility.Visible;
            _hasPosition = true;
            return;
        }

        var fromLeft = Canvas.GetLeft(_highlight);
        var fromTop = Canvas.GetTop(_highlight);
        var fromWidth = _highlight.Width;
        var fromHeight = _highlight.Height;

        if (double.IsNaN(fromLeft)) fromLeft = left;
        if (double.IsNaN(fromTop)) fromTop = top;
        if (double.IsNaN(fromWidth) || fromWidth <= 0) fromWidth = width;
        if (double.IsNaN(fromHeight) || fromHeight <= 0) fromHeight = height;

        StopAnimations();

        // Базовые значения — конечная позиция. Анимация идёт от текущей
        // позиции к базовой и по завершении оставляет подсветку на месте.
        ApplyBounds(left, top, width, height);
        _highlight.Visibility = Visibility.Visible;
        _hasPosition = true;
        _animating = true;
        var generation = ++_generation;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var leftAnimation = CreateAnimation(fromLeft, left, ease);
        var topAnimation = CreateAnimation(fromTop, top, ease);
        var widthAnimation = CreateAnimation(fromWidth, width, ease);
        var heightAnimation = CreateAnimation(fromHeight, height, ease);

        leftAnimation.Completed += (_, _) =>
        {
            if (generation != _generation)
            {
                return;
            }

            StopAnimations();
            ApplyBounds(left, top, width, height);
            _animating = false;
        };

        _highlight.BeginAnimation(Canvas.LeftProperty, leftAnimation);
        _highlight.BeginAnimation(Canvas.TopProperty, topAnimation);
        _highlight.BeginAnimation(WidthProperty, widthAnimation);
        _highlight.BeginAnimation(HeightProperty, heightAnimation);
    }

    private static DoubleAnimation CreateAnimation(double from, double to, IEasingFunction ease) =>
        new(from, to, HighlightDuration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };

    private void ApplyBounds(double left, double top, double width, double height)
    {
        if (_highlight is null)
        {
            return;
        }

        Canvas.SetLeft(_highlight, left);
        Canvas.SetTop(_highlight, top);
        _highlight.Width = width;
        _highlight.Height = height;
        _targetLeft = left;
        _targetTop = top;
        _targetWidth = width;
        _targetHeight = height;
    }

    private void StopAnimations()
    {
        if (_highlight is null)
        {
            return;
        }

        _highlight.BeginAnimation(Canvas.LeftProperty, null);
        _highlight.BeginAnimation(Canvas.TopProperty, null);
        _highlight.BeginAnimation(WidthProperty, null);
        _highlight.BeginAnimation(HeightProperty, null);
    }
}
