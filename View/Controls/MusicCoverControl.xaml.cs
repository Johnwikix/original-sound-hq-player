using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using Windows.UI.ViewManagement;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>复用封面加载队列，在视图卸载时取消加载并释放本控件拥有的图片。</summary>
public sealed partial class MusicCoverControl : UserControl
{
    /// <summary>标识封面所属的规范曲目。</summary>
    public static readonly DependencyProperty MusicProperty = DependencyProperty.Register(
        nameof(Music), typeof(Music), typeof(MusicCoverControl), new PropertyMetadata(null, MusicChanged));
    /// <summary>标识封面解码尺寸，轮播不使用列表的低分辨率缩略图。</summary>
    public static readonly DependencyProperty DecodePixelSizeProperty = DependencyProperty.Register(
        nameof(DecodePixelSize), typeof(int), typeof(MusicCoverControl), new PropertyMetadata(150, MusicChanged));
    /// <summary>标识是否使用移植的 StoreCarousel 双层图片过渡，普通缩略图默认关闭。</summary>
    public static readonly DependencyProperty EnableCarouselTransitionProperty = DependencyProperty.Register(
        nameof(EnableCarouselTransition), typeof(bool), typeof(MusicCoverControl), new PropertyMetadata(false, TransitionChanged));
    public static readonly DependencyProperty EnableFadeTransitionProperty = DependencyProperty.Register(
        nameof(EnableFadeTransition), typeof(bool), typeof(MusicCoverControl), new PropertyMetadata(false, TransitionChanged));
    /// <summary>标识图片是否从右侧滑入。</summary>
    public static readonly DependencyProperty SlideFromRightProperty = DependencyProperty.Register(
        nameof(SlideFromRight), typeof(bool), typeof(MusicCoverControl), new PropertyMetadata(true));
    private bool _realized = true;
    private readonly DispatcherQueue _dispatcher;
    private readonly VisibleCoverLoader _coverLoader;
    private StoreCarouselImageMotion? _motion;
    private FadingCoverPresenter? _fade;
    private static readonly UISettings MotionSettings = new();
    private Visual? _coverVisual;
    private CompositionRoundedRectangleGeometry? _roundedGeometry;
    private CompositionGeometricClip? _roundedClip;
    /// <summary>获取或设置封面所属曲目。</summary>
    public Music? Music { get => (Music?)GetValue(MusicProperty); set => SetValue(MusicProperty, value); }
    /// <summary>获取或设置解码尺寸。</summary>
    public int DecodePixelSize { get => (int)GetValue(DecodePixelSizeProperty); set => SetValue(DecodePixelSizeProperty, value); }
    /// <summary>获取或设置是否启用主轮播图片过渡。</summary>
    public bool EnableCarouselTransition { get => (bool)GetValue(EnableCarouselTransitionProperty); set => SetValue(EnableCarouselTransitionProperty, value); }
    /// <summary>推荐缩略图在解码完成后从旧图或占位图淡入。</summary>
    public bool EnableFadeTransition { get => (bool)GetValue(EnableFadeTransitionProperty); set => SetValue(EnableFadeTransitionProperty, value); }
    /// <summary>获取或设置图片进入方向。</summary>
    public bool SlideFromRight { get => (bool)GetValue(SlideFromRightProperty); set => SetValue(SlideFromRightProperty, value); }
    /// <summary>获取最近成功加载封面的边缘色。</summary>
    public Windows.UI.Color ArtworkColor { get; private set; }
    /// <summary>在 UI 线程通知展示层更新与封面一致的遮罩和阴影颜色。</summary>
    public event Action<Windows.UI.Color>? ArtworkColorChanged;
    /// <summary>初始化视图生命周期。</summary>
    public MusicCoverControl()
    {
        _dispatcher = DispatcherQueue;
        _coverLoader = new VisibleCoverLoader(this, ShowArtwork, ClearArtwork, readColor: true);
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }
    private static void MusicChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((MusicCoverControl)sender).UpdateCoverRequest();

    private void UpdateCoverRequest()
    {
        _coverLoader.SetMusic(Music, retainSource: EnableCarouselTransition || EnableFadeTransition);
        _coverLoader.SetSizing(DecodePixelSize);
    }

    private void OnLoaded(object sender, RoutedEventArgs args) => Activate();
    internal void SetRealized(bool realized)
    {
        if (_realized == realized) return;
        _realized = realized;
        if (!realized) ReleaseLoadedResources();
        else if (IsLoaded) Activate();
    }
    private void Activate()
    {
        if (!_realized) return;
        UpdateRoundedClip();
        UpdateMotion();
        UpdateCoverRequest();
        _coverLoader.Attach(this);
    }
    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        // WinUI 快速移出并重新挂入时，旧 Unloaded 可以晚于新 Loaded 到达。
        // 此时不能释放已经重新加载的图片和裁切；真正离树的控件仍立即清理。
        if (IsLoaded && _dispatcher.TryEnqueue(CheckUnloaded)) return;
        ReleaseLoadedResources();
    }
    private void CheckUnloaded()
    {
        if (!IsLoaded) ReleaseLoadedResources();
    }
    private void ReleaseLoadedResources()
    {
        _coverLoader.Detach();
        ReleaseMotion();
        _fade?.Dispose();
        _fade = null;
        SetSource(null);
        if (_coverVisual is not null) _coverVisual.Clip = null;
        _roundedClip?.Dispose();
        _roundedGeometry?.Dispose();
        _roundedClip = null;
        _roundedGeometry = null;
        _coverVisual = null;
    }
    private static void TransitionChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) => ((MusicCoverControl)sender).UpdateMotion();
    private void UpdateMotion()
    {
        if (!_realized || !IsLoaded) return;
        if (_fade is not null && (EnableCarouselTransition || !EnableFadeTransition))
        {
            _fade.ReleaseTransitions();
            _fade = null;
        }
        if (EnableCarouselTransition)
        {
            if (_motion is null)
            {
                _motion = new StoreCarouselImageMotion(CurrentLayer, PreviousLayer);
                _motion.Completed += OnMotionCompleted;
            }
            try { _motion.Attach(); }
            catch (Exception ex)
            {
                ReleaseMotion();
                App.GetLogger<MusicCoverControl>().LogWarning(ex, "轮播图片动画不可用，保留静态封面");
            }
        }
        else
        {
            ReleaseMotion();
            ClearPrevious();
        }
    }
    private void Cover_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (!_realized) return;
        // 无封面占位音符随卡片等比缩放；固定 44px 在轮播拼贴大图上几乎不可见，像加载失败。
        UpdateRoundedClip();
        CoverPlaceholder.FontSize = PreviousPlaceholder.FontSize = Math.Clamp(Math.Min(args.NewSize.Width, args.NewSize.Height) * .22, 20, 120);
        if (EnableCarouselTransition && args.PreviousSize.Width > 0 && args.PreviousSize.Width != args.NewSize.Width)
        {
            _motion?.Stop();
            ClearPrevious();
        }
    }
    private void ClearArtwork() => ShowArtwork(default);

    private void ShowArtwork(CoverLoadQueue.CoverArtwork artwork)
    {
        SetSource(artwork.Source, animate: artwork.Version is not null);
        if (ArtworkColor == artwork.EdgeColor) return;
        ArtworkColor = artwork.EdgeColor;
        ArtworkColorChanged?.Invoke(ArtworkColor);
    }
    private void SetSource(ImageSource? source, bool animate = false)
    {
        if (!EnableCarouselTransition && (_fade is not null || animate && EnableFadeTransition))
        {
            _fade ??= new FadingCoverPresenter(CoverImage, CoverPlaceholder);
            _fade.Show(source, animate ? TimeSpan.FromMilliseconds(300) : TimeSpan.Zero);
            return;
        }

        var previous = CoverImage.Source;
        if (source is not null && ReferenceEquals(previous, source)) return;
        _motion?.Stop();
        ClearPrevious();
        CoverImage.Source = source;
        CoverPlaceholder.Visibility = source is null ? Visibility.Visible : Visibility.Collapsed;
        if (!animate || _motion is null || !MotionSettings.AnimationsEnabled || ActualWidth <= 0 ||
            (previous is null && source is null))
        {
            DisposeSource(previous);
            return;
        }
        PreviousImage.Source = previous;
        PreviousPlaceholder.Visibility = previous is null ? Visibility.Visible : Visibility.Collapsed;
        PreviousLayer.Opacity = 1;
        try { _motion.Start(SlideFromRight ? ActualWidth : -ActualWidth); }
        catch (Exception ex)
        {
            _motion.Stop();
            ClearPrevious();
            App.GetLogger<MusicCoverControl>().LogWarning(ex, "轮播图片过渡失败，直接显示当前封面");
        }
    }
    private void ClearPrevious()
    {
        var source = PreviousImage.Source;
        PreviousImage.Source = null;
        PreviousPlaceholder.Visibility = Visibility.Collapsed;
        PreviousLayer.Opacity = 0;
        DisposeSource(source);
    }
    private void OnMotionCompleted() => ClearPrevious();

    private void ReleaseMotion()
    {
        if (_motion is null) return;
        _motion.Completed -= OnMotionCompleted;
        _motion.Dispose();
        _motion = null;
    }

    private void UpdateRoundedClip()
    {
        if (!_realized || !IsLoaded) return;
        if (_coverVisual is null)
        {
            // 连接动画会接管并清除源/目标元素的根 Visual.Clip。
            // 裁切挂在私有内容层，动画仍以整个控件为快照边界。
            _coverVisual = ElementCompositionPreview.GetElementVisual(CoverPresentation);
            _roundedGeometry = _coverVisual.Compositor.CreateRoundedRectangleGeometry();
            _roundedClip = _coverVisual.Compositor.CreateGeometricClip(_roundedGeometry);
            _coverVisual.Clip = _roundedClip;
        }
        _roundedGeometry!.Size = new Vector2((float)ActualWidth, (float)ActualHeight);
        float radius = (float)Math.Min(8, Math.Min(ActualWidth, ActualHeight) / 2);
        _roundedGeometry.CornerRadius = new Vector2(radius);
    }

    private static void DisposeSource(ImageSource? source)
    {
        try { (source as IDisposable)?.Dispose(); }
        catch (Exception ex) { App.GetLogger<MusicCoverControl>().LogDebug(ex, "释放首页封面失败"); }
    }
}
