using BassPlayerIpc.Shared;
using Microsoft.UI.Xaml;
using System;
using System.Collections.Generic;
using WinUIMusicPlayer.Controls;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Model
{
    public static partial class AppSettings
    {
        /// <summary>保存 PCM 音效偏好；DSD 旁路时仍保留。</summary>
        public static event EventHandler? OutputSettingsChanged;
        public static event EventHandler? OutputSettingsUpdated;
        public static event EventHandler? EqUpdated;
        public static void OnOutputSettingsChanged()
        {
            OutputSettingsChanged?.Invoke(null, EventArgs.Empty);
        }

        public static void OnOutputSettingsUpdated()
        {
            OutputSettingsUpdated?.Invoke(null, EventArgs.Empty);
        }
        public static void OnEqUpdated()
        {
            EqUpdated?.Invoke(null, EventArgs.Empty);
        }
        public static string OutputMode { get; set; } = "DirectSound";
        public static int BassOutputDeviceId { get; set; } = -1;
        /// <summary>获取或设置稳定的 WASAPI 端点 ID；null 表示默认设备或旧设置。</summary>
        public static string? WasapiEndpointId { get; set; }
        public static int BassASIODeviceId { get; set; } = 0;
        public static string DeviceName { get; set; } = ToolUtils.GetString("DefaultDevice");
        //public static double LyricsBlurAmount { get; set; } = 4;
        public static string AppStyle { get; set; } = "TransparentAcrylic";
        public static float CustomAcrylicOpacity { get; set; } = 0.5f;
        public static uint CustomColorArgb { get; set; } = 0xFF808080u;
        public static uint LyricsCustomColorRgb { get; set; } = 0x00FFFFFFu;
        public static string AppTheme { get; set; } = "Default";
        public static ElementTheme ElementTheme { get; set; } = ElementTheme.Default;
        public static bool IsRunningBackend { get; set; } = true;
        //public static bool IsDarkMode { get; set; } = false;
        public static string LocalLyricsFormatOrder { get; set; } = "krc,qrc,lrc,ttml";
        public static string LyricsSourceOrder { get; set; } = LyricsSourcePriority.DefaultOrder;
        public static bool IsAutoLyricsEnabled { get; set; } = true;
        public static bool IsLyricsTranslationEnabled { get; set; } = true;
        public static bool IsLyricsPronunciationEnabled { get; set; } = true;
        public static bool IsMandarinPronunciationEnabled { get; set; } = true;
        public static bool IsCantonesePronunciationEnabled { get; set; } = true;
        public static bool IsJapanesePronunciationEnabled { get; set; } = true;
        public static bool IsKoreanPronunciationEnabled { get; set; } = true;
        public static bool AutoHideDesktopLyricsOnPlayingDetail { get; set; } = false;
        public static bool AutoHideDesktopLyricsFloatingOnPlayingDetail { get; set; } = false;
        public static bool AutoHideDesktopLyricsTaskbarOnPlayingDetail { get; set; } = false;
        public static bool IsDesktopLyricsEnabled { get; set; } = false;
        public static bool IsDesktopLyricsLocked { get; set; } = false;
        public static bool IsDesktopLyricsKaraokeEnabled { get; set; } = true;
        /// <summary>桌面歌词宿主模式的持久化值；未知值启动时回退到 Floating。</summary>
        public static string DesktopLyricsMode { get; set; } = nameof(WinUIMusicPlayer.Model.DesktopLyricsMode.Floating);
        public static double DesktopLyricsFontSize { get; set; } = 36;
        public static int DesktopLyricsTaskbarLyricsWidth { get; set; } = 640;
        public static string DesktopLyricsFontFamily { get; set; } = "Segoe UI";
        public static uint DesktopLyricsColorRgb { get; set; } = 0x00FFFFFFu;
        /// <summary>false（默认）= 桌面歌词颜色按悬浮窗周围环境自动取黑/白；true = 用户自选颜色覆盖自动取色。</summary>
        public static bool IsDesktopLyricsCustomColorEnabled { get; set; } = false;
        public static bool IsDesktopLyricsTranslationEnabled { get; set; } = true;
        public static bool IsDesktopLyricsPronunciationEnabled { get; set; } = true;
        public static bool IsDesktopLyricsGlowEnabled { get; set; } = true;
        public static bool IsDesktopLyricsCharFloatEnabled { get; set; } = true;
        public static bool IsDesktopLyricsCharScaleEnabled { get; set; } = true;
        public static double DesktopLyricsLongSyllableThreshold { get; set; } = 700.0;
        public static double DesktopLyricsGlowAmount { get; set; } = 5.0;
        public static double DesktopLyricsCharFloatAmount { get; set; } = 5.0;
        public static double DesktopLyricsCharScaleAmount { get; set; } = 110.0;
        /// <summary>桌面歌词阴影强度（0–100%）：0 = 关闭（渲染直接跳过阴影）；50 = 单层满强度；100 = 双重叠加。</summary>
        public static double DesktopLyricsShadowAmount { get; set; } = 50.0;
        public static int DesktopLyricsFontWeight { get; set; } = 400;
        public static int LyricsFontWeight { get; set; } = 700;
        public static bool IsAutoCoverEnabled { get; set; } = true;
        /// <summary>当前均衡器状态的 JSON 快照（EqPreset v1 结构，持久化用）。</summary>
        public static string EqualizerStr { get; set; } = string.Empty;
        /// <summary>运行时 10 段均衡器状态（含预留 Q 值），UI 与 IPC 的唯一数据源。</summary>
        public static EqBand[] EqualizerBands { get; set; } = EqualizerHelper.CreateDefaultBands();
        public static bool IsEqualizerEnabled { get; set; } = false;
        internal static event EventHandler? SceneEqualizerChanged;
        internal static SceneEqualizer SceneEqualizer
        {
            get => field;
            set
            {
                if (field == value) return;
                field = value;
                SceneEqualizerChanged?.Invoke(null, EventArgs.Empty);
            }
        }
        internal static EqBand[] EffectiveEqualizerBands =>
            SceneEqualizerCurves.GetBands(SceneEqualizer) ?? EqualizerBands;
        internal static bool IsEffectiveEqualizerEnabled =>
            SceneEqualizer != SceneEqualizer.Personal || IsEqualizerEnabled;
        /// <summary>当前预设名：内置预设键、自定义预设名，或 "Custom"（手动调整中）。</summary>
        public static string EqualizerPreset { get; set; } = "Flat";
        public static bool IsCustomAppSize { get; set; } = false;
        public static int AppWidth { get; set; } = 1280;
        public static int AppHeight { get; set; } = 810;
        public static bool IsGlobalFontSizeEnabled { get; set; } = false;
        //public static double GlobalFontSize { get; set; } = 32;
        public static bool IsUpdateBackDrop { get; set; } = false;
        //public static CanvasHorizontalAlignment LyricsAlignment { get; set; } = CanvasHorizontalAlignment.Left;
        public static string MusicCoverCache { get; set; } = System.IO.Path.Combine(AppDeployment.LocalDirectory, "MusicCoverCache");
        public static ImageSwitchType ImageSwitchType = ImageSwitchType.ScaleInOut;
        public static bool EnableGlobalHotKey { get; set; } = false;
        private static string _artistSplitSymbols = ", ; / 、 & feat. :";
        private static string[] _artistSplitters = ParseArtistSplitSymbols(_artistSplitSymbols);
        public static string ArtistSplitSymbols
        {
            get => _artistSplitSymbols;
            set
            {
                _artistSplitSymbols = value ?? string.Empty;
                _artistSplitters = ParseArtistSplitSymbols(_artistSplitSymbols);
            }
        }
        public static string[] ArtistSplitters => _artistSplitters;
        private static string[] ParseArtistSplitSymbols(string symbols)
        {
            if (string.IsNullOrWhiteSpace(symbols))
                return [];

            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var segment in symbols.Split(','))
            {
                if (segment.Length == 0)
                {
                    if (seen.Add(",")) list.Add(",");
                    continue;
                }
                foreach (var token in segment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (seen.Add(token)) list.Add(token);
                }
            }
            return list.ToArray();
        }

    }
}
