using System.Windows;
using System.Windows.Controls;

namespace ResMonitor.Controls;

/// <summary>
/// Grid of tiles with a fixed number of columns. Unlike UniformGrid, an incomplete last row is
/// stretched to the full width (5 tiles in 2 columns → 2 + 2 + 1 wide), and each row is only as
/// tall as its tallest tile.
/// Horizontal orientation is the same grid transposed: <see cref="Columns"/> becomes the number of
/// rows, tiles fill it column by column, every column is <see cref="CellWidth"/> wide and an
/// incomplete last column is stretched to the full height.
/// </summary>
public sealed class TileGrid : Panel
{
    public static readonly DependencyProperty ColumnsProperty = DependencyProperty.Register(
        nameof(Columns), typeof(int), typeof(TileGrid),
        new FrameworkPropertyMetadata(2, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty OrientationProperty = DependencyProperty.Register(
        nameof(Orientation), typeof(Orientation), typeof(TileGrid),
        new FrameworkPropertyMetadata(Orientation.Vertical, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty CellWidthProperty = DependencyProperty.Register(
        nameof(CellWidth), typeof(double), typeof(TileGrid),
        new FrameworkPropertyMetadata(180d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public int Columns
    {
        get => (int)GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    /// <summary>Vertical (default): rows of <see cref="Columns"/> tiles. Horizontal: transposed.</summary>
    public Orientation Orientation
    {
        get => (Orientation)GetValue(OrientationProperty);
        set => SetValue(OrientationProperty, value);
    }

    /// <summary>Horizontal orientation: width of one tile column.</summary>
    public double CellWidth
    {
        get => (double)GetValue(CellWidthProperty);
        set => SetValue(CellWidthProperty, value);
    }

    private bool IsHorizontal => Orientation == Orientation.Horizontal;

    private double SafeCellWidth => double.IsFinite(CellWidth) && CellWidth > 0 ? CellWidth : 180;

    private List<UIElement> Visible()
        => InternalChildren.Cast<UIElement>().Where(c => c.Visibility != Visibility.Collapsed).ToList();

    /// <summary>Chunks of <see cref="Columns"/> tiles: rows (vertical) or columns (horizontal).</summary>
    private IEnumerable<List<UIElement>> Lines(List<UIElement> items)
    {
        var size = Math.Max(1, Columns);
        for (var i = 0; i < items.Count; i += size)
            yield return items.GetRange(i, Math.Min(size, items.Count - i));
    }

    protected override Size MeasureOverride(Size available)
    {
        foreach (UIElement child in InternalChildren)
            if (child.Visibility == Visibility.Collapsed) child.Measure(new Size(0, 0));

        return IsHorizontal ? MeasureHorizontal() : MeasureVertical(available);
    }

    protected override Size ArrangeOverride(Size final)
    {
        foreach (UIElement child in InternalChildren)
            if (child.Visibility == Visibility.Collapsed) child.Arrange(new Rect());

        if (IsHorizontal) ArrangeHorizontal(final);
        else ArrangeVertical(final);
        return final;
    }

    // ------------------------------------------------------------- vertical

    private Size MeasureVertical(Size available)
    {
        var items = Visible();
        var columns = Math.Max(1, Columns);
        var width = double.IsInfinity(available.Width) ? 0 : available.Width;

        double height = 0, maxRowWidth = 0;
        foreach (var row in Lines(items))
        {
            var cellWidth = width > 0 ? width / row.Count : double.PositiveInfinity;
            double rowHeight = 0, rowWidth = 0;
            foreach (var child in row)
            {
                child.Measure(new Size(cellWidth, double.PositiveInfinity));
                rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
                rowWidth += child.DesiredSize.Width;
            }

            height += rowHeight;
            maxRowWidth = Math.Max(maxRowWidth, rowWidth * columns / row.Count);
        }

        return new Size(width > 0 ? width : maxRowWidth, height);
    }

    private void ArrangeVertical(Size final)
    {
        double y = 0;
        foreach (var row in Lines(Visible()))
        {
            var cellWidth = final.Width / row.Count;
            var rowHeight = row.Max(c => c.DesiredSize.Height);
            for (var i = 0; i < row.Count; i++)
                row[i].Arrange(new Rect(i * cellWidth, y, cellWidth, rowHeight));
            y += rowHeight;
        }
    }

    // ----------------------------------------------------------- horizontal

    /// <summary>
    /// Row heights shared by the full columns (so tiles line up across them). Columns shorter than
    /// <see cref="Columns"/> (only the last one can be) stretch their tiles over the full height instead.
    /// </summary>
    private double[] RowHeights(List<List<UIElement>> columns)
    {
        var rows = Math.Max(1, Columns);
        var heights = new double[rows];
        foreach (var column in columns.Where(c => c.Count == rows))
            for (var r = 0; r < rows; r++)
                heights[r] = Math.Max(heights[r], column[r].DesiredSize.Height);
        return heights;
    }

    private Size MeasureHorizontal()
    {
        var cellWidth = SafeCellWidth;
        var columns = Lines(Visible()).ToList();
        foreach (var child in columns.SelectMany(c => c))
            child.Measure(new Size(cellWidth, double.PositiveInfinity));

        var height = RowHeights(columns).Sum();
        foreach (var column in columns)
            height = Math.Max(height, column.Sum(c => c.DesiredSize.Height));

        return new Size(columns.Count * cellWidth, height);
    }

    private void ArrangeHorizontal(Size final)
    {
        var columns = Lines(Visible()).ToList();
        if (columns.Count == 0) return;

        var cellWidth = final.Width / columns.Count;
        var rows = Math.Max(1, Columns);

        // Full columns: shared row heights, extra height (taller neighbour group) spread evenly.
        var heights = RowHeights(columns);
        var extra = Math.Max(0, final.Height - heights.Sum()) / rows;

        for (var x = 0; x < columns.Count; x++)
        {
            var column = columns[x];
            var left = x * cellWidth;
            double y = 0;

            if (column.Count == rows)
            {
                for (var r = 0; r < rows; r++)
                {
                    var h = heights[r] + extra;
                    column[r].Arrange(new Rect(left, y, cellWidth, h));
                    y += h;
                }
            }
            else
            {
                // Incomplete column: its tiles share the full height.
                var spare = Math.Max(0, final.Height - column.Sum(c => c.DesiredSize.Height)) / column.Count;
                foreach (var child in column)
                {
                    var h = child.DesiredSize.Height + spare;
                    child.Arrange(new Rect(left, y, cellWidth, h));
                    y += h;
                }
            }
        }
    }
}
