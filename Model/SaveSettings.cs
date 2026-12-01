using AnimatedWin2dControls.Enums;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;
using AnimatedWin2dControls.Controls.AnimatedTextBlock.Enums;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Xaml;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Model
{
    public partial class SaveSettings
    {
        /// <summary>兼容旧 Settings.json 的音频字段；迁移成功后写出时清空。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public BassPlayerIpc.Shared.DspSettings? Dsp { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public BassPlayerIpc.Shared.DeviceCorrections? DeviceCorrections { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? OutputMode { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? Latency { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? BassOutputDeviceId { get; set; }
        /// <summary>获取或设置稳定的 WASAPI 端点 ID。</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? WasapiEndpointId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? BassASIODeviceId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? IsFadeEnabled { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DeviceFriendlyName { get; set; }
        [JsonPropertyName("DefualtEntry")]
        // 保留旧 JSON 缺少字段时的历史默认；只有真正的新配置使用 CreateForNewUser。
        public string DefaultEntry { get; set; } = "AddFolder";
        /// <summary>创建首次启动或重置配置，既有配置的反序列化默认保持兼容。</summary>
        public static SaveSettings CreateForNewUser() => new() { DefaultEntry = "Home" };
        [JsonPropertyName("DefualtPlayList")]
        public string DefaultPlayList { get; set; } = "song";
        public string AppStyle { get; set; } = "TransparentAcrylic";
        public string WindowBackgroundImagePath { get; set; } = string.Empty;
        public double WindowBackgroundBlurAmount { get; set; } = 20;
        public float CustomAcrylicOpacity { get; set; } = 0.5f;
        public uint CustomColorArgb { get; set; } = 0xFF808080u;
        public uint LyricsCustomColorRgb { get; set; } = 0x00FFFFFFu;
        public bool IsCustomLyricsColorEnabled { get; set; } = false;
        public string AppTheme { get; set; } = "Default";
        public bool IsLyricsEdgeFeatheringEffectEnabled { get; set; } = true;
        public bool IsFanLyricsEnabled { get; set; }
        public int FanLyricsAngle { get; set; } = 30;
        public bool Is3DLyricsEnabled { get; set; }
        public bool IsAuto3DLyricsEnabled { get; set; }
        public int Lyrics3DXAngle { get; set; }
        public int Lyrics3DYAngle { get; set; }
        public int Lyrics3DZAngle { get; set; }
        public int Lyrics3DDepth { get; set; } = 800;
        public WordByWordEffectMode WordByWordEffectMode { get; set; }

        public float LyricsBlurAmount { get; set; } = 5f;
        public bool IsRunningBackend { get; set; } = true;
        public string LocalLyricsFormatOrder { get; set; } = "krc,qrc,lrc,ttml";
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LyricsSourceOrder { get; set; }
        // 兼容只支持文件和数据库排序的旧设置。
        public bool PreferDatabaseLyrics { get; set; }
        public bool IsAutoLyricsEnabled { get; set; } = true;
        public bool IsLyricsTranslationEnabled { get; set; } = true;
        public bool IsLyricsPronunciationEnabled { get; set; } = true;
        public bool IsMandarinPronunciationEnabled { get; set; } = true;
        public bool IsCantonesePronunciationEnabled { get; set; } = true;
        public bool IsJapanesePronunciationEnabled { get; set; } = true;
        public bool IsKoreanPronunciationEnabled { get; set; } = true;
        public bool IsAutoCoverEnabled { get; set; } = true;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? IsDopEnabled { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? ExperimentalSurround51 { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? ExperimentalAtmosPassthrough { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? DsdGain { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? DsdPcmFreq { get; set; }
        public bool IsPlayDetailBtnVisible { get; set; } = true;
        public int CoverSize { get; set; } = 150;
        public AnimatedTextEffect Win2dTextEffectType { get; set; } = AnimatedTextEffect.TextDefaultEffect;
        public bool IsFluidBackgroundEnabled { get; set; } = true;
        public AnimatedWin2dControls.Controls.PlaybackSpectrumOptions PlaybackSpectrum { get; set; } = new();
        public bool PlaybackHdrEnabled { get; set; }
        public double PlaybackHdrReferenceWhiteNits { get; set; } = 300;
        public double PlaybackHdrPeakNits { get; set; } = 600;
        public int BackgroundShader { get; set; } = 0;   // 0=Fluid, 1=PS3XMB, 2=RotatingMesh, 3=LiquidFlow, 4=GradientFlow, 5=WavyBackground, 6=ChromaticResonance (与 BackgroundShaderMode 枚举一致)
        public bool IsFogEffectEnabled { get; set; } = false;
        public bool IsSnowEffectEnabled { get; set; } = false;
        public bool IsRaindropEffectEnabled { get; set; } = false;
        public bool IsFolderWatchEnabled { get; set; } = true;
        public bool IsCustomAppSize { get; set; } = false;
        public int AppWidth { get; set; } = 1280;
        public int AppHeight { get; set; } = 810;
        public string ApplicationFont { get; set; } = "Segoe UI";
        public bool UseIndependentLyricsFont { get; set; }
        // 保留旧键：GlobalFont 历来保存普通歌词字体，与程序字体分别持久化。
        public string GlobalFont { get; set; } = "Segoe UI";
        public bool IsGlobalFontSizeEnabled { get; set; } = false;
        public double GlobalFontSize { get; set; } = 32;
        public bool IsUpdateBackDrop { get; set; } = false;
        [JsonConverter(typeof(JsonStringEnumConverter<CanvasHorizontalAlignment>))]
        public CanvasHorizontalAlignment LyricsAlignment { get; set; } = CanvasHorizontalAlignment.Left;
        [JsonConverter(typeof(JsonStringEnumConverter<TextAlignment>))]
        public TextAlignment PlayingDetailAlignment { get; set; } = TextAlignment.Left;
        public bool UsePlayingDetailAlignmentInPortrait { get; set; } = false;
        public bool IsMusicInfoVisible { get; set; } = true;
        public bool ShowAudioQualityBadges { get; set; } = true;
        public int LyricsMargin { get; set; } = 20;
        public string MusicCoverCache { get; set; } = string.Empty;
        public bool UseImageDominantTheme { get; set; } = false;
        public bool EnableLightWave { get; set; } = true;
        public int PaletteAlgorithm { get; set; } = 0;
        public double CharFloatAmount { get; set; } = 5.0;
        public double CharScaleAmount { get; set; } = 110.0;
        public double GlowAmount { get; set; } = 5.0;
        public double LongSyllableThreshold { get; set; } = 700.0;
        public double PlayingLineTopOffsetPercent { get; set; } = 40.0;
        public double TranslatedOpacityPercent { get; set; } = 60.0;
        public double UnplayedOpacityPercent { get; set; } = 50.0;
        public double TargetFrameRate { get; set; } = 120.0;
        [JsonConverter(typeof(LyricsEasingTypeJsonConverter))]
        public EasingType ScrollEasingType { get; set; } = EasingType.FlowWave;
        [JsonConverter(typeof(LyricsEaseModeJsonConverter))]
        public EaseMode ScrollEasingMode { get; set; } = EaseMode.FlowWave;
        public List<string> PlayOrPauseShortcut { get; set; } = new List<string> { "Ctrl", "Alt", "P" };
        public List<string> NextSongShortcut { get; set; } = new List<string> { "Ctrl", "Alt", "Right" };
        public List<string> PreviousSongShortcut { get; set; } = new List<string> { "Ctrl", "Alt", "Left" };
        public List<string> VolumeUpShortcut { get; set; } = new List<string> { "Ctrl", "Alt", "Up" };
        public List<string> VolumeDownShortcut { get; set; } = new List<string> { "Ctrl", "Alt", "Down" };
        public List<string> TogglePlayingDetailShortcut { get; set; } = new List<string> { "Ctrl", "Alt", "Q" };
        public List<string> BackShortcut { get; set; } = new List<string> { "Ctrl", "Alt", "B" };
        public List<string> ShowWindowShortcut { get; set; } = new List<string> { "Ctrl", "Alt", "W" };
        public List<string> ToggleFullScreenShortcut { get; set; } = new List<string> { "Ctrl", "Alt", "F" };
        public List<string> ToggleDesktopLyricsShortcut { get; set; } = new List<string> { "Ctrl", "Alt", "D" };
        public List<string> ToggleDesktopLyricsLockShortcut { get; set; } = new List<string> { "Ctrl", "Alt", "L" };
        public List<string> ToggleDesktopLyricsKaraokeShortcut { get; set; } = new List<string> { "Ctrl", "Alt", "K" };
        public List<string> ResetDesktopLyricsShortcut { get; set; } = new List<string> { "Ctrl", "Alt", "R" };
        public bool EnableGlobalHotKey { get; set; } = false;
        public string ArtistSplitSymbols { get; set; } = ", ; / 、 & feat. :";
        public bool AutoHideDesktopLyricsOnPlayingDetail { get; set; } = false;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? AutoHideDesktopLyricsFloatingOnPlayingDetail { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? AutoHideDesktopLyricsTaskbarOnPlayingDetail { get; set; }
        public bool IsDesktopLyricsEnabled { get; set; } = false;
        public bool IsDesktopLyricsLocked { get; set; } = false;
        public bool IsDesktopLyricsKaraokeEnabled { get; set; } = true;
        public string DesktopLyricsMode { get; set; } = "Floating";
        public double DesktopLyricsFontSize { get; set; } = 36;
        public int DesktopLyricsTaskbarLyricsWidth { get; set; } = 640;
        public bool UseIndependentDesktopLyricsFont { get; set; }
        public string DesktopLyricsFontFamily { get; set; } = "Segoe UI";
        public uint DesktopLyricsColorRgb { get; set; } = 0x00FFFFFFu;
        public bool IsDesktopLyricsCustomColorEnabled { get; set; } = false;
        public bool IsDesktopLyricsTranslationEnabled { get; set; } = true;
        public bool IsDesktopLyricsPronunciationEnabled { get; set; } = true;
        public bool IsDesktopLyricsGlowEnabled { get; set; } = true;
        public bool IsDesktopLyricsCharFloatEnabled { get; set; } = true;
        public bool IsDesktopLyricsCharScaleEnabled { get; set; } = true;
        public double DesktopLyricsLongSyllableThreshold { get; set; } = 700.0;
        public double DesktopLyricsGlowAmount { get; set; } = 5.0;
        public double DesktopLyricsCharFloatAmount { get; set; } = 5.0;
        public double DesktopLyricsCharScaleAmount { get; set; } = 110.0;
        /// <summary>桌面歌词阴影强度（0–100%）：0 = 关闭（渲染直接跳过阴影）；50 = 单层满强度；100 = 双重叠加。</summary>
        public double DesktopLyricsShadowAmount { get; set; } = 50.0;
        public int DesktopLyricsFontWeight { get; set; } = 400;
        public int LyricsFontWeight { get; set; } = 700;
    }
}
