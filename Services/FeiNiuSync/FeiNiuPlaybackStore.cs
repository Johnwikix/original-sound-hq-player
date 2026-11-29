using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;

namespace WinUIMusicPlayer.Services.FeiNiuSync;

internal enum FeiNiuPlaybackDelivery { Ready, Sending, Uncertain, Reported, Unsent }

internal sealed record FeiNiuPlaybackTarget(FeiNiuSyncSettings Settings, string TrackGuid);
internal sealed record FeiNiuPlaybackResolution(IReadOnlyList<FeiNiuPlaybackTarget> Targets, IReadOnlyList<int> ChoiceSourceIds);

internal sealed class FeiNiuPlaybackEvent
{
    public string EventId { get; set; } = "";
    public string RunId { get; set; } = "";
    public int SourceId { get; set; }
    public string AccountKey { get; set; } = "";
    public long ConfigurationRevision { get; set; }
    public int MusicId { get; set; }
    public string TrackGuid { get; set; } = "";
    public long OccurredAt { get; set; }
    public long EnqueuedAt { get; set; }
    public FeiNiuPlaybackDelivery Delivery { get; set; }
}

internal static class FeiNiuPlaybackStore
{
    // A bounded interval gives the running sync worker time to send a live event. Offline historical replay is disabled.
    private const long LiveDispatchMilliseconds = 45_000;
    private const long RetentionMilliseconds = 30L * 24 * 60 * 60 * 1000;

    internal static Task InitializeAsync(SQLiteAsyncConnection database) => database.RunInTransactionAsync(db =>
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS FeiNiuPlaybackOutbox(
                EventId TEXT PRIMARY KEY, RunId TEXT NOT NULL, SourceId INTEGER NOT NULL,
                AccountKey TEXT NOT NULL, ConfigurationRevision INTEGER NOT NULL, MusicId INTEGER NOT NULL,
                TrackGuid TEXT NOT NULL, OccurredAt INTEGER NOT NULL, EnqueuedAt INTEGER NOT NULL,
                Delivery INTEGER NOT NULL)
            """);
        db.Execute("""
            CREATE INDEX IF NOT EXISTS IX_FeiNiuPlaybackOutbox_Account
            ON FeiNiuPlaybackOutbox (SourceId, AccountKey, Delivery, EnqueuedAt)
            """);
    });

    internal static async Task<FeiNiuPlaybackResolution> ResolveTargetsAsync(SQLiteAsyncConnection db,
        IReadOnlyList<FeiNiuSyncSettings> connections, int actualSourceId, int musicId, CancellationToken token)
    {
        var targets = new List<FeiNiuPlaybackTarget>();
        List<int>? choiceSourceIds = null;
        var accounts = connections.Where(settings => settings is { PlaybackEnabled: true, SourceId: > 0, AccountKey.Length: > 0 })
            .OrderByDescending(settings => settings.SourceId == actualSourceId).ThenBy(settings => settings.SourceId)
            .GroupBy(settings => settings.AccountKey, StringComparer.Ordinal);
        foreach (var account in accounts)
        {
            token.ThrowIfCancellationRequested();
            FeiNiuPlaybackTarget? target = null;
            foreach (var settings in account)
            {
                string? guid = await FeiNiuTrackEligibility.ResolveMusicAsync(db, settings, musicId, preferActual: true, token)
                    .ConfigureAwait(false);
                if (guid is null) continue;
                target = new(settings, guid);
                break;
            }
            if (target is not null)
            {
                targets.Add(target);
                continue;
            }
            // An alias that can report for the same verified account already resolves its playback target.
            bool choiceAdded = false;
            foreach (var settings in account)
                choiceAdded |= await RecordTargetChoiceAsync(db, settings, musicId, token).ConfigureAwait(false);
            if (!choiceAdded) continue;
            // Aliases share the pending choice. Refresh their status without a library reconciliation.
            choiceSourceIds ??= [];
            foreach (var settings in account) choiceSourceIds.Add(settings.SourceId);
        }
        return new(targets, choiceSourceIds is null ? Array.Empty<int>() : choiceSourceIds);
    }

    internal static string EventKey(string occurrenceId, string accountKey) => occurrenceId + ":" + accountKey;

    internal static async Task<bool> EnqueueAsync(SQLiteAsyncConnection db, FeiNiuPlaybackEvent play, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int added = await db.ExecuteAsync("""
            INSERT OR IGNORE INTO FeiNiuPlaybackOutbox
            (EventId, RunId, SourceId, AccountKey, ConfigurationRevision, MusicId, TrackGuid, OccurredAt, EnqueuedAt, Delivery)
            SELECT ?, ?, ?, ?, ?, ?, ?, ?, ?, ? FROM FeiNiuSyncSource
            WHERE SourceId=? AND AccountKey=? AND Revision=? AND PlaybackEnabled=1
            """, play.EventId, play.RunId, play.SourceId, play.AccountKey, play.ConfigurationRevision,
            play.MusicId, play.TrackGuid, play.OccurredAt, play.EnqueuedAt, FeiNiuPlaybackDelivery.Ready,
            play.SourceId, play.AccountKey, play.ConfigurationRevision).ConfigureAwait(false);
        return added != 0;
    }

    internal static async Task<bool> RecordTargetChoiceAsync(SQLiteAsyncConnection db, FeiNiuSyncSettings settings,
        int musicId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int songId = await db.ExecuteScalarAsync<int>("SELECT SongId FROM Music WHERE Id=? AND IsMissing=0 AND IsDetached=0", musicId)
            .ConfigureAwait(false);
        if (songId <= 0) return false;
        var candidates = await FeiNiuTrackEligibility.ReadSongAsync(db, settings.SourceId, songId).ConfigureAwait(false);
        if (candidates.Count < 2 || candidates.Exists(candidate => candidate.MusicId == musicId)) return false;

        bool added = false;
        string scope = FeiNiuSyncStore.Scope(settings);
        await db.RunInTransactionAsync(connection =>
        {
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(connection, settings) ||
                connection.ExecuteScalar<int>("SELECT SongId FROM Music WHERE Id=? AND IsMissing=0 AND IsDetached=0", musicId) != songId)
                return;

            string? selected = connection.ExecuteScalar<string?>("SELECT TrackGuid FROM FeiNiuTrackSelection WHERE AccountKey=? AND SongId=?",
                scope, songId);
            if (!string.IsNullOrEmpty(selected) && FeiNiuTrackEligibility.IsEligible(connection, settings.SourceId, selected, songId)) return;

            int eligibleCount = 0;
            foreach (var candidate in candidates)
            {
                if (!FeiNiuTrackEligibility.IsEligible(connection, settings.SourceId, candidate.TrackGuid, songId)) continue;
                if (++eligibleCount < 2) continue;
                added = connection.Execute("""
                    INSERT OR IGNORE INTO FeiNiuSyncOperation(AccountKey,Kind,LocalId,ItemKey,Title,Conflict)
                    VALUES(?,'TrackChoice',?,'',?,1)
                    """, scope, songId, candidate.Title) != 0;
                return;
            }
        }).ConfigureAwait(false);
        return added;
    }

    internal static async Task<FeiNiuPlaybackEvent?> ClaimAsync(SQLiteAsyncConnection db, FeiNiuSyncSettings settings,
        string runId, long now, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FeiNiuPlaybackEvent? sending = null;
        await db.RunInTransactionAsync(connection =>
        {
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(connection, settings)) return;
            connection.Execute("""
                UPDATE FeiNiuPlaybackOutbox SET Delivery=?
                WHERE SourceId=? AND AccountKey=? AND Delivery=? AND RunId<>?
                """, FeiNiuPlaybackDelivery.Uncertain, settings.SourceId, settings.AccountKey, FeiNiuPlaybackDelivery.Sending, runId);
            connection.Execute("""
                UPDATE FeiNiuPlaybackOutbox SET Delivery=?
                WHERE SourceId=? AND AccountKey=? AND Delivery=? AND
                    (RunId<>? OR ConfigurationRevision<>? OR EnqueuedAt<? OR EnqueuedAt>?)
                """, FeiNiuPlaybackDelivery.Unsent, settings.SourceId, settings.AccountKey, FeiNiuPlaybackDelivery.Ready,
                runId, settings.Revision, now - LiveDispatchMilliseconds, now);
            connection.Execute("""
                DELETE FROM FeiNiuPlaybackOutbox
                WHERE SourceId=? AND AccountKey=? AND Delivery IN (?,?) AND EnqueuedAt<?
                """, settings.SourceId, settings.AccountKey, FeiNiuPlaybackDelivery.Reported, FeiNiuPlaybackDelivery.Unsent,
                now - RetentionMilliseconds);
            while (token.IsCancellationRequested == false)
            {
                var play = connection.FindWithQuery<FeiNiuPlaybackEvent>("""
                    SELECT * FROM FeiNiuPlaybackOutbox
                    WHERE SourceId=? AND AccountKey=? AND Delivery=? ORDER BY EnqueuedAt, EventId LIMIT 1
                    """, settings.SourceId, settings.AccountKey, FeiNiuPlaybackDelivery.Ready);
                if (play is null) return;
                int songId = connection.ExecuteScalar<int>("SELECT SongId FROM Music WHERE Id=? AND IsDetached=0 AND IsMissing=0", play.MusicId);
                if (songId <= 0 || !FeiNiuTrackEligibility.IsEligible(connection, play.SourceId, play.TrackGuid, songId))
                {
                    connection.Execute("UPDATE FeiNiuPlaybackOutbox SET Delivery=? WHERE EventId=?", FeiNiuPlaybackDelivery.Unsent, play.EventId);
                    continue;
                }
                connection.Execute("UPDATE FeiNiuPlaybackOutbox SET Delivery=? WHERE EventId=?", FeiNiuPlaybackDelivery.Sending, play.EventId);
                sending = play;
                return;
            }
        }).ConfigureAwait(false);
        return sending;
    }

    private static bool IsCurrent(SQLiteConnection db, FeiNiuSyncSettings settings) => db.ExecuteScalar<int>("""
        SELECT COUNT(*) FROM FeiNiuSyncSource WHERE SourceId=? AND AccountKey=? AND Revision=? AND PlaybackEnabled=1
        """, settings.SourceId, settings.AccountKey, settings.Revision) == 1;

    internal static Task FinishAsync(SQLiteAsyncConnection db, string id, FeiNiuPlaybackDelivery delivery) =>
        db.ExecuteAsync("UPDATE FeiNiuPlaybackOutbox SET Delivery=? WHERE EventId=? AND Delivery=?",
            delivery, id, FeiNiuPlaybackDelivery.Sending);
}
