using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;

namespace WinUIMusicPlayer.View;

public sealed partial class MusicBrowsePage
{
    internal const double ReflowLibraryHeaderAt = 880;
    internal const double CompactLibraryHeaderAt = 540;

    private void TopPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;
        bool reflow = width < ReflowLibraryHeaderAt;
        bool compact = width < CompactLibraryHeaderAt;
        Grid.SetRow(LibraryTools, reflow ? 1 : 0);
        Grid.SetColumn(LibraryTools, reflow ? 0 : 1);
        Grid.SetColumnSpan(LibraryTools, reflow ? 2 : 1);
        LibraryTools.Margin = reflow ? new Thickness(8, 0, 10, 5) : new Thickness(0, 10, 16, 10);
        LibraryHeading.Visibility = width < 420 ? Visibility.Collapsed : Visibility.Visible;
        double filterWidth = compact ? Math.Clamp((width - 110) / 3, 52, 130) : 130;
        UsbDeviceCombox.MaxWidth = compact ? filterWidth : 160;
        SourceComboBox.Width = filterWidth;
        SortByComboBox.Width = filterWidth;
    }
}
