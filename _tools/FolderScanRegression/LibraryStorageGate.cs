using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Model.Stats;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

internal static class LibraryStorageGate
{
    private const int TrackCount = 512;

    internal static async Task RunAsync(string root)
    {
        var database = new MusicDatabaseService(Path.Combine(root, "library-storage.db"));
        var db = database.Connection;
        using var services = new ServiceCollection().AddSingleton(database).AddSingleton<NotificationService>().BuildServiceProvider();
        App.Services = services;
        object library;
        try
        {
            await database.InitializeAsync();
            Check(await db.ExecuteScalarAsync<string>("PRAGMA main.journal_mode=WAL") == "wal", "fixture uses WAL");
            await db.CreateTableAsync<PlayList>();
            await db.CreateTableAsync<PlayListMusic>();
            await db.CreateTableAsync<PlaybackHistory>();
            database.Versions = new(db);
            await database.Versions.InitializeAsync();
            await database.Lyrics.InitializeAsync();

            string folder = Directory.CreateDirectory(Path.Combine(root, "Music")).FullName;
            for (int i = 0; i < TrackCount; i++)
                File.WriteAllText(Path.Combine(folder, $"fixture-{i:D4}.mp3"), "fixture");
            await db.InsertAsync(new Folder { Path = folder, Name = "Fixture" });
            var initialScan = await MeasureAsync(async () => Check(await InitialFileScan.InitialScan(), "initial scan makes changes"));
            var snapshot = await LibraryChanges.ReadSnapshotAsync(db, includePlaylists: true);
            Check(snapshot.Music.Count == TrackCount, "first scan indexed all files");
            int[] trackIds = snapshot.Music.Select(track => track.Id).Order().ToArray();

            var parser = new WinUIMusicPlayer.Services.Lyrics.LyricsParser();
            var edits = snapshot.Music.Take(2).ToArray();
            for (int i = 0; i < edits.Length; i++)
            {
                var track = edits[i];
                var priorLyrics = await database.Lyrics.GetAsync(track.Id);
                track.Title = "Two versions";
                track.Author = "Fixture artist";
                track.Album = "Fixture album";
                var lyrics = parser.Import($"[00:0{i + 1}.00]Original {i}", $"[00:0{i + 1}.00]Translation {i}");
                await database.SaveDetailsAsync(track, lyrics, priorLyrics.Revision, default, expectedOwnerId: priorLyrics.OwnerId);
            }
            var primary = edits[0];
            int songId = (await db.GetAsync<Music>(primary.Id)).SongId;
            Check((await db.GetAsync<Music>(edits[1].Id)).SongId == songId, "fixture has both versions in one song");
            var playlist = new PlayList { Name = "Fixture playlist" };
            await db.InsertAsync(playlist);
            await db.InsertAsync(new PlayListMusic { PlayListId = playlist.Id, MusicId = primary.Id, SongId = songId, RequestedMusicId = primary.Id });
            await db.InsertAsync(new PlaybackHistory { MusicId = primary.Id, SongIdAtPlay = songId, Title = primary.Title });

            var queued = snapshot.Music[2];
            var queuedLyrics = await database.Lyrics.GetAsync(queued.Id);
            queued.Title = "Pending title";
            byte[] cover = Enumerable.Range(0, 1024).Select(n => (byte)(n % 256)).ToArray();
            await database.QueueMetadataWriteAsync(queued, cover, queuedLyrics.Document, queuedLyrics.Revision,
                lyricsChanged: false, expectedOwnerId: queuedLyrics.OwnerId);
            Dictionary<string, string> payloads = new()
            {
                ["MusicLyrics"] = "Lyrics Krc TranslatedLyrics TKrc",
                ["MusicLyricsV2"] = "Lyrics TranslatedLyrics PronunciationLyrics",
                ["AutomaticLyrics"] = "Lyrics TranslatedLyrics PronunciationLyrics",
                ["SongLyrics"] = "Lyrics TranslatedLyrics PronunciationLyrics",
                ["VersionLyricsOverride"] = "Lyrics TranslatedLyrics PronunciationLyrics",
                ["SongVersionOperation"] = "BeforeJson AfterJson SnapshotData",
                ["PendingMetadataWrite"] = "Cover Lyrics LegacyLyrics Krc TranslationLrc PronunciationLrc"
            };

            var beforeTracks = await ReadTrackIdentitiesAsync();
            var before = await DatabaseFootprint.ReadAsync(db, payloads);
            var journal = before.Tables["SongVersionOperation"];
            Check(journal is { Rows: 1, PayloadBytes: > 0 } &&
                await db.ExecuteScalarAsync<int>("SELECT count(*) FROM SongVersionOperation WHERE length(SnapshotData)>0 AND BeforeJson IS NULL AND AfterJson IS NULL") == 1 &&
                before.Tables["PendingMetadataWrite"] is { Rows: 1, PayloadBytes: > 0 } &&
                before.Tables["MusicLyricsV2"].PayloadBytes > 0 && before.Tables["SongLyrics"].PayloadBytes > 0 &&
                before.Tables["VersionLyricsOverride"].PayloadBytes > 0, "fixture exercises journal, queue and both shared and version lyrics");
            var repeated = new List<DatabaseFootprint>();
            var repeatScans = new List<OperationSample>();
            for (int i = 0; i < 2; i++)
            {
                int reads = Volatile.Read(ref ToolUtils.Reads);
                repeatScans.Add(await MeasureAsync(async () => Check(!await InitialFileScan.InitialScan(), "unchanged scan reports no library changes")));
                Check(Volatile.Read(ref ToolUtils.Reads) == reads, "unchanged scan skips audio metadata reads");
                Check(beforeTracks.SequenceEqual(await ReadTrackIdentitiesAsync()), "rescan preserves the active track, ownership and metadata revision");
                var after = await DatabaseFootprint.ReadAsync(db, payloads);
                before.CheckStable(after, "unchanged local scan");
                repeated.Add(after);
            }

            var projection = await LibraryPublicationChecks.MeasureGateReadsAsync(db, trackIds);
            var writable = await db.GetAsync<Music>(trackIds[^1]);
            var original = await database.Lyrics.GetAsync(writable.Id);
            var writes = await SampleAsync(async () =>
            {
                writable.Title = writable.Title == "Edited title" ? "Other title!" : "Edited title";
                await database.SaveDetailsAsync(writable, original.Document, original.Revision, default,
                    lyricsChanged: false, expectedOwnerId: original.OwnerId);
                var delta = await LibraryChanges.ReadAsync(db);
                Check(delta is { TrackIds.Count: 1, Tracks.Count: 1, EntryIds.Count: 0 } &&
                    delta.Tracks[0].Id == writable.Id && delta.Tracks[0].Title == writable.Title,
                    "metadata edit publishes just its committed track");
            });
            library = new { InitialScan = initialScan, RepeatScans = repeatScans, Before = before, Repeated = repeated, Projection = projection, EditAndReadDelta = writes };

            Task<List<string>> ReadTrackIdentitiesAsync() => db.QueryScalarsAsync<string>("""
                SELECT printf('%d:%d:%d:%d',Id,SongId,MetadataRevision,IsMissing) FROM Music WHERE IsDetached=0 ORDER BY Id
                """);
        }
        finally { await db.CloseAsync(); }

        var locked = await MetadataRegression.LockedCoverAllocationAsync(root);
        Console.WriteLine("LIBRARY_STORAGE_GATE_JSON " + JsonSerializer.Serialize(new { SchemaVersion = 1, Library = library, LockedCover = locked }));
    }

    internal sealed record OperationSample(double Milliseconds, long ManagedBytes);
    internal sealed record OperationSamples(int Runs, double MedianMilliseconds, long MedianManagedBytes);

    internal static async Task<OperationSample> MeasureAsync(Func<Task> action)
    {
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        long started = Stopwatch.GetTimestamp();
        await action();
        var elapsed = Stopwatch.GetElapsedTime(started);
        return new(elapsed.TotalMilliseconds, GC.GetTotalAllocatedBytes(precise: true) - allocated);
    }

    internal static async Task<OperationSamples> SampleAsync(Func<Task> action, Func<Task>? prepare = null)
    {
        if (prepare is not null) await prepare();
        await action();
        const int runs = 7;
        var samples = new OperationSample[runs];
        for (int i = 0; i < samples.Length; i++)
        {
            if (prepare is not null) await prepare();
            samples[i] = await MeasureAsync(action);
        }
        return new(runs, samples.Select(sample => sample.Milliseconds).Order().ElementAt(runs / 2),
            samples.Select(sample => sample.ManagedBytes).Order().ElementAt(runs / 2));
    }

    private static void Check(bool condition, string context)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + context);
    }
}
