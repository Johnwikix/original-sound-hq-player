using SQLite;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Utils;
using Windows.Storage;

internal static partial class M3u8Regression
{
    private static async Task CheckExplicitCueRangesAsync(string root, bool alreadyIndexed)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, alreadyIndexed ? "duration-indexed" : "duration-fresh")).FullName;
        string wave = Path.Combine(directory, "disc.wav");
        string cue = Path.Combine(directory, "Disc.cue");
        string playlist = Path.Combine(directory, "bounds.m3u8");
        CueFolderChecks.WriteWave(wave, 144_000);
        CueFolderChecks.WriteSheet(cue, "disc.wav", "First", "Second", "00:02:25");
        ToolUtils.ScanCueSources = true;
        var service = await OpenDirectCueFixtureAsync(Path.Combine(directory, "library.db"));
        var db = service.Connection;
        try
        {
            if (alreadyIndexed) await service.CheckFolderBeforeAdd(new StorageFolder(directory));
            int indexed = (await service.GetMusicByPhysicalPathAsync(wave)).SingleOrDefault(track => track.CueTrackNo == 1)?.Id ?? 0;
            const string first = "#OSP-CUE:1|Disc.cue";
            const string second = "#OSP-CUE:2|Disc.cue";
            const string invalidStop = "#EXTVLCOPT:stop-time=1";
            const string exactBoundary = "2.333333333";
            WritePlaylist(playlist,
                first, "#EXTINF:1,Old first range", invalidStop, wave,
                first, "#EXTVLCOPT:stop-time=" + exactBoundary, wave,
                first, invalidStop, wave,
                first, wave,
                second, "#EXTVLCOPT:start-time=" + exactBoundary, wave,
                second, "#EXTVLCOPT:start-time=2.4", wave);
            var result = (await service.ImportM3u8FilesAsync([playlist], UnexpectedConfirmation)).Single();
            int playlistId = (await ReadSourceAsync(db, playlist)).Version.PlaylistId;
            var imported = await MembersAsync(db, playlistId);
            Check(result is { Status: M3u8ImportStatus.Imported, EntryCount: 6, UnavailableCount: 3 } &&
                imported[0].MusicId == 0 && imported[2].MusicId == 0 && imported[5].MusicId == 0 &&
                imported[1].RequestedMusicId > 0 && imported[1].RequestedMusicId == imported[3].RequestedMusicId &&
                imported[4].RequestedMusicId > 0 && imported[4].RequestedMusicId != imported[1].RequestedMusicId &&
                (!alreadyIndexed || imported[1].RequestedMusicId == indexed),
                $"explicit optional range checks are per occurrence, with 9-decimal samples and legacy markers (indexed={alreadyIndexed})");
            var version = await db.GetAsync<Music>(imported[1].MusicId);
            Check(version.EndSample == 112_000 && version.SampleRate == 48_000,
                "the matching marker pins the exact physical sample range");

            string export = Path.Combine(directory, "unavailable-export.m3u8");
            await WriteExportAsync(db, playlistId, export);
            var exported = MusicPlaylistFile.Parse(File.ReadAllText(export), export);
            Check(exported[0] == MusicPlaylistFile.Entry.From(imported[0]) &&
                exported[2] == MusicPlaylistFile.Entry.From(imported[2]) && exported[5] == MusicPlaylistFile.Entry.From(imported[5]),
                "unavailable ranges retain their original paths, titles and playback instructions on export");

            if (!alreadyIndexed) return;
            CueFolderChecks.WriteSheet(cue, "disc.wav", "First", "Second", "00:01:00");
            await service.ScanChangedFolderAsync(directory);
            var reimported = (await service.ImportM3u8FilesAsync([playlist], UnexpectedConfirmation)).Single();
            var healed = await MembersAsync(db, playlistId);
            var changedRange = await db.GetAsync<Music>(imported[1].MusicId);
            Check(reimported is { Status: M3u8ImportStatus.Updated, UnavailableCount: 3 } &&
                healed.Select(row => row.Id).SequenceEqual(imported.Select(row => row.Id)) &&
                healed[0].RequestedMusicId == indexed && healed[2].RequestedMusicId == indexed &&
                healed[1].RequestedMusicId == indexed && PlaylistSummaryProjection.IsImportedTrackMissing(changedRange, healed[1]) &&
                !PlaylistSummaryProjection.IsImportedTrackMissing(changedRange, healed[0]),
                "after a real rescan the matching old ranges heal in place, other fixed occurrences remain unplayable");
        }
        finally { await db.CloseAsync(); }
    }

    private static async Task CheckRemoteCacheAsync(string root)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "remote-cache")).FullName;
        var service = await OpenDirectCueFixtureAsync(Path.Combine(directory, "library.db"));
        var db = service.Connection;
        try
        {
            await db.CreateTableAsync<WebDavSource>();
            await db.CreateTableAsync<RemoteTrack>();
            var source = new WebDavSource { BaseUri = "http://localhost.invalid/", Name = "Fixture" };
            await db.InsertAsync(source);
            var cache = service.PlaylistAudioCache;
            cache.Configure(true, directory, 1_000_000);
            byte[] audio = [9, 2, 6, 4];
            var (offline, cachedTrack) = await AddRemoteAsync("/Album/Track.flac");
            var (uncached, uncachedTrack) = await AddRemoteAsync("/Album/track.flac");
            await FillAsync(cachedTrack);
            var wrongRevision = new RemoteTrack
            {
                SourceId = uncachedTrack.SourceId, Href = uncachedTrack.Href, Length = uncachedTrack.Length, ETag = "old"
            };
            await FillAsync(wrongRevision);

            string path = Path.Combine(directory, "remote.m3u8");
            WritePlaylist(path, offline.Path, uncached.Path, offline.Path);
            var original = (await service.ImportM3u8FilesAsync([path], UnexpectedConfirmation)).Single();
            int playlistId = (await ReadSourceAsync(db, path)).Version.PlaylistId;
            var members = await MembersAsync(db, playlistId);
            Check(original is { Status: M3u8ImportStatus.Imported, EntryCount: 3, UnavailableCount: 1 } &&
                members.Select(row => row.RequestedMusicId).SequenceEqual([offline.Id, null, offline.Id]) &&
                offline.IsRemoteCached && !uncached.IsRemoteCached &&
                !PlaylistSummaryProjection.IsImportedTrackMissing(offline, members[0]),
                "complete version-specific cache pins an offline remote track; a different path case and stale cache do not play");
            await using (var lease = cache.AcquireCompleteRead(RemoteTrackResource.Identity(cachedTrack), RemoteTrackResource.Entry(cachedTrack))!)
            {
                byte[] played = new byte[audio.Length];
                Check(await lease.ReadAsync(played, 0, default) == played.Length && played.SequenceEqual(audio),
                    "the pinned offline resource can read the full exact cache through the production lease");
            }

            await FillAsync(uncachedTrack);
            var restored = (await service.ImportM3u8FilesAsync([path], UnexpectedConfirmation)).Single();
            var healed = await MembersAsync(db, playlistId);
            Check(restored is { Status: M3u8ImportStatus.Updated, UnavailableCount: 0 } &&
                healed.Select(row => row.Id).SequenceEqual(members.Select(row => row.Id)) &&
                healed.Select(row => row.RequestedMusicId).SequenceEqual([offline.Id, uncached.Id, offline.Id]),
                "same-byte reimport repairs the previously uncached relation without touching the pinned occurrences");
            Check((await service.ImportM3u8FilesAsync([path], UnexpectedConfirmation)).Single()
                is { Status: M3u8ImportStatus.Unchanged, UnavailableCount: 0 }, "cached fixed rows do not repeatedly heal");

            string commitRace = Path.Combine(directory, "clear-before-commit.m3u8");
            WritePlaylist(commitRace, offline.Path, offline.Path);
            var connection = db.GetConnection();
            int sourceReads = 0;
            connection.Tracer = sql =>
            {
                // First read is the preview. The repeated source read begins the write transaction.
                if (!sql.Contains("FROM M3u8ImportSource i", StringComparison.Ordinal) || ++sourceReads != 2) return;
                cache.Clear();
            };
            connection.Trace = true;
            M3u8ImportResult raced;
            try { raced = (await service.ImportM3u8FilesAsync([commitRace], UnexpectedConfirmation)).Single(); }
            finally { connection.Trace = false; connection.Tracer = null; }
            int racedId = (await ReadSourceAsync(db, commitRace)).Version.PlaylistId;
            Check(sourceReads == 2 && raced is { UnavailableCount: 2 } && !offline.IsRemoteCached &&
                (await MembersAsync(db, racedId)).All(row => row.RequestedMusicId is null),
                "clearing the actual cache after the preparation probe prevents a new binding for duplicate offline items");

            await FillAsync(cachedTrack);
            string publishRace = Path.Combine(directory, "move-cache-before-publication.m3u8");
            WritePlaylist(publishRace, offline.Path);
            bool changedBeforePublication = false;
            App.MainWindow.DispatcherQueue.BeforeNextEnqueue = () =>
            {
                changedBeforePublication = true;
                cache.Configure(true, Path.Combine(directory, "new-location"), 1_000_000);
                // The cache refresh is allowed to publish already-current state before the import callback.
                offline.IsRemoteCached = false;
            };
            try { await service.ImportM3u8FilesAsync([publishRace], UnexpectedConfirmation); }
            finally { App.MainWindow.DispatcherQueue.BeforeNextEnqueue = null; }
            int publishedId = (await ReadSourceAsync(db, publishRace)).Version.PlaylistId;
            Check(changedBeforePublication && !offline.IsRemoteCached &&
                (await MembersAsync(db, publishedId)).Single().RequestedMusicId == offline.Id,
                "a directory change after a legitimate commit keeps the pin and cannot publish obsolete cache availability");

            cache.Clear();
            Check((await service.ImportM3u8FilesAsync([path], UnexpectedConfirmation)).Single()
                is { Status: M3u8ImportStatus.Unchanged, UnavailableCount: 3 } &&
                PlaylistSummaryProjection.IsImportedTrackMissing(offline, healed[0]) &&
                (await MembersAsync(db, playlistId)).Select(row => row.RequestedMusicId)
                    .SequenceEqual([offline.Id, uncached.Id, offline.Id]),
                "cache eviction makes rows unavailable while their exact version pins survive");

            async Task<(Music Music, RemoteTrack Track)> AddRemoteAsync(string href)
            {
                var music = new Music { Path = $"webdav://{source.Id}{href}", SongId = 1, SourceId = source.Id, IsMissing = true };
                await db.InsertAsync(music);
                var track = new RemoteTrack { MusicId = music.Id, SourceId = source.Id, Href = href, Length = audio.Length, ETag = "current", Missing = true };
                await db.InsertAsync(track);
                service.PlaylistPublication.SongsSource.Add(music);
                return (music, track);
            }

            async Task FillAsync(RemoteTrack track)
            {
                await using var lease = cache.Acquire(RemoteTrackResource.Identity(track), RemoteTrackResource.Entry(track))!;
                Check(lease.TryWrite(0, audio), "write a real complete remote cache file");
            }
        }
        finally { await db.CloseAsync(); }
    }
}
