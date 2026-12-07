using System.Diagnostics;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;

internal static partial class FavoriteM3u8Regression
{
    internal static async Task RunScaleAsync(string outputDirectory)
    {
        string parent = Path.GetFullPath(outputDirectory);
        var root = Directory.CreateDirectory(Path.Combine(parent, "favorite-scale-" + Guid.NewGuid().ToString("N")));
        try
        {
            await CheckScaleAsync(NewDirectory(root.FullName, "warmup"), 16, report: false);
            await CheckScaleAsync(NewDirectory(root.FullName, "small"), 1_000);
            await CheckScaleAsync(NewDirectory(root.FullName, "large"), 100_000);
        }
        finally
        {
            SQLiteAsyncConnection.ResetPool();
            if (!root.Name.StartsWith("favorite-scale-", StringComparison.Ordinal) ||
                !string.Equals(Path.TrimEndingDirectorySeparator(parent),
                    Path.TrimEndingDirectorySeparator(root.Parent!.FullName), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unexpected scale fixture location.");
            root.Delete(recursive: true);
        }
    }

    private static async Task CheckScaleAsync(string root, int size, bool report = true)
    {
        var db = await OpenAsync(root);
        try
        {
            string prefix = Path.Combine(root, "generated") + Path.DirectorySeparatorChar;
            const string ids = "WITH RECURSIVE ids(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM ids WHERE i<?) ";
            await db.RunInTransactionAsync(tx =>
            {
                tx.Execute(ids + "INSERT INTO Song(Id,Revision,IsFavorite,FavoriteOrder) SELECT i,1,0,0 FROM ids", size);
                tx.Execute(ids + """
                    INSERT INTO Music(Id,SongId,Path,LocalLocatorKey,Title,Author,SourceId,IsDetached,IsMissing,CuePath,CueTrackNo,MetadataRevision)
                    SELECT i,i,?||i||'.wav',?||i||'.WAV','Track '||i,'Scale artist',0,0,0,'',0,0 FROM ids
                    """, size, prefix, prefix.ToUpperInvariant());
            });
            string path = WriteM3u8(root, "one-input", [prefix + size + ".wav"]);
            await CreateFavoriteStore(db).ReadPendingCountAsync();
            var preview = await MeasureAsync("preview", () => PreviewAsync(db, path), size, report);
            var result = await MeasureAsync("apply", () => ApplyAsync(db, preview), size, report);
            Check(result.Added == 1 && preview.NewCount == 1 &&
                (await db.GetAsync<SongRecord>(size)).IsFavorite, $"single favorite from {size} eligible songs");
            if (report) await CheckIndexedLocatorsAsync(db, root, size, prefix + size + ".wav", report);
        }
        finally { await db.CloseAsync(); }
    }

    private static async Task CheckIndexedLocatorsAsync(SQLiteAsyncConnection database, string root, int size,
        string localPath, bool report)
    {
        var cuePath = Path.Combine(root, "Bücher", "Älbum.cue");
        var cue = await AddCueAsync(database, cuePath, Path.Combine(root, "Bücher", "source.wav"), 2, "Indexed CUE");
        var remote = await AddRemoteAsync(database, "https://fixture.invalid/", "fixture-catalog", "/remote/song", 91);
        var remoteTrack = await database.GetAsync<RemoteTrack>(remote.Id);
        var export = await FavoriteM3u8Transfer.PreviewExportAsync(database, CancellationToken.None);
        string file = Path.Combine(root, "locators-export.m3u8");
        await FavoriteM3u8Transfer.WriteAsync(file, export, CancellationToken.None);
        string remoteLocator = File.ReadLines(file).Single(line => line.StartsWith("osp-remote://", StringComparison.Ordinal));
        await CreateFavoriteStore(database).SaveLocalAsync(
            new(remote.Id, new(remote.Title, remote.Author, "", 0), false, 0), null, null);

        await database.RunInTransactionAsync(db =>
        {
            ExpectIndex("SELECT m.Id FROM Music m JOIN Song s ON s.Id=m.SongId " +
                "WHERE m.IsDetached=0 AND COALESCE(m.IsCueContainer,0)=0 AND s.MergedIntoSongId IS NULL " +
                "AND m.SourceId=0 AND m.LocalLocatorKey IN (?)", "IX_Music_LocalLocatorKey", Music.GetLocalLocatorKey(localPath)!);
            ExpectIndex("SELECT m.Id FROM Music m JOIN Song s ON s.Id=m.SongId " +
                "WHERE m.IsDetached=0 AND COALESCE(m.IsCueContainer,0)=0 AND s.MergedIntoSongId IS NULL " +
                "AND m.SourceId=0 AND m.CueTrackNo>0 AND m.CueLocatorKey IN (?)", "IX_Music_CueLocatorKey", Music.GetLocalLocatorKey(cuePath)!);
            ExpectIndex("SELECT MusicId,SourceId,Href,SeenRun FROM RemoteTrack WHERE LocatorHrefHash IN (?)",
                "IX_RemoteTrack_LocatorHrefHash", remoteTrack.LocatorHrefHash!);
            ExpectIndex("SELECT COALESCE(MAX(FavoriteOrder),0) FROM Song WHERE IsFavorite=1 AND MergedIntoSongId IS NULL",
                "IX_Song_FavoriteOrder");

            void ExpectIndex(string sql, string index, params object[] args)
            {
                var plan = db.Query<LocatorPlan>("EXPLAIN QUERY PLAN " + sql, args);
                Check(plan.Any(row => row.Detail.Contains(index, StringComparison.Ordinal)),
                    $"{size}: {string.Join(" | ", plan.Select(row => row.Detail))}");
            }
        });

        string casedCue = Path.Combine(root, "bücher", "älbum.CUE");
        string cueFile = WriteM3u8(root, "indexed-cue", [casedCue]);
        var cuePreview = await MeasureAsync("preview Unicode CUE", () => PreviewAsync(database, cueFile), size, report);
        var cueResult = await MeasureAsync("apply Unicode CUE", () => ApplyAsync(database, cuePreview), size, report);
        Check(cueResult.Added == 1 && (await database.GetAsync<SongRecord>(cue.SongId)).IsFavorite,
            "a differently cased Unicode CUE locator uses the same exact Song identity");

        string remoteFile = WriteM3u8(root, "indexed-remote", [remoteLocator]);
        var remotePreview = await MeasureAsync("preview remote", () => PreviewAsync(database, remoteFile), size, report);
        var remoteResult = await MeasureAsync("apply remote", () => ApplyAsync(database, remotePreview), size, report);
        Check(remoteResult.Added == 1 && (await database.GetAsync<SongRecord>(remote.SongId)).IsFavorite,
            "portable remote digest uses indexed scope-verified candidates");
    }

    private sealed class LocatorPlan
    {
        public string Detail { get; set; } = "";
    }

    private static async Task<T> MeasureAsync<T>(string phase, Func<Task<T>> action, int size, bool report)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var stopwatch = Stopwatch.StartNew();
        T result = await action();
        long bytes = GC.GetTotalAllocatedBytes(precise: true) - before;
        if (report)
            Console.WriteLine($"catalog={size}, {phase}={stopwatch.Elapsed.TotalMilliseconds:F2} ms, process managed allocation={bytes} bytes");
        return result;
    }
}
