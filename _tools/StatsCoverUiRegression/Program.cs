using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Xaml.Interactivity;
using SQLite;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Model.Stats;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.WebService;

namespace WinUIMusicPlayer;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(parameters =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            // Keep date formatting aligned with the English-only resource file.
            var uiCulture = CultureInfo.GetCultureInfo("en");
            CultureInfo.DefaultThreadCurrentUICulture = uiCulture;
            CultureInfo.CurrentUICulture = uiCulture;
            _ = new App();
        });
    }
}

public sealed partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;
    public static Window MainWindow { get; private set; } = null!;
    public static ILogger<T> GetLogger<T>() => NullLogger<T>.Instance;
    private readonly List<string> _checks = [];
    private readonly string _result = Path.Combine(AppContext.BaseDirectory, "result.txt");
    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) => File.AppendAllText(_result, "UNHANDLED: " + args.Exception);
    }
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        SQLiteAsyncConnection? db = null;
        StatsViewModel? stats = null;
        ListeningReportViewModel? reports = null;
        try
        {
            string fixture = Path.Combine(AppContext.BaseDirectory, "artifacts", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(fixture);
            string cover = Path.Combine(fixture, "cover.png");
            using (var stream = File.Create(cover))
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream.AsRandomAccessStream());
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, 2, 2, 96, 96,
                    [0, 128, 255, 255, 0, 128, 255, 255, 0, 128, 255, 255, 0, 128, 255, 255]);
                await encoder.FlushAsync();
            }
            AppSettings.MusicCoverCache = Path.Combine(fixture, "covers");
            Directory.CreateDirectory(AppSettings.MusicCoverCache);
            db = new SQLiteAsyncConnection(Path.Combine(fixture, Guid.NewGuid() + ".db"));
            await db.CreateTableAsync<Music>();
            await db.CreateTableAsync<PlaybackHistory>();
            var surviving = new Music { Id = 1, SongId = 1, Path = cover, ImageHash = "first" };
            await db.InsertAsync(surviving);
            var app = new AppViewModel();
            var service = new PlaybackStatsService(app, new MusicDatabaseService(db), NullLogger<PlaybackStatsService>.Instance);
            await CheckHistoryNotificationsAsync(db, service, surviving);
            stats = new StatsViewModel(app, service, NullLogger<StatsViewModel>.Instance,
                new ShutdownCoordinator(new AppLifecycle(), NullLogger<ShutdownCoordinator>.Instance));
            var remote = new WebDavLibraryService();
            var matcher = new LrcService();
            var reportQuery = new ListeningReportQuery(new MusicDatabaseService(db));
            reports = new ListeningReportViewModel(reportQuery, NullLogger<ListeningReportViewModel>.Instance,
                new ShutdownCoordinator(new AppLifecycle(), NullLogger<ShutdownCoordinator>.Instance),
                ListeningReportChecks.ReadSettings, ListeningReportChecks.PickPathAsync);
            Services = new ServiceCollection().AddSingleton(app).AddSingleton(stats).AddSingleton(reports)
                .AddSingleton(remote).AddSingleton(matcher).BuildServiceProvider();
            var frame = new BrowseHost
            {
                CreatePage = type => type == typeof(StatsPage) ? new StatsPage() :
                    type == typeof(ListeningReportPage) ? new ListeningReportPage() : new Page()
            };
            MainWindow = new Window { Content = frame };
            MainWindow.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32(1000, 720));
            MainWindow.AppWindow.Move(new Windows.Graphics.PointInt32(-10000, -10000));
            MainWindow.AppWindow.Show(false);
            if (Environment.GetEnvironmentVariable("COVER_QUEUE_FOCUS") == "1")
            {
                await CheckQueueLifecycleAsync(frame);
                File.WriteAllLines(_result, _checks);
                return;
            }
            if (Environment.GetEnvironmentVariable("STATS_RANKING_FOCUS") == "1")
            {
                await CheckRankingTemplatesAsync(frame, db, app, stats, cover);
                File.WriteAllLines(_result, _checks);
                return;
            }
            await CheckHeatmapAsync(frame, db, stats, service, surviving);
            await db.InsertAsync(new PlaybackHistory
            {
                MusicId = 999, SongIdAtPlay = 1, Title = "Song", Author = "Artist", Album = "Album",
                StartedAt = DateTime.UtcNow, EndedAt = DateTime.UtcNow, TotalDurationMs = 180000, DurationPlayedMs = 150000
            });
            frame.Navigate(typeof(StatsPage));
            await Until(() => !stats.IsLoading && stats.TopAlbums.Count == 1, "real statistics query");
            var page = (StatsPage)frame.Content;
            await RevealStatsArtworkAsync(page);
            var album = stats.TopAlbums[0];
            var artist = stats.TopArtists[0];
            var song = stats.TopSongs[0];
            Check(album.MusicId == 999 && artist.MusicId == 999 && stats.TracksPlayedCount == 1,
                "real SQLite query keeps orphaned historical IDs and play counts");
            Check(Images(page).All(image => image.Source is null), "late library initially shows placeholders");
            int uiThread = Environment.CurrentManagedThreadId;
            int notifications = 0;
            album.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(AlbumPlayStat.Music)) return;
                Check(Environment.CurrentManagedThreadId == uiThread, "cover notification uses UI thread");
                notifications++;
            };
            await Task.Run(async () => await Task.Delay(20));
            app.Publish(surviving);
            Check(ReferenceEquals(album.Music, surviving) && ReferenceEquals(artist.Music, surviving),
                "deleted history anchors fall back to same album and artist after late library publication");
            await Until(() => Images(page).Count(image => image.Source is not null) == 2, "bound album and artist artwork");
            Check(song.Music is null && notifications == 1, "missing individual song remains a placeholder");
            Check(Images(page).Where(image => image.Source is not null).Select(image => image.Source).Distinct().Count() == 2,
                "shared cover decode creates independently owned WinRT image sources");
            int reads = ToolUtils.Reads;
            app.Publish(surviving);
            await Task.Delay(80);
            Check(notifications == 1 && ToolUtils.Reads == reads, "unchanged publication preserves sources without reloading");

            // Stop an in-flight old cover, publish a newer representative and release the old reader.
            ToolUtils.ReadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var obsolete = new Music { Id = 2, Path = cover, ImageHash = "obsolete" };
            app.Publish(obsolete);
            await Until(() => ToolUtils.Reads > reads, "in-flight old representative");
            var previousSources = Images(page).Select(image => image.Source).ToArray();
            var current = new Music { Id = 3, Path = cover, ImageHash = "current" };
            app.Publish(current);
            ToolUtils.ReadGate.SetResult();
            ToolUtils.ReadGate = null;
            await Until(() => Images(page).Count(image => image.Source is not null && !previousSources.Contains(image.Source)) == 2,
                "new representative loads after cancellation");
            Check(ReferenceEquals(album.Music, current) && ReferenceEquals(artist.Music, current), "late old artwork cannot replace the latest representative");
            app.Publish();
            await Until(() => Images(page).All(image => image.Source is null), "removed group clears old artwork");
            app.Publish(new Music { Id = 4, Author = "Other artist", Album = "Other album", Path = cover });
            Check(album.Music is null && artist.Music is null, "unrelated songs do not fill absent groups");
            var anchor = new Music { Id = 999, SongId = 1, Path = cover, ImageHash = "anchor" };
            app.Publish(surviving, anchor);
            await Until(() => Images(page).Count(image => image.Source is not null) == 3, "restored anchors load all three covers");
            Check(ReferenceEquals(album.Music, anchor) && ReferenceEquals(artist.Music, anchor) && ReferenceEquals(song.Music, anchor),
                "valid history anchor takes precedence and individual song binding updates");
            stats.SelectedTimeRangeIndex = (int)StatsRange.AllTime;
            await Until(() => !stats.IsLoading, "range refresh");
            Check(ReferenceEquals(album, stats.TopAlbums[0]) && ReferenceEquals(artist, stats.TopArtists[0]),
                "range refresh preserves unchanged rows");
            frame.Navigate(typeof(Page));
            app.Publish();
            Check(ReferenceEquals(album.Music, anchor), "inactive page unsubscribes library updates");
            frame.Navigate(typeof(StatsPage));
            await Until(() => !stats.IsLoading, "reentry refresh");
            Check(album.Music is null && artist.Music is null && song.Music is null, "reentry resolves retained rows against current library");
            await CheckRemoteCoversAsync(app, (StatsPage)frame.Content, remote, matcher, await File.ReadAllBytesAsync(cover));
            await stats.StopAsync();
            await stats.StopAsync();
            await CheckCoverPriorityAsync(cover);
            await ListeningReportChecks.RunAsync(frame, db, app, reports, fixture, cover, Check, _checks.Add);
            await CheckQueueLifecycleAsync(frame);
            File.WriteAllLines(_result, _checks);
        }
        catch (Exception ex)
        {
            File.WriteAllLines(_result, _checks.Append("FAIL: " + ex));
            Environment.ExitCode = 1;
        }
        finally
        {
            if (reports is not null) await reports.StopAsync();
            if (stats is not null) await stats.StopAsync();
            if (db is not null) await db.CloseAsync();
            await CoverLoadQueue.ShutdownAsync();
            MainWindow?.Close();
            Exit();
        }
    }

    private async Task CheckHeatmapAsync(BrowseHost frame, SQLiteAsyncConnection db, StatsViewModel stats, PlaybackStatsService service, Music track)
    {
        frame.Navigate(typeof(StatsPage));
        var page = (StatsPage)frame.Content;
        await Until(() => page.IsLoaded && !stats.IsLoading, "initial empty statistics query");
        var host = (Grid)page.FindName("HeatmapHost");
        var chart = (Viewbox)page.FindName("HeatmapScaled");
        var emptyHint = (TextBlock)page.FindName("HeatmapEmptyHint");
        var scroll = (ScrollViewer)page.FindName("StatsScroll");
        page.UpdateLayout();
        Check(host.ActualHeight is > 0 and < 100 && scroll.ScrollableWidth < 1,
            $"empty past-week heatmap stays compact and fits the viewport (height {host.ActualHeight:F1}, horizontal extent {scroll.ScrollableWidth:F1})");
        Check(chart.Visibility == Visibility.Collapsed &&
            emptyHint is { Visibility: Visibility.Visible, Text: "No listening activity in the past year." },
            "empty past-week heatmap shows its localized annual empty state");

        var start = DateTime.Now.Date.AddDays(-45).AddHours(12).ToUniversalTime();
        PlaybackHistory CreatePlay(DateTime playedAt) => new()
        {
            MusicId = track.Id, SongIdAtPlay = track.SongId, Title = track.Title, Author = track.Author, Album = track.Album,
            StartedAt = playedAt, EndedAt = playedAt.AddMinutes(3),
            TotalDurationMs = 180000, DurationPlayedMs = 150000
        };
        await db.InsertAsync(CreatePlay(start));
        stats.SelectedTimeRangeIndex = (int)StatsRange.PastMonth;
        await Until(() => !stats.IsLoading, "past-month statistics refresh with an older play");
        page.UpdateLayout();
        var cells = ((Grid)chart.Child).Children.OfType<ItemsControl>().Single(control => Grid.GetRow(control) == 1);
        Check(stats.TracksPlayedCount == 0 && stats.HeatmapData?.Any(node => node.PlayCount == 1) == true &&
            chart.Visibility == Visibility.Visible && chart.ActualHeight > 0 && cells.Items.Count >= 365 &&
            emptyHint.Visibility == Visibility.Collapsed,
            "the annual heatmap renders older activity outside the selected summary range");

        var nodes = stats.HeatmapData!;
        var months = stats.MonthLabels;
        int updatedCollections = 0;
        int completedLoads = 0;
        void StatsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName is nameof(StatsViewModel.HeatmapData) or nameof(StatsViewModel.MonthLabels)) updatedCollections++;
            if (args.PropertyName == nameof(StatsViewModel.IsLoading) && !stats.IsLoading) completedLoads++;
        }

        stats.PropertyChanged += StatsChanged;
        try
        {
            stats.SelectedTimeRangeIndex = (int)StatsRange.PastQuarter;
            await Until(() => !stats.IsLoading, "past-quarter statistics refresh with unchanged annual counts");
            Check(stats.TracksPlayedCount == 1 && ReferenceEquals(nodes, stats.HeatmapData) &&
                ReferenceEquals(months, stats.MonthLabels) && updatedCollections == 0,
                "changing summary ranges preserves the annual heatmap collections and templates");

            int priorLoads = completedLoads;
            StartQualifiedPlayback(service, track).StartedAt = start.AddYears(-2);
            await service.FlushSessionAsync();
            await Until(() => completedLoads > priorLoads, "statistics update after writing an older playback");
            Check(ReferenceEquals(nodes, stats.HeatmapData) && ReferenceEquals(months, stats.MonthLabels) && updatedCollections == 0,
                "session updates with unchanged annual counts preserve the heatmap collections");
        }
        finally { stats.PropertyChanged -= StatsChanged; }

        await CheckCalendarBucketsAsync(service, start);
        await db.InsertAsync(CreatePlay(start.AddMinutes(5)));
        stats.SelectedTimeRangeIndex = (int)StatsRange.PastYear;
        await Until(() => !stats.IsLoading, "past-year statistics refresh after adding a play");
        Check(!ReferenceEquals(nodes, stats.HeatmapData) && stats.HeatmapData?.Any(node => node.PlayCount == 2) == true,
            "changing a daily play count refreshes the heatmap even when the active days stay the same");

        nodes = stats.HeatmapData!;
        months = stats.MonthLabels;
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUICulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("th-TH");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            stats.SelectedTimeRangeIndex = (int)StatsRange.PastQuarter;
            await Until(() => !stats.IsLoading, "statistics refresh after changing the date formats");
            var playedDay = start.ToLocalTime().Date;
            var playedNode = stats.HeatmapData?.Single(node => node.Date == playedDay);
            Check(!ReferenceEquals(nodes, stats.HeatmapData) && playedNode?.TooltipDate == playedDay.ToShortDateString() &&
                !months.Select(label => label.Name).SequenceEqual(stats.MonthLabels.Select(label => label.Name)),
                "changed user date and UI month formats refresh the localized heatmap labels without changing the day buckets");
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUICulture;
        }

        await db.DeleteAllAsync<PlaybackHistory>();
        stats.SelectedTimeRangeIndex = (int)StatsRange.PastYear;
        await Until(() => !stats.IsLoading, "past-year statistics refresh after removing activity");
        page.UpdateLayout();
        Check(chart.Visibility == Visibility.Collapsed && emptyHint.Visibility == Visibility.Visible && host.ActualHeight < 100,
            "clearing annual activity collapses the populated chart after changing ranges");
        frame.Navigate(typeof(Page));
        stats.SelectedTimeRangeIndex = (int)StatsRange.PastWeek;
    }

    private async Task CheckHistoryNotificationsAsync(SQLiteAsyncConnection db, PlaybackStatsService service, Music track)
    {
        int notifications = 0;
        void HistoryChanged() => Interlocked.Increment(ref notifications);

        service.StatsUpdated += HistoryChanged;
        try
        {
            service.StartSession(track);
            await service.FlushSessionAsync();
            Check(notifications == 0 && await db.Table<PlaybackHistory>().CountAsync() == 0,
                "an unqualified playback writes no history and sends no statistics notification");

            StartQualifiedPlayback(service, track);
            await Task.WhenAll(Task.Run(service.FlushSessionAsync), Task.Run(service.FlushSessionAsync));
            Check(notifications == 1 && await db.Table<PlaybackHistory>().CountAsync() == 1,
                "concurrent settlement writes one qualified playback and sends one notification");

            await db.ExecuteAsync("CREATE TRIGGER RejectPlaybackHistory BEFORE INSERT ON PlaybackHistory " +
                "BEGIN SELECT RAISE(ABORT, 'fixture rejects playback history'); END");
            try
            {
                StartQualifiedPlayback(service, track);
                await service.FlushSessionAsync();
                Check(service.CurrentSession is null && notifications == 1 && await db.Table<PlaybackHistory>().CountAsync() == 1,
                    "a failed SQLite history write sends no statistics notification");
            }
            finally { await db.ExecuteAsync("DROP TRIGGER RejectPlaybackHistory"); }
            await db.DeleteAllAsync<PlaybackHistory>();
        }
        finally { service.StatsUpdated -= HistoryChanged; }
    }

    private static PlaybackHistory StartQualifiedPlayback(PlaybackStatsService service, Music track)
    {
        service.StartSession(track);
        var session = service.CurrentSession ?? throw new InvalidOperationException("The statistics test could not start a playback session.");
        session.DurationPlayedMs = session.TotalDurationMs;
        return session;
    }

    private async Task CheckCalendarBucketsAsync(PlaybackStatsService service, DateTime start)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var expectedDay = start.ToLocalTime().Date;
        try
        {
            foreach (string cultureName in new[] { "ar-SA", "th-TH" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
                var snapshot = await service.GetStatsSnapshotAsync(start.AddDays(-1), start.AddDays(1));
                Check(snapshot.ActiveDaysCount == 1 && snapshot.DailyCounts.GetValueOrDefault(expectedDay) == 1,
                    $"statistics snapshot reads the SQLite Gregorian date under {cultureName}");
                var counts = await service.GetDailyCountsAsync(start.AddDays(-1), start.AddDays(1));
                Check(counts.Count == 1 && counts.GetValueOrDefault(expectedDay) == 1,
                    $"annual day query reads the SQLite Gregorian date under {cultureName}");
            }
        }
        finally { CultureInfo.CurrentCulture = originalCulture; }
    }

    private async Task CheckRemoteCoversAsync(AppViewModel app, StatsPage page, WebDavLibraryService remote, LrcService matcher, byte[] png)
    {
        Music legacy = new() { Id = 101, Path = "remote://1/track/legacy", IsRemote = true };
        remote.Covers[legacy.Id] = ([], true);
        matcher.MatchAsync = (_, _) => Task.FromResult<byte[]?>(png);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        CancellationToken token = timeout.Token;
        var image = await CoverLoadQueue.EnqueueAsync(legacy, token);
        Check(image is null && matcher.MatchCount == 0, "disabled auto matching leaves a blank remote thumbnail without calling the matcher");

        AppSettings.IsAutoCoverEnabled = true;
        app.Publish(legacy);
        await RevealStatsArtworkAsync(page);
        await Until(() => Images(page).Count(candidate => candidate.Source is not null) == 2, "legacy blank hash album and artist artwork");
        Check(legacy.ImageHash.Length == 0 && matcher.MatchCount == 1,
            "real album and artist templates render an empty-hash remote cover through one shared match");

        AppSettings.IsAutoCoverEnabled = false;
        Music reopened = new() { Id = legacy.Id, Path = legacy.Path, IsRemote = true };
        image = await CoverLoadQueue.EnqueueAsync(reopened, token);
        Check(image is not null && matcher.MatchCount == 1, "reopening a legacy row with auto matching disabled displays the stored cover");
        (image as IDisposable)?.Dispose();

        AppSettings.IsAutoCoverEnabled = true;
        Music otherSource = new() { Id = 102, Path = "remote://2/track/legacy", IsRemote = true };
        remote.Covers[otherSource.Id] = ([], false);
        image = await CoverLoadQueue.EnqueueAsync(otherSource, token);
        Check(image is null && matcher.MatchCount == 1, "another source's remote failure cannot use the cached match or trigger a new one");

        remote.Covers[otherSource.Id] = (png, false);
        image = await CoverLoadQueue.EnqueueAsync(otherSource, token);
        Check(image is not null && matcher.MatchCount == 1, "a server image does not invoke automatic matching");
        (image as IDisposable)?.Dispose();

        remote.Covers[otherSource.Id] = ([], true);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        matcher.MatchAsync = async (_, cancellationToken) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return png;
        };
        var pending = CoverLoadQueue.EnqueueAsync(otherSource, token);
        await started.Task.WaitAsync(token);
        AppSettings.IsAutoCoverEnabled = false;
        ToolUtils.CancelRemoteCoverMatch();
        image = await pending;
        Check(image is null && matcher.MatchCount == 2, "disabling matching cancels an in-flight remote search without displaying or caching it");

        AppSettings.IsAutoCoverEnabled = true;
        string sharedAlbumArt = new('A', 64);
        Music first = new() { Id = 103, Path = "remote://1/track/first", IsRemote = true, Title = "First" };
        Music second = new() { Id = 104, Path = "remote://1/track/second", IsRemote = true, Title = "Second" };
        first.ImageHash = WebDavCachePaths.GetJellyfinImageHash(1, "first", sharedAlbumArt, first.Title, first.Author, first.Album);
        second.ImageHash = WebDavCachePaths.GetJellyfinImageHash(1, "second", sharedAlbumArt, second.Title, second.Author, second.Album);
        string cacheRoot = AppSettings.MusicCoverCache;
        Check(WebDavCachePaths.Cover(cacheRoot, first.ImageHash) == WebDavCachePaths.Cover(cacheRoot, second.ImageHash),
            "album songs share the server artwork cache key");
        remote.Covers[first.Id] = ([], true);
        remote.Covers[second.Id] = ([], true);
        using var alternate = new MemoryStream();
        using var alternateStream = alternate.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, alternateStream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, 1, 1, 96, 96, [255, 0, 0, 255]);
        await encoder.FlushAsync();
        byte[] alternatePng = alternate.ToArray();
        matcher.MatchAsync = (music, _) => Task.FromResult<byte[]?>(music.Title == first.Title ? png : alternatePng);
        var covers = await Task.WhenAll(CoverLoadQueue.EnqueueAsync(first, token, prioritize: true),
            CoverLoadQueue.EnqueueAsync(second, token, prioritize: true));
        Check(matcher.MatchCount == 4 && covers[0] is not null && covers[1] is not null &&
            FirstPixel(covers[0]!).SequenceEqual(new byte[] { 0, 128, 255, 255 }) &&
            FirstPixel(covers[1]!).SequenceEqual(new byte[] { 255, 0, 0, 255 }) &&
            File.Exists(WebDavCachePaths.MatchedCover(cacheRoot, first.ImageHash)) &&
            File.Exists(WebDavCachePaths.MatchedCover(cacheRoot, second.ImageHash)) &&
            File.Exists(CoverLoadQueue.GetThumbCachePath(first.ImageHash, CoverLoadQueue.CoverSize)) &&
            File.Exists(CoverLoadQueue.GetThumbCachePath(second.ImageHash, CoverLoadQueue.CoverSize)),
            "two songs in one album resolve their own matched image, decoded thumbnail and disk thumbnail");

        static byte[] FirstPixel(ImageSource cover)
        {
            var bitmap = (Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap)cover;
            using var pixels = bitmap.PixelBuffer.AsStream();
            byte[] result = new byte[4];
            pixels.ReadExactly(result);
            return result;
        }
    }

    private async Task CheckCoverPriorityAsync(string cover)
    {
        var order = new System.Collections.Concurrent.ConcurrentQueue<int>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ToolUtils.ReadStarted = music => order.Enqueue(music.Id);
        ToolUtils.ReadGate = gate;
        try
        {
            // Remote covers have a single worker. Keep it busy until both queued items have a waiter.
            var current = CoverLoadQueue.EnqueueAsync(new Music { Id = 21, Path = cover, IsRemote = true }, default);
            await Until(() => order.Count == 1, "single cover worker occupied");
            var ordinary = CoverLoadQueue.EnqueueAsync(new Music { Id = 22, Path = cover, IsRemote = true }, default);
            var next = new Music { Id = 23, Path = cover, IsRemote = true };
            var queued = CoverLoadQueue.EnqueueAsync(next, default);
            var foreground = CoverLoadQueue.EnqueueAsync(next, default, prioritize: true);
            gate.TrySetResult();
            var sources = await Task.WhenAll(current, ordinary, queued, foreground).WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                Check(order.SequenceEqual(new[] { 21, 23, 22 }), "foreground cover promotes the existing request without a duplicate read");
                Check(sources.All(source => source is not null) && !ReferenceEquals(sources[2], sources[3]),
                    "the ordinary queue drains and promoted waiters own independent image sources");
                var bitmap = sources[3] as Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap
                    ?? throw new InvalidOperationException("Foreground cover did not use the direct bitmap path.");
                using var pixels = bitmap.PixelBuffer.AsStream();
                byte[] firstPixel = new byte[4];
                pixels.ReadExactly(firstPixel);
                Check(firstPixel.AsSpan().SequenceEqual(new byte[] { 0, 128, 255, 255 }),
                    "foreground cover preserves decoded premultiplied BGRA pixels");
            }
            finally
            {
                foreach (var source in sources) (source as IDisposable)?.Dispose();
            }
        }
        finally
        {
            gate.TrySetResult();
            ToolUtils.ReadGate = null;
            ToolUtils.ReadStarted = null;
        }
    }

    private void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        _checks.Add("PASS: " + message);
    }

    private async Task CheckRankingTemplatesAsync(BrowseHost frame, SQLiteAsyncConnection db, AppViewModel app,
        StatsViewModel stats, string cover)
    {
        var songs = Enumerable.Range(100, 6).Select(id => new Music
        {
            Id = id, SongId = id, Title = $"Ranking song {id}", Author = $"Ranking artist {id}",
            Album = $"Ranking album {id}", Path = cover, ImageHash = $"ranking-{id}"
        }).ToArray();
        var now = DateTime.UtcNow;
        foreach (var music in songs)
        {
            await db.InsertAsync(new PlaybackHistory
            {
                MusicId = music.Id, SongIdAtPlay = music.SongId, Title = music.Title, Author = music.Author,
                Album = music.Album, StartedAt = now.AddMinutes(-5), EndedAt = now,
                TotalDurationMs = 180000, DurationPlayedMs = 150000
            });
        }
        app.Publish(songs);
        frame.Navigate(typeof(StatsPage));
        var page = (StatsPage)frame.Content;
        var scroll = (ScrollViewer)page.FindName("StatsScroll");
        await Until(() => !stats.IsLoading && stats.TopSongsSecond.Count == 1, "six tracks fill both song rankings");

        await ShowRankingAsync(stats.TopArtists, "artist ranking");
        await ShowRankingAsync(stats.TopAlbums, "album ranking");
        await ShowRankingAsync(stats.TopSongsFirst, "song ranking (1–5)");
        await ShowRankingAsync(stats.TopSongsSecond, "song ranking (6–10)");

        async Task ShowRankingAsync(object itemsSource, string name)
        {
            var list = FindRanking(page, itemsSource);
            Check(list is not null, $"{name} uses its compiled ItemsSource");
            await Until(() => Images(list!).Count > 0, $"{name} realizes its native template");
            var image = Images(list!)[0];
            var artwork = (FrameworkElement)VisualTreeHelper.GetParent(image);
            var binding = Interaction.GetBehaviors(image).OfType<AlbumCoverBehavior>().Single();
            Check(songs.Contains(binding.Music), $"{name} resolves a fixture song through its cover binding");
            double offset = artwork.TransformToVisual(scroll).TransformPoint(new(0, 0)).Y + scroll.VerticalOffset;
            scroll.ChangeView(null, Math.Max(0, offset - 80), null, true);
            await Until(() => image is { ActualWidth: > 0, ActualHeight: > 0, Source: WriteableBitmap { PixelWidth: 2, PixelHeight: 2 } },
                $"{name} displays decoded artwork on entering the viewport");
            Check(image.Source is WriteableBitmap, $"{name} displays decoded artwork on entering the viewport");
        }
    }

    private static ItemsControl? FindRanking(DependencyObject node, object itemsSource)
    {
        if (node is ItemsControl list && ReferenceEquals(list.ItemsSource, itemsSource)) return list;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindRanking(VisualTreeHelper.GetChild(node, i), itemsSource) is { } child) return child;
        return null;
    }

    private static async Task RevealStatsArtworkAsync(StatsPage page)
    {
        await Until(() => Images(page).Count == 3, "real compiled templates");
        var scroll = (ScrollViewer)page.FindName("StatsScroll");
        var artwork = (FrameworkElement)VisualTreeHelper.GetParent(Images(page)[0]);
        double offset = artwork.TransformToVisual(scroll).TransformPoint(new(0, 0)).Y + scroll.VerticalOffset;
        scroll.ChangeView(null, Math.Max(0, offset - 80), null, true);
    }

    private static List<Image> Images(DependencyObject root)
    {
        var result = new List<Image>();
        Visit(root, result);
        return result;
    }
    private static void Visit(DependencyObject node, List<Image> result)
    {
        if (node is Image image && Interaction.GetBehaviors(image).OfType<AlbumCoverBehavior>().Any()) result.Add(image);
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) Visit(VisualTreeHelper.GetChild(node, i), result);
    }
    private static async Task Until(Func<bool> predicate, string message)
    {
        long deadline = Environment.TickCount64 + 10000;
        while (!predicate() && Environment.TickCount64 < deadline) await Task.Delay(20);
        if (!predicate()) throw new TimeoutException(message);
    }
}
