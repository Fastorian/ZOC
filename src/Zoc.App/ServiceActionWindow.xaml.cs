using System.Windows;
using System.Windows.Media;
using Zoc.App.Services;
using Zoc.App.ViewModels;

namespace Zoc.App;

public enum ServiceAction
{
    AutoFix,
    GoDns,
    OpenSite,
    Close,
}

public partial class ServiceActionWindow : Window
{
    public ServiceActionWindow(ServiceTileRow service)
    {
        InitializeComponent();
        WindowAnimations.Enable(this);

        ServiceName = service.Name;
        IconText = service.Icon;
        IconBackground = service.IconBackground;
        IconForeground = service.IconForeground;
        DataContext = this;

        StateText.Text = service.StateLabel;
        StateText.Foreground = (Brush)FindResource(service.Health switch
        {
            ServiceHealth.Ok => "SuccessBrush",
            ServiceHealth.Partial => "WarningBrush",
            ServiceHealth.Down or ServiceHealth.Region => "DangerBrush",
            _ => "MutedBrush",
        });

        MessageText.Text = service.Advice;
        if (service.IconImage is not null)
        {
            IconImage.Source = service.IconImage;
        }
        else
        {
            IconImage.Visibility = Visibility.Collapsed;
        }
    }

    public string ServiceName { get; }
    public string IconText { get; }
    public Brush IconBackground { get; }
    public Brush IconForeground { get; }
    public ServiceAction Action { get; private set; } = ServiceAction.Close;

    private void AutoFix_Click(object sender, RoutedEventArgs e)
    {
        Action = ServiceAction.AutoFix;
        DialogResult = true;
        Close();
    }

    private void OpenSite_Click(object sender, RoutedEventArgs e)
    {
        Action = ServiceAction.OpenSite;
        DialogResult = true;
        Close();
    }

    private void GoDns_Click(object sender, RoutedEventArgs e)
    {
        Action = ServiceAction.GoDns;
        DialogResult = true;
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Action = ServiceAction.Close;
        DialogResult = false;
        Close();
    }
}
