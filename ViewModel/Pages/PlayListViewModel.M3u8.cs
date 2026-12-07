using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel
{
    public partial class PlayListViewModel
    {
        public bool IsPlaylistNoticeOpen { get; set => SetProperty(ref field, value); }
        public string PlaylistNoticeTitle { get; private set => SetProperty(ref field, value); } = string.Empty;
        public string PlaylistNoticeMessage { get; private set => SetProperty(ref field, value); } = string.Empty;
        public InfoBarSeverity PlaylistNoticeSeverity { get; private set => SetProperty(ref field, value); }

        public Task ImportM3u8Async(Func<M3u8ImportConflict, CancellationToken, Task<bool>> confirmReplace) =>
            RunPlaylistFileOperationAsync(async token =>
            {
                string[] paths = await ToolUtils.PickM3u8FilesAsync(token);
                if (paths.Length == 0) return;

                IsPlaylistNoticeOpen = false;
                const string progressKey = nameof(ImportM3u8Async);
                AppViewModel.Progress.Begin(progressKey, ToolUtils.GetString("M3u8ImportInProgress"));
                try
                {
                    var results = await MusicDatabaseService.ImportM3u8FilesAsync(paths, confirmReplace, token);
                    if (!AppViewModel.CanPublishState || results.Count == 0) return;

                    int imported = 0, updated = 0, unchanged = 0, declined = 0, conflicts = 0, failed = 0;
                    long unavailable = 0;
                    foreach (var result in results)
                    {
                        switch (result.Status)
                        {
                            case M3u8ImportStatus.Imported: imported++; break;
                            case M3u8ImportStatus.Updated: updated++; break;
                            case M3u8ImportStatus.Unchanged: unchanged++; break;
                            case M3u8ImportStatus.Declined: declined++; break;
                            case M3u8ImportStatus.Conflict: conflicts++; break;
                            case M3u8ImportStatus.Failed: failed++; break;
                        }
                        unavailable += result.UnavailableCount;
                    }
                    string message = string.Format(ToolUtils.GetString("M3u8ImportResultCounts"),
                        imported, updated, unchanged, declined, conflicts, failed);
                    if (unavailable > 0)
                        message += Environment.NewLine + string.Format(ToolUtils.GetString("M3u8ImportUnavailableCount"), unavailable);
                    InfoBarSeverity severity = InfoBarSeverity.Informational;
                    if (failed + conflicts + unavailable > 0) severity = InfoBarSeverity.Warning;
                    if (failed + conflicts > 0 && imported + updated + unchanged + declined == 0) severity = InfoBarSeverity.Error;
                    PublishPlaylistNotice(ToolUtils.GetString("M3u8ImportResult"), message, severity);
                }
                finally
                {
                    AppViewModel.Progress.Complete(progressKey);
                }
            }, "M3u8ImportFailed");

        public Task ExportPlayList(PlayList playList) => RunPlaylistFileOperationAsync(
            token => ToolUtils.ExportPlayListAsync(playList, MusicDatabaseService, token), "M3u8ExportFailed");

        private async Task RunPlaylistFileOperationAsync(Func<CancellationToken, Task> operation, string errorKey)
        {
            if (IsPlaylistOperationInProgress || !AppViewModel.IsInitialized) return;

            IsPlaylistOperationInProgress = true;
            try
            {
                await _tasks.RunAsync(async token =>
                {
                    await _playlistOperationGate.WaitAsync(token);
                    try { await operation(token); }
                    finally { _playlistOperationGate.Release(); }
                });
            }
            catch (OperationCanceledException) when (!AppViewModel.CanPublishState)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "歌单操作失败 {Operation}", errorKey);
                if (AppViewModel.CanPublishState)
                {
                    string message = errorKey == "Error" ? ex.Message : ToolUtils.GetString(errorKey);
                    PublishPlaylistNotice(ToolUtils.GetString("Error"), message, InfoBarSeverity.Error);
                }
            }
            finally
            {
                IsPlaylistOperationInProgress = false;
            }
        }

        private void PublishPlaylistNotice(string title, string message, InfoBarSeverity severity)
        {
            PlaylistNoticeTitle = title;
            PlaylistNoticeMessage = message;
            PlaylistNoticeSeverity = severity;
            IsPlaylistNoticeOpen = true;
        }
    }
}
