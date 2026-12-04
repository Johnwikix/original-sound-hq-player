using WinUIMusicPlayer.Controls;
using System;
using System.Windows.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>歌曲列表行的视觉内容；容器选择、菜单和导航由宿主页负责。</summary>
public sealed partial class MusicListRowControl : UserControl
{
    [ThreadStatic]
    private static (FontFamily Font, double FontSize, string Sample)? _durationWidthSample;

    public static readonly DependencyProperty MusicProperty = DependencyProperty.Register(
        nameof(Music), typeof(Music), typeof(MusicListRowControl), new PropertyMetadata(null, OnMusicChanged));

    public static readonly DependencyProperty ShowTrackNumbersProperty = DependencyProperty.Register(
        nameof(ShowTrackNumbers), typeof(bool), typeof(MusicListRowControl), new PropertyMetadata(false));
    /// <summary>提供歌单出现项命令，普通行沿用 Music 命令。</summary>
    public static readonly DependencyProperty RowPlayCommandProperty = DependencyProperty.Register(
        nameof(RowPlayCommand), typeof(ICommand), typeof(MusicListRowControl), new PropertyMetadata(null, OnPlayInputChanged));
    /// <summary>提供歌单出现项参数。</summary>
    public static readonly DependencyProperty RowPlayParameterProperty = DependencyProperty.Register(
        nameof(RowPlayParameter), typeof(object), typeof(MusicListRowControl), new PropertyMetadata(null, OnPlayInputChanged));
    /// <summary>获取或设置出现项命令。</summary>
    public ICommand? RowPlayCommand { get => (ICommand?)GetValue(RowPlayCommandProperty); set => SetValue(RowPlayCommandProperty, value); }
    /// <summary>获取或设置出现项参数。</summary>
    public object? RowPlayParameter { get => GetValue(RowPlayParameterProperty); set => SetValue(RowPlayParameterProperty, value); }

    public Music? Music
    {
        get => (Music?)GetValue(MusicProperty);
        set => SetValue(MusicProperty, value);
    }

    public bool ShowTrackNumbers
    {
        get => (bool)GetValue(ShowTrackNumbersProperty);
        set => SetValue(ShowTrackNumbersProperty, value);
    }

    public FrameworkElement CoverElement => CoverArtwork;
    public FrameworkElement TitleElement => MusicTitleText;

    public event EventHandler<Music>? SongInvoked;
    public event EventHandler<Music>? ArtistInvoked;
    public event EventHandler<Music>? AlbumInvoked;

    public MusicListRowControl()
    {
        InitializeComponent();
        UpdatePlayAction();
    }

    private GridLength TrackColumnWidth(bool visible) => visible
        ? GridLength.Auto : new GridLength(0);

    private Visibility DevicePresenceVisibility(int presence)
        => presence is 1 or 2 ? Visibility.Visible : Visibility.Collapsed;

    private string DurationWidthSample(FontFamily font, double fontSize)
    {
        if (_durationWidthSample is { } cached && ReferenceEquals(cached.Font, font) && cached.FontSize == fontSize)
            return cached.Sample;

        // 非等宽字体也按最宽数字留宽。字偶距和上下文替换由共用样式关闭，
        // 行内占位文字再随实际文本一同参加系统文字缩放。
        var probe = new TextBlock
        {
            Style = DurationText.Style,
            FontFamily = font,
            FontSize = fontSize,
            Margin = new Thickness(0),
            IsTextScaleFactorEnabled = false,
            UseLayoutRounding = false
        };
        var available = new Size(double.PositiveInfinity, double.PositiveInfinity);
        Span<char> buffer = stackalloc char[8];
        string widestSample = "";
        double widestWidth = -1;
        for (char digit = '0'; digit <= '9'; digit++)
        {
            buffer.Fill(digit);
            buffer[2] = ':';
            buffer[5] = ':';
            string sample = new(buffer);
            probe.Text = sample;
            probe.Measure(available);
            double width = probe.DesiredSize.Width;
            if (width <= widestWidth) continue;

            widestSample = sample;
            widestWidth = width;
        }

        _durationWidthSample = (font, fontSize, widestSample);
        return widestSample;
    }

    private static void OnMusicChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var row = (MusicListRowControl)sender;
        row.StopAutoScroll();
        row.UpdatePlayAction();
    }

    private static void OnPlayInputChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
        => ((MusicListRowControl)sender).UpdatePlayAction();

    private void UpdatePlayAction()
    {
        if (CoverThumbnail is null) return;
        var customCommand = RowPlayCommand;
        var parameter = customCommand is null ? Music : RowPlayParameter;
        var command = customCommand is null ? Music?.PlayCommand : parameter is null ? null : customCommand;
        if (ReferenceEquals(CoverThumbnail.Command, command)
            && ReferenceEquals(CoverThumbnail.CommandParameter, parameter)) return;

        // WinUI queries CanExecute during either setter. Independent x:Bind updates can
        // pair a playlist command with the previous Music parameter during template setup.
        // Forward the existing view-model inputs only after detaching the previous command.
        CoverThumbnail.Command = null;
        CoverThumbnail.CommandParameter = parameter;
        CoverThumbnail.Command = command;
    }

    public void StopAutoScroll()
    {
        if (TitleScroll is not null) TitleScroll.IsPlaying = false;
        if (AuthorScroll is not null) AuthorScroll.IsPlaying = false;
        if (AlbumScroll is not null) AlbumScroll.IsPlaying = false;
    }

    private void Row_Unloaded(object sender, RoutedEventArgs e)
    {
        // 旧 Unloaded 可能在快速重入的新 Loaded 后发出。
        if (IsLoaded) DispatcherQueue.TryEnqueue(StopAutoScrollIfUnloaded);
        else StopAutoScroll();
    }

    private void StopAutoScrollIfUnloaded()
    {
        if (!IsLoaded) StopAutoScroll();
    }

    private void TitleButton_Click(object sender, RoutedEventArgs e)
    {
        if (Music is { } music) SongInvoked?.Invoke(this, music);
    }

    private void AuthorButton_Click(object sender, RoutedEventArgs e)
    {
        if (Music is { } music) ArtistInvoked?.Invoke(this, music);
    }

    private void AlbumButton_Click(object sender, RoutedEventArgs e)
    {
        if (Music is { } music) AlbumInvoked?.Invoke(this, music);
    }

    private void AutoScrollHover_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is AutoScrollView scroll) scroll.IsPlaying = true;
    }

    private void AutoScrollHover_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (sender is AutoScrollView scroll) scroll.IsPlaying = false;
    }

    private void AutoScrollHover_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is AutoScrollView scroll) scroll.IsPlaying = false;
    }
}
