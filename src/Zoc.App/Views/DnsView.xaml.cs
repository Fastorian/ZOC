using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Zoc.App.Services;

namespace Zoc.App.Views;

public partial class DnsView : UserControl
{
    public DnsView()
    {
        InitializeComponent();
    }

    private void Sort_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string property } header)
        {
            var direction = TableSorter.Sort("dns", DnsResultsList, property);
            TableSorter.ApplyVisual(header, direction);
        }
    }
}
