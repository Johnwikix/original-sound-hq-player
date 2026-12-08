using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.SubView.Settings;
using WinUIMusicPlayer.ViewModel;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(initialization =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new RegressionApp();
        });
    }
}
internal sealed partial class RegressionApp : Application, IXamlMetadataProvider
{
    private readonly IXamlMetadataProvider _native = new Microsoft.UI.Xaml.XamlTypeInfo.XamlControlsXamlMetaDataProvider();
    private readonly IXamlMetadataProvider _local = (IXamlMetadataProvider)Activator.CreateInstance(Type.GetType(
        "SettingsNavigationUiRegression.SettingsNavigationUiRegression_XamlTypeInfo.XamlMetaDataProvider", throwOnError: true)!)!;
    public IXamlType GetXamlType(Type type) => _local.GetXamlType(type) ?? _native.GetXamlType(type);
    public IXamlType GetXamlType(string name) => _local.GetXamlType(name) ?? _native.GetXamlType(name);
    public XmlnsDefinition[] GetXmlnsDefinitions() => [];
    private readonly List<string> _results = [];
    private void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        _results.Add("PASS: " + name);
    }

    private void CheckSelection(SelectorBar selector, int expectedIndex, string description)
    {
        var selectedTags = string.Join(", ", selector.Items.Where(item => item.IsSelected).Select(item => item.Tag));
        var expected = selector.Items[expectedIndex];
        Check(selector.SelectedItem == expected && selectedTags == (string)expected.Tag,
            $"{description} (SelectedItem: {selector.SelectedItem?.Tag}, highlighted: {selectedTags})");
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        Window? window = null;
        try
        {
            Resources.MergedDictionaries.Add(new XamlControlsResources());
            using var provider = new ServiceCollection().AddSingleton<SettingsViewModel>().BuildServiceProvider();
            WinUIMusicPlayer.App.Services = provider;
            var frame = new Frame { CacheSize = 4 };
            var navigation = new NavigationView { PaneDisplayMode = NavigationViewPaneDisplayMode.LeftCompact,
                CompactPaneLength = 48, IsPaneOpen = false, Content = frame };
            navigation.MenuItems.Add(new NavigationViewItem { Content = "Settings" });
            window = new Window { Content = navigation };
            UiLayoutDiagnostics.Initialize(AppContext.BaseDirectory, () => navigation, _ => { });
            UiLayoutDiagnostics.TrackShell(navigation);
            UnhandledException += (_, failure) =>
            {
                UiLayoutDiagnostics.Capture(failure.Exception);
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "unhandled.txt"), failure.Exception.ToString());
            };
            window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1280, 900));
            window.AppWindow.Move(new Windows.Graphics.PointInt32(-30000, -30000));
            window.AppWindow.Show(false);
            frame.Navigate(typeof(SettingsPage));
            frame.BackStack.Clear();
            await Settle(frame);
            Check(ProbeSection.Created.Count == 1 && ProbeSection.Created[0] is GeneralSettingsControl,
                $"First entry creates only General (actual: {string.Join(", ", ProbeSection.Created.Select(c => c.GetType().Name))})");
            Check(ProbeSection.Created[0].ActualWidth >= frame.ActualWidth - 4, "Deferred content stretches across the page");
            var general = ProbeSection.Created[0];
            general.Expander.IsExpanded = true;
            general.Scroll.ChangeView(null, 300, null, disableAnimation: true);
            await Settle(frame);
            Check(general.Expander.IsExpanded && general.Scroll.VerticalOffset > 0, "General can expand and scroll");
            var page = (SettingsPage)frame.Content;
            var selector = (SelectorBar)page.FindName("SectionSelector");
            CheckSelection(selector, 0, "First entry selects and highlights General");
            if (Environment.GetEnvironmentVariable("SELECTOR_REGRESSION_STALL") == "1")
            {
                UiLayoutDiagnostics.RecordTab(page, "InjectedFixtureStall", "General", "About");
                Thread.Sleep(TimeSpan.FromSeconds(10));
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "result.txt"), "Finished simulated UI stall.");
                return;
            }
            var presenter = FindAncestor<CommunityToolkit.WinUI.Controls.SwitchPresenter>(general);
            var beforeSelectorReset = presenter.Content;
            // The cache re-entry workaround reselects through a transient null item to refresh the highlight.
            var rememberedItem = selector.SelectedItem;
            selector.SelectedItem = null;
            Check(Equals(presenter.Value, "General") && ReferenceEquals(beforeSelectorReset, presenter.Content),
                "SelectorBar highlight reset keeps the committed section attached");
            selector.SelectedItem = rememberedItem;
            int sectionCount = selector.Items.Count;
            int aboutIndex = selector.Items.IndexOf(selector.Items.Single(item => item.Tag is "About"));
            var syncItem = selector.Items.Single(item => item.Tag is "Sync");
            int syncIndex = selector.Items.IndexOf(syncItem);
            Check(syncIndex + 1 == aboutIndex && aboutIndex == sectionCount - 1,
                "Sync sits immediately before About in Settings navigation");
            Check(AutomationProperties.GetAutomationId(syncItem) == "SettingsSectionSync",
                "Sync exposes its navigation automation ID");
            for (int i = 1; i < selector.Items.Count; i++)
            {
                selector.SelectedItem = selector.Items[i];
                await Settle(frame);
                Check(ProbeSection.Created.Count == i + 1, "Selecting " + selector.Items[i].Tag + " creates only that section");
                Check(ProbeSection.Created[^1].Loads == 1, "Selected section loads once");
                Check(ProbeSection.Created[^1].ActualWidth >= frame.ActualWidth - 4, "Selected section keeps the existing full width layout");
            }
            var sync = ProbeSection.Created.OfType<SyncSettingsControl>().Single();
            Check(!sync.IsLoaded && ProbeSection.Created[^1] is AboutSettingsControl { IsLoaded: true },
                "About follows Sync and unloads its view");
            var about = ProbeSection.Created.OfType<AboutSettingsControl>().Single();
            Check(about.Expander.IsExpanded, "About opens with its shipped expanded state");
            about.Expander.IsExpanded = false;
            var dsp = ProbeSection.Created.OfType<DspSettingsControl>().Single();
            Check(dsp.Unloads == 1, "Leaving DSP raises Unloaded for session cleanup");
            selector.SelectedItem = selector.Items[2];
            await Settle(frame);
            Check(ProbeSection.Created.Count == sectionCount && dsp.Loads == 2, "Returning to DSP reuses its view and runs Loaded again");
            Check(selector.Items[2].Focus(FocusState.Pointer), "DSP can receive pointer focus before navigating away");
            frame.Navigate(typeof(Page));
            frame.BackStack.Clear();
            await Settle(frame);
            Check(dsp.Unloads == 2, "Leaving Settings raises DSP Unloaded for session cleanup");
            frame.Navigate(typeof(SettingsPage));
            frame.BackStack.Clear();
            await Settle(frame);
            Check(ReferenceEquals(page, frame.Content), "Repeated entry reuses the settings page");
            var currentPage = (SettingsPage)frame.Content;
            var currentSelector = (SelectorBar)currentPage.FindName("SectionSelector");
            Check(currentPage.NavigationCacheMode == Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Enabled,
                "Settings participates in the bounded Frame cache");
            CheckSelection(currentSelector, 2, "Repeated entry keeps DSP selected and highlighted");
            Check(ProbeSection.Created.Count == sectionCount && dsp.IsLoaded && !general.IsLoaded && dsp.Loads == 3,
                "Repeated entry reloads the existing DSP section once");
            Check(currentPage.ViewModel.AppViewModel.RefreshCount == 2, "Every entry still refreshes output devices");
            currentSelector.SelectedItem = currentSelector.Items[0];
            await Settle(frame);
            Check(!general.Expander.IsExpanded && general.Scroll.VerticalOffset < 1, "General restores its collapsed state and top scroll position");
            currentSelector.SelectedItem = currentSelector.Items[aboutIndex];
            await Settle(frame);
            Check(about.IsLoaded && about.Expander.IsExpanded, "Cached About restores its expanded default on the next visit");
            currentSelector.SelectedItem = currentSelector.Items[4];
            await Settle(frame);
            var lyrics = ProbeSection.Created.OfType<LyricsSettingsControl>().Single();
            Check(ProbeSection.Created.Count == sectionCount && lyrics.IsLoaded,
                "Selector binding reattaches an already visited section");
            Check(currentSelector.Items[4].Focus(FocusState.Keyboard), "Lyrics can receive keyboard focus before navigating away");
            frame.Navigate(typeof(Page));
            await Settle(frame);
            bool resetDuringLoad = false;
            void ResetHighlightOnLoad(object sender, RoutedEventArgs args)
            {
                currentSelector.Loaded -= ResetHighlightOnLoad;
                currentSelector.Items[4].IsSelected = false;
                resetDuringLoad = true;
            }
            currentSelector.Loaded += ResetHighlightOnLoad;
            frame.GoBack();
            await Settle(frame);
            Check(resetDuringLoad, "simulated a SelectorBar highlight reset during cache reentry");
            var historyPage = (SettingsPage)frame.Content;
            var historySelector = (SelectorBar)historyPage.FindName("SectionSelector");
            Check(ReferenceEquals(currentPage, historyPage), "History reentry keeps the cached settings page");
            CheckSelection(historySelector, 4, "History reentry keeps Lyrics selected and highlighted");
            Check(ProbeSection.Created.Count == sectionCount && lyrics.IsLoaded && !general.IsLoaded,
                "History reentry restores the existing Lyrics section only");
            Check(historyPage.ViewModel.AppViewModel.RefreshCount == 3, "History reentry still refreshes devices");
            frame.GoForward();
            await Settle(frame);
            Check(frame.Content is Page and not SettingsPage, "Forward navigation leaves Settings");
            frame.GoBack();
            await Settle(frame);
            Check(ReferenceEquals(historyPage, frame.Content), "Back after forward keeps the cached settings page");
            Check(ProbeSection.Created.Count == sectionCount && lyrics.IsLoaded, "Back after forward reuses Lyrics");
            CheckSelection(historySelector, 4, "Back after forward keeps Lyrics selected and highlighted");

            for (int i = 1; i < historySelector.Items.Count; i++)
            {
                var item = historySelector.Items[i];
                historySelector.SelectedItem = item;
                await Settle(frame);
                Check(item.Focus(FocusState.Pointer), $"{item.Tag} can receive pointer focus");
                frame.Navigate(typeof(Page), null, new EntranceNavigationTransitionInfo());
                frame.BackStack.Clear();
                await Settle(frame);
                frame.Navigate(typeof(SettingsPage), null, new EntranceNavigationTransitionInfo());
                frame.BackStack.Clear();
                await Settle(frame);
                Check(ReferenceEquals(historyPage, frame.Content) && ProbeSection.Created.Count == sectionCount && ProbeSection.Created[i].IsLoaded,
                    $"Returning from {item.Tag} shows the same content on the cached settings page");
                CheckSelection(historySelector, i, $"Returning from {item.Tag} keeps that section selected and highlighted");
            }

            historySelector.SelectedItem = historySelector.Items[syncIndex];
            await Settle(frame);
            Check(sync.IsLoaded, "Returning to Sync reattaches its existing view");
            frame.Navigate(typeof(Page));
            frame.BackStack.Clear();
            frame.CacheSize = 0;
            SelectorStress.Resize(window, frame, 720, 720);
            await Settle(frame);
            frame.CacheSize = 4;
            frame.Navigate(typeof(SettingsPage));
            frame.BackStack.Clear();
            await Settle(frame);
            var rebuiltPage = (SettingsPage)frame.Content;
            Check(!ReferenceEquals(historyPage, rebuiltPage), "Eviction creates a new settings page");
            var rebuiltSelector = (SelectorBar)rebuiltPage.FindName("SectionSelector");
            CheckSelection(rebuiltSelector, syncIndex, "Rebuilt page still selects and highlights Sync");
            Check(ProbeSection.Created.Count == sectionCount + 1 && ProbeSection.Created[^1] is SyncSettingsControl { IsLoaded: true },
                "Rebuilt settings page creates only the remembered section");
            var navigationScroll = FindAncestor<ScrollViewer>(rebuiltSelector);
            Check(navigationScroll.ExtentWidth > navigationScroll.ViewportWidth, "Narrow Settings navigation supports horizontal scrolling");
            var selected = rebuiltSelector.Items[syncIndex];
            double selectedLeft = selected.TransformToVisual(navigationScroll).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
            Check(selectedLeft >= -1 && selectedLeft + selected.ActualWidth <= navigationScroll.ViewportWidth + 1,
                $"Rebuilt narrow Settings scrolls the selected Sync tab into view ({selectedLeft:F1}, width {selected.ActualWidth:F1}, viewport {navigationScroll.ViewportWidth:F1})");

            await VerifyMinimumWindowAsync(window, navigation, frame, rebuiltSelector, syncIndex);
            await StressSettingsAsync(window, navigation, frame, rebuiltSelector);
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "result.txt"), string.Join("\r\n", _results) + "\r\n");
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "result.txt"), string.Join("\r\n", _results) + "\r\nFAIL: " + error);
            Environment.ExitCode = 1;
        }
        finally
        {
            await UiLayoutDiagnostics.StopAsync();
            window?.Close();
            Exit();
        }
    }
    private async Task VerifyMinimumWindowAsync(Window window, NavigationView navigation, Frame frame,
        SelectorBar selector, int syncIndex)
    {
        // MainWindow.xaml uses WindowEx.MinWidth=960 and MinHeight=720 in DIPs.
        SelectorStress.Resize(window, frame, 960, 720);
        navigation.PaneDisplayMode = NavigationViewPaneDisplayMode.Left;
        navigation.OpenPaneLength = 320;
        navigation.IsPaneOpen = true;
        frame.Navigate(typeof(Page));
        await Settle(frame);
        frame.GoBack();
        await Settle(frame);

        var scroll = FindAncestor<ScrollViewer>(selector);
        var size = frame.XamlRoot.Size;
        var item = selector.Items[syncIndex];
        double left = item.TransformToVisual(scroll).TransformPoint(default).X;
        Check(Math.Abs(size.Width - 960) <= 1 && Math.Abs(size.Height - 720) <= 1 &&
            navigation.IsPaneOpen && frame.ActualWidth < size.Width - 250,
            $"minimum production window {size.Width:F1}x{size.Height:F1} DIP reserves the expanded pane");
        Check(scroll.ExtentWidth > scroll.ViewportWidth && scroll.HorizontalOffset > 0 && item.ActualWidth > 0 &&
            left >= -1 && left + item.ActualWidth <= scroll.ViewportWidth + 1,
            $"minimum window scrolls Sync fully into view with the pane open (offset {scroll.HorizontalOffset:F1}, " +
            $"item {left:F1}–{left + item.ActualWidth:F1}, viewport {scroll.ViewportWidth:F1} DIP)");
        navigation.IsPaneOpen = false;
        await Settle(frame);
        Check(SelectionIsVisible(), "minimum window keeps the selected tab visible after closing the pane");

        bool SelectionIsVisible()
        {
            double position = item.TransformToVisual(scroll).TransformPoint(default).X;
            return item.IsSelected && item.ActualWidth > 0 && position >= -1 &&
                position + item.ActualWidth <= scroll.ViewportWidth + 1;
        }
    }

    private async Task StressSettingsAsync(Window window, NavigationView navigation, Frame frame, SelectorBar selector)
    {
        double scale = await SelectorStress.PreferFractionalDisplayAsync(window, frame);
        navigation.PaneDisplayMode = NavigationViewPaneDisplayMode.Left;
        var sizes = new List<Windows.Foundation.Size>();
        for (int batch = 0; batch < 16; batch++)
        {
            int index = batch;
            await SelectorStress.ObserveFrameAsync(frame, () =>
            {
                navigation.IsPaneOpen = index % 2 != 0;
                if (index % 2 == 0) SelectorStress.Resize(window, frame, 1170.4, 912);
                else SelectorStress.Resize(window, frame, 1152, 1998.4);
                for (int step = 0; step < 15; step++)
                    selector.SelectedItem = selector.Items[(index + step) % selector.Items.Count];
                selector.SelectedItem = selector.Items[0];
                frame.UpdateLayout();
                var section = ProbeSection.Created.OfType<GeneralSettingsControl>().Last();
                section.Expander.IsExpanded = !section.Expander.IsExpanded;
            });
            sizes.Add(frame.XamlRoot.Size);
            Check(frame.XamlRoot.RasterizationScale == scale, "settings stress keeps the selected monitor DPI");
            if (batch % 4 == 3)
            {
                frame.Navigate(typeof(Page));
                frame.GoBack();
                await Settle(frame);
                Check(ReferenceEquals(selector, ((SettingsPage)frame.Content).FindName("SectionSelector")),
                    "settings stress keeps the cached SelectorBar after history reentry");
            }
        }
        Check(selector.SelectedItem == selector.Items[0] && selector.Items[0].IsSelected && sizes.Distinct().Count() >= 2,
            $"240 Settings selector transitions with expanded content, pane changes and live UI/render probes at {scale:F2}x DPI; " +
            $"observed window sizes {string.Join(", ", sizes.Distinct().Select(size => $"{size.Width:F1}x{size.Height:F1} DIP"))}");
    }

    private static T FindAncestor<T>(DependencyObject element) where T : DependencyObject
    {
        for (DependencyObject? ancestor = VisualTreeHelper.GetParent(element); ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
        {
            if (ancestor is T match)
                return match;
        }
        throw new InvalidOperationException($"No {typeof(T).Name} ancestor for {element.GetType().Name}.");
    }

    private static async Task Settle(FrameworkElement element)
    {
        element.UpdateLayout();
        await Task.Delay(350);
        element.UpdateLayout();
    }
}
