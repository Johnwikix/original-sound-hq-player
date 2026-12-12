using SQLite;
using System;
using System.Security.Cryptography;
using System.Text;

namespace WinUIMusicPlayer.Model;

public enum RemoteSourceKind { WebDav, Jellyfin, Navidrome, FeiNiu }

/// <summary>远程来源的持久配置。密码单独保存在 Windows 凭据库。</summary>
public sealed class WebDavSource
{
    [PrimaryKey, AutoIncrement] public int Id { get; set; }
    public string Name { get; set; } = "";
    public string BaseUri { get; set; } = "";
    public string UserName { get; set; } = "";
    public string CredentialKey { get; set; } = Guid.NewGuid().ToString("N");
    public string TrustedCertificateOrigin { get; set; } = "";
    public string TrustedCertificateSha256 { get; set; } = "";
    public string Roots { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool ScanOnStartup { get; set; }
    public bool ReadMetadata { get; set; } = true;
    public DateTime LastScanUtc { get; set; }
    public RemoteSourceKind Kind { get; set; }
    public int ConfigurationRevision { get; set; }

    // Portable identity for an authenticated DAV catalog; neither the URI nor the login is exported.
    internal static string? GetDavCatalogNamespace(string address, string login)
    {
        if (string.IsNullOrWhiteSpace(login) || !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return null;
        string endpoint = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"0\n{endpoint}\n{login}"))).ToLowerInvariant();
    }
}

/// <summary>稳定的远程文件映射。Href 保存 DAV 路径或协议的曲目 ID。</summary>
public sealed class RemoteTrack
{
    [PrimaryKey] public int MusicId { get; set; }
    [Indexed] public int SourceId { get; set; }
    private string? _locatorHrefHash;
    public string Href
    {
        get;
        set
        {
            if (field != value) _locatorHrefHash = null;
            field = value;
        }
    } = "";

    [System.Text.Json.Serialization.JsonIgnore]
    public string? LocatorHrefHash
    {
        get => _locatorHrefHash ??= string.IsNullOrWhiteSpace(Href) ? null
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Href))).ToLowerInvariant();
        set => _locatorHrefHash = value;
    }
    public string ParentHref { get; set; } = "";
    public long Length { get; set; } = -1;
    public string ETag { get; set; } = "";
    public string Modified { get; set; } = "";
    public string MetadataState { get; set; } = "Pending";
    public string SeenRun { get; set; } = "";
    public bool Missing { get; set; }
    public string ResourcePath { get; set; } = "";
    public string Extension { get; set; } = "";
    public string CoverId { get; set; } = "";
}

/// <summary>保留原表结构。第 1 行控制播放缓存，第 2 行控制整个缓存目录的容量。</summary>
public sealed class WebDavCacheSettings
{
    [PrimaryKey] public int Id { get; set; } = 1;
    public bool Enabled { get; set; }
    public int LimitGiB { get; set; } = 10;
    [Ignore] public bool DiskLimitEnabled { get; set; }
}
