using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using WinUIMusicPlayer.Services.RemoteSources;

namespace WinUIMusicPlayer.Services.RemoteSync;

internal enum RemotePlaybackDelivery { Ready, Sending, Uncertain, Reported, Unsent }

internal sealed record RemotePlaybackTarget(RemoteSyncSettings Settings, string TrackGuid);
internal sealed record RemotePlaybackResolution(IReadOnlyList<RemotePlaybackTarget> Targets, IReadOnlyList<int> ChoiceSourceIds);

internal sealed class RemotePlaybackEvent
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
    public long DurationMs { get; set; }
    public long PlayedMs { get; set; }
    public long PositionMs { get; set; }
    public string PlaySessionId { get; set; } = "";
    public RemotePlaybackDelivery Delivery { get; set; }
}

internal static class RemotePlaybackStore
{
    private const long RetentionMilliseconds = 30L * 24 * 60 * 60 * 1000;

    internal static void Initialize(SQLiteConnection db)
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS RemoteSyncPlaybackOutbox(
                EventId TEXT PRIMARY KEY, RunId TEXT NOT NULL, SourceId INTEGER NOT NULL,
                AccountKey TEXT NOT NULL, ConfigurationRevision INTEGER NOT NULL, MusicId INTEGER NOT NULL,
                TrackGuid TEXT NOT NULL, OccurredAt INTEGER NOT NULL, EnqueuedAt INTEGER NOT NULL,
                Delivery INTEGER NOT NULL,
                DurationMs INTEGER NOT NULL DEFAULT 0, PlayedMs INTEGER NOT NULL DEFAULT 0,
                PositionMs INTEGER NOT NULL DEFAULT 0, PlaySessionId TEXT NOT NULL DEFAULT '')
            """);
        var columns = db.GetTableInfo("RemoteSyncPlaybackOutbox");
        AddColumn(nameof(RemotePlaybackEvent.DurationMs), "INTEGER NOT NULL DEFAULT 0");
        AddColumn(nameof(RemotePlaybackEvent.PlayedMs), "INTEGER NOT NULL DEFAULT 0");
        AddColumn(nameof(RemotePlaybackEvent.PositionMs), "INTEGER NOT NULL DEFAULT 0");
        AddColumn(nameof(RemotePlaybackEvent.PlaySessionId), "TEXT NOT NULL DEFAULT ''");

        void AddColumn(string name, string definition)
        {
            if (!columns.Exists(column => column.Name == name))
                db.Execute($"ALTER TABLE RemoteSyncPlaybackOutbox ADD COLUMN {name} {definition}");
        }

        db.Execute("""
            CREATE INDEX IF NOT EXISTS IX_RemoteSyncPlaybackOutbox_Account
            ON RemoteSyncPlaybackOutbox (SourceId, AccountKey, Delivery, EnqueuedAt)
            """);
    }

    internal static async Task<RemotePlaybackResolution> ResolveTargetsAsync(SQLiteAsyncConnection db,
        IReadOnlyList<RemoteSyncSettings> connections, int actualSourceId, int musicId, CancellationToken token)
    {
        var targets = new List<RemotePlaybackTarget>();
        List<int>? choiceSourceIds = null;
        var accounts = connections.Where(settings => settings is { PlaybackEnabled: true, SourceId: > 0, AccountKey.Length: > 0 })
            .OrderByDescending(settings => settings.SourceId == actualSourceId).ThenBy(settings => settings.SourceId)
            .GroupBy(settings => settings.AccountKey, StringComparer.Ordinal);
        foreach (var account in accounts)
        {
            token.ThrowIfCancellationRequested();
            RemotePlaybackTarget? target = null;
            foreach (var settings in account)
            {
                string? guid = await RemoteTrackEligibility.ResolveMusicAsync(db, settings, musicId, preferActual: true, token)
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

    internal static async Task<bool> EnqueueAsync(SQLiteAsyncConnection db, RemotePlaybackEvent play, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int added = await db.ExecuteAsync("""
            INSERT OR IGNORE INTO RemoteSyncPlaybackOutbox
            (EventId, RunId, SourceId, AccountKey, ConfigurationRevision, MusicId, TrackGuid, OccurredAt, EnqueuedAt, Delivery,
                DurationMs, PlayedMs, PositionMs, PlaySessionId)
            SELECT ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ? FROM RemoteSyncSource
            WHERE SourceId=? AND AccountKey=? AND Revision=? AND PlaybackEnabled=1
            """, play.EventId, play.RunId, play.SourceId, play.AccountKey, play.ConfigurationRevision,
            play.MusicId, play.TrackGuid, play.OccurredAt, play.EnqueuedAt, RemotePlaybackDelivery.Ready,
            play.DurationMs, play.PlayedMs, play.PositionMs, play.PlaySessionId,
            play.SourceId, play.AccountKey, play.ConfigurationRevision).ConfigureAwait(false);
        return added != 0;
    }

    internal static async Task<bool> RecordTargetChoiceAsync(SQLiteAsyncConnection db, RemoteSyncSettings settings,
        int musicId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int songId = await db.ExecuteScalarAsync<int>("SELECT SongId FROM Music WHERE Id=? AND IsMissing=0 AND IsDetached=0", musicId)
            .ConfigureAwait(false);
        if (songId <= 0) return false;
        var candidates = await RemoteTrackEligibility.ReadSongAsync(db, settings.SourceId, songId).ConfigureAwait(false);
        if (candidates.Count < 2 || candidates.Exists(candidate => candidate.MusicId == musicId)) return false;

        bool added = false;
        string scope = RemoteSyncStore.Scope(settings);
        await db.RunInTransactionAsync(connection =>
        {
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(connection, settings) ||
                connection.ExecuteScalar<int>("SELECT SongId FROM Music WHERE Id=? AND IsMissing=0 AND IsDetached=0", musicId) != songId)
                return;

            string? selected = connection.ExecuteScalar<string?>("SELECT TrackGuid FROM RemoteSyncTrackSelection WHERE AccountKey=? AND SongId=?",
                scope, songId);
            if (!string.IsNullOrEmpty(selected) && RemoteTrackEligibility.IsEligible(connection, settings.SourceId, selected, songId)) return;

            int eligibleCount = 0;
            foreach (var candidate in candidates)
            {
                if (!RemoteTrackEligibility.IsEligible(connection, settings.SourceId, candidate.TrackGuid, songId)) continue;
                if (++eligibleCount < 2) continue;
                added = connection.Execute("""
                    INSERT OR IGNORE INTO RemoteSyncOperation(AccountKey,Kind,LocalId,ItemKey,Title,Conflict)
                    VALUES(?,'TrackChoice',?,'',?,1)
                    """, scope, songId, candidate.Title) != 0;
                return;
            }
        }).ConfigureAwait(false);
        return added;
    }

    internal static async Task<RemotePlaybackEvent?> ClaimAsync(SQLiteAsyncConnection db, RemoteSyncSettings settings,
        string runId, long now, RemoteSyncCapabilities capabilities, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RemotePlaybackEvent? sending = null;
        await db.RunInTransactionAsync(connection =>
        {
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(connection, settings)) return;
            connection.Execute("""
                UPDATE RemoteSyncPlaybackOutbox SET Delivery=?
                WHERE SourceId=? AND AccountKey=? AND Delivery=? AND RunId<>?
                """, RemotePlaybackDelivery.Uncertain, settings.SourceId, settings.AccountKey, RemotePlaybackDelivery.Sending, runId);
            connection.Execute("""
                UPDATE RemoteSyncPlaybackOutbox SET Delivery=?
                WHERE SourceId=? AND AccountKey=? AND Delivery=? AND
                    ((?=0 AND RunId<>?) OR ConfigurationRevision<>? OR
                     CASE WHEN ?=1 THEN OccurredAt ELSE EnqueuedAt END<? OR OccurredAt>? OR EnqueuedAt>?)
                """, RemotePlaybackDelivery.Unsent, settings.SourceId, settings.AccountKey, RemotePlaybackDelivery.Ready,
                capabilities.SupportsHistoricalPlayback, runId, settings.Revision, capabilities.SupportsHistoricalPlayback,
                now - capabilities.PlaybackDispatchWindowMs, now, now);
            connection.Execute("""
                DELETE FROM RemoteSyncPlaybackOutbox
                WHERE SourceId=? AND AccountKey=? AND Delivery IN (?,?) AND EnqueuedAt<?
                """, settings.SourceId, settings.AccountKey, RemotePlaybackDelivery.Reported, RemotePlaybackDelivery.Unsent,
                now - RetentionMilliseconds);
            while (token.IsCancellationRequested == false)
            {
                var play = connection.FindWithQuery<RemotePlaybackEvent>("""
                    SELECT * FROM RemoteSyncPlaybackOutbox
                    WHERE SourceId=? AND AccountKey=? AND Delivery=? ORDER BY EnqueuedAt, EventId LIMIT 1
                    """, settings.SourceId, settings.AccountKey, RemotePlaybackDelivery.Ready);
                if (play is null) return;
                int songId = connection.ExecuteScalar<int>("SELECT SongId FROM Music WHERE Id=? AND IsDetached=0 AND IsMissing=0", play.MusicId);
                if (songId <= 0 || !RemoteTrackEligibility.IsEligible(connection, play.SourceId, play.TrackGuid, songId))
                {
                    connection.Execute("UPDATE RemoteSyncPlaybackOutbox SET Delivery=? WHERE EventId=?", RemotePlaybackDelivery.Unsent, play.EventId);
                    continue;
                }
                connection.Execute("UPDATE RemoteSyncPlaybackOutbox SET Delivery=?,RunId=? WHERE EventId=?", RemotePlaybackDelivery.Sending, runId, play.EventId);
                sending = play;
                return;
            }
        }).ConfigureAwait(false);
        return sending;
    }

    private static bool IsCurrent(SQLiteConnection db, RemoteSyncSettings settings) => db.ExecuteScalar<int>("""
        SELECT COUNT(*) FROM RemoteSyncSource WHERE SourceId=? AND AccountKey=? AND Revision=? AND PlaybackEnabled=1
        """, settings.SourceId, settings.AccountKey, settings.Revision) == 1;

    internal static Task FinishAsync(SQLiteAsyncConnection db, string id, RemotePlaybackDelivery delivery) =>
        db.ExecuteAsync("UPDATE RemoteSyncPlaybackOutbox SET Delivery=? WHERE EventId=? AND Delivery=?",
            delivery, id, RemotePlaybackDelivery.Sending);
}
