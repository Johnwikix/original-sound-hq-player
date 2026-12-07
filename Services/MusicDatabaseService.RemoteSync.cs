using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.WinUI;
using SQLite;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    partial void RegisterRemoteSyncSource(SQLiteConnection db, WebDavSource source) => RemoteSyncStore.RegisterNewSource(db, source);
    partial void RemoveRemoteSyncSource(SQLiteConnection db, int sourceId) => RemoteSyncStore.RemoveSource(db, sourceId);

    internal event Action? RemoteSyncDataChanged;
    private readonly SemaphoreSlim _remoteSyncPublishGate = new(1, 1);

    partial void AdvanceRemoteSyncCatalogRevision(SQLiteConnection db) => RemoteSyncStore.AdvanceRevision(db);
    partial void NotifyRemoteSyncCatalogChanged() => RemoteSyncDataChanged?.Invoke();
    partial void NotifyRemoteSyncSongGroupingChanged() => RemoteSyncDataChanged?.Invoke();

    private static Task EnsureRemoteSyncPlaylistColumnsAsync(SQLiteAsyncConnection db) => db.RunInTransactionAsync(connection =>
    {
        if (!connection.Query<TableColumnInfo>("PRAGMA table_info(PlayList)").Any(column => column.Name == nameof(PlayList.CreationOrigin)))
            connection.Execute("ALTER TABLE PlayList ADD COLUMN CreationOrigin INTEGER NOT NULL DEFAULT 0");
        if (!connection.Query<TableColumnInfo>("PRAGMA table_info(PlayListMusic)").Any(column => column.Name == nameof(PlayListMusic.RemoteTrackGuid)))
            connection.Execute("ALTER TABLE PlayListMusic ADD COLUMN RemoteTrackGuid TEXT");
        if (!connection.Query<TableColumnInfo>("PRAGMA table_info(PlayListMusic)").Any(column => column.Name == nameof(PlayListMusic.RemoteSourceId)))
            connection.Execute("ALTER TABLE PlayListMusic ADD COLUMN RemoteSourceId INTEGER");
        if (!connection.Query<TableColumnInfo>("PRAGMA table_info(PlayListMusic)").Any(column => column.Name == nameof(PlayListMusic.RemoteAccountKey)))
            connection.Execute("ALTER TABLE PlayListMusic ADD COLUMN RemoteAccountKey TEXT");
        connection.Execute("CREATE INDEX IF NOT EXISTS IX_PlayListMusic_RemotePlaceholder ON PlayListMusic(RemoteSourceId,RemoteAccountKey,RemoteTrackGuid) WHERE MusicId=0");
    });

    internal async Task PublishRemoteSyncChangesAsync(CancellationToken token)
    {
        if (App.MainWindow is null || AppViewModel is null) return;
        await _remoteSyncPublishGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await PublishLibraryChangesAsync(token, refreshAllViews: true).ConfigureAwait(false);
            // 歌单可能在曲库发布期间由用户新建、重命名或重排。等曲库发布后读取最新标题。
            var saved = await _dbConnection.QueryAsync<PlayList>("SELECT * FROM PlayList ORDER BY SortOrder,Id").ConfigureAwait(false);
            await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
            {
                if (token.IsCancellationRequested || !AppViewModel.CanPublishState) return;
                AppViewModel.ApplyLibraryPlaylists(saved);
                AppViewModel.NotifySharedFavoriteChanged();
            }).ConfigureAwait(false);
        }
        finally { _remoteSyncPublishGate.Release(); }
    }
}
