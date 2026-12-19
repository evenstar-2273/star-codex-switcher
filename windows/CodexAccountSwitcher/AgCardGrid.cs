using System;
using System.Windows;
using System.Windows.Controls;

namespace CodexAccountSwitcher;

// Cockpit uses auto-fill, minmax(min(320px, 100%), 1fr) and a 16px gap.
// Each card owns half the gap. Only cards in the same row share a height.
public sealed class AgCardGrid : Panel
{
    private const double CellWidth = 320 + 16;
    private int columns = 1;

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : CellWidth;
        columns = Math.Max(1, (int)(width / CellWidth));
        return LayoutRows(width, measure: true);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        LayoutRows(finalSize.Width, measure: false);
        return finalSize;
    }

    private Size LayoutRows(double width, bool measure)
    {
        var cell = new Size(width / columns, double.PositiveInfinity);
        double top = 0;
        for (var first = 0; first < InternalChildren.Count; first += columns) {
            var end = Math.Min(first + columns, InternalChildren.Count);
            double height = 0;
            for (var i = first; i < end; i++) {
                var child = InternalChildren[i];
                if (measure) child.Measure(cell);
                height = Math.Max(height, child.DesiredSize.Height);
            }
            if (!measure) {
                for (var i = first; i < end; i++)
                    InternalChildren[i].Arrange(new Rect((i - first) * cell.Width, top, cell.Width, height));
            }
            top += height;
        }
        return new Size(width, top);
    }
}
