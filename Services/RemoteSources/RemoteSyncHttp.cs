using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.RemoteSources;

internal static class RemoteSyncHttp
{
    internal static async Task<T> ExecuteAsync<T>(Func<Action?, Task<T>> request, bool write, CancellationToken token)
    {
        bool dispatched = false;
        try
        {
            return await request(write ? () => dispatched = true : null).ConfigureAwait(false);
        }
        catch (WebDavException error)
        {
            throw Classify(error, dispatched);
        }
        catch (OperationCanceledException) when (dispatched || !token.IsCancellationRequested)
        {
            throw new RemoteSyncException(dispatched ? RemoteSyncFailure.UnknownWriteOutcome : RemoteSyncFailure.Connection);
        }
        catch (IOException)
        {
            throw new RemoteSyncException(dispatched ? RemoteSyncFailure.UnknownWriteOutcome : RemoteSyncFailure.Connection);
        }
        catch (RemoteSyncException error) when (dispatched && error.Failure == RemoteSyncFailure.InvalidResponse)
        {
            throw new RemoteSyncException(RemoteSyncFailure.UnknownWriteOutcome);
        }
    }

    internal static void PrepareWrite(HttpRequestMessage request)
    {
        // 在 HTTP/1.1 上，SocketsHttpHandler 可能重试未收到响应的无请求体操作。
        // 显式的零长度请求体防止一次已送达的变更在连接关闭后被自动重发。
        request.Content ??= new ByteArrayContent([]);
        request.Headers.ExpectContinue = false;
    }

    internal static RemoteSyncException Classify(WebDavException error, bool dispatched = false) =>
        new(error.Status switch
        {
            HttpStatusCode.Unauthorized => RemoteSyncFailure.Authentication,
            HttpStatusCode.Forbidden => RemoteSyncFailure.Forbidden,
            HttpStatusCode.NotFound => RemoteSyncFailure.NotFound,
            HttpStatusCode.RequestTimeout => dispatched ? RemoteSyncFailure.UnknownWriteOutcome : RemoteSyncFailure.Connection,
            >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError => RemoteSyncFailure.Rejected,
            _ when error is RemoteMediaConnectionNotEstablishedException => RemoteSyncFailure.Connection,
            _ when dispatched => RemoteSyncFailure.UnknownWriteOutcome,
            _ when error.Code is "AuthenticationFailed" or "AuthenticationRequired" => RemoteSyncFailure.Authentication,
            _ when error.Code is "InvalidDirectoryResponse" or "InvalidRedirect" or "UnexpectedContentEncoding" => RemoteSyncFailure.InvalidResponse,
            _ => RemoteSyncFailure.Connection
        }, error.Status);

    internal static RemoteSyncException InvalidResponse() => new(RemoteSyncFailure.InvalidResponse);
    internal static RemoteSyncException Forbidden() => new(RemoteSyncFailure.Forbidden);

    internal static void VerifyAccount(string? expectedAccountKey, RemoteAccountIdentity identity)
    {
        if (expectedAccountKey is not null && !string.Equals(expectedAccountKey, identity.AccountKey, StringComparison.Ordinal))
            throw new RemoteSyncException(RemoteSyncFailure.AccountChanged);
    }

    internal static string RequireName(string name, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > maxLength)
            throw new RemoteSyncException(RemoteSyncFailure.Rejected);
        foreach (char character in name.AsSpan())
            if (char.IsControl(character)) throw new RemoteSyncException(RemoteSyncFailure.Rejected);
        return name;
    }

    internal static long Timestamp(ReadOnlySpan<char> value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time.ToUnixTimeMilliseconds() : 0;
}
