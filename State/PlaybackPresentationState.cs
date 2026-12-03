using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl;
using AnimatedWin2dControls.Impressionist;
using WinUIMusicPlayer.Model;
namespace WinUIMusicPlayer.State;

/// <summary>当前歌曲的共享展示数据；解析、图像解码与资源收尾由展示服务拥有。</summary>
public sealed class PlaybackPresentationState : ObservableObject
{
    public List<LyricLine> UILyrics { get; set => SetProperty(ref field, value); } = [];
    public string SourceMusicInfo { get; set => SetProperty(ref field, value); } = "";
    private (Music? Music, string Hash) _playbackCover = (null, "");
    public string LyricPageBackgroundHash => _playbackCover.Hash;
    internal Music? PlaybackCoverMusic => _playbackCover.Music;

    internal void PublishPlaybackCover(Music? music, string hash)
    {
        var previous = _playbackCover;
        _playbackCover = (music, hash);
        // The taskbar enables its loader after the compiled hash binding sees the new value.
        if (previous.Hash != hash) OnPropertyChanged(nameof(LyricPageBackgroundHash));
        if (!ReferenceEquals(previous.Music, music)) OnPropertyChanged(nameof(PlaybackCoverMusic));
    }

    public (PaletteResult? Palette, ArtworkPixelData? Artwork) LyricPageBackdrop { get; set => SetProperty(ref field, value); }
    public int LastLyricIndex { get; set; } = -1;
    public TimeSpan LyricsDurationTime { get; set; } = TimeSpan.Zero;
}
