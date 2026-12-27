using System;
using System.Windows;
using System.Windows.Controls;

namespace Zoc.App.Controls;

/// <summary>
/// Сетка с фиксированным числом колонок, заполняемая по столбцам:
/// элементы идут сверху вниз в первой колонке, затем сверху вниз во второй и т.д.
/// Нужна для списка стратегий Zapret, чтобы порядок чтения был «столбец за столбцом».
/// </summary>
public sealed class ColumnMajorUniformGrid : Panel
{
    public static readonly DependencyProperty ColumnsProperty =
        DependencyProperty.Register(
            nameof(Columns),
            typeof(int),
            typeof(ColumnMajorUniformGrid),
            new FrameworkPropertyMetadata(2, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public int Columns
    {
        get => (int)GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    private int GetColumns(int count) => Math.Max(1, Math.Min(Columns, Math.Max(1, count)));

    private static int GetRows(int count, int columns) => Math.Max(1, (int)Math.Ceiling(count / (double)columns));

    protected override Size MeasureOverride(Size availableSize)
    {
        var count = InternalChildren.Count;
        if (count == 0)
        {
            return new Size(0, 0);
        }

        var columns = GetColumns(count);
        var rows = GetRows(count, columns);
        var cellWidth = double.IsInfinity(availableSize.Width)
            ? double.PositiveInfinity
            : Math.Max(0, availableSize.Width / columns);
        var rowHeights = new double[rows];
        var maxCellWidth = 0.0;

        for (var i = 0; i < count; i++)
        {
            var child = InternalChildren[i];
            if (child is null)
            {
                continue;
            }

            child.Measure(new Size(cellWidth, double.PositiveInfinity));
            var row = i % rows;
            rowHeights[row] = Math.Max(rowHeights[row], child.DesiredSize.Height);
            if (double.IsInfinity(cellWidth))
            {
                maxCellWidth = Math.Max(maxCellWidth, child.DesiredSize.Width);
            }
        }

        var totalHeight = 0.0;
        for (var r = 0; r < rows; r++)
        {
            totalHeight += rowHeights[r];
        }

        var width = double.IsInfinity(availableSize.Width) ? maxCellWidth * columns : availableSize.Width;
        return new Size(width, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var count = InternalChildren.Count;
        if (count == 0)
        {
            return finalSize;
        }

        var columns = GetColumns(count);
        var rows = GetRows(count, columns);
        var cellWidth = finalSize.Width / columns;
        var rowHeights = new double[rows];
        for (var i = 0; i < count; i++)
        {
            var child = InternalChildren[i];
            if (child is null)
            {
                continue;
            }

            var row = i % rows;
            rowHeights[row] = Math.Max(rowHeights[row], child.DesiredSize.Height);
        }

        var rowTops = new double[rows];
        var y = 0.0;
        for (var r = 0; r < rows; r++)
        {
            rowTops[r] = y;
            y += rowHeights[r];
        }

        for (var i = 0; i < count; i++)
        {
            var child = InternalChildren[i];
            if (child is null)
            {
                continue;
            }

            var column = i / rows;
            var row = i % rows;
            child.Arrange(new Rect(column * cellWidth, rowTops[row], cellWidth, rowHeights[row]));
        }

        return finalSize;
    }
}
