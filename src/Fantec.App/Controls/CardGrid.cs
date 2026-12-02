using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Fantec.App.Controls;

/// <summary>Wrapping grid of equal-width cards; each row is as tall as its tallest card and cards keep their own height.</summary>
public sealed partial class CardGrid : Panel
{
    public double MinItemWidth { get; set; } = 214;
    public double Spacing { get; set; } = 12;

    private int Columns(double width) =>
        double.IsInfinity(width) ? Math.Max(1, Children.Count) : Math.Max(1, (int)((width + Spacing) / (MinItemWidth + Spacing)));

    private double ItemWidth(double width, int columns) =>
        double.IsInfinity(width) ? MinItemWidth : Math.Max(0, (width - Spacing * (columns - 1)) / columns);

    protected override Size MeasureOverride(Size availableSize)
    {
        var columns = Columns(availableSize.Width);
        var itemWidth = ItemWidth(availableSize.Width, columns);
        double height = 0, row = 0;
        for (var i = 0; i < Children.Count; i++)
        {
            var child = Children[i];
            child.Measure(new Size(itemWidth, double.PositiveInfinity));
            row = Math.Max(row, child.DesiredSize.Height);
            if (i % columns == columns - 1 || i == Children.Count - 1)
            {
                height += row + (height > 0 ? Spacing : 0);
                row = 0;
            }
        }
        var width = double.IsInfinity(availableSize.Width) ? columns * itemWidth + (columns - 1) * Spacing : availableSize.Width;
        return new Size(Children.Count == 0 ? 0 : width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var columns = Columns(finalSize.Width);
        var itemWidth = ItemWidth(finalSize.Width, columns);
        double y = 0;
        for (var start = 0; start < Children.Count; start += columns)
        {
            double row = 0;
            for (var i = start; i < Math.Min(start + columns, Children.Count); i++) row = Math.Max(row, Children[i].DesiredSize.Height);
            for (var i = start; i < Math.Min(start + columns, Children.Count); i++)
            {
                var child = Children[i];
                child.Arrange(new Rect((i - start) * (itemWidth + Spacing), y, itemWidth, child.DesiredSize.Height));
            }
            y += row + Spacing;
        }
        return finalSize;
    }
}
