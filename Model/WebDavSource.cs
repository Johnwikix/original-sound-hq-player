using SQLite;
using System;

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
}

/// <summary>稳定的远程文件映射。Href 保存 DAV 路径或协议的曲目 ID。</summary>
public sealed class RemoteTrack
{
    [PrimaryKey] public int MusicId { get; set; }
    [Indexed] public int SourceId { get; set; }
    public string Href { get; set; } = "";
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

/// <summary>音频缓存缺省关闭，容量独立管理；位置统一使用 MusicCoverCache。</summary>
public sealed class WebDavCacheSettings
{
    [PrimaryKey] public int Id { get; set; } = 1;
    public bool Enabled { get; set; }
    public int LimitGiB { get; set; } = 10;
}
