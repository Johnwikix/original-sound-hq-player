using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

public sealed partial class WebDavLibraryService
{
    private readonly Dictionary<int, (CancellationTokenSource Cancel, Task<bool> Work)> _scans = [];
    private Task _configuredScans = Task.CompletedTask;

    public Task ScanAsync(WebDavSource source) => ScanAsync(source, refreshScope: false);

    private Task<bool> ScanAsync(WebDavSource source, bool refreshScope, bool deferRefresh = false)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested || !source.Enabled || _changingSources.Contains(source.Id)) return Task.FromResult(false);
            if (_scans.TryGetValue(source.Id, out var previous) && !previous.Work.IsCompleted) return previous.Work;
            previous.Cancel?.Dispose();
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            var work = Task.Run(() => RunScanAsync(source, refreshScope, deferRefresh, cancel.Token));
            _scans[source.Id] = (cancel, work);
            return work;
        }
    }

    private readonly record struct ScanResult(WebDavScanStatus Status, bool Changed);

    private async Task<bool> RunScanAsync(WebDavSource source, bool refreshScope, bool deferRefresh, CancellationToken token)
    {
        if (refreshScope)
        {
            // The committed scope must be visible even if the follow-up scan is paused.
            await RefreshSavedScopeAsync(source.Id, _stop.Token).ConfigureAwait(false);
            if (token.IsCancellationRequested) return false;
        }
        if (!CanPublishCommittedSource) return false;
        var result = source.Kind == RemoteSourceKind.WebDav
            ? await ScanCoreAsync(source, token).ConfigureAwait(false)
            : await ScanCatalogAsync(source, token).ConfigureAwait(false);
        if (result is not { } completed) return false;
        if (completed.Changed && !deferRefresh) await RefreshScannedSongsAsync().ConfigureAwait(false);
        Publish(completed.Status);
        return completed.Changed && deferRefresh;
    }

    private async Task FinishConfiguredScansAsync(List<Task<bool>> scans)
    {
        bool[] changes = await Task.WhenAll(scans).ConfigureAwait(false);
        if (Array.IndexOf(changes, true) >= 0) await RefreshScannedSongsAsync().ConfigureAwait(false);
    }

    private async Task RefreshScannedSongsAsync()
    {
        if (_library is null || !CanPublishCommittedSource) return;
        // Cancel stops provider work. Earlier commits still need to reach the UI until application shutdown.
        try { await database.PublishLibrarySnapshotAsync(_stop.Token, preserveRows: true).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning("Remote library publication failed: {ErrorType}", ex.GetType().Name);
        }
    }

    public async Task CancelScanAsync(int sourceId)
    {
        Task? work = null;
        lock (_gate)
        {
            if (_scans.TryGetValue(sourceId, out var scan))
            {
                scan.Cancel.Cancel();
                work = scan.Work;
            }
        }
        if (work is not null) await work.ConfigureAwait(false);
    }
}
