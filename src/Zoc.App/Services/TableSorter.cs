using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace Zoc.App.Services;

/// <summary>Сортировка таблиц по клику на заголовок столбца (повторный клик — обратный порядок).</summary>
public static class TableSorter
{
    private static readonly Dictionary<string, (string Property, ListSortDirection Direction)> State = new();

    public static ListSortDirection Sort(
        string key,
        ItemsControl list,
        string property,
        ListSortDirection initialDirection = ListSortDirection.Descending)
    {
        var direction = initialDirection;
        if (State.TryGetValue(key, out var current) && current.Property == property)
        {
            direction = current.Direction == ListSortDirection.Ascending
                ? ListSortDirection.Descending
                : ListSortDirection.Ascending;
        }

        State[key] = (property, direction);

        var view = CollectionViewSource.GetDefaultView(list.ItemsSource);
        if (view is not null)
        {
            using (view.DeferRefresh())
            {
                view.SortDescriptions.Clear();
                view.SortDescriptions.Add(new SortDescription(property, direction));
            }
        }

        return direction;
    }

    public static void ApplyVisual(FrameworkElement header, ListSortDirection direction)
    {
        switch (header)
        {
            case Control control:
                control.SetResourceReference(Control.ForegroundProperty, "TextBrush");
                break;
            case TextBlock text:
                text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                break;
        }

        header.ToolTip = direction == ListSortDirection.Ascending
            ? "Сортировка: по возрастанию"
            : "Сортировка: по убыванию";
    }
}
