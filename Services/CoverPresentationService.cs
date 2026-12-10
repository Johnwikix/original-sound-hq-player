using AnimatedWin2dControls.Impressionist;
using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.Utils;
using static WinUIMusicPlayer.Utils.ToolUtils;

namespace WinUIMusicPlayer.Services;

/// <summary>播放封面/调色板展示管线。后台工作受任务屏障管理，不持有页面或 AppViewModel。</summary>
public sealed class CoverPresentationService(AppState state, ApplicationTasks tasks, SystemMediaControlsService media,
    ILogger<CoverPresentationService> logger) : IDisposable
{
    private sealed class CoverFallbackHolder(byte[]? bytes)
    {
        private byte[]? _bytes = bytes;

        public byte[]? Take() => Interlocked.Exchange(ref _bytes, null);

        public void Clear() => Interlocked.Exchange(ref _bytes, null);
    }

    private sealed class CoverPreview(Music music)
    {
        public Music Music { get; } = music;
        public Task Preparation { get; set; } = Task.CompletedTask;
        public bool AcceptsCommit { get; set; } = true;
        public CancellationToken? CommitToken { get; set; }
    }

    private readonly record struct CoverFiles(string RawPath, string SourcePath);

    private int _coverUpdateVersion, _defaultPaletteVersion;
    private bool _disposed, _started, _usesDefaultPalette;
    private CancellationTokenSource? _coverUpdateCts;
    private Music? _displayMusic, _artworkMusic;
    private CoverPreview? _coverPreview;
    public void Start()
    {
        if (_started || _disposed) return;
        _started = true;
        state.Preferences.PropertyChanged += OnCoverSettingsChanged;
        state.Playback.PropertyChanged += OnPlaybackChanged;
    }

    private void OnPlaybackChanged(object? sender, PropertyChangedEventArgs args)
    {
        string? property = args.PropertyName;
        if (property is not (nameof(state.Playback.TransitionPresentation) or nameof(state.Playback.DisplayedPlaybackMusic))) return;
        Music? music = state.Playback.DisplayedPlaybackMusic;
        if ((property == nameof(state.Playback.DisplayedPlaybackMusic) && music is not null)
            || ReferenceEquals(music, _displayMusic)) return;
        _ = UpdatePlayBar(music, publishMedia: state.Playback.TransitionPresentation is not { IsCommitted: false });
    }

    public Task UpdatePlayBar(Music music, CancellationToken token = default) => UpdatePlayBar(music, publishMedia: true, token);

    private Task UpdatePlayBar(Music? music, bool publishMedia, CancellationToken token = default)
    {
        if (_disposed || state.Lifecycle.Phase == AppPhase.Stopping || token.IsCancellationRequested
            || !ReferenceEquals(music, state.Playback.DisplayedPlaybackMusic)) return Task.CompletedTask;

        bool prepareArtwork = true;
        if (publishMedia && _coverPreview is { } preview && ReferenceEquals(preview.Music, music))
        {
            _coverPreview = null;
            if (preview.AcceptsCommit && !preview.Preparation.IsCompleted)
            {
                // Commit augments the existing request. Cancelling it would discard an in-flight decode.
                preview.CommitToken = token;
                return preview.Preparation;
            }
            prepareArtwork = !ReferenceEquals(_artworkMusic, music);
        }

        if (!ReferenceEquals(_displayMusic, music))
        {
            if (_displayMusic is not null) _displayMusic.PropertyChanged -= DisplayCoverChanged;
            _displayMusic = music;
            if (music is not null) music.PropertyChanged += DisplayCoverChanged;
            _defaultPaletteVersion++;
            if (music is null)
            {
                _artworkMusic = null;
                _usesDefaultPalette = false;
                state.Presentation.PublishPlaybackCover(null, "");
                state.Presentation.LyricPageBackdrop = default;
            }
            else if (ReferenceEquals(_artworkMusic, music))
            {
                // 回滚发生在新封面准备完成前，屏幕上仍是原来这首的封面。
                prepareArtwork = false;
                if (_usesDefaultPalette) _ = RefreshDefaultPaletteAsync(token);
            }
            state.Presentation.SourceMusicInfo = music is null ? "" : SourceAudioFormat.Describe(music);
        }
        var nextPreview = !publishMedia && music is not null ? new CoverPreview(music) : null;
        _coverPreview = nextPreview;
        int version = Interlocked.Increment(ref _coverUpdateVersion);
        if (music is null)
        {
            Interlocked.Exchange(ref _coverUpdateCts, null)?.Cancel();
            return Task.CompletedTask;
        }

        var updateCts = new CancellationTokenSource();
        var previousCts = Interlocked.Exchange(ref _coverUpdateCts, updateCts);
        previousCts?.Cancel();

        var scheduled = tasks.RunAsync(lifecycleToken =>
            RunCoverUpdateAsync(music, version, prepareArtwork, nextPreview, updateCts, lifecycleToken, token));
        if (nextPreview is not null) nextPreview.Preparation = scheduled;

        // ApplicationTasks may already be closed during shutdown and therefore
        // not invoke the operation. Avoid leaving the per-update CTS alive.
        if (ReferenceEquals(scheduled, Task.CompletedTask))
        {
            Interlocked.CompareExchange(ref _coverUpdateCts, null, updateCts);
            updateCts.Dispose();
        }
        return scheduled;
    }

    private async Task RunCoverUpdateAsync(
        Music music,
        int version,
        bool prepareArtwork,
        CoverPreview? preview,
        CancellationTokenSource updateCts,
        CancellationToken lifecycleToken,
        CancellationToken callerToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            updateCts.Token, lifecycleToken, callerToken);
        try
        {
            await UpdatePlayBarCoreAsync(music, version, prepareArtwork, preview, linked.Token);
        }
        finally
        {
            Interlocked.CompareExchange(ref _coverUpdateCts, null, updateCts);
            updateCts.Dispose();
        }
    }

    private async Task UpdatePlayBarCoreAsync(Music music, int version, bool prepareArtwork, CoverPreview? preview, CancellationToken token)
    {
        bool CanPublish() => !_disposed && state.Lifecycle.Phase != AppPhase.Stopping && !token.IsCancellationRequested
            && version == Volatile.Read(ref _coverUpdateVersion);
        bool CanPublishArtwork() => CanPublish() && ReferenceEquals(music, state.Playback.DisplayedPlaybackMusic);
        try
        {
            if (!CanPublish()) return;
            var coverVersion = CoverRequest.Capture(music);
            var files = await Task.Run(() => FindCurrentCoverFiles(coverVersion, token), token);
            byte[]? picData = null;
            if (files is null)
            {
                var cover = await Task.Run(() => ReadCoverAsync(coverVersion, token), token);
                if (cover is null) return;
                coverVersion = cover.Value.Version;
                picData = cover.Value.Bytes;
                if (picData.Length > 0)
                    files = await Task.Run(() => FindCurrentCoverFiles(coverVersion, token), token);
            }
            if (!coverVersion.IsCurrent() || token.IsCancellationRequested) return;

            if (prepareArtwork)
            {
                AnimatedWin2dControls.Impressionist.PaletteResult? palette = null;
                if (files is not null && coverVersion.ImageHash.Length > 0)
                {
                    string thumbPath = CoverLoadQueue.GetThumbCachePath(coverVersion.ImageHash, 150);
                    palette = await AnimatedWin2dControls.Impressionist.PaletteExtractor
                        .ExtractFromBmpCacheAsync(thumbPath, state.Preferences.PaletteAlgorithm, ct: token);
                }
                if (palette is null)
                {
                    picData ??= await CoverEncodedData.ReadFileAsync(files?.SourcePath ?? "", token);
                    if (picData is { Length: > 0 })
                        palette = await Task.Run(() =>
                            AnimatedWin2dControls.Impressionist.PaletteExtractor
                                .ExtractFromImageBytesAsync(picData, state.Preferences.PaletteAlgorithm, ct: token), token);
                }

                // 封面像素：仅供 RotatingMesh 背景着色器旋转层使用，其它着色器只取色、
                // 不做封面解码（非 RotatingMesh 模式零新增开销）。无封面时为 null，
                // 着色器回退到调色板渐变。
                AnimatedWin2dControls.Impressionist.ArtworkPixelData? artwork = null;
                if (state.Preferences.BackgroundShader == AnimatedWin2dControls.BackgroundShaderMode.RotatingMesh)
                {
                    // 优先读缩略图 BMP 缓存（90KB，最快）；
                    // 缓存缺失（首次播放/被清理）时直接用已读取的大图数据兜底。
                    if (files is not null && coverVersion.ImageHash.Length > 0)
                    {
                        string artworkThumbPath = CoverLoadQueue.GetThumbCachePath(coverVersion.ImageHash, 150);
                        artwork = await AnimatedWin2dControls.Impressionist.ArtworkPixelDecoder
                            .LoadSquareRgba8FromBmpCacheAsync(artworkThumbPath, ct: token);
                    }

                    if (artwork is null)
                    {
                        picData ??= await CoverEncodedData.ReadFileAsync(files?.SourcePath ?? "", token);
                        if (picData is { Length: > 0 })
                            artwork = await AnimatedWin2dControls.Impressionist.ArtworkPixelDecoder
                                .LoadSquareRgba8FromImageBytesAsync(picData, ct: token);
                    }
                }

                bool usesDefaultPalette = palette is null;
                if (usesDefaultPalette)
                    palette = await GetCurrentDefaultPaletteAsync(token);
                if (token.IsCancellationRequested) return;
                string artworkHash = picData is { Length: 0 } ? "" : coverVersion.ImageHash;

                void PublishArtwork()
                {
                    if (!CanPublishArtwork() || !coverVersion.IsCurrent()) return;
                    _defaultPaletteVersion++;
                    _artworkMusic = music;
                    _usesDefaultPalette = usesDefaultPalette;
                    state.Presentation.LyricPageBackdrop = (palette, artwork);
                    state.Presentation.PublishPlaybackCover(music, artworkHash);
                }

                // The UI sees the prepared artwork before the preview task reports completion.
                if (App.MainWindow.DispatcherQueue.HasThreadAccess) PublishArtwork();
                else App.MainWindow.DispatcherQueue.TryEnqueue(PublishArtwork);
            }

            // The outer task may still be draining when the core passes the media decision.
            if (preview is not null)
            {
                preview.AcceptsCommit = false;
                if (!preview.CommitToken.HasValue) return;
            }
            using var commitCancellation = preview?.CommitToken is { CanBeCanceled: true } commitToken
                ? CancellationTokenSource.CreateLinkedTokenSource(token, commitToken)
                : null;
            CancellationToken mediaToken = commitCancellation?.Token ?? token;
            mediaToken.ThrowIfCancellationRequested();

            // 正常路径只保留共享文件；缓存失败时才保留原图/已有字节用于兜底。
            string? mediaCoverPath = null;
            byte[]? mediaFallbackCover = picData;
            if (files is { } mediaFiles)
            {
                try
                {
                    string displayPath = GetDisplayCoverCachePath(mediaFiles.RawPath);
                    mediaCoverPath = await Task.Run(
                        () => PlaybackCoverImage.GetOrCreateAsync(mediaFiles.RawPath, mediaToken, displayPath), mediaToken);
                    mediaFallbackCover = null;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                { logger.LogWarning(ex, "准备系统媒体封面缓存失败"); }
            }
            picData = null;

            // --- 阶段 D: 更新系统媒体控制 (SMTC) ---
            // 在 UI 线程提交；实际文件打开由媒体服务的后台任务处理。
            var fallbackHolder = new CoverFallbackHolder(mediaFallbackCover);
            mediaFallbackCover = null;
            var fallbackRegistration = mediaToken.Register(
                static holder => ((CoverFallbackHolder)holder!).Clear(), fallbackHolder);
            bool enqueued = App.MainWindow.DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    var fallbackCover = fallbackHolder.Take();
                    if (!CanPublish() || !coverVersion.IsCurrent() || preview?.CommitToken is { IsCancellationRequested: true }
                        || !ReferenceEquals(music, state.Playback.CurrentPlayingMusic)) return;

                    media.UpdateSystemMediaControlsState();
                    _ = media.UpdateMediaInfoFromFile(
                        music.Title,
                        music.Author,
                        music.Album,
                        mediaCoverPath,
                        fallbackCover);
                }
                finally
                {
                    fallbackHolder.Clear();
                    fallbackRegistration.Dispose();
                }
            });
            if (!enqueued)
            {
                fallbackHolder.Clear();
                fallbackRegistration.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, $"更新播放栏失败: {ex.Message}");
        }
        finally
        {
            if (preview is not null) preview.AcceptsCommit = false;
        }
    }

    private static CoverFiles? FindCurrentCoverFiles(CoverRequest version, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (version.ImageHash.Length == 0) return null;
        string path = FindRawCachePath(version.ImageHash);
        if (path.Length == 0) return null;
        if (File.Exists(path))
            return CoverImageLimits.IsEncodedSizeSupported(new FileInfo(path).Length) && version.IsLocalCacheCurrent(path, token)
                ? new CoverFiles(path, path) : null;

        string? display = PlaybackCoverImage.FindExistingDisplayPath(GetDisplayCoverCachePath(path));
        return display is not null && version.IsLocalCacheCurrent(display, token) ? new CoverFiles(path, display) : null;
    }

    private void DisplayCoverChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_disposed || sender is not Music music || !ReferenceEquals(music, _displayMusic)) return;
        if (args.PropertyName is nameof(Music.Extension) or nameof(Music.CodecId) or nameof(Music.EncodingKind)
            or nameof(Music.BitRate) or nameof(Music.SampleRate) or nameof(Music.BitDepth))
        {
            state.Presentation.SourceMusicInfo = SourceAudioFormat.Describe(music);
            return;
        }
        if (args.PropertyName is not (nameof(Music.CoverSourceStamp) or nameof(Music.CoverOverridePath)) &&
            (args.PropertyName != nameof(Music.ImageHash) || !music.IsRemote)) return;
        _artworkMusic = null;
        _ = UpdatePlayBar(music, publishMedia: state.Playback.TransitionPresentation is not { IsCommitted: false });
    }

    public void ThemeChangedUpdateCover()
    {
        if (state.Playback.DisplayedPlaybackMusic is null) return;
        state.Preferences.IsDarkMode = state.Preferences.ThemeType switch { "Dark" => true, "Light" => false, _ => !GetIsLightTheme() };
    }

    private readonly DefaultCoverPaletteCache _defaultPalettes = new(LoadDefaultPaletteAsync);

    private static Task<AnimatedWin2dControls.Impressionist.PaletteResult?> LoadDefaultPaletteAsync(
        bool isDark, AnimatedWin2dControls.Impressionist.PaletteAlgorithm algorithm, CancellationToken token) =>
        Task.Run(async () =>
        {
            string name = isDark ? "default_cover_black.png" : "default_cover_white.png";
            string path = Path.Combine(AppContext.BaseDirectory, "Assets", name);
            byte[] bytes = await File.ReadAllBytesAsync(path, token);
            return await AnimatedWin2dControls.Impressionist.PaletteExtractor
                .ExtractFromImageBytesAsync(bytes, algorithm, ct: token);
        }, token);

    private async ValueTask<AnimatedWin2dControls.Impressionist.PaletteResult?> GetCurrentDefaultPaletteAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                bool isDark = state.Preferences.IsDarkMode;
                var algorithm = state.Preferences.PaletteAlgorithm;
                var palette = await _defaultPalettes.GetAsync(isDark, algorithm, token);
                if (isDark == state.Preferences.IsDarkMode && algorithm == state.Preferences.PaletteAlgorithm)
                    return palette;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "默认封面取色失败");
            return null;
        }
    }

    private void OnCoverSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(state.Preferences.IsDarkMode) or nameof(state.Preferences.PaletteAlgorithm))
            _ = RefreshDefaultPaletteAsync();
        else if (e.PropertyName == nameof(state.Preferences.MusicCoverCache) && state.Playback.DisplayedPlaybackMusic is { } music)
        {
            // 根目录切换后，即使歌曲标识不变，也要重新取得原图并刷新展示控件。
            _artworkMusic = null;
            _defaultPaletteVersion++;
            state.Presentation.PublishPlaybackCover(null, "");
            _ = UpdatePlayBar(music, publishMedia: state.Playback.TransitionPresentation is not { IsCommitted: false });
        }
        else if (e.PropertyName == nameof(state.Preferences.IsAutoCoverEnabled) && state.Preferences.IsAutoCoverEnabled &&
            state.Playback.DisplayedPlaybackMusic is { IsRemote: true } remoteMusic)
        {
            _artworkMusic = null;
            _ = UpdatePlayBar(remoteMusic, publishMedia: state.Playback.TransitionPresentation is not { IsCommitted: false });
        }
    }

    // UI 线程捕获状态；解码在后台，发布前再次核对，避免旧主题/旧歌曲覆盖当前结果。
    private Task RefreshDefaultPaletteAsync(CancellationToken token = default)
        => tasks.RunAsync(_ => RefreshDefaultPaletteCoreAsync(token));
    private async Task RefreshDefaultPaletteCoreAsync(CancellationToken token)
    {
        int version = ++_defaultPaletteVersion;
        var music = _artworkMusic;
        if (!_usesDefaultPalette || music is null || !ReferenceEquals(music, state.Playback.DisplayedPlaybackMusic)) return;
        bool isDark = state.Preferences.IsDarkMode;
        var algorithm = state.Preferences.PaletteAlgorithm;
        try
        {
            var palette = await _defaultPalettes.GetAsync(isDark, algorithm, token);
            App.MainWindow.DispatcherQueue.TryEnqueue(() =>
            {
                if (!_disposed && (state.Lifecycle.Phase != AppPhase.Stopping) && !token.IsCancellationRequested && version == _defaultPaletteVersion && _usesDefaultPalette &&
                    ReferenceEquals(music, state.Playback.DisplayedPlaybackMusic) &&
                    isDark == state.Preferences.IsDarkMode && algorithm == state.Preferences.PaletteAlgorithm)
                    state.Presentation.LyricPageBackdrop = (palette, state.Presentation.LyricPageBackdrop.Artwork);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger.LogWarning(ex, "默认封面取色失败"); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var updateCts = Interlocked.Exchange(ref _coverUpdateCts, null);
        updateCts?.Cancel();
        // The running operation owns disposal; this only sends cancellation.
        Interlocked.Increment(ref _coverUpdateVersion);
        _defaultPaletteVersion++;
        state.Preferences.PropertyChanged -= OnCoverSettingsChanged;
        state.Playback.PropertyChanged -= OnPlaybackChanged;
        _coverPreview = null;
        if (_displayMusic is not null) _displayMusic.PropertyChanged -= DisplayCoverChanged;
        _displayMusic = _artworkMusic = null;
        state.Presentation.PublishPlaybackCover(null, state.Presentation.LyricPageBackgroundHash);
        state.Presentation.LyricPageBackdrop = default;
    }
}
