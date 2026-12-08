using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Runtime.InteropServices;
using CommunityToolkit.WinUI;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SQLite;
using Windows.Foundation.Collections;
using Windows.Security.Credentials;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.ViewModel;

internal static class CatalogServiceProgram
{
    [STAThread]
    private static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(parameters =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new CatalogServiceApp();
        });
    }
}

internal sealed partial class CatalogServiceApp : Application
{
    private static readonly string Report = Path.Combine(AppContext.BaseDirectory, "catalog-service-result.txt");
    private readonly HashSet<string> _vaultEntries = [];
    private const string VaultResource = "OriginalSoundPlayer.MediaCatalog";

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        File.WriteAllText(Report, "STARTED\n");
        var window = new Window { Title = "Remote source service regression", Content = new Grid() };
        WinUIMusicPlayer.App.MainWindow = window;
        window.AppWindow.Move(new Windows.Graphics.PointInt32(-10000, -10000));
        window.Activate();
        var directory = Directory.CreateTempSubdirectory("remote-catalog-service-");
        AppSettings.MusicCoverCache = Path.Combine(directory.FullName, "Cache");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            if (Environment.GetEnvironmentVariable("REMOTE_CATALOG_LIBRARY_PUBLICATION") == "1")
                await VerifyLibraryPublicationAsync((Grid)window.Content, window.DispatcherQueue, directory.FullName);
            else if (Environment.GetEnvironmentVariable("REMOTE_CATALOG_LOCAL_SAVE_AND_SCAN") == "1")
                await VerifyLocalSaveAndScanAsync(window.DispatcherQueue, directory.FullName, deadline.Token);
            else if (Environment.GetEnvironmentVariable("REMOTE_CATALOG_STARTUP_SCANS") == "1")
            {
                await VerifyStartupScansAsync(window.DispatcherQueue, directory.FullName, deadline.Token);
                VerifySongListUpdates((Grid)window.Content);
            }
            else if (Environment.GetEnvironmentVariable("REMOTE_CATALOG_QUEUED_LYRICS") == "1")
                await VerifyQueuedLyricsAsync(directory.FullName, deadline.Token);
            else if (Environment.GetEnvironmentVariable("REMOTE_CATALOG_JELLYFIN_COVER_ONLY") == "1")
                await VerifyJellyfinCoversAsync(window.DispatcherQueue, directory.FullName, deadline.Token);
            else if (Environment.GetEnvironmentVariable("REMOTE_CATALOG_JELLYFIN_RESTORED_COVER_ID") is { Length: > 0 } restored)
                await VerifyJellyfinRestoredCoverAsync(window.DispatcherQueue, directory.FullName, restored, deadline.Token);
            else
            {
                await VerifyAsync(window.DispatcherQueue, directory.FullName, deadline.Token);
                Log("PASS: real connection forms, source service, Windows Vault, DispatcherQueue, and SQLite library lifecycle");
            }
        }
        catch (Exception ex)
        {
            Log(ex is CheckException ? ex.Message : $"FAIL: {ex.GetType().Name}");
            Environment.ExitCode = 1;
        }
        finally
        {
            foreach (string key in _vaultEntries) RemoveCredential(key);
            directory.Delete(recursive: true);
            window.Close();
            Exit();
        }
    }

    private static async Task VerifyLibraryPublicationAsync(Grid host, DispatcherQueue dispatcher, string directory)
    {
        var connection = new SQLiteAsyncConnection(Path.Combine(directory, "publication.db"));
        try
        {
            await connection.CreateTableAsync<Music>();
            await connection.CreateTableAsync<PlayList>();
            await connection.CreateTableAsync<PlayListMusic>();
            await new SongVersionStore(connection).InitializeAsync();
            var selected = new Music { Title = "B track", Album = "Album", ImageHash = "B-cover" };
            var renamed = new Music { Title = "C track", Album = "Album", ImageHash = "C-cover" };
            var removed = new Music { Title = "\U0001F3B5 track", Album = "Album" };
            var inserted = new Music { Title = "\uE001 track", Album = "Album" };
            var playlist = new PlayList { Name = "Committed playlist", SortOrder = 1 };
            await connection.InsertAllAsync(new[] { selected, renamed, removed });
            var startup = await LibraryChanges.ReadSnapshotAsync(connection, includePlaylists: true);
            var state = new LibraryState();
            state.Replace(startup.Music);
            var queries = new LibraryQueries(state);
            var visible = new BulkObservableCollection<Music>(state.Songs);
            var list = new ListView { ItemsSource = visible };
            host.Children.Add(list);
            var stable = queries.FindById(selected.Id);
            list.SelectedItem = stable;
            Check(queries.FindFirstByAlbum("Album")?.ImageHash == "B-cover", "initial cover does not match the first title");
            var collectionChanges = new List<NotifyCollectionChangedAction>();
            visible.CollectionChanged += (_, change) =>
            {
                Check(dispatcher.HasThreadAccess, "published library collection changed off the UI thread");
                collectionChanges.Add(change.Action);
            };

            await connection.RunInTransactionAsync(db =>
            {
                db.Execute("UPDATE Music SET Title='A track' WHERE Id=?", renamed.Id);
                db.Delete(removed);
                db.Insert(inserted);
                db.Insert(playlist);
                db.Insert(new PlayListMusic { PlayListId = playlist.Id, MusicId = renamed.Id, Order = 10 });
            });
            var delta = await LibraryChanges.ReadAsync(connection) ?? throw new CheckException("a managed commit required an unnecessary snapshot");
            await dispatcher.EnqueueAsync(() =>
            {
                LibraryState.ApplyChangedRows(state.Songs, delta.TrackIds, delta.Tracks, static row => row.Id);
                LibraryState.ApplyChangedRows(startup.Entries, delta.EntryIds, delta.Entries, static row => row.Id);
                LibraryState.RestoreTrackOrder(state.Songs);
                queries.Invalidate();
                var rows = CollectionsMarshal.AsSpan(state.Songs);
                if (!ObservableListUpdates.TryApplyToSongList(visible, rows)) visible.FillFrom(rows);
            });
            Check(visible.Select(row => row.Id).SequenceEqual(new[] { renamed.Id, selected.Id, inserted.Id }),
                "title edit, removal or insertion did not converge in the WinUI list");
            Check(ReferenceEquals(stable, list.SelectedItem) && !collectionChanges.Contains(NotifyCollectionChangedAction.Reset),
                "small library edit reset the WinUI list or discarded an unchanged selection");
            Check(queries.FindFirstByAlbum("Album")?.ImageHash == "C-cover" && startup.Entries.Single().MusicId == renamed.Id,
                "sorted album cover or playlist entry missed the committed metadata");

            // Model a failed dispatch after consuming the delta: a full resnapshot must also restore the created title.
            var recovered = await LibraryChanges.ReadSnapshotAsync(connection, includePlaylists: true);
            Check(recovered.Playlists?.Single().Name == playlist.Name && recovered.Entries.Single().PlayListId == playlist.Id,
                "fallback did not restore a committed playlist title and its entry together");
            Log("PASS: WinUI dispatcher publishes rename/add/remove without resetting selection, cover follows title order, and fallback restores playlist headers and mappings.");
        }
        finally { await connection.CloseAsync(); }
    }

    private static void VerifySongListUpdates(Grid host)
    {
        var initial = Enumerable.Range(0, 512).Select(number => new Music { Title = number.ToString() }).ToArray();
        var rows = new BulkObservableCollection<Music>(initial);
        var list = new ListView { ItemsSource = rows };
        host.Children.Add(list);
        var notifications = new List<NotifyCollectionChangedAction>();
        rows.CollectionChanged += (_, args) => notifications.Add(args.Action);
        var vectorChanges = new List<CollectionChange>();
        list.Items.VectorChanged += (_, args) => vectorChanges.Add(args.CollectionChange);

        Apply(initial);
        Check(notifications.Count == 0 && vectorChanges.Count == 0, "an unchanged song list emitted a notification");
        list.SelectedItem = initial[10];
        var smallChange = new[] { initial[^1] }.Concat(initial.Take(initial.Length - 1)).ToArray();
        Apply(smallChange);
        Check(notifications is [NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Add] &&
            vectorChanges is [CollectionChange.ItemRemoved, CollectionChange.ItemInserted] &&
            ReferenceEquals(list.SelectedItem, initial[10]), "a small reorder reset the list or lost an unaffected selection");

        notifications.Clear();
        vectorChanges.Clear();
        var reversed = smallChange.Reverse().ToArray();
        Apply(reversed);
        Check(notifications is [NotifyCollectionChangedAction.Reset] && vectorChanges is [CollectionChange.Reset] && rows.SequenceEqual(reversed),
            "a large song reorder did not use one bounded bulk notification");
        Log("PASS: WinUI ListView receives no changes for equal rows, item edits for a small reorder, and one Reset for a large reorder");

        void Apply(Music[] desired)
        {
            if (!ObservableListUpdates.TryApplyToSongList(rows, desired)) rows.FillFrom(desired);
        }
    }

    private static async Task VerifyStartupScansAsync(DispatcherQueue dispatcher, string directory, CancellationToken token)
    {
        using var transport = new WebDavTransport();
        await using var first = new Fixture();
        await using var second = new Fixture();
        await using var third = new Fixture();
        await using var manual = new Fixture();
        var sqlite = await OpenAsync(directory, mustBeFresh: true);
        try
        {
            var database = await InitializeAsync(sqlite);
            var projection = new AppViewModel(database, dispatcher);
            var service = new WebDavLibraryService(database, transport, new RemoteAudioCache(), NullLogger<WebDavLibraryService>.Instance);
            try
            {
                await service.StartAsync(projection);
                var metadata = new RemoteMetadata("Tagged track", "", "", 1, 1, 2001, 44100, 2, 16, 320, 1000);
                RemoteMetadataProbe.ReadForFixture = () => metadata;
                var sources = new[] { first, second, third }.Select((server, index) => new WebDavSource
                {
                    Name = $"Startup source {index}", BaseUri = server.Root, ScanOnStartup = true, ReadMetadata = index == 0
                }).ToArray();
                foreach (var source in sources) await database.SaveWebDavSourceAsync(source);

                await ScanAsync();
                Check(projection.SnapshotPublications == 1 && projection.IncrementalSnapshotPublications == 1,
                    $"three changed startup sources published {projection.SnapshotPublications} library snapshots; expected one incremental publication");
                Check(projection.SongsSource.Count == 3, "startup reconciliation lost committed tracks");
                var original = projection.SongsSource.ToArray();
                var tagged = original.Single(song => song.SourceId == sources[0].Id);
                Check(tagged.Title == "Tagged track" && tagged.Duration == TimeSpan.FromSeconds(1), "WebDAV tags were not published with the initial track");
                long metadataRevision = tagged.MetadataRevision;

                await SetMetadataPendingAsync("Deferred");
                await ScanAsync();
                Check(projection.SnapshotPublications == 1 && original.SequenceEqual(projection.SongsSource) && tagged.MetadataRevision == metadataRevision,
                    "unchanged startup scans or identical retried tags rewrote live songs");

                int durationChanges = 0;
                tagged.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName != nameof(Music.Duration)) return;
                    Check(dispatcher.HasThreadAccess, "duration change published off the UI thread");
                    durationChanges++;
                };
                metadata = metadata with { Title = "Revised title", DurationMs = 2000 };
                await SetMetadataPendingAsync("Pending");
                await service.ScanAsync(sources[0]).WaitAsync(token);
                Check(projection.SnapshotPublications == 2 && projection.IncrementalSnapshotPublications == 2 && projection.FindById(tagged.Id) == tagged
                    && tagged.Title == "Revised title" && tagged.Duration == TimeSpan.FromSeconds(2) && durationChanges == 1
                    && tagged.MetadataRevision == metadataRevision + 1, "manual metadata update failed to notify and retain the live row");

                string initialCover = tagged.ImageHash;
                first.DirectoryListingOverride = _ => Task.FromResult(Listing($"""
                    <d:response><d:href>/dav/tone.flac</d:href><d:propstat><d:prop><d:resourcetype/><d:getcontentlength>{first.Bytes.Length}</d:getcontentlength>
                    <d:getetag>&quot;v2&quot;</d:getetag></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
                    """));
                await ScanAsync();
                Check(projection.SnapshotPublications == 3 && projection.FindById(tagged.Id) is { } replacement
                    && replacement != tagged && replacement.ImageHash != initialCover && replacement.MetadataRevision == tagged.MetadataRevision
                    && projection.FindById(original.Single(song => song.SourceId == sources[1].Id).Id) == original.Single(song => song.SourceId == sources[1].Id),
                    "a new remote version did not replace just the row with the stale cover");
                Log("PASS: three startup sources, one incremental final publication, unchanged retry, live duration change, and cover row replacement");

                var manualSource = new WebDavSource { Name = "Manual source", BaseUri = manual.Root, ReadMetadata = false };
                await database.SaveWebDavSourceAsync(manualSource);
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int listings = 0;
                first.DirectoryListingOverride = async serverToken =>
                {
                    if (Interlocked.Increment(ref listings) == 1) return ChildDirectoryListing();
                    entered.TrySetResult();
                    await release.Task.WaitAsync(serverToken);
                    return Listing("");
                };
                try
                {
                    await service.StartConfiguredScansAsync();
                    var configured = service.GetConfiguredScansForFixture();
                    await entered.Task.WaitAsync(token);
                    Check(!configured.IsCompleted, "startup scan did not wait for the blocked child directory");
                    var local = new Music { Title = "New local song", Path = "fixture.flac" };
                    await sqlite.InsertAsync(local);
                    projection.AppendSongsBatch([local]);
                    await service.ScanAsync(manualSource).WaitAsync(token);
                    Check(projection.SnapshotPublications == 4 && projection.SongsSource.Any(song => song.SourceId == manualSource.Id),
                        "manual scan failed to publish while a startup source was still running");
                    await service.CancelScanAsync(sources[0].Id).WaitAsync(token);
                    await configured.WaitAsync(token);
                    // The independent manual scan already published the earlier committed directory change.
                    Check(projection.SnapshotPublications == 4 && service.GetStatus(sources[0].Id) is { Phase: "Cancelled" }
                        && projection.FindById(tagged.Id) is { IsMissing: true } && projection.FindById(local.Id) == local
                        && projection.SongsSource.Count == 5 && !projection.PublishedOffUiThread,
                        "cancel did not preserve a committed missing flag, the local row, and the independent manual scan");
                }
                finally { release.TrySetResult(); }

                first.DirectoryListingOverride = null;
                await service.ScanAsync(sources[0]).WaitAsync(token);
                Check(projection.FindById(tagged.Id) is { IsMissing: false }, "retry did not restore the missing track with its original ID");
                listings = 0;
                first.DirectoryListingOverride = _ => Task.FromResult(Interlocked.Increment(ref listings) == 1
                    ? ChildDirectoryListing() : "<d:multistatus xmlns:d=\"DAV:\"><d:response>");
                await service.StartConfiguredScansAsync();
                await service.GetConfiguredScansForFixture().WaitAsync(token);
                Check(service.GetStatus(sources[0].Id) is { Phase: "Failed" } && projection.FindById(tagged.Id) is { IsMissing: true }
                    && projection.SnapshotPublications == 6, "failed startup source did not publish its committed directory changes once");
                Log("PASS: startup cancellation and failure, committed missing tracks, retry, and concurrent manual and local changes");

                async Task ScanAsync()
                {
                    await service.StartConfiguredScansAsync();
                    await service.GetConfiguredScansForFixture().WaitAsync(token);
                    Check(sources.All(source => service.GetStatus(source.Id) is { Phase: "Completed", Found: 1 }),
                        "startup sources did not complete using real loopback listings");
                }

                Task SetMetadataPendingAsync(string state) => sqlite.ExecuteAsync(
                    "UPDATE RemoteTrack SET MetadataState=? WHERE MusicId=?", state, tagged.Id);
            }
            finally
            {
                await service.StopAsync();
                RemoteMetadataProbe.ReadForFixture = null;
            }
        }
        finally { await sqlite.CloseAsync(); }

        static string ChildDirectoryListing() => Listing("""
            <d:response><d:href>/dav/child/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop>
            <d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
            """);

        static string Listing(string responses) => $"<d:multistatus xmlns:d=\"DAV:\">{responses}</d:multistatus>";
    }

    private static async Task VerifyQueuedLyricsAsync(string directory, CancellationToken token)
    {
        using var transport = new WebDavTransport();
        await using var originalServer = LyricsServer("original");
        await using var replacementServer = LyricsServer("replacement");
        var sqlite = await OpenAsync(directory, mustBeFresh: true);
        try
        {
            var database = await InitializeAsync(sqlite);
            var service = new WebDavLibraryService(database, transport, new RemoteAudioCache(), NullLogger<WebDavLibraryService>.Instance);
            try
            {
                var source = new WebDavSource { Name = "Lyrics fixture", BaseUri = originalServer.Root };
                await database.SaveWebDavSourceAsync(source);
                Music track = await AddTrackAsync("tone.flac");
                Music slotHolder = await AddTrackAsync("holder.flac");
                var original = await ReadAsync(track);
                Check(original.SourceAvailable && original.Document?.Original.Content.Contains("original", StringComparison.Ordinal) == true,
                    "original WebDAV lyrics did not populate the cache");

                var changed = await ReadWhileChangingSourceAsync(originalServer, () => source.BaseUri = replacementServer.Root);
                Check(changed.SourceAvailable && changed.Document?.Original.Content.Contains("replacement", StringComparison.Ordinal) == true,
                    "queued WebDAV lyrics used stale configuration or cached original lyrics");

                var disabled = await ReadWhileChangingSourceAsync(replacementServer, () => source.Enabled = false);
                Check(!disabled.SourceAvailable && disabled.Document is null, "disabled WebDAV source returned cached lyrics");

                source.Enabled = true;
                source.ConfigurationRevision++;
                await database.SaveWebDavSourceAsync(source);
                replacementServer.DirectoryListingOverride = _ => Task.FromResult("<d:multistatus xmlns:d=\"DAV:\"><d:response>");
                var malformed = await ReadAsync(track);
                Check(malformed.SourceAvailable && malformed.Document is null, "malformed WebDAV directory response did not fall back");
                Log("PASS: real loopback WebDAV lyrics cache, configuration changes and disabling while queued, and malformed XML fallback");

                async Task<Music> AddTrackAsync(string fileName)
                {
                    string href = "/dav/" + fileName;
                    var song = new Music { SourceId = source.Id, Title = fileName, Path = $"webdav://{source.Id}{href}" };
                    await sqlite.InsertAsync(song);
                    await sqlite.InsertAsync(new RemoteTrack { MusicId = song.Id, SourceId = source.Id, Href = href, ParentHref = "/dav/" });
                    return song;
                }

                Task<(LyricsDocument? Document, bool SourceAvailable, bool RequestFailed, int SourceRevision)> ReadAsync(Music song) =>
                    service.ReadLyricsDocumentAsync(song, RemoteSourceKind.WebDav, "lrc,krc,qrc,ttml", token);

                async Task<(LyricsDocument? Document, bool SourceAvailable, bool RequestFailed, int SourceRevision)> ReadWhileChangingSourceAsync(Fixture activeServer, Action update)
                {
                    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var listing = activeServer.DirectoryListingOverride!;
                    activeServer.DirectoryListingOverride = async serverToken =>
                    {
                        entered.TrySetResult();
                        await release.Task.WaitAsync(serverToken);
                        return await listing(serverToken);
                    };
                    var inFlight = ReadAsync(slotHolder);
                    try
                    {
                        await entered.Task.WaitAsync(token);
                        var queued = ReadAsync(track);
                        Check(!queued.IsCompleted, "lyrics request did not wait for its slot");
                        update();
                        source.ConfigurationRevision++;
                        await database.SaveWebDavSourceAsync(source);
                        release.TrySetResult();
                        var stale = await inFlight;
                        Check(!stale.SourceAvailable, "an in-flight request retained a superseded source configuration");
                        return await queued;
                    }
                    finally
                    {
                        release.TrySetResult();
                        activeServer.DirectoryListingOverride = listing;
                    }
                }
            }
            finally { await service.StopAsync(); }
        }
        finally { await sqlite.CloseAsync(); }

        static Fixture LyricsServer(string text)
        {
            byte[] content = Encoding.UTF8.GetBytes("[00:01.000]" + text);
            string listing = $"""
                <d:multistatus xmlns:d="DAV:"><d:response><d:href>/dav/tone.lrc</d:href><d:propstat>
                <d:prop><d:resourcetype/><d:getcontentlength>{content.Length}</d:getcontentlength></d:prop>
                <d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>
                """;
            return new Fixture(wave: content) { DirectoryListingOverride = _ => Task.FromResult(listing) };
        }
    }

    private static async Task VerifyLocalSaveAndScanAsync(DispatcherQueue dispatcher, string directory, CancellationToken token)
    {
        using var transport = new WebDavTransport();
        await using var server = new Fixture();
        var sqlite = await OpenAsync(directory, mustBeFresh: true);
        try
        {
            var database = await InitializeAsync(sqlite);
            var projection = new AppViewModel(database, dispatcher);
            var service = new WebDavLibraryService(database, transport, new RemoteAudioCache(), NullLogger<WebDavLibraryService>.Instance);
            try
            {
                await service.StartAsync(projection);
                using var form = new WebDavConnectionViewModel(transport, service)
                {
                    Address = server.Root, Name = "Local save and scan", ReadMetadata = false
                };
                await form.ConnectCommand.ExecuteAsync(null).WaitAsync(token);
                Check(form.TryPrepareSave(out var source, out var password), "real loopback connection did not prepare a save snapshot");
                form.Dispose();
                await sqlite.ExecuteAsync("CREATE TRIGGER FailFixtureSource BEFORE INSERT ON WebDavSource BEGIN SELECT RAISE(ABORT, 'fixture save failure'); END");
                try
                {
                    await service.SaveAndScanSourceAsync(source, password).WaitAsync(token);
                    throw new CheckException("Expected a fixture database failure.");
                }
                catch (SQLiteException) { }
                Check(source.Id == 0 && (await database.GetRemoteSourcesAsync()).Count == 0 && service.GetStatus(source.Id) is null,
                    "failed real transaction left a source or scan");
                await sqlite.ExecuteAsync("DROP TRIGGER FailFixtureSource");

                server.FailDirectoryListings = true;
                await service.SaveAndScanSourceAsync(source, password).WaitAsync(token);
                Check((await database.GetRemoteSourcesAsync()).Single().Id == source.Id, "retry did not durably save the prepared source exactly once");
                await service.GetScheduledScanForFixture(source.Id).WaitAsync(token);
                Check(service.GetStatus(source.Id) is { Phase: "Failed", Error: "RequestFailed" }
                    && (await database.Versions.ReadLibraryAsync(false)).Music.Count == 0,
                    "the first scan hid the provider failure or imported tracks while the server failed");
                server.FailDirectoryListings = false;
                await service.ScanAsync(source).WaitAsync(token);
                Check(service.GetStatus(source.Id) is { Phase: "Completed", Found: 1 }
                    && (await database.Versions.ReadLibraryAsync(false)).Music.Count == 1
                    && (await database.GetRemoteSourcesAsync()).Single().Id == source.Id,
                    "scan retry after provider recovery did not import exactly one song under the saved source");
                Log("PASS: real loopback, prepared and closed form, SQLite failure and retry, provider failure and manual scan retry");
            }
            finally { await service.StopAsync(); }
        }
        finally { await sqlite.CloseAsync(); }
    }

    private async Task VerifyJellyfinCoversAsync(DispatcherQueue dispatcher, string directory, CancellationToken token)
    {
        using var transport = new WebDavTransport();
        var sqlite = await OpenAsync(directory, mustBeFresh: true);
        try
        {
            var database = await InitializeAsync(sqlite);
            var projection = new AppViewModel(database, dispatcher);
            var service = new WebDavLibraryService(database, transport, new RemoteAudioCache(), NullLogger<WebDavLibraryService>.Instance);
            try
            {
                await service.StartAsync(projection);
                var source = new WebDavSource
                {
                    Kind = RemoteSourceKind.Jellyfin, Name = "Jellyfin test",
                    BaseUri = Require("REMOTE_CATALOG_JELLYFIN_URL"), UserName = Require("REMOTE_CATALOG_JELLYFIN_USER")
                };
                string password = Require("REMOTE_CATALOG_JELLYFIN_PASSWORD", allowEmpty: true);
                await service.TestSourceAsync(source, password, token);
                await service.SaveSourceAsync(source, password);
                _vaultEntries.Add(source.CredentialKey);
                await service.ScanAsync(source).WaitAsync(token);
                Check(service.GetStatus(source.Id) is { Phase: "Completed" }, "Jellyfin fixture scan failed");
                var missing = await FindTrackAsync("REMOTE_CATALOG_JELLYFIN_MISSING_IMAGE_ID");
                var noCandidate = await FindTrackAsync("REMOTE_CATALOG_JELLYFIN_NO_IMAGE_ITEM_ID");
                var (music, _) = await database.Versions.ReadLibraryAsync(false);
                byte[]? found = null;
                var requested = new HashSet<string>();
                foreach (var song in music)
                {
                    var remote = await database.GetRemoteTrackAsync(song.Id);
                    if (remote is null || string.IsNullOrEmpty(remote.CoverId) || !requested.Add(remote.CoverId)) continue;
                    var candidate = await service.ReadCoverResultAsync(song, token);
                    if (candidate.Bytes.Length == 0) continue;
                    Check(!candidate.CanMatch, "positive server art permitted external matching");
                    found = candidate.Bytes;
                    break;
                }
                Check(found is { Length: > 0 }, "expected server art in the Jellyfin test library");
                string missingAlbum = WebDavCachePaths.GetServerCoverKey(missing.ImageHash);
                var sibling = music.FirstOrDefault(song => song.Id != missing.Id && song.Title != missing.Title &&
                    WebDavCachePaths.GetServerCoverKey(song.ImageHash) == missingAlbum);
                Check(sibling is not null, "expected another track in the missing-art album fixture");
                await CheckJellyfinCoverCacheAsync(service, source, missing, sibling!, noCandidate, found!, token);
                Log("PASS: Jellyfin server art, confirmed 404, legacy cache and key, match reuse and precedence, cache clear, and offline gate");

                async Task<Music> FindTrackAsync(string variable)
                {
                    var result = await database.GetRemoteMusicAsync(source.Id, Require(variable));
                    return result ?? throw new CheckException("Expected Jellyfin cover fixture track ID.");
                }
            }
            finally { await service.StopAsync(); }
        }
        finally { await sqlite.CloseAsync(); }
    }

    private async Task VerifyJellyfinRestoredCoverAsync(DispatcherQueue dispatcher, string directory, string itemId, CancellationToken token)
    {
        itemId = Guid.Parse(itemId).ToString("N");
        string albumId = Environment.GetEnvironmentVariable("REMOTE_CATALOG_JELLYFIN_PREVIOUS_ALBUM_ID") is { Length: > 0 } album
            ? Guid.Parse(album).ToString("N") : "";
        using var transport = new WebDavTransport();
        var sqlite = await OpenAsync(directory, mustBeFresh: true);
        try
        {
            var database = await InitializeAsync(sqlite);
            var projection = new AppViewModel(database, dispatcher);
            var service = new WebDavLibraryService(database, transport, new RemoteAudioCache(), NullLogger<WebDavLibraryService>.Instance);
            try
            {
                await service.StartAsync(projection);
                var source = new WebDavSource
                {
                    Kind = RemoteSourceKind.Jellyfin, Name = "Restored cover fixture",
                    BaseUri = Require("REMOTE_CATALOG_JELLYFIN_URL"), UserName = Require("REMOTE_CATALOG_JELLYFIN_USER")
                };
                string password = Require("REMOTE_CATALOG_JELLYFIN_PASSWORD", allowEmpty: true);
                await service.TestSourceAsync(source, password, token);
                await service.SaveSourceAsync(source, password);
                _vaultEntries.Add(source.CredentialKey);

                // Start at the previous catalog state without item art. Its optional album candidate had no primary image either.
                var old = new CatalogTrack(itemId, "Previously missing cover", "Fixture artist", "Fixture album", albumId, "", "",
                    1, 1, 0, TimeSpan.Zero, "flac", -1, albumId, "");
                var imported = await database.CommitCatalogTracksAsync(source, "previous-cover-fixture", [old], token);
                var playing = imported.Single();
                projection.SongsSource.Add(playing);
                string oldHash = playing.ImageHash;
                string cacheRoot = AppSettings.MusicCoverCache;
                Directory.CreateDirectory(WebDavCachePaths.Covers(cacheRoot));
                string oldRaw = WebDavCachePaths.Cover(cacheRoot, oldHash);
                string oldMiss = WebDavCachePaths.MissingCover(cacheRoot, oldHash);
                await File.WriteAllBytesAsync(oldRaw, [], token);
                await File.WriteAllBytesAsync(oldMiss, [], token);
                byte[] fallback = CreateMatchedCoverFixture(31);
                await service.CacheMatchedCoverAsync(playing, oldHash, fallback, token);
                string oldMatch = WebDavCachePaths.MatchedCover(cacheRoot, oldHash);
                Check(File.Exists(oldMatch) && (await service.ReadCoverAsync(playing, token)).AsSpan().SequenceEqual(fallback),
                    "previous Jellyfin fallback was not present before resync");

                await service.ScanAsync(source).WaitAsync(token);
                var updated = await database.GetRemoteMusicAsync(source.Id, itemId);
                var remote = await database.GetRemoteTrackAsync(playing.Id);
                Check(service.GetStatus(source.Id) is { Phase: "Completed" } && updated is not null && updated.Id == playing.Id
                    && remote?.CoverId == itemId && playing.ImageHash == updated.ImageHash && updated.ImageHash != oldHash
                    && WebDavCachePaths.GetServerCoverKey(updated.ImageHash) != WebDavCachePaths.GetServerCoverKey(oldHash),
                    "resync did not publish the same song's new Jellyfin item cover key");
                var (bytes, canMatch) = await service.ReadCoverResultAsync(playing, token);
                bool validImage = bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xd8, 0xff }) ||
                    bytes.AsSpan().StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47 });
                string freshRaw = WebDavCachePaths.Cover(cacheRoot, playing.ImageHash);
                Check(validImage && !canMatch && File.Exists(freshRaw) && File.Exists(oldRaw) && File.Exists(oldMiss) && File.Exists(oldMatch)
                    && WebDavCachePaths.FindCover(cacheRoot, playing.ImageHash) == freshRaw,
                    "the player did not use the server image while the previous miss and fallback were still cached");
                Log($"PASS: resync replaced the previous cover cache key with Jellyfin item art ({bytes.Length} bytes), keeping track ID and previous cache files");
            }
            finally { await service.StopAsync(); }
        }
        finally { await sqlite.CloseAsync(); }
    }

    private static byte[] CreateMatchedCoverFixture(byte red)
    {
        // One opaque BGRA pixel in a top-down BMP.
        byte[] bmp = [
            66, 77, 58, 0, 0, 0, 0, 0, 0, 0, 54, 0, 0, 0, 40, 0, 0, 0,
            1, 0, 0, 0, 255, 255, 255, 255, 1, 0, 32, 0, 0, 0, 0, 0,
            4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, red, 255
        ];
        return bmp;
    }

    private static async Task CheckJellyfinCoverCacheAsync(WebDavLibraryService service, WebDavSource source, Music missing,
        Music sibling, Music noCandidate, byte[] serverArt, CancellationToken token)
    {
        string root = AppSettings.MusicCoverCache;
        Directory.CreateDirectory(WebDavCachePaths.Covers(root));
        string raw = WebDavCachePaths.Cover(root, missing.ImageHash);
        string negative = WebDavCachePaths.MissingCover(root, missing.ImageHash);
        string matched = WebDavCachePaths.MatchedCover(root, missing.ImageHash);
        // Isolate this 404 from optional catalog probing for a song whose album may happen to be reused.
        if (File.Exists(negative)) File.Delete(negative);
        await File.WriteAllBytesAsync(raw, [], token);
        var missingResult = await service.ReadCoverResultAsync(missing, token);
        Check(missingResult.CanMatch && missingResult.Bytes.Length == 0 && File.Exists(negative),
            "legacy zero cache did not resolve into a confirmed 404");
        byte[] fixtureMatch = CreateMatchedCoverFixture(70);
        await service.CacheMatchedCoverAsync(missing, "outdated-hash", fixtureMatch, token);
        Check(!File.Exists(matched), "a stale matching result reached the cache");
        await service.CacheMatchedCoverAsync(missing, missing.ImageHash, fixtureMatch, token);
        Check(await service.ReadCoverResultAsync(missing, token) is { CanMatch: false } cached &&
            cached.Bytes.AsSpan().SequenceEqual(fixtureMatch) && WebDavCachePaths.FindCover(root, missing.ImageHash) == matched,
            "matched cover was not reused");
        Check(await service.ReadCoverResultAsync(sibling, token) is { CanMatch: true, Bytes.Length: 0 },
            "another track inherited its sibling's matched cover");
        byte[] differentMatch = CreateMatchedCoverFixture(129);
        await service.CacheMatchedCoverAsync(sibling, sibling.ImageHash, differentMatch, token);
        Check((await service.ReadCoverResultAsync(sibling, token)).Bytes.AsSpan().SequenceEqual(differentMatch),
            "same-album sibling could not retain a different matched cover");
        await File.WriteAllBytesAsync(raw, serverArt, token);
        Check(await service.ReadCoverResultAsync(missing, token) is { CanMatch: false } preferred &&
            preferred.Bytes.AsSpan().SequenceEqual(serverArt) && WebDavCachePaths.FindCover(root, missing.ImageHash) == raw,
            "server raw art did not retain priority over the match");

        string newKey = noCandidate.ImageHash;
        noCandidate.ImageHash = "";
        Check((await service.ReadCoverResultAsync(noCandidate, token)).CanMatch,
            "an older track without ImageHash could not match");
        await service.CacheMatchedCoverAsync(noCandidate, "", fixtureMatch, token);
        Check((await service.ReadCoverResultAsync(noCandidate, token)).Bytes.AsSpan().SequenceEqual(fixtureMatch)
            && File.Exists(WebDavCachePaths.MatchedCover(root, newKey)), "legacy track could not reuse its new stable match key");
        await service.ClearCoverCacheAsync(root);
        Check(!File.Exists(raw) && !File.Exists(matched) && !File.Exists(negative), "clearing covers left a Jellyfin cache entry");
        service.ReportSourceFailure(source.Id);
        Check(await service.ReadCoverResultAsync(noCandidate, token) is { CanMatch: false, Bytes.Length: 0 },
            "an unavailable Jellyfin source triggered an external match");
    }

    private async Task VerifyAsync(DispatcherQueue dispatcher, string directory, CancellationToken token)
    {
        using var transport = new WebDavTransport();
        await using var davFixture = new Fixture();
        var sqlite = await OpenAsync(directory, mustBeFresh: true);
        WebDavSource jellyfin;
        WebDavSource navidrome;
        WebDavSource dav;
        int[] initialIds;
        try
        {
            var database = await InitializeAsync(sqlite);
            var projection = new AppViewModel(database, dispatcher);
            var diagnostics = new ConnectionDiagnosticsLogger();
            var service = new WebDavLibraryService(database, transport, new RemoteAudioCache(), diagnostics);
            try
            {
                await service.StartAsync(projection);
                await VerifyAddressDiagnosticsAsync(service, diagnostics, token);
                var notifications = new List<bool>();
                service.SourcesChanged += () => notifications.Add(dispatcher.HasThreadAccess);
                dav = new WebDavSource { Name = "WebDAV fixture", BaseUri = davFixture.Root, ReadMetadata = false };
                await service.TestSourceAsync(dav, "", token);
                await service.SaveSourceAsync(dav, "");
                await service.ScanAsync(dav).WaitAsync(token);
                Check(service.GetStatus(dav.Id) is { Phase: "Completed", Found: 1 }, "WebDAV fixture must scan one resource");

                jellyfin = await AddCatalogAsync(service, database, transport, diagnostics, RemoteSourceKind.Jellyfin, token);
                navidrome = await AddCatalogAsync(service, database, transport, diagnostics, RemoteSourceKind.Navidrome, token);
                Check(dav.Id != jellyfin.Id && jellyfin.Id != navidrome.Id && dav.Id != navidrome.Id, "source IDs across providers collided");
                var (music, _) = await database.Versions.ReadLibraryAsync(false);
                Check(music.Count == projection.SongsSource.Count && !projection.PublishedOffUiThread && notifications is [true, true, true],
                    "source or track publication skipped the WinUI dispatcher");
                initialIds = [.. music.Select(song => song.Id).Order()];
                Check(initialIds.Distinct().Count() == music.Count, "Music IDs collided");
                var davTrack = await service.ResolveAsync(music.Single(song => song.SourceId == dav.Id));
                Check(WebDavLibraryService.GetResourceIdentity(davTrack.Track).StartsWith("webdav://", StringComparison.Ordinal),
                    "legacy WebDAV track identity changed");
                foreach (var source in new[] { jellyfin, navidrome })
                {
                    var song = music.First(track => track.SourceId == source.Id && track.ImageHash.Length != 0 && track.Extension == "flac");
                    var (resolved, track) = await service.ResolveAsync(song);
                    Check(resolved.Kind == source.Kind && track.MusicId == song.Id && track.ResourcePath == song.Path
                        && track.ETag.Length == 0, $"{source.Kind} wrong persisted media descriptor");
                    byte[] cover = await service.ReadCoverAsync(song, token);
                    Check(cover.Length > 0, $"{source.Kind} source-service cover load failed");
                    var open = service.CreateAudioOpener(resolved, track);
                    await using var media = await open(0, 3, true, token);
                    Check(media.Message.StatusCode == HttpStatusCode.PartialContent, $"{source.Kind} source-service raw open failed");
                    byte[] marker = new byte[4];
                    await media.Stream.ReadExactlyAsync(marker, token);
                    Check(marker.AsSpan().SequenceEqual("fLaC"u8), $"{source.Kind} source-service changed original FLAC");
                }
            }
            finally { await service.StopAsync(); }
        }
        finally { await sqlite.CloseAsync(); }
        Log("PASS all three source IDs isolated in one library; real authenticated descriptor, raw audio, and cover after sync");

        sqlite = await OpenAsync(directory, mustBeFresh: false);
        try
        {
            var database = await InitializeAsync(sqlite);
            var projection = new AppViewModel(database, dispatcher);
            var service = new WebDavLibraryService(database, transport, new RemoteAudioCache(), NullLogger<WebDavLibraryService>.Instance);
            try
            {
                await service.StartAsync(projection);
                var sources = await database.GetRemoteSourcesAsync();
                Check(sources.Count == 3 && (await database.GetWebDavSourcesAsync()).Single().Id == dav.Id, "provider classification changed after reopen");
                foreach (var source in sources)
                {
                    using var form = new WebDavConnectionViewModel(transport, service, source);
                    if (source.Kind != RemoteSourceKind.WebDav)
                    {
                        await form.ConnectCommand.ExecuteAsync(null).WaitAsync(token);
                        Check(form.Status == "MusicSourcesTestSucceeded", $"{source.Kind} could not restore vault credential");
                    }
                    await service.ScanAsync(source).WaitAsync(token);
                    Check(service.GetStatus(source.Id)?.Phase == "Completed", $"{source.Kind} repeat sync after reopening failed");
                }
                var (reopened, _) = await database.Versions.ReadLibraryAsync(false);
                Check(initialIds.SequenceEqual(reopened.Select(song => song.Id).Order()), "repeat full sync after reopening changed Music IDs");

                var disabled = sources.Single(source => source.Id == jellyfin.Id);
                using var edit = new WebDavConnectionViewModel(transport, service, disabled) { Enabled = false };
                Check(await CommitSourceAsync(service, edit) is not null, "could not disable Jellyfin source");
                var jellyfinTrack = reopened.First(track => track.SourceId == disabled.Id);
                await ExpectUnavailableAsync(service, jellyfinTrack);

                await service.RemoveSourceAsync(sources.Single(source => source.Id == navidrome.Id));
                Check(!HasCredential(navidrome.CredentialKey), "removal left the Navidrome credential");
                var (remaining, _) = await database.Versions.ReadLibraryAsync(false);
                Check(remaining.All(song => song.SourceId != navidrome.Id)
                    && remaining.Any(song => song.SourceId == jellyfin.Id) && remaining.Any(song => song.SourceId == dav.Id),
                    "remove changed another provider's records");
            }
            finally { await service.StopAsync(); }
        }
        finally { await sqlite.CloseAsync(); }
        sqlite = await OpenAsync(directory, mustBeFresh: false);
        try
        {
            var database = await InitializeAsync(sqlite);
            var sources = await database.GetRemoteSourcesAsync();
            Check(sources.Count == 2 && sources.Single(source => source.Kind == RemoteSourceKind.Jellyfin) is { Enabled: false }
                && sources.Single(source => source.Kind == RemoteSourceKind.WebDav).Id == dav.Id,
                "disable or removal was lost on database restart");
        }
        finally { await sqlite.CloseAsync(); }
        Log("PASS real vault-backed reopen/repeat, persisted disable, removal and credential cleanup");
    }

    private static async Task VerifyAddressDiagnosticsAsync(WebDavLibraryService service, ConnectionDiagnosticsLogger diagnostics,
        CancellationToken token)
    {
        const string address = "http://hidden-user:hidden-userinfo@127.0.0.1:8096/?private-query=hidden-query";
        const string password = "hidden-test-password";
        var source = new WebDavSource { Kind = RemoteSourceKind.Jellyfin, BaseUri = address, UserName = "hidden-test-user" };
        try
        {
            await service.TestSourceAsync(source, password, token);
            throw new CheckException("Malformed address should not pass a connection test.");
        }
        catch (WebDavException ex) when (ex.Code == "InvalidAddress") { }
        var warning = diagnostics.Take();
        Check(!warning.AttachedException && warning.Message.Contains("Jellyfin NormalizeAddress", StringComparison.Ordinal)
            && warning.Message.Contains("WebDavException (", StringComparison.Ordinal)
            && !warning.Message.Contains("hidden-", StringComparison.Ordinal) && !warning.Message.Contains("127.0.0.1", StringComparison.Ordinal),
            "invalid addresses log the stage and exception type without input, credentials, or exception payload");

        try
        {
            await service.TestSourceAsync(source, password, new CancellationToken(canceled: true));
            throw new CheckException("Caller cancellation should still cancel the connection test.");
        }
        catch (OperationCanceledException) { }
        Check(diagnostics.IsEmpty, "caller cancellation does not create a failure warning");
        Log("PASS connection diagnostics redact input and skip caller cancellation");
    }

    private async Task<WebDavSource> AddCatalogAsync(WebDavLibraryService service, MusicDatabaseService database, WebDavTransport transport,
        ConnectionDiagnosticsLogger diagnostics, RemoteSourceKind kind, CancellationToken token)
    {
        string prefix = "REMOTE_CATALOG_" + kind.ToString().ToUpperInvariant() + "_";
        string password = Require(prefix + "PASSWORD", allowEmpty: true);
        using var form = new WebDavConnectionViewModel(transport, service, kind: kind)
        {
            Name = kind.ToString(), Address = Require(prefix + "URL"), UserName = Require(prefix + "USER"),
            Password = Guid.NewGuid().ToString("N")
        };
        await form.ConnectCommand.ExecuteAsync(null).WaitAsync(token);
        Check(form.Status == "WebDavAuthenticationError", $"{kind} invalid credentials not rejected by real connection form");
        var warning = diagnostics.Take();
        // Navidrome 在第一条探活请求上检查凭据。
        string failedStage = kind == RemoteSourceKind.Jellyfin ? "Authenticate" : "ProbeCatalog";
        Check(!warning.AttachedException && warning.Message.Contains($"{kind} {failedStage}", StringComparison.Ordinal)
            && warning.Message.Contains("WebDavException (", StringComparison.Ordinal)
            && !warning.Message.Contains(form.UserName, StringComparison.Ordinal) && !warning.Message.Contains(form.Password, StringComparison.Ordinal)
            && (kind != RemoteSourceKind.Jellyfin || warning.Message.Contains("HTTP 401", StringComparison.Ordinal)),
            $"{kind} authentication diagnostic must contain only failure metadata");
        Check(!form.TryPrepareSave(out _, out _) && (await database.GetRemoteSourcesAsync()).All(source => source.Kind != kind),
            $"{kind} invalid login was persisted");
        form.Password = password;
        await form.ConnectCommand.ExecuteAsync(null).WaitAsync(token);
        Check(form.Status == "MusicSourcesTestSucceeded", $"{kind} real authenticated connection failed: {form.Status}");
        var source = await CommitSourceAsync(service, form) ?? throw new CheckException($"{kind} real source form could not save");
        _vaultEntries.Add(source.CredentialKey);
        Check(HasCredential(source.CredentialKey), $"{kind} save did not publish its isolated vault entry");
        await WaitForScanCompletionAsync(service, source.Id, token);
        var status = service.GetStatus(source.Id);
        Check(status is { Phase: "Completed", Found: > 0 }, $"{kind} source scan failed: {status?.Error ?? status?.Phase}");
        Log($"PASS {kind} rejected failed login, recovered, saved, and scanned {status!.Found} tracks");
        return source;
    }

    private static async Task<WebDavSource?> CommitSourceAsync(WebDavLibraryService service, WebDavConnectionViewModel form)
    {
        if (!form.TryPrepareSave(out var source, out var password)) return null;
        await service.SaveAndScanSourceAsync(source, password);
        return source;
    }

    private static async Task WaitForScanCompletionAsync(WebDavLibraryService service, int sourceId, CancellationToken token)
    {
        while (service.GetStatus(sourceId)?.Phase is not ("Completed" or "Failed" or "Cancelled"))
            await Task.Delay(20, token);
    }

    private static async Task ExpectUnavailableAsync(WebDavLibraryService service, Music song)
    {
        try
        {
            await service.ResolveAsync(song);
            throw new CheckException("Disabled source resolved for playback.");
        }
        catch (WebDavException ex) when (ex.Code == "SourceUnavailable") { }
    }

    private static Task<SQLiteAsyncConnection> OpenAsync(string directory, bool mustBeFresh) =>
        LibraryDatabaseMigration.OpenAsync(null, directory, async (db, upgrading) =>
        {
            Check(upgrading == mustBeFresh, "isolated database generation did not match expected startup path");
            await db.CreateTableAsync<Music>();
            await db.CreateTableAsync<MusicLyrics>();
            await db.CreateTableAsync<MusicLyricsRecord>();
            await db.CreateTableAsync<LyricsSearchStateRecord>();
            await db.CreateTableAsync<PlayListMusic>();
            await MusicDatabaseService.EnsureRemoteCatalogSchemaAsync(db, upgrading);
        }, _ => throw new CheckException("Unexpected backup for fresh or same-generation isolated DB."));

    private static async Task<MusicDatabaseService> InitializeAsync(SQLiteAsyncConnection sqlite)
    {
        var database = new MusicDatabaseService(sqlite);
        await database.Versions.InitializeAsync();
        await database.Lyrics.InitializeAsync();
        await LibraryChanges.ReadSnapshotAsync(sqlite);
        return database;
    }

    private static string Require(string name, bool allowEmpty = false) =>
        Environment.GetEnvironmentVariable(name) is { } value && (allowEmpty || value.Length > 0)
            ? value : throw new CheckException($"Missing fixture environment variable {name}.");

    private static bool HasCredential(string key)
    {
        try { return new PasswordVault().Retrieve(VaultResource, key) is not null; }
        catch { return false; }
    }

    private static void RemoveCredential(string key)
    {
        try
        {
            var vault = new PasswordVault();
            vault.Remove(vault.Retrieve(VaultResource, key));
        }
        catch { }
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new CheckException("FAIL: " + description);
    }

    private static void Log(string message) => File.AppendAllText(Report, message + "\n");
    private sealed class CheckException(string description) : Exception(description);

    private sealed class ConnectionDiagnosticsLogger : ILogger<WebDavLibraryService>
    {
        private readonly ConcurrentQueue<(string Message, bool AttachedException)> _warnings = new();
        public bool IsEmpty => _warnings.IsEmpty;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level == LogLevel.Warning;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level)) return;
            string message = formatter(state, exception);
            if (message.StartsWith("Remote source connection test failed:", StringComparison.Ordinal))
                _warnings.Enqueue((message, exception is not null));
        }

        public (string Message, bool AttachedException) Take() => _warnings.TryDequeue(out var warning)
            ? warning : throw new CheckException("Expected a redacted connection failure diagnostic.");
    }
}
