using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    public async Task<List<WebDavSource>> GetWebDavSourcesAsync()
    {
        await WhenInitialized;
        return await _dbConnection.QueryAsync<WebDavSource>("SELECT * FROM WebDavSource WHERE COALESCE(Kind,0)=0");
    }

    public async Task<List<WebDavSource>> GetRemoteSourcesAsync()
    {
        await WhenInitialized;
        return await _dbConnection.Table<WebDavSource>().ToListAsync();
    }

    public async Task<WebDavSource?> GetRemoteSourceAsync(int sourceId)
    {
        await WhenInitialized;
        return await _dbConnection.FindAsync<WebDavSource>(sourceId);
    }

    partial void RegisterRemoteSyncSource(SQLite.SQLiteConnection db, WebDavSource source);

    public async Task SaveWebDavSourceAsync(WebDavSource source)
    {
        await WhenInitialized.ConfigureAwait(false);
        bool inserting = false;
        try
        {
            await _dbConnection.RunInTransactionAsync(db =>
            {
                inserting = source.Id == 0;
                if (inserting)
                {
                    db.Insert(source);
                    RegisterRemoteSyncSource(db, source);
                }
                else if (db.Update(source) != 1) throw new WebDavException("SourceUnavailable");
                if (source.Kind == RemoteSourceKind.WebDav) ApplyWebDavScope(db, source);
            }).ConfigureAwait(false);
        }
        catch
        {
            // SQLite can assign the ID before a later step in the transaction fails.
            if (inserting) source.Id = 0;
            throw;
        }
    }

    private static void MigrateWebDavScopes(SQLite.SQLiteConnection db)
    {
        foreach (var source in db.Table<WebDavSource>())
            if (source.Kind == RemoteSourceKind.WebDav) ApplyWebDavScope(db, source);
    }

    private static void ApplyWebDavScope(SQLite.SQLiteConnection db, WebDavSource source)
    {
        var connection = new WebDavConnection(WebDavTransport.NormalizeRoot(source.BaseUri), "", "");
        var roots = source.Roots.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (roots.Length == 0) roots = [connection.Root.AbsolutePath];
        var sql = new StringBuilder("SourceId = ? AND NOT (");
        var parameters = new List<object>(1 + roots.Length * 2) { source.Id };
        for (int i = 0; i < roots.Length; i++)
        {
            string root = WebDavTransport.Resolve(connection, roots[i]).AbsolutePath.TrimEnd('/') + "/";
            if (i != 0) sql.Append(" OR ");
            // 按完整目录前缀匹配，避免 music/ 匹配 music-old/ 或把 %、_ 当通配符。
            sql.Append("substr(Href, 1, ?) = ? COLLATE BINARY");
            parameters.Add(root.Length);
            parameters.Add(root);
        }
        sql.Append(')');
        var args = parameters.ToArray();
        db.Execute("UPDATE RemoteTrack SET Missing=1 WHERE Missing=0 AND " + sql, args);
        db.Execute("UPDATE Music SET IsDetached=1,IsMissing=1 WHERE IsDetached=0 AND Id IN (SELECT MusicId FROM RemoteTrack WHERE " + sql + ")", args);
    }
    /// <summary>保留缺失版本的资料和歌曲共享状态，显式解绑的墓碑不进入曲库。</summary>
    public Task<List<Music>> GetVisibleMusicAsync() => _dbConnection.QueryAsync<Music>(
        "SELECT Music.* FROM Music WHERE IsDetached=0 ORDER BY Title");
    public Task<RemoteTrack?> GetRemoteTrackAsync(int musicId) => _dbConnection.FindAsync<RemoteTrack>(musicId)!;
    internal Task<RemoteTrack?> GetRemoteCoverTrackAsync(int musicId, int sourceId, string path, string hash, string overridePath) =>
        _dbConnection.FindWithQueryAsync<RemoteTrack>("""
            SELECT r.* FROM RemoteTrack r JOIN Music m ON r.MusicId=m.Id
            WHERE m.Id=? AND m.SourceId=? AND r.SourceId=m.SourceId AND m.Path=? AND coalesce(m.CoverOverridePath,'')=?
              AND (coalesce(m.ImageHash,'')=? OR (?='' AND coalesce(r.CoverId,'')=''))
            """, musicId, sourceId, path, overridePath, hash, hash)!;
    public Task<List<RemoteTrack>> GetVisibleRemoteTracksAsync() => _dbConnection.QueryAsync<RemoteTrack>(
        "SELECT r.* FROM RemoteTrack r WHERE EXISTS(SELECT 1 FROM Music m WHERE m.Id=r.MusicId AND m.IsDetached=0)");
    public Task<Music?> GetRemoteMusicAsync(int sourceId, string href) =>
        _dbConnection.FindWithQueryAsync<Music>("SELECT Music.* FROM Music JOIN RemoteTrack ON Music.Id=RemoteTrack.MusicId WHERE RemoteTrack.SourceId=? AND Href=? COLLATE BINARY AND Missing=0", sourceId, href)!;
    public async Task<WebDavCacheSettings> GetWebDavCacheSettingsAsync()
    {
        await WhenInitialized;
        var rows = await _dbConnection.QueryAsync<WebDavCacheSettings>("SELECT * FROM WebDavCacheSettings WHERE Id IN (1,2)");
        var playback = rows.Find(static row => row.Id == 1) ?? new WebDavCacheSettings();
        // Until the first edit, both switches inherit the old playback preference.
        var disk = rows.Find(static row => row.Id == 2) ?? playback;
        playback.DiskLimitEnabled = disk.Enabled;
        playback.LimitGiB = Math.Clamp(disk.LimitGiB, 1, 1024);
        return playback;
    }
    public Task UpdateWebDavScanTimeAsync(int sourceId, DateTime scanned) =>
        _dbConnection.ExecuteAsync("UPDATE WebDavSource SET LastScanUtc=? WHERE Id=?", scanned, sourceId);

    // One atomic statement keeps both switches consistent and preserves the previous client's capacity field.
    public Task SaveWebDavCacheSettingsAsync(WebDavCacheSettings settings) => _dbConnection.ExecuteAsync(
        "INSERT OR REPLACE INTO WebDavCacheSettings (Id, Enabled, LimitGiB) VALUES (1, ?, ?), (2, ?, ?)",
        settings.Enabled, settings.LimitGiB, settings.DiskLimitEnabled, settings.LimitGiB);

    private sealed class SourceTrackCount
    {
        public int SourceId { get; set; }
        public int Count { get; set; }
    }

    /// <summary>各 WebDAV 来源的常驻曲目数；与可见曲库同口径，只统计 Missing = 0 的远程曲目。</summary>
    public async Task<Dictionary<int, int>> GetWebDavSourceTrackCountsAsync()
    {
        await WhenInitialized;
        var rows = await _dbConnection.QueryAsync<SourceTrackCount>(
            "SELECT SourceId, COUNT(*) AS Count FROM RemoteTrack WHERE Missing = 0 GROUP BY SourceId");
        var counts = new Dictionary<int, int>(rows.Count);
        foreach (var row in rows) counts[row.SourceId] = row.Count;
        return counts;
    }

    public async Task<int> GetWebDavSourceTrackCountAsync(int sourceId)
    {
        await WhenInitialized;
        return await _dbConnection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM RemoteTrack WHERE SourceId = ? AND Missing = 0", sourceId);
    }

    /// <summary>记录扫描状态，仅返回新增、复现或属性变化的曲目。</summary>
    public async Task<List<Music>> CommitRemoteEntriesAsync(WebDavSource source, string parent, string run,
        IReadOnlyList<WebDavEntry> entries, Action? onCommitted = null)
    {
        var changed = new List<Music>(entries.Count);
        await _dbConnection.RunInTransactionAsync(db =>
        {
            // 删除来源与迟到扫描提交通过数据库事务串行，迟到结果不能重建已移除来源。
            var currentSource = db.Find<WebDavSource>(source.Id);
            if (currentSource is null || currentSource.Roots != source.Roots || currentSource.BaseUri != source.BaseUri) return;
            foreach (var entry in entries)
            {
                var remote = db.FindWithQuery<RemoteTrack>("SELECT * FROM RemoteTrack WHERE SourceId = ? AND Href = ? COLLATE BINARY", source.Id, entry.Href);
                var music = remote is null ? null : db.Find<Music>(remote.MusicId);
                bool inserted = music is null;
                if (music is null)
                {
                    music = new Music
                    {
                        SourceId = source.Id, Path = $"webdav://{source.Id}{entry.Href}",
                        TitleFromFileName = true, Title = Path.GetFileNameWithoutExtension(entry.Name), Extension = Path.GetExtension(entry.Name).TrimStart('.').ToLowerInvariant(),
                        FolderPath = $"webdav://{source.Id}{parent}", LastLevelFolderPath = source.Name + " / " + Uri.UnescapeDataString(parent),
                        CreateTime = DateTime.Now, UpdateTime = DateTime.Now
                    };
                    db.Insert(music);
                    MusicMetadataStorage.AttachSong(db, music);
                    remote = new RemoteTrack { MusicId = music.Id, SourceId = source.Id, Href = entry.Href, ParentHref = parent };
                }
                string modified = entry.Modified?.ToString("O") ?? "";
                bool versionChanged = remote!.Length != entry.Length || remote.ETag != entry.ETag || remote.Modified != modified;
                bool normalizeExtension = music.Extension.StartsWith('.');
                bool restoreAvailability = music.IsMissing || music.IsDetached;
                bool updateCover = versionChanged || music.ImageHash.Length == 0;
                if (normalizeExtension) music.Extension = music.Extension.TrimStart('.');
                if (updateCover)
                {
                    remote.MetadataState = "Pending";
                    music.ImageHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{source.Id}\n{entry.Href}\n{entry.ETag}\n{modified}\n{entry.Length}")));
                }
                if (restoreAvailability)
                {
                    music.IsMissing = false;
                    music.IsDetached = false;
                }
                if (normalizeExtension || updateCover || restoreAvailability) db.Update(music);
                if (inserted || normalizeExtension || updateCover || restoreAvailability || remote.Missing) changed.Add(music);
                remote.Length = entry.Length;
                remote.ETag = entry.ETag;
                remote.Modified = modified;
                remote.SeenRun = run;
                remote.Missing = false;
                db.InsertOrReplace(remote);
            }
        });
        if (changed.Count != 0)
        {
            onCommitted?.Invoke();
            await ApplyAutomaticSongLinksAsync(changed);
        }
        return changed;
    }

    /// <summary>返回本次转入缺失（Missing 1←0）的行数；已是缺失的行不再计数，返回值即可见移除数。</summary>
    public Task<int> MarkRemoteDirectoryScannedAsync(int sourceId, string parent, string run) =>
        MarkRemoteMissingAsync(sourceId, parent, run);

    public Task<int> MarkRemoteSourceScannedAsync(int sourceId, string run) => MarkRemoteMissingAsync(sourceId, null, run);

    private async Task<int> MarkRemoteMissingAsync(int sourceId, string? parent, string run)
    {
        int changed = 0;
        await _dbConnection.RunInTransactionAsync(db =>
        {
            string predicate = parent is null ? "SourceId=? AND SeenRun<>?" : "SourceId=? AND ParentHref=? COLLATE BINARY AND SeenRun<>?";
            object[] args = parent is null ? [sourceId, run] : [sourceId, parent, run];
            if (MusicMetadataStorage.HasSongs(db)) db.Execute("UPDATE Music SET IsMissing=1 WHERE IsMissing=0 AND Id IN (SELECT MusicId FROM RemoteTrack WHERE " + predicate + ")", args);
            changed = db.Execute("UPDATE RemoteTrack SET Missing=1 WHERE Missing=0 AND " + predicate, args);
        });
        return changed;
    }
    public Task RetryDeferredRemoteMetadataAsync(int sourceId) =>
        _dbConnection.ExecuteAsync("UPDATE RemoteTrack SET MetadataState = 'Pending' WHERE SourceId = ? AND MetadataState = 'Deferred'", sourceId);

    public Task<List<RemoteTrack>> GetPendingRemoteMetadataAsync(int sourceId, int afterId) =>
        // DSF/DFF entries written by older builds contain FFmpeg's DSD byte rate (1/8 rate).
        // Include those rows once more so an unchanged remote file is corrected after upgrade.
        _dbConnection.QueryAsync<RemoteTrack>(
            "SELECT RemoteTrack.* FROM RemoteTrack JOIN Music ON Music.Id = RemoteTrack.MusicId " +
            "WHERE RemoteTrack.SourceId = ? AND RemoteTrack.MusicId > ? AND RemoteTrack.Missing = 0 " +
            "AND (RemoteTrack.MetadataState = 'Pending' OR " +
            "(lower(Music.Extension) IN ('dsf', 'dff', '.dsf', '.dff') AND Music.SampleRate > 0 AND Music.SampleRate < 2822400 AND Music.SampleRate % 8 = 0)) " +
            "ORDER BY RemoteTrack.MusicId LIMIT 64", sourceId, afterId);

    public async Task<Music?> CommitRemoteMetadataAsync(RemoteTrack expected, RemoteMetadata? metadata, string status, Action? onCommitted = null)
    {
        Music? result = null;
        await _dbConnection.RunInTransactionAsync(db =>
        {
            var remote = db.Find<RemoteTrack>(expected.MusicId);
            if (remote is null || remote.ETag != expected.ETag || remote.Modified != expected.Modified || remote.Length != expected.Length) return;
            var music = db.Find<Music>(expected.MusicId);
            if (music is null) return;
            if (metadata is not null)
            {
                bool titleFromFileName = string.IsNullOrWhiteSpace(metadata.Title);
                string title = titleFromFileName
                    ? Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(remote.Href))
                    : metadata.Title;
                TimeSpan duration = TimeSpan.FromMilliseconds(metadata.DurationMs);
                if (music.TitleFromFileName != titleFromFileName || music.Title != title || music.Author != metadata.Artist ||
                    music.Album != metadata.Album || music.TrackNumber != metadata.Track || music.DiskNumber != metadata.Disc ||
                    music.Year != metadata.Year || music.SampleRate != metadata.SampleRate || music.Channel != metadata.Channels ||
                    music.BitDepth != metadata.BitDepth || music.BitRate != metadata.BitRate || music.Duration != duration ||
                    music.CodecId != metadata.CodecId || music.EncodingKind != metadata.EncodingKind ||
                    (metadata.AdditionalMetadata is { } tags && (!music.AdditionalMetadataRead || AdditionalMusicMetadata.From(music) != tags)))
                {
                    music.TitleFromFileName = titleFromFileName;
                    music.Title = title;
                    music.Author = metadata.Artist;
                    music.Album = metadata.Album;
                    music.TrackNumber = metadata.Track;
                    music.DiskNumber = metadata.Disc;
                    music.Year = metadata.Year;
                    music.SampleRate = metadata.SampleRate;
                    music.Channel = metadata.Channels;
                    music.BitDepth = metadata.BitDepth;
                    music.BitRate = metadata.BitRate;
                    music.Duration = duration;
                    music.CodecId = metadata.CodecId;
                    music.EncodingKind = metadata.EncodingKind;
                    music.UpdateTime = DateTime.Now;
                    // 仅更新元数据，不覆盖在 UI 上并发发生的收藏、统计和歌词偏移。
                    db.Execute("UPDATE Music SET Title=?,TitleFromFileName=?,Author=?,Album=?,TrackNumber=?,DiskNumber=?,Year=?,SampleRate=?,Channel=?,BitDepth=?,BitRate=?,Duration=?,UpdateTime=?,CodecId=?,EncodingKind=?,MetadataRevision=MetadataRevision+1 WHERE Id=?",
                        music.Title, music.TitleFromFileName, music.Author, music.Album, music.TrackNumber, music.DiskNumber, music.Year, music.SampleRate, music.Channel,
                        music.BitDepth, music.BitRate, music.Duration, music.UpdateTime, music.CodecId, music.EncodingKind, music.Id);
                    if (metadata.AdditionalMetadata is { } additional)
                    {
                        additional.ApplyTo(music);
                        MusicMetadataStorage.Save(db, music.Id, additional);
                    }
                    music.MetadataRevision++;
                    result = music;
                }
            }
            if (remote.MetadataState != status)
                db.Execute("UPDATE RemoteTrack SET MetadataState=? WHERE MusicId=?", status, remote.MusicId);
        });
        if (result is not null)
        {
            onCommitted?.Invoke();
            await ApplyAutomaticSongLinksAsync([result]);
        }
        return result;
    }

    partial void RemoveRemoteSyncSource(SQLite.SQLiteConnection db, int sourceId);

    public Task RemoveWebDavSourceAsync(int sourceId) => _dbConnection.RunInTransactionAsync(db =>
    {
        db.Execute("UPDATE Music SET IsDetached=1,IsMissing=1 WHERE SourceId=?", sourceId);
        db.Execute("DELETE FROM RemoteTrack WHERE SourceId = ?", sourceId);
        RemoveRemoteSyncSource(db, sourceId);
        db.Delete<WebDavSource>(sourceId);
    });
}
