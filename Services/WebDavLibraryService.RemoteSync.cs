using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services;

public sealed partial class WebDavLibraryService
{
    private readonly Dictionary<int, HashSet<CancellationTokenSource>> _syncRequests = [];

    internal RemoteSyncCapabilities? GetSyncCapabilities(RemoteSourceKind kind) =>
        kind == RemoteSourceKind.WebDav ? null : (_catalog.Get(kind) as IRemoteSyncProvider)?.Capabilities;

    internal async Task<T> UseSyncAccountAsync<T>(WebDavSource source,
        Func<IRemoteSyncProvider, CatalogSession, CancellationToken, Task<T>> operation, CancellationToken token)
    {
        T result = default!;
        await RunSourceOperationAsync(async () =>
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
            request.Token.ThrowIfCancellationRequested();
            var current = await database.GetRemoteSourceAsync(source.Id).ConfigureAwait(false);
            if (source.Kind == RemoteSourceKind.WebDav || _catalog.Get(source.Kind) is not IRemoteSyncProvider provider)
                throw new RemoteSyncException(RemoteSyncFailure.Rejected);
            lock (_gate)
            {
                if (_changingSources.Contains(source.Id) || current is not { Enabled: true }
                    || current.Kind != source.Kind || current.ConfigurationRevision != source.ConfigurationRevision)
                    throw new RemoteSyncException(RemoteSyncFailure.AccountChanged);
                if (!_syncRequests.TryGetValue(source.Id, out var requests)) _syncRequests[source.Id] = requests = [];
                requests.Add(request);
            }

            try
            {
                var session = await ConnectCatalogAsync(current, provider, request.Token).ConfigureAwait(false);
                result = await operation(provider, session, request.Token).ConfigureAwait(false);
            }
            catch (RemoteSyncException e) when (e.Failure == RemoteSyncFailure.Authentication)
            {
                _catalog.Forget(current);
                throw;
            }
            catch (WebDavException e)
            {
                var failure = provider.ClassifyConnectionFailure(e);
                if (failure.Failure == RemoteSyncFailure.Authentication) _catalog.Forget(current);
                throw failure;
            }
            catch (OperationCanceledException) when (!request.IsCancellationRequested)
            {
                throw new RemoteSyncException(RemoteSyncFailure.Connection);
            }
            finally
            {
                lock (_gate)
                    if (_syncRequests.TryGetValue(source.Id, out var requests) && requests.Remove(request) && requests.Count == 0)
                        _syncRequests.Remove(source.Id);
            }
        }).ConfigureAwait(false);
        return result;
    }

    partial void CancelSyncOperations(int sourceId)
    {
        CancellationTokenSource[] active;
        lock (_gate)
        {
            if (!_syncRequests.Remove(sourceId, out var requests)) return;
            active = [.. requests];
        }
        foreach (var request in active)
        {
            try { request.Cancel(); }
            catch (ObjectDisposedException) { /* It finished before cancellation was requested. */ }
            catch (AggregateException) { logger.LogWarning("A remote sync cancellation callback failed for source {SourceId}.", sourceId); }
        }
    }
}
