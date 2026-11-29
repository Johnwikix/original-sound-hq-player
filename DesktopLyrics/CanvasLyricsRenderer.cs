using AnimatedWin2dControls.Enums;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl;
using AnimatedWin2dControls.Interop;
using AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Windows.Foundation;
using Windows.UI;

namespace WinUIMusicPlayer.DesktopLyrics
{
    /// <summary>
    /// Win2D 逐字歌词渲染器（薄宿主）：只渲染当前一行 + 翻译，单行块垂直居中，逐字扫光 +
    /// 发光/字浮/字缩动效（经 LyricsAnimator 驱动，触发语义与主界面一致）。
    /// 直接组装 External 库内部件（RenderLyricsLine / LyricsLineRenderer / LyricsLayoutManager /
    /// LyricsAnimator，均零静态总线依赖、全参数注入），绕开 LyricsRenderCoordinator 的整页滚动逻辑；
    /// 样式完全来自 <see cref="DesktopLyricsStyle"/>（不消费主界面 LyricsSettingsBus），
    /// 数据经 <see cref="IDesktopLyricsRenderer"/> 的 Set* 由宿主窗口推送（总线转发零改动）。
    /// 无描边（共享库描边入口恒传 0）；可读性三重保障：环境自适应取色（按背景切黑/白文字色）+
    /// 文字色反相的软阴影（主文本复用共享库的字形遮罩，发音和译文各用整行遮罩）。
    /// UI 线程发布设置快照，CanvasAnimatedControl 在更新帧消费。
    /// Win2D 资源由渲染线程持有，关闭和设备重建通过同一屏障等待渲染操作结束。
    /// </summary>
    public sealed class CanvasLyricsRenderer : IDesktopLyricsRenderer
    {
        private const double SyncThresholdMs = 500;   // 内部时钟与外部观测的硬同步阈值（seek/大跳才触发）
        private const double UnplayedOpacity = 0.4;   // 未播放部分与原色的明暗拉离比例：预混为不透明色，
                                                      // 避免半透明填充在发光/暂停态效果链里叠出多层色阶。
                                                      // 压暗/提亮方向按歌词色亮度定，见 ComputeUnplayedFill
        private const double SecondaryOpacity = 0.6;  // 翻译行透明度（与文本渲染器 TransOpacity 一致）
        private const int TargetFrameRate = 60;
        private const string DefaultFontFamily = "Segoe UI";

        // 逐字动效量值（是否启用/强度/长音节阈值均由样式控制）：默认取主界面默认
        // （GlowAmount=5px / CharFloatAmount=5px / CharScaleAmount=110%→1.1）
        private const double FloatDurationMs = 450;

        private readonly CanvasAnimatedControl _canvas = new() { ClearColor = Colors.Transparent };
        private readonly object _renderGate = new();
        private FrameEventSubscription? _updateSubscription;
        private FrameEventSubscription? _drawSubscription;
        private readonly LyricsLineRenderer _lineRenderer = new();
        private readonly LyricsAnimator _animator = new();
        private readonly List<RenderLyricsLine> _renderLineList = [];   // 单元素列表，供动画器驱动当前行
        private readonly ValueTransition<double> _scrollTransitionStub =
            new(0, EasingHelper.GetInterpolatorByEasingType<double>(EasingType.Sine), 0.3);   // 动画器读取时长/插值器用，本宿主无滚动
        private int _animationVersion;
        private bool _lineJustRebuilt;

        private List<LyricLine>? _lyrics;
        private RenderLyricsLine? _currentLine;   // 仅当前行的 Win2D 资源；切行/样式/尺寸变化时整体重建
        private int _currentIndex = -1;
        private bool _lyricsChanged;
        private bool _layoutDirty = true;
        private double _lastLayoutWidth;
        private double _lastLayoutHeight;

        private double _internalTimeMs;
        private bool _timeSyncValid;
        private long _lastTotalMs;
        private double _offsetMs;
        private bool _isPlaying;

        private double _fontSize = 36;
        private string _fontFamily = DefaultFontFamily;
        private Color _color = Colors.White;
        private int _fontWeight = 400;
        private bool _showTranslation = true;
        private bool _showPronunciation = true;
        private bool _glow = true;
        private bool _charFloat = true;
        private WordByWordEffectMode _wordByWordEffectMode;
        private bool _charScale = true;
        private double _longSyllableThreshold = 700;
        private double _glowAmountPx = 5.0;
        private double _floatAmountPx = 5.0;
        private double _scaleFactor = 1.10;
        private double _shadowAmount = 50;
        private bool _disposed;
        private StyleSnapshot? _pendingStyle;

        private sealed class StyleSnapshot(DesktopLyricsStyle value)
        {
            public DesktopLyricsStyle Value { get; } = value;
        }

        // 反相软阴影按需创建，随当前行或阴影设置释放。
        private ShadowMask? _primaryShadow;
        private ShadowMask? _secondaryShadow;
        private ShadowMask? _pronunciationShadow;

        private sealed class ShadowMask(CanvasCommandList source, bool ownsSource) : IDisposable
        {
            private readonly TintEffect _tint = new() { Source = source };
            private GaussianBlurEffect? _blur;

            public void Draw(CanvasDrawContext ds, Color color)
            {
                if (_tint.Color != color) _tint.Color = color;
                _blur ??= new GaussianBlurEffect
                {
                    Source = _tint,
                    BlurAmount = DesktopLyricsShadow.BlurSigma,
                    BorderMode = EffectBorderMode.Soft,
                };
                ds.DrawImage(_blur);
            }

            public void Dispose()
            {
                try { _blur?.Dispose(); }
                finally
                {
                    try { _tint.Dispose(); }
                    finally { if (ownsSource) source.Dispose(); }
                }
            }
        }

        /// <summary>跨线程文本边界盒：RebuildLine 在渲染线程写入、UI 线程读取。
        /// 用不可变引用的原子赋值传递（Nullable&lt;Rect&gt; 结构体直接跨线程读会有撕裂风险）。</summary>
        private sealed class TextBoundsBox
        {
            public TextBoundsBox(Rect value) => Value = value;
            public Rect Value { get; }
        }

        private volatile TextBoundsBox? _lastTextBounds;

        /// <summary>最近一次实际绘制的文本区域（元素坐标 DIP，主文本+翻译合并边界）；null = 当前无文本。</summary>
        public Rect? LastTextBounds => _lastTextBounds?.Value;

        public CanvasLyricsRenderer()
        {
            _canvas.TargetElapsedTime = TimeSpan.FromMilliseconds(1000.0 / TargetFrameRate);
            _canvas.CreateResources += OnCanvasCreateResources;
            _updateSubscription = FrameEventSubscription.SubscribeUpdate(_canvas, OnCanvasUpdate);
            try { _drawSubscription = FrameEventSubscription.SubscribeDraw(_canvas, OnCanvasDraw); }
            catch
            {
                _updateSubscription.Dispose();
                _updateSubscription = null;
                throw;
            }
        }

        public UIElement Content => _canvas;

        public void SetStyle(DesktopLyricsStyle style) => Volatile.Write(ref _pendingStyle, new StyleSnapshot(style));

        private void ApplyStyle(DesktopLyricsStyle style)
        {
            double fontSize = Math.Clamp(style.FontSize, 8, 300);
            string fontFamily = string.IsNullOrEmpty(style.FontFamily) ? DefaultFontFamily : style.FontFamily;
            int fontWeight = Math.Clamp(style.FontWeight, 100, 900);
            double threshold = Math.Clamp(style.LongSyllableThreshold, 0, 5000);
            double glow = Math.Clamp(style.GlowAmount, 0, 10);
            double lift = Math.Clamp(style.CharFloatAmount, 0, 10);
            double scale = Math.Clamp(style.CharScaleAmount, 50, 150) / 100.0;
            double shadow = style.ShadowAmount > 0 ? Math.Min(style.ShadowAmount, 100) : 0;
            // Zero disables these effects instead of requesting the animator's defaults.
            bool glowEnabled = style.Glow && glow > 0;
            bool liftEnabled = style.CharFloat && lift > 0;
            bool scaleEnabled = style.CharScale && double.IsFinite(scale) && scale != 1;

            // Animations restart on settings changes, while color and shadow can update the existing masks.
            _layoutDirty |= fontSize != _fontSize || fontFamily != _fontFamily || fontWeight != _fontWeight
                || _showTranslation != style.ShowTranslation || _showPronunciation != style.ShowPronunciation
                || _wordByWordEffectMode != style.WordByWordEffectMode
                || glowEnabled != _glow || liftEnabled != _charFloat || scaleEnabled != _charScale
                || (glowEnabled && glow != _glowAmountPx) || (liftEnabled && lift != _floatAmountPx)
                || (scaleEnabled && scale != _scaleFactor) || ((glowEnabled || scaleEnabled) && threshold != _longSyllableThreshold);

            _fontSize = fontSize;
            _fontFamily = fontFamily;
            _color = style.Color;
            _fontWeight = fontWeight;
            _showTranslation = style.ShowTranslation;
            _showPronunciation = style.ShowPronunciation;
            _wordByWordEffectMode = style.WordByWordEffectMode;
            _longSyllableThreshold = threshold;
            _glowAmountPx = glow;
            _floatAmountPx = lift;
            _scaleFactor = scale;
            _glow = glowEnabled;
            _charFloat = liftEnabled;
            _charScale = scaleEnabled;

            bool releaseShadow = _shadowAmount > 0 && shadow <= 0;
            _shadowAmount = shadow;
            if (releaseShadow)
            {
                try { DisposeShadowResources(); }
                finally { _currentLine?.DisposeGlyphClusterShadows(); }
            }
        }

        public void SetLyrics(IList<LyricLine>? lyrics)
        {
            _lyrics = lyrics as List<LyricLine> ?? (lyrics is null ? null : [.. lyrics]);
            _lyricsChanged = true;
        }

        public void SetPlaybackTime(long totalMs) => _lastTotalMs = totalMs;

        public void SetOffset(double offsetMs) => _offsetMs = offsetMs;

        public void SetSuspended(bool suspended)
        {
            if (!suspended) _timeSyncValid = false;
            _canvas.Paused = suspended;
        }

        public void SetIsPlaying(bool isPlaying)
        {
            if (_isPlaying == isPlaying) return;
            _isPlaying = isPlaying;
            if (isPlaying) _timeSyncValid = false;   // 恢复播放：下帧硬同步内部时钟（coordinator ResetTimeSync 同款）
        }

        public void Dispose()
        {
            // 与 Draw/CreateResources 共用屏障：Paused/解绑本身不代表当前绘制已退出。
            lock (_renderGate)
            {
                if (_disposed) return;
                _disposed = true;
            }
            _canvas.Paused = true;
            var draw = _drawSubscription;
            var update = _updateSubscription;
            _drawSubscription = null;
            _updateSubscription = null;
            try
            {
                try { draw?.Dispose(); }
                finally { update?.Dispose(); }
            }
            finally
            {
                _canvas.CreateResources -= OnCanvasCreateResources;
                try
                {
                    lock (_renderGate)
                    {
                        _lyrics = null;
                        Interlocked.Exchange(ref _pendingStyle, null);
                        DisposeCurrentLine();
                    }
                }
                finally { _canvas.RemoveFromVisualTree(); }
            }
        }

        // ── Canvas 回调（渲染线程） ──────────────────────────────────────────

        private void OnCanvasCreateResources(CanvasAnimatedControl sender, Microsoft.Graphics.Canvas.UI.CanvasCreateResourcesEventArgs args)
        {
            lock (_renderGate)
            {
                if (_disposed) return;
                // 设备重建与关闭也走同一屏障，防止迟到回调重建已退休的资源。
                DisposeCurrentLine();
                _currentIndex = -1;
                _layoutDirty = true;
            }
        }

        private void OnCanvasUpdate(TimeSpan elapsedTime)
        {
            lock (_renderGate)
            {
                if (_disposed) return;
                UpdateCore(_canvas, elapsedTime);
            }
        }

        private void UpdateCore(ICanvasAnimatedControl sender, TimeSpan elapsedTime)
        {
            try
            {
                if (Volatile.Read(ref _pendingStyle) is not null && Interlocked.Exchange(ref _pendingStyle, null) is { } style)
                    ApplyStyle(style.Value);

                if (_lyricsChanged)
                {
                    DisposeCurrentLine();
                    _currentIndex = -1;
                    _lyricsChanged = false;
                    _layoutDirty = true;
                }

                // 时间平滑：播放中内部时钟按帧自增（60fps 平滑），仅当外部观测与内部时钟的
                // 偏差超阈值（seek/大跳）才硬同步。注意不能用"相邻帧外部增量"作判据
                // （coordinator 同款写法）：桌面歌词消费的进度快照是底层 250ms 轮询的阶梯值，
                // 相邻帧增量恰好 ≈250ms，会频繁误触发硬同步把扫光钳成阶梯跳变。暂停时直接跟随外部时间。
                double externalTimeMs = _lastTotalMs;
                if (_isPlaying)
                {
                    if (!_timeSyncValid || Math.Abs(externalTimeMs - _internalTimeMs) > SyncThresholdMs)
                        _internalTimeMs = externalTimeMs;
                    else
                        _internalTimeMs += elapsedTime.TotalMilliseconds;
                    _timeSyncValid = true;
                }
                else
                {
                    _internalTimeMs = externalTimeMs;
                    _timeSyncValid = true;
                }
                double currentTimeMs = _internalTimeMs - _offsetMs;

                var lyrics = _lyrics;
                int newIndex = FindCurrentLineIndex(lyrics, currentTimeMs);
                bool lineChanged = newIndex != _currentIndex;
                _currentIndex = newIndex;

                double width = _canvas.Size.Width;
                double height = _canvas.Size.Height;
                bool sizeChanged = Math.Abs(width - _lastLayoutWidth) > 0.5 || Math.Abs(height - _lastLayoutHeight) > 0.5;
                if (_layoutDirty || lineChanged || sizeChanged)
                    RebuildLine(sender, newIndex >= 0 ? lyrics![newIndex] : null, width, height);

                // 逐字动效（发光/字浮/字缩）、逐字符"正在播放"标记与透明度过渡统一交给
                // LyricsAnimator 驱动（触发语义与主界面一致）：单元素列表 = 当前播放行。
                if (_renderLineList.Count > 0)
                {
                    _animationVersion++;
                    _animator.UpdateLines(
                        _renderLineList,
                        startIndex: 0,
                        endIndex: 0,
                        primaryPlayingLineIndex: 0,
                        lyricsWidth: width,
                        lyricsHeight: height,
                        targetYScrollOffset: 0,
                        playingLineTopOffsetFactor: 0.5,
                        isLyricsBlurEffectEnabled: false,
                        isLyricsOutOfSightEffectEnabled: false,
                        isLyricsFadeOutEffectEnabled: false,
                        unplayedPrimaryOpacity: 1.0,   // 未播放填充不透明（压暗预混进颜色，见 UnplayedOpacity 注释）
                        playedPrimaryOpacity: 1.0,
                        secondaryOpacity: SecondaryOpacity,
                        isLyricsGlowEffectEnabled: _glow,
                        lyricsGlowEffectAmount: _glowAmountPx,
                        lyricsGlowEffectLongSyllableDuration: _longSyllableThreshold,
                        isLyricsFloatAnimationEnabled: _charFloat,
                        lyricsFloatAnimationAmount: _floatAmountPx,
                        lyricsFloatAnimationDuration: FloatDurationMs,
                        isLyricsScaleEffectEnabled: _charScale,
                        lyricsScaleEffectAmount: _scaleFactor,
                        lyricsScaleEffectLongSyllableDuration: _longSyllableThreshold,
                        blurAmountMax: 0,
                        canvasYScrollTransition: _scrollTransitionStub,
                        elapsedTime: elapsedTime,
                        isMouseScrolling: false,
                        isMouseScrollingChanged: false,
                        isLayoutChanged: _lineJustRebuilt,
                        isPrimaryPlayingLineChanged: lineChanged,
                        currentPositionMs: currentTimeMs,
                        animationVersion: _animationVersion,
                        wordByWordEffectMode: _wordByWordEffectMode);
                }
                _lineJustRebuilt = false;
            }
            catch (Exception)
            {
                // 渲染线程异常绝不允许逃逸（逃逸 = 进程终止，见 Dispose 注释）；标记重建，下一帧重试
                _layoutDirty = true;
            }
        }

        private void OnCanvasDraw(CanvasDrawContext ds)
        {
            lock (_renderGate)
            {
                if (_disposed) return;
                DrawCore(_canvas, ds);
            }
        }

        private void DrawCore(ICanvasAnimatedControl sender, CanvasDrawContext ds)
        {
            ds.Clear(Colors.Transparent);

            var line = _currentLine;
            if (line?.PrimaryTextLayout is null) return;
            if (line.PrimaryTextLayout.LayoutBounds.Width <= 0 && line.PrimaryTextLayout.DrawBounds.Width <= 0) return;

            double currentTimeMs = _internalTimeMs - _offsetMs;

            try
            {
                // 缓存（含 UnplayedComposite）在 MeasureAndArrange 时被释放，惰性重建必须先于判空；
                // 无描边，共享库的描边宽度入口恒传 0（CachedStroke 保持空命令列表，不产生可见描边）
                line.EnsureCaches(sender, 0);
                if (line.CachedFill is null || line.UnplayedComposite is null) return;

                if (line.UnplayedFillTint != null)
                    line.UnplayedFillTint.Color = _color;   // 发音/翻译行与暂停态的填充色

                // 未播放填充 = 与歌词色拉开明暗的不透明预混色（亮色向黑压暗/暗色向白提亮）：
                // 已播放填充保持原色不透明。固定向黑压暗在黑字模式下会与已播放同色，扫光消失
                var unplayedFill = ComputeUnplayedFill();

                // 单行块垂直居中：MeasureAndArrange 自上而下定位，BottomRightPosition.Y 即块高
                float offsetY = (float)Math.Max(0, (_canvas.Size.Height - line.BottomRightPosition.Y) / 2);
                var prevTransform = ds.Transform;
                ds.Transform *= Matrix3x2.CreateTranslation(0, offsetY);

                _lineRenderer.IsPlaying = line.GetIsHighlighted(currentTimeMs);
                _lineRenderer.CurrentProgressMs = currentTimeMs;
                _lineRenderer.Line = line;
                _lineRenderer.PlayedFillColor = _color;
                _lineRenderer.UnplayedFillColor = unplayedFill;
                _lineRenderer.IsGlowEnabled = _glow;
                _lineRenderer.IsScaleEnabled = _charScale;
                _lineRenderer.IsFloatEnabled = _charFloat;
                _lineRenderer.WordByWordEffectMode = _wordByWordEffectMode;

                try
                {
                    if (!_lineRenderer.UsesGlyphEffects) line.DisposeGlyphClusterMasks();
                    DrawTextShadow(sender, ds, line);
                    _lineRenderer.Draw(sender, ds);
                }
                finally
                {
                    ds.Transform = prevTransform;
                }
            }
            catch (ObjectDisposedException)
            {
                // 设备丢失（coordinator 同款兜底）：弃缓存，下帧经 _layoutDirty 重建
                DisposeCurrentLine();
                _layoutDirty = true;
            }
            catch (Exception)
            {
                // 渲染线程异常绝不允许逃逸（逃逸 = 进程终止，见 Dispose 注释）；标记重建，下一帧重试
                _layoutDirty = true;
            }
        }

        // ── 行构建与释放 ─────────────────────────────────────────────────────

        /// <summary>未播放填充色：按歌词色亮度（YIQ）选明暗拉离方向——亮色文字向黑压暗、
        /// 暗色文字（自适应黑字/用户深色）向白提亮，比例 <see cref="UnplayedOpacity"/>，
        /// 保证任何歌词色下已播放与未播放部分都有可见的扫光明暗差。</summary>
        private Color ComputeUnplayedFill()
        {
            double yiq = ((_color.R * 299) + (_color.G * 587) + (_color.B * 114)) / 1000.0;
            byte target = yiq >= 128 ? (byte)0 : byte.MaxValue;
            byte Mix(byte c) => (byte)Math.Round(c + (target - c) * UnplayedOpacity);
            return Color.FromArgb(255, Mix(_color.R), Mix(_color.G), Mix(_color.B));
        }

        /// <summary>重建当前行的数据与 Win2D 布局资源（切行/样式/尺寸/设备重建时调用）。</summary>
        private void RebuildLine(ICanvasResourceCreator resourceCreator, LyricLine? source, double width, double height)
        {
            DisposeCurrentLine();
            _lastLayoutWidth = width;
            _lastLayoutHeight = height;
            // 画布尚未完成首次布局（Size 仍为 0）时不建布局，保持 _layoutDirty 等有效尺寸后重建，
            // 避免 CanvasTextLayout 收到负的可用宽度（MeasureAndArrange 内部要扣 40px 左右留白）
            if (width < 60 || height < 20)
            {
                _layoutDirty = true;
                return;
            }
            _layoutDirty = false;   // 尺寸有效，本次布局已消费脏标记
            if (source is null) return;

            try
            {
                var line = new RenderLyricsLine();
                _currentLine = line;
                line.LoadFromLyricLine(source, source.EndMs);
                _renderLineList.Add(line);
                LyricsLayoutManager.MeasureAndArrange(
                    resourceCreator,
                    _renderLineList,
                    (int)_fontSize,
                    _showTranslation ? (int)(_fontSize * 0.7) : 0,   // 0 = 不建翻译布局（ShowTranslation 关）
                    _fontFamily,
                    CanvasHorizontalAlignment.Center,
                    width,
                    height,
                    0,   // 描边宽度恒 0（无描边）
                    _fontWeight,
                    showPronunciation: _showPronunciation,
                    preserveFloatTransitions: _charFloat);
                ReportTextBounds(line, height);
                line.PlayedPrimaryOpacityTransition.Start(1.0);
                line.UnplayedPrimaryOpacityTransition.Start(1.0);
                line.SecondaryOpacityTransition.Start(SecondaryOpacity);
                _lineJustRebuilt = true;
            }
            catch (ObjectDisposedException)
            {
                DisposeCurrentLine();
                _layoutDirty = true;
            }
            catch
            {
                DisposeCurrentLine();
                throw;
            }
        }

        /// <summary>上报当前行实际绘制边界（元素坐标 DIP，主文本、发音和翻译合并）：
        /// 布局边界 + 布局内位置偏移，再补上垂直居中平移——OnCanvasDraw 绘制时才加
        /// offsetY（(画布高-块高)/2，见 OnCanvasDraw），此处用同样的公式补偿，
        /// 窗口据此把环境取色采样收窄到歌词实际所在的背景环带。</summary>
        private void ReportTextBounds(RenderLyricsLine line, double canvasHeight)
        {
            double offsetY = Math.Max(0, (canvasHeight - line.BottomRightPosition.Y) / 2);
            bool hasBounds = false;
            Rect bounds = default;
            if (line.PrimaryTextLayout is { } primary)
            {
                var b = primary.LayoutBounds;
                bounds = new Rect(b.X + line.PrimaryPosition.X, b.Y + line.PrimaryPosition.Y + offsetY, b.Width, b.Height);
                hasBounds = true;
            }
            if (line.PronunciationLayer.Reveal.Value > 0.001 && line.PronunciationLayer.Layout is { } pronunciation)
            {
                var b = pronunciation.LayoutBounds;
                var pronunciationBounds = new Rect(b.X + line.PronunciationLayer.Position.X,
                    b.Y + line.PronunciationLayer.Position.Y + offsetY, b.Width, b.Height);
                if (hasBounds) bounds.Union(pronunciationBounds);
                else bounds = pronunciationBounds;
                hasBounds = true;
            }
            if (line.TranslationLayer.Reveal.Value > 0.001 && line.TranslationLayer.Layout is { } secondary)
            {
                var b = secondary.LayoutBounds;
                var translation = new Rect(b.X + line.TranslationLayer.Position.X, b.Y + line.TranslationLayer.Position.Y + offsetY, b.Width, b.Height);
                if (hasBounds) bounds.Union(translation);
                else bounds = translation;
                hasBounds = true;
            }
            _lastTextBounds = hasBounds ? new TextBoundsBox(bounds) : null;
        }

        private void DisposeCurrentLine()
        {
            var line = _currentLine;
            _currentLine = null;
            _lineRenderer.Line = null;
            _lineRenderer.ClearSharedResources();
            _renderLineList.Clear();
            _lastTextBounds = null;

            // The whole-line shadow can reference CachedFill. Release it before the line.
            try { DisposeShadowResources(); }
            finally
            {
                try { line?.DisposeCaches(); }
                finally
                {
                    try { line?.DisposeTextLayout(); }
                    finally { line?.DisposeTextGeometry(); }
                }
            }
        }

        // ── 反相软阴影 ───────────────────────────────────────────────────────

        private static ShadowMask? CreateAuxiliaryShadow(ICanvasResourceCreator resourceCreator, RenderLyricsAuxiliaryLayer layer)
        {
            if (layer.Layout is not { } layout) return null;

            var mask = new CanvasCommandList(resourceCreator);
            try
            {
                using (var ds = mask.CreateDrawingSession())
                    ds.DrawTextLayout(layout, layer.Position, Colors.White);
                return new ShadowMask(mask, ownsSource: true);
            }
            catch
            {
                mask.Dispose();
                throw;
            }
        }

        private void DrawTextShadow(ICanvasResourceCreator resourceCreator, CanvasDrawContext ds, RenderLyricsLine line)
        {
            double shadowAmount = _shadowAmount;
            if (shadowAmount <= 0) return;

            bool useGlyphMasks = _lineRenderer.PrepareGlyphEffects(resourceCreator);
            if (!useGlyphMasks && line.CachedFill is { } mask)
                _primaryShadow ??= new ShadowMask(mask, ownsSource: false);
            var secondaryShadow = line.TranslationLayer.Reveal.Value > 0.001
                ? _secondaryShadow ??= CreateAuxiliaryShadow(resourceCreator, line.TranslationLayer)
                : null;
            var pronunciationShadow = line.PronunciationLayer.Reveal.Value > 0.001
                ? _pronunciationShadow ??= CreateAuxiliaryShadow(resourceCreator, line.PronunciationLayer)
                : null;

            var (baseAlpha, extraAlpha) = DesktopLyricsShadow.SplitStrength(shadowAmount);
            for (int pass = 0; pass < 2; pass++)
            {
                float alpha = pass == 0 ? baseAlpha : extraAlpha;
                if (alpha <= 0) break;
                var color = DesktopLyricsShadow.Invert(_color, alpha);
                if (useGlyphMasks)
                    _lineRenderer.DrawGlyphShadows(ds, color, DesktopLyricsShadow.BlurSigma);
                else
                    _primaryShadow?.Draw(ds, color);

                secondaryShadow?.Draw(ds, color);
                pronunciationShadow?.Draw(ds, color);
            }
        }

        private void DisposeShadowResources()
        {
            try { _primaryShadow?.Dispose(); }
            finally
            {
                _primaryShadow = null;
                try { _secondaryShadow?.Dispose(); }
                finally
                {
                    _secondaryShadow = null;
                    try { _pronunciationShadow?.Dispose(); }
                    finally { _pronunciationShadow = null; }
                }
            }
        }

        /// <summary>二分查找当前行（StartMs &lt;= t 的最后一行；间隙期保持上一行，与文本渲染器行为一致）。</summary>
        private static int FindCurrentLineIndex(List<LyricLine>? lyrics, double effectiveMs)
        {
            if (lyrics is null || lyrics.Count == 0) return -1;

            int lo = 0, hi = lyrics.Count - 1;
            int matched = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >>> 1;
                if (lyrics[mid].StartMs <= effectiveMs)
                {
                    matched = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            return matched;
        }
    }
}
