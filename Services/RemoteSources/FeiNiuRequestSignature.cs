using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace WinUIMusicPlayer.Services.RemoteSources;

internal static class FeiNiuRequestSignature
{
    // The Web client uses this public compatibility signature in addition to the music-token session.
    private const string Prefix = "NDzZTVxnRKP8Z0jXg1VAMonaG8akvh";
    private const string MusicKey = "6D5602D4-A342-4799-A0F0-BB795E7167D0";

    internal static void Add(HttpRequestMessage request, ReadOnlySpan<byte> body = default)
    {
        var uri = request.RequestUri!;
        string nonce = CatalogJson.Number(RandomNumberGenerator.GetInt32(100000, 1000000));
        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        string payload = Digest(request.Method == HttpMethod.Get ? Encoding.UTF8.GetBytes(Query(uri)) : body);
        string signature = Digest(Encoding.UTF8.GetBytes($"{Prefix}_{uri.AbsolutePath}_{nonce}_{timestamp}_{payload}_{MusicKey}"));
        request.Headers.TryAddWithoutValidation("authx", $"nonce={nonce}&timestamp={timestamp}&sign={signature}");
    }

    private static string Query(Uri uri)
    {
        if (uri.Query.Length == 0) return "";
        var parts = new List<(string Key, string Value)>();
        foreach (string component in uri.Query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = component.IndexOf('=');
            string key = WebUtility.UrlDecode(separator < 0 ? component : component[..separator]);
            string value = separator < 0 ? "" : WebUtility.UrlDecode(component[(separator + 1)..]);
            if (value is not ("null" or "undefined")) parts.Add((key, value));
        }
        // Each request is built here with a unique key. Decoding URLSearchParams yields the original values.
        parts.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Key, right.Key));
        var result = new StringBuilder();
        foreach (var (key, value) in parts)
        {
            if (result.Length > 0) result.Append('&');
            result.Append(key).Append('=').Append(value);
        }
        return result.ToString();
    }

    private static string Digest(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[16];
        MD5.HashData(bytes, hash);
        return Convert.ToHexStringLower(hash);
    }
}
