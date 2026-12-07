using System.Xml.Linq;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using WinUIMusicPlayer.View.Controls;

internal static class LibraryHeaderChecks
{
    internal static async Task RunAsync(string output)
    {
        File.WriteAllText(output, string.Empty);
        using var stream = typeof(LibraryHeaderChecks).Assembly.GetManifestResourceStream("ProductionMusicBrowsePage.xaml")!;
        var production = XDocument.Load(stream);
        var markup = production.Descendants().Single(node => node.Name.LocalName == nameof(MusicLibraryHeaderPanel));
        Check(markup.Attribute("Margin")?.Value == "16,0,16,0" && markup.Attribute("SizeChanged") is null,
            "production header uses one symmetric margin and no size-change callback", output);
        Check(markup.Elements().Last().Name.LocalName == nameof(MusicLibraryFilterPanel),
            "production filter rows use the right-aligned panel", output);

        var heading = new TextBlock { Text = "音乐库", FontSize = 28, TextWrapping = TextWrapping.Wrap };
        var selector = new SelectorBar();
        foreach (string text in new[] { "歌曲", "专辑", "歌手", "最爱" })
            selector.Items.Add(new SelectorBarItem { Text = text, FontSize = 18 });
        selector.SelectedItem = selector.Items[0];
        var navigation = new WrapPanel { Margin = new Thickness(0, 10, 0, 10), HorizontalSpacing = 16, VerticalSpacing = 4 };
        navigation.Children.Add(heading);
        navigation.Children.Add(selector);

        var usb = Combo("A very long removable device name", 12);
        usb.MaxWidth = 160;
        usb.Visibility = Visibility.Collapsed;
        var source = Combo("所有来源", 12);
        source.Width = 130;
        var sort = Combo("默认排序", 12);
        sort.Width = 130;
        var filters = new MusicLibraryFilterPanel();
        filters.Children.Add(usb);
        filters.Children.Add(source);
        filters.Children.Add(sort);
        var header = new MusicLibraryHeaderPanel { Margin = new Thickness(16, 0, 16, 0), VerticalAlignment = VerticalAlignment.Top };
        header.Children.Add(navigation);
        header.Children.Add(filters);
        var page = new Grid();
        page.Children.Add(header);
        var shell = new NavigationView { PaneDisplayMode = NavigationViewPaneDisplayMode.Left, OpenPaneLength = 320,
            CompactPaneLength = 48, IsPaneOpen = true, IsSettingsVisible = false, Content = page };
        shell.MenuItems.Add(new NavigationViewItem { Content = "Music library" });
        var window = new Window { Content = shell, Title = "Isolated library header regression" };

        try
        {
            window.Activate();
            await WaitAsync(() => page.XamlRoot is not null, "library view loaded");
            double scale = page.XamlRoot.RasterizationScale;
            void Resize(int width) => window.AppWindow.ResizeClient(new((int)Math.Round(width * scale), (int)Math.Round(550 * scale)));
            bool IsStacked() => Position(filters, header).Y >= Position(navigation, header).Y + navigation.ActualHeight - 0.5;
            void AssertRightMargin(string message)
            {
                var boxes = new[] { usb, source, sort }.Where(item => item.Visibility == Visibility.Visible)
                    .Select(item => Bounds(item, page)).ToArray();
                foreach (var box in boxes)
                {
                    bool trailsRow = !boxes.Any(other => other.Right > box.Right && other.Bottom > box.Top && other.Top < box.Bottom);
                    Check(box.Left >= 15 && box.Right <= page.ActualWidth - 15 &&
                        (!trailsRow || Math.Abs(page.ActualWidth - box.Right - 16) < 1),
                        $"{message}: visible ComboBox {box.Left:F1}–{box.Right:F1} DIP in {page.ActualWidth:F1} DIP", output);
                }
                Check(Math.Abs(page.ActualWidth - Bounds(sort, page).Right - 16) < 1,
                    $"{message}: actual sorting control ends at the 16 DIP margin", output);
            }

            Resize(1120);
            await WaitAsync(() => page.ActualWidth is > 760 and < 850 && !IsStacked(), "items fit on one row below the old 880 DIP cutoff");
            double openWidth = page.ActualWidth;
            double neededWidth = navigation.DesiredSize.Width + filters.DesiredSize.Width + 48;
            AssertRightMargin($"expanded navigation at {openWidth:F0} DIP fits {neededWidth:F0} DIP of content and keeps the 16 DIP right margin");
            shell.IsPaneOpen = false;
            await WaitAsync(() => page.ActualWidth > openWidth + 100 && !IsStacked(), "closing navigation keeps the fitting row");
            AssertRightMargin("collapsed navigation keeps the same right margin");

            usb.Visibility = Visibility.Visible;
            Resize(454);
            await WaitAsync(() => page.ActualWidth is > 400 and < 410 && IsStacked(), "405 DIP viewport uses two header lines");
            AssertRightMargin("405 DIP viewport with USB keeps every wrapped filter row right-aligned");
            usb.Visibility = Visibility.Collapsed;
            Resize(1120);
            await WaitAsync(() => page.ActualWidth > openWidth + 100 && !IsStacked(), "restore the initial wide viewport");

            shell.IsPaneOpen = true;
            await WaitAsync(() => page.ActualWidth < openWidth + 8, "opening navigation reduces the viewport again");
            Resize(320 + (int)Math.Ceiling(neededWidth) + 16);
            await WaitAsync(() => page.ActualWidth < openWidth && page.ActualWidth > neededWidth && !IsStacked(),
                "short labels and hidden USB fit just above the preferred width");
            double fixedWidth = page.ActualWidth;
            usb.Visibility = Visibility.Visible;
            await Task.Delay(100);
            await WaitAsync(IsStacked, $"USB visibility alone triggers a second row when needed: " +
                $"viewport {fixedWidth}, USB {usb.DesiredSize.Width}/{usb.ActualWidth}, filters {filters.DesiredSize.Width}/{filters.ActualWidth}");
            Check(Math.Abs(page.ActualWidth - fixedWidth) < 1, "USB reflow used content changes at the same viewport width", output);
            AssertRightMargin("with USB stacked, the filter group still has a 16 DIP right edge");
            usb.Visibility = Visibility.Collapsed;
            await WaitAsync(() => !IsStacked(), "hiding USB returns the same viewport to one row");

            Resize(320 + (int)Math.Floor(neededWidth) - 8);
            await WaitAsync(() => page.ActualWidth < neededWidth - 4 && IsStacked(), "width just below the measured fit wraps");
            AssertRightMargin("just below the fit threshold retains the right margin");
            Resize(320 + (int)Math.Ceiling(neededWidth) + 8);
            await WaitAsync(() => page.ActualWidth > neededWidth + 4 && !IsStacked(), "width just above the measured fit stays on one row");
            AssertRightMargin("just above the fit threshold retains the right margin");

            heading.Text = "Musikbibliothek";
            for (int i = 0; i < selector.Items.Count; i++)
            {
                selector.Items[i].Text = new[] { "Alle Musiktitel", "Sammelalben", "Interpretinnen und Interpreten", "Favorisierte Titel" }[i];
                selector.Items[i].FontSize = 28;
            }
            await WaitAsync(IsStacked, "changed language and larger text reflow without resizing");
            Resize(525);
            await WaitAsync(() => page.ActualWidth < 240 && filters.ActualHeight > 50, "narrow viewport wraps filter controls within their group");
            AssertRightMargin("very narrow viewport retains the same right margin");
            Check(selector.ActualWidth <= header.ActualWidth + 1 && selector.Items.Count == 4 && selector.SelectedItem == selector.Items[0],
                "the narrow selector stays within the header and retains all tabs and its selection", output);
            foreach (var item in new[] { source, sort })
            {
                var position = Position(item, page);
                Check(position.X >= 0 && position.X + item.ActualWidth <= page.ActualWidth - 15 &&
                    position.Y >= Position(navigation, page).Y + navigation.ActualHeight - 0.5 && item.SelectedIndex == 0,
                    $"{item.GetType().Name} stays inside the viewport and keeps its selection", output);
            }
        }
        finally { window.Close(); }
    }

    private static ComboBox Combo(string text, double size)
    {
        var box = new ComboBox { FontSize = size, ItemsSource = new[] { text } };
        box.SelectedIndex = 0;
        return box;
    }

    private static Point Position(FrameworkElement child, FrameworkElement parent) =>
        child.TransformToVisual(parent).TransformPoint(new Point());

    private static Rect Bounds(FrameworkElement child, FrameworkElement parent) =>
        child.TransformToVisual(parent).TransformBounds(new Rect(0, 0, child.ActualWidth, child.ActualHeight));

    private static async Task WaitAsync(Func<bool> ready, string condition)
    {
        long end = Environment.TickCount64 + 5000;
        while (!ready() && Environment.TickCount64 < end) await Task.Delay(30);
        if (!ready()) throw new InvalidOperationException(condition);
    }

    private static void Check(bool condition, string message, string output)
    {
        if (!condition) throw new InvalidOperationException(message);
        File.AppendAllText(output, "PASS " + message + Environment.NewLine);
    }
}
