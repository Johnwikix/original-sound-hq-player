using Microsoft.Extensions.DependencyInjection;
using System;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.WebService;

namespace WinUIMusicPlayer.Utils;

public partial class ToolUtils
{
    private static readonly SemaphoreSlim RemoteCoverMatchSlot = new(1, 1);
    private static readonly Lock RemoteCoverMatchState = new();
    private static CancellationTokenSource? _activeRemoteCoverMatch;

    internal static void CancelRemoteCoverMatch()
    {
        lock (RemoteCoverMatchState)
            _activeRemoteCoverMatch?.Cancel();
    }

    private static async Task<byte[]> GetRemoteRawImageAsync(CoverRequest version, bool isManual, CancellationToken token)
    {
        int generation = PlaybackCoverCache.Generation;
        var library = App.Services.GetRequiredService<WebDavLibraryService>();
        var (bytes, canMatch) = await library.ReadCoverResultAsync(version, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!version.IsCurrent()) return [];
        if (bytes.Length != 0 || !canMatch || isManual || !AppSettings.IsAutoCoverEnabled ||
            !string.IsNullOrEmpty(version.CoverOverridePath)) return bytes;

        // A slow search in the library must not indefinitely delay the now-playing cover.
        using var matching = CancellationTokenSource.CreateLinkedTokenSource(token);
        matching.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await RemoteCoverMatchSlot.WaitAsync(matching.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return [];
        }
        try
        {
            // Another cover consumer may have filled the cache while this request was waiting.
            if (!version.IsCurrent()) return [];
            (bytes, canMatch) = await library.ReadCoverResultAsync(version, matching.Token).ConfigureAwait(false);
            matching.Token.ThrowIfCancellationRequested();
            if (!version.IsCurrent()) return [];
            if (bytes.Length != 0 || !canMatch || !AppSettings.IsAutoCoverEnabled) return bytes;

            lock (RemoteCoverMatchState)
            {
                if (!AppSettings.IsAutoCoverEnabled) return [];
                _activeRemoteCoverMatch = matching;
            }
            try
            {
                var matched = await App.Services.GetRequiredService<LrcService>()
                    .GetMixedCoverImageAsync(version.Title, version.Author, version.Album, matching.Token).ConfigureAwait(false);
                matching.Token.ThrowIfCancellationRequested();
                if (matched is not { Length: > 0 } || !version.IsCurrent()) return [];
                bool accepted = await library.CacheMatchedCoverAsync(version, matched, matching.Token, generation).ConfigureAwait(false);
                matching.Token.ThrowIfCancellationRequested();
                return accepted && version.IsCurrent() ? matched : [];
            }
            finally
            {
                lock (RemoteCoverMatchState)
                    _activeRemoteCoverMatch = null;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && matching.IsCancellationRequested)
        {
            return [];
        }
        finally
        {
            RemoteCoverMatchSlot.Release();
        }
    }

}
