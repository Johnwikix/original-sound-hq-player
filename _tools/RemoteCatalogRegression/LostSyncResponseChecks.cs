using System.Net;
using System.Net.Sockets;
using System.Text;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.RemoteSources;
using static Program;
using static SyncHttpFixture;

internal static class LostSyncResponseChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        using var http = new RemoteMediaHttp();
        await RunAsync(new NavidromeProvider(http), token);
        await RunAsync(new JellyfinProvider(http), token);
        Console.WriteLine("PASS real TCP response loss: neither protocol replays a dispatched play request inside HttpClient");
    }

    private static async Task RunAsync(IRemoteSyncProvider provider, CancellationToken token)
    {
        const string accountId = "0123456789abcdef0123456789abcdef";
        const string serverId = "abcdef0123456789abcdef0123456789";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Uri root = new($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        bool nav = provider.Kind == RemoteSourceKind.Navidrome;
        var session = new CatalogSession(root, "listener", "fixture", accountId, "fixture");
        var identity = nav ? new RemoteAccountIdentity(provider.Kind, root.AbsoluteUri.TrimEnd('/'), "listener") :
            new RemoteAccountIdentity(provider.Kind, serverId, accountId);
        int receives = 0;
        var serve = ServeAsync();
        try
        {
            await RejectAsync(() => provider.ReportPlaybackAsync(session, identity.AccountKey,
                new(accountId, 1_700_000_000_123), stop.Token), RemoteSyncFailure.UnknownWriteOutcome);
            Check(receives == 1, $"{provider.Kind} delivered a duplicate request after the server accepted it and closed");
        }
        finally
        {
            stop.Cancel();
            try { await serve; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        async Task ServeAsync()
        {
            while (true)
            {
                using var connection = await listener.AcceptTcpClientAsync(stop.Token);
                using var stream = connection.GetStream();
                using var lines = new StreamReader(stream, leaveOpen: true);
                string first = await lines.ReadLineAsync(stop.Token) ?? throw new CheckException("Missing HTTP request line");
                bool emptyBody = false;
                while (await lines.ReadLineAsync(stop.Token) is { Length: > 0 } header)
                    emptyBody |= header.Equals("Content-Length: 0", StringComparison.OrdinalIgnoreCase);
                if (first.Contains("/scrobble.view", StringComparison.Ordinal) || first.Contains("/UserPlayedItems/", StringComparison.Ordinal))
                {
                    Check(first.StartsWith("POST ", StringComparison.Ordinal) && emptyBody,
                        $"{provider.Kind} playback writes must use POST with Content-Length: 0");
                    Interlocked.Increment(ref receives);
                    connection.Client.Shutdown(SocketShutdown.Send);
                    continue;
                }
                string body = first switch
                {
                    _ when first.Contains("/ping.view", StringComparison.Ordinal) => """{"subsonic-response":{"status":"ok"}}""",
                    _ when first.Contains("/getUser.view", StringComparison.Ordinal) => """{"subsonic-response":{"status":"ok","user":{"username":"listener"}}}""",
                    _ when first.Contains("/Users/Me", StringComparison.Ordinal) => $$"""{"Id":"{{accountId}}"}""",
                    _ when first.Contains("/System/Info/Public", StringComparison.Ordinal) => $$"""{"Id":"{{serverId}}"}""",
                    _ => throw new CheckException("Unexpected local HTTP endpoint")
                };
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"),
                    stop.Token);
            }
        }
    }
}
