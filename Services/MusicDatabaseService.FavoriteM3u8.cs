using CommunityToolkit.WinUI;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.LastFm;

namespace WinUIMusicPlayer.Services;

public partial class MusicDatabaseService
{
    private readonly object _favoriteTransferEditGate = new();
    private Dictionary<int, long>? _favoriteTransferEdits;
    private int _favoriteTransfers;
    private long _favoriteTransferEditVersion;

    public async Task<int> GetFavoriteM3u8CountAsync(CancellationToken token = default)
    {
        await WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        return await _dbConnection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM Song WHERE IsFavorite=1 AND MergedIntoSongId IS NULL").ConfigureAwait(false);
    }

    public async Task<FavoriteM3u8ExportPreview> PreviewFavoritesM3u8ExportAsync(CancellationToken token = default)
    {
        await WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        return await FavoriteM3u8Transfer.PreviewExportAsync(_dbConnection, token).ConfigureAwait(false);
    }

    public Task<FavoriteM3u8ExportResult> ExportFavoritesM3u8Async(string path, FavoriteM3u8ExportPreview preview,
        CancellationToken token = default) => FavoriteM3u8Transfer.WriteAsync(path, preview, token);

    public async Task<FavoriteM3u8ImportPreview> PreviewFavoritesM3u8Async(string path,
        IReadOnlyList<FavoriteM3u8PathMapping>? mappings = null, CancellationToken token = default)
    {
        await WhenInitialized.WaitAsync(token).ConfigureAwait(false);
        return await FavoriteM3u8Transfer.PreviewAsync(_dbConnection, path, mappings, token).ConfigureAwait(false);
    }

    public async Task<FavoriteM3u8ImportResult> ApplyFavoritesM3u8Async(FavoriteM3u8ImportPreview preview,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (preview.Candidates.Count == 0) return new(0, 0, Array.Empty<FavoriteM3u8Rejection>());
        await WhenInitialized.WaitAsync(token).ConfigureAwait(false);

        long editVersion;
        lock (_favoriteTransferEditGate)
        {
            _favoriteTransfers++;
            editVersion = _favoriteTransferEditVersion;
        }
        try
        {
            var lastFm = App.Services.GetRequiredService<LastFmService>();
            var commit = await lastFm.SaveFavoriteBatchAsync(tx =>
                FavoriteM3u8Transfer.ApplyInTransaction(tx, preview, token), token).ConfigureAwait(false);
            if (commit.Applied.Count > 0)
            {
                try { await PublishImportedFavoritesAsync(commit.Applied, editVersion).ConfigureAwait(false); }
                finally
                {
                    RemoteSyncDataChanged?.Invoke();
                    PublishRecommendationPreferencesChanged();
                }
            }
            return commit.Result;
        }
        finally
        {
            lock (_favoriteTransferEditGate)
                if (--_favoriteTransfers == 0) _favoriteTransferEdits = null;
        }
    }

    private void ObserveEditDuringFavoriteTransfer(int songId)
    {
        if (songId <= 0) return;
        lock (_favoriteTransferEditGate)
            if (_favoriteTransfers > 0)
                (_favoriteTransferEdits ??= [])[songId] = ++_favoriteTransferEditVersion;
    }

    private async Task PublishImportedFavoritesAsync(IReadOnlyList<FavoriteM3u8Transfer.AppliedFavorite> favorites,
        long editVersion)
    {
        await _libraryPublishGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Re-read after the write gate so a newer remote update or sort can win before publication.
            var state = await FavoriteM3u8Transfer.ReadCurrentFavoritesAsync(_dbConnection, favorites).ConfigureAwait(false);
            await App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
            {
                if (!AppViewModel.CanPublishState) return;
                foreach (var song in state)
                {
                    lock (_favoriteTransferEditGate)
                        if (_favoriteTransferEdits?.TryGetValue(song.Id, out long lastEdit) == true && lastEdit > editVersion)
                            continue;

                    foreach (var version in AppViewModel.FindVersions(song.Id))
                    {
                        version.IsFavorite = song.IsFavorite;
                        version.Order = song.FavoriteOrder;
                    }
                    if (AppViewModel.CurrentPlayingMusic is { } current && current.SongId == song.Id)
                    {
                        current.IsFavorite = song.IsFavorite;
                        current.Order = song.FavoriteOrder;
                    }
                }
                AppViewModel.NotifyIdIndexChanged();
                AppViewModel.NotifySharedFavoriteChanged();
                AppViewModel.RefreshAllViews();
            }).ConfigureAwait(false);
        }
        finally { _libraryPublishGate.Release(); }
    }
}
