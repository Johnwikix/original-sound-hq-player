using System.Collections.Generic;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

/// <summary>在 UI 线程按同一份库/成员快照更新歌单卡片；封面与详情默认排序一致。</summary>
internal static class PlaylistSummaryProjection
{
    internal static bool IsImportedTrackMissing(Music? music, PlayListMusic relation) =>
        music is null || music.IsDetached || music.IsCueContainer || music.IsCueTrack && !music.CueMappingActive ||
        music.IsMissing && !music.IsRemoteCached ||
        relation.M3u8Cue is not null && !MusicPlaylistFile.MatchesCueRange(MusicPlaylistFile.Entry.From(relation), music);

    public static void Refresh(IReadOnlyList<PlayList> playlists, IReadOnlyList<PlayListMusic> mappings, LibraryQueries queries)
    {
        if (playlists.Count == 0) return;
        var summaries = new Dictionary<int, (int Count, int Order, Music? Cover)>(playlists.Count);
        for (int i = 0; i < playlists.Count; i++)
            summaries.TryAdd(playlists[i].Id, (0, int.MinValue, null));

        // 一次遍历所有成员，避免每张卡片扫描、排序、分配整份歌单。
        for (int i = 0; i < mappings.Count; i++)
        {
            var mapping = mappings[i];
            if (!summaries.TryGetValue(mapping.PlayListId, out var summary)) continue;
            var music = mapping.RequestedMusicId is int fixedId ? queries.FindById(fixedId)
                : mapping.SongId > 0 ? queries.FindDisplayVersion(mapping.SongId) : queries.FindById(mapping.MusicId);
            if (mapping.M3u8Path is not null && IsImportedTrackMissing(music, mapping)) music = null;
            if (music is null && mapping.M3u8Path is null && mapping.RemoteTrackGuid is not { Length: > 0 }) continue;
            summary.Count++;
            if (music is not null && (summary.Cover is null || mapping.Order > summary.Order))
            {
                summary.Order = mapping.Order;
                summary.Cover = music;
            }
            summaries[mapping.PlayListId] = summary;
        }

        for (int i = 0; i < playlists.Count; i++)
        {
            var playlist = playlists[i];
            var summary = summaries[playlist.Id];
            playlist.SongCount = summary.Count;
            playlist.CoverMusic = summary.Cover;
        }
    }
}
