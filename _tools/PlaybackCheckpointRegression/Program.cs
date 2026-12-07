using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.State;
using static WinUIMusicPlayer.Utils.ToolUtils;

internal static partial class PlaybackCheckpointRegression
{
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan SteadyPlaybackTimeout = TimeSpan.FromSeconds(50);

    private static async Task<int> Main(string[] args)
    {
#if !LEGACY_PLAYBACK
        if (args is ["--queue-reconcile", var benchRoot])
        {
            await CheckQueueReconcileAsync(benchRoot);
            return 0;
        }
#endif
        if (args is ["--native", var player, var libraries, var nativeOutput, var nativeCase])
            return RunNative(player, libraries, nativeOutput, nativeCase);
        if (args is ["--child", var root, var nonce, var scenario])
        {
            await RunChildAsync(root, nonce, scenario);
            return 0;
        }
        if (args is not [var output])
            throw new ArgumentException("Pass an isolated output directory.");

        string parent = Path.GetFullPath(output);
        string directory = Directory.CreateDirectory(Path.Combine(parent,
            "playback-checkpoint-regression-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string hard = NewCase(directory, "hard");
            await RunScenarioAsync(hard, "seed", kill: false);
            string seed = await ReadFreshAsync(hard);
            Check(seed == "1|1,2|0,0|1,2|1|50|DefaultOrder", "graceful exit seeded the initial song and queue");

            await RunScenarioAsync(hard, "playing", kill: true);
            string recovered = await ReadFreshAsync(hard);
            Console.WriteLine("Fresh process restored " + recovered +
                " (track | queue | pinned versions | play order | selected entry | volume | sort)");
            const string expected = "3|3,2,3|3,0,3|119,117,118|119|50|DefaultOrder";
            Check(recovered == expected, "hard termination restores the confirmed track, duplicate occurrence, order, and pins");
#if !LEGACY_PLAYBACK
            await RunScenarioAsync(hard, "initializing", kill: false);
            Check(await ReadFreshAsync(hard) == expected, "exiting before startup restoration preserves the last ready checkpoint");
            await RunScenarioAsync(hard, "state-edits", kill: true);
            Check(await ReadFreshAsync(hard) == "3|3,2,3|3,0,3|117,118,119|119|71|Artist",
                "actual queue reorder and updated preferences survive external termination");
            await RunStorageCasesAsync(directory);
#endif
            return 0;
        }
        finally
        {
            var actual = new DirectoryInfo(directory);
            if (actual.Parent is null ||
                !string.Equals(Path.TrimEndingDirectorySeparator(actual.Parent.FullName), Path.TrimEndingDirectorySeparator(parent),
                    StringComparison.OrdinalIgnoreCase) ||
                !actual.Name.StartsWith("playback-checkpoint-regression-", StringComparison.Ordinal))
                throw new InvalidOperationException("Invalid test artifact directory");
            if (actual.Exists) actual.Delete(recursive: true);
        }
    }

    private static async Task RunScenarioAsync(string root, string scenario, bool kill)
    {
        string nonce = Guid.NewGuid().ToString("N");
        using var child = StartChild(root, nonce, scenario);
        try
        {
            string result = await ReceiveAsync(child, nonce, "READY", scenario == "playing" ? SteadyPlaybackTimeout : null);
            if (result.Length > 0) Console.WriteLine(result);
            if (kill)
            {
                Check(!child.HasExited, "the exact fixture child is still running before hard termination");
                // Process is the handle returned by StartChild. The nonce and PID were checked in ReceiveAsync.
                child.Kill();
            }
            else
            {
                await child.StandardInput.WriteLineAsync("exit");
                await child.StandardInput.FlushAsync();
            }
            await child.WaitForExitAsync().WaitAsync(ChildTimeout);
            if (!kill && child.ExitCode != 0) throw new InvalidOperationException(await child.StandardError.ReadToEndAsync());
            if (kill) Check(child.ExitCode != 0, "hard termination did not run normal exit");
        }
        finally
        {
            if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync().WaitAsync(ChildTimeout); }
        }
    }

    private static async Task<string> ReadFreshAsync(string root)
    {
        string nonce = Guid.NewGuid().ToString("N");
        using var child = StartChild(root, nonce, "read");
        try
        {
            string line = await ReceiveAsync(child, nonce, "RESTORED");
            await child.WaitForExitAsync().WaitAsync(ChildTimeout);
            if (child.ExitCode != 0) throw new InvalidOperationException(await child.StandardError.ReadToEndAsync());
            return line;
        }
        finally
        {
            if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync().WaitAsync(ChildTimeout); }
        }
    }

    private static Process StartChild(string root, string nonce, string scenario)
    {
        string host = Environment.ProcessPath ?? throw new InvalidOperationException("Process host path is unavailable");
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(host), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("--child");
        start.ArgumentList.Add(root);
        start.ArgumentList.Add(nonce);
        start.ArgumentList.Add(scenario);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not launch the probe child");
    }

    private static async Task<string> ReceiveAsync(Process child, string nonce, string signal, TimeSpan? timeout = null)
    {
        string? line = await child.StandardOutput.ReadLineAsync().WaitAsync(timeout ?? ChildTimeout);
        if (line is null) throw new InvalidOperationException(await child.StandardError.ReadToEndAsync().WaitAsync(ChildTimeout));
        string prefix = $"{nonce}|{child.Id}|{signal}|";
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected child identity or signal: " + line);
        return line[prefix.Length..];
    }

    private static async Task RunChildAsync(string root, string nonce, string scenario)
    {
        var db = new SQLiteAsyncConnection(Path.Combine(root, "fixture-library.db"));
        await db.CreateTableAsync<Music>();
        await db.CreateTableAsync<LastPlayListState>();
        if (await db.Table<Music>().CountAsync() == 0)
            await db.InsertAllAsync(new[]
            {
                new Music { Id = 1, SongId = 10, Path = Path.Combine(root, "first.wav") },
                new Music { Id = 2, SongId = 20, Path = Path.Combine(root, "second.wav") },
                new Music { Id = 3, SongId = 10, Path = Path.Combine(root, "alternate.wav") }
            });
        var songs = (await db.Table<Music>().ToListAsync()).ToDictionary(song => song.Id);
        string path = Path.Combine(root, "PlayState.json");
        var queue = new PlaybackQueueState();
#if LEGACY_PLAYBACK
        var database = new MusicDatabaseService(db, path, NullLogger<MusicDatabaseService>.Instance);
        var state = await database.GetPlayState() ?? new SavePlayState();
        queue.Mode = state.PlayMode;
        queue.Replace(new(await database.LoadPlayList(songs.Values)));
        RestoreEntries(queue, state);
#else
        var store = new PlaybackCheckpointStore(path);
        var state = store.Read() ?? new SavePlayState();
        var database = new MusicDatabaseService(path, state);
        queue.Mode = state.PlayMode;
        queue.Replace(new((state.QueueMusicIds ?? []).Where(songs.ContainsKey).Select(id => songs[id])));
        RestoreEntries(queue, state);
#endif
        int? currentId = state.LastPlayedMusicId;
        if (scenario == "read")
        {
            WriteSignal("RESTORED", $"{currentId}|{string.Join(',', queue.CaptureMusicIds())}|" +
                $"{string.Join(',', queue.CaptureRequestedVersions())}|{string.Join(',', queue.CaptureOrderIds())}|{queue.CurrentEntryId}|{state.Volume}|{state.SortOrder}");
            await db.CloseAsync();
            return;
        }

        var lifecycle = new AppLifecycle();
        lifecycle.TransitionTo(AppPhase.Initializing);
        if (scenario != "initializing") lifecycle.TransitionTo(AppPhase.Ready);
        var shutdown = new ShutdownCoordinator(lifecycle, NullLogger<ShutdownCoordinator>.Instance);

        if (scenario == "seed")
        {
            queue.Replace(new([songs[1], songs[2]]));
            queue.SelectEntry(queue.EntryIdAt(0), songs[1]);
            currentId = 1;
        }
        else if (scenario == "playing")
        {
            queue.Mode = PlayMode.RandomLoop;
            queue.Replace(new([songs[3], songs[2], songs[3]]));
            queue.RestoreEntries([117, 118, 119], [119, 117, 118], [3, 2, 3], 119,
                [3, 0, 3], [0, -1, 0], playlistEntries: [91, 0, 92]);
            currentId = 3;
        }
        else if (scenario is not ("state-edits" or "initializing")) throw new InvalidOperationException("Unknown test scenario " + scenario);

        var app = new WinUIMusicPlayer.ViewModel.AppViewModel(queue)
        {
            CurrentPlayingMusic = currentId is int selected && songs.TryGetValue(selected, out var song) ? song : null,
            Volume = state.Volume,
            SelectedSortOption = new(state.SortOrder)
        };
        var persistence = new PlaybackStatePersistence(database, app, NullLogger<PlaybackStatePersistence>.Instance);
        var window = new WinUIMusicPlayer.MainWindow();
        string result = "";
#if LEGACY_PLAYBACK
        shutdown.RegisterSave(() => persistence.SaveAsync(window));
#else
        database.IsStartupPlaybackRestored = scenario != "initializing";
        shutdown.RegisterSave(() => persistence.SaveAsync(window));
        if (scenario != "playing") persistence.InitializeSelection();
        if (scenario == "playing")
        {
            persistence.RequestCheckpoint(window);
            await WaitForCheckpointAsync(snapshot => snapshot is { LastPlayedMusicId: 1, QueueMusicIds: [3, 2, 3] });
            persistence.ConfirmSelection(window, app.CurrentPlayingMusic!);
            await WaitForCheckpointAsync(snapshot => snapshot is { LastPlayedMusicId: 3, CurrentQueueEntryId: 119 });

            string statePath = path + ".state";
            byte[] queueBytes = CheckpointBytes(path);
            byte[] stateBytes = CheckpointBytes(statePath);
            DateTime queueStamp = File.GetLastWriteTimeUtc(path);
            DateTime stateStamp = File.GetLastWriteTimeUtc(statePath);
            await Task.Delay(TimeSpan.FromSeconds(32));
            if (!File.ReadAllBytes(path).SequenceEqual(queueBytes) || !File.ReadAllBytes(statePath).SequenceEqual(stateBytes) ||
                File.GetLastWriteTimeUtc(path) != queueStamp || File.GetLastWriteTimeUtc(statePath) != stateStamp ||
                File.Exists(path + ".position"))
                throw new InvalidOperationException("Playback state unexpectedly wrote during the steady period");

            // The parent terminates the fixture here, after the confirmed state is visible, without a final flush.
            result = "Confirmed selection wrote immediately. No state or progress writes during 32 seconds of steady playback.";
        }
        else if (scenario == "state-edits")
        {
            queue.BeginReorder();
            queue.Playing.Move(0, 2);
            queue.EndReorder();
            persistence.RequestCheckpoint(window);
            await WaitForCheckpointAsync(snapshot => snapshot is { QueueOrderIds: [117, 118, 119] });
            app.Volume = 71;
            app.SelectedSortOption = new("Artist");
            persistence.RequestCheckpoint(window);
            await WaitForCheckpointAsync(snapshot => snapshot is { QueueOrderIds: [117, 118, 119], Volume: 71, SortOrder: "Artist" });
            CheckpointBytes(path);
            CheckpointBytes(path + ".state");
        }
        else if (scenario == "initializing")
            persistence.RequestCheckpoint(window);

        static byte[] CheckpointBytes(string checkpoint)
        {
            byte[] bytes = File.ReadAllBytes(checkpoint);
            using var json = System.Text.Json.JsonDocument.Parse(bytes);
            if (json.RootElement.TryGetProperty("PositionMs", out _))
                throw new InvalidOperationException("A new playback snapshot contains a persisted position");
            return bytes;
        }

        async Task WaitForCheckpointAsync(Func<SavePlayState?, bool> ready)
        {
            // The parent may kill this process after durable state is observed. Never drain the writer here.
            var deadline = Stopwatch.StartNew();
            var reader = new PlaybackCheckpointStore(path);
            while (!ready(reader.Read()))
            {
                if (deadline.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException("Live checkpoint did not reach disk");
                await Task.Delay(10);
            }
        }
#endif
        WriteSignal("READY", result);
        if (await Console.In.ReadLineAsync() != "exit") throw new InvalidOperationException("Unexpected probe command");
        await shutdown.ShutdownAsync();
        await db.CloseAsync();

        void WriteSignal(string signal, string data) => Console.WriteLine($"{nonce}|{Environment.ProcessId}|{signal}|{data}");
    }

    private static void RestoreEntries(PlaybackQueueState queue, SavePlayState state) => queue.RestoreEntries(
        state.QueueEntryIds, state.QueueOrderIds, state.QueueMusicIds, state.CurrentQueueEntryId,
        state.QueueRequestedVersionIds, state.QueueSourceScopes, legacyExact: state.SchemaVersion == 0,
        playlistEntries: state.QueuePlaylistEntryIds);

    private static string NewCase(string parent, string name) => Directory.CreateDirectory(Path.Combine(parent, name)).FullName;

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + description);
        Console.WriteLine("PASS: " + description);
    }
}
