using System.Windows;
using System.Windows.Controls;
using Zoc.App.ViewModels;

namespace Zoc.App.Views;

public partial class TelegramView : UserControl
{
    private bool? _compactLayout;

    public TelegramView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            (DataContext as TelegramViewModel)?.ResumeLiveMonitoring();
            UpdateResponsiveLayout();
        };
        Unloaded += (_, _) => (DataContext as TelegramViewModel)?.PauseLiveMonitoring();
        SizeChanged += (_, _) => UpdateResponsiveLayout();
    }

    private void UpdateResponsiveLayout()
    {
        if (BasicFieldsGrid is null || SecretBuffersGrid is null || DomainsGrid is null)
        {
            return;
        }

        var compact = ActualWidth > 0 && ActualWidth < 760;
        if (_compactLayout == compact)
        {
            return;
        }

        _compactLayout = compact;
        if (compact)
        {
            ApplyCompactLayout();
        }
        else
        {
            ApplyWideLayout();
        }
    }

    private void ApplyCompactLayout()
    {
        BasicCol0.Width = new GridLength(1, GridUnitType.Star);
        BasicCol1.Width = new GridLength(0);
        BasicCol2.Width = new GridLength(0);
        BasicCol3.Width = new GridLength(0);
        BasicCol4.Width = new GridLength(0);
        BasicRow0.Height = GridLength.Auto;
        BasicRow1.Height = new GridLength(10);
        BasicRow2.Height = GridLength.Auto;
        BasicRow3.Height = new GridLength(10);
        BasicRow4.Height = GridLength.Auto;
        Place(HostBlock, 0, 0, 5);
        Place(PortBlock, 0, 2, 5);
        Place(FakeTlsBlock, 0, 4, 5);

        SecretCol0.Width = new GridLength(1, GridUnitType.Star);
        SecretCol1.Width = new GridLength(0);
        SecretCol2.Width = new GridLength(0);
        SecretRow0.Height = GridLength.Auto;
        SecretRow1.Height = new GridLength(10);
        SecretRow2.Height = GridLength.Auto;
        Place(SecretBlock, 0, 0, 3);
        Place(BuffersBlock, 0, 2, 3);

        DomainsCol0.Width = new GridLength(1, GridUnitType.Star);
        DomainsCol1.Width = new GridLength(0);
        DomainsCol2.Width = new GridLength(0);
        DomainsRow0.Height = GridLength.Auto;
        DomainsRow1.Height = new GridLength(10);
        DomainsRow2.Height = GridLength.Auto;
        Place(CfDomainsBlock, 0, 0, 3);
        Place(WorkerDomainsBlock, 0, 2, 3);
    }

    private void ApplyWideLayout()
    {
        BasicCol0.Width = new GridLength(1, GridUnitType.Star);
        BasicCol1.Width = new GridLength(12);
        BasicCol2.Width = new GridLength(130);
        BasicCol3.Width = new GridLength(12);
        BasicCol4.Width = new GridLength(1, GridUnitType.Star);
        BasicRow0.Height = GridLength.Auto;
        BasicRow1.Height = new GridLength(0);
        BasicRow2.Height = new GridLength(0);
        BasicRow3.Height = new GridLength(0);
        BasicRow4.Height = new GridLength(0);
        Place(HostBlock, 0, 0, 1);
        Place(PortBlock, 2, 0, 1);
        Place(FakeTlsBlock, 4, 0, 1);

        SecretCol0.Width = new GridLength(2, GridUnitType.Star);
        SecretCol1.Width = new GridLength(14);
        SecretCol2.Width = new GridLength(3, GridUnitType.Star);
        SecretRow0.Height = GridLength.Auto;
        SecretRow1.Height = new GridLength(0);
        SecretRow2.Height = new GridLength(0);
        Place(SecretBlock, 0, 0, 1);
        Place(BuffersBlock, 2, 0, 1);

        DomainsCol0.Width = new GridLength(1, GridUnitType.Star);
        DomainsCol1.Width = new GridLength(12);
        DomainsCol2.Width = new GridLength(1, GridUnitType.Star);
        DomainsRow0.Height = GridLength.Auto;
        DomainsRow1.Height = new GridLength(0);
        DomainsRow2.Height = new GridLength(0);
        Place(CfDomainsBlock, 0, 0, 1);
        Place(WorkerDomainsBlock, 2, 0, 1);
    }

    private static void Place(FrameworkElement element, int column, int row, int columnSpan)
    {
        Grid.SetColumn(element, column);
        Grid.SetRow(element, row);
        Grid.SetColumnSpan(element, columnSpan);
    }
}
