using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Lyrics;

internal static class StorageV20Checks
{
    private const string Archive = "LegacyMusicLyricsArchive";
    private const string Journal = "SongVersionOperation";

    internal static async Task RunAsync(string root, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "storage-v20")).FullName;
        string active = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
        var fixture = new SQLiteAsyncConnection(active);
        await fixture.CreateTableAsync<Music>();
        await fixture.InsertAsync(new Music { Title = "Storage", Path = "storage.flac" });
        await fixture.InsertAsync(new Music { Title = "Playlist relation", Path = "alternate.flac" });
        await InitializeSchemaAsync(fixture, true);
        int songId = await fixture.ExecuteScalarAsync<int>("SELECT SongId FROM Music WHERE Id=1");
        int playlistSongId = await fixture.ExecuteScalarAsync<int>("SELECT SongId FROM Music WHERE Id=2");
        await fixture.ExecuteAsync("UPDATE Song SET LyricsSourceMusicId=9002 WHERE Id=?", songId);
        string original = string.Concat(Enumerable.Repeat("[00:03.00]原始歌词♪\r\n", 1500));
        string translation = "[00:03.00]Exact translated text\r\n";
        await fixture.InsertAsync(new VersionLyricsOverrideRecord
        {
            MusicId = 1, Lyrics = original, TranslatedLyrics = translation, PronunciationLyrics = "[00:03.00]ことば", SourceKind = "User"
        });
        var store = new SongVersionStore(fixture);
        await store.UseSharedLyricsAsync(1);
        int operationId = await store.GetLastOperationIdAsync(songId);
        var compressed = await fixture.FindAsync<SongVersionOperationRecord>(operationId);
        check(compressed.BeforeJson is null && compressed.AfterJson is null && compressed.SnapshotData!.Length < original.Length / 8,
            "new operations write one compressed pair of snapshots without duplicate JSON");
        await store.UndoAsync(operationId);
        check((await fixture.GetAsync<VersionLyricsOverrideRecord>(1)).Lyrics == original,
            "new compressed undo restores original text");
        await store.UseSharedLyricsAsync(1);
        operationId = await store.GetLastOperationIdAsync(songId);
        var second = ReadCompressed((await fixture.GetAsync<SongVersionOperationRecord>(operationId)).SnapshotData!);
        await fixture.ExecuteAsync($"UPDATE {Journal} SET BeforeJson=?,AfterJson=?,SnapshotData=NULL WHERE Id=?", second.Before, second.After, operationId);

        await fixture.ExecuteAsync("CREATE INDEX Music_SongId ON Music(SongId)");
        await fixture.ExecuteAsync("ALTER TABLE Music ADD COLUMN Lyrics TEXT");
        await fixture.ExecuteAsync("ALTER TABLE Music ADD COLUMN TranslatedLyrics TEXT");
        await fixture.ExecuteAsync("ALTER TABLE Music ADD COLUMN TranslatdeLyrics TEXT");
        await fixture.ExecuteAsync("ALTER TABLE Music ADD COLUMN Krc TEXT");
        await fixture.ExecuteAsync("ALTER TABLE MusicLyrics ADD COLUMN UserSelected INTEGER");
        await fixture.ExecuteAsync("UPDATE Music SET Lyrics=?,TranslatedLyrics=?,TranslatdeLyrics='different '||char(0)||' translation',Krc='' WHERE Id=1",
            original, translation);
        await fixture.ExecuteAsync("INSERT INTO MusicLyrics(MusicId,Lyrics,TranslatedLyrics,UserSelected) VALUES(1,?,?,1),(9001,?,?,7),(9002,?,?,0)",
            original, translation, "orphan", "orphan translation", "referenced legacy", "");
        await fixture.ExecuteAsync("INSERT INTO PlayListMusic(Id,PlayListId,MusicId) VALUES(1,7,9000),(2,7,1000),(3,8,1001),(4,7,1002),(5,7,1003),(6,7,2),(7,7,1004)");
        await fixture.ExecuteAsync("UPDATE PlayListMusic SET [Order]=CASE Id WHEN 6 THEN 10 WHEN 5 THEN 20 WHEN 4 THEN 30 WHEN 2 THEN 40 WHEN 7 THEN 40 ELSE 0 END");
        await fixture.ExecuteAsync("CREATE TABLE RetainedPlaylistReference(EntryId INTEGER REFERENCES PlayListMusic(Id))");
        await fixture.ExecuteAsync("INSERT INTO RetainedPlaylistReference VALUES(6),(7)");
        await fixture.ExecuteAsync("UPDATE PlayListMusic SET RemoteTrackGuid='remote' WHERE Id=2");
        await fixture.ExecuteAsync("UPDATE PlayListMusic SET RequestedMusicId=1 WHERE Id=4");
        await fixture.ExecuteAsync("CREATE TABLE M3u8ImportSource(PlaylistId INTEGER PRIMARY KEY)");
        await fixture.ExecuteAsync("INSERT INTO M3u8ImportSource VALUES(8)");
        await fixture.ExecuteAsync("CREATE TABLE RemoteSyncPlaylistEntry(LocalId INTEGER,EntryId INTEGER,DeletedLocally INTEGER)");
        await fixture.ExecuteAsync("INSERT INTO RemoteSyncPlaylistEntry VALUES(7,5,1)");
        await fixture.InsertAsync(new SongVersionOperationRecord
        {
            SongId = 999, Kind = "AutoMerge", BeforeJson = "{\"Playlists\":[{\"Id\":7}]}", AfterJson = "{}"
        });
        await fixture.ExecuteAsync("UPDATE SongVersionSchema SET Version=6");
        await fixture.ExecuteAsync("PRAGMA user_version=19");
        await fixture.CloseAsync();

        string backup = "";
        await FailMigrationAsync(directory, path => backup = path);
        using (var failed = new SQLiteConnection(active))
        {
            check(File.Exists(backup) && failed.ExecuteScalar<int>("PRAGMA user_version") == 19 &&
                failed.ExecuteScalar<int>($"SELECT COUNT(*) FROM sqlite_master WHERE name='{Archive}'") == 0 &&
                failed.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='Music_SongId'") == 1,
                "failed v20 migration rolls back archive and index changes without advancing the generation");
            failed.Execute("DROP TRIGGER RejectSnapshotMigration");
        }

        await InterruptAfterStorageCommitAsync(directory, path => check(path == backup, "retry before compaction reuses the original v19 backup"));
        string[] stableTables = ["Music", "MusicLyrics", "PlayListMusic", Archive, Journal];
        using (var pending = new SQLiteConnection(active))
        {
            check(pending.ExecuteScalar<int>("PRAGMA user_version") == 19 && pending.ExecuteScalar<int>($"SELECT COUNT(*) FROM {Archive}") > 0,
                "a stop after storage commits leaves the version pending with migrated rows");
            foreach (string table in stableTables)
                foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" })
                    pending.Execute($"""
                        CREATE TRIGGER RejectReplay_{table}_{operation} BEFORE {operation} ON {table}
                        BEGIN SELECT RAISE(ABORT,'fixed migration input was rewritten'); END
                        """);
        }

        var migrated = await LibraryDatabaseMigration.OpenAsync(null, directory, InitializeSchemaAsync,
            path => check(path == backup, "v20 retry uses the verified pre-migration backup"));
        try
        {
            check(await migrated.ExecuteScalarAsync<int>("PRAGMA user_version") == LibraryDatabaseMigration.CurrentVersion,
                "v20 generation commits after storage migration");
            check(await migrated.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic WHERE Id=1") == 0 &&
                await migrated.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic") == 6 &&
                await migrated.ExecuteScalarAsync<int>("SELECT SongId FROM PlayListMusic WHERE Id=6") == playlistSongId &&
                (await migrated.QueryScalarsAsync<int>("SELECT Id FROM PlayListMusic WHERE PlayListId=7 ORDER BY [Order],Id")).SequenceEqual([6, 5, 4, 2, 7]),
                "legacy playlist cleanup retains remote, M3U8, history, valid music and pinned entries in their original order");
            check(await migrated.ExecuteScalarAsync<string>("PRAGMA quick_check") == "ok" &&
                await migrated.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM pragma_foreign_key_check") == 0 &&
                await migrated.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic p WHERE p.SongId>0 AND NOT EXISTS (SELECT 1 FROM Song s WHERE s.Id=p.SongId)") == 0,
                "storage cleanup preserves database integrity and valid playlist relations");
            check(true, "retrying fixed v19 inputs succeeds with writes to all migrated tables prohibited");
            check(await migrated.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncPlaylistEntry WHERE DeletedLocally=1") == 1,
                "remote tombstones survive storage cleanup");
            check(await migrated.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Music INDEXED BY IX_Music_SongId WHERE SongId=?", songId) == 1 &&
                await migrated.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM sqlite_master WHERE name='Music_SongId'") == 0,
                "canonical Music SongId index remains available to named queries");
            check(await migrated.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Music WHERE Lyrics IS NULL AND TranslatedLyrics IS NULL AND TranslatdeLyrics IS NULL AND Krc='' ") == 1 &&
                await migrated.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {Archive} WHERE SourceTable='Music'") == 1 &&
                await migrated.ExecuteScalarAsync<string>($"SELECT hex(CAST(Value AS BLOB)) FROM {Archive} WHERE SourceTable='Music' AND Field='TranslatdeLyrics'") == Convert.ToHexString(Encoding.UTF8.GetBytes("different \0 translation")),
                "identical old lyric fields are removed and distinct raw values are recoverable by music ID and field");
            check(await migrated.FindAsync<MusicLyrics>(9001) is null && (await migrated.GetAsync<MusicLyrics>(9002)).Lyrics == "referenced legacy" &&
                await migrated.ExecuteScalarAsync<int>($"SELECT Value FROM {Archive} WHERE SourceTable='MusicLyrics' AND MusicId=9001 AND Field='UserSelected'") == 7,
                "orphan lyrics move to a recoverable archive while live source and legacy flags are preserved");
            var migratedOperation = await migrated.GetAsync<SongVersionOperationRecord>(operationId);
            check(migratedOperation.BeforeJson is null && migratedOperation.AfterJson is null &&
                ReadCompressed(migratedOperation.SnapshotData!) == second,
                "old JSON is preserved exactly in the compressed format");
            foreach (string table in stableTables)
                foreach (string operation in new[] { "INSERT", "UPDATE", "DELETE" })
                    await migrated.ExecuteAsync($"DROP TRIGGER RejectReplay_{table}_{operation}");
            await new SongVersionStore(migrated).UndoAsync(operationId);
            var restored = await migrated.GetAsync<VersionLyricsOverrideRecord>(1);
            check(restored.Lyrics == original && restored.TranslatedLyrics == translation && restored.PronunciationLyrics == "[00:03.00]ことば",
                "converted legacy undo restores original text, translation and pronunciation");
        }
        finally { await migrated.CloseAsync(); }

        var reopened = await LibraryDatabaseMigration.OpenAsync(null, directory, InitializeSchemaAsync,
            _ => throw new InvalidOperationException("unexpected same-generation backup"));
        await reopened.CloseAsync();
        check(Directory.GetFiles(Path.GetDirectoryName(backup)!).Length == 1, "same-generation restart creates no backup");
        using var old = new SQLiteConnection(backup, SQLiteOpenFlags.ReadOnly);
        check(old.ExecuteScalar<int>("PRAGMA user_version") == 19 && old.ExecuteScalar<string>("PRAGMA quick_check") == "ok" &&
            old.Get<MusicLyrics>(9001).Lyrics == "orphan" && old.Get<SongVersionOperationRecord>(operationId).BeforeJson is not null,
            "v20 backup independently opens with old rows and original JSON");
    }

    private static async Task InterruptAfterStorageCommitAsync(string directory, Action<string> backupReady)
    {
        var steps = LibraryDatabaseMigration.StorageMigrations.Select(step => step with
        {
            AfterCommit = (_, _) => Task.FromException(new InvalidOperationException("interrupted after storage commit"))
        }).ToArray();
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, LibraryDatabaseMigration.CurrentVersion, steps,
                (db, version) => InitializeSchemaAsync(db, version.Upgrading), backupReady);
            throw new InvalidOperationException("Expected interruption before the global version commit.");
        }
        catch (InvalidOperationException ex) when (ex.Message == "interrupted after storage commit") { }
    }

    internal static async Task RunExistingLibraryAsync(string root, string source, Action<bool, string> check)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "real-storage-v20")).FullName;
        string active = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
        long initialBytes = new FileInfo(source).Length;
        File.Copy(source, active);
        string backup = "";
        using var sourceStream = File.OpenRead(source);
        byte[] originalHash = SHA256.HashData(sourceStream);
        await FailMigrationAsync(directory, path => backup = path);
        using (var failed = new SQLiteConnection(active))
        {
            check(failed.ExecuteScalar<int>("PRAGMA user_version") < LibraryDatabaseMigration.CurrentVersion, "real fixture failure leaves generation pending");
            failed.Execute("DROP TRIGGER RejectSnapshotMigration");
        }
        var migrated = await LibraryDatabaseMigration.OpenAsync(null, directory, InitializeSchemaAsync,
            path => check(path == backup, "real fixture reuses identical verified backup"),
            compactionWarning: ex => throw new InvalidOperationException("real fixture must compact", ex));
        try
        {
            using var old = new SQLiteConnection(backup, SQLiteOpenFlags.ReadOnly);
            check(old.ExecuteScalar<string>("PRAGMA quick_check") == "ok" && old.ExecuteScalar<int>("PRAGMA user_version") < 20,
                "real backup opens independently before v20");
            long oldBytes = 0, newBytes = 0;
            int count = 0;
            foreach (var previous in old.DeferredQuery<SongVersionOperationRecord>($"SELECT * FROM {Journal} ORDER BY Id"))
            {
                var current = await migrated.GetAsync<SongVersionOperationRecord>(previous.Id);
                if (current.SnapshotData is not { } data || current.BeforeJson is not null || current.AfterJson is not null ||
                    ReadCompressed(data) != (previous.BeforeJson, previous.AfterJson) || current.Undone != previous.Undone)
                    throw new InvalidOperationException($"Snapshot row {previous.Id} was not preserved");
                oldBytes += Encoding.UTF8.GetByteCount(previous.BeforeJson!) + Encoding.UTF8.GetByteCount(previous.AfterJson!);
                newBytes += data.Length;
                count++;
            }
            check(newBytes < oldBytes / 3 && count > 0, $"real journal {count} rows round-trip, {oldBytes:N0} → {newBytes:N0} bytes");
            int oldEntries = old.ExecuteScalar<int>("SELECT COUNT(*) FROM PlayListMusic");
            int newEntries = await migrated.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic");
            int archiveRows = await migrated.ExecuteScalarAsync<int>($"SELECT COUNT(DISTINCT MusicId) FROM {Archive} WHERE SourceTable='MusicLyrics'");
            int oldOrphans = old.ExecuteScalar<int>("SELECT COUNT(*) FROM MusicLyrics l WHERE NOT EXISTS(SELECT 1 FROM Music m WHERE m.Id=l.MusicId)");
            check(archiveRows == oldOrphans, $"real orphaned legacy lyrics archived for {archiveRows} tracks");
            check(newEntries < oldEntries, $"real playlist mapping removed {oldEntries - newEntries} unresolvable rows");
            CheckInlineLyrics(active, backup, check);
            foreach (string table in new[] { "Music", "PlaybackHistory", "PlaybackStartHistory", "RemoteSyncPlaylistEntry", "RemoteSyncPlaylistBinding" })
                if (old.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE name=?", table) != 0)
                    check(old.ExecuteScalar<int>($"SELECT COUNT(*) FROM {table}") == await migrated.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {table}"),
                        $"real {table} row count retained");
        }
        finally { await migrated.CloseAsync(); }
        long finalBytes = new FileInfo(active).Length;
        check(finalBytes < initialBytes, $"real active database {initialBytes:N0} → {finalBytes:N0} bytes");
        var reopened = await LibraryDatabaseMigration.OpenAsync(null, directory, InitializeSchemaAsync,
            _ => throw new InvalidOperationException("unexpected same-generation backup"));
        try { await CheckRealUndoAsync(directory, backup, reopened, check); }
        finally { await reopened.CloseAsync(); }
        check(Directory.GetFiles(Path.GetDirectoryName(backup)!).Length == 1, "real same-generation restart creates no backup");
        sourceStream.Position = 0;
        check(SHA256.HashData(sourceStream).SequenceEqual(originalHash), "real source SHA-256 remains unchanged");
    }

    internal static void CompareSnapshotWrites(string source)
    {
        using var original = new SQLiteConnection(source, SQLiteOpenFlags.ReadOnly);
        var ids = original.QueryScalars<int>($"SELECT Id FROM {Journal} WHERE BeforeJson IS NOT NULL AND AfterJson IS NOT NULL ORDER BY length(BeforeJson)+length(AfterJson),Id");
        int sampleCount = Math.Min(ids.Count, 128);
        if (sampleCount == 0) throw new InvalidOperationException("No original JSON records for snapshot write measurement");
        var samples = new (int SongId, string Kind, SongVersionSnapshot Before, SongVersionSnapshot After)[sampleCount];
        for (int i = 0; i < samples.Length; i++)
        {
            int index = i * (ids.Count - 1) / Math.Max(1, samples.Length - 1);
            var row = original.Get<SongVersionOperationRecord>(ids[index]);
            samples[i] = (row.SongId, row.Kind, Deserialize(row.BeforeJson!), Deserialize(row.AfterJson!));
        }

        var saveCompressed = typeof(SongVersionStore).GetMethod("SaveOperation", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Action<SQLiteConnection, int, string, SongVersionSnapshot, SongVersionSnapshot>>();
        var oldRuns = new (double Microseconds, long AllocatedPerRecord)[5];
        var newRuns = new (double Microseconds, long AllocatedPerRecord)[5];
        _ = Measure(WriteLegacy, 1);
        _ = Measure(saveCompressed, 1);
        for (int i = 0; i < oldRuns.Length; i++)
        {
            if (i % 2 == 0)
            {
                oldRuns[i] = Measure(WriteLegacy, 8);
                newRuns[i] = Measure(saveCompressed, 8);
            }
            else
            {
                newRuns[i] = Measure(saveCompressed, 8);
                oldRuns[i] = Measure(WriteLegacy, 8);
            }
        }
        var old = oldRuns.OrderBy(run => run.Microseconds).ElementAt(oldRuns.Length / 2);
        var compact = newRuns.OrderBy(run => run.Microseconds).ElementAt(newRuns.Length / 2);
        Console.WriteLine($"Snapshot save median of five runs, {samples.Length} snapshots sampled by size, {samples.Length * 8} SQLite memory transactions per run");
        Console.WriteLine($"Legacy JSON {old.Microseconds:F1} µs/op, {old.AllocatedPerRecord:N0} B managed allocation/op");
        Console.WriteLine($"Gzip journal {compact.Microseconds:F1} µs/op, {compact.AllocatedPerRecord:N0} B managed allocation/op");

        (double Microseconds, long AllocatedPerRecord) Measure(
            Action<SQLiteConnection, int, string, SongVersionSnapshot, SongVersionSnapshot> save, int repetitions)
        {
            using var memory = new SQLiteConnection(":memory:");
            memory.CreateTable<SongVersionOperationRecord>();
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < repetitions; i++)
                foreach (var (id, kind, before, after) in samples)
                    memory.RunInTransaction(() => save(memory, id, kind, before, after));
            int operations = samples.Length * repetitions;
            return (Stopwatch.GetElapsedTime(start).TotalMicroseconds / operations,
                (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore) / operations);
        }

        static SongVersionSnapshot Deserialize(string raw) =>
            JsonSerializer.Deserialize(raw, SongVersionJsonContext.Default.SongVersionSnapshot)!;

        static void WriteLegacy(SQLiteConnection db, int songId, string kind, SongVersionSnapshot before, SongVersionSnapshot after)
        {
            int other = 0;
            foreach (var song in after.Songs) if (song.Id != songId) { other = song.Id; break; }
            db.Insert(new SongVersionOperationRecord
            {
                SongId = songId, RelatedSongId = other, Kind = kind,
                BeforeJson = JsonSerializer.Serialize(before, SongVersionJsonContext.Default.SongVersionSnapshot),
                AfterJson = JsonSerializer.Serialize(after, SongVersionJsonContext.Default.SongVersionSnapshot)
            });
        }
    }

    private static async Task CheckRealUndoAsync(string directory, string backup, SQLiteAsyncConnection migrated,
        Action<bool, string> check)
    {
        string original = Path.Combine(directory, "before-undo.db");
        File.Copy(backup, original);
        var legacy = new SQLiteAsyncConnection(original);
        try
        {
            // Shape the old fixture as startup does while retaining its original, uncompressed operation rows.
            await InitializeSchemaAsync(legacy, true);
            var oldStore = new SongVersionStore(legacy);
            var newStore = new SongVersionStore(migrated);
            foreach (int id in await legacy.QueryScalarsAsync<int>($"SELECT Id FROM {Journal} WHERE Undone=0 ORDER BY Id DESC"))
            {
                try { await oldStore.UndoAsync(id); }
                catch (InvalidOperationException ex) when (ex.Message == "SongVersionsRecoveryConflict") { continue; }
                await newStore.UndoAsync(id);
                var oldJournal = await legacy.GetAsync<SongVersionOperationRecord>(id);
                var newJournal = await migrated.GetAsync<SongVersionOperationRecord>(id);
                var oldSongs = await legacy.QueryScalarsAsync<int>("SELECT Id FROM Song WHERE Id IN (?,?) AND MergedIntoSongId IS NULL ORDER BY Id",
                    oldJournal.SongId, oldJournal.RelatedSongId);
                var newSongs = await migrated.QueryScalarsAsync<int>("SELECT Id FROM Song WHERE Id IN (?,?) AND MergedIntoSongId IS NULL ORDER BY Id",
                    newJournal.SongId, newJournal.RelatedSongId);
                var oldOwners = await legacy.QueryScalarsAsync<string>("SELECT Id||':'||SongId FROM Music WHERE SongId IN (?,?) ORDER BY Id",
                    oldJournal.SongId, oldJournal.RelatedSongId);
                var newOwners = await migrated.QueryScalarsAsync<string>("SELECT Id||':'||SongId FROM Music WHERE SongId IN (?,?) ORDER BY Id",
                    newJournal.SongId, newJournal.RelatedSongId);
                check(oldJournal.Undone && newJournal.Undone && oldSongs.SequenceEqual(newSongs) && oldOwners.SequenceEqual(newOwners),
                    $"real legacy and compressed undo both restore the same recorded songs and versions for operation {id}");
                return;
            }
            throw new InvalidOperationException("No unmodified operation found for the real undo comparison");
        }
        finally { await legacy.CloseAsync(); }
    }

    private static void CheckInlineLyrics(string active, string backup, Action<bool, string> check)
    {
        using var verifier = new SQLiteConnection(active, SQLiteOpenFlags.ReadOnly);
        verifier.Execute("ATTACH DATABASE ? AS pre_v20", backup);
        foreach (string field in new[] { "Lyrics", "TranslatedLyrics", "TranslatdeLyrics", "Krc", "TKrc" })
        {
            string legacyField = field == "TranslatdeLyrics" ? "TranslatedLyrics" : field;
            int count = verifier.ExecuteScalar<int>($"SELECT COUNT(*) FROM pre_v20.Music WHERE length(CAST([{field}] AS BLOB))>0");
            int missing = verifier.ExecuteScalar<int>($"""
                SELECT COUNT(*) FROM pre_v20.Music m WHERE length(CAST(m.[{field}] AS BLOB))>0
                    AND NOT EXISTS(SELECT 1 FROM MusicLyrics l WHERE l.MusicId=m.Id AND CAST(l.[{legacyField}] AS BLOB)=CAST(m.[{field}] AS BLOB))
                    AND NOT EXISTS(SELECT 1 FROM {Archive} a WHERE a.SourceTable='Music' AND a.MusicId=m.Id AND a.Field=?
                        AND CAST(a.Value AS BLOB)=CAST(m.[{field}] AS BLOB))
                """, field);
            check(missing == 0 && verifier.ExecuteScalar<int>($"SELECT COUNT(*) FROM Music WHERE length(CAST([{field}] AS BLOB))>0") == 0,
                $"real inline {field} preserves {count} exact raw values via the live lyric table or archive");
        }
    }

    private static async Task FailMigrationAsync(string directory, Action<string> backupReady)
    {
        try
        {
            await LibraryDatabaseMigration.OpenAsync(null, directory, async (db, upgrading) =>
            {
                await InitializeSchemaAsync(db, upgrading);
                await db.ExecuteAsync($"""
                    CREATE TRIGGER RejectSnapshotMigration BEFORE UPDATE OF SnapshotData ON {Journal}
                    BEGIN SELECT RAISE(ABORT,'retryable storage fault'); END
                    """);
            }, backupReady);
        }
        catch (SQLiteException ex) when (ex.Message.Contains("retryable storage fault", StringComparison.Ordinal))
        {
            return;
        }
        throw new InvalidOperationException("Expected v20 migration fault");
    }

    private static async Task InitializeSchemaAsync(SQLiteAsyncConnection db, bool upgrading)
    {
        await db.CreateTableAsync<Music>();
        await db.CreateTableAsync<PlayListMusic>();
        await db.CreateTableAsync<MusicLyrics>();
        await new SongVersionStore(db).InitializeAsync();
        await new LyricsRepository(db, new LyricsParser()).InitializeAsync();
    }

    private static (string Before, string After) ReadCompressed(byte[] data)
    {
        using var payload = new MemoryStream(data, writable: false);
        if (payload.ReadByte() != 1) throw new InvalidDataException("Unknown snapshot data format");
        using var gzip = new GZipStream(payload, CompressionMode.Decompress);
        using var reader = new BinaryReader(gzip, Encoding.UTF8);
        string before = reader.ReadString();
        string after = reader.ReadString();
        if (gzip.ReadByte() != -1) throw new InvalidDataException("Unexpected trailing bytes");
        return (before, after);
    }
}
