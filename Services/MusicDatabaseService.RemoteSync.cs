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

    public Task<PlayList> GetLocalPlayListByName(string name) =>
        _dbConnection.FindWithQueryAsync<PlayList>("SELECT * FROM PlayList WHERE Name=? AND COALESCE(CreationOrigin,0)=0 ORDER BY Id", name);

    internal async Task PublishRemoteSyncChangesAsync(CancellationToken token)
    {
        if (App.MainWindow is null || AppViewModel is null) return;
        await _remoteSyncPublishGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await PublishLibrarySnapshotAsync(token, preserveRows: true, refreshAllViews: true).ConfigureAwait(false);
            // 歌单可能在曲库发布期间由用户新建、重命名或重排。等曲库发布后读取最新标题。
            var saved = await _dbConnection.QueryAsync<PlayList>("SELECT * FROM PlayList ORDER BY SortOrder,Id").ConfigureAwait(false);
            await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
            {
                if (token.IsCancellationRequested || !AppViewModel.CanPublishState) return;
                var current = AppViewModel.AllPlayList;
                var existing = current.ToDictionary(item => item.Id);
                var refreshed = new List<PlayList>(saved.Count);
                foreach (var row in saved)
                {
                    if (existing.TryGetValue(row.Id, out var live))
                    {
                        live.Name = row.Name;
                        live.SortOrder = row.SortOrder;
                        live.CreationOrigin = row.CreationOrigin;
                        refreshed.Add(live);
                    }
                    else refreshed.Add(row);
                }

                bool clearedSelection = false;
                if (!current.SequenceEqual(refreshed))
                {
                    if (!refreshed.Any(item => item.Id == AppViewModel.CurrentPlayListId))
                    {
                        clearedSelection = AppViewModel.CurrentPlayListId != 0;
                        AppViewModel.CurrentPlayListId = 0;
                        AppViewModel.CurrentPlayList = null;
                    }
                    _ = current.ReplaceAllAsync(refreshed);
                }
                AppViewModel.RefreshPlayListSummaries();
                AppViewModel.UpdateMenuOptionsPlayList();
                // 曲库快照已刷新收藏和曲目。只有当前歌单被删除时需要重新映射可见详情。
                if (clearedSelection) _ = AppViewModel.RefreshPlayListSongMapping();
                AppViewModel.NotifySharedFavoriteChanged();
            }).ConfigureAwait(false);
        }
        finally { _remoteSyncPublishGate.Release(); }
    }
}
