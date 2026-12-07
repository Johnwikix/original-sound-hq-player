using Microsoft.UI.Xaml.Controls;
using System;
using Windows.Foundation;
using WinUIMusicPlayer.Services;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>Aligns the first baselines of the format and state in each version row.</summary>
public sealed partial class MusicVersionHeadingPanel : Panel
{
    private const double FormatColumnWidth = 52;
    private const double ColumnSpacing = 12;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count != 2 || Children[0] is not TextBlock format || Children[1] is not TextBlock state)
            return base.MeasureOverride(availableSize);

        var (formatWidth, spacing) = GetColumns(availableSize.Width);
        format.Measure(new Size(formatWidth, availableSize.Height));
        state.Measure(new Size(availableSize.Width - formatWidth - spacing, availableSize.Height));

        double baseline = Math.Max(format.BaselineOffset, state.BaselineOffset);
        double height = Math.Max(format.DesiredSize.Height + baseline - format.BaselineOffset,
            state.DesiredSize.Height + baseline - state.BaselineOffset);
        double width = double.IsFinite(availableSize.Width) ? availableSize.Width : formatWidth + spacing + state.DesiredSize.Width;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count != 2 || Children[0] is not TextBlock format || Children[1] is not TextBlock state)
            return base.ArrangeOverride(finalSize);

        var (formatWidth, spacing) = GetColumns(finalSize.Width);
        double baseline = Math.Max(format.BaselineOffset, state.BaselineOffset);
        double stateStart = formatWidth + spacing;
        format.Arrange(new Rect(0, baseline - format.BaselineOffset, formatWidth, format.DesiredSize.Height));
        state.Arrange(new Rect(stateStart, baseline - state.BaselineOffset, finalSize.Width - stateStart, state.DesiredSize.Height));
        return finalSize;
    }

    private static (double FormatWidth, double Spacing) GetColumns(double availableWidth)
    {
        double spacing = Math.Min(availableWidth, ColumnSpacing);
        // Preserve a shared column across rows and leave most of the narrow layout to translated state text.
        double formatWidth = Math.Min(FormatColumnWidth * TextScaleService.Instance.TextScaleFactor, (availableWidth - spacing) * 0.4);
        return (formatWidth, spacing);
    }
}
