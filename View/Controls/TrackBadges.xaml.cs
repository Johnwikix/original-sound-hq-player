using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.View.Controls;

public sealed partial class TrackBadges : UserControl
{
    public static readonly DependencyProperty MusicProperty = DependencyProperty.Register(
        nameof(Music), typeof(Music), typeof(TrackBadges), new PropertyMetadata(null));

    public static readonly DependencyProperty BadgePaddingProperty = DependencyProperty.Register(
        nameof(BadgePadding), typeof(Thickness), typeof(TrackBadges), new PropertyMetadata(new Thickness(4, 0, 4, 1)));

    public Thickness BadgePadding
    {
        get => (Thickness)GetValue(BadgePaddingProperty);
        set => SetValue(BadgePaddingProperty, value);
    }

    public Music? Music { get => (Music?)GetValue(MusicProperty); set => SetValue(MusicProperty, value); }

    public TrackBadges() => InitializeComponent();

    private string QualityBadge(string? extension, string? codec, int encoding, int sampleRate, int bitDepth, int channels)
        => SourceAudioFormat.QualityBadge(extension, codec, encoding, sampleRate, bitDepth, channels);

    private string QualityLabel(string quality) => quality switch
    {
        "CD" => ToolUtils.GetString("AudioQualityBadgeCd"),
        "HR" => ToolUtils.GetString("AudioQualityBadgeHr"),
        "SQ" => ToolUtils.GetString("AudioQualityBadgeSq"),
        "DSD" => ToolUtils.GetString("AudioQualityBadgeDsd"),
        _ => ""
    };

    private Visibility QualityVisibility(string quality)
        => !string.IsNullOrEmpty(quality) ? Visibility.Visible : Visibility.Collapsed;
}
