using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Zoc.App.Native;
using Zoc.App.Services;

namespace Zoc.App;

/// <summary>
/// Small always-on-top window with the current converter progress and a cancel button.
/// It is independent of the main window, so progress stays visible when ZOC is minimised.
/// </summary>
public sealed class ConverterProgressWindow : Window
{
    private static ConverterProgressWindow? _current;
    private readonly OperationManager _operation;

    private ConverterProgressWindow()
    {
        _operation = OperationManager.Current;
        Title = "Конвертация";
        Width = 390;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SetResourceReference(FontFamilyProperty, "AppFont");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var title = new TextBlock
        {
            Text = "Конвертация",
            FontSize = Zoc.App.Services.ThemeService.ScaleFont(16),
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var percent = new TextBlock
        {
            FontSize = Zoc.App.Services.ThemeService.ScaleFont(14),
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        percent.SetBinding(
            TextBlock.TextProperty,
            new Binding(nameof(OperationManager.PercentText)) { Source = _operation });
        var header = new Grid();
        header.Children.Add(title);
        header.Children.Add(percent);

        var status = new TextBlock
        {
            FontSize = Zoc.App.Services.ThemeService.ScaleFont(11.5),
            Opacity = 0.75,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 5, 0, 0),
        };
        status.SetBinding(
            TextBlock.TextProperty,
            new Binding(nameof(OperationManager.Status)) { Source = _operation });

        var bar = new ProgressBar
        {
            Height = 9,
            Margin = new Thickness(0, 11, 0, 0),
            Minimum = 0,
            Maximum = 100,
        };
        bar.SetBinding(
            ProgressBar.ValueProperty,
            new Binding(nameof(OperationManager.Percent))
            {
                Source = _operation,
                Mode = BindingMode.OneWay,
            });
        bar.SetBinding(
            ProgressBar.IsIndeterminateProperty,
            new Binding(nameof(OperationManager.IsIndeterminate))
            {
                Source = _operation,
                Mode = BindingMode.OneWay,
            });
        if (Application.Current?.TryFindResource("AccentBrush") is Brush accent)
        {
            bar.Foreground = accent;
        }

        var cancel = new Button
        {
            Content = "Отменить",
            Padding = new Thickness(16, 6, 16, 6),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        if (Application.Current?.TryFindResource("GhostButton") is Style ghost)
        {
            cancel.Style = ghost;
        }

        cancel.SetBinding(
            Button.CommandProperty,
            new Binding(nameof(OperationManager.CancelCommand)) { Source = _operation });
        cancel.SetBinding(
            IsEnabledProperty,
            new Binding(nameof(OperationManager.CanCancel)) { Source = _operation });

        var panel = new StackPanel();
        panel.Children.Add(header);
        panel.Children.Add(status);
        panel.Children.Add(bar);
        panel.Children.Add(cancel);

        var card = new Border
        {
            Padding = new Thickness(18),
            BorderThickness = new Thickness(1),
            Child = panel,
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush");
        card.SetResourceReference(Border.CornerRadiusProperty, "PanelRadius");
        Content = card;

        _operation.PropertyChanged += OnOperationChanged;
        Closed += (_, _) =>
        {
            _operation.PropertyChanged -= OnOperationChanged;
            if (ReferenceEquals(_current, this))
            {
                _current = null;
            }
        };
        Loaded += (_, _) => PositionBottomRight();
    }

    public static ConverterProgressWindow? TryShow()
    {
        var app = Application.Current;
        if (app?.Dispatcher is null || !app.Dispatcher.CheckAccess())
        {
            return null;
        }

        CloseCurrent();
        var window = new ConverterProgressWindow();
        _current = window;
        window.Show();
        return window;
    }

    public static void CloseCurrent()
    {
        var window = _current;
        if (window is null)
        {
            return;
        }

        _current = null;
        if (window.Dispatcher.CheckAccess())
        {
            window.Close();
        }
        else
        {
            window.Dispatcher.BeginInvoke(
                DispatcherPriority.Normal,
                new Action(window.Close));
        }
    }

    private void OnOperationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OperationManager.IsBusy) && !_operation.IsBusy)
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            if (Dispatcher.CheckAccess())
            {
                Close();
            }
            else
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(Close));
            }
        }
    }

    private void PositionBottomRight()
    {
        var point = Win32.GetCursorPos(out var cursor)
            ? cursor
            : new Win32.POINT { X = 0, Y = 0 };
        var work = Win32.WorkAreaAt(point);
        var dpi = VisualTreeHelper.GetDpi(this);
        var width = ActualWidth * dpi.DpiScaleX;
        var height = ActualHeight * dpi.DpiScaleY;
        var marginX = 24 * dpi.DpiScaleX;
        var marginY = 24 * dpi.DpiScaleY;
        var x = (int)Math.Max(work.Left + marginX, work.Right - width - marginX);
        var y = (int)Math.Max(work.Top + marginY, work.Bottom - height - marginY);
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            Win32.SetWindowPos(
                handle,
                new IntPtr(-1),
                x,
                y,
                0,
                0,
                Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        }
    }
}
