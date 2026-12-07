using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

internal static partial class FavoriteM3u8Regression
{
    private const string FixtureArtist = "Fixture artist";
    private const string ApiKey = "fixture-lastfm-key";
    private const string AccountName = "fixture-listener";

    internal static async Task RunAsync(string outputDirectory)
    {
        string parent = Path.GetFullPath(outputDirectory);
        var root = Directory.CreateDirectory(Path.Combine(parent, "favorite-m3u8-regression-" + Guid.NewGuid().ToString("N")));
        try
        {
            await CheckLocatorMigrationAsync(NewDirectory(root.FullName, "v18"));
            await CheckMatchingAsync(NewDirectory(root.FullName, "matching"));
            await CheckTransferAsync(NewDirectory(root.FullName, "transfer"));
            await CheckExportRepresentativesAsync(NewDirectory(root.FullName, "representatives"));
            await CheckDavIdentityAsync(NewDirectory(root.FullName, "dav"));
            await CheckAtomicApplyAsync(NewDirectory(root.FullName, "transaction"));
            await CheckLargeBatchAsync(NewDirectory(root.FullName, "large"));
        }
        finally
        {
            SQLiteAsyncConnection.ResetPool();
            if (!string.Equals(Path.TrimEndingDirectorySeparator(root.Parent!.FullName),
                    Path.TrimEndingDirectorySeparator(parent), StringComparison.OrdinalIgnoreCase) ||
                !root.Name.StartsWith("favorite-m3u8-regression-", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected fixture directory");
            for (int attempt = 0; ; attempt++)
            {
                try { root.Delete(recursive: true); break; }
                catch (IOException) when (attempt < 5) { await Task.Delay(100); }
                catch (UnauthorizedAccessException) when (attempt < 5) { await Task.Delay(100); }
            }
        }
    }

    private static async Task CheckMatchingAsync(string root)
    {
        var db = await OpenAsync(NewDirectory(root, "library"));
        try
        {
            string media = NewDirectory(root, "media");
            string source = NewDirectory(media, "disc");
            string image = WriteWave(Path.Combine(source, "image.wav"));
            string cue = WriteCue(media, Path.Combine("disc", "image.wav"));
            var ordinary = await AddSongAsync(db, image, "Retained whole");
            var one = await AddCueAsync(db, cue, image, 1, "Track one");
            var two = await AddCueAsync(db, cue, image, 2, "Track two");
            var alternate = await AddVersionAsync(db, one.SongId,
                WriteWave(Path.Combine(media, "alternate.wav")), "Alternate same song");
            string missing = Path.Combine(media, "offline.wav");
            await AddSongAsync(db, missing, "Offline", isMissing: true);
            const string unc = @"\\localhost\osp-favorites-fixture\album\offline.wav";
            await AddSongAsync(db, unc, "Offline UNC", isMissing: true);
            var existing = await AddSongAsync(db, WriteWave(Path.Combine(media, "existing.wav")), "Existing", favoriteOrder: 7);
            string ambiguous = WriteWave(Path.Combine(media, "ambiguous.wav"));
            await AddSongAsync(db, ambiguous, "Ambiguous one");
            await AddSongAsync(db, ambiguous, "Ambiguous two");
            string unindexed = WriteWave(Path.Combine(media, "unindexed.wav"));

            string bare = WriteM3u8(media, "direct", ["Album.cue"]);
            var direct = await PreviewAsync(db, bare);
            ExpectStatuses(direct, [FavoriteM3u8ItemStatus.New, FavoriteM3u8ItemStatus.New],
                "relative bare CUE matches only indexed tracks, independent of the coexisting whole file");
            File.Delete(cue);
            ExpectStatuses(await PreviewAsync(db, bare), [FavoriteM3u8ItemStatus.New, FavoriteM3u8ItemStatus.New],
                "an offline CUE sheet still identifies the tracks already recorded in the library");

            string tagged = WriteM3u8(media, "mixed",
            [
                Path.Combine("disc", "image.wav"),
                @"#OSP-CUE:2|..\Album.cue", image,
                alternate.Path,
                "#OSP-CUE:1|" + cue, image,
                existing.Path,
                missing, unc, ambiguous,
                Path.Combine(NewDirectory(media, "decoy"), "image.wav"),
                unindexed,
                "remote://1/track/opaque",
                "#OSP-CUE:2|" + cue, "#EXTVLCOPT:start-time=1.25", image,
            ]);
            var mixed = await PreviewAsync(db, tagged);
            ExpectStatuses(mixed,
            [
                FavoriteM3u8ItemStatus.New, FavoriteM3u8ItemStatus.New, FavoriteM3u8ItemStatus.New,
                FavoriteM3u8ItemStatus.Duplicate, FavoriteM3u8ItemStatus.AlreadyFavorite,
                FavoriteM3u8ItemStatus.New, FavoriteM3u8ItemStatus.New, FavoriteM3u8ItemStatus.Ambiguous,
                FavoriteM3u8ItemStatus.Unmatched, FavoriteM3u8ItemStatus.Unmatched,
                FavoriteM3u8ItemStatus.UnverifiedRemote, FavoriteM3u8ItemStatus.Unmatched
            ], "absolute, relative, UNC, CUE and whole files have exact locators; duplicates and ambiguity are distinct");
            Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Music WHERE Path=?", unindexed) == 0 &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayList") == 0,
                "preview does not import unindexed audio or create ordinary playlists");
            Check(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Song WHERE IsFavorite=1") == 1 &&
                ordinary.SongId != one.SongId && one.SongId != two.SongId, "preview does not mutate favorites or their grouping");
        }
        finally { await db.CloseAsync(); }
    }

    private static async Task CheckTransferAsync(string root)
    {
        var sourceDb = await OpenAsync(NewDirectory(root, "source-db"));
        var targetDb = await OpenAsync(NewDirectory(root, "target-db"));
        try
        {
            string original = NewDirectory(root, "Original");
            string mapped = NewDirectory(root, "Mapped");
            string mixedPrefixDecoy = NewDirectory(root, "Original Mix");
            string music1 = WriteWave(Path.Combine(original, "song.wav"));
            var preferred = await AddSongAsync(sourceDb, music1, "Preferred exact version", favoriteOrder: 120);
            await AddVersionAsync(sourceDb, preferred.SongId, WriteWave(Path.Combine(original, "better-score.wav")),
                "Same group other version", sampleRate: 192_000);
            await sourceDb.ExecuteAsync("UPDATE Song SET PreferredMusicId=? WHERE Id=?", preferred.Id, preferred.SongId);
            string nested = NewDirectory(original, "nested");
            var oldCue = WriteCue(original, Path.Combine("nested", "image.wav"));
            await AddCueAsync(sourceDb, oldCue, WriteWave(Path.Combine(nested, "image.wav")), 2, "Nested CUE", favoriteOrder: 110);
            string missing = Path.Combine(original, "offline.wav");
            await AddSongAsync(sourceDb, missing, "Offline but located", favoriteOrder: 100, isMissing: true);
            var prefixDecoy = await AddSongAsync(sourceDb, WriteWave(Path.Combine(mixedPrefixDecoy, "untouched.wav")),
                "Path component boundary", favoriteOrder: 95);
            var oldRemote = await AddRemoteAsync(sourceDb, "https://fixture-host.invalid/favorite-root/",
                "private-user", @"shared-href-secret/id?auth=locator-token", favoriteOrder: 90);
            await AddRemoteAsync(sourceDb, "https://fixture-host.invalid/favorite-root?private=server-token",
                "private-user", @"other-href-secret/image?auth=locator-token", favoriteOrder: 85);
            await sourceDb.InsertAsync(new SongRecord { Title = "No locator", FavoriteOrder = 80, IsFavorite = true });
            await AddSongAsync(sourceDb, WriteWave(Path.Combine(original, "not-favorite.wav")), "Not a favorite");

            string playlist = Path.Combine(root, "export.m3u8");
            var export = await FavoriteM3u8Transfer.PreviewExportAsync(sourceDb, CancellationToken.None);
            var result = await FavoriteM3u8Transfer.WriteAsync(playlist, export, CancellationToken.None);
            string content = await File.ReadAllTextAsync(playlist);
            var entries = MusicPlaylistFile.Parse(content, playlist);
            Check(result is { Written: 5, Skipped: 2 } && entries.Count == 5 &&
                entries[0].Path == music1 && entries[1].TryGetCue(out int track, out string cuePath) && track == 2 && cuePath == oldCue &&
                entries[2].Path == missing && entries[3].Path == prefixDecoy.Path && entries[4].Path.StartsWith("osp-remote://", StringComparison.Ordinal),
                "full-library export preserves favorite order and one chosen version per song, including a located offline file");
            Check(!content.Contains("private-user", StringComparison.Ordinal) &&
                !content.Contains("fixture-host.invalid", StringComparison.Ordinal) &&
                !content.Contains("server-token", StringComparison.Ordinal) &&
                !content.Contains("locator-token", StringComparison.Ordinal) &&
                !content.Contains("shared-href-secret", StringComparison.Ordinal) &&
                !content.Contains(oldRemote.Path, StringComparison.Ordinal),
                "remote export contains neither internal numeric path nor endpoint, username, Href, or secret markers");

            var originalPreview = await PreviewAsync(sourceDb, playlist);
            ExpectStatuses(originalPreview, Enumerable.Repeat(FavoriteM3u8ItemStatus.AlreadyFavorite, 5),
                "original export imports in place without adding or changing favorites");

            var noMapping = await PreviewAsync(targetDb, playlist);
            ExpectStatuses(noMapping, [FavoriteM3u8ItemStatus.Unmatched, FavoriteM3u8ItemStatus.Unmatched,
                FavoriteM3u8ItemStatus.Unmatched, FavoriteM3u8ItemStatus.Unmatched, FavoriteM3u8ItemStatus.UnverifiedRemote],
                "a separate library uses no filename fallback for moved locators");

            var newPreferred = await AddSongAsync(targetDb, WriteWave(Path.Combine(mapped, "song.wav")), "Moved preferred");
            string newImage = WriteWave(Path.Combine(NewDirectory(mapped, "nested"), "image.wav"));
            var newCue = await AddCueAsync(targetDb, WriteCue(mapped, Path.Combine("nested", "image.wav")),
                newImage, 2, "Moved exact CUE");
            var newMissing = await AddSongAsync(targetDb, Path.Combine(mapped, "offline.wav"), "Still offline", isMissing: true);
            var newPrefixDecoy = await AddSongAsync(targetDb, prefixDecoy.Path, "Prefix sibling remains in its original directory");
            var badRemote = await AddRemoteAsync(targetDb, "https://different-server.invalid/favorite-root",
                "private-user", @"shared-href-secret/id?auth=locator-token");
            Check(badRemote.SourceId == oldRemote.SourceId && badRemote.Path == oldRemote.Path,
                "the remote collision fixture shares the original numeric SourceId and resource path");
            FavoriteM3u8PathMapping[] mappings = [new(original, mapped)];
            var mappedPreview = await PreviewAsync(targetDb, playlist, mappings);
            ExpectStatuses(mappedPreview, [FavoriteM3u8ItemStatus.New, FavoriteM3u8ItemStatus.New,
                FavoriteM3u8ItemStatus.New, FavoriteM3u8ItemStatus.New, FavoriteM3u8ItemStatus.UnverifiedRemote],
                "explicit folder-prefix mapping moves both CUE and audio, observes path component boundaries, and refuses a colliding remote ID");

            await AddRemoteAsync(targetDb, "https://fixture-host.invalid/favorite-root",
                "different-account", @"shared-href-secret/id?auth=locator-token");
            var wrongAccount = await PreviewAsync(targetDb, playlist, mappings);
            Check(wrongAccount.UnverifiedRemoteCount == 1,
                "the same endpoint and Href on a different verified account do not match");
            var goodRemote = await AddRemoteAsync(targetDb, "https://fixture-host.invalid/favorite-root",
                "private-user", @"shared-href-secret/id?auth=locator-token");
            Check(goodRemote.SourceId != oldRemote.SourceId, "the target account uses a different local SourceId");
            var verified = await PreviewAsync(targetDb, playlist, mappings);
            ExpectStatuses(verified, Enumerable.Repeat(FavoriteM3u8ItemStatus.New, 5), "an equivalent remote source matches by exported locator");
            var preExisting = await AddSongAsync(targetDb, WriteWave(Path.Combine(root, "previous.wav")), "Unrelated favorite", favoriteOrder: 14);
            await ApplyAsync(targetDb, verified);
            var imported = await targetDb.QueryScalarsAsync<int>("SELECT Id FROM Song WHERE IsFavorite=1 ORDER BY FavoriteOrder DESC,Id");
            Check(imported.SequenceEqual([newPreferred.SongId, newCue.SongId, newMissing.SongId,
                newPrefixDecoy.SongId, goodRemote.SongId, preExisting.SongId]),
                "migration between independent databases preserves import order and leaves the previous favorite in place");
            Check(await targetDb.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Song WHERE PreferredMusicId IS NOT NULL") == 0 &&
                await targetDb.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayList") == 0,
                "favorite transfer never writes a preferred version or creates an intermediate playlist");
            var repeated = await PreviewAsync(targetDb, playlist, mappings);
            ExpectStatuses(repeated, Enumerable.Repeat(FavoriteM3u8ItemStatus.AlreadyFavorite, 5), "repeated import has no new work");
            await ApplyAsync(targetDb, repeated);
            Check(imported.SequenceEqual(await targetDb.QueryScalarsAsync<int>(
                "SELECT Id FROM Song WHERE IsFavorite=1 ORDER BY FavoriteOrder DESC,Id")), "a repeated import keeps exact favorite order");

            string reverseFile = Path.Combine(root, "target-export.m3u8");
            var reverseExport = await FavoriteM3u8Transfer.PreviewExportAsync(targetDb, CancellationToken.None);
            await FavoriteM3u8Transfer.WriteAsync(reverseFile, reverseExport, CancellationToken.None);
            var reversed = await PreviewAsync(sourceDb, reverseFile, [new(mapped, original)]);
            ExpectStatuses(reversed, Enumerable.Repeat(FavoriteM3u8ItemStatus.AlreadyFavorite, 5).Append(FavoriteM3u8ItemStatus.Unmatched),
                "exporting the target and reversing the mapping resolves the migrated favorites in the original library without guessing its unmatched addition");
        }
        finally
        {
            await targetDb.CloseAsync();
            await sourceDb.CloseAsync();
        }
    }

    private static async Task CheckExportRepresentativesAsync(string root)
    {
        var db = await OpenAsync(NewDirectory(root, "library"));
        try
        {
            string audio = WriteWave(Path.Combine(root, "image.wav"));
            string cue = WriteCue(root, "image.wav");
            var hidden = await AddSongAsync(db, audio, "Hidden CUE container", favoriteOrder: 10);
            await db.ExecuteAsync("UPDATE Music SET IsCueContainer=1 WHERE Id=?", hidden.Id);
            var compatible = await AddVersionAsync(db, hidden.SongId, Path.Combine(root, "compatible.wav"),
                "Active located offline alternative", favoriteOrder: 10, isMissing: true);
            await db.ExecuteAsync("UPDATE Song SET PreferredMusicId=? WHERE Id=?", hidden.Id, hidden.SongId);

            var retired = await AddCueAsync(db, cue, audio, 2, "Retired CUE mapping", favoriteOrder: 9);
            await db.ExecuteAsync("UPDATE Music SET CueMappingActive=0 WHERE Id=?", retired.Id);
            var replacement = await AddVersionAsync(db, retired.SongId, WriteWave(Path.Combine(root, "replacement.wav")), "Active replacement",
                favoriteOrder: 9);
            await db.ExecuteAsync("UPDATE Song SET PreferredMusicId=? WHERE Id=?", retired.Id, retired.SongId);

            string output = Path.Combine(root, "representatives.m3u8");
            var export = await FavoriteM3u8Transfer.PreviewExportAsync(db, CancellationToken.None);
            var result = await FavoriteM3u8Transfer.WriteAsync(output, export, CancellationToken.None);
            var entries = MusicPlaylistFile.Parse(await File.ReadAllTextAsync(output), output);
            Check(result.Written == 2 && entries.Select(item => item.Path).SequenceEqual([compatible.Path, replacement.Path]),
                "an active located alternative supersedes a preferred container or retired CUE mapping");
            ExpectStatuses(await PreviewAsync(db, output), Enumerable.Repeat(FavoriteM3u8ItemStatus.AlreadyFavorite, 2),
                "both exported active alternatives can match the original favorites again");
        }
        finally { await db.CloseAsync(); }
    }

    private static async Task CheckDavIdentityAsync(string root)
    {
        var db = await OpenAsync(NewDirectory(root, "library"));
        try
        {
            var source = new WebDavSource
            {
                Kind = RemoteSourceKind.WebDav, BaseUri = "https://fixture-dav.invalid/dav/", UserName = "dav-account"
            };
            await db.InsertAsync(source);
            string path = $"webdav://{source.Id}/album/same.wav";
            var music = await AddSongAsync(db, path, "Stored WebDAV file", favoriteOrder: 1);
            music.SourceId = source.Id;
            await db.UpdateAsync(music);
            await db.InsertAsync(new RemoteTrack
            {
                MusicId = music.Id, SourceId = source.Id, Href = "/album/same.wav", ResourcePath = path, SeenRun = "legacy-run"
            });
            var export = await FavoriteM3u8Transfer.PreviewExportAsync(db, CancellationToken.None);
            string playlist = Path.Combine(root, "webdav.m3u8");
            await FavoriteM3u8Transfer.WriteAsync(playlist, export, CancellationToken.None);
            Check(export.Writable == 1, "untouched legacy WebDAV locator exports with its original configuration");
            ExpectStatuses(await PreviewAsync(db, playlist), [FavoriteM3u8ItemStatus.AlreadyFavorite],
                "untouched legacy WebDAV rows still resolve their hashed reference");

            source.ConfigurationRevision = 1;
            await db.UpdateAsync(source);
            await CheckStaleCatalogAsync("edited source before the first verified rescan");

            string wrongMark = "run/" + WebDavSource.GetDavCatalogNamespace(source.BaseUri, "former-dav-account");
            await db.ExecuteAsync("UPDATE RemoteTrack SET SeenRun=? WHERE MusicId=?", wrongMark, music.Id);
            await CheckStaleCatalogAsync("catalog scanned under a different WebDAV account");

            string mark = "run/" + WebDavSource.GetDavCatalogNamespace(source.BaseUri, source.UserName);
            await db.ExecuteAsync("UPDATE RemoteTrack SET SeenRun=? WHERE MusicId=?", mark, music.Id);
            export = await FavoriteM3u8Transfer.PreviewExportAsync(db, CancellationToken.None);
            Check(export.Writable == 1 && export.SkippedItems.Count == 0,
                "a catalog marked by a fresh scan under the current WebDAV configuration exports");
            ExpectStatuses(await PreviewAsync(db, playlist), [FavoriteM3u8ItemStatus.AlreadyFavorite],
                "a current WebDAV catalog mark restores the exact match without changing its stable locator");

            source.UserName = "new-dav-account";
            source.ConfigurationRevision = 2;
            await db.UpdateAsync(source);
            await CheckStaleCatalogAsync("cached WebDAV rows after changing the login without a rescan");

            async Task CheckStaleCatalogAsync(string scenario)
            {
                var current = await FavoriteM3u8Transfer.PreviewExportAsync(db, CancellationToken.None);
                Check(current.Writable == 0 && current.SkippedItems.Count == 1, $"unverified WebDAV catalog is omitted by export ({scenario})");
                ExpectStatuses(await PreviewAsync(db, playlist), [FavoriteM3u8ItemStatus.UnverifiedRemote],
                    $"unverified WebDAV catalog cannot adopt its old locator ({scenario})");
            }
        }
        finally { await db.CloseAsync(); }
    }

    private static Task<FavoriteM3u8ImportPreview> PreviewAsync(SQLiteAsyncConnection db, string path,
        IReadOnlyList<FavoriteM3u8PathMapping>? maps = null) => FavoriteM3u8Transfer.PreviewAsync(db, path, maps, CancellationToken.None);

    private static void ExpectStatuses(FavoriteM3u8ImportPreview preview, IEnumerable<FavoriteM3u8ItemStatus> expected, string name)
    {
        var actual = preview.Items.Select(item => item.Status).ToArray();
        Check(actual.SequenceEqual(expected), name + $" [{string.Join(", ", actual)}]");
    }

    private static string NewDirectory(string parent, string name) => Directory.CreateDirectory(Path.Combine(parent, name)).FullName;

    private static async Task<SQLiteAsyncConnection> OpenAsync(string path) =>
        await LibraryDatabaseMigration.OpenAsync(path, path, async (db, upgrading) =>
        {
            await db.CreateTableAsync<SongRecord>();
            await db.CreateTableAsync<Music>();
            await db.CreateTableAsync<WebDavSource>();
            await db.CreateTableAsync<RemoteTrack>();
            await db.CreateTableAsync<PlayList>();
            await db.CreateTableAsync<PlayListMusic>();
            await RemoteSyncStore.InitializeAsync(db, upgrading);
            await FavoriteLocatorSchema.InitializeAsync(db);
        }, _ => throw new InvalidOperationException("A new fixture must not contain a previous database."));

    private static async Task<Music> AddSongAsync(SQLiteAsyncConnection db, string path, string title, int favoriteOrder = 0,
        bool isMissing = false)
    {
        SongRecord song = new() { Title = title, Artist = FixtureArtist, IsFavorite = favoriteOrder > 0, FavoriteOrder = favoriteOrder };
        await db.InsertAsync(song);
        return await AddVersionAsync(db, song.Id, path, title, favoriteOrder, isMissing);
    }

    private static async Task<Music> AddVersionAsync(SQLiteAsyncConnection db, int songId, string path, string title,
        int favoriteOrder = 0, bool isMissing = false, int sampleRate = 48_000)
    {
        var music = new Music
        {
            SongId = songId, Path = path, Title = title, Author = FixtureArtist, Order = favoriteOrder,
            IsFavorite = favoriteOrder > 0, IsMissing = isMissing, SampleRate = sampleRate, BitDepth = 16,
            EncodingKind = 1, Duration = TimeSpan.FromSeconds(3), Extension = Path.GetExtension(path)
        };
        await db.InsertAsync(music);
        return music;
    }

    private static async Task<Music> AddCueAsync(SQLiteAsyncConnection db, string cue, string audio, int track, string title,
        int favoriteOrder = 0)
    {
        var music = await AddSongAsync(db, audio, title, favoriteOrder);
        music.CuePath = cue;
        music.CueTrackNo = track;
        music.CueMappingActive = true;
        music.StartSample = 48_000 * (track - 1);
        music.EndSample = 48_000 * track;
        await db.UpdateAsync(music);
        return music;
    }

    private static async Task<Music> AddRemoteAsync(SQLiteAsyncConnection db, string address, string user, string href,
        int favoriteOrder = 0)
    {
        var source = new WebDavSource { Kind = RemoteSourceKind.Navidrome, BaseUri = address, UserName = user };
        await db.InsertAsync(source);
        await db.RunInTransactionAsync(tx =>
        {
            RemoteSyncStore.RegisterNewSource(tx, source);
            tx.Execute("UPDATE RemoteSyncSource SET AccountKey=? WHERE SourceId=?", "verified-account:" + user, source.Id);
        });
        string path = $"remote://{source.Id}/track/{Uri.EscapeDataString(href)}";
        var music = await AddSongAsync(db, path, "Authorized catalog track", favoriteOrder);
        music.SourceId = source.Id;
        await db.UpdateAsync(music);
        await db.InsertAsync(new RemoteTrack { SourceId = source.Id, MusicId = music.Id, ResourcePath = path, Href = href });
        return music;
    }

    private static string WriteWave(string path)
    {
        const int sampleRate = 48_000;
        const int bytes = sampleRate * 2 * 3;
        using var wave = new BinaryWriter(File.Create(path));
        wave.Write("RIFF"u8);
        wave.Write(36 + bytes);
        wave.Write("WAVEfmt "u8);
        wave.Write(16);
        wave.Write((short)1);
        wave.Write((short)1);
        wave.Write(sampleRate);
        wave.Write(sampleRate * 2);
        wave.Write((short)2);
        wave.Write((short)16);
        wave.Write("data"u8);
        wave.Write(bytes);
        wave.Write(new byte[bytes]);
        return path;
    }

    private static string WriteCue(string directory, string source)
    {
        string path = Path.Combine(directory, "Album.cue");
        File.WriteAllText(path, $"""
            FILE "{source}" WAVE
              TRACK 01 AUDIO
                TITLE "First"
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "Second"
                INDEX 01 00:01:00
              TRACK 03 AUDIO
                TITLE "Not in the library"
                INDEX 01 00:02:00
            """);
        return path;
    }

    private static string WriteM3u8(string directory, string name, IEnumerable<string> lines)
    {
        string path = Path.Combine(directory, name + ".m3u8");
        File.WriteAllLines(path, new[] { "#EXTM3U" }.Concat(lines));
        return path;
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + name);
        Console.WriteLine("PASS: " + name);
    }
}
