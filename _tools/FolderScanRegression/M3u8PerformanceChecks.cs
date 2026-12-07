using System.Diagnostics;
using SQLite;
using WinUIMusicPlayer.Model;

internal static partial class M3u8Regression
{
    internal static async Task RunPerformanceAsync()
    {
        var root = Directory.CreateTempSubdirectory("m3u8-performance-");
        try
        {
            var service = await OpenDirectCueFixtureAsync(Path.Combine(root.FullName, "library.db"));
            var db = service.Connection;
            await db.ExecuteAsync("""
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<100000)
                INSERT INTO Music(Path,LocalLocatorKey,SourceId,IsDetached,IsMissing,IsCueContainer,CueTrackNo,CueMappingActive)
                SELECT path,upper(path),0,0,0,0,0,0 FROM (
                    SELECT 'C:'||char(92)||'M3u8Performance'||char(92)||'Album '||(i/20)||char(92)||'Track '||i||'.flac' AS path FROM n)
                """);
            string playlist = Path.Combine(root.FullName, "Offline.m3u8");
            WritePlaylist(playlist, "offline.flac");
            Check((await service.ImportM3u8FilesAsync([playlist], UnexpectedConfirmation)).Single()
                is { Status: M3u8ImportStatus.Imported, UnavailableCount: 1 }, "initial one-offline-entry import");
            var connection = db.GetConnection();
            List<string> musicReads = [];
            connection.Trace = true;
            connection.Tracer = sql =>
            {
                if (sql.Contains("FROM Music WHERE", StringComparison.OrdinalIgnoreCase)) musicReads.Add(sql);
            };
            for (int run = 1; run <= 3; run++)
            {
                GC.Collect();
                long allocated = GC.GetTotalAllocatedBytes(precise: true);
                var stopwatch = Stopwatch.StartNew();
                var result = (await service.ImportM3u8FilesAsync([playlist], UnexpectedConfirmation)).Single();
                stopwatch.Stop();
                allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
                Console.WriteLine($"Unchanged {run}: {stopwatch.Elapsed.TotalMilliseconds:F2} ms, {allocated / 1048576d:F3} MiB");
                Check(result is { Status: M3u8ImportStatus.Unchanged, UnavailableCount: 1 }, "one offline entry remains unavailable");
            }
            Check(musicReads.Count == 0, "three offline-only reruns issue no Music candidate query");

            string audio = Path.Combine(root.FullName, "Äudio.flac");
            File.WriteAllText(audio, "already in the library");
            var known = new Music { Path = audio, SongId = 1 };
            await db.InsertAsync(known);
            List<string> sources = [];
            for (int index = 0; index < 50; index++)
            {
                string path = Path.Combine(root.FullName, $"fresh-{index}.m3u8");
                WritePlaylist(path, @"\\?\" + Path.Combine(root.FullName, "äUDIO.flac"), "Äudio.flac", "offline.flac");
                sources.Add(path);
            }
            var imported = await service.ImportM3u8FilesAsync(sources, UnexpectedConfirmation);
            Check(imported.Count == 50 && imported.All(result =>
                result is { Status: M3u8ImportStatus.Imported, EntryCount: 3, UnavailableCount: 1 }),
                "batch resolves both Unicode case variants and normalized extended/relative paths");
            foreach (var source in sources)
            {
                var members = await MembersAsync(db, (await ReadSourceAsync(db, source)).Version.PlaylistId);
                Check(members.Select(row => row.RequestedMusicId).SequenceEqual([known.Id, known.Id, null]),
                    "case/extended aliases pin the same row");
            }
            connection.Trace = false;
            connection.Tracer = null;
            Check(musicReads.Count(sql => sql.Contains("LocalLocatorKey IN", StringComparison.Ordinal)) == 1 &&
                musicReads.All(sql => !sql.Contains("FROM Music WHERE IsDetached=0", StringComparison.Ordinal)),
                "50 new lists issue a single batched candidate lookup and never scan the library");
            var oldPlan = await db.QueryAsync<PlaylistQueryPlan>("EXPLAIN QUERY PLAN SELECT Id,Path,CuePath,CueTrackNo,IsMissing,IsCueContainer,CueMappingActive FROM Music WHERE IsDetached=0");
            var plan = await db.QueryAsync<PlaylistQueryPlan>("EXPLAIN QUERY PLAN SELECT Id,Path FROM Music WHERE LocalLocatorKey IN (?) AND SourceId=0 AND IsDetached=0",
                Music.GetLocalLocatorKey(audio));
            Console.WriteLine("Legacy query plan: " + string.Join("; ", oldPlan.Select(row => row.Detail)));
            Console.WriteLine("Candidate query plan: " + string.Join("; ", plan.Select(row => row.Detail)));
            Check(plan.Any(row => row.Detail.Contains("SEARCH Music USING INDEX IX_Music_LocalLocatorKey", StringComparison.Ordinal)),
                "normalized path lookup uses the production index");
            await db.CloseAsync();
        }
        finally
        {
            SQLiteAsyncConnection.ResetPool();
            root.Delete(recursive: true);
        }
    }

    private sealed class PlaylistQueryPlan
    {
        public string Detail { get; set; } = "";
    }
}
