using AnimatedWin2dControls.Impressionist;
﻿using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Xaml.Interactivity;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Behaviors
{
    public class FadeImageBehavior : Behavior<Image>
    {
        private static readonly ILogger<FadeImageBehavior> _logger = WinUIMusicPlayer.App.GetLogger<FadeImageBehavior>();

        private const int PreviewEdge = 150;
        private FadingCoverPresenter? _presenter;
        private CancellationTokenSource? _cts;
        private readonly CoverLoadState _loadState = new();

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

        internal void SetPresentationActive(bool active, bool coverReady)
        {
            // Preserve the outgoing image during a visible track change. A cold start waits for its own cover.
            Enable = active && (Enable || coverReady);
        }

        public static readonly DependencyProperty EnableProperty =
            DependencyProperty.Register(nameof(Enable), typeof(bool), typeof(FadeImageBehavior),
                new PropertyMetadata(true, OnEnableChanged));

        private static void OnEnableChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not FadeImageBehavior behavior) return;

            if ((bool)e.NewValue)
                _ = behavior.UpdateSourceAsync();
            else
                behavior.ClearPresentation();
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
            if (!Enable || AssociatedObject is not { IsLoaded: true } image) return;
            _cts?.Cancel();
            _cts = null;
            string? hash = ImageHash;
            bool isDark = image.ActualTheme == ElementTheme.Dark;
            if (!_loadState.Begin(hash, isDark, out int version)) return;
            using var request = new CancellationTokenSource();
            _cts = request;
            var token = request.Token;
            ImageSource? source = null;
            try
            {
                try
                {
                    if (hash is { Length: > 0 })
                    {
                        var dispatcher = image.DispatcherQueue;
                        string thumbPath = CoverLoadQueue.GetThumbCachePath(hash, PreviewEdge);
                        var thumb = await CoverThumbnail.TryReadAsync(thumbPath, PreviewEdge, token);
                        if (thumb is not null)
                            source = await ImageHelper.CreateImageSourceAsync(thumb, dispatcher, token);

                        if (source is null)
                        {
                            string rawPath = ToolUtils.FindRawCachePath(hash);
                            if (rawPath.Length > 0)
                            {
                                string? path = File.Exists(rawPath) ? rawPath :
                                    PlaybackCoverImage.FindExistingDisplayPath(ToolUtils.GetDisplayCoverCachePath(rawPath));
                                if (path is not null)
                                    source = await ImageHelper.DecodeFileToBitmapAsync(path, token, PreviewEdge,
                                        dispatcher: dispatcher);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _logger.LogWarning(ex, "封面缓存读取失败，使用默认封面"); }

                // 无封面或缓存缺失时回退主题默认封面，保证切歌时背景正确切换
                bool usesDefault = source is null;
                token.ThrowIfCancellationRequested();
                if (usesDefault && UseDefaultCover)
                    source = await ImageHelper.DecodeApplicationAssetAsync(
                        isDark ? "default_cover_black.png" : "default_cover_white.png", token, image.DispatcherQueue, PreviewEdge);
                if (token.IsCancellationRequested || !_loadState.IsCurrent(version) ||
                    !Enable || !ReferenceEquals(AssociatedObject, image) || !image.IsLoaded) return;

                var duration = _loadState.CanAnimateTo(usesDefault) && Duration.HasTimeSpan && (source is not null || !UseDefaultCover)
                    ? Duration.TimeSpan : TimeSpan.Zero;
                _presenter ??= new FadingCoverPresenter(image);
                _presenter.Show(source, duration);
                ImageVisibility = source is null ? Visibility.Visible : Visibility.Collapsed;
                if (source is null) _loadState.Reset();
                else _loadState.Commit(version, hash, usesDefault, isDark);
                source = null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { _logger.LogError(ex, "封面切换失败"); }
            finally
            {
                if (ReferenceEquals(_cts, request)) _cts = null;
                if (AssociatedObject is not { } current || !ReferenceEquals(source, current.Source))
                    (source as IDisposable)?.Dispose();
            }
        }

        protected override void OnAttached()
        {
            base.OnAttached();
            if (AssociatedObject != null)
            {
                AssociatedObject.Unloaded += OnUnloaded;
                AssociatedObject.Loaded += OnLoaded;
                AssociatedObject.ActualThemeChanged += OnActualThemeChanged;
                if (Enable)
                    _ = UpdateSourceAsync();
                else
                    ClearPresentation();
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => _ = UpdateSourceAsync();

        private void OnActualThemeChanged(FrameworkElement sender, object args) => _ = UpdateSourceAsync();

        protected override void OnDetaching()
        {
            if (AssociatedObject != null)
            {
                AssociatedObject.Unloaded -= OnUnloaded;
                AssociatedObject.Loaded -= OnLoaded;
                AssociatedObject.ActualThemeChanged -= OnActualThemeChanged;
            }
            ClearPresentation();
            base.OnDetaching();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            // WinUI can deliver the old Unloaded after the same element has rejoined the tree.
            if (AssociatedObject is not { } image || !ReferenceEquals(sender, image)) return;
            if (image.IsLoaded && image.DispatcherQueue.TryEnqueue(ClearIfUnloaded)) return;
            ClearPresentation();
        }

        private void ClearIfUnloaded()
        {
            if (AssociatedObject is { IsLoaded: false }) ClearPresentation();
        }

        private void ClearPresentation()
        {
            _cts?.Cancel();
            _cts = null;
            Invalidate();
            _presenter?.Dispose();
            _presenter = null;
            ImageVisibility = Visibility.Visible;
        }
    }
}
