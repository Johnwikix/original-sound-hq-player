using SQLite;

namespace WinUIMusicPlayer.Model;

/// <summary>保存可跨重启恢复的标签写入快照；同一路径以最后一次编辑为准。</summary>
public sealed class PendingMetadataWrite
{
    /// <summary>排队时的具体版本身份；旧任务为零，须重新明确保存后才能回写。</summary>
    public int MusicId { get; set; }
    /// <summary>排队时的文件长度，防止同一路径被其他文件替换。</summary>
    public long FileLength { get; set; }
    /// <summary>排队时的 UTC 修改时间。</summary>
    public long FileLastWriteTicks { get; set; }
    /// <summary>获取或设置规范化文件路径。</summary>
    [PrimaryKey, Collation("NOCASE")]
    public string Path { get; set; } = "";
    /// <summary>获取或设置歌曲标题。</summary>
    public string Title { get; set; } = "";
    /// <summary>获取或设置专辑。</summary>
    public string Album { get; set; } = "";
    /// <summary>获取或设置艺术家。</summary>
    public string Author { get; set; } = "";
    /// <summary>获取或设置专辑艺术家的写入快照。</summary>
    public string AlbumArtist { get; set; } = "";
    /// <summary>获取或设置流派的写入快照。</summary>
    public string Genre { get; set; } = "";
    /// <summary>获取或设置作曲者的写入快照。</summary>
    public string Composer { get; set; } = "";
    /// <summary>获取或设置作词者的写入快照。</summary>
    public string Lyricist { get; set; } = "";
    /// <summary>获取或设置指挥的写入快照。</summary>
    public string Conductor { get; set; } = "";
    /// <summary>获取或设置目录编号的写入快照。</summary>
    public string CatalogNumber { get; set; } = "";
    /// <summary>获取或设置标签快照版本；0 表示旧任务没有采集可选标签，回写时须保留原文件值。</summary>
    public int MetadataVersion { get; set; }
    /// <summary>获取或设置曲序。</summary>
    public int TrackNumber { get; set; }
    /// <summary>获取或设置碟序。</summary>
    public int DiskNumber { get; set; }
    /// <summary>获取或设置年份。</summary>
    public int Year { get; set; }
    /// <summary>获取或设置封面快照。</summary>
    public byte[]? Cover { get; set; }
    /// <summary>获取或设置歌词。</summary>
    public string? Lyrics { get; set; }
    /// <summary>获取或设置 KRC 歌词。</summary>
    public string? Krc { get; set; } // Legacy queue recovery only; new requests never write this field.
    public string? LegacyLyrics { get; set; }
    public int LyricsSchemaVersion { get; set; }
    public LyricsFormat LyricsFormat { get; set; }
    public string? TranslationLrc { get; set; }
    public string? PronunciationLrc { get; set; }
    /// <summary>Unchanged, unsupported lyrics must not block metadata writes or erase existing file lyrics.</summary>
    public bool PreserveFileLyrics { get; set; }
    /// <summary>获取或设置已经报告的错误，避免重复通知。</summary>
    public string? LastError { get; set; }
    /// <summary>UTC 到期时间。旧任务和新编辑没有重试记录，立即可尝试。</summary>
    public long? RetryAfterUtcTicks { get; set; }
    public int? RetryCount { get; set; }
}
