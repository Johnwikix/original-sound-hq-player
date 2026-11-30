using System.Net;
using System.Text;
using System.Web;
using WinUIMusicPlayer.Services.RemoteSources;

internal sealed class SyncHttpFixture(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => respond(request, token);

    internal static string? Query(HttpRequestMessage request, string key) =>
        HttpUtility.ParseQueryString(request.RequestUri!.Query)[key];

    internal static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    internal static async Task RejectAsync(Func<Task> action, RemoteSyncFailure expected)
    {
        try { await action(); }
        catch (RemoteSyncException error)
        {
            Program.Check(error.Failure == expected, $"Expected {expected}, got {error.Failure}");
            return;
        }
        throw new CheckException($"Expected {expected} but the operation succeeded");
    }
}
