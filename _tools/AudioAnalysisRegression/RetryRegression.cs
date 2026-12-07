using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.AudioAnalysis;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.ViewModel;

internal static class RetryRegression
{
    internal static async Task RunAsync()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "test-data", "retry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var db = new SQLiteAsyncConnection(Path.Combine(root, "analysis.db"));
        AudioAnalysisService? service = null;
        int checks = 0;
        try
        {
            await AnalysisTestSchema.CreateMusicAsync(db);
            await db.ExecuteAsync("CREATE TABLE RemoteTrack(MusicId INTEGER PRIMARY KEY,SourceId INTEGER,Href TEXT,Length INTEGER,ETag TEXT,Modified TEXT,Missing INTEGER)");
            await db.ExecuteAsync("CREATE TABLE WebDavSource(Id INTEGER PRIMARY KEY,Enabled INTEGER)");
            var repo = new AnalysisRepository(db, () => root);
            await repo.InitializeAsync();

            string valid = Path.Combine(root, "reference.wav");
            WriteWave(valid);
            string repaired = Path.Combine(root, "repair.wav");
            File.WriteAllText(repaired, "invalid WAV before repair");
            string bad = Path.Combine(root, "invalid.flac");
            File.WriteAllText(bad, "not an audio stream");
            await AddLocal(1, repaired, "Recovered");
            await AddLocal(2, bad, "Corrupt");
            await AddLocal(3, valid, "Already analyzed");
            long originalBackoff = DateTime.UtcNow.AddHours(12).Ticks;
            await repo.SaveAsync(new() { MusicId = 2, SourceKey = bad, Fingerprint = Fingerprint(bad), RetryAfterTicks = originalBackoff });
            byte[] cached = Enumerable.Repeat((byte)61, 1536).ToArray();
            await repo.SaveAsync(new() { MusicId = 3, SourceKey = valid, Fingerprint = Fingerprint(valid), Data = cached });

            var cache = new RemoteAudioCache();
            cache.Configure(false, root, 0);
            const string remotePath = "webdav://9/private-token";
            const string remoteHref = "/hidden/file.flac?access_token=never-log-this";
            var remoteEntry = new WebDavEntry(remoteHref, "", false, new FileInfo(bad).Length, "strong-v1", null);
            Directory.CreateDirectory(WebDavCachePaths.Audio(root));
            File.Copy(bad, Path.Combine(WebDavCachePaths.Audio(root), RemoteAudioCache.GetKey(remotePath, remoteEntry) + ".audio"));
            await db.ExecuteAsync("INSERT INTO WebDavSource VALUES(9,1)");
            await db.ExecuteAsync("INSERT INTO Music(Id,SourceId,Path,Title) VALUES(4,9,?,'Remote')", remotePath);
            await db.ExecuteAsync("INSERT INTO RemoteTrack VALUES(4,9,?,?,?,'',0)", remoteHref, remoteEntry.Length, remoteEntry.ETag);
            var remote = (await repo.FindSourceAsync(4))!;
            await repo.SaveAsync(new() { MusicId = 4, SourceKey = remote.SourceKey, Fingerprint = remote.SourceKey, RetryAfterTicks = originalBackoff });

            var capturedLogs = new FailureLogger();
            var lifecycle = new AppLifecycle();
            var library = new AppViewModel();
            service = new(new(repo), cache, library, NullLogger<AudioAnalysisService>.Instance, lifecycle, capturedLogs);
            await service.StartAsync();
            await WaitAsync(() => service.Progress is { Phase: "Idle", Failed: 3, Completed: 1 });
            await WaitAsync(() => capturedLogs.Entries.Count == 1);
            Check(capturedLogs.Entries.Single().Contains("MusicId=1") &&
                (await repo.FindAsync(1)) is { Data.Length: 0, RetryAfterTicks: > 0 },
                "the worker records the broken WAV without fabricating reasons for prior failures");
            capturedLogs.Entries.Clear();
            string brokenFingerprint = Fingerprint(repaired);
            WriteWave(repaired);
            File.SetLastWriteTimeUtc(repaired, DateTime.UtcNow.AddMinutes(-5));
            Check(Fingerprint(repaired) != brokenFingerprint, "the same WAV path has a new size and timestamp after repair");

            await AddLocal(5, valid, "Never analyzed");
            string reassigned = Path.Combine(root, "different-source.wav");
            File.Copy(valid, reassigned);
            await AddLocal(6, reassigned, "Changed source");
            await repo.SaveAsync(new() { MusicId = 6, SourceKey = valid, Fingerprint = Fingerprint(valid), RetryAfterTicks = originalBackoff });
            string missing = Path.Combine(root, "offline.flac");
            await AddLocal(7, missing, "Unavailable file");
            await repo.SaveAsync(new() { MusicId = 7, SourceKey = missing, Fingerprint = "unavailable", RetryAfterTicks = originalBackoff });
            string locked = Path.Combine(root, "locked.wav");
            File.Copy(valid, locked);
            await AddLocal(8, locked, "Unavailable while locked");
            await repo.SaveAsync(new() { MusicId = 8, SourceKey = locked, Fingerprint = Fingerprint(locked), RetryAfterTicks = originalBackoff });
            using var pendingWriter = File.Open(locked, FileMode.Open, FileAccess.Write, FileShare.None);
            var candidates = await repo.ReadFailedSourcesAsync(0, DateTime.UtcNow.AddHours(24).Ticks);
            Check(candidates.Select(source => source.Id).SequenceEqual([1, 2, 4, 7, 8]),
                "SQLite pages failed, same-source metadata without the successful, new, or reassigned tracks");

            Check(await service.RetryFailedAsync(), "the enabled worker accepts a manual retry");
            Check(!await service.RetryFailedAsync(), "a concurrent request does not duplicate queued or in-flight retries");
            await WaitAsync(() => service.Progress is { RetryPending: false, Phase: "Idle" });
            await WaitAsync(() => capturedLogs.Entries.Count == 2);

            Check((await repo.FindAsync(1)) is { Data.Length: 1536 } fixedRecord &&
                fixedRecord.Fingerprint == Fingerprint(repaired) && service.Progress is { Failed: 2, Completed: 2 },
                "manual retry analyzes the repaired WAV under its current fingerprint without a library notification");
            Check((await repo.FindAsync(2)) is { Data.Length: 0, RetryAfterTicks: > 0 } failed && failed.RetryAfterTicks > originalBackoff,
                "a failed retry persists a renewed automatic backoff");
            Check((await repo.FindAsync(3))!.Data.SequenceEqual(cached) && await repo.FindAsync(5) is null &&
                (await repo.FindAsync(6))?.RetryAfterTicks == originalBackoff &&
                (await repo.FindAsync(7))?.RetryAfterTicks == originalBackoff &&
                (await repo.FindAsync(8))?.RetryAfterTicks == originalBackoff,
                "manual retry leaves successful, new, reassigned, missing, and unreadable sources untouched");
            var failures = capturedLogs.Entries.ToArray();
            Check(failures.Any(line => line.Contains("MusicId=2") && line.Contains(bad) &&
                line.Contains("open-decoder") && line.Contains("FFmpeg error")),
                "the actual worker preserves its decoding stage, file, and FFmpeg error");
            Check(failures.Any(line => line.Contains("MusicId=4") && line.Contains("SourceId=9") &&
                line.Contains("open-decoder")) && failures.All(line => !line.Contains("private-token") && !line.Contains("never-log-this")),
                "remote failures retain identifiers without URLs or credential-bearing content");
            Check(!AnalysisWorkerClient.SafeReason("https://user:secret@example.test").Contains("secret"),
                "an unexpected URL in a worker reason is omitted");
            Check(await service.RetryFailedAsync(), "a failed attempt may be explicitly retried again");
            await WaitAsync(() => service.Progress is { RetryPending: false, Phase: "Idle" });
            await WaitAsync(() => capturedLogs.Entries.Count == 4);
            Check(capturedLogs.Entries.Count == 4 && service.Progress.Failed == 2,
                "each failed attempt writes one diagnostic without counting a duplicate failure");
            const string changedTitle = "Changed while the retry runs";
            string changing = Path.Combine(root, "changing.wav");
            WriteWave(changing);
            await AddLocal(9, changing, changedTitle);
            string startingFingerprint = Fingerprint(changing);
            await repo.SaveAsync(new() { MusicId = 9, SourceKey = changing, Fingerprint = startingFingerprint, RetryAfterTicks = originalBackoff });
            bool changedDuringRetry = false;
            void MutateInput()
            {
                if (changedDuringRetry || service.Progress is not { Running: true, Phase: "Retrying", CurrentTitle: changedTitle }) return;
                // The retry has captured the initial file revision, but has not yet handed the path to the worker.
                changedDuringRetry = true;
                WriteWave(changing, 48_000);
                File.SetLastWriteTimeUtc(changing, DateTime.UtcNow.AddMinutes(-10));
            }
            service.Changed += MutateInput;
            Check(await service.RetryFailedAsync(), "the next retry begins with its own file revision snapshot");
            await WaitAsync(() => service.Progress is { RetryPending: false, Phase: "Idle" });
            service.Changed -= MutateInput;
            Check(changedDuringRetry && Fingerprint(changing) != startingFingerprint &&
                (await repo.FindAsync(9)) is { Data.Length: 0 } discarded && discarded.Fingerprint == startingFingerprint,
                "a file modified after capture cannot save new features under the old fingerprint");
            await WaitAsync(() => capturedLogs.Entries.Count == 6);

            bool queuedDuringNormal = false;
            bool duplicateNormalJob = false;
            void QueueDuringNormal()
            {
                if (service.Progress is not { Running: true, CurrentTitle: changedTitle }) return;
                if (service.Progress.Phase == "Retrying") duplicateNormalJob = true;
                else if (service.Progress.Phase == "Running" && !queuedDuringNormal)
                    queuedDuringNormal = service.RetryFailedAsync().GetAwaiter().GetResult();
            }
            service.Changed += QueueDuringNormal;
            library.Notify();
            await WaitAsync(() => queuedDuringNormal && service.Progress is { RetryPending: false, Phase: "Idle" });
            service.Changed -= QueueDuringNormal;
            Check(!duplicateNormalJob && (await repo.FindAsync(9))?.Fingerprint == Fingerprint(changing),
                "a retry queued during a normal scan does not reprocess its newly successful track");
            Check((await repo.FindAsync(5))?.Data.Length == 1536 && (await repo.FindAsync(6))?.Data.Length == 1536,
                "normal source changes still process new and reassigned files");
            await WaitAsync(() => capturedLogs.Entries.Count == 8);

            var staleCandidate = (await repo.ReadFailedSourcesAsync(0, DateTime.UtcNow.AddHours(24).Ticks)).Single(source => source.Id == 2);
            var concurrentSuccess = new AnalysisRecord { MusicId = 2, SourceKey = bad, Fingerprint = Fingerprint(bad), Data = cached };
            await repo.SaveAsync(concurrentSuccess);
            var delayedFailure = new AnalysisRecord { MusicId = 2, SourceKey = bad, Fingerprint = Fingerprint(bad), RetryAfterTicks = originalBackoff };
            Check(!await repo.SaveIfCurrentAsync(delayedFailure, repo.CacheRevision, staleCandidate) &&
                (await repo.FindAsync(2))!.Data.SequenceEqual(cached), "a stale retry cannot overwrite a later successful row");
            pendingWriter.Dispose();

            var unreliableLogger = new FailureLogger { FailNext = true };
            var writer = new AudioAnalysisFailureLog(unreliableLogger);
            Task drain = Task.Run(writer.DrainAsync);
            writer.Record(null, "worker-start", "Windows error 2");
            writer.Record(null, "worker-exit", "Worker exited before replying. Exit code 5");
            writer.Complete();
            await drain;
            Check(unreliableLogger.Entries.TryDequeue(out string? nextLog) && nextLog.Contains("worker-exit") &&
                unreliableLogger.Entries.IsEmpty, "a failed log write does not block the next asynchronous diagnostic");

            await service.SetEnabledAsync(false);
            Check(!await service.RetryFailedAsync() && capturedLogs.Entries.Count == 8, "disabled analysis cannot enqueue or log a new failure");
        }
        finally
        {
            if (service is not null) await service.StopAsync();
            await db.CloseAsync();
            Directory.Delete(root, recursive: true);
        }
        Console.WriteLine($"Analysis retry regression: {checks} checks passed.");

        async Task AddLocal(int id, string path, string title) =>
            await db.ExecuteAsync("INSERT INTO Music(Id,SourceId,Path,Title) VALUES(?,0,?,?)", id, path, title);
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
            Console.WriteLine("PASS " + message);
        }
    }

    private static string Fingerprint(string path)
    {
        var info = new FileInfo(path);
        return string.Concat(path, "\u001f", info.Length, "\u001f", info.LastWriteTimeUtc.Ticks);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var time = Stopwatch.StartNew();
        while (!condition())
        {
            if (time.Elapsed >= TimeSpan.FromSeconds(30)) throw new TimeoutException("Analysis did not reach the expected state.");
            await Task.Delay(30);
        }
    }

    private static void WriteWave(string path, int frames = 64_000)
    {
        using var writer = new BinaryWriter(File.Create(path));
        const int rate = 32000;
        writer.Write("RIFF"u8); writer.Write(36 + frames * 2); writer.Write("WAVEfmt "u8); writer.Write(16);
        writer.Write((short)1); writer.Write((short)1); writer.Write(rate); writer.Write(rate * 2);
        writer.Write((short)2); writer.Write((short)16); writer.Write("data"u8); writer.Write(frames * 2);
        for (int i = 0; i < frames; i++) writer.Write((short)(Math.Sin(i * Math.PI * 880 / rate) * 12000));
    }

    private sealed class FailureLogger : ILogger<AudioAnalysisFailureLog>
    {
        public ConcurrentQueue<string> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public bool FailNext { get; set; }
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new IOException("simulated failing sink");
            }
            Entries.Enqueue(formatter(state, exception));
        }
    }
}
