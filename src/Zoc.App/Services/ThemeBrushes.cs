using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace Zoc.App.Services;

public static class ThemeBrushes
{
    public static Brush Get(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
}
