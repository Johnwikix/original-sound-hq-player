using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using Windows.Foundation;
using WinUIMusicPlayer.Services;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>Keeps library navigation and filters on the same row when their measured widths fit.</summary>
public sealed partial class MusicLibraryHeaderPanel : Panel
{
    private const double ColumnSpacing = 16;
    private const double BottomSpacingWhenStacked = 6;
    private bool _stacked;

    public MusicLibraryHeaderPanel() => UiLayoutDiagnostics.Track(this);

    protected override Size MeasureOverride(Size availableSize)
    {
        UiLayoutDiagnostics.Measure(this, availableSize);
        if (Children.Count != 2) return base.MeasureOverride(availableSize);
        var navigation = Children[0];
        var filters = Children[1];

        // Measure both groups at their preferred width before the available width can compress them.
        var naturalSize = new Size(double.PositiveInfinity, availableSize.Height);
        navigation.Measure(naturalSize);
        filters.Measure(naturalSize);
        double combinedWidth = navigation.DesiredSize.Width + ColumnSpacing + filters.DesiredSize.Width;
        _stacked = combinedWidth > availableSize.Width;
        if (!_stacked)
            return new Size(combinedWidth, Math.Max(navigation.DesiredSize.Height, filters.DesiredSize.Height));

        navigation.Measure(availableSize);
        filters.Measure(availableSize);
        return new Size(Math.Max(navigation.DesiredSize.Width, filters.DesiredSize.Width),
            navigation.DesiredSize.Height + filters.DesiredSize.Height + BottomSpacingWhenStacked);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        UiLayoutDiagnostics.Arrange(this, finalSize);
        if (Children.Count != 2) return base.ArrangeOverride(finalSize);
        var navigation = Children[0];
        var filters = Children[1];
        double navigationHeight = navigation.DesiredSize.Height;
        double filterHeight = filters.DesiredSize.Height;
        double rowHeight = Math.Max(navigationHeight, filterHeight);
        double navigationTop = _stacked ? 0 : (rowHeight - navigationHeight) / 2;
        double filtersTop = _stacked ? navigationHeight : (rowHeight - filterHeight) / 2;

        ArrangeGroup(navigation, finalSize.Width, navigationTop, rightAligned: false);
        ArrangeGroup(filters, finalSize.Width, filtersTop, rightAligned: true);
        return finalSize;
    }

    private static void ArrangeGroup(UIElement element, double availableWidth, double top, bool rightAligned)
    {
        var size = element.DesiredSize;
        double width = Math.Min(availableWidth, size.Width);
        element.Arrange(new Rect(rightAligned ? availableWidth - width : 0, top, width, size.Height));
    }
}

/// <summary>Wraps the library filters and right-aligns each row with spacing only between controls.</summary>
public sealed partial class MusicLibraryFilterPanel : Panel
{
    private const double ColumnSpacing = 8;
    private const double RowSpacing = 6;

    public MusicLibraryFilterPanel() => UiLayoutDiagnostics.Track(this);

    protected override Size MeasureOverride(Size availableSize)
    {
        UiLayoutDiagnostics.Measure(this, availableSize);
        return LayoutRows(availableSize, arrange: false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        UiLayoutDiagnostics.Arrange(this, finalSize);
        LayoutRows(finalSize, arrange: true);
        return finalSize;
    }

    private Size LayoutRows(Size size, bool arrange)
    {
        int start = 0;
        double rowWidth = 0, rowHeight = 0, widestRow = 0, top = 0;
        for (int index = 0; index < Children.Count; index++)
        {
            var child = Children[index];
            if (!arrange) child.Measure(size);
            if (child.Visibility == Visibility.Collapsed)
            {
                if (arrange) child.Arrange(new Rect());
                continue;
            }

            double childWidth = Math.Min(size.Width, child.DesiredSize.Width);
            double widthWithGap = rowWidth + ColumnSpacing + childWidth;
            if (rowHeight > 0 && widthWithGap > size.Width)
            {
                if (arrange) ArrangeRow(start, index, size.Width - rowWidth, top, rowHeight, size.Width);
                widestRow = Math.Max(widestRow, rowWidth);
                top += rowHeight + RowSpacing;
                start = index;
                rowWidth = 0;
                rowHeight = 0;
            }

            rowWidth = rowHeight > 0 ? rowWidth + ColumnSpacing + childWidth : childWidth;
            rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
        }

        if (arrange && rowHeight > 0) ArrangeRow(start, Children.Count, size.Width - rowWidth, top, rowHeight, size.Width);
        return new Size(Math.Max(widestRow, rowWidth), top + rowHeight);
    }

    private void ArrangeRow(int start, int end, double left, double top, double height, double availableWidth)
    {
        for (int index = start; index < end; index++)
        {
            var child = Children[index];
            if (child.Visibility == Visibility.Collapsed) continue;
            var desired = child.DesiredSize;
            double width = Math.Min(availableWidth, desired.Width);
            child.Arrange(new Rect(left, top + (height - desired.Height) / 2, width, desired.Height));
            left += width + ColumnSpacing;
        }
    }
}
