using SQLite;

namespace WinUIMusicPlayer.Model
{
    public class PlayListMusic
    {
        [PrimaryKey, AutoIncrement]
        public int Id { get; set; }
        public int PlayListId { get; set; }
        public int MusicId { get; set; }
        /// <summary>获取或设置共享歌曲身份；MusicId 保留原始来源信息。</summary>
        public int SongId { get; set; }
        /// <summary>获取或设置固定版本；空值表示跟随歌曲策略。</summary>
        public int? RequestedMusicId { get; set; }
        public int Order { get; set; }
        public string? RemoteTrackGuid { get; set; }
        public int? RemoteSourceId { get; set; }
        public string? RemoteAccountKey { get; set; }
        public string? M3u8Path { get; set; }
        public string? M3u8ExtInfo { get; set; }
        public string? M3u8Cue { get; set; }
        public string? M3u8CueStart { get; set; }
        public string? M3u8CueStop { get; set; }
    }
}
