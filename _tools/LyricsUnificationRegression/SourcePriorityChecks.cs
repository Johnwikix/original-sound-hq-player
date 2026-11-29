using Microsoft.Extensions.Logging.Abstractions;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Lyrics;

internal static class SourcePriorityChecks
{
    public static async Task RunAsync(LyricsParser parser, Action<bool, string> check)
    {
        string folder = Path.Combine(Path.GetTempPath(), "lyrics-priority-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var db = new SQLiteAsyncConnection(Path.Combine(folder, "test.db"));
        string previousOrder = AppSettings.LocalLyricsFormatOrder;
        string previousPriority = AppSettings.LyricsSourceOrder;
        bool previousAuto = AppSettings.IsAutoLyricsEnabled;
        try
        {
            await db.ExecuteAsync("CREATE TABLE Music(Id INTEGER PRIMARY KEY)");
            await db.ExecuteAsync("INSERT INTO Music(Id) VALUES(1)");
            await db.CreateTableAsync<MusicLyrics>();
            var database = new MusicDatabaseService(db, parser);
            await database.Lyrics.InitializeAsync();
            database.RemoteSources[1] = new WebDavSource { Id = 1, Kind = RemoteSourceKind.WebDav };
            var online = new LyricsOnlineSearch { Handler = (_, _, _) => Task.FromResult<LyricsDocument?>(parser.Import("[00:01.000]online")) };
            var remote = new WebDavLibraryService { Result = parser.Import("[00:01.000]remote") };
            var resolver = new LyricsRefreshService(database, parser, online, remote, NullLogger<LyricsRefreshService>.Instance);
            var music = new Music { Id = 1, Path = Path.Combine(folder, "track.flac") };
            string sidecar = Path.ChangeExtension(music.Path, ".lrc");
            await File.WriteAllTextAsync(sidecar, "[00:01.000]file");
            AppSettings.LocalLyricsFormatOrder = LyricsFilePolicy.DefaultOrder;
            AppSettings.IsAutoLyricsEnabled = true;

            async Task Store(LyricsDocument document, string kind = "User", string key = "")
            {
                var snapshot = await database.Lyrics.GetAsync(1);
                check(await database.Lyrics.SaveAsync(1, document, snapshot.Revision, kind, key), "priority fixture commits database revision");
            }
            async Task<string> Resolve(Music track)
            {
                var lines = await resolver.SetLyrics(track, default);
                return lines.Count == 0 ? "" : string.Concat(lines[0].Words.Select(word => word.Word));
            }

            await Store(parser.Import("[00:01.000]database"));
            AppSettings.LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
            check(await Resolve(music) == "file", "files first selects sidecar over user database lyrics");
            AppSettings.LyricsSourceOrder = LyricsSourcePriority.LegacyDatabaseFirstOrder;
            check(await Resolve(music) == "database", "database first selects user database lyrics over sidecar");
            await Store(new(new("invalid untimed content", LyricsFormat.Unknown), null), "Embedded");
            check(await Resolve(music) == "file", "invalid database lyrics fall back to files");
            await Store(LyricsDocument.Empty, "Online");
            check(await Resolve(music) == "file" && online.Calls == 0, "empty database falls back to file before searching online");
            await Store(parser.Import("[00:01.000]database"));
            AppSettings.LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
            await File.WriteAllTextAsync(sidecar, "invalid file");
            check(await Resolve(music) == "database", "invalid file falls back to database");
            await File.WriteAllTextAsync(sidecar, "[00:01.000]locked file");
            using (File.Open(sidecar, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                check(await Resolve(music) == "database", "a locked sidecar falls back to database");
            File.Delete(sidecar);
            check(await Resolve(music) == "database", "missing file falls back to database");

            music.CuePath = Path.Combine(folder, "image.cue");
            music.CueTrackNo = 2;
            await File.WriteAllTextAsync(sidecar, "[00:01.000]whole");
            await File.WriteAllTextAsync(Path.ChangeExtension(LyricsFilePolicy.SidecarBase(music), ".lrc"), "[00:01.000]segment");
            check(await Resolve(music) == "segment", "CUE child selects its own lyrics over the shared image sidecar");
            music.CuePath = Path.Combine(folder, "other.cue");
            check(await Resolve(music) == "database", "Other sheets with the same track number and title have independent sidecars");
            music.CuePath = Path.Combine(folder, "image.cue");
            music.CueTrackNo = 3;
            check(await Resolve(music) == "database", "CUE sibling does not inherit image or other track lyrics");
            music.CueTrackNo = 0;
            File.Delete(sidecar);

            music.SourceId = 1;
            AppSettings.LyricsSourceOrder = LyricsSourcePriority.LegacyDatabaseFirstOrder;
            int published = 0;
            await resolver.SetLyrics(music, default, _ => published++);
            check(remote.Calls == 0 && published == 0, "database first skips remote IO and temporary cached publication");
            AppSettings.LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
            var remoteDisplay = await resolver.SetLyrics(music, default, _ => published++);
            check(remote.Calls == 1 && published == 1 && remote.LastOrder == LyricsFilePolicy.DefaultOrder &&
                remoteDisplay[0].Words[0].Word == "remote", "files first publishes cached preview then asynchronously resolves remote sidecar with format order");
            check((await database.Lyrics.GetAsync(1)).Document.Original.Content.Contains("database"), "remote sidecar cannot overwrite user database edits");
            await Store(LyricsDocument.Empty, "Embedded");
            AppSettings.LyricsSourceOrder = LyricsSourcePriority.LegacyDatabaseFirstOrder;
            check(await Resolve(music) == "remote" && remote.Calls == 2, "database first falls back to remote when empty");
            check((await database.Lyrics.GetAsync(1)).SourceKind == "RemoteSidecar", "remote fallback retains conditional caching");
            remote.Result = null;
            AppSettings.LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
            check(await Resolve(music) == "remote", "missing remote sidecar falls back to database");
            await Store(LyricsDocument.Empty);
            foreach (string sourceOrder in new[] { LyricsSourcePriority.DefaultOrder, LyricsSourcePriority.LegacyDatabaseFirstOrder })
            {
                AppSettings.LyricsSourceOrder = sourceOrder;
                check(await Resolve(music) == "" && online.Calls == 0, "user clear suppresses automatic search under both source orders");
            }
            await Store(LyricsDocument.Empty, "Embedded");
            check(await Resolve(music) == "online" && online.Calls == 1, "both unavailable sources fall back to online search");

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            remote.Handler = async token =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return null;
            };
            AppSettings.LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
            using var cancelled = new CancellationTokenSource();
            Task pending = resolver.SetLyrics(music, cancelled.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancelled.Cancel();
            bool observedCancellation = false;
            try { await pending; }
            catch (OperationCanceledException) { observedCancellation = true; }
            check(observedCancellation && online.Calls == 1, "source resolution observes cancellation without starting online fallback");

            var external = new Music { Path = Path.Combine(folder, "external.flac"), EmbeddedLyrics = "[00:01.000]embedded" };
            await File.WriteAllTextAsync(Path.ChangeExtension(external.Path, ".lrc"), "[00:01.000]file");
            OneShotLyricsCache.Save(external.Path, parser.Import("[00:01.000]cached"));
            AppSettings.LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
            check(await Resolve(external) == "file", "external files first preserves sidecar priority");
            AppSettings.LyricsSourceOrder = LyricsSourcePriority.LegacyDatabaseFirstOrder;
            check(await Resolve(external) == "cached", "external database first uses saved cache before files and embedded lyrics");
            var empty = new Music { Path = Path.Combine(folder, "external-clear.flac") };
            check(OneShotLyricsCache.SaveEdited(empty.Path, LyricsDocument.Empty, 0), "external clear priority fixture commits");
            check(await Resolve(empty) == "" && online.Calls == 1, "database-first external user clear suppresses automatic search");
            await File.WriteAllTextAsync(Path.ChangeExtension(empty.Path, ".lrc"), "[00:01.000]file");
            check(await Resolve(empty) == "file", "empty external cache still falls back to a valid file");

            remote.Handler = null;
            remote.Result = parser.Import("[00:01.000]feiniu", "[00:01.000]server translation");
            database.RemoteSources[2] = new WebDavSource { Id = 2, Kind = RemoteSourceKind.FeiNiu };
            music.SourceId = 2;
            music.Path = "remote://2/track/one";
            AppSettings.LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
            await Store(LyricsDocument.Empty, "Embedded");
            int remoteCalls = remote.Calls;
            int onlineCalls = online.Calls;
            check(await Resolve(music) == "online" && online.Calls == onlineCalls + 1 && remote.Calls == remoteCalls,
                "a new FeiNiu track tries online matching before server lyrics by default");
            var automatic = await database.Lyrics.GetAsync(1);
            check(automatic.SourceKind == "AutomaticOnline" && await Resolve(music) == "online" && online.Calls == onlineCalls + 1,
                "a previously matched original is cached as automatic online lyrics");

            AppSettings.IsAutoLyricsEnabled = false;
            AppSettings.LyricsSourceOrder = "file,database,feiniu,online";
            var serverDisplay = await resolver.SetLyrics(music, default);
            check(serverDisplay[0].Words[0].Word == "feiniu" && serverDisplay[0].TransLateText == "server translation" &&
                remote.Calls == remoteCalls + 1 && remote.LastKind == RemoteSourceKind.FeiNiu,
                "FeiNiu can outrank an automatic match and keeps its own translation");
            check(await database.Lyrics.GetAsync(1) == automatic, "FeiNiu playback preserves the stored automatic match");

            AppSettings.LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
            check(await Resolve(music) == "online" && online.Calls == onlineCalls + 1,
                "turning off automatic lookup keeps the already matched lyrics available");

            string cachedLocalTrack = Path.Combine(folder, "cached-local.flac");
            check(OneShotLyricsCache.TrySave(cachedLocalTrack, automatic.Document, 0, "AutomaticOnline"),
                "external automatic match cache is stored with its own source tag");
            await File.WriteAllTextAsync(Path.ChangeExtension(cachedLocalTrack, ".lrc"), "[00:01.000]local");
            var cachedLocal = new Music { Path = cachedLocalTrack };
            AppSettings.LyricsSourceOrder = "database,file,online,feiniu";
            check(await Resolve(cachedLocal) == "local" && online.Calls == onlineCalls + 1,
                "disabled online lookup never promotes its cached match to database or file priority");
            AppSettings.LyricsSourceOrder = "online,database,file,feiniu";
            check(await Resolve(cachedLocal) == "online" && online.Calls == onlineCalls + 1,
                "raising the automatic online source can still use its local cache while lookup is off");

            AppSettings.LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
            await Store(LyricsDocument.Empty, "Embedded");
            check(await Resolve(music) == "feiniu" && online.Calls == onlineCalls + 1,
                "a FeiNiu track can still load server lyrics when online lookup is off");
            check((await database.Lyrics.GetAsync(1)).SourceKind == "FeiNiu",
                "an empty database can cache server lyrics with their own source tag");

            AppSettings.IsAutoLyricsEnabled = true;
            online.Handler = (_, _, _) => Task.FromResult<LyricsDocument?>(null);
            check(await Resolve(music) == "feiniu" && online.Calls == onlineCalls + 2,
                "a new automatic lookup with no match falls back to FeiNiu");
            await Store(parser.Import("[00:01.000]database", "[00:01.000]user translation"));
            var user = await database.Lyrics.GetAsync(1);
            remoteCalls = remote.Calls;
            check(await Resolve(music) == "database" && remote.Calls == remoteCalls && online.Calls == onlineCalls + 2,
                "database lyrics win before any network requests at the default priority");
            AppSettings.LyricsSourceOrder = "feiniu,file,database,online";
            check(await Resolve(music) == "feiniu" && await database.Lyrics.GetAsync(1) == user,
                "FeiNiu first displays server lyrics while keeping explicit database edits");

            remote.Result = parser.Import("[00:01.000]feiniu");
            var llm = new TranslationProbe();
            var translatingResolver = new LyricsRefreshService(database, parser, online, remote, llm, new(),
                NullLogger<LyricsRefreshService>.Instance);
            var translatedServer = await translatingResolver.SetLyrics(music, default);
            check(llm.Original == remote.Result && translatedServer[0].TransLateText == "generated" &&
                await database.Lyrics.GetAsync(1) == user,
                "automatic translation follows the winning FeiNiu original and preserves the independent database document");

            AppSettings.LyricsSourceOrder = LyricsSourcePriority.DefaultOrder;
            remote.Result = null;
            await Store(parser.Import("[00:01.000]legacy server"), "RemoteSidecar", music.Path);
            check(await Resolve(music) == "legacy server" && online.Calls == onlineCalls + 3,
                "a matching legacy FeiNiu cache is a server fallback after online lookup misses");
            remote.SourceAvailable = false;
            check(await Resolve(music) == "", "a source disabled while waiting does not fall back to its saved FeiNiu lyrics");
            remote.SourceAvailable = true;
            music.Path = "remote://2/track/other";
            check(await Resolve(music) == "", "legacy FeiNiu cache does not leak to another version's path");

            await Store(LyricsDocument.Empty, "Embedded");
            var onlineStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            online.Handler = async (_, _, token) =>
            {
                onlineStarted.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return null;
            };
            remoteCalls = remote.Calls;
            using var onlineCancelled = new CancellationTokenSource();
            Task pendingOnline = resolver.SetLyrics(music, onlineCancelled.Token);
            await onlineStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            onlineCancelled.Cancel();
            observedCancellation = false;
            try { await pendingOnline; }
            catch (OperationCanceledException) { observedCancellation = true; }
            check(observedCancellation && remote.Calls == remoteCalls,
                "cancelling automatic matching never starts a lower priority FeiNiu request");
        }
        finally
        {
            AppSettings.LocalLyricsFormatOrder = previousOrder;
            AppSettings.LyricsSourceOrder = previousPriority;
            AppSettings.IsAutoLyricsEnabled = previousAuto;
            await db.CloseAsync();
        }
    }

    private sealed class TranslationProbe : ILlmTranslationService
    {
        public LyricsDocument? Original { get; private set; }

        public Task<string?> TranslateAsync(Music music, LyricsDocument document, CancellationToken token)
        {
            Original = document;
            return Task.FromResult<string?>("[00:01.000]generated");
        }
    }
}
