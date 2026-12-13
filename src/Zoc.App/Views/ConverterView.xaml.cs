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

    public ConverterView()
    {
        InitializeComponent();
    }

    private void PageTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        PageScroll.ScrollToTop();
        PageScroll.ScrollToHorizontalOffset(0);
        AnimateCurrentPage();
    }

    private void WheelTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        PageScroll.ScrollToTop();
        PageScroll.ScrollToHorizontalOffset(0);
        AnimateCurrentPage();
    }

    private void AnimateCurrentPage()
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            foreach (var page in new[] { WheelPage, TemplatesPage, QualityPage, ToolsPage, ResultsPage })
            {
                page.BeginAnimation(OpacityProperty, null);
                page.Opacity = 1;
                if (page.RenderTransform is TranslateTransform translate)
                {
                    translate.BeginAnimation(TranslateTransform.YProperty, null);
                    translate.Y = 0;
                }
            }

            return;
        }

        Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded,
            new Action(() =>
            {
                foreach (var page in new[] { WheelPage, TemplatesPage, QualityPage, ToolsPage, ResultsPage })
                {
                    if (page.Visibility != Visibility.Visible)
                    {
                        continue;
                    }

                    var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                    page.BeginAnimation(
                        OpacityProperty,
                        new DoubleAnimation(0.15, 1, PageFade) { EasingFunction = ease });

                    if (page.RenderTransform is not TranslateTransform translate)
                    {
                        translate = new TranslateTransform();
                        page.RenderTransform = translate;
                    }

                    translate.BeginAnimation(
                        TranslateTransform.YProperty,
                        new DoubleAnimation(14, 0, PageSlide) { EasingFunction = ease });
                }
            }));
    }
}
