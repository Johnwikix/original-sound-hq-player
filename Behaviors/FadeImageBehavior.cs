using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Xaml.Interactivity;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Behaviors
{
    public class FadeImageBehavior : Behavior<Image>
    {
        private static ILogger<FadeImageBehavior> _logger = WinUIMusicPlayer.App.GetLogger<FadeImageBehavior>();

        private Storyboard _currentTransitionStoryboard;
        private Image _tempOverlayImage;
        private CancellationTokenSource _cts;
        private readonly CoverLoadState _loadState = new();

        // 首页由 CoverLoadQueue 提供指定尺寸的图片和边缘色，Behavior 只负责展示。
        internal bool UsesLoadedSource { get; init; }

        public void Invalidate()
        {
            _loadState.Reset();
        }

        public Visibility ImageVisibility
        {
            get => (Visibility)GetValue(ImageVisibilityProperty);
            private set => SetValue(ImageVisibilityProperty, value);
        }

        public static readonly DependencyProperty ImageVisibilityProperty =
            DependencyProperty.Register(nameof(ImageVisibility), typeof(Visibility), typeof(FadeImageBehavior),
                new PropertyMetadata(Visibility.Visible));

        public bool UseDefaultCover { get; set; } = true;

        public bool Enable
        {
            get => (bool)GetValue(EnableProperty);
            set => SetValue(EnableProperty, value);
        }

        public static readonly DependencyProperty EnableProperty =
            DependencyProperty.Register(nameof(Enable), typeof(bool), typeof(FadeImageBehavior),
                new PropertyMetadata(true, OnEnableChanged));

        private static void OnEnableChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not FadeImageBehavior behavior) return;

            if (!(bool)e.NewValue)
            {
                behavior._cts?.Cancel();
                behavior._cts?.Dispose();
                behavior._cts = null;
                behavior.Invalidate();
                behavior.StopAndCleanup();
                if (behavior.AssociatedObject != null)
                    behavior.SetSource(null);
            }
            else
            {
                behavior.Invalidate();
                if (behavior.AssociatedObject != null)
                {
                    _ = behavior.UpdateSourceAsync();
                }
            }
        }

        public string? ImageHash
        {
            get => (string?)GetValue(ImageHashProperty);
            set => SetValue(ImageHashProperty, value);
        }

        public static readonly DependencyProperty ImageHashProperty =
            DependencyProperty.Register(nameof(ImageHash), typeof(string), typeof(FadeImageBehavior),
                new PropertyMetadata(null, OnImageHashChanged));

        private static void OnImageHashChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not FadeImageBehavior behavior) return;
            _ = behavior.UpdateSourceAsync();
        }

        public Duration Duration
        {
            get => (Duration)GetValue(DurationProperty);
            set => SetValue(DurationProperty, value);
        }

        public static readonly DependencyProperty DurationProperty =
            DependencyProperty.Register(nameof(Duration), typeof(Duration), typeof(FadeImageBehavior),
                new PropertyMetadata(new Duration(TimeSpan.FromMilliseconds(500))));

        private async Task UpdateSourceAsync()
        {
            if (UsesLoadedSource || !Enable || AssociatedObject is not { IsLoaded: true } image) return;
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            string? hash = ImageHash;
            bool isDark = image.ActualTheme == ElementTheme.Dark;
            if (!_loadState.Begin(hash, isDark, out int version)) return;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            try
            {
                ImageSource? source = null;
                try
                {
                    if (hash is { Length: > 0 })
                    {
                        string thumbPath = CoverLoadQueue.GetThumbCachePath(hash, CoverLoadQueue.CoverSize);
                        if (File.Exists(thumbPath))
                        {
                            source = await LoadThumbFromCacheAsync(thumbPath, token);
                        }

                        if (source is null)
                        {
                            string rawPath = ToolUtils.FindRawCachePath(hash);
                            if (File.Exists(rawPath))
                            {
                                byte[] rawBytes = await File.ReadAllBytesAsync(rawPath, token);
                                source = await ImageHelper.DecodeToBitmapAsync(rawBytes, 150, token);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _logger.LogWarning(ex, "封面缓存读取失败，使用默认封面"); }

                // 无封面或缓存缺失时回退主题默认封面，保证切歌时背景正确切换
                bool usesDefault = source is null;
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (usesDefault && UseDefaultCover)
                        source = await LoadDefaultCoverAsync(isDark, token);

                    if (!token.IsCancellationRequested && _loadState.IsCurrent(version))
                    {
                        bool hasSource = source is not null;
                        PresentSource(source, _loadState.CanAnimateTo(usesDefault) && (hasSource || !UseDefaultCover));
                        if (IsSourceOwned(source))
                            source = null;
                        if (hasSource && source is null) _loadState.Commit(version, hash, usesDefault, isDark);
                        else _loadState.Reset();
                    }
                    else
                    {
                        // SoftwareBitmapSource owns a native bitmap. A canceled or
                        // superseded request must release it instead of waiting for
                        // the next image assignment or GC finalization.
                        DisposeImageSource(source);
                        source = null;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                finally
                {
                    if (!IsSourceOwned(source))
                        DisposeImageSource(source);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.LogError(ex, "封面切换失败"); }
        }

        private async Task<ImageSource?> LoadDefaultCoverAsync(bool isDark, CancellationToken token)
        {
            string assetName = isDark ? "default_cover_black.png" : "default_cover_white.png";
            return await ImageHelper.DecodeApplicationAssetAsync(assetName, token);
        }

        private static async Task<ImageSource?> LoadThumbFromCacheAsync(string cachePath, CancellationToken token)
        {
            byte[]? pixelRented = null;
            SoftwareBitmapSource? source = null;
            var header = ArrayPool<byte>.Shared.Rent(54);
            try
            {
                int w, h, pixelBytes;

                try
                {
                    await using (var fs = new FileStream(
                        cachePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                        bufferSize: 4096, useAsync: true))
                    {
                        if (fs.Length < 58) return null;

                        await fs.ReadExactlyAsync(header.AsMemory(0, 54), token);

                        var h0 = header.AsSpan(0, 54);
                        if (h0[0] != (byte)'B' || h0[1] != (byte)'M') return null;

                        w = BinaryPrimitives.ReadInt32LittleEndian(h0[18..]);
                        h = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(h0[22..]));
                        if (w <= 0 || h <= 0 || w > 4096 || h > 4096) return null;

                        pixelBytes = w * h * 4;
                        if (fs.Length < 54 + pixelBytes) return null;

                        pixelRented = ArrayPool<byte>.Shared.Rent(pixelBytes);
                        await fs.ReadExactlyAsync(pixelRented.AsMemory(0, pixelBytes), token);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(header, clearArray: false);
                }

                using var softwareBitmap = new SoftwareBitmap(
                    BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Premultiplied);
                softwareBitmap.CopyFromBuffer(pixelRented.AsBuffer(0, pixelBytes));
                source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(softwareBitmap);
                var result = source;
                source = null;
                return result;
            }
            catch (OperationCanceledException) { return null; }
            catch { return null; }
            finally
            {
                source?.Dispose();
                if (pixelRented is not null)
                    ArrayPool<byte>.Shared.Return(pixelRented, clearArray: false);
            }
        }

        protected override void OnAttached()
        {
            base.OnAttached();
            if (!UsesLoadedSource && AssociatedObject != null)
            {
                AssociatedObject.Unloaded += OnUnloaded;
                AssociatedObject.Loaded += OnLoaded;
                AssociatedObject.ActualThemeChanged += OnActualThemeChanged;
                if (Enable)
                    _ = UpdateSourceAsync();
                else
                    SetSource(null);
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => _ = UpdateSourceAsync();

        private void OnActualThemeChanged(FrameworkElement sender, object args) => _ = UpdateSourceAsync();

        protected override void OnDetaching()
        {
            if (UsesLoadedSource)
            {
                // 保留当前封面给宿主，淡出层始终由 Behavior 释放。
                StopAndCleanup();
                base.OnDetaching();
                return;
            }
            if (AssociatedObject != null)
            {
                AssociatedObject.Unloaded -= OnUnloaded;
                AssociatedObject.Loaded -= OnLoaded;
                AssociatedObject.ActualThemeChanged -= OnActualThemeChanged;
            }
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            Invalidate();
            StopAndCleanup();
            SetSource(null);
            base.OnDetaching();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            Invalidate();
            StopAndCleanup();
        }

        /// <summary>接管已解码的封面；淡出结束或被新图打断时释放旧图。</summary>
        internal void PresentSource(ImageSource? source, bool animate)
        {
            if (animate)
                TransitionToNewSource(source);
            else
            {
                StopAndCleanup();
                SetSource(source);
            }
        }

        private void SetSource(ImageSource? source)
        {
            if (AssociatedObject == null) return;
            var previous = AssociatedObject.Source;
            if (ReferenceEquals(previous, source))
            {
                ImageVisibility = source != null ? Visibility.Collapsed : Visibility.Visible;
                return;
            }

            AssociatedObject.Source = null;
            AssociatedObject.Source = source;
            ImageVisibility = source != null ? Visibility.Collapsed : Visibility.Visible;

            // During a fade the previous source is owned by the overlay until
            // StopAndCleanup removes it. Do not dispose it while the storyboard
            // is still drawing that image.
            if (!ReferenceEquals(previous, _tempOverlayImage?.Source))
                DisposeImageSource(previous);
        }

        private void TransitionToNewSource(ImageSource? newSource)
        {
            if (AssociatedObject == null) return;
            if (newSource != null && AssociatedObject.Source == newSource) return;

            StopAndCleanup();
            var parent = VisualTreeHelper.GetParent(AssociatedObject) as Panel;
            if (parent == null || AssociatedObject.Visibility == Visibility.Collapsed)
            {
                SetSource(newSource);
                return;
            }

            if (AssociatedObject.Source != null)
            {
                _tempOverlayImage = new Image
                {
                    Source = AssociatedObject.Source,
                    Stretch = AssociatedObject.Stretch,
                    HorizontalAlignment = AssociatedObject.HorizontalAlignment,
                    VerticalAlignment = AssociatedObject.VerticalAlignment,
                    Opacity = 1,
                    IsHitTestVisible = false
                };

                int currentZIndex = Canvas.GetZIndex(AssociatedObject);
                Canvas.SetZIndex(_tempOverlayImage, currentZIndex + 1);
                parent.Children.Add(_tempOverlayImage);

                var ani = new DoubleAnimation
                {
                    From = 1,
                    To = 0,
                    Duration = Duration.TimeSpan,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };

                _currentTransitionStoryboard = new Storyboard();
                _currentTransitionStoryboard.Children.Add(ani);
                Storyboard.SetTarget(ani, _tempOverlayImage);
                Storyboard.SetTargetProperty(ani, "Opacity");
                _currentTransitionStoryboard.Completed += OnTransitionCompleted;

                SetSource(newSource);
                try { _currentTransitionStoryboard.Begin(); }
                catch (Exception ex)
                {
                    StopAndCleanup();
                    _logger.LogWarning(ex, "封面淡出不可用，直接显示新封面");
                }
            }
            else
            {
                SetSource(newSource);
            }
        }

        private void OnTransitionCompleted(object? sender, object e)
        {
            if (ReferenceEquals(sender, _currentTransitionStoryboard))
                StopAndCleanup();
        }

        private void StopAndCleanup()
        {
            if (_currentTransitionStoryboard != null)
            {
                _currentTransitionStoryboard.Completed -= OnTransitionCompleted;
                _currentTransitionStoryboard.Stop();
            }
            _currentTransitionStoryboard = null;

            if (_tempOverlayImage != null)
            {
                var overlaySource = _tempOverlayImage.Source;
                var parent = VisualTreeHelper.GetParent(_tempOverlayImage) as Panel;
                parent?.Children.Remove(_tempOverlayImage);
                _tempOverlayImage.Source = null;
                _tempOverlayImage = null;
                DisposeImageSource(overlaySource);
            }
        }

        private static void DisposeImageSource(ImageSource? source)
        {
            if (source is IDisposable disposable)
                disposable.Dispose();
        }

        private bool IsSourceOwned(ImageSource? source) =>
            source is not null
            && (ReferenceEquals(source, AssociatedObject?.Source)
                || ReferenceEquals(source, _tempOverlayImage?.Source));
    }
}
