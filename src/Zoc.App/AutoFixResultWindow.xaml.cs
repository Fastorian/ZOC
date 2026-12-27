using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using Zoc.App.Services;

namespace Zoc.App;

public partial class AutoFixResultWindow : Window
{
    public AutoFixResultWindow(
        string serviceName,
        string detail,
        IReadOnlyList<string> changes,
        IReadOnlyList<string> diagnostics)
    {
        InitializeComponent();
        WindowAnimations.Enable(this);
        TitleText.Text = $"{serviceName} открывается";
        SubtitleText.Text = detail;

        DiagnosticsList.ItemsSource = diagnostics;
        if (diagnostics.Count == 0)
        {
            DiagnosticsTitle.Visibility = Visibility.Collapsed;
            DiagnosticsList.Visibility = Visibility.Collapsed;
        }

        if (changes.Count == 0)
        {
            ChangesTitle.Visibility = Visibility.Collapsed;
            ChangesList.Visibility = Visibility.Collapsed;
            NoChangesText.Visibility = Visibility.Visible;
            RevertButton.Visibility = Visibility.Collapsed;
            ApplyButton.Content = "Закрыть";
        }
        else
        {
            ChangesList.ItemsSource = changes;
        }
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void Revert_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
    }
}
