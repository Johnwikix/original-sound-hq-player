using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

internal static class MetadataRegression
{
    public static async Task RunAsync(string root)
    {
        using var services = new ServiceCollection().AddSingleton<NotificationService>().BuildServiceProvider();
        App.Services = services;
        string dbPath = Path.Combine(root, "metadata.db");
        string filePath = Path.Combine(root, "metadata.mp3");
        await File.WriteAllTextAsync(filePath, "original");
        var db = new MusicDatabaseService(dbPath);
        await db.InitializeAsync();
        var music = new Music { Path = filePath, Title = "first", AlbumArtist = "album artist", Genre = "Jazz", Composer = "composer", Lyricist = "lyricist", Conductor = "conductor", CatalogNumber = "CAT-1", AdditionalMetadataRead = true };
        await db.Connection.InsertAsync(music);
        var cover = new byte[] { 1, 2, 3 };
        var parser = new WinUIMusicPlayer.Services.Lyrics.LyricsParser();
        var revision = (await db.Lyrics.GetAsync(music.Id)).Revision;
        await db.QueueMetadataWriteAsync(music, cover, parser.Import("[00:01.00]lyrics", "[00:01.00]translation"), revision++);
        var initialRequest = await db.Connection.FindAsync<PendingMetadataWrite>(filePath);
        Check(initialRequest.MetadataVersion == 1 && initialRequest.AlbumArtist == "album artist" && initialRequest.CatalogNumber == "CAT-1", "additional tag snapshot persisted");
        Check((await db.Connection.FindAsync<Music>(music.Id)).Genre == "Jazz", "additional tags stored with editor transaction");
        cover[0] = 9;
        Check((await db.Connection.FindAsync<PendingMetadataWrite>(filePath)).Cover![0] == 1, "cover snapshot");
        Check(File.Exists(music.CoverOverridePath) && (await File.ReadAllBytesAsync(music.CoverOverridePath))[0] == 1,
            "version cover original is durable outside the regenerable cache");
        using (var held = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await db.FlushMetadataWritesAsync(default);
            Check(await db.Connection.Table<PendingMetadataWrite>().CountAsync() == 1, "locked write retained");
            Check(NotificationService.Count == 0, "sharing violation is quiet");
            music.Title = "latest";
            await db.QueueMetadataWriteAsync(music, null, parser.Import("[00:01.00]new lyrics"), revision++);
            var batch = new List<(Music Music, string Lyrics)> { (new Music { Id = music.Id, Path = filePath, Title = "stale" }, "old") };
            await db.CommitScanBatchAsync(batch, null);
            Check((await db.Connection.FindAsync<Music>(music.Id)).Title == "latest", "scan preserves pending edits");
        }
        await db.Connection.CloseAsync();
        db = new MusicDatabaseService(dbPath);
        // Reopen the persisted queue without recreating test indexes.
        await db.FlushMetadataWritesAsync(default);
        Check(ToolUtils.LastWrittenMusic is { AdditionalMetadataRead: true, Genre: "Jazz", CatalogNumber: "CAT-1" }, "restart restores all queued additional fields");
        Check(await File.ReadAllTextAsync(filePath) == "latest", "restart applies latest snapshot");
        Check(await db.Connection.Table<PendingMetadataWrite>().CountAsync() == 0, "success removes request");
        await db.QueueMetadataWriteAsync(music, null, LyricsDocument.Empty, revision++);
        var writer = ToolUtils.WriteMetadata;
        ToolUtils.WriteMetadata = (_, _) => throw new IOException("unsupported tag write");
        try
        {
            await db.FlushMetadataWritesAsync(default);
            await db.FlushMetadataWritesAsync(default);
            Check(await db.Connection.Table<PendingMetadataWrite>().CountAsync() == 1, "failure retained");
            Check(NotificationService.Count == 1, "failure reported once");
        }
        finally { ToolUtils.WriteMetadata = writer; }
        await db.FlushMetadataWritesAsync(default);
        Check(await db.Connection.Table<PendingMetadataWrite>().CountAsync() == 0, "failed write can recover");
        var beforeReplacement = await db.Lyrics.GetAsync(music.Id);
        await db.QueueMetadataWriteAsync(music, null, beforeReplacement.Document, beforeReplacement.Revision, lyricsChanged: false);
        await File.WriteAllTextAsync(filePath, "a different file now occupies this path");
        await db.FlushMetadataWritesAsync(default);
        Check((await db.Connection.FindAsync<PendingMetadataWrite>(filePath)).LastError == "SongVersionsFileChanged" &&
            await File.ReadAllTextAsync(filePath) == "a different file now occupies this path", "queued metadata never writes to a replaced file");
        await db.Connection.DeleteAllAsync<PendingMetadataWrite>();
        await File.WriteAllTextAsync(filePath, "latest");
        // An upgraded old queue row has no value in the newly added preservation column.
        await db.Connection.ExecuteAsync("INSERT INTO PendingMetadataWrite(Path,Title,Lyrics,Krc,LyricsSchemaVersion) VALUES(?,?,?,?,0)",
            filePath, "legacy queue", "[00:01.00]line candidate", "[1000,1000]word(1000,1000)");
        using (var held = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await db.FlushMetadataWritesAsync(default);
            var migrated = await db.Connection.FindAsync<PendingMetadataWrite>(filePath);
            Check(migrated.LyricsSchemaVersion == 2 && migrated.LyricsFormat == LyricsFormat.Qrc &&
                migrated.LegacyLyrics == "[00:01.00]line candidate" && migrated.Krc == "[1000,1000]word(1000,1000)", "legacy queue keeps both source snapshots while locked");
        }
        await db.FlushMetadataWritesAsync(default);
        Check((await db.Connection.FindAsync<PendingMetadataWrite>(filePath)).LastError == "SongVersionsFileChanged" &&
            await File.ReadAllTextAsync(filePath) == "latest", "legacy queue without file identity is retained for explicit resave");
        await db.Connection.DeleteAllAsync<PendingMetadataWrite>();
        await db.Connection.InsertAsync(new PendingMetadataWrite { Path = filePath, Title = "invalid queue", Lyrics = "untimed unknown" });
        await db.FlushMetadataWritesAsync(default);
        Check(await db.Connection.Table<PendingMetadataWrite>().CountAsync() == 1 && await File.ReadAllTextAsync(filePath) == "latest", "unconvertible legacy lyrics cannot silently erase audio tags");
        await db.Connection.DeleteAllAsync<PendingMetadataWrite>();
        var unknownMusic = new Music { Path = Path.Combine(root, "unknown-metadata.mp3"), Title = "old title" };
        await File.WriteAllTextAsync(unknownMusic.Path, "existing file lyrics");
        await db.Connection.InsertAsync(unknownMusic);
        await db.Connection.InsertAsync(new MusicLyrics { MusicId = unknownMusic.Id, Lyrics = "Untimed legacy lyrics" });
        var unknown = await db.Lyrics.GetAsync(unknownMusic.Id);
        unknownMusic.Title = "metadata-only title";
        await db.SaveDetailsAsync(unknownMusic, unknown.Document, unknown.Revision, default, lyricsChanged: false);
        var savedUnknown = await db.Lyrics.GetAsync(unknownMusic.Id);
        Check(savedUnknown.Document == unknown.Document && savedUnknown.SourceKind == unknown.SourceKind && savedUnknown.Diagnostic == unknown.Diagnostic &&
            (await db.Connection.FindAsync<Music>(unknownMusic.Id)).Title == "metadata-only title", "real metadata transaction retains unknown lyrics and diagnostics");
        await db.SaveDetailsAsync(unknownMusic, unknown.Document, unknown.Revision, default, lyricsChanged: false);
        Check((await db.Lyrics.GetAsync(unknownMusic.Id)).Revision == unknown.Revision, "metadata-only save does not acquire or advance lyric ownership");
        await db.QueueMetadataWriteAsync(unknownMusic, null, savedUnknown.Document, savedUnknown.Revision, lyricsChanged: false);
        Check((await db.Connection.FindAsync<PendingMetadataWrite>(unknownMusic.Path)).PreserveFileLyrics, "unknown unchanged lyrics queue a metadata-only tag write");
        await db.Connection.CloseAsync();
        db = new MusicDatabaseService(dbPath);
        await db.FlushMetadataWritesAsync(default);
        Check(ToolUtils.LastPreserveLyrics && await db.Connection.Table<PendingMetadataWrite>().CountAsync() == 0 &&
            await File.ReadAllTextAsync(unknownMusic.Path) == "metadata-only title", "restart applies metadata without attempting invalid lyrics conversion");
        savedUnknown = await db.Lyrics.GetAsync(unknownMusic.Id);
        await db.QueueMetadataWriteAsync(unknownMusic, null, LyricsDocument.Empty, savedUnknown.Revision);
        await db.FlushMetadataWritesAsync(default);
        Check(!ToolUtils.LastPreserveLyrics, "explicit clear still writes an empty lyric tag");
        var queuedTags = new Music { Path = Path.Combine(root, "queued-tags.mp3"), Title = "first tag edit", Genre = "Jazz", AlbumArtist = "Album artist", AdditionalMetadataRead = true, PlayCount = 8 };
        await File.WriteAllTextAsync(queuedTags.Path, "original");
        await db.Connection.InsertAsync(queuedTags);
        var queuedRevision = (await db.Lyrics.GetAsync(queuedTags.Id)).Revision;
        await db.QueueMetadataWriteAsync(queuedTags, null, LyricsDocument.Empty, queuedRevision);
        var unreadEditor = new Music { Id = queuedTags.Id, Path = queuedTags.Path, Title = "later core edit", MetadataRevision = queuedTags.MetadataRevision };
        queuedRevision = (await db.Lyrics.GetAsync(queuedTags.Id)).Revision;
        await db.QueueMetadataWriteAsync(unreadEditor, null, LyricsDocument.Empty, queuedRevision);
        var retainedTags = await db.Connection.FindAsync<PendingMetadataWrite>(queuedTags.Path);
        Check(retainedTags.MetadataVersion == 1 && retainedTags.Genre == "Jazz", "unread window cannot replace queued optional tags with empty values");
        await db.FlushMetadataWritesAsync(default);
        Check(ToolUtils.LastWrittenMusic is { Genre: "Jazz", AdditionalMetadataRead: true } &&
            (await db.Connection.FindAsync<Music>(queuedTags.Id)).PlayCount == 8, "replacement queue preserves tags and playback-owned columns");
        using var oneShot = new OneShotPlaybackService(new(), new(), db, new(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OneShotPlaybackService>.Instance);
        var imported = new Music { Path = Path.Combine(root, "cleared-before-import.mp3") };
        await db.Connection.InsertAsync(imported);
        OneShotLyricsCache.Entries[imported.Path] = new(LyricsDocument.Empty, "User");
        var migrate = typeof(OneShotPlaybackService).GetMethod("MigrateOneShotLyricsAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)migrate.Invoke(oneShot, [imported, null])!;
        Check((await db.Lyrics.GetAsync(imported.Id)) is { SourceKind: "User", Document.Original.Content: "" }, "external clear remains authoritative after import into library");
        await db.Connection.CloseAsync();
        Console.WriteLine("PASS: metadata lock/release, snapshot, replacement, restart, scan protection, failure recovery, unknown-lyrics metadata save, persisted tag preservation and external clear import.");
        await LockedCoverAllocationAsync(root);
        await RetrySchemaMigrationAsync(root);
        await RetrySchedulingAsync(root);
        await BackgroundLifecycleAsync(root);
        await AcknowledgeAfterBusyAsync(root);
    }

    internal static async Task<object> LockedCoverAllocationAsync(string root)
    {
        var db = new MusicDatabaseService(Path.Combine(root, "metadata-allocation.db"));
        await db.InitializeAsync();
        var heldFiles = new List<FileStream>();
        try
        {
            var cover = new byte[1024 * 1024];
            for (int i = 0; i < 8; i++)
            {
                string path = Path.Combine(root, $"locked-cover-{i}.mp3");
                await File.WriteAllTextAsync(path, "original");
                var music = new Music { Path = path, Title = "edit" };
                await db.Connection.InsertAsync(music);
                await db.QueueMetadataWriteAsync(music, cover, LyricsDocument.Empty, (await db.Lyrics.GetAsync(music.Id)).Revision);
                heldFiles.Add(new(path, FileMode.Open, FileAccess.Read, FileShare.Read));
            }

            var fullRows = await LibraryStorageGate.SampleAsync(async () =>
                Check((await db.Connection.Table<PendingMetadataWrite>().ToListAsync()).Count == 8, "baseline returns the eight queued full rows"));
            var forcedPass = await LibraryStorageGate.SampleAsync(() => db.FlushMetadataWritesAsync(default));
            int retained = await db.Connection.Table<PendingMetadataWrite>().CountAsync();
            long retainedCoverBytes = await db.Connection.ExecuteScalarAsync<long>("SELECT sum(length(Cover)) FROM PendingMetadataWrite");
            Console.WriteLine($"Metadata queue, eight locked 1 MiB covers: {fullRows.MedianManagedBytes:N0} managed bytes in the original full-row read, {forcedPass.MedianManagedBytes:N0} in a forced pass.");
            Check(forcedPass.MedianManagedBytes < cover.Length && fullRows.MedianManagedBytes >= retainedCoverBytes &&
                retained == 8 && retainedCoverBytes == (long)retained * cover.Length,
                "locked cover snapshots are not materialized or dropped during a retry");
            return new { CoverBytesPerRow = cover.Length, RetainedRows = retained, RetainedCoverBytes = retainedCoverBytes, FullRows = fullRows, ForcedLockedPass = forcedPass };
        }
        finally
        {
            foreach (var heldFile in heldFiles) heldFile.Dispose();
            await db.Connection.CloseAsync();
        }
    }

    private static async Task RetrySchedulingAsync(string root)
    {
        string dbPath = Path.Combine(root, "metadata-retries.db");
        var db = new MusicDatabaseService(dbPath);
        await db.InitializeAsync();
        var heldFiles = new List<FileStream>();
        var edits = new List<Music>();
        try
        {
            for (int i = 0; i < 18; i++)
            {
                var edit = new Music { Path = Path.Combine(root, $"metadata-retry-{i:D2}.mp3"), Title = "edit" };
                await File.WriteAllTextAsync(edit.Path, "original tag");
                await db.Connection.InsertAsync(edit);
                await db.QueueMetadataWriteAsync(edit, null, LyricsDocument.Empty, (await db.Lyrics.GetAsync(edit.Id)).Revision);
                edits.Add(edit);
                if (i < 16) heldFiles.Add(new(edit.Path, FileMode.Open, FileAccess.Read, FileShare.Read));
            }
            await db.Connection.ExecuteAsync("UPDATE PendingMetadataWrite SET RetryCount=5");
            Check(await db.FlushDueMetadataWritesAsync(default) == TimeSpan.Zero, "later writable rows remain due after a full page of locked files");
            Check(await db.FlushDueMetadataWritesAsync(default) > TimeSpan.Zero &&
                await File.ReadAllTextAsync(edits[^1].Path) == "edit", "locked page gives way to later writable tasks");
            var deferred = await db.Connection.FindAsync<PendingMetadataWrite>(edits[0].Path);
            Check(deferred is { RetryCount: 6, LastError: null } && deferred.RetryAfterUtcTicks > DateTime.UtcNow.Ticks,
                "sharing violation advances durable retry without reporting an error");

            await db.Connection.CloseAsync();
            db = new MusicDatabaseService(dbPath);
            Check(await db.FlushDueMetadataWritesAsync(default) > TimeSpan.Zero &&
                (await db.Connection.FindAsync<PendingMetadataWrite>(edits[0].Path)).RetryAfterUtcTicks == deferred.RetryAfterUtcTicks,
                "restarted worker preserves a pending retry deadline");

            heldFiles[0].Dispose();
            edits[0].Title = "replacement edit";
            await db.QueueMetadataWriteAsync(edits[0], null, LyricsDocument.Empty, (await db.Lyrics.GetAsync(edits[0].Id)).Revision);
            Check((await db.Connection.FindAsync<PendingMetadataWrite>(edits[0].Path)).RetryAfterUtcTicks is null,
                "replacement clears the previous attempt's deadline");
            await db.FlushDueMetadataWritesAsync(default);
            Check(await File.ReadAllTextAsync(edits[0].Path) == "replacement edit", "replacement attempts immediately");

            heldFiles[1].Dispose();
            await db.FlushMetadataWritesAsync(default);
            Check(await File.ReadAllTextAsync(edits[1].Path) == "edit" && await db.Connection.Table<PendingMetadataWrite>().CountAsync() == 14,
                "a forced flush bypasses durable backoff");
        }
        finally
        {
            foreach (var heldFile in heldFiles) heldFile.Dispose();
            await db.Connection.CloseAsync();
        }
        Console.WriteLine("PASS: bounded retries, later-task progress, durable backoff, immediate replacement and forced flush.");
    }

    private static async Task RetrySchemaMigrationAsync(string root)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "metadata-retry-schema")).FullName;
        string path = Path.Combine(directory, LibraryDatabaseMigration.ActiveFile);
        string? originalBackup = null;
        bool interrupt = true;
        const int previousVersion = 19;
        using (var old = new SQLite.SQLiteConnection(path))
        {
            old.Execute("CREATE TABLE PendingMetadataWrite(Path TEXT PRIMARY KEY COLLATE NOCASE, Cover BLOB, Title TEXT)");
            old.Execute("INSERT INTO PendingMetadataWrite VALUES('Legacy.mp3', X'012345', 'old edit')");
            old.Execute($"PRAGMA main.user_version={previousVersion}");
        }
        Task<SQLite.SQLiteAsyncConnection> OpenAsync() => LibraryDatabaseMigration.OpenAsync(null, directory, async (database, upgrading) =>
        {
            await database.CreateTableAsync<PendingMetadataWrite>();
            await MusicDatabaseService.EnsurePendingMetadataRetryIndexAsync(database);
            if (upgrading && interrupt) throw new IOException("Interrupted queue initialization");
        }, backup =>
        {
            originalBackup ??= backup;
            Check(originalBackup == backup, "a restarted v20 migration reuses the original metadata backup");
        });

        try { await OpenAsync(); throw new Exception("FAIL: queued metadata migration should have been interrupted"); }
        catch (IOException e) when (e.Message == "Interrupted queue initialization") { }
        using (var backup = new SQLite.SQLiteConnection(originalBackup!, SQLite.SQLiteOpenFlags.ReadOnly))
            Check(backup.ExecuteScalar<int>("PRAGMA main.user_version") == previousVersion &&
                backup.ExecuteScalar<string>("SELECT hex(Cover) FROM PendingMetadataWrite WHERE Path='legacy.mp3'") == "012345",
                "independent backup retains the old queue and cover");

        interrupt = false;
        var migrated = await OpenAsync();
        try
        {
            var row = await migrated.FindAsync<PendingMetadataWrite>("legacy.mp3");
            Check(row is { RetryAfterUtcTicks: null, RetryCount: null, Title: "old edit" } && row.Cover!.SequenceEqual(new byte[] { 1, 35, 69 }),
                "old snapshot remains intact and immediately eligible");
        }
        finally { await migrated.CloseAsync(); }
        migrated = await OpenAsync();
        try
        {
            Check(await migrated.ExecuteScalarAsync<int>("PRAGMA main.user_version") == LibraryDatabaseMigration.CurrentVersion &&
                Directory.GetFiles(Path.Combine(directory, "Backups")).Length == 1,
                "the current-generation restart doesn't make another queue backup");
        }
        finally { await migrated.CloseAsync(); }
        Console.WriteLine("PASS: v20 queue schema recovers after interruption, retains prior snapshots and reuses its independent backup.");
    }

    private static async Task BackgroundLifecycleAsync(string root)
    {
        var db = new MusicDatabaseService(Path.Combine(root, "metadata-background.db"));
        await db.InitializeAsync();
        var lifecycle = new AppLifecycle();
        var shutdown = new ShutdownCoordinator(lifecycle, NullLogger<ShutdownCoordinator>.Instance);
        using var worker = new MetadataWriteService(db, lifecycle, shutdown, NullLogger<MetadataWriteService>.Instance);
        using var releaseFirst = new ManualResetEventSlim();
        using var releaseSecond = new ManualResetEventSlim();
        var firstIdleQuery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var native = db.Connection.GetConnection();
        int deadlineQueries = 0;
        native.Trace = true;
        native.Tracer = sql =>
        {
            if (!sql.Contains("SELECT COALESCE((SELECT COALESCE(RetryAfterUtcTicks", StringComparison.Ordinal)) return;
            Interlocked.Increment(ref deadlineQueries);
            firstIdleQuery.TrySetResult();
        };
        var writer = ToolUtils.WriteMetadata;
        ToolUtils.WriteMetadata = (edit, file) =>
        {
            bool first = edit.Title == "first edit";
            (first ? firstSave : secondSave).TrySetResult();
            if (!(first ? releaseFirst : releaseSecond).Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Timed out waiting for the regression test to release the writer");
            writer(edit, file);
        };
        try
        {
            await worker.StartAsync(default);
            await firstIdleQuery.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await Task.Delay(TimeSpan.FromMilliseconds(3200));
            Check(Volatile.Read(ref deadlineQueries) == 1, "idle background worker does not poll the database");

            var music = new Music { Path = Path.Combine(root, "background-write.mp3"), Title = "first edit" };
            await File.WriteAllTextAsync(music.Path, "original");
            await db.Connection.InsertAsync(music);
            await db.QueueMetadataWriteAsync(music, null, LyricsDocument.Empty, (await db.Lyrics.GetAsync(music.Id)).Revision);
            await firstSave.Task.WaitAsync(TimeSpan.FromSeconds(8));

            music.Title = "later edit with a different length";
            var replacement = db.QueueMetadataWriteAsync(music, null, LyricsDocument.Empty, (await db.Lyrics.GetAsync(music.Id)).Revision);
            Check(!replacement.IsCompleted, "replacement waits for the active writer before observing the file baseline");
            using (var canceled = new CancellationTokenSource())
            {
                var flush = db.FlushMetadataWritesAsync(canceled.Token);
                canceled.Cancel();
                try { await flush; throw new Exception("FAIL: forced flush should honor cancellation while waiting"); }
                catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
            }
            releaseFirst.Set();
            await replacement.WaitAsync(TimeSpan.FromSeconds(8));
            await secondSave.Task.WaitAsync(TimeSpan.FromSeconds(8));

            var stopping = shutdown.ShutdownAsync();
            Check(!stopping.IsCompleted, "shutdown waits for a synchronous write already in progress, even before Host registers Stop");
            releaseSecond.Set();
            Check(await stopping.WaitAsync(TimeSpan.FromSeconds(8)) &&
                await File.ReadAllTextAsync(music.Path) == music.Title &&
                await db.Connection.Table<PendingMetadataWrite>().CountAsync() == 0,
                "shutdown allows the completed replacement write to acknowledge its queue entry");
        }
        finally
        {
            releaseFirst.Set();
            releaseSecond.Set();
            await worker.StopAsync(default);
            ToolUtils.WriteMetadata = writer;
            native.Trace = false;
            native.Tracer = null;
            await db.Connection.CloseAsync();
        }
        Console.WriteLine("PASS: idle worker sleeps, commits wake it, overlapping edits keep a fresh file baseline, cancellation and shutdown preserve queue ownership.");
    }

    private static async Task AcknowledgeAfterBusyAsync(string root)
    {
        string dbPath = Path.Combine(root, "metadata-acknowledgment.db");
        var database = new MusicDatabaseService(dbPath);
        await database.InitializeAsync();
        var music = new Music { Path = Path.Combine(root, "acknowledgment.mp3"), Title = "written once" };
        await File.WriteAllTextAsync(music.Path, "original");
        await database.Connection.InsertAsync(music);
        await database.QueueMetadataWriteAsync(music, null, LyricsDocument.Empty, (await database.Lyrics.GetAsync(music.Id)).Revision);
        var writer = ToolUtils.WriteMetadata;
        using var competingWriter = new SQLite.SQLiteConnection(dbPath);
        var native = database.Connection.GetConnection();
        native.BusyTimeout = TimeSpan.Zero;
        int saves = 0, acknowledgments = 0;
        native.Trace = true;
        native.Tracer = sql =>
        {
            if (sql.Contains("delete from \"PendingMetadataWrite\"", StringComparison.OrdinalIgnoreCase) && Interlocked.Increment(ref acknowledgments) == 2)
                competingWriter.Rollback();
        };
        ToolUtils.WriteMetadata = (edit, file) =>
        {
            Interlocked.Increment(ref saves);
            writer(edit, file);
            competingWriter.BeginTransaction();
            competingWriter.Execute("CREATE TABLE TransientWriterLock (Id INTEGER)");
        };
        try
        {
            await database.FlushMetadataWritesAsync(default);
            Check(saves == 1 && acknowledgments == 2 && await File.ReadAllTextAsync(music.Path) == music.Title &&
                await database.Connection.Table<PendingMetadataWrite>().CountAsync() == 0,
                "a busy database retries confirmation of the completed file write without replaying it");
        }
        finally
        {
            ToolUtils.WriteMetadata = writer;
            native.Trace = false;
            native.Tracer = null;
            competingWriter.Rollback();
            await database.Connection.CloseAsync();
        }
        Console.WriteLine("PASS: a competing SQLite writer delays confirmation, and the file write is applied once.");
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL: " + name);
    }
}
