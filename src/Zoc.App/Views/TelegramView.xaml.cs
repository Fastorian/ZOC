using System.Windows.Controls;
using Zoc.App.ViewModels;

namespace Zoc.App.Views;

public partial class TelegramView : UserControl
{
    public TelegramView()
    {
        InitializeComponent();
        Loaded += (_, _) => (DataContext as TelegramViewModel)?.ResumeLiveMonitoring();
        Unloaded += (_, _) => (DataContext as TelegramViewModel)?.PauseLiveMonitoring();
    }
}
