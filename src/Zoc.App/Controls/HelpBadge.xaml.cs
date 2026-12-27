using System.Windows.Controls;

namespace Zoc.App.Controls;

/// <summary>
/// Единый значок подсказки «i» рядом с заголовками разделов.
/// Векторный, не зависит от шрифтов Windows; текст подсказки задаётся через ToolTip.
/// </summary>
public partial class HelpBadge : UserControl
{
    public HelpBadge()
    {
        InitializeComponent();
    }
}
