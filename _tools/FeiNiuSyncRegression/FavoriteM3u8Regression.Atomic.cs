using System.Diagnostics;
using SQLite;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.LastFm;

internal static partial class FavoriteM3u8Regression
{
    private static async Task CheckAtomicApplyAsync(string root)
    {
        var db = await OpenAsync(NewDirectory(root, "library"));
        try
        {
            string media = NewDirectory(root, "media");
            var first = await AddSongAsync(db, WriteWave(Path.Combine(media, "one.wav")), "New song one");
            var second = await AddSongAsync(db, WriteWave(Path.Combine(media, "two.wav")), "New song two");
            var alternate = await AddVersionAsync(db, first.SongId, WriteWave(Path.Combine(media, "alt.wav")), "Same song again");
            var already = await AddSongAsync(db, WriteWave(Path.Combine(media, "existing.wav")), "Pre-existing favorite", favoriteOrder: 40);
            await db.ExecuteAsync("UPDATE Music SET PlayCount=31 WHERE Id=?", first.Id);
            await db.ExecuteAsync("INSERT INTO RemoteSyncFavoriteOrigin(MusicId,AccountKey) VALUES(?,'fixture-remote-origin')", first.Id);
            string path = WriteM3u8(root, "atomic", [first.Path, alternate.Path, already.Path, second.Path]);
            var preview = await PreviewAsync(db, path);
            var store = CreateFavoriteStore(db);
            await store.ReadPendingCountAsync();

            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                await ThrowsAsync<OperationCanceledException>(() => ApplyAsync(db, preview, canceled.Token),
                    "cancellation before confirmation creates no favorite, revision, or outbox row");
            }
            Check(await IsOriginalAsync(), "cancellation preserves favorite state and remote revision");

            await db.ExecuteAsync("""
                CREATE TRIGGER RejectSecondFavoriteIntent BEFORE INSERT ON LastFmFavoriteOutbox
                WHEN EXISTS(SELECT 1 FROM LastFmFavoriteOutbox)
                BEGIN SELECT RAISE(ABORT, 'injected Last.fm outbox failure'); END
                """);
            await ThrowsAsync<SQLiteException>(() => ApplyAsync(db, preview),
                "induced failure after first outbox insert aborts the shared database transaction");
            Check(await IsOriginalAsync(), "outbox failure rolls back favorites, per-version mirrors, origin, and revision together");
            await db.ExecuteAsync("DROP TRIGGER RejectSecondFavoriteIntent");

            using (var canceled = new CancellationTokenSource())
            {
                var cancelAfterFirst = new LastFmFavoriteStore(() => db, observeLocalBatch: (tx, changes) =>
                {
                    RemoteSyncStore.RecordFavoriteAdds(tx, changes.Select(change => change.MusicId).ToArray());
                    canceled.Cancel();
                });
                await ThrowsAsync<OperationCanceledException>(() => ApplyAsync(db, preview, canceled.Token, cancelAfterFirst),
                    "cancellation after local favorite and remote revision writes aborts the transaction");
                Check(await IsOriginalAsync(), "mid-transaction cancellation leaves no favorite or remote write intent");
            }

            await db.ExecuteAsync("UPDATE Music SET Path=? WHERE Id=?", Path.Combine(media, "relocated.wav"), second.Id);
            var addedAfterPreview = await AddSongAsync(db, WriteWave(Path.Combine(media, "not-reviewed.wav")), "Absent from review");
            WriteM3u8(root, "atomic", [addedAfterPreview.Path]);
            var staleResult = await ApplyAsync(db, preview);
            Check(staleResult.Rejected is [{ Title: "two.wav", Reason: FavoriteM3u8RejectionReason.Unmatched } missing] &&
                missing.Path == second.Path && !(await db.GetAsync<SongRecord>(second.SongId)).IsFavorite,
                "apply reports the originally reviewed title and path of a locator that disappeared");
            Check(!(await db.GetAsync<SongRecord>(addedAfterPreview.SongId)).IsFavorite,
                "editing the source file after review does not add an unreviewed locator");
            WriteM3u8(root, "atomic", [first.Path, alternate.Path, already.Path, second.Path]);
            if (!(await db.GetAsync<SongRecord>(first.SongId)).IsFavorite)
            {
                var fresh = await PreviewAsync(db, path);
                await ApplyAsync(db, fresh);
            }
            var pending = await store.PeekAsync(ApiKey, AccountName);
            var savedFirst = await db.GetAsync<Music>(first.Id);
            var savedAlternate = await db.GetAsync<Music>(alternate.Id);
            Check(savedFirst.IsFavorite && savedAlternate.IsFavorite && savedFirst.Order == savedAlternate.Order &&
                savedFirst.Order > 40 && savedFirst.PlayCount == 31 &&
                (await db.GetAsync<SongRecord>(already.SongId)).FavoriteOrder == 40 &&
                pending is { Loved: true } && pending.Track.Title == "New song one" &&
                await store.PeekAsync(ApiKey, "another-account") is null &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncFavoriteOrigin") == 0 &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncFavoriteEdit WHERE MusicId=? AND Loved=1", first.Id) == 1 &&
                await db.ExecuteScalarAsync<int>("SELECT LibraryRevision FROM RemoteSyncConfiguration WHERE Id=1") > 0,
                "success propagates Song state once, records the Last.fm account and remote edit, and retains statistics and prior ordering");

            var queueBeforeRetry = await store.ReadPendingCountAsync();
            await ApplyAsync(db, await PreviewAsync(db, path));
            Check(await store.ReadPendingCountAsync() == queueBeforeRetry &&
                (await db.GetAsync<Music>(first.Id)).Order == savedFirst.Order, "repeat no-op creates no additional Last.fm work");

            var readBeforeRemoval = await PreviewAsync(db, path);
            await store.SaveLocalAsync(new(first.Id, new(first.Title, first.Author, "", 0), false, 0), ApiKey, AccountName);
            var lateRemoval = await ApplyAsync(db, readBeforeRemoval);
            Check(lateRemoval.Rejected is [{ Reason: FavoriteM3u8RejectionReason.FavoriteChanged } removed] &&
                removed.Path == first.Path && !(await db.GetAsync<SongRecord>(first.SongId)).IsFavorite &&
                await store.PeekAsync(ApiKey, AccountName) is { Loved: false },
                "a favorite removed manually after preview stays removed and retains its pending Last.fm change");

            string ambiguity = Path.Combine(media, "new-ambiguity.wav");
            string revision = Path.Combine(media, "changed-version.wav");
            var original = await AddSongAsync(db, ambiguity, "Initially unique");
            var edited = await AddSongAsync(db, revision, "Unchanged path");
            var rechecked = await PreviewAsync(db, WriteM3u8(root, "recheck", [ambiguity, revision]));
            await AddSongAsync(db, ambiguity, "Competing match");
            await db.ExecuteAsync("UPDATE Music SET MetadataRevision=MetadataRevision+1 WHERE Id=?", edited.Id);
            var rejected = await ApplyAsync(db, rechecked);
            Check(rejected.Added == 0 && rejected.Rejected.Select(issue => (issue.Path, issue.Reason)).SequenceEqual([
                (ambiguity, FavoriteM3u8RejectionReason.Ambiguous), (revision, FavoriteM3u8RejectionReason.VersionChanged)]) &&
                !(await db.GetAsync<SongRecord>(original.SongId)).IsFavorite,
                "commit identifies new ambiguity and version changes with their respective reviewed paths");

            var safePreview = await FavoriteM3u8Transfer.PreviewExportAsync(db, CancellationToken.None);
            string destination = Path.Combine(root, "existing.m3u8");
            await File.WriteAllTextAsync(destination, "existing export");
            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                await ThrowsAsync<OperationCanceledException>(
                    () => FavoriteM3u8Transfer.WriteAsync(destination, safePreview, canceled.Token),
                    "canceled export does not replace an existing output");
            }
            Check(await File.ReadAllTextAsync(destination) == "existing export" &&
                Directory.GetFiles(root, "*.part").Length == 0, "the canceled export leaves destination bytes and temp files intact");

            async Task<bool> IsOriginalAsync() =>
                !await db.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM Music WHERE Id IN (?,?,?) AND IsFavorite=1)",
                    first.Id, alternate.Id, second.Id) &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Song WHERE IsFavorite=1") == 1 &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncFavoriteEdit") == 0 &&
                await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteSyncFavoriteOrigin") == 1 &&
                await db.ExecuteScalarAsync<long>("SELECT LibraryRevision FROM RemoteSyncConfiguration WHERE Id=1") == 0 &&
                await store.ReadPendingCountAsync() == 0;
        }
        finally { await db.CloseAsync(); }
    }

    private static async Task CheckLargeBatchAsync(string root)
    {
        var db = await OpenAsync(NewDirectory(root, "library"));
        try
        {
            const int count = 4096;
            var paths = new string[count];
            await db.RunInTransactionAsync(tx =>
            {
                for (int index = 0; index < paths.Length; index++)
                {
                    string title = $"Fixture {index:D4}";
                    paths[index] = Path.Combine(root, "offline", $"{title}.wav");
                    var song = new SongRecord { Title = title, Artist = FixtureArtist };
                    tx.Insert(song);
                    tx.Insert(new Music { SongId = song.Id, Path = paths[index], Title = title, Author = FixtureArtist, IsMissing = true });
                }
            });
            string path = WriteM3u8(root, "large", paths.Concat(paths));
            var stopwatch = Stopwatch.StartNew();
            var preview = await PreviewAsync(db, path);
            var parsed = stopwatch.Elapsed;
            Check(preview.Items.Count(item => item.Status == FavoriteM3u8ItemStatus.New) == count &&
                preview.Items.Count(item => item.Status == FavoriteM3u8ItemStatus.Duplicate) == count,
                "8192 references preserve 4096 exact songs and identify 4096 duplicate occurrences");
            var result = await ApplyAsync(db, preview);
            var applied = stopwatch.Elapsed - parsed;
            var export = await FavoriteM3u8Transfer.PreviewExportAsync(db, CancellationToken.None);
            var exported = await FavoriteM3u8Transfer.WriteAsync(Path.Combine(root, "large-export.m3u8"), export, CancellationToken.None);
            Check(result.Added == count && exported.Written == count &&
                (await db.QueryScalarsAsync<string>("""
                    SELECT m.Path FROM Music m JOIN Song s ON s.Id=m.SongId WHERE s.IsFavorite=1
                    ORDER BY s.FavoriteOrder DESC,m.Id
                    """)).SequenceEqual(paths),
                $"large SQLite batch applies and exports in stable order (preview {parsed.TotalMilliseconds:0} ms, apply {applied.TotalMilliseconds:0} ms)");
        }
        finally { await db.CloseAsync(); }
    }

    private static LastFmFavoriteStore CreateFavoriteStore(SQLiteAsyncConnection db) =>
        new(() => db, observeLocalBatch: static (tx, changes) =>
            RemoteSyncStore.RecordFavoriteAdds(tx, changes.Select(change => change.MusicId).ToArray()));

    private static async Task<FavoriteM3u8ImportResult> ApplyAsync(SQLiteAsyncConnection db, FavoriteM3u8ImportPreview preview,
        CancellationToken token = default, LastFmFavoriteStore? store = null)
    {
        var saved = await (store ?? CreateFavoriteStore(db)).SaveLocalBatchAsync(
            tx => FavoriteM3u8Transfer.ApplyInTransaction(tx, preview, token), ApiKey, AccountName, token);
        return saved.Result.Result;
    }

    private static async Task ThrowsAsync<TException>(Func<Task> action, string name) where TException : Exception
    {
        try { await action(); }
        catch (TException) { Check(true, name); return; }
        throw new InvalidOperationException("FAIL: " + name);
    }
}
