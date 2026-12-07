#if !LEGACY_PLAYBACK
using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.ViewModel;

internal static partial class PlaybackCheckpointRegression
{
    private static async Task CheckQueueReconcileAsync(string root)
    {
        const int count = 100_000;
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "PlayState.json");
        var source = Enumerable.Range(1, count).Select(id => new Music { Id = id, SongId = id }).ToArray();
        var queue = new PlaybackQueueState();
        queue.Replace(new(source));
        queue.SelectEntry(queue.EntryIdAt(0), source[0]);
        var database = new MusicDatabaseService(path, new SavePlayState()) { IsStartupPlaybackRestored = true };
        var app = new AppViewModel(queue) { CurrentPlayingMusic = source[0] };
        using var logs = LoggerFactory.Create(builder => builder.AddSimpleConsole());
        var persistence = new PlaybackStatePersistence(database, app, logs.CreateLogger<PlaybackStatePersistence>());
        var window = new MainWindow();
        var reader = new PlaybackCheckpointStore(path);
        DateTime observedWrite = default;
        persistence.InitializeSelection();
        persistence.RequestCheckpoint(window);
        var first = await WaitState(state => state.QueueMusicIds?.Length == count);
        byte[] firstFile = File.ReadAllBytes(path);
        string property = typeof(PlaybackQueueState).GetProperty("PersistenceVersion", BindingFlags.Instance | BindingFlags.NonPublic)
            is null ? nameof(PlaybackQueueState.Version) : "PersistenceVersion";
        int writes = 0;
        long captureBytes = 0;
        double captureMs = 0;
        queue.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != property) return;
            writes++;
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            persistence.RequestCheckpoint(window);
            captureMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            captureBytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
        };
        var catalogue = source.ToDictionary(m => m.Id);
        catalogue.Add(count + 1, new Music { Id = count + 1, SongId = count + 1 });
        byte[]? changedFile = null;
        var series = new List<double>();
        long totalBytes = 0;
        for (int i = 0; i < 5; i++)
        {
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            queue.ReconcileLibrary(catalogue, source[0]);
            series.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            totalBytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
            if (property == nameof(PlaybackQueueState.Version))
            {
                Check(writes == i + 1, "baseline publishes an order change for each unchanged reconciliation");
                var written = await WaitState(state => state.QueueCheckpointId != first.QueueCheckpointId);
                first = written;
                changedFile = File.ReadAllBytes(path);
            }
        }
        Console.WriteLine($"{property}: {writes} reconciliation write requests. Main size {firstFile.Length:N0} B. " +
            $"Reconcile/capture allocated {totalBytes / 5:N0} B average, capture allocated {captureBytes / 5:N0} B average. " +
            $"Reconcile/capture timings {string.Join(", ", series.Select(value => value.ToString("F2")))} ms, capture average {captureMs / 5:F2} ms.");
        Check(property == nameof(PlaybackQueueState.Version) ? changedFile is not null && writes == 5 :
            writes == 0 && File.ReadAllBytes(path).SequenceEqual(firstFile), "unrelated library insertion preserves the same queue content");

        if (property != nameof(PlaybackQueueState.Version))
        {
            catalogue[2] = new Music { Id = 2, SongId = 2 };
            queue.ReconcileLibrary(catalogue, source[0]);
            Check(writes == 0 && ReferenceEquals(queue.Sequential[1], catalogue[2]), "metadata replacement updates the UI queue without changing its checkpoint");
            source[^1].Id = count + 2;
            catalogue.Add(count + 2, source[^1]);
            queue.ReconcileLibrary(catalogue, source[0]);
            var changedId = await WaitState(state => state.QueueMusicIds?[^1] == count + 2);
            Check(writes == 1 && changedId.QueueCheckpointId != first.QueueCheckpointId, "in-place music ID change invalidates the persisted queue");
            queue.SetRequestedVersion(queue.SequentialEntryIdAt(4), 0);
            Check(writes == 1, "the same fixed version does not request a full write");
            queue.SetRequestedVersion(queue.SequentialEntryIdAt(4), 5);
            await WaitState(state => state.QueueRequestedVersionIds?[4] == 5);
            queue.SetRequestedVersion(queue.SequentialEntryIdAt(4), 0);
            await WaitState(state => state.QueueRequestedVersionIds?[4] == 0);
            queue.BeginReorder();
            queue.Playing.Move(1, 3);
            queue.EndReorder();
            await WaitState(state => state.QueueMusicIds?[3] == 2 && state.QueueOrderIds?[3] == 2);
            queue.Replace(new());
            await WaitState(state => state.QueueMusicIds?.Length == 0 && state.CurrentQueueEntryId == 0);
            Check(writes == 5, "pin, unpin, drag, and clear each write once with their changed identity");
        }
        await persistence.SaveAsync(window);

        async Task<SavePlayState> WaitState(Func<SavePlayState, bool> predicate)
        {
            long start = Stopwatch.GetTimestamp();
            do
            {
                // Observe the rename before opening a large checkpoint on Windows.
                var written = File.GetLastWriteTimeUtc(path);
                if (File.Exists(path) && written != observedWrite && !File.Exists(path + ".tmp"))
                {
                    observedWrite = written;
                    if (reader.Read() is { } state && predicate(state)) return state;
                }
                await Task.Delay(20);
            }
            while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(6));
            throw new TimeoutException("The expected checkpoint was not written");
        }
    }
}
#endif
