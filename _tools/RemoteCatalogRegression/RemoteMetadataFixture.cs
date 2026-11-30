using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.WebDav;

// Native metadata probing is outside this catalog and SQLite regression.
public sealed record RemoteMetadata(string Title, string Artist, string Album, int Track, int Disc, int Year,
    int SampleRate, int Channels, int BitDepth, int BitRate, double DurationMs,
    AdditionalMusicMetadata? AdditionalMetadata = null, string CodecId = "", int EncodingKind = 0);
