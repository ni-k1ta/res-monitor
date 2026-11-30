using System.Windows;
using System.Windows.Controls;

namespace ResMonitor.Controls;

/// <summary>
/// Grid of tiles with a fixed number of columns. Unlike UniformGrid, an incomplete last row is
/// stretched to the full width (5 tiles in 2 columns → 2 + 2 + 1 wide), and each row is only as
/// tall as its tallest tile.
/// </summary>
public sealed class TileGrid : Panel
{
    public static readonly DependencyProperty ColumnsProperty = DependencyProperty.Register(
        nameof(Columns), typeof(int), typeof(TileGrid),
        new FrameworkPropertyMetadata(2, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public int Columns
    {
        get => (int)GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    private List<UIElement> Visible()
        => InternalChildren.Cast<UIElement>().Where(c => c.Visibility != Visibility.Collapsed).ToList();

    private IEnumerable<List<UIElement>> Rows(List<UIElement> items)
    {
        var columns = Math.Max(1, Columns);
        for (var i = 0; i < items.Count; i += columns)
            yield return items.GetRange(i, Math.Min(columns, items.Count - i));
    }

    protected override Size MeasureOverride(Size available)
    {
        foreach (UIElement child in InternalChildren)
            if (child.Visibility == Visibility.Collapsed) child.Measure(new Size(0, 0));

        var items = Visible();
        var columns = Math.Max(1, Columns);
        var width = double.IsInfinity(available.Width) ? 0 : available.Width;

        double height = 0, maxRowWidth = 0;
        foreach (var row in Rows(items))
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

    protected override Size ArrangeOverride(Size final)
    {
        foreach (UIElement child in InternalChildren)
            if (child.Visibility == Visibility.Collapsed) child.Arrange(new Rect());

        double y = 0;
        foreach (var row in Rows(Visible()))
        {
            var cellWidth = final.Width / row.Count;
            var rowHeight = row.Max(c => c.DesiredSize.Height);
            for (var i = 0; i < row.Count; i++)
                row[i].Arrange(new Rect(i * cellWidth, y, cellWidth, rowHeight));
            y += rowHeight;
        }

        return final;
    }
}
