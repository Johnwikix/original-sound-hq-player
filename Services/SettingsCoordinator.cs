using System;
using Microsoft.UI.Dispatching;
using WinUIMusicPlayer.DesktopLyrics;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Utils;
using Microsoft.Extensions.Logging;
using System.ComponentModel;
using System.Threading.Tasks;
using WinUIMusicPlayer.State;

namespace WinUIMusicPlayer.Services;

/// <summary>偏好编辑到持久化的应用边界。启动恢复只改内存，Ready 后才接受自动保存。</summary>
public sealed class SettingsCoordinator(AppState state, MusicDatabaseService database, LyricsPresentationService lyrics, LyricsLoader lyricsLoader, LibraryProjectionService library, DesktopLyricsViewModel desktopLyrics, HotKeyService hotKeys, ILogger<SettingsCoordinator> logger, Lyrics.LyricsOnlineSearch onlineLyrics, ApplicationFontService applicationFont, IpcService ipc) : IDisposable
{
    public event Action? ThemeChanged;
    private bool _started;
    private DispatcherQueueTimer? _desktopStyleTimer;
    private DispatcherQueueTimer? _hdrSaveTimer;

    internal void ScheduleDesktopLyricsStyleCommit()
    {
        if (!_started || !state.Lifecycle.IsReady) return;
        if (_desktopStyleTimer is null)
        {
            _desktopStyleTimer = App.MainWindow.DispatcherQueue.CreateTimer();
            _desktopStyleTimer.Interval = TimeSpan.FromMilliseconds(300);
            _desktopStyleTimer.IsRepeating = false;
            _desktopStyleTimer.Tick += CommitDesktopStyle;
        }
        _desktopStyleTimer.Stop();
        _desktopStyleTimer.Start();
    }

    private void CommitDesktopStyle(DispatcherQueueTimer sender, object args)
    {
        if (!_started || !state.Lifecycle.IsReady) return;
        _ = database.SaveSettingAsync();
        desktopLyrics.RefreshStyleFromSettings();
    }

    public void Start()
    {
        if (_started) return;
        _started = true;
        state.Preferences.PropertyChanged += OnPreferencesChanged;
        state.Preferences.Appearance.PlaybackSpectrum.PropertyChanged += OnSpectrumChanged;
        AppSettings.PlaybackTransitionsChanged += OnPlaybackTransitionsChanged;
    }

    private void OnPlaybackTransitionsChanged(object? sender, EventArgs e)
    {
        if (!state.Lifecycle.IsReady) return;
        ipc.UpdateDsp();
        _ = database.SaveSettingAsync();
    }

    private void OnSpectrumChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(state.Preferences.Appearance.PlaybackSpectrum.Options) && state.Lifecycle.IsReady)
            _ = database.SaveSettingAsync();
    }

    private void OnPreferencesChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(state.Preferences.PlaybackHdrReferenceWhiteNits):
            case nameof(state.Preferences.PlaybackHdrPeakNits):
                if (!state.Lifecycle.IsReady) break;
                if (_hdrSaveTimer is null)
                {
                    _hdrSaveTimer = App.MainWindow.DispatcherQueue.CreateTimer();
                    _hdrSaveTimer.IsRepeating = false;
                    _hdrSaveTimer.Interval = TimeSpan.FromMilliseconds(350);
                    _hdrSaveTimer.Tick += SaveHdrPreference;
                }
                _hdrSaveTimer.Stop();
                _hdrSaveTimer.Start();
                break;
            case nameof(state.Preferences.PlaybackHdrEnabled):
            case nameof(state.Preferences.ShowAudioQualityBadges):
            case nameof(state.Preferences.UseIndependentDesktopLyricsFont):
            case nameof(state.Preferences.WindowBackgroundImagePath):
            case nameof(state.Preferences.WindowBackgroundBlurAmount):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.DesktopLyricsFontFamily):
                if (state.Preferences.DesktopLyricsFontFamily is { } font)
                {
                    AppSettings.DesktopLyricsFontFamily = font.FontFamily.Source;
                    ScheduleDesktopLyricsStyleCommit();
                }
                break;
            case nameof(state.Preferences.ThemeType):
                try
                {
                    AppSettings.AppTheme = state.Preferences.ThemeType;
                    AppSettings.ElementTheme = state.Preferences.ThemeType switch
                    {
                        "Dark" => Microsoft.UI.Xaml.ElementTheme.Dark,
                        "Light" => Microsoft.UI.Xaml.ElementTheme.Light,
                        _ => Microsoft.UI.Xaml.ElementTheme.Default
                    };
                    state.Preferences.IsDarkMode = state.Preferences.ThemeType switch
                    {
                        "Dark" => true,
                        "Light" => false,
                        _ => !ToolUtils.GetIsLightTheme()
                    };
                    App.MainWindow?.SetAppTheme();
                    if (state.Lifecycle.IsReady)
                    {
                        ThemeChanged?.Invoke();
                        _ = database.SaveSettingAsync();
                    }
                }
                catch (Exception ex) { logger.LogError(ex, "应用窗口主题失败"); }
                break;
            case nameof(state.Preferences.PaletteAlgorithm):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.BackgroundShader):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.CoverSize):
                CoverLoadQueue.CoverSize = state.Preferences.CoverSize;
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(AudioPreferencesState.SpectralEnhancement):
            case nameof(AudioPreferencesState.IsDopEnabled):
            case nameof(AudioPreferencesState.ExperimentalSurround51):
            case nameof(AudioPreferencesState.ExperimentalAtmosPassthrough):
            case nameof(AudioPreferencesState.AtmosEndpointId):
            case nameof(state.Preferences.DsdGain):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    AppSettings.OnOutputSettingsUpdated();
                }
                break;
            case nameof(state.Preferences.LocalLyricsFormatOrder):
                AppSettings.LocalLyricsFormatOrder = state.Preferences.LocalLyricsFormatOrder;
                if (state.Lifecycle.IsReady) _ = database.SaveSettingAsync();
                break;
            case nameof(state.Preferences.LyricsSourceOrder):
                AppSettings.LyricsSourceOrder = state.Preferences.LyricsSourceOrder;
                if (state.Lifecycle.IsReady) _ = database.SaveSettingAsync();
                break;
            case nameof(state.Preferences.IsAutoLyricsEnabled):
                AppSettings.IsAutoLyricsEnabled = state.Preferences.IsAutoLyricsEnabled;
                if (!state.Preferences.IsAutoLyricsEnabled) onlineLyrics.CancelAutomaticSearch();
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.IsLyricsTranslationEnabled):
                AppSettings.IsLyricsTranslationEnabled = state.Preferences.IsLyricsTranslationEnabled;
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.SendLyricsSettings();
                }
                break;
            case nameof(state.Preferences.IsLyricsPronunciationEnabled):
                AppSettings.IsLyricsPronunciationEnabled = state.Preferences.IsLyricsPronunciationEnabled;
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.SendLyricsSettings();
                }
                break;
            case nameof(state.Preferences.IsMandarinPronunciationEnabled):
            case nameof(state.Preferences.IsCantonesePronunciationEnabled):
            case nameof(state.Preferences.IsJapanesePronunciationEnabled):
            case nameof(state.Preferences.IsKoreanPronunciationEnabled):
                ApplyPronunciationLanguageSetting(e.PropertyName!);
                break;
            case nameof(state.Preferences.ArtistSplitSymbols):
                AppSettings.ArtistSplitSymbols = state.Preferences.ArtistSplitSymbols ?? string.Empty;
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    library.RequestRefresh();
                }
                break;
            case nameof(state.Preferences.IsAutoCoverEnabled):
                AppSettings.IsAutoCoverEnabled = state.Preferences.IsAutoCoverEnabled;
                if (!AppSettings.IsAutoCoverEnabled) ToolUtils.CancelRemoteCoverMatch();
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.IsRunningBackend):
                AppSettings.IsRunningBackend = state.Preferences.IsRunningBackend;
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.IsCustomAppSize):
                AppSettings.IsCustomAppSize = state.Preferences.IsCustomAppSize;
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.AppWidth):
                AppSettings.AppWidth = state.Preferences.AppWidth;
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.AppHeight):
                AppSettings.AppHeight = state.Preferences.AppHeight;
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.BackdropType):
                AppSettings.AppStyle = state.Preferences.BackdropType;
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.IsDarkMode):
                if (state.Lifecycle.IsReady)
                lyrics.SendLyricsSettings();
                break;
            case nameof(state.Preferences.ApplicationFontFamily):
                // 启动恢复发生在窗口创建之前，必须先发布资源；Ready 仅控制保存与歌词广播。
                applicationFont.Apply(state.Preferences.ApplicationFontFamily.FontFamily);
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    if (!state.Preferences.UseIndependentLyricsFont) lyrics.SendLyricsSettings();
                }
                break;
            case nameof(state.Preferences.UseIndependentLyricsFont):
            case nameof(state.Preferences.FontFamily):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.SendLyricsSettings();
                }
                break;
            case nameof(state.Preferences.CustomColor):
                AppSettings.CustomColorArgb = (uint)((state.Preferences.CustomColor.A << 24) | (state.Preferences.CustomColor.R << 16) | (state.Preferences.CustomColor.G << 8) | state.Preferences.CustomColor.B);
                if (state.Lifecycle.IsReady)
                {
                    App.MainWindow?.SetCustomAppStyle();
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.IsCustomLyricsColorEnabled):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.ScheduleSettingsBroadcast();
                }
                break;
            case nameof(state.Preferences.LyricsCustomColor):
                AppSettings.LyricsCustomColorRgb = (uint)((state.Preferences.LyricsCustomColor.R << 16) | (state.Preferences.LyricsCustomColor.G << 8) | state.Preferences.LyricsCustomColor.B);
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.ScheduleSettingsBroadcast();
                }
                break;
            case nameof(state.Preferences.DesktopLyricsFontSize):
                AppSettings.DesktopLyricsFontSize = state.Preferences.DesktopLyricsFontSize;
                if (state.Lifecycle.IsReady)
                {
                    ScheduleDesktopLyricsStyleCommit();
                }
                break;
            case nameof(state.Preferences.DesktopLyricsTaskbarLyricsWidth):
                AppSettings.DesktopLyricsTaskbarLyricsWidth = state.Preferences.DesktopLyricsTaskbarLyricsWidth;
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.DesktopLyricsColor):
                AppSettings.DesktopLyricsColorRgb = (uint)((state.Preferences.DesktopLyricsColor.R << 16) | (state.Preferences.DesktopLyricsColor.G << 8) | state.Preferences.DesktopLyricsColor.B);
                if (state.Lifecycle.IsReady)
                {
                    ScheduleDesktopLyricsStyleCommit();
                }
                break;
            case nameof(state.Preferences.IsDesktopLyricsCustomColorEnabled):
                AppSettings.IsDesktopLyricsCustomColorEnabled = state.Preferences.IsDesktopLyricsCustomColorEnabled;
                if (state.Lifecycle.IsReady)
                {
                    ScheduleDesktopLyricsStyleCommit();
                }
                break;
            case nameof(state.Preferences.IsDesktopLyricsTranslationEnabled):
                AppSettings.IsDesktopLyricsTranslationEnabled = state.Preferences.IsDesktopLyricsTranslationEnabled;
                if (state.Lifecycle.IsReady)
                {
                    ScheduleDesktopLyricsStyleCommit();
                }
                break;
            case nameof(state.Preferences.IsDesktopLyricsPronunciationEnabled):
                AppSettings.IsDesktopLyricsPronunciationEnabled = state.Preferences.IsDesktopLyricsPronunciationEnabled;
                if (state.Lifecycle.IsReady)
                {
                    ScheduleDesktopLyricsStyleCommit();
                }
                break;
            case nameof(state.Preferences.IsDesktopLyricsGlowEnabled):
                AppSettings.IsDesktopLyricsGlowEnabled = state.Preferences.IsDesktopLyricsGlowEnabled;
                if (state.Lifecycle.IsReady)
                {
                    ScheduleDesktopLyricsStyleCommit();
                }
                break;
            case nameof(state.Preferences.IsDesktopLyricsCharFloatEnabled):
                AppSettings.IsDesktopLyricsCharFloatEnabled = state.Preferences.IsDesktopLyricsCharFloatEnabled;
                if (state.Lifecycle.IsReady)
                {
                    ScheduleDesktopLyricsStyleCommit();
                }
                break;
            case nameof(state.Preferences.IsDesktopLyricsCharScaleEnabled):
                AppSettings.IsDesktopLyricsCharScaleEnabled = state.Preferences.IsDesktopLyricsCharScaleEnabled;
                if (state.Lifecycle.IsReady)
                {
                    ScheduleDesktopLyricsStyleCommit();
                }
                break;
            case nameof(state.Preferences.DesktopLyricsLongSyllableThreshold):
                AppSettings.DesktopLyricsLongSyllableThreshold = state.Preferences.DesktopLyricsLongSyllableThreshold;
                if (state.Lifecycle.IsReady)
                {
                    ScheduleDesktopLyricsStyleCommit();
                }
                break;
            case nameof(state.Preferences.DesktopLyricsGlowAmount):
                AppSettings.DesktopLyricsGlowAmount = state.Preferences.DesktopLyricsGlowAmount;
                if (state.Lifecycle.IsReady)
                {
                    ScheduleDesktopLyricsStyleCommit();
                }
                break;
            case nameof(state.Preferences.DesktopLyricsCharFloatAmount):
                AppSettings.DesktopLyricsCharFloatAmount = state.Preferences.DesktopLyricsCharFloatAmount;
                if (state.Lifecycle.IsReady)
                {
                    ScheduleDesktopLyricsStyleCommit();
                }
                break;
            case nameof(state.Preferences.DesktopLyricsCharScaleAmount):
                AppSettings.DesktopLyricsCharScaleAmount = state.Preferences.DesktopLyricsCharScaleAmount;
                if (state.Lifecycle.IsReady)
                {
                    ScheduleDesktopLyricsStyleCommit();
                }
                break;
            case nameof(state.Preferences.DesktopLyricsFontWeight):
                AppSettings.DesktopLyricsFontWeight = state.Preferences.DesktopLyricsFontWeight;
                if (state.Lifecycle.IsReady)
                {
                    ScheduleDesktopLyricsStyleCommit();
                }
                break;
            case nameof(state.Preferences.DesktopLyricsShadowAmount):
                AppSettings.DesktopLyricsShadowAmount = state.Preferences.DesktopLyricsShadowAmount;
                if (state.Lifecycle.IsReady)
                {
                    ScheduleDesktopLyricsStyleCommit();
                }
                break;
            case nameof(state.Preferences.LyricsFontWeight):
                AppSettings.LyricsFontWeight = state.Preferences.LyricsFontWeight;
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.SendLyricsSettings();
                }
                break;
            case nameof(state.Preferences.CustomOpacity):
                AppSettings.CustomAcrylicOpacity = state.Preferences.CustomOpacity / 100;
                if (state.Lifecycle.IsReady)
                {
                    App.MainWindow?.SetCustomAppStyle();
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.IsUpdateBackDrop):
                AppSettings.IsUpdateBackDrop = state.Preferences.IsUpdateBackDrop;
                if (state.Lifecycle.IsReady)
                {
                    App.MainWindow?.UpdateBackdropActiveState(state.Preferences.IsUpdateBackDrop);
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.LyricsAlignment):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.SendLyricsSettings();
                }
                break;
            case nameof(state.Preferences.PlayingDetailAlignment):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.UsePlayingDetailAlignmentInPortrait):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.IsPortraitLayout):
                if (state.Lifecycle.IsReady)
                {
                    lyrics.SendLyricsSettings();
                }
                break;
            case nameof(state.Preferences.IsGlobalFontSizeEnabled):
                AppSettings.IsGlobalFontSizeEnabled = state.Preferences.IsGlobalFontSizeEnabled;
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.SendLyricsFontSize();
                    lyrics.SendLyricsSettings();
                }
                break;
            case nameof(state.Preferences.GlobalFontSize):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.SendLyricsFontSize();
                }
                break;
            case nameof(state.Preferences.LyricsFontSize):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.SendLyricsFontSize();
                }
                break;
            case nameof(state.Preferences.MusicCoverCache):
                AppSettings.MusicCoverCache = state.Preferences.MusicCoverCache;
                if (state.Lifecycle.IsReady) AppSettings.OnOutputSettingsUpdated();
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                }
                break;
            case nameof(state.Preferences.IsFadeEnabled):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    AppSettings.OnOutputSettingsUpdated();
                }
                break;
            case nameof(state.Preferences.DsdPcmFreq):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    AppSettings.OnOutputSettingsUpdated();
                }
                break;
            case nameof(state.Preferences.IsLyricsEdgeFeatheringEffectEnabled):
            case nameof(state.Preferences.IsFanLyricsEnabled):
            case nameof(state.Preferences.FanLyricsAngle):
            case nameof(state.Preferences.Is3DLyricsEnabled):
            case nameof(state.Preferences.IsAuto3DLyricsEnabled):
            case nameof(state.Preferences.Lyrics3DXAngle):
            case nameof(state.Preferences.Lyrics3DYAngle):
            case nameof(state.Preferences.Lyrics3DZAngle):
            case nameof(state.Preferences.Lyrics3DDepth):
            case nameof(state.Preferences.WordByWordEffectMode):
            case nameof(state.Preferences.LyricsBlurAmount):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.ScheduleSettingsBroadcast();
                }
                break;
            case nameof(state.Preferences.CharFloatAmount):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.ScheduleSettingsBroadcast();
                }
                break;
            case nameof(state.Preferences.CharScaleAmount):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.ScheduleSettingsBroadcast();
                }
                break;
            case nameof(state.Preferences.GlowAmount):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.ScheduleSettingsBroadcast();
                }
                break;
            case nameof(state.Preferences.LongSyllableThreshold):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.ScheduleSettingsBroadcast();
                }
                break;
            case nameof(state.Preferences.PlayingLineTopOffsetPercent):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.ScheduleSettingsBroadcast();
                }
                break;
            case nameof(state.Preferences.TranslatedOpacityPercent):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.ScheduleSettingsBroadcast();
                }
                break;
            case nameof(state.Preferences.UnplayedOpacityPercent):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.ScheduleSettingsBroadcast();
                }
                break;
            case nameof(state.Preferences.TargetFrameRate):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.SendLyricsSettings();
                }
                break;
            case nameof(state.Preferences.ScrollEasingType):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.ScheduleSettingsBroadcast();
                }
                break;
            case nameof(state.Preferences.ScrollEasingMode):
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    lyrics.ScheduleSettingsBroadcast();
                }
                break;
            case nameof(state.Preferences.EnableGlobalHotKey):
                AppSettings.EnableGlobalHotKey = state.Preferences.EnableGlobalHotKey;
                if (state.Lifecycle.IsReady)
                {
                    _ = database.SaveSettingAsync();
                    hotKeys.Refresh();
                }
                break;
            default:
                if (state.Lifecycle.IsReady) _ = database.SaveSettingAsync();
                break;
        }
    }

    private void ApplyPronunciationLanguageSetting(string propertyName)
    {
        switch (propertyName)
        {
            case nameof(state.Preferences.IsMandarinPronunciationEnabled):
                AppSettings.IsMandarinPronunciationEnabled = state.Preferences.IsMandarinPronunciationEnabled;
                break;
            case nameof(state.Preferences.IsCantonesePronunciationEnabled):
                AppSettings.IsCantonesePronunciationEnabled = state.Preferences.IsCantonesePronunciationEnabled;
                break;
            case nameof(state.Preferences.IsJapanesePronunciationEnabled):
                AppSettings.IsJapanesePronunciationEnabled = state.Preferences.IsJapanesePronunciationEnabled;
                break;
            case nameof(state.Preferences.IsKoreanPronunciationEnabled):
                AppSettings.IsKoreanPronunciationEnabled = state.Preferences.IsKoreanPronunciationEnabled;
                break;
        }
        if (state.Lifecycle.IsReady)
        {
            _ = database.SaveSettingAsync();
            lyrics.SendLyricsSettings();
            if (state.Playback.DisplayedPlaybackMusic is { } music)
                lyricsLoader.Load(music);
        }
    }


    private void SaveHdrPreference(DispatcherQueueTimer sender, object args)
    {
        if (_started && state.Lifecycle.IsReady) _ = database.SaveSettingAsync();
    }

    public Task FlushAsync() => database.FlushSettingsAsync();

    public void Dispose()
    {
        if (!_started) return;
        _started = false;
        if (_hdrSaveTimer is { } hdrTimer)
        {
            hdrTimer.Stop();
            hdrTimer.Tick -= SaveHdrPreference;
            _hdrSaveTimer = null;
        }
        if (_desktopStyleTimer is { } styleTimer)
        {
            styleTimer.Stop();
            styleTimer.Tick -= CommitDesktopStyle;
            _desktopStyleTimer = null;
        }
        state.Preferences.PropertyChanged -= OnPreferencesChanged;
        state.Preferences.Appearance.PlaybackSpectrum.PropertyChanged -= OnSpectrumChanged;
        AppSettings.PlaybackTransitionsChanged -= OnPlaybackTransitionsChanged;
    }
}
