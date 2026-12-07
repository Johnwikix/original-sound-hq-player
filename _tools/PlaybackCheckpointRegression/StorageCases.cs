#if !LEGACY_PLAYBACK
using System.Diagnostics;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;

internal static partial class PlaybackCheckpointRegression
{
    private static async Task RunStorageCasesAsync(string root)
    {
        string path = Path.Combine(NewCase(root, "generation"), "PlayState.json");
        var store = new PlaybackCheckpointStore(path);
        var generation = Guid.NewGuid();
        var old = Checkpoint(generation, 41, 70, [41, 4, 41]);
        store.Write(old);
        store.Write(Checkpoint(generation, 41, 98, [41, 4, 41], entry: 3));
        byte[] stalePosition = File.ReadAllBytes(path + ".state");
        Check(store.Read() is { CurrentQueueEntryId: 3, Volume: 98, QueueMusicIds: [41, 4, 41] },
            "scalar checkpoint updates selection between duplicate occurrences while keeping its queue");
        store.Write(Checkpoint(Guid.NewGuid(), 8, 70, [8]));
        File.WriteAllBytes(path + ".state", stalePosition);
        Check(store.Read() is { LastPlayedMusicId: 8, Volume: 70, QueueMusicIds: [8] },
            "a previous queue generation's state file cannot replace a new queue after interruption");
        int corruptReads = 0;
        File.WriteAllText(path + ".state", "{");
        Check(store.Read((file, _) => { if (file == path + ".state") corruptReads++; }) is { LastPlayedMusicId: 8 } && corruptReads == 1,
            "corrupt sidecar falls back to the complete main checkpoint");

        old.QueueEntryIds = [11, 12, 13];
        old.QueueOrderIds = [12, 13, 11];
        old.CurrentQueueEntryId = 12;
        old.QueueRequestedVersionIds = [41, 4, 41];
        old.QueueSourceScopes = [2, 1, 3];
        old.QueuePlaylistEntryIds = [51, 52, 53];
        PlaybackCheckpointStore.PruneMissingEntries(old, id => id == 41);
        Check(old is { QueueMusicIds: [41, 41], QueueEntryIds: [11, 13], QueueOrderIds: [13, 11],
            QueueRequestedVersionIds: [41, 41], QueueSourceScopes: [2, 3], QueuePlaylistEntryIds: [51, 53],
            CurrentQueueEntryId: 0 }, "deleted current row is pruned without misaligning duplicate occurrences or pins");

        CheckLegacySidecar(NewCase(root, "legacy-sidecar"));
        await CheckWriterAsync(NewCase(root, "writer"));
        await CheckRetryAsync(NewCase(root, "retry"));
        CheckLargeQueue(NewCase(root, "large"));
    }

    private static void CheckLegacySidecar(string root)
    {
        string path = Path.Combine(root, "PlayState.json");
        Guid generation = Guid.NewGuid();
        string legacyMain = $$"""
            { "SchemaVersion": 2, "QueueCheckpointId": "{{generation}}", "QueueMusicIds": [41, 41], "QueueEntryIds": [71, 72],
              "QueueOrderIds": [72, 71], "QueueRequestedVersionIds": [41, 41], "LastPlayedMusicId": 41,
              "CurrentQueueEntryId": 71, "Volume": 60, "PositionMs": 15230 }
            """;
        string legacySidecar = $$"""
            { "SchemaVersion": 2, "QueueCheckpointId": "{{generation}}", "LastPlayedMusicId": 43,
              "CurrentQueueEntryId": 72, "Volume": 71, "SortOrder": "Artist", "PositionMs": 30988 }
            """;
        File.WriteAllText(path, legacyMain);
        File.WriteAllText(path + ".position", legacySidecar);
        var store = new PlaybackCheckpointStore(path);
        var restored = store.Read();
        Check(restored is { LastPlayedMusicId: 43, CurrentQueueEntryId: 72, Volume: 71, SortOrder: "Artist",
            QueueMusicIds: [41, 41], QueueOrderIds: [72, 71], QueueRequestedVersionIds: [41, 41] },
            "legacy position files still restore their current song, queue entry, ordering, pins and preferences");
        restored!.Volume = 73;
        store.Write(restored);
        Check(store.Read() is { Volume: 73 } && File.ReadAllText(path + ".position") == legacySidecar &&
            File.ReadAllText(path) == legacyMain && !File.ReadAllText(path + ".state").Contains("PositionMs", StringComparison.Ordinal),
            "new scalar state takes precedence and contains no position while leaving legacy files intact");
    }

    private static async Task CheckWriterAsync(string root)
    {
        var store = new PlaybackCheckpointStore(Path.Combine(root, "PlayState.json"));
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var writes = new List<int?>();
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new PlaybackCheckpointWriter(snapshot =>
        {
            writes.Add(snapshot.LastPlayedMusicId);
            if (writes.Count == 1)
            {
                started.Set();
                if (!release.Wait(ChildTimeout)) throw new TimeoutException("Initial test write was never released");
            }
            store.Write(snapshot);
        }, ex => failed.TrySetResult(ex));
        writer.Request(Checkpoint(Guid.NewGuid(), 1, 25, [1]));
        Task finished;
        try
        {
            Check(started.Wait(ChildTimeout), "blocked write entered the single consumer");
            for (int id = 2; id <= 101; id++) writer.Request(Checkpoint(Guid.NewGuid(), id, id * 3, [id]));
            finished = writer.FinishAsync(Checkpoint(Guid.NewGuid(), null, 0, []));
            writer.Request(Checkpoint(Guid.NewGuid(), 102, 306, [102]));
        }
        finally { release.Set(); }
        await finished.WaitAsync(ChildTimeout);
        if (failed.Task.IsCompleted) throw new InvalidOperationException("Writer unexpectedly failed", await failed.Task);
        Check(writes.SequenceEqual(new int?[] { 1, null }) &&
            store.Read() is { LastPlayedMusicId: null, QueueMusicIds: [], Volume: 0 },
            "100 pending rapid changes coalesce, and graceful final empty queue is durable before return");
    }

    private static async Task CheckRetryAsync(string root)
    {
        string path = Path.Combine(root, "PlayState.json");
        var store = new PlaybackCheckpointStore(path);
        Guid originalId = Guid.NewGuid();
        store.Write(Checkpoint(originalId, 17, 63, [17]));
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new PlaybackCheckpointWriter(store.Write, ex => failed.TrySetResult(ex));
        using (FileStream blocked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            writer.Request(Checkpoint(Guid.NewGuid(), 87, 92, [87]));
            Exception failure = await failed.Task.WaitAsync(ChildTimeout);
            Check(failure is IOException or UnauthorizedAccessException &&
                store.Read() is { LastPlayedMusicId: 17, Volume: 63 },
                "actual Windows rename failure preserves the prior durable checkpoint");
        }
        await writer.FinishAsync(null).WaitAsync(ChildTimeout);
        Check(store.Read() is { LastPlayedMusicId: 87, Volume: 92 } && !File.Exists(path + ".tmp"),
            "a failed checkpoint automatically retries after the file becomes writable");
    }

    private static void CheckLargeQueue(string root)
    {
        const int entries = 32_768;
        string path = Path.Combine(root, "PlayState.json");
        var store = new PlaybackCheckpointStore(path);
        var generation = Guid.NewGuid();
        var snapshot = Checkpoint(generation, 1, 0, Enumerable.Range(1, entries).ToArray());
        snapshot.QueueEntryIds = Enumerable.Range(1, entries).Select(i => (long)i).ToArray();
        snapshot.QueueOrderIds = snapshot.QueueEntryIds.Reverse().ToArray();
        snapshot.QueueRequestedVersionIds = new int[entries];
        snapshot.QueueSourceScopes = new int[entries];
        snapshot.QueuePlaylistEntryIds = new int[entries];
        store.Write(snapshot);
        byte[] main = File.ReadAllBytes(path);
        var stamp = File.GetLastWriteTimeUtc(path);
        for (int i = 1; i <= 12; i++)
        {
            snapshot.Volume = i;
            store.Write(snapshot);
        }
        long scalarBytes = new FileInfo(path + ".state").Length;
        Check(File.GetLastWriteTimeUtc(path) == stamp && File.ReadAllBytes(path).SequenceEqual(main) &&
            scalarBytes < 2_048 && store.Read() is { Volume: 12, QueueMusicIds.Length: entries },
            $"{entries} entries: 12 preference saves left the {main.Length}-byte main file unchanged and wrote a {scalarBytes}-byte sidecar");
    }

    private static SavePlayState Checkpoint(Guid generation, int? song, double volume, int[] queue, long entry = 1) => new()
    {
        SchemaVersion = PlaybackCheckpointStore.SchemaVersion, QueueCheckpointId = generation,
        LastPlayedMusicId = song, Volume = volume, QueueMusicIds = queue,
        CurrentQueueEntryId = queue.Length > 0 ? entry : 0
    };
}
#endif
