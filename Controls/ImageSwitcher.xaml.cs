using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.Constants;

namespace WinUIMusicPlayer.Controls
{
    public sealed partial class ImageSwitcher : UserControl
    {
        private static ILogger<ImageSwitcher> _logger = WinUIMusicPlayer.App.GetLogger<ImageSwitcher>();

        public int CornerRadiusAmount
        {
            get => (int)GetValue(CornerRadiusAmountProperty);
            set => SetValue(CornerRadiusAmountProperty, value);
        }
        public static readonly DependencyProperty CornerRadiusAmountProperty =
            DependencyProperty.Register(nameof(CornerRadiusAmount), typeof(int), typeof(ImageSwitcher), new PropertyMetadata(0));

        public int ShadowAmount
        {
            get => (int)GetValue(ShadowAmountProperty);
            set => SetValue(ShadowAmountProperty, value);
        }
        public static readonly DependencyProperty ShadowAmountProperty =
            DependencyProperty.Register(nameof(ShadowAmount), typeof(int), typeof(ImageSwitcher), new PropertyMetadata(0));

        public Stretch Stretch
        {
            get => (Stretch)GetValue(StretchProperty);
            set => SetValue(StretchProperty, value);
        }
        public static readonly DependencyProperty StretchProperty =
            DependencyProperty.Register(nameof(Stretch), typeof(Stretch), typeof(ImageSwitcher), new PropertyMetadata(Stretch.Uniform));

        public ImageSwitchType SwitchType
        {
            get => (ImageSwitchType)GetValue(SwitchTypeProperty);
            set => SetValue(SwitchTypeProperty, value);
        }
        public static readonly DependencyProperty SwitchTypeProperty =
            DependencyProperty.Register(nameof(SwitchType), typeof(ImageSwitchType), typeof(ImageSwitcher), new PropertyMetadata(ImageSwitchType.Crossfade));

        public bool IsDark
        {
            get => (bool)GetValue(IsDarkProperty);
            set => SetValue(IsDarkProperty, value);
        }
        public static readonly DependencyProperty IsDarkProperty =
            DependencyProperty.Register(nameof(IsDark), typeof(bool), typeof(ImageSwitcher),
                new PropertyMetadata(false, OnIsDarkChanged));

        public bool IsActive
        {
            get => (bool)GetValue(IsActiveProperty);
            set => SetValue(IsActiveProperty, value);
        }
        public static readonly DependencyProperty IsActiveProperty =
            DependencyProperty.Register(nameof(IsActive), typeof(bool), typeof(ImageSwitcher),
                new PropertyMetadata(true, OnIsActiveChanged));

        public string? ImageHash
        {
            get => (string?)GetValue(ImageHashProperty);
            set => SetValue(ImageHashProperty, value);
        }
        public static readonly DependencyProperty ImageHashProperty =
            DependencyProperty.Register(nameof(ImageHash), typeof(string), typeof(ImageSwitcher),
                new PropertyMetadata(null, OnImageHashChanged));

        private readonly CoverLoadState _loadState = new();
        private string? _presentedHash;
        private bool _scenePreviewSuppressed;

        internal bool IsCoverSettled(string hash) => _presentedHash == hash && LastAlbumArtImage.Source is null;

        internal Windows.Foundation.Rect GetArtworkBounds(UIElement relativeTo) => AlbumArtImage.GetArtworkBounds(relativeTo);
        private CancellationTokenSource? _cts;
        private DispatcherQueueTimer? _lastSourceClearTimer;

        public ImageSwitcher()
        {
            InitializeComponent();
            Loaded += (_, _) => _ = UpdateSourceAsync();
            Unloaded += OnUnloaded;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            StopPendingWork(clearLastSource: true);
            _loadState.Reset();
            _presentedHash = null;
            ReplaceImageSource(AlbumArtImage, null);
            ReplaceImageSource(LastAlbumArtImage, null);
        }

        private static void OnImageHashChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImageSwitcher switcher) return;
            _ = switcher.UpdateSourceAsync();
        }

        private static void OnIsDarkChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImageSwitcher switcher) return;
            _ = switcher.UpdateSourceAsync();
        }

        private static void OnIsActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not ImageSwitcher switcher) return;

            if ((bool)e.NewValue)
            {
                if (!switcher._loadState.MatchesDisplay(switcher.ImageHash, switcher.IsDark))
                {
                    switcher.SetSourceImmediately(null);
                    switcher._presentedHash = null;
                    switcher._loadState.Reset();
                }
                _ = switcher.UpdateSourceAsync();
            }
            else
            {
                // Detail 页收起时保留当前可见图，快速恢复可直接继续显示；
                // 取消后台读取并释放过渡层的旧图，避免隐藏页继续持有大封面。
                switcher.StopPendingWork(clearLastSource: true);
            }
        }

        internal void SetScenePreviewSuppressed(bool suppressed)
        {
            if (_scenePreviewSuppressed == suppressed) return;
            _scenePreviewSuppressed = suppressed;
            Opacity = suppressed ? 0 : 1;
            if (suppressed)
            {
                StopPendingWork(clearLastSource: false);
                _loadState.Reset();
                _presentedHash = null;
                SetSourceImmediately(null);
            }
            else
            {
                _ = UpdateSourceAsync();
            }
        }

        internal void PrepareSceneFallback(PlaybackSceneCover? cover)
        {
            if (!_scenePreviewSuppressed || !IsActive || !IsLoaded || AlbumArtImage.Source is not null ||
                cover?.Format != DirectXPixelFormat.B8G8R8A8UIntNormalized)
                return;

            try
            {
                // The scene already decoded these premultiplied pixels. Show them while
                // the normal XAML loader resolves the current cover and its cache.
                SetSourceImmediately(ImageHelper.CopyToImageSource(cover.Width, cover.Height, cover.Pixels));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Unable to prepare the playback cover fallback");
            }
        }

        private async Task UpdateSourceAsync()
        {
            if (!IsActive || !IsLoaded || _scenePreviewSuppressed) return;

            string? newHash = ImageHash;
            bool hasData = newHash is { Length: > 0 };
            bool isDark = IsDark;

            _cts?.Cancel();
            _cts = null;
            if (!_loadState.Begin(newHash, isDark, out int version)) return;
            using var cts = new CancellationTokenSource();
            _cts = cts;
            var token = cts.Token;

            ImageSource? imageSource = null;
            try
            {
                if (hasData)
                {
                    var dispatcher = DispatcherQueue;
                    imageSource = await Task.Run(() => LoadArtworkAsync(newHash!, dispatcher, token), token);
                }

                token.ThrowIfCancellationRequested();

                bool usesDefault = imageSource is null;
                if (usesDefault)
                    imageSource = await LoadDefaultCoverAsync(isDark, token);

                token.ThrowIfCancellationRequested();
                if (!_loadState.IsCurrent(version) || !IsActive || !IsLoaded || _scenePreviewSuppressed) return;

                bool animate = imageSource is not null && AlbumArtImage.Source is not null && _loadState.CanAnimateTo(usesDefault);
                if (!animate)
                    SetSourceImmediately(imageSource);
                else if (SwitchType == ImageSwitchType.Slide)
                    UpdateSourceSlide(imageSource);
                else if (SwitchType == ImageSwitchType.ScaleInOut)
                    UpdateSourceScaleInOut(imageSource);
                else
                    UpdateSourceCrossfade(imageSource);
                if (IsSourceOwned(imageSource))
                {
                    _loadState.Commit(version, newHash, usesDefault, isDark);
                    _presentedHash = usesDefault ? null : newHash;
                    imageSource = null;
                }
                else _loadState.Reset();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex) { _logger.LogWarning(ex, "ImageSwitcher 无法更新封面"); }
            finally
            {
                if (ReferenceEquals(_cts, cts)) _cts = null;
                if (!IsSourceOwned(imageSource))
                    DisposeImageSource(imageSource);
            }
        }

        private static async Task<ImageSource?> LoadArtworkAsync(string hash, DispatcherQueue dispatcher, CancellationToken token)
        {
            string rawPath = ToolUtils.FindRawCachePath(hash);
            if (string.IsNullOrEmpty(rawPath)) return null;
            string cachePath = ToolUtils.GetDisplayCoverCachePath(rawPath);
            string? triedPath = null;
            if (File.Exists(rawPath))
            {
                try
                {
                    triedPath = await PlaybackCoverImage.GetOrCreateAsync(rawPath, token, cachePath).ConfigureAwait(false);
                    if (await DecodePreviewAsync(triedPath, dispatcher, token).ConfigureAwait(false) is { } image)
                        return image;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _logger.LogWarning(ex, "ImageSwitcher 展示缓存不可用，尝试原图"); }
                if (triedPath != rawPath && await DecodePreviewAsync(rawPath, dispatcher, token).ConfigureAwait(false) is { } original)
                    return original;
            }

            string? displayPath = PlaybackCoverImage.FindExistingDisplayPath(cachePath, rawPath, allowCurrent: triedPath != cachePath);
            return displayPath is null || displayPath == triedPath
                ? null : await DecodePreviewAsync(displayPath, dispatcher, token).ConfigureAwait(false);
        }

        private static Task<ImageSource?> DecodePreviewAsync(string path, DispatcherQueue dispatcher, CancellationToken token) =>
            ImageHelper.DecodeFileToBitmapAsync(path, token, PlaybackCoverImage.MaxPixelSize, ColorManagementMode.ColorManageToSRgb, dispatcher);

        private async Task<ImageSource?> LoadDefaultCoverAsync(bool isDark, CancellationToken token)
        {
            string assetName = isDark ? "default_cover_black.png" : "default_cover_white.png";
            return await ImageHelper.DecodeApplicationAssetAsync(assetName, token, DispatcherQueue, PlaybackCoverImage.MaxPixelSize);
        }

        private void SetSourceImmediately(ImageSource? source)
        {
            StopLastSourceClearTimer();
            ReplaceImageSource(LastAlbumArtImage, null);
            AlbumArtImage.ScaleTransition = null;
            AlbumArtImage.TranslationTransition = null;
            AlbumArtImage.OpacityTransition = null;
            AlbumArtImage.Scale = System.Numerics.Vector3.One;
            AlbumArtImage.Translation = System.Numerics.Vector3.Zero;
            AlbumArtImage.Opacity = 1;
            ReplaceImageSource(AlbumArtImage, source);
        }

        private void UpdateSourceCrossfade(ImageSource? source)
        {
            ReplaceImageSource(LastAlbumArtImage, AlbumArtImage.Source);
            LastAlbumArtImage.TranslationTransition = null;
            LastAlbumArtImage.OpacityTransition = null;
            LastAlbumArtImage.Translation = new();
            LastAlbumArtImage.Opacity = 1;
            LastAlbumArtImage.OpacityTransition = TransitionCache.Default;

            AlbumArtImage.TranslationTransition = null;
            AlbumArtImage.OpacityTransition = null;
            AlbumArtImage.Translation = new();
            AlbumArtImage.Opacity = 0;
            AlbumArtImage.OpacityTransition = TransitionCache.Default;
            ReplaceImageSource(AlbumArtImage, source);

            LastAlbumArtImage.Opacity = 0;
            AlbumArtImage.Opacity = 1;
            ScheduleLastSourceClear();
        }

        private void UpdateSourceSlide(ImageSource? source)
        {
            ReplaceImageSource(LastAlbumArtImage, AlbumArtImage.Source);
            LastAlbumArtImage.TranslationTransition = null;
            LastAlbumArtImage.OpacityTransition = null;
            LastAlbumArtImage.Translation = new();
            LastAlbumArtImage.Opacity = 1;
            LastAlbumArtImage.TranslationTransition = TransitionCache.DefaultVector3;
            LastAlbumArtImage.OpacityTransition = TransitionCache.Default;

            AlbumArtImage.TranslationTransition = null;
            AlbumArtImage.OpacityTransition = null;
            AlbumArtImage.Translation = new(-(float)ActualWidth, 0, 0);
            AlbumArtImage.Opacity = 0;
            AlbumArtImage.TranslationTransition = TransitionCache.DefaultVector3;
            AlbumArtImage.OpacityTransition = TransitionCache.Default;
            ReplaceImageSource(AlbumArtImage, source);

            LastAlbumArtImage.Opacity = 0;
            AlbumArtImage.Opacity = 1;
            LastAlbumArtImage.Translation = new(-(float)ActualWidth, 0, 0);
            AlbumArtImage.Translation = new();
            ScheduleLastSourceClear();
        }
        private void UpdateSourceScaleInOut(ImageSource? source)
        {
            ReplaceImageSource(LastAlbumArtImage, AlbumArtImage.Source);
            LastAlbumArtImage.ScaleTransition = null;
            LastAlbumArtImage.OpacityTransition = null;
            AlbumArtImage.ScaleTransition = null;
            AlbumArtImage.OpacityTransition = null;
            LastAlbumArtImage.CenterPoint = new(
                (float)(ActualWidth / 2),
                (float)(ActualHeight / 2),
                0);
            AlbumArtImage.CenterPoint = new(
                (float)(ActualWidth / 2),
                (float)(ActualHeight / 2),
                0);
            LastAlbumArtImage.Scale = new(1f, 1f, 1f);
            LastAlbumArtImage.Opacity = 1f;

            ReplaceImageSource(AlbumArtImage, source);
            AlbumArtImage.Scale = new(0.85f, 0.85f, 1f);
            AlbumArtImage.Opacity = 0f;
            LastAlbumArtImage.ScaleTransition = TransitionCache.DefaultVector3;
            LastAlbumArtImage.OpacityTransition = TransitionCache.Default;
            AlbumArtImage.ScaleTransition = TransitionCache.DefaultVector3;
            AlbumArtImage.OpacityTransition = TransitionCache.Default;
            LastAlbumArtImage.Scale = new(0.8f, 0.8f, 1f);
            LastAlbumArtImage.Opacity = 0f;

            AlbumArtImage.Scale = new(1f, 1f, 1f);
            AlbumArtImage.Opacity = 1f;
            ScheduleLastSourceClear();
        }

        private void StopPendingWork(bool clearLastSource)
        {
            _cts?.Cancel();
            _cts = null;
            StopLastSourceClearTimer();
            if (clearLastSource)
                ReplaceImageSource(LastAlbumArtImage, null);
        }

        private void ScheduleLastSourceClear()
        {
            if (LastAlbumArtImage.Source is null) return;

            _lastSourceClearTimer ??= DispatcherQueue.CreateTimer();
            _lastSourceClearTimer.Stop();
            _lastSourceClearTimer.Interval = Time.AnimationDuration;
            _lastSourceClearTimer.Tick -= OnLastSourceClearTimerTick;
            _lastSourceClearTimer.Tick += OnLastSourceClearTimerTick;
            _lastSourceClearTimer.Start();
        }

        private void OnLastSourceClearTimerTick(DispatcherQueueTimer sender, object args)
        {
            StopLastSourceClearTimer();
            ReplaceImageSource(LastAlbumArtImage, null);
        }

        private void StopLastSourceClearTimer()
        {
            if (_lastSourceClearTimer is null) return;
            _lastSourceClearTimer.Stop();
            _lastSourceClearTimer.Tick -= OnLastSourceClearTimerTick;
        }

        private void ReplaceImageSource(ShadowImage image, ImageSource? source)
        {
            var previous = image.Source;
            if (ReferenceEquals(previous, source)) return;

            image.Source = null;
            image.Source = source;

            // A source can be temporarily shared by the two transition images.
            // Release it only after neither control owns it anymore.
            if (previous is not null
                && !ReferenceEquals(previous, AlbumArtImage.Source)
                && !ReferenceEquals(previous, LastAlbumArtImage.Source))
            {
                DisposeImageSource(previous);
            }
        }

        private static void DisposeImageSource(ImageSource? source)
        {
            try { (source as IDisposable)?.Dispose(); }
            catch (Exception ex) { _logger.LogDebug(ex, "释放播放封面失败"); }
        }

        private bool IsSourceOwned(ImageSource? source) =>
            source is not null
            && (ReferenceEquals(source, AlbumArtImage.Source)
                || ReferenceEquals(source, LastAlbumArtImage.Source));
    }
}
