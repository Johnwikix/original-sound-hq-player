using System;

namespace WinUIMusicPlayer.Model;

/// <summary>详情入口。null 来源沿用当前队列；文件详情固定打开的文件，曲库详情可管理同组版本。</summary>
public sealed record MusicDetailsRequest(Music Music, Type? PlaybackPage, long QueueEntryId = 0, bool ExactVersion = true,
    int PlaylistEntryId = 0, bool IsFileDetails = false);
