using System.Windows;
using System.Windows.Controls;
using Zoc.App.ViewModels;

namespace Zoc.App.Views;

public partial class WarpView : UserControl
{
    private bool? _compactLayout;

    public WarpView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            (DataContext as WarpViewModel)?.ResumeServiceMonitoring();
            UpdateResponsiveLayout();
        };
        Unloaded += (_, _) => (DataContext as WarpViewModel)?.PauseServiceMonitoring();
        SizeChanged += (_, _) => UpdateResponsiveLayout();
    }

    private void UpdateResponsiveLayout()
    {
        if (ModeGrid is null || ModeTile is null || ProtocolTile is null)
        {
            return;
        }

        var compact = ActualWidth > 0 && ActualWidth < 720;
        if (_compactLayout == compact)
        {
            return;
        }

        _compactLayout = compact;
        if (compact)
        {
            ModeColumn.Width = new GridLength(1, GridUnitType.Star);
            ModeGapColumn.Width = new GridLength(0);
            ProtocolColumn.Width = new GridLength(0);
            ModeRow.Height = GridLength.Auto;
            ModeGapRow.Height = new GridLength(10);
            ProtocolRow.Height = GridLength.Auto;
            Grid.SetColumn(ModeTile, 0);
            Grid.SetRow(ModeTile, 0);
            Grid.SetColumnSpan(ModeTile, 3);
            Grid.SetColumn(ProtocolTile, 0);
            Grid.SetRow(ProtocolTile, 2);
            Grid.SetColumnSpan(ProtocolTile, 3);
            ProtocolTile.Margin = new Thickness(0);
        }
        else
        {
            ModeColumn.Width = new GridLength(1, GridUnitType.Star);
            ModeGapColumn.Width = new GridLength(14);
            ProtocolColumn.Width = new GridLength(1, GridUnitType.Star);
            ModeRow.Height = GridLength.Auto;
            ModeGapRow.Height = new GridLength(0);
            ProtocolRow.Height = new GridLength(0);
            Grid.SetColumn(ModeTile, 0);
            Grid.SetRow(ModeTile, 0);
            Grid.SetColumnSpan(ModeTile, 1);
            Grid.SetColumn(ProtocolTile, 2);
            Grid.SetRow(ProtocolTile, 0);
            Grid.SetColumnSpan(ProtocolTile, 1);
            ProtocolTile.Margin = new Thickness(0);
        }
    }
}
