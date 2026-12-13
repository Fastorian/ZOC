using System.Windows.Controls;
using Zoc.App.ViewModels;

namespace Zoc.App.Views;

public partial class WarpView : UserControl
{
    public WarpView()
    {
        InitializeComponent();
        Loaded += (_, _) => (DataContext as WarpViewModel)?.ResumeServiceMonitoring();
        Unloaded += (_, _) => (DataContext as WarpViewModel)?.PauseServiceMonitoring();
    }
}
