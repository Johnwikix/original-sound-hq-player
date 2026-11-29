using AnimatedWin2dControls.Enums;
using CommunityToolkit.Mvvm.ComponentModel;
using System;
using Windows.UI;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;
using Microsoft.UI.Xaml;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;
using AnimatedWin2dControls.Controls.AnimatedTextBlock.Enums;

namespace WinUIMusicPlayer.State;

/// <summary>Lyrics 领域偏好的可观察状态；不执行 I/O 或启动后台任务。</summary>
public sealed class LyricsPreferencesState : ObservableObject
{
    public FontInfo FontFamily
    {
        get => field;
        set
        {
            // ComboBox 更换 ItemsSource 时的临时空选择不能清除有效偏好。
            if (value is not null) SetProperty(ref field, value);
        }
    } = FontInfo.CreateDefault();
    public bool UseIndependentLyricsFont { get; set => SetProperty(ref field, value); }
    public bool UseIndependentDesktopLyricsFont { get; set => SetProperty(ref field, value); }
    public FontInfo DesktopLyricsFontFamily
    {
        get => field;
        set
        {
            // 下拉框重建期间的空选择不能清除已保存的独立字体。
            if (value is not null) SetProperty(ref field, value);
        }
    } = FontInfo.CreateDefault();
    public Thickness LyricsMargin { get; set => SetProperty(ref field, value); }
    public string LocalLyricsFormatOrder { get => field; set => SetProperty(ref field, WinUIMusicPlayer.Services.Lyrics.LyricsFilePolicy.NormalizeOrder(value)); } = "krc,qrc,lrc,ttml";
    public string LyricsSourceOrder { get => field; set => SetProperty(ref field, LyricsSourcePriority.NormalizeOrder(value)); } = LyricsSourcePriority.DefaultOrder;
    public bool IsAutoLyricsEnabled { get; set => SetProperty(ref field, value); } = true;
    public bool IsLyricsTranslationEnabled { get; set => SetProperty(ref field, value); } = true;
    public bool IsLyricsPronunciationEnabled { get; set => SetProperty(ref field, value); } = true;
    public bool IsMandarinPronunciationEnabled { get; set => SetProperty(ref field, value); } = true;
    public bool IsCantonesePronunciationEnabled { get; set => SetProperty(ref field, value); } = true;
    public bool IsJapanesePronunciationEnabled { get; set => SetProperty(ref field, value); } = true;
    public bool IsKoreanPronunciationEnabled { get; set => SetProperty(ref field, value); } = true;
    public bool IsCustomLyricsColorEnabled { get; set => SetProperty(ref field, value); } = false;
    public Color LyricsCustomColor { get; set => SetProperty(ref field, value); } = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
    public double DesktopLyricsFontSize { get; set => SetProperty(ref field, value); } = 36;
    /// <summary>任务栏歌词区域宽度（DIP）；宿主按任务栏 DPI 转换为窗口客户区像素。</summary>
    public int DesktopLyricsTaskbarLyricsWidth { get => field; set { value = Math.Clamp(value, 240, 2400); SetProperty(ref field, value); } } = 640;
    public Color DesktopLyricsColor { get; set => SetProperty(ref field, value); } = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
    public bool IsDesktopLyricsCustomColorEnabled { get; set => SetProperty(ref field, value); } = false;
    public bool IsDesktopLyricsTranslationEnabled { get; set => SetProperty(ref field, value); } = true;
    public bool IsDesktopLyricsPronunciationEnabled { get; set => SetProperty(ref field, value); } = true;
    public bool IsDesktopLyricsGlowEnabled { get; set => SetProperty(ref field, value); } = true;
    public bool IsDesktopLyricsCharFloatEnabled { get; set => SetProperty(ref field, value); } = true;
    public bool IsDesktopLyricsCharScaleEnabled { get; set => SetProperty(ref field, value); } = true;
    public double DesktopLyricsLongSyllableThreshold { get; set { value = Math.Clamp(value, 0, 5000); SetProperty(ref field, value); } } = 700.0;
    public double DesktopLyricsGlowAmount { get; set { value = Math.Clamp(value, 0, 10); SetProperty(ref field, value); } } = 5.0;
    public double DesktopLyricsCharFloatAmount { get; set { value = Math.Clamp(value, 0, 10); SetProperty(ref field, value); } } = 5.0;
    public double DesktopLyricsCharScaleAmount { get; set { value = Math.Clamp(value, 50, 150); SetProperty(ref field, value); } } = 110.0;
    public int DesktopLyricsFontWeight { get; set => SetProperty(ref field, value); } = 400;
    public double DesktopLyricsShadowAmount { get; set { value = Math.Clamp(value, 0, 100); SetProperty(ref field, value); } } = 50.0;
    public int LyricsFontWeight { get; set => SetProperty(ref field, value); } = 700;
    public Microsoft.Graphics.Canvas.Text.CanvasHorizontalAlignment LyricsAlignment { get; set => SetProperty(ref field, value); } = Microsoft.Graphics.Canvas.Text.CanvasHorizontalAlignment.Left;
    public bool IsGlobalFontSizeEnabled { get; set => SetProperty(ref field, value); } = false;
    public double GlobalFontSize { get; set => SetProperty(ref field, value); } = 32f;
    public double LyricsFontSize { get; set => SetProperty(ref field, value); } = 32;
    public bool IsLyricsEdgeFeatheringEffectEnabled { get; set => SetProperty(ref field, value); } = true;
    public bool IsFanLyricsEnabled { get; set => SetProperty(ref field, value); }
    public int FanLyricsAngle { get; set => SetProperty(ref field, Math.Clamp(value, -90, 90)); } = 30;
    public bool Is3DLyricsEnabled { get; set => SetProperty(ref field, value); }
    public bool IsAuto3DLyricsEnabled { get; set => SetProperty(ref field, value); }
    public int Lyrics3DXAngle { get; set => SetProperty(ref field, Math.Clamp(value, -90, 90)); }
    public int Lyrics3DYAngle { get; set => SetProperty(ref field, Math.Clamp(value, -90, 90)); }
    public int Lyrics3DZAngle { get; set => SetProperty(ref field, Math.Clamp(value, -90, 90)); }
    public int Lyrics3DDepth { get; set => SetProperty(ref field, Math.Clamp(value, 100, 1000)); } = 800;
    public WordByWordEffectMode WordByWordEffectMode { get; set => SetProperty(ref field, Enum.IsDefined(value) ? value : WordByWordEffectMode.Auto); }

    public float LyricsBlurAmount { get; set => SetProperty(ref field, value); } = 5f;
    public double CharFloatAmount { get; set => SetProperty(ref field, value); } = 5.0;
    public double CharScaleAmount { get; set => SetProperty(ref field, value); } = 110.0;
    public double GlowAmount { get; set => SetProperty(ref field, value); } = 5.0;
    public double LongSyllableThreshold { get; set => SetProperty(ref field, value); } = 700.0;
    public double PlayingLineTopOffsetPercent { get; set => SetProperty(ref field, value); } = 40.0;
    public double TranslatedOpacityPercent { get; set => SetProperty(ref field, value); } = 60.0;
    public double UnplayedOpacityPercent { get; set => SetProperty(ref field, value); } = 50.0;
    public double TargetFrameRate { get; set => SetProperty(ref field, value); } = 60.0;
    public EasingType ScrollEasingType { get; set => SetProperty(ref field, value); } = EasingType.FlowWave;
    public EaseMode ScrollEasingMode { get; set => SetProperty(ref field, value); } = EaseMode.FlowWave;
}
