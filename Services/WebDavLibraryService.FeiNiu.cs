using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services;

public sealed partial class WebDavLibraryService
{
    private readonly Dictionary<int, HashSet<CancellationTokenSource>> _feiNiuRequests = [];

    internal async Task<T> UseFeiNiuAccountAsync<T>(WebDavSource source,
        Func<FeiNiuProvider, CatalogSession, CancellationToken, Task<T>> operation, CancellationToken token)
    {
        T result = default!;
        await RunSourceOperationAsync(async () =>
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
            request.Token.ThrowIfCancellationRequested();
            var current = await database.GetRemoteSourceAsync(source.Id).ConfigureAwait(false);
            lock (_gate)
            {
                if (_changingSources.Contains(source.Id) || current is not { Enabled: true, Kind: RemoteSourceKind.FeiNiu }
                    || current.ConfigurationRevision != source.ConfigurationRevision)
                    throw new FeiNiuSyncException(FeiNiuSyncFailure.AccountChanged);
                if (!_feiNiuRequests.TryGetValue(source.Id, out var requests)) _feiNiuRequests[source.Id] = requests = [];
                requests.Add(request);
            }

            var provider = (FeiNiuProvider)_catalog.Get(RemoteSourceKind.FeiNiu);
            try
            {
                var session = await ConnectCatalogAsync(current, provider, request.Token).ConfigureAwait(false);
                result = await operation(provider, session, request.Token).ConfigureAwait(false);
            }
            catch (FeiNiuSyncException e) when (e.Failure == FeiNiuSyncFailure.Authentication)
            {
                _catalog.Forget(current);
                throw;
            }
            catch (WebDavException e)
            {
                throw FeiNiuProvider.ClassifySyncFailure(e, dispatchedWrite: false);
            }
            catch (OperationCanceledException) when (!request.IsCancellationRequested)
            {
                throw new FeiNiuSyncException(FeiNiuSyncFailure.Connection);
            }
            finally
            {
                lock (_gate)
                    if (_feiNiuRequests.TryGetValue(source.Id, out var requests) && requests.Remove(request) && requests.Count == 0)
                        _feiNiuRequests.Remove(source.Id);
            }
        }).ConfigureAwait(false);
        return result;
    }

    partial void CancelFeiNiuOperations(int sourceId)
    {
        CancellationTokenSource[] active;
        lock (_gate)
        {
            if (!_feiNiuRequests.Remove(sourceId, out var requests)) return;
            active = [.. requests];
        }
        foreach (var request in active)
        {
            try { request.Cancel(); }
            catch (ObjectDisposedException) { /* It finished before cancellation was requested. */ }
        }
    }
}
