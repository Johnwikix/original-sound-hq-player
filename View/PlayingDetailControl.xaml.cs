using AnimatedWin2dControls.Controls;
using AnimatedWin2dControls.Controls.AnimatedTextBlock.Effects;
using AnimatedWin2dControls.Controls.AnimatedTextBlock.Enums;
using AnimatedWin2dControls.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Windowing;
using System;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;
using WinUIMusicPlayer.ViewModel.Pages;
using ZLinq;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace WinUIMusicPlayer.View
{
    /// <summary>按需创建的播放详情。外壳持有队列，控件只拥有当前演示所需的资源。</summary>
    public sealed partial class PlayingDetailControl : UserControl, IDisposable
    {
        public PlayingDetailViewModel ViewModel { get; }
        private readonly Action<Button> _openQueue;
        private readonly Windows.UI.ViewManagement.UISettings _motionSettings = new();
        private readonly PointerEventHandler _parallaxPointerMoved;
        private readonly PointerEventHandler _parallaxPointerExited;
        private AnimatedTextEffect? _appliedTextEffect;
        private bool IsCoverMotionEnabled => _motionSettings.AnimationsEnabled;
        private readonly ILogger<PlayingDetailControl> _logger;
        internal PlayingDetailControl(PlayingDetailViewModel viewModel, PlaybackBarInput input, Action<Button> openQueue)
        {
            ViewModel = viewModel;
            _openQueue = openQueue;
            _parallaxPointerMoved = PlaybackParallaxPointerMoved;
            _parallaxPointerExited = PlaybackParallaxPointerExited;
            this.InitializeComponent();
            _spatialTitleAnchor = TitleSpatialAnchor;
            _spatialTitleContent = AnimatedPlayingDetailTextBlock;
            InitializeSceneCover();
            input.Attach(ProgressSliderPlayingDetail, VolumePlayingDetailBtn, VolumeSliderPlayingDetail);
            Loaded += PlayingDetailControl_Loaded;
            Unloaded += PlayingDetailControl_Unloaded;
            _logger = App.GetLogger<PlayingDetailControl>();
        }

        private bool _isLoaded;
        private bool _disposed;
        private XamlRoot? _hdrXamlRoot;
        private double _hdrRasterizationScale;
        private bool _sceneRegionsQueued;

        private void PlayingDetailControl_Loaded(object sender, RoutedEventArgs e)
        {
            if (_isLoaded || _disposed) return;
            _isLoaded = true;
            _hdrXamlRoot = XamlRoot;
            _hdrRasterizationScale = _hdrXamlRoot?.RasterizationScale ?? 1;
            if (_hdrXamlRoot is not null)
                _hdrXamlRoot.Changed += PlaybackXamlRootChanged;
            if (SupportsAnimationSettingsEvent)
                _motionSettings.AnimationsEnabledChanged += MotionSettingsChanged;
            ViewModel.PropertyChanged += Presentation_PropertyChanged;
            LyricsSettingsBus.SyncRequested += OnPlaybackLyricsSettingsChanged;
            ViewModel.RefreshPresentation();
            ApplyAnimatedTextEffect();
            App.MainWindow.SizeChanged += MainWindow_SizeChanged;
            App.MainWindow.Activated += MainWindow_Activated;
            App.MainWindow.AppWindow.Changed += AppWindow_Changed;
            ViewModel.AppViewModel.PropertyChanged += AppViewModel_PropertyChanged;
            ApplyBackdrop(NowPlaying);
            UpdateLyricsRegion();
            UpdateHdrPresentation();
            UpdateHdrTitleRegion();
            UpdateWindowRendering(App.MainWindow.AppWindow);
        }

        private void PlayingDetailControl_Unloaded(object sender, RoutedEventArgs e) => DetachPresentationEvents();

        private void DetachPresentationEvents()
        {
            CancelHdrEntrance();
            if (!_isLoaded) return;
            _isLoaded = false;
            DetachSpatialProjection();
            if (_hdrXamlRoot is { } root)
                root.Changed -= PlaybackXamlRootChanged;
            _hdrXamlRoot = null;
            if (SupportsAnimationSettingsEvent)
                _motionSettings.AnimationsEnabledChanged -= MotionSettingsChanged;
            ViewModel.PropertyChanged -= Presentation_PropertyChanged;
            LyricsSettingsBus.SyncRequested -= OnPlaybackLyricsSettingsChanged;
            ViewModel.AppViewModel.PropertyChanged -= AppViewModel_PropertyChanged;
            if (App.MainWindow is { } window)
            {
                window.SizeChanged -= MainWindow_SizeChanged;
                window.Activated -= MainWindow_Activated;
                window.AppWindow.Changed -= AppWindow_Changed;
            }
        }

        private void Presentation_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(PlayingDetailViewModel.UseHdrPresentation))
                UpdateHdrPresentation();
            else if (e.PropertyName == nameof(PlayingDetailViewModel.UseAcrylicLyricsPresentation))
                ScheduleLyricsRegionUpdate();
        }

        private void PlaybackXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
        {
            UpdateWindowRendering(App.MainWindow.AppWindow);
            if (_hdrRasterizationScale != sender.RasterizationScale)
            {
                _hdrRasterizationScale = sender.RasterizationScale;
                UpdateSceneCoverBounds();
                NowPlaying?.RetryHdrPresentation();
            }
            ScheduleLyricsRegionUpdate();
        }

        private void AppViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName is null or ""
                or nameof(AppViewModel.IsFluidBackgroundEnabled)
                or nameof(AppViewModel.WindowBackgroundImagePath)
                or nameof(AppViewModel.IsPortraitLayout)
                or nameof(AppViewModel.IsFanLyricsEnabled)
                or nameof(AppViewModel.Is3DLyricsEnabled)
                or nameof(AppViewModel.PlaybackHdrEnabled)
                or nameof(AppViewModel.PlaybackHdrDisplayAvailable))
            {
                if (DispatcherQueue.HasThreadAccess)
                    ViewModel.RefreshPresentation();
                else
                    DispatcherQueue.TryEnqueue(ViewModel.RefreshPresentation);
            }

            if (e.PropertyName is nameof(AppViewModel.PlaybackHdrDisplayId) or nameof(AppViewModel.PlaybackHdrWhiteNits)
                or nameof(AppViewModel.PlaybackHdrEffectivePeakNits))
            {
                UpdateHdrPresentation();
            }
            else if (e.PropertyName == nameof(AppViewModel.IsPlayingDetailVisible))
            {
                UpdateWindowRendering(App.MainWindow.AppWindow);
            }
            else if (e.PropertyName == nameof(AppViewModel.LyricPageBackdrop))
            {
                ApplyBackdrop(NowPlaying);
            }
            else if (e.PropertyName == nameof(AppViewModel.LyricsMargin))
            {
                UpdateLyricsRegion();
            }
            else if (e.PropertyName == nameof(AppViewModel.Win2dTextEffectType))
            {
                ApplyAnimatedTextEffect();
            }

            if (e.PropertyName is null or ""
                or nameof(AppViewModel.IsFanLyricsEnabled)
                or nameof(AppViewModel.Is3DLyricsEnabled)
                or nameof(AppViewModel.IsAuto3DLyricsEnabled)
                or nameof(AppViewModel.Lyrics3DXAngle)
                or nameof(AppViewModel.Lyrics3DYAngle)
                or nameof(AppViewModel.Lyrics3DZAngle)
                or nameof(AppViewModel.Lyrics3DDepth))
            {
                if (DispatcherQueue.HasThreadAccess)
                    RefreshSpatialProjection();
                else
                    DispatcherQueue.TryEnqueue(RefreshSpatialProjection);
            }
        }

        private void ApplyBackdrop(NowPlayingCanvas? canvas)
        {
            var (palette, artwork) = ViewModel.AppViewModel.LyricPageBackdrop;
            canvas?.SetBackdrop(palette, artwork);
        }

        private void AnimatedPlayingDetailTextBlock_Loaded(object sender, RoutedEventArgs e)
        {
            // Reapply the current effect after the Win2D template is ready.
            ApplyAnimatedTextEffect();
            UpdateHdrTitleRegion();
        }

        private static readonly bool SupportsAnimationSettingsEvent =
            Windows.Foundation.Metadata.ApiInformation.IsEventPresent("Windows.UI.ViewManagement.UISettings", "AnimationsEnabledChanged");

        private void MotionSettingsChanged(Windows.UI.ViewManagement.UISettings sender, object args)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isLoaded) ApplyAnimatedTextEffect();
            });
        }

        private void ApplyAnimatedTextEffect()
        {
            var textBlock = AnimatedPlayingDetailTextBlock;
            if (textBlock is null)
                return;

            AnimatedTextEffect? effect = _motionSettings.AnimationsEnabled ? ViewModel.AppViewModel.Win2dTextEffectType.Value : null;
            if (_appliedTextEffect == effect) return;
            textBlock.TextEffect = effect is { } type ? CreateAnimatedTextEffect(type) : null;
            _appliedTextEffect = effect;
        }

        private static AnimatedWin2dControls.Controls.AnimatedTextBlock.ITextEffect CreateAnimatedTextEffect(AnimatedTextEffect type) => type switch
        {
            AnimatedTextEffect.TextBlurEffect => new AnimatedWin2dControls.Controls.AnimatedTextBlock.Effects.TextBlurEffect(),
            AnimatedTextEffect.TextElasticEffect => new AnimatedWin2dControls.Controls.AnimatedTextBlock.Effects.TextElasticEffect(),
            AnimatedTextEffect.TextFadeEffect => new TextFadeEffect(),
            AnimatedTextEffect.TextMotionBlurEffect => new AnimatedWin2dControls.Controls.AnimatedTextBlock.Effects.TextMotionBlurEffect(),
            AnimatedTextEffect.TextPivotEffect => new AnimatedWin2dControls.Controls.AnimatedTextBlock.Effects.TextPivotEffect(),
            AnimatedTextEffect.TextWipeEffect => new TextWipeEffect(),
            AnimatedTextEffect.TextZoomEffect => new AnimatedWin2dControls.Controls.AnimatedTextBlock.Effects.TextZoomEffect(),
            _ => new AnimatedWin2dControls.Controls.AnimatedTextBlock.Effects.TextDefaultEffect()
        };

        private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (args.DidVisibilityChange || args.DidPresenterChange || args.DidSizeChange)
                UpdateWindowRendering(sender);
        }

        private void UpdateWindowRendering(AppWindow window)
        {
            bool paused = !window.IsVisible || XamlRoot is { IsHostVisible: false }
                || WindowHelper.IsIconic(AppData.HWnd);
            UpdateHdrEntranceWindowPaused(paused);
            _spatialWindowPaused = paused;
            RefreshSpatialProjection();
            NowPlaying?.SetWindowPaused(paused);
            LyricsView?.SetWindowPaused(paused);
        }

        private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
            => UpdateWindowRendering(App.MainWindow.AppWindow);

        private void PlaybackLyrics_Loaded(object sender, RoutedEventArgs args)
        {
            ScheduleLyricsRegionUpdate();
            UpdateWindowRendering(App.MainWindow.AppWindow);
        }

        private void MainWindow_SizeChanged(object sender, WindowSizeChangedEventArgs args)
        {
            UpdateWindowRendering(App.MainWindow.AppWindow);
            ScheduleLyricsRegionUpdate();
        }

        private void NowPlaying_Loaded(object sender, RoutedEventArgs e)
        {
            var canvas = (NowPlayingCanvas)sender;
            AttachSceneCoverCanvas(canvas);
            ObserveHdrEntrance(canvas);
            _ = canvas.SetHdrNavigationTransitionAsync(_canvasNavigationTransition);
            canvas.HdrPresentationChanged -= PlaybackHdrPresentationChanged;
            canvas.HdrPresentationChanged += PlaybackHdrPresentationChanged;

            ApplyBackdrop(canvas);
            UpdateWindowRendering(App.MainWindow.AppWindow);
            UpdateHdrPresentation();
            UpdateHdrTitleRegion();
            ScheduleLyricsRegionUpdate();
        }

        private void ControlsStack_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            ViewModel.AppViewModel.ControlsStackOpacity = 1.0f;
        }

        private void ControlsStack_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            ViewModel.AppViewModel.ControlsStackOpacity = 0.0f;
        }

        private void CurrentPlayListButtonPlayingDetail_Click(object sender, RoutedEventArgs args)
            => _openQueue(CurrentPlayListButtonPlayingDetail);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Loaded -= PlayingDetailControl_Loaded;
            Unloaded -= PlayingDetailControl_Unloaded;
            Cleanup(DetachPresentationEvents);
            Cleanup(DisposeSceneCover);
            Cleanup(Bindings.StopTracking);
            if (LyricsView is { } lyrics)
            {
                lyrics.LyricLineClicked -= LyricsView_LyricInteracted;
                lyrics.RenderError -= LyricsView_ExceptionInteracted;
                Cleanup(lyrics.PrepareForShutdown);
            }
            if (NowPlaying is { } scene)
            {
                scene.HdrPresentationChanged -= PlaybackHdrPresentationChanged;
                Cleanup(scene.Dispose);
            }
            Cleanup(AnimatedPlayingDetailTextBlock.PrepareForShutdown);
            Content = null;

            void Cleanup(Action release)
            {
                try { release(); }
                catch (Exception error) { _logger.LogError(error, "释放播放控件资源失败"); }
            }
        }

        public void PauseCanvasRendering()
        {
            _spatialPagePaused = true;
            RefreshSpatialProjection();
            AnimatedPlayingDetailTextBlock.IsActive = false;
            NowPlaying?.PauseRendering();
            SetTitleScenePreparation(false);
            StopSceneCoverRendering();
            LyricsView?.PauseRendering();
            Bindings.StopTracking();
        }

        public void ResumeCanvasRendering(bool prepareHdr = false)
        {
            if (_spatialPagePaused)
            {
                _spatialPagePaused = false;
                ViewModel.RefreshPresentation();
                Bindings.Initialize();
                UpdateWindowRendering(App.MainWindow.AppWindow);
                UpdateSceneCoverBounds();
                RefreshSceneCover();
                ScheduleLyricsRegionUpdate();
            }
            RefreshSpatialProjection();
            SetTitleScenePreparation(prepareHdr);
            AnimatedPlayingDetailTextBlock.IsActive = true;
            NowPlaying?.ResumeRendering();
            LyricsView?.ResumeRendering();
        }

        private void SetTitleScenePreparation(bool preparing) => AnimatedPlayingDetailTextBlock.PrepareScenePresentation(preparing);

        private void BackGround_ThemeResolved(object sender, bool isDark)
        {
            App.Services.GetRequiredService<AppViewModel>().IsDarkMode = isDark;
            if (isDark)
            {
                AppSettings.AppTheme = "Dark";
                AppSettings.ElementTheme = ElementTheme.Dark;

            }
            else
            {
                AppSettings.AppTheme = "Light";
                AppSettings.ElementTheme = ElementTheme.Light;
            }
            App.MainWindow?.SetAppTheme();
        }

        private void LyricsView_LyricInteracted(object? sender, TimeSpan e)
        {
            var playback = ViewModel.AppViewModel;
            if (!playback.CanSeekDisplayedPlayback) return;
            var lyrics = playback.UILyrics;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!playback.CanSeekDisplayedPlayback || !ReferenceEquals(lyrics, playback.UILyrics)) return;
                playback.IsManualSelect = true;
                try
                {
                    var line = lyrics.AsValueEnumerable().FirstOrDefault(line => line.StartMs >= e.TotalMilliseconds);
                    if (line is not null) ViewModel.UpdateLyricsToUI(lyrics.IndexOf(line));
                    App.Services.GetRequiredService<BassPlayerCommandService>().ChangeWaveChannelTime((long)e.TotalMilliseconds);
                }
                finally { playback.IsManualSelect = false; }
            });
        }

        private void LyricsView_ExceptionInteracted(object? sender, Exception e)
        {
            _logger.LogError(e, "歌词渲染错误");
        }

        private void BackGround_ExceptionOccurred(object? sender, Exception e)
        {
            _logger.LogError(e, "背景渲染错误");
        }

        private void LyricsRegionHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateLyricsRegion();
        }

        private void ScheduleLyricsRegionUpdate()
        {
            if (!_sceneRegionsQueued && !_disposed && !_spatialPagePaused)
                _sceneRegionsQueued = DispatcherQueue.TryEnqueue(UpdateSceneRegions);
        }

        private void UpdateSceneRegions()
        {
            _sceneRegionsQueued = false;
            if (!_isLoaded || _disposed || _spatialPagePaused) return;
            UpdateLyricsRegion();
            UpdateHdrTitleRegion();
            UpdateSpatialLayout(force: true);
        }

        private void UpdateLyricsRegion()
        {
            if (_disposed || _spatialPagePaused || LyricsRegionHost is null || LyricsRegionHost.ActualWidth <= 0 || LyricsRegionHost.ActualHeight <= 0)
                return;

            try
            {
                var margin = ViewModel.AppViewModel.LyricsMargin;
                UpdateStandaloneLyricsRegion();

                if (NowPlaying is { } scene)
                {
                    var origin = LyricsRegionHost.TransformToVisual(scene).TransformPoint(default);
                    var paneWidth = LyricsRegionHost.ActualWidth;
                    var left = Math.Clamp(margin.Left, 0, Math.Max(0, paneWidth - 1));
                    var right = Math.Clamp(margin.Right, 0, Math.Max(0, paneWidth - left - 1));
                    var region = new Windows.Foundation.Rect(origin.X + left, origin.Y,
                        paneWidth - left - right, LyricsRegionHost.ActualHeight);
                    if (scene.LyricsRegion != region) scene.LyricsRegion = region;
                }
            }
            catch(Exception ex)
            {
                _logger.LogError(ex, "更新歌词区域时发生错误:{StackTrace}",ex.StackTrace);
            }
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            _ = App.Services.GetRequiredService<MainPage>().SettingsDialog.ShowThemedAsync(this.XamlRoot);
        }
    }
}
