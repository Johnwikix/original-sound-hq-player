using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Helper.Animations;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.ViewModel;

internal static class Program
{
    internal static readonly string Output = Path.Combine(AppContext.BaseDirectory, "artifacts");
    [STAThread]
    private static void Main()
    {
        Directory.CreateDirectory(Output);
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
    private readonly IXamlMetadataProvider _local = (IXamlMetadataProvider)Activator.CreateInstance(typeof(Program).Assembly.GetTypes()
        .Single(t => t.FullName!.EndsWith(".XamlMetaDataProvider", StringComparison.Ordinal)))!;
    public IXamlType GetXamlType(Type type) => _local.GetXamlType(type) ?? _native.GetXamlType(type);
    public IXamlType GetXamlType(string name) => _local.GetXamlType(name) ?? _native.GetXamlType(name);
    public XmlnsDefinition[] GetXmlnsDefinitions() => [];
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        Resources.MergedDictionaries.Add(new XamlControlsResources());
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("ms-appx:///Style/FloatingCommandStyle.xaml") });
#if LIBRARY_COVER_CHECK
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("ms-appx:///Style/BtnStyle.xaml") });
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("ms-appx:///Themes/Generic.xaml") });
        Resources["CollectionViewGroupsConverter"] = new WinUIMusicPlayer.Converters.CollectionViewGroupsConverter();
        Resources["NoBorderGridViewHeaderItemStyle"] = new Style(typeof(GridViewHeaderItem));
#endif
        UiLayoutDiagnostics.Initialize(Program.Output, () => App.MainWindow?.Content, _ => { });
        UnhandledException += (_, error) =>
        {
            UiLayoutDiagnostics.Capture(error.Exception);
            File.WriteAllText(Path.Combine(Program.Output, "unhandled.txt"), error.Exception.ToString());
        };
        if (Environment.GetCommandLineArgs().Contains("--library-header"))
        {
            string result = Path.Combine(Program.Output, "library-header.txt");
            try { await LibraryHeaderChecks.RunAsync(result); }
            catch (Exception error)
            {
                File.AppendAllText(result, "FAIL " + error + Environment.NewLine);
                Environment.ExitCode = 1;
            }
            finally { Exit(); }
            return;
        }
        new TestWindow().ShowInBackground();
    }
}

internal sealed partial class TestWindow : Window
{
    private readonly MainPage _shell = new();
    private readonly AppViewModel _app = new();
    private readonly Grid _root = new() { RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = new GridLength(1, GridUnitType.Star) } } };
    private readonly List<string> _checks = [];
    private readonly List<object> _measurements = [];
    private readonly System.Threading.Timer _monitor;
    private readonly IReadOnlyList<Music> _all = Enumerable.Range(1, 1200).Select(id => new Music { Id = id, Title = $"Song {id:D4}" }).ToArray();
    private int _foregroundViolations;
    private int _sequence;
    private nint _hwnd;
    private bool _busy;
    private string _status = "starting";
    private double _savedSongTop;
    private SongListPage? _songPage;
    private FavouritePlayListPage? _favoritePage;
    public TestWindow()
    {
        Title = "Manual track location regression (background)";
        var services = new ServiceCollection();
        services.AddLoggingForFixture();
        services.AddSingleton(_app).AddSingleton(_shell);
        services.AddSingleton<AlbumViewModel>().AddSingleton<ArtistViewModel>().AddSingleton<FolderViewModel>();
        services.AddSingleton<MusicBrowseViewModel>().AddSingleton<SongListViewModel>().AddSingleton<FavouritePlayListViewModel>();
        services.AddSingleton<BassPlayerCommandService>().AddSingleton<SystemMediaControlsService>().AddSingleton<MusicDatabaseService>()
            .AddSingleton<UsbDeviceService>().AddSingleton<PlaybackCoordinator>().AddSingleton<PlaybackCommands>().AddSingleton<CoverPresentationService>()
            .AddSingleton<AddFolderViewModel>();
#if LIBRARY_COVER_CHECK
        services.AddSingleton<WebDavSourcesViewModel>();
#endif
        services.AddSingleton(provider => new LibraryNavigationService(() => _shell, NullLogger<LibraryNavigationService>.Instance));
        App.Services = services.BuildServiceProvider();
        App.MainWindow = this;
        var actions = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 120, ItemHeight = 32, MaximumRowsOrColumns = 8 };
        AddAction(actions, "PrepareSongs", PrepareSongs);
        AddAction(actions, "VerifySongs", VerifySongs);
        AddAction(actions, "PrepareFavorites", PrepareFavorites);
        AddAction(actions, "VerifyFavorites", VerifyFavorites);
        AddAction(actions, "Lifecycle", CheckLifecycle);
        AddAction(actions, "VerifyReentry", VerifyReentry);
        AddAction(actions, "Navigation", CheckNavigation);
        AddAction(actions, "Positions", CheckBrowsePositions);
        AddAction(actions, "TabPresenter", CheckTabPresenter);
        AddAction(actions, "Edges", CheckEdges);
        AddAction(actions, "ImportSelection", CheckSelectionBatch);
        AddAction(actions, "DoubleTapSelection", CheckDoubleTapSelectionAsync);
        AddAction(actions, "CrossDetails", CheckCrossDetailsNavigation);
        AddAction(actions, "Exit", async () => { await Task.Delay(500); Close(); });
        _root.Children.Add(actions);
        Grid.SetRow(_shell, 1);
        _root.Children.Add(_shell);
        Content = _root;
        _root.Loaded += async (_, _) => await Run("ready", async () =>
        {
            await _app.ListSongs.ReplaceAllAsync(_all);
            if (Environment.GetEnvironmentVariable("LIBRARY_COVER_CHECK") != "1")
                await _app.FavoriteSongs.ReplaceAllAsync(_all);
            _app.SongsSource.AddRange(_all);
            PrepareGroupSources();
            // Overview-only memory runs have no selected album or artist. Production
            // binds an empty collection until a group is actually opened.
            if (Environment.GetEnvironmentVariable("FRAME_CACHE_MEMORY") != "1")
            {
                await _app.AlbumSongs.ReplaceAllAsync(_all);
                await _app.ArtistSongs.ReplaceAllAsync(_all);
            }
            await _app.FolderSongs.ReplaceAllAsync(_all);
            _shell.NavigateToMusicBrowsePage();
            await Wait(() => _shell.CurrentLibraryPage?.IsLoaded == true);
#if LIBRARY_COVER_CHECK
            if (Environment.GetEnvironmentVariable("LIBRARY_COVER_CHECK") == "1")
            {
                try { await CheckLibraryCovers(); }
                finally { if (!_coverWindowClosed) DispatcherQueue.TryEnqueue(Close); }
                return;
            }
#endif
            await Task.Delay(400);
            if (Environment.GetEnvironmentVariable("FRAME_CACHE_MEMORY") == "1")
            {
                await CheckNavigationCacheMemory();
                await Task.Delay(100);
                Close();
                return;
            }
            _songPage = ActiveTab as SongListPage;
            Check(_songPage is not null, "initial browser defaults to the actual songs page");
            Check(Selector.SelectedItem?.Tag?.ToString() == "song", "selector visually selects initial string tag");
            if (Environment.GetEnvironmentVariable("FAVORITE_ORDER_CHECK") == "1")
            {
                await CheckFavoriteOrderDropAsync();
                DispatcherQueue.TryEnqueue(Close);
                return;
            }
            if (Environment.GetEnvironmentVariable("LIBRARY_EXPIRY_CHECK") == "1")
            {
                await CheckColdReturn();
                CheckLibraryShutdown();
                DispatcherQueue.TryEnqueue(Close);
                return;
            }
            if (Environment.GetEnvironmentVariable("LIBRARY_PRESENTER_CHECK") == "1")
            {
                await CheckTabPresenter();
                await CheckNavigation();
                await CheckCrossDetailsNavigation();
                await CheckBrowsePositions();
                await CheckColdReturn();
                await CheckEmptyAndFavourite();
                await CheckSelectorLayoutStressAsync();
                await UiLayoutDiagnostics.StopAsync();
                DispatcherQueue.TryEnqueue(Close);
                return;
            }
            if (Environment.GetEnvironmentVariable("FOLDER_DETAILS_PLAYBACK_CHECK") == "1")
            {
                await CheckFolderDetailsPlaybackAsync();
                DispatcherQueue.TryEnqueue(Close);
                return;
            }
            if (Environment.GetEnvironmentVariable("FOLDER_NAVIGATION_CHECK") == "1")
            {
                await CheckNavigation();
                Close();
            }
        });
        _monitor = new System.Threading.Timer(_ =>
        {
            Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out uint process);
            if (process == Environment.ProcessId) Interlocked.Increment(ref _foregroundViolations);
        }, null, 0, 10);
        Closed += (_, _) => _monitor.Dispose();
    }
    private Page? ActiveTab => _shell.CurrentLibraryPage?.ActiveTabPage;
    private SelectorBar Selector => (SelectorBar)_shell.CurrentLibraryPage!.FindName("selectPage");
    private static ListView Songs(Page page) => (ListView)page.FindName("MusicListView");
    private static Button Locate(Page page) => (Button)page.FindName("LocateCurrentTrackButton");
    private static T Find<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) return match;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = TryFind<T>(VisualTreeHelper.GetChild(root, i));
            if (found is not null) return found;
        }
        throw new InvalidOperationException("Missing " + typeof(T).Name);
    }
    private static T? TryFind<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) return match;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (TryFind<T>(VisualTreeHelper.GetChild(root, i)) is { } child) return child;
        return null;
    }
    private static async Task Wait(Func<bool> condition)
    {
        for (int i = 0; i < 200; i++) { if (condition()) return; await Task.Delay(20); }
        throw new TimeoutException("UI condition did not settle");
    }
    private void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        _checks.Add(name);
    }
    private void AddAction(Panel panel, string name, Func<Task> action)
    {
        var button = new Button { Content = name };
        AutomationProperties.SetAutomationId(button, name);
        button.Click += async (_, _) => await Run(name, action);
        panel.Children.Add(button);
    }
    private async Task Run(string action, Func<Task> operation)
    {
        if (_busy) return;
        _busy = true;
        Save(action);
        try { await operation(); _status = "PASS"; }
        catch (Exception error)
        {
            _status = "FAIL: " + error.Message;
            File.WriteAllText(Path.Combine(Program.Output, $"error-{action}.txt"), error.ToString());
        }
        finally { _busy = false; _sequence++; Save(action); }
    }
    private void Save(string action) => File.WriteAllText(Path.Combine(Program.Output, "state.json"), JsonSerializer.Serialize(new
    {
        Action = action, Busy = _busy, Sequence = _sequence, Status = _status, Checks = _checks,
        Measurements = _measurements, ForegroundViolations = _foregroundViolations,
        Hwnd = $"0x{_hwnd:X}"
    }, new JsonSerializerOptions { WriteIndented = true }));
    private async Task CheckFolderDetailsPlaybackAsync()
    {
        var first = new Music { Id = 2001, SongId = 2001, SourceId = 7, Title = "One song", Path = @"A\track.flac" };
        var second = new Music { Id = 2002, SongId = first.SongId, SourceId = first.SourceId, Title = first.Title, Path = @"A\track.mp3" };
        var playback = App.Services.GetRequiredService<PlaybackCoordinator>();
        var request = new MusicDetailsRequest(second, typeof(FolderBrowsePage), ExactVersion: false, IsFileDetails: true);

        AppData.CurrentPage = typeof(FolderBrowsePage);
        await _app.FolderSongs.ReplaceAllAsync([first, second]);
        await MusicCommands.DetailsPlayCommand.ExecuteAsync(request);
        Check(_app.SequentialPlayingList.SequenceEqual([first, second]) && ReferenceEquals(playback.LastMusic, second)
            && playback.LastExactVersion && playback.LastEntryId == _app.Queue.SequentialEntryIdAt(1)
            && _app.Queue.RequestedVersion(playback.LastEntryId) == second.Id
            && _app.Queue.SourceScope(playback.LastEntryId) == second.SourceId,
            "folder details playback selects the exact file occurrence within the existing folder");

        AppData.CurrentPage = typeof(SongListPage);
        await _app.FolderSongs.ReplaceAllAsync([first]);
        await MusicCommands.DetailsPlayCommand.ExecuteAsync(request);
        Check(_app.SequentialPlayingList.SequenceEqual([second]) && ReferenceEquals(playback.LastMusic, second)
            && playback.LastExactVersion && playback.LastEntryId == _app.Queue.SequentialEntryIdAt(0)
            && _app.Queue.RequestedVersion(playback.LastEntryId) == second.Id
            && _app.Queue.SourceScope(playback.LastEntryId) == second.SourceId,
            "folder details playback initializes an exact file queue after leaving the selected folder");
    }

    private void CheckFloatingButton(Page page, string label)
    {
        var button = Locate(page);
        var list = Songs(page);
        var position = button.TransformToVisual(list).TransformPoint(new Point());
        Check(button.ActualWidth == 38 && button.ActualHeight == 38 && button.CornerRadius.TopLeft == 19,
            label + " uses a compact circular locate button");
        Check(Math.Abs(list.ActualWidth - position.X - button.ActualWidth - 16) < 1.5
            && Math.Abs(list.ActualHeight - position.Y - button.ActualHeight - 16) < 1.5,
            label + " overlays the list lower-right corner with a 16-DIP inset");
        Check(VisualTreeHelper.GetParent(button) is Border surface
            && ReferenceEquals(VisualTreeHelper.GetParent(surface), VisualTreeHelper.GetParent(list)),
            label + " uses a hit-test surface in the same list grid without consuming a toolbar row");
        Check(button.UseSystemFocusVisuals, label + " keeps native keyboard focus visuals");
        Check(button.Background is SolidColorBrush brush && brush.Color.A == 255,
            label + " uses the opaque themed button fill");
        var templateRoot = (FrameworkElement)VisualTreeHelper.GetChild(button, 0);
        var states = VisualStateManager.GetVisualStateGroups(templateRoot).Single(group => group.Name == "CommonStates");
        Check(Equals(FluentAnimation.GetPointerOver(states), templateRoot.Name)
            && Equals(FluentAnimation.GetPressed(states), templateRoot.Name),
            label + " hooks hover and press animation to the visible surface");
        Check(button.Content is BitmapIcon { ShowAsMonochrome: true, ActualWidth: 16, ActualHeight: 16 } icon
            && icon.UriSource?.AbsolutePath == "/Assets/LocateCurrentTrack.png",
            label + " realizes the 16-DIP target icon");
    }
    private async Task PrepareSongs()
    {
        var page = _songPage!;
        CheckFloatingButton(page, "songs");
        var disabled = Locate(page);
        Check(!disabled.IsEnabled, "the absent playing track leaves the actual floating button disabled");
        var point = disabled.TransformToVisual(_root).TransformPoint(new Point(disabled.ActualWidth / 2, disabled.ActualHeight / 2));
        var hit = VisualTreeHelper.FindElementsInHostCoordinates(point, _root, false).FirstOrDefault();
        bool inList = false;
        for (DependencyObject? current = hit; current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, Songs(page))) inList = true;
        Check(hit is not null && !inList, "disabled locate surface blocks native hit testing from reaching the ListView (hit=" + hit?.GetType().Name + ")");
        var list = Songs(page);
        var scroller = Find<ScrollViewer>(list);
        double before = scroller.VerticalOffset;
        _app.SelectedPlaybackMusic = new Music { Id = 811 };
        page.ViewModel.ReceiveNavigation();
        await App.Services.GetRequiredService<PlaybackCoordinator>().PlayAsync(_app.SelectedPlaybackMusic);
        await Task.Delay(450);
        Check(Math.Abs(before - scroller.VerticalOffset) < 1, "navigation and track start do not scroll songs automatically");
        Check(ReferenceEquals(_songPage!.ViewModel.SelectedMusic, _app.ListSongs[810]), "playback selects the projected playing row without scrolling");
        Check(Locate(page).IsEnabled, "button reacts to current playback change");
        Check(AutomationProperties.GetName(Locate(page)) == "Locate current track", "actual button loads localized automation name");
        Check(ToolTipService.GetToolTip(Locate(page))?.ToString() == "Locate current track", "actual button loads localized tooltip");
    }
    private async Task VerifySongs()
    {
        await Task.Delay(500);
        var list = Songs(_songPage!);

        Check(ReferenceEquals(list.SelectedItem, _app.ListSongs[810]), "selection uses current projection instance by ID");
        CheckCentered(list, _app.ListSongs[810], "songs virtualized target");
        _savedSongTop = ((FrameworkElement)list.ContainerFromIndex(810)).TransformToVisual(list).TransformPoint(new Point()).Y;
        await Capture("songs-centered.png");
    }
    private async Task PrepareFavorites()
    {
        _shell.CurrentLibraryPage!.SelectBarItem("favourite");
        await Wait(() => ActiveTab is FavouritePlayListPage { IsLoaded: true });
        await Task.Delay(400);
        _favoritePage = (FavouritePlayListPage)ActiveTab;
        CheckFloatingButton(_favoritePage, "favorites");
        _app.SelectedPlaybackMusic = new Music { Id = 477 };
        _favoritePage.ViewModel.ReceiveNavigation();
        await Task.Delay(250);
        Check(Find<ScrollViewer>(Songs(_favoritePage)).VerticalOffset < 1, "favorite entry and track change preserve initial scroll");
        Check(Selector.SelectedItem?.Tag?.ToString() == "favourite", "selector reflects favorite tag after navigation");
    }
    private async Task VerifyFavorites()
    {
        await Task.Delay(500);
        var page = _favoritePage!;
        var list = Songs(page);
        Check(ReferenceEquals(list.SelectedItem, _app.FavoriteSongs[476]), "favorite button selects the displayed projection instance");
        CheckCentered(list, _app.FavoriteSongs[476], "favorites virtualized target");
        double offset = Find<ScrollViewer>(list).VerticalOffset;
        var anchor = (FrameworkElement)list.ContainerFromItem(_app.FavoriteSongs[476]);
        double anchorTop = anchor.TransformToVisual(list).TransformPoint(new Point()).Y;
        _app.SelectedPlaybackMusic = new Music { Id = 1000 };
        await Task.Delay(250);
        double afterTop = anchor.TransformToVisual(list).TransformPoint(new Point()).Y;
        _measurements.Add(new { Label = "track change anchor", ErrorDip = Math.Abs(anchorTop - afterTop), BeforeOffset = offset, AfterOffset = Find<ScrollViewer>(list).VerticalOffset });
        Check(Math.Abs(anchorTop - afterTop) < 1.5, $"changing track keeps the visible manual anchor (offset {offset}->{Find<ScrollViewer>(list).VerticalOffset}, anchor {anchorTop}->{afterTop})");
        await _app.FavoriteSongs.ReplaceAllAsync(_all.Where(m => m.Id != 1000));
        await Task.Delay(100);
        Check(!Locate(page).IsEnabled, "filtered-out current track disables the button through real x:Bind");
        var selection = page.ViewModel.SelectedMusic;
        Check(page.ViewModel.LocateCurrentTrack() is null && ReferenceEquals(selection, page.ViewModel.SelectedMusic), "input safely ignores a track absent from displayed projection");
        await _app.FavoriteSongs.ReplaceAllAsync(_all.Where(m => m.Id != 999));
        await Task.Delay(100);
        Check(Locate(page).IsEnabled, "same-count bulk replacement refreshes button availability");
    }
    private async Task CheckLifecycle()
    {
        var previousSong = _songPage;
        for (int i = 0; i < 5; i++)
        {
            _shell.CurrentLibraryPage!.SelectBarItem("song");
            await Task.Delay(120);
            _shell.CurrentLibraryPage.SelectBarItem("favourite");
            await Task.Delay(120);
        }
        await Task.Delay(600);
        _favoritePage = (FavouritePlayListPage)ActiveTab;
        var scrolling = (ListViewCentering)typeof(FavouritePlayListPage).GetField("_centering", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_favoritePage)!;
        var pending = scrolling.LocateAsync(_app.FavoriteSongs[^20]);
        _shell.CurrentLibraryPage!.SelectBarItem("song");
        Check(!await pending, "unloading cancels an in-flight virtualized location");
        await Task.Delay(300);
        _songPage = (SongListPage)ActiveTab;
        Check(ReferenceEquals(_songPage, previousSong), "rapid reentry reuses the songs page");
        var returned = Songs(_songPage);
        double top = (returned.ContainerFromIndex(810) as FrameworkElement)?.TransformToVisual(returned).TransformPoint(new Point()).Y ?? double.NaN;
        _measurements.Add(new { Label = "cached return anchor", ErrorDip = double.IsFinite(top) ? Math.Abs(top - _savedSongTop) : (double?)null });
        File.WriteAllText(Path.Combine(Program.Output, "position-debug.json"), JsonSerializer.Serialize(new {
            SavedTop = _savedSongTop, CurrentTop = double.IsFinite(top) ? top : (double?)null,
            Offset = Find<ScrollViewer>(returned).VerticalOffset
        }, new JsonSerializerOptions { WriteIndented = true }));
        Check(Math.Abs(top - _savedSongTop) < 1.5, "cached songs page retains the previous visible anchor");
        Check(typeof(SongListViewModel).GetField("LocateRequested", BindingFlags.NonPublic | BindingFlags.Instance) is null
            && typeof(FavouritePlayListViewModel).GetField("LocateRequested", BindingFlags.NonPublic | BindingFlags.Instance) is null,
            "singletons need no view location subscriptions during reentry");
        _app.SelectedPlaybackMusic = new Music { Id = 700 };
    }
    private async Task VerifyReentry()
    {
        await Task.Delay(400);
        Check(ReferenceEquals(Songs(_songPage!).SelectedItem, _app.ListSongs[699]), "manual button still selects after rapid cached page reentry");
        CheckCentered(Songs(_songPage!), _app.ListSongs[699], "cached reentry manual target");
    }
    private async Task CheckNavigation()
    {
        var browser = _shell.CurrentLibraryPage!;
        var vm = browser.ViewModel;
        foreach (var (tag, type) in new[] { ("album", typeof(AlbumPage)), ("artist", typeof(ArtistPage)), ("favourite", typeof(FavouritePlayListPage)), ("song", typeof(SongListPage)) })
        {
            Selector.SelectedItem = Selector.Items.Single(item => Equals(item.Tag, tag));
            await Task.Delay(100);
            Check(ActiveTab?.GetType() == type, "tag navigation maps " + tag);
            Check(Selector.SelectedItem?.Tag?.ToString() == tag, "selector highlights " + tag);
        }
        vm.SelectedPageTag = "folder";
        await Task.Delay(150);
        Check(_shell.ShellFrame.Content is FolderBrowsePage && _shell.CurrentLibraryPage is null,
            "folder navigation uses the browse host and updates the active browser");
        _app.PageType = "folder";
        _app.IsBackBtnEnable = true;
        _shell.NavigateToMusicBrowsePage();
        await Task.Delay(150);
        Check(ReferenceEquals(browser, _shell.CurrentLibraryPage) && _app.PageType == "song" && !_app.IsBackBtnEnable,
            "returning from folders reuses the browser and restores the current tab's navigation state");
        _shell.NavigateToFoldersPage();
        Check(_shell.ShellFrame.Content is FolderBrowsePage, "playbar cross-link starts outside the cached library");
        vm.AlbumButtonCommand.Execute(_all[0].Album);
        vm.AlbumButtonCommand.Execute(_all[0].Album);
        await Task.Delay(150);
        Check(ReferenceEquals(browser, _shell.CurrentLibraryPage), "cross-link reuses the cached outer browser");
        Check(_shell.ShellFrame.HasPendingPage, "short returns retain at most the last inactive view");
        Check(ActiveTab is AlbumPage { ViewModel.IsInDetailMode: true } && vm.SelectedPageTag == "album"
            && ReferenceEquals(_app.CurrentAlbumObj, _all[0]), "playbar cross-link opens the requested album detail");
        Check(Equals(Selector.SelectedItem?.Tag, "album")
            && Selector.Items.Where(item => item.IsSelected).Select(item => item.Tag).SequenceEqual(["album"]),
            "native selector highlights only Albums after a playbar cross-link to the cached library");
        vm.SelectBarArtist("Artist");
        await Task.Delay(150);
        Check(ActiveTab is ArtistPage && vm.SelectedPageTag == "artist", "artist cross-link resolves the active browser");
        var replacement = new MusicBrowsePage();
        _shell.ShellFrame.Content = replacement;
        replacement.SelectBarItem("favourite");
        await Wait(() => replacement.IsLoaded);
        await Task.Delay(500);
        Check(ActiveTab is FavouritePlayListPage, "cross-link before initial Loaded restores the requested child page");
        Check(Selector.SelectedItem?.Tag?.ToString() == "favourite", "cross-link before initial Loaded preserves the highlighted selector item");
        _shell.ShellFrame.Content = browser;
        await Task.Delay(250);
        Check(typeof(MusicBrowseViewModel).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .All(f => !typeof(DependencyObject).IsAssignableFrom(f.FieldType)), "browser singleton has no page or SelectorBarItem fields");
        foreach (Type type in new[] { typeof(SongListViewModel), typeof(FavouritePlayListViewModel) })
            Check(type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).All(f => !typeof(Page).IsAssignableFrom(f.FieldType)), type.Name + " has no retained page field");
    }
    private async Task CheckEdges()
    {
        var browser = _shell.CurrentLibraryPage!;
        browser.SelectBarItem("song");
        await Task.Delay(250);
        _songPage = (SongListPage)ActiveTab;
        var list = Songs(_songPage);
        var centering = new ListViewCentering(list);
        Check(!await centering.LocateAsync(null), "null request is ignored");
        Check(!await centering.LocateAsync(new Music { Id = -1 }), "absent item request is ignored");
        Check(CurrentTrackLookup.Find(_app.ListSongs, null) is null, "null playback has no target");
        Check(ReferenceEquals(CurrentTrackLookup.Find(_app.ListSongs, new Music { Id = 620 }), _app.ListSongs[619]), "lookup resolves an equal ID to displayed instance");
        var wrappers = new List<PlayListMusicItem> { new() { Music = _all[2] } };
        Check(ReferenceEquals(CurrentTrackLookup.Find(wrappers, new Music { Id = 3 }), wrappers[0]), "playlist lookup returns the displayed wrapper");
        Check(CurrentTrackLookup.Find(wrappers, new Music { Id = 4 }) is null, "playlist lookup rejects filtered-out playback");
        var queueVm = new WinUIMusicPlayer.ViewModel.Pages.MainViewModel(_app,
            App.Services.GetRequiredService<BassPlayerCommandService>(), browser.ViewModel,
            new WinUIMusicPlayer.DesktopLyrics.DesktopLyricsViewModel());
        await _app.CurrentPlayingList.ReplaceAllAsync([_all[100], _all[800]]);
        _app.SelectedPlaybackMusic = new Music { Id = 801 };
        Check(queueVm.LocateCurrentTrack() == 1, "shared queue ViewModel resolves the displayed current queue instance");
        Check(queueVm.CanLocateCurrentTrack(_app.SelectedPlaybackMusic, 2, _app.Queue.Version), "queue button is available for a matching track");
        _app.SelectedPlaybackMusic = new Music { Id = 3000 };
        Check(queueVm.LocateCurrentTrack() < 0 && !queueVm.CanLocateCurrentTrack(_app.SelectedPlaybackMusic, 2, _app.Queue.Version), "queue ignores playback absent from current queue");
        var repeated = new Music { Id = 0, Title = "Repeated external item", Path = "C:/fixture/one.flac" };
        var otherExternal = new Music { Id = 0, Title = "Other external item", Path = "C:/fixture/two.flac" };
        var queueItems = _all.ToArray();
        queueItems[20] = repeated;
        queueItems[950] = repeated;
        await _app.CurrentPlayingList.ReplaceAllAsync(queueItems);
        _app.SelectedPlaybackMusic = repeated;
        _app.Queue.SelectEntry(_app.Queue.EntryIdAt(950), repeated);
        Check(queueVm.LocateCurrentTrack() == 950, "queue locator preserves selected repeated entry instead of first equal Music object");
        _app.PendingEntryId = _app.Queue.EntryIdAt(20);
        Check(queueVm.LocateCurrentTrack() == 20, "queue locator follows the pending entry cursor");
        _app.PendingEntryId = 0;
        Check(CurrentTrackLookup.Find(new List<Music> { repeated, otherExternal }, new Music { Id = 0, Path = "C:/fixture/two.flac" }) == otherExternal,
            "external Id=0 lookup compares file paths");
        Check(CurrentTrackLookup.Find(new List<Music> { repeated }, new Music { Id = 0 }) is null, "unidentified external playback cannot match arbitrary Id=0 rows");
        var queueList = new ListView { Height = 360, ItemsSource = _app.CurrentPlayingList, DisplayMemberPath = "Title" };
        var queueSelection = new WinUIMusicPlayer.Behaviors.PlaybackSelectionTracker(queueList, _app, queue: true);
        _root.Children.Add(queueList);
        Grid.SetRow(queueList, 1);
        await Wait(() => queueList.IsLoaded && queueList.ActualHeight > 0);
        await Task.Delay(100);
        var queueScrollerBefore = Find<ScrollViewer>(queueList);
        double queueOffset = queueScrollerBefore.VerticalOffset;
        Check(queueList.SelectedIndex == 950, "queue load selects the exact second occurrence of a repeated Music object");
        _app.PendingEntryId = _app.Queue.EntryIdAt(20);
        await Task.Delay(50);
        Check(queueList.SelectedIndex == 20, "pending playback selects the requested duplicate queue entry");
        _app.PendingEntryId = 0;
        await Task.Delay(50);
        Check(queueList.SelectedIndex == 950, "failed or cancelled pending playback restores the confirmed queue occurrence");
        _app.TransitionEntryId = _app.Queue.EntryIdAt(20);
        Check(queueList.SelectedIndex == 20 && queueVm.LocateCurrentTrack() == 20 && _app.Queue.CurrentEntryId == _app.Queue.EntryIdAt(950),
            "natural overlap highlights the incoming duplicate without changing the committed queue entry");
        _app.TransitionEntryId = 0;
        Check(queueList.SelectedIndex == 950, "cancelled natural overlap restores the actual occurrence");
        Check(Math.Abs(queueScrollerBefore.VerticalOffset - queueOffset) < 1,
            "playback selection changes do not scroll the queue");
        var queueCentering = new ListViewCentering(queueList);
        Check(await queueCentering.LocateIndexAsync(queueVm.LocateCurrentTrack()), "repeated object at a virtualized queue index can be located");
        var queueRow = (FrameworkElement)queueList.ContainerFromIndex(950);
        var queueScroller = Find<ScrollViewer>(queueList);
        double duplicateError = Math.Abs(queueRow.TransformToVisual(queueScroller).TransformPoint(new Point()).Y + queueRow.ActualHeight / 2 - queueScroller.ViewportHeight / 2);
        Check(duplicateError < 1.5, "second occurrence of the same queue object is centered");
        _measurements.Add(new { Label = "duplicate queue entry 950", ErrorDip = duplicateError });
        long selectedOccurrence = _app.Queue.EntryIdAt(950);
        _app.Queue.BeginReorder(queueList);
        _app.CurrentPlayingList.RemoveAt(950);
        _app.CurrentPlayingList.Insert(20, repeated);
        _app.Queue.EndReorder(queueList);
        await Wait(() => queueList.SelectedIndex == 20);
        Check(_app.Queue.EntryIdAt(20) == selectedOccurrence, "the selected occurrence follows a drag across its duplicate");
        _app.Queue.BeginReorder(queueList);
        _app.CurrentPlayingList.Move(20, 950);
        _app.Queue.EndReorder(queueList);
        await Wait(() => queueList.SelectedIndex == 950);
        _root.Children.Remove(queueList);
        var originalPage = AppData.CurrentPage;
        var originalSequence = _app.SequentialPlayingList;
        var playback = App.Services.GetRequiredService<PlaybackCoordinator>();
        AppData.CurrentPage = typeof(FavouritePlayListPage);
        long requestedEntry = _app.Queue.EntryIdAt(950);
        await MusicCommands.DetailsPlayCommand.ExecuteAsync(new MusicDetailsRequest(repeated, null, requestedEntry));
        Check(ReferenceEquals(_app.SequentialPlayingList, originalSequence) && ReferenceEquals(playback.LastMusic, repeated)
            && playback.LastEntryId == requestedEntry, "real detail command keeps the existing queue and forwards the precise duplicate entry to playback");
        await MusicCommands.DetailsPlayCommand.ExecuteAsync(new MusicDetailsRequest(_all[100], typeof(SongListPage)));
        Check(_app.SequentialPlayingList.SequenceEqual(_app.ListSongs),
            "real detail command retains its captured song-list source even while the global page points elsewhere");
        _app.PlayListSongs.Add(new PlayListMusicItem { Music = _all[2] });
        await MusicCommands.DetailsPlayCommand.ExecuteAsync(new MusicDetailsRequest(_all[2], typeof(PlayListPage)));
        Check(_app.SequentialPlayingList.Count == 1 && ReferenceEquals(_app.SequentialPlayingList[0], _all[2]),
            "real detail command unwraps the playlist source without using the global page");
        _app.PlayListSongs.Clear();
        _app.SequentialPlayingList = originalSequence;
        AppData.CurrentPage = originalPage;
        foreach (int index in new[] { 300, 999, 50, 700, 1190, 101 })
        {
            Check(await centering.LocateAsync(_app.ListSongs[index]), "location converges for index " + index);
            CheckCentered(list, _app.ListSongs[index], "variable-height row " + index);
        }
        Check(await centering.LocateAsync(_app.ListSongs[0]), "first item request converges");
        Check(Find<ScrollViewer>(list).VerticalOffset < 1, "first item clamps to start");
        Check(await centering.LocateAsync(_app.ListSongs[^1]), "last item request converges");
        var scroller = Find<ScrollViewer>(list);
        Check(Math.Abs(scroller.VerticalOffset - scroller.ScrollableHeight) < 1, "last item clamps to end");
        var cancelledByReset = centering.LocateAsync(_app.ListSongs[500]);
        await _app.ListSongs.ReplaceAllAsync(_all);
        Check(!await cancelledByReset, "collection reset cancels pending location instead of centering a stale row");
        var old = centering.LocateAsync(_app.ListSongs[500]);
        var latest = centering.LocateAsync(_app.ListSongs[900]);
        Check(!await old, "new request cancels prior virtualized operation");
        Check(await latest, "latest rapid request completes");
        CheckCentered(list, _app.ListSongs[900], "rapid request final target");
        _app.SelectedPlaybackMusic = null;
        await Task.Delay(50);
        Check(!Locate(_songPage).IsEnabled, "clearing playback disables the actual button");
        await Capture("songs-final.png");
        Check(_foregroundViolations == 0, "all fixture actions stayed in the background");
    }
    private void CheckCentered(ListView list, object item, string label)
    {
        var scroller = Find<ScrollViewer>(list);
        Check(list.ContainerFromItem(item) is FrameworkElement, label + " container realized");
        var row = (FrameworkElement)list.ContainerFromItem(item);
        double center = row.TransformToVisual(scroller).TransformPoint(new Point()).Y + row.ActualHeight / 2;
        double error = Math.Abs(center - scroller.ViewportHeight / 2);
        _measurements.Add(new { Label = label, ErrorDip = error, Offset = scroller.VerticalOffset, Viewport = scroller.ViewportHeight, RowHeight = row.ActualHeight });
        Check(error < 1.5, label + " centered within 1.5 DIP");
    }
    private async Task Capture(string name)
    {
        await WindowCapture.CaptureAsync(this, name);
        File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(Program.Output, name), true);
    }
    public void ShowInBackground()
    {
        nint hwnd = _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Native.SetWindowLongPtr(hwnd, -20, (nint)((Native.GetWindowLongPtr(hwnd, -20).ToInt64() | 0x08000000L | 0x80L) & ~0x40000L));
        // WS_EX_TOOLWINDOW already hides the fixture window from switchers when SetShownInSwitchers returns E_NOTIMPL.
        try { AppWindow.IsShownInSwitchers = false; }
        catch (Exception ex) when (ex is NotImplementedException or COMException) { }
        AppWindow.MoveAndResize(new RectInt32(-20000, -20000, 1060, 780));
        AppWindow.Show(false);
    }
}
internal static class Native
{
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("user32.dll")] internal static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll")] internal static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
}
internal static class FixtureServices
{
    public static void AddLoggingForFixture(this IServiceCollection services) => services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
}
