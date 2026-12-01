using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services
{
    // Only persistence, credentials and source settings are adapted. Availability, cache, HTTP,
    // loopback, IPC monitoring, recovery and UI dispatch all run production implementations.
    public sealed class MusicDatabaseService
    {
        public Task<List<WebDavSource>> GetRemoteSourcesAsync() => Task.FromResult<List<WebDavSource>>([new(10)]);
    }
    public sealed partial class WebDavLibraryService(MusicDatabaseService database, WebDavTransport transport,
        RemoteAudioCache cache, ILogger<WebDavLibraryService> logger) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly object _gate = new();
        private readonly HashSet<int> _changingSources = [];
        private AppViewModel? _library;
        public WebDavEntry Entry = new("/dav/tone.flac", "tone.flac", false, 3 * 1024 * 1024 + 137, "\"v1\"", null);
        public string Root = "";
        public bool RejectCredentials;
        public int MissingTrack;
        public int MissingAtOrigin;
        public RemoteSourceKind SourceKind;
        public string Extension = "";
        public TaskCompletionSource? BlockAudioOpening;
        internal WebDavConnection? LiveConnection;
        internal readonly Dictionary<int, LiveTrack> LiveSources = [];
        internal TaskCompletionSource? StalledPreload;
        internal sealed record LiveTrack(RemoteSourceKind Kind, TrackRow Row, Func<CancellationToken, Task> Probe,
            Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> Open);
        public sealed record TrackRow(WebDavEntry Entry, bool Missing, string Extension, string ResourcePath)
        {
            public string Href => Entry.Href;
            public string ETag => Entry.ETag;
            public long Length => Entry.Length;
        }
        public int Connects;
        public event Action<int, bool>? SourceAvailabilityChanged;
        internal event Action<int, bool>? PlaybackSourceChanged;
        internal CancellationToken StoppingToken => _stop.Token;
        public void Attach(AppViewModel state) => _library = state;
        public WebDavConnection Connect(WebDavSource source)
        {
            Interlocked.Increment(ref Connects);
            if (RejectCredentials) throw new InvalidOperationException("cached playback requested credentials");
            return LiveConnection ?? new(new Uri(Root), "", "");
        }
        public Task<(WebDavSource Source, TrackRow Track)> ResolveAsync(Music music)
        {
            if (music.Id == MissingTrack)
                return Task.FromException<(WebDavSource, TrackRow)>(new WebDavException("ResourceMissing"));
            if (LiveSources.TryGetValue(music.SourceId, out var configured))
                return Task.FromResult((new WebDavSource(music.SourceId) { Kind = configured.Kind }, configured.Row));
            return Task.FromResult((new WebDavSource(music.SourceId) { Kind = SourceKind },
                new TrackRow(Entry, music.Id == MissingAtOrigin, Extension, music.Path)));
        }
        public static string GetResourceIdentity(TrackRow track) => track.ResourcePath;
        private Task<bool> IsCurrentSourceAsync(WebDavSource source) => Task.FromResult(true);
        private Task ProbeCatalogAsync(WebDavSource source, CancellationToken token) =>
            LiveSources.TryGetValue(source.Id, out var live) ? live.Probe(token) : transport.ProbeAsync(Connect(source), token);
        public Func<long?, long?, bool, CancellationToken, Task<WebDavResponse>> CreateAudioOpener(WebDavSource source, TrackRow track)
        {
            var connection = new Lazy<WebDavConnection>(() => Connect(source));
            return async (start, end, foreground, token) =>
            {
                if (BlockAudioOpening is { } gate)
                {
                    gate.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                }
                if (!foreground && StalledPreload is { } stalled)
                {
                    stalled.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                }
                if (LiveSources.TryGetValue(source.Id, out var live))
                    return await live.Open(start, end, foreground, token).ConfigureAwait(false);
                return await transport.OpenAsync(connection.Value, track.Href, start, end, foreground, token).ConfigureAwait(false);
            };
        }
        public static WebDavEntry ToEntry(TrackRow track) => track.Entry;
        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            Task[] pending;
            lock (_gate) pending = [.. _probeWork];
            await Task.WhenAll(pending);
            _stop.Dispose();
        }
    }
}
namespace WinUIMusicPlayer.Utils
{
    public static class WebDavText { public static string Error(string code) => code; }
}
