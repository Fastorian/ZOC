using System.Windows;
using System.Windows.Controls.Primitives;
using Zoc.App.Services;

namespace Zoc.App.Controls;

/// <summary>
/// Popup с непрозрачными поверхностями текущей темы: выпадающие меню и подсказки
/// не наследуют прозрачность разделов основного окна и остаются легко читаемыми.
/// </summary>
public sealed class PremiumPopup : Popup
{
    public PremiumPopup()
    {
        Opened += (_, _) =>
        {
            if (Child is FrameworkElement child)
            {
                ThemeService.ApplyOpaqueWindowResources(child.Resources);
            }
        };
    }
}
