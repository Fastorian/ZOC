using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Zoc.App.Views;

public partial class ConverterView : UserControl
{
    private static readonly TimeSpan PageFade = TimeSpan.FromMilliseconds(190);
    private static readonly TimeSpan PageSlide = TimeSpan.FromMilliseconds(240);
    private int _pageAnimationGeneration;

    public ConverterView()
    {
        InitializeComponent();
    }

    private void PageTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        PageScroll.ScrollToTop();
        PageScroll.ScrollToHorizontalOffset(0);
        AnimateCurrentPage();
    }

    private void WheelTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        // Переключение колеса не должно прокручивать страницу наверх:
        // мягко обновляем только содержимое текущей вкладки.
        if (!SystemParameters.ClientAreaAnimation)
        {
            WheelPage.BeginAnimation(OpacityProperty, null);
            WheelPage.Opacity = 1;
            return;
        }

        WheelPage.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0.72, 1, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop,
            });
    }

    private void AnimateCurrentPage()
    {
        var pages = new[] { WheelPage, TemplatesPage, QualityPage, ToolsPage, ResultsPage };
        if (!SystemParameters.ClientAreaAnimation)
        {
            _pageAnimationGeneration++;
            ResetPages(pages);
            return;
        }

        var generation = ++_pageAnimationGeneration;
        Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded,
            new Action(() =>
            {
                if (generation != _pageAnimationGeneration)
                {
                    return;
                }

                foreach (var page in pages)
                {
                    if (page.Visibility != Visibility.Visible)
                    {
                        continue;
                    }

                    var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                    if (page.RenderTransform is not TranslateTransform translate)
                    {
                        translate = new TranslateTransform();
                        page.RenderTransform = translate;
                    }

                    page.BeginAnimation(OpacityProperty, null);
                    translate.BeginAnimation(TranslateTransform.YProperty, null);
                    page.Opacity = 1;
                    translate.Y = 0;

                    page.BeginAnimation(
                        OpacityProperty,
                        new DoubleAnimation(0.15, 1, PageFade)
                        {
                            EasingFunction = ease,
                            FillBehavior = FillBehavior.Stop,
                        });
                    translate.BeginAnimation(
                        TranslateTransform.YProperty,
                        new DoubleAnimation(14, 0, PageSlide)
                        {
                            EasingFunction = ease,
                            FillBehavior = FillBehavior.Stop,
                        });
                }
            }));
    }

    private static void ResetPages(System.Windows.Controls.Panel[] pages)
    {
        foreach (var page in pages)
        {
            page.BeginAnimation(OpacityProperty, null);
            page.Opacity = 1;
            if (page.RenderTransform is TranslateTransform translate)
            {
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                translate.Y = 0;
            }
        }
    }
}
