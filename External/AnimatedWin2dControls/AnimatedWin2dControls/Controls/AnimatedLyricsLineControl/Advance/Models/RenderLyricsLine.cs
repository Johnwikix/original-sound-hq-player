using AnimatedWin2dControls.Enums;
using AnimatedWin2dControls.Interop;
using AnimatedWin2dControls.Shaders;
using ComputeSharp.D2D1.WinUI;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Windows.Foundation;

namespace AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance
{
    public class RenderLyricsLine : BaseRenderLyrics
    {
        public List<RenderLyricsChar> PrimaryRenderChars { get; private set; } = [];
        public List<RenderLyricsSyllable> PrimaryRenderSyllables { get; private set; } = [];
        public IReadOnlyList<RenderLyricsGlyphCluster> PrimaryGlyphClusters =>
            _primaryGlyphClusters ?? (IReadOnlyList<RenderLyricsGlyphCluster>)Array.Empty<RenderLyricsGlyphCluster>();
        private List<RenderLyricsGlyphCluster>? _primaryGlyphClusters;
        private float? _glyphMaskStrokeWidth;
        private float _cachedStrokeWidth;

        /// <summary>The layout-relative extent of the paint shared by all glyph masks.</summary>
        public Rect GlyphPaintBounds { get; private set; }

        public ValueTransition<double> BlurAmountTransition { get; set; }
        public ValueTransition<double> ScaleTransition { get; set; }
        internal ValueTransition<double>? FanAngleTransition { get; set; }
        internal int FanAngleAnimationVersion { get; set; }
        internal double FanAngleTarget { get; set; }

        public ValueTransition<double> PlayedPrimaryOpacityTransition { get; set; }
        internal ValueTransition<double>? EntryGlowTransition { get; set; }
        public ValueTransition<double> UnplayedPrimaryOpacityTransition { get; set; }
        public ValueTransition<double> SecondaryOpacityTransition { get; set; }
        public RenderLyricsAuxiliaryLayer PronunciationLayer { get; } = new();
        public RenderLyricsAuxiliaryLayer TranslationLayer { get; } = new();

        public ValueTransition<double> PrimaryXOffsetTransition { get; set; }
        public ValueTransition<double> SecondaryXOffsetTransition { get; set; }

        public ValueTransition<double> YOffsetTransition { get; set; }
        public LyricScrollMotion ScrollMotion { get; } = new();

        public CanvasTextLayout? PrimaryTextLayout { get; private set; }
        public CanvasTextLayout? SecondaryTextLayout => TranslationLayer.Layout;

        public Vector2 PrimaryPosition { get; set; }
        public Vector2 SecondaryPosition => TranslationLayer.Position;

        // Win2D command lists are recorded at a fixed position. During the
        // secondary-height transition the logical row moves, so rendering uses
        // this cached origin plus a transform offset instead of sampling the
        // old cache with the new layout coordinates.
        public Vector2 CachedPrimaryPosition { get; private set; }
        public double LayoutOffsetY => PrimaryPosition.Y - CachedPrimaryPosition.Y;

        public Vector2 TopLeftPosition { get; set; }
        public Vector2 CenterPosition { get; set; }
        public Vector2 BottomRightPosition { get; set; }

        public CanvasGeometry? PrimaryCanvasGeometry { get; private set; }

        public string PrimaryText { get; set; } = "";
        public string TranslationText { get; private set; } = "";
        public string PronunciationText { get; private set; } = "";
        public double LayerSpacing => (PrimaryTextLayout?.LayoutBounds.Height ?? 30) * 0.1;
        public double CurrentSecondaryHeight => PronunciationLayer.SlotHeight(LayerSpacing) + TranslationLayer.SlotHeight(LayerSpacing);
        /// <summary>Indicates that a pronunciation or translation reveal is still changing row geometry.</summary>
        public bool IsSecondaryLayoutTransitioning =>
            PronunciationLayer.Reveal.IsTransitioning || TranslationLayer.Reveal.IsTransitioning;

        public CanvasCommandList? CachedStroke { get; private set; }
        public CanvasCommandList? CachedFill { get; private set; }

        public TintEffect? UnplayedFillTint { get; private set; }
        public TintEffect? UnplayedStrokeTint { get; private set; }
        public CompositeEffect? UnplayedComposite { get; private set; }

        public CanvasTextLayoutRegion[]? PrimaryTextRegions { get; private set; }
        public RenderLyricsRegion[]? RenderLyricsRegions { get; private set; }

        /// <summary>
        /// 布局期录制的静态白→黑渐变 CommandList，作为各 region 播放进度填充的
        /// 颜色源（<see cref="RenderLyricsRegion"/> 的 CropEffect 输入）。
        /// 录制一次后不再重建，动画全部由 ColorMatrix/Crop 属性更新驱动。
        /// </summary>
        public CanvasCommandList? RampFillCommandList { get; private set; }

        /// <summary>
        /// 布局期录制的"带宽渐变"CommandList：白→黑全量程（255 电平）铺满
        /// <see cref="FadeBandWidthMax"/> 像素。fade 带（≤ fadeWMax 宽）采样它时
        /// 恒有 ≥1 电平/px，等价于直接绘制渐变，无全行 Ramp 采样带来的色阶断层。
        /// 录制在画布原点 [0, fadeWMax]，运行时由 Transform2DEffect 平移定位到
        /// 当前 band 位置（仅属性更新，零分配）。
        /// </summary>
        public CanvasCommandList? BandFillCommandList { get; private set; }

        /// <summary>fade 带的最大宽度（像素），与 <see cref="BandFillCommandList"/> 同步录制。</summary>
        public float FadeBandWidthMax { get; private set; }

        private static readonly CanvasGradientStop[] s_rampStops =
        {
            new() { Position = 0f, Color = Microsoft.UI.Colors.White },
            new() { Position = 1f, Color = Microsoft.UI.Colors.Black },
        };

        public double? PrimaryLineHeight => _cachedPrimaryLineHeight;
        private double _cachedPrimaryLineHeight;

        public bool IsPrimaryHasRealSyllableInfo { get; set; }
        internal bool WasWordAnimationEnabled { get; set; }

        internal bool UsesWordAnimation(WordByWordEffectMode mode) => mode switch
        {
            WordByWordEffectMode.Always => true,
            WordByWordEffectMode.Never => false,
            _ => IsPrimaryHasRealSyllableInfo,
        };

        /// <summary>Gets the display highlight boundary without extending word or line playback progress.</summary>
        public double? HighlightEndMs { get; private set; }

        /// <summary>Keeps the outgoing word effects visible during the flow-wave exit, independently of musical focus.</summary>
        public bool IsWordEffectsRetiring { get; internal set; }

        /// <summary>Determines whether the line retains its display highlight at the given playback position.</summary>
        /// <param name="currentMs">The playback position in milliseconds.</param>
        /// <returns><see langword="true"/> while the display interval is active; otherwise, <see langword="false"/>.</returns>
        public bool GetIsHighlighted(double currentMs) => StartMs <= currentMs && currentMs < (HighlightEndMs ?? EndMs);

        public CropEffect? CachedCropEffect { get; private set; }
        public GaussianBlurEffect? CachedBlurEffect { get; private set; }
        public OpacityEffect? CachedOpacityEffect { get; private set; }
        private PixelShaderEffect<ScRgbPlaybackEffect>? _hdrUnplayed;
        private float _hdrUnplayedWhite;
        private ColorMatrixEffect? _entryGlowInk;
        private GaussianBlurEffect? _entryGlowHalo;
        private PixelShaderEffect<PlaybackTextGlowCoreEffect>? _hdrEntryGlowInk;
        private bool _entryGlowUsesHdr;

        internal ICanvasImage GetEntryGlowFill(Matrix5x4 color)
        {
            var fill = _entryGlowInk ??= new ColorMatrixEffect
            {
                Source = CachedFill,
                BufferPrecision = _entryGlowUsesHdr ? CanvasBufferPrecision.Precision16Float : null
            };
            fill.ColorMatrix = color;
            return fill;
        }

        internal (ICanvasImage Ink, GaussianBlurEffect Halo) PrepareEntryGlow(
            ICanvasImage ink, float radius, PlaybackHdrColor hdr, float peak, float strength)
        {
            // A projected command list can record several rows before replaying them.
            // Each row owns the effect chain and its source for that replay.
            _entryGlowHalo ??= new GaussianBlurEffect { BorderMode = EffectBorderMode.Soft };
            if (_entryGlowUsesHdr != hdr.IsEnabled)
            {
                CanvasBufferPrecision? precision = hdr.IsEnabled ? CanvasBufferPrecision.Precision16Float : null;
                if (_entryGlowInk is { } fill)
                    fill.BufferPrecision = precision;
                _entryGlowHalo.BufferPrecision = precision;
                _entryGlowUsesHdr = hdr.IsEnabled;
            }

            if (hdr.IsEnabled && peak > hdr.White)
            {
                _hdrEntryGlowInk ??= new PixelShaderEffect<PlaybackTextGlowCoreEffect>();
                if (!ReferenceEquals(_hdrEntryGlowInk.Sources[0], ink))
                    _hdrEntryGlowInk.Sources[0] = ink;
                _hdrEntryGlowInk.ConstantBuffer = new PlaybackTextGlowCoreEffect(hdr.White, peak, strength);
                ink = _hdrEntryGlowInk;
            }

            if (!ReferenceEquals(_entryGlowHalo.Source, ink))
                _entryGlowHalo.Source = ink;
            _entryGlowHalo.BlurAmount = radius;
            return (ink, _entryGlowHalo);
        }

        internal ICanvasImage GetHdrUnplayed(OpacityEffect opacity, float white)
        {
            if (_hdrUnplayed is null)
            {
                // A projected command list replays all rows after recording. The shader's
                // source must stay bound to this row until that replay has completed.
                _hdrUnplayed = new PixelShaderEffect<ScRgbPlaybackEffect>();
                _hdrUnplayed.Sources[0] = opacity;
                _hdrUnplayedWhite = float.NaN;
            }

            if (_hdrUnplayedWhite != white)
            {
                _hdrUnplayed.ConstantBuffer = new ScRgbPlaybackEffect(white);
                _hdrUnplayedWhite = white;
            }

            return _hdrUnplayed;
        }

        /// <summary>
        /// 上一次被 <see cref="LyricsAnimator.UpdateLines"/> 处理的 animationVersion。
        /// 初始为 <see cref="int.MinValue"/> 作为"从未处理"哨兵，保证首次进入动画器时
        /// <c>LastProcessedVersion &lt; animationVersion - 1</c> 必成立，触发距离效果重算。
        /// </summary>
        public int LastProcessedVersion { get; set; } = int.MinValue;

        public RenderLyricsLine()
        {
            var interpolator = EasingHelper.GetInterpolatorByEasingType<double>(EasingType.Sine);

            BlurAmountTransition = new(0, interpolator, 0.3);
            ScaleTransition = new(1.0, interpolator, 0.3);
            PlayedPrimaryOpacityTransition = new(0, interpolator, 0.3);
            UnplayedPrimaryOpacityTransition = new(0, interpolator, 0.3);
            SecondaryOpacityTransition = new(0, interpolator, 0.3);
            PrimaryXOffsetTransition = new(0, interpolator, 0.3);
            SecondaryXOffsetTransition = new(0, interpolator, 0.3);
            YOffsetTransition = new(0, interpolator, 0.3);
        }

        public void LoadFromLyricLine(LyricLine lyricLine, double nextLineStartMs)
        {
            PrimaryRenderSyllables.Clear();

            var words = CollectionsMarshal.AsSpan(lyricLine.Words);
            int totalLen = 0;
            for (int i = 0; i < words.Length; i++)
                totalLen += (words[i].Word ?? "null").Length;

            PrimaryText = string.Create(totalLen, lyricLine.Words, static (span, ws) =>
            {
                int pos = 0;
                foreach (var w in ws)
                {
                    var s = w.Word ?? "null";
                    s.AsSpan().CopyTo(span[pos..]);
                    pos += s.Length;
                }
            });
            TranslationText = lyricLine.TransLateText ?? "";
            PronunciationText = lyricLine.PronunciationText ?? "";

            StartMs = lyricLine.StartMs;
            EndMs = lyricLine.EndMs > lyricLine.StartMs ? lyricLine.EndMs : nextLineStartMs;
            HighlightEndMs = Math.Max(EndMs ?? StartMs, lyricLine.HighlightEndMs ?? nextLineStartMs);

            int charIndex = 0;
            bool hasRealSyllable = false;
            foreach (var word in lyricLine.Words)
            {
                var wordText = word.Word ?? "null";
                var syllable = new RenderLyricsSyllable
                {
                    Text = wordText,
                    StartMs = word.StartMs,
                    StartIndex = charIndex,
                };
                syllable.EndMs = syllable.StartMs + word.DurationMs;
                PrimaryRenderSyllables.Add(syllable);
                charIndex += wordText.Length;

                if (word.DurationMs > 0)
                    hasRealSyllable = true;
            }
            IsPrimaryHasRealSyllableInfo = lyricLine.HasRealWordTiming ?? hasRealSyllable;
            if (lyricLine.HasRealWordTiming == false && !hasRealSyllable && totalLen > 0 && EndMs > StartMs)
            {
                // A line-only projection may have no positive word spans after timing compensation.
                // Give Always mode a sweep over the line's own interval without extending its highlight.
                double msPerCharacter = DurationMs / totalLen;
                foreach (var syllable in PrimaryRenderSyllables)
                {
                    syllable.StartMs = StartMs + syllable.StartIndex * msPerCharacter;
                    syllable.EndMs = StartMs + (syllable.StartIndex + syllable.Length) * msPerCharacter;
                }
            }
        }

        public void ApplyDisplayOptions(bool showTranslation, bool showPronunciation)
        {
            TranslationLayer.SetVisible(showTranslation && !string.IsNullOrWhiteSpace(TranslationText));
            PronunciationLayer.SetVisible(showPronunciation && !string.IsNullOrWhiteSpace(PronunciationText));
        }

        public void UpdateSecondaryTransitions(TimeSpan elapsedTime)
        {
            TranslationLayer.Reveal.Update(elapsedTime);
            PronunciationLayer.Reveal.Update(elapsedTime);
        }

        public void DisposeTextLayout()
        {
            DisposeGlyphClusterMasks();
            PrimaryCanvasGeometry?.Dispose();
            PrimaryCanvasGeometry = null;
            var primary = PrimaryTextLayout;
            PrimaryTextLayout = null;
            PrimaryTextRegions = null;
            RenderCharsReady = false;
            _cachedPrimaryLineHeight = 0;

            try { primary?.Dispose(); }
            finally
            {
                try { TranslationLayer.DisposeLayout(); }
                finally { PronunciationLayer.DisposeLayout(); }
            }
        }

        public void RecreateTextLayout(
            ICanvasResourceCreator resourceCreator,
            int originalTextFontSize,
            int translatedTextFontSize,
            string fontFamily,
            double maxWidth,
            double maxHeight,
            CanvasHorizontalAlignment horizontalAlignment,
            CanvasTextFormat? sharedFormat = null,
            int fontWeight = 700)
        {
            DisposeTextLayout();

            using var ownedFormat = sharedFormat is null ? new CanvasTextFormat() : null;
            var format = sharedFormat ?? ownedFormat!;
            if (ownedFormat is not null)
            {
                ownedFormat.FontFamily = fontFamily;
                ownedFormat.FontWeight = new Windows.UI.Text.FontWeight((ushort)fontWeight);
                ownedFormat.VerticalAlignment = CanvasVerticalAlignment.Top;
                ownedFormat.WordWrapping = CanvasWordWrapping.WholeWord;
            }

            try
            {
                format.FontSize = Math.Max(1, originalTextFontSize * 0.6f);
                PronunciationLayer.Measure(resourceCreator, PronunciationText, format, (float)maxWidth, (float)maxHeight, horizontalAlignment);
                format.FontSize = Math.Max(1, translatedTextFontSize);
                TranslationLayer.Measure(resourceCreator, translatedTextFontSize > 0 ? TranslationText : "", format,
                    (float)maxWidth, (float)maxHeight, horizontalAlignment);

                format.FontSize = originalTextFontSize;
                PrimaryTextLayout = new CanvasTextLayout(resourceCreator, PrimaryText, format, (float)maxWidth, (float)maxHeight);
                PrimaryTextLayout.HorizontalAlignment = horizontalAlignment;
                PrimaryTextLayout.Options = CanvasDrawTextOptions.NoPixelSnap;
                PrimaryTextRegions = PrimaryTextLayout.GetCharacterRegions(0, PrimaryText.Length);
            }
            catch
            {
                DisposeTextLayout();
                throw;
            }
        }

        public void DisposeTextGeometry()
        {
            PrimaryCanvasGeometry?.Dispose();
            PrimaryCanvasGeometry = null;
            TranslationLayer.DisposeGeometry();
            PronunciationLayer.DisposeGeometry();
        }

        public void RecreateTextGeometry()
        {
            DisposeTextGeometry();

            if (PrimaryTextLayout != null)
                PrimaryCanvasGeometry = CanvasGeometry.CreateText(PrimaryTextLayout);

            TranslationLayer.CreateGeometry();
            PronunciationLayer.CreateGeometry();
        }

        internal bool RenderCharsReady { get; private set; }

        public void RecreateRenderChars(int strokeWidth, bool preserveFloatTransitions = true)
        {
            DisposeGlyphClusterMasks();

            // Keep timing and the float transition on the original UTF-16 cell across relayout.
            var previousChars = PrimaryRenderChars;
            PrimaryRenderChars = new(PrimaryText.Length);
            foreach (var syllable in PrimaryRenderSyllables)
                syllable.ChildrenRenderLyricsChars.Clear();

            if (PrimaryTextLayout is not { } layout) return;

            var metrics = layout.ClusterMetrics;
            var syllables = PrimaryRenderSyllables;
            int syllableIdx = 0;
            int previousCharIdx = 0;
            int metricIndex = 0;
            int clusterEnd = 0;
            int cellCount = 0;
            var clusterBounds = new Rect();
            double cellAdvance = 0;
            double cellX = 0;
            double cellStep = 0;
            for (int charIndex = 0; charIndex < PrimaryText.Length; charIndex++)
            {
                if (charIndex == clusterEnd)
                {
                    var metric = metricIndex < metrics.Length ? metrics[metricIndex++] : default;
                    cellCount = Math.Max(1, metric.CharacterCount);
                    clusterEnd = charIndex + cellCount;
                    layout.GetCaretPosition(charIndex, false, out CanvasTextLayoutRegion region);
                    clusterBounds = region.LayoutBounds;
                    cellAdvance = metric.Width / cellCount;
                    // Divide a ligature's advance across its timing cells without counting
                    // the same glyph width once for every UTF-16 code unit.
                    bool rightToLeft = (metric.Properties & CanvasClusterProperties.RightToLeft) != 0;
                    double cellWidth = clusterBounds.Width / cellCount;
                    cellStep = rightToLeft ? -cellWidth : cellWidth;
                    cellX = rightToLeft ? clusterBounds.Right - cellWidth : clusterBounds.X;
                }

                while (syllableIdx < syllables.Count && charIndex > syllables[syllableIdx].EndIndex)
                    syllableIdx++;
                if (syllableIdx >= syllables.Count) break;
                var syllable = syllables[syllableIdx];

                var bounds = new Rect(cellX, clusterBounds.Y, Math.Abs(cellStep), clusterBounds.Height);
                cellX += cellStep;
                double avgCharDuration = syllable.DurationMs / syllable.Length;
                double charStartMs = syllable.StartMs + (charIndex - syllable.StartIndex) * avgCharDuration;
                var renderChar = new RenderLyricsChar(bounds)
                {
                    StartMs = charStartMs,
                    EndMs = charStartMs + avgCharDuration,
                    StartIndex = charIndex,
                    Advance = cellAdvance,
                    IsSingleCellCluster = cellCount == 1,
                };

                if (preserveFloatTransitions)
                {
                    while (previousCharIdx < previousChars.Count && previousChars[previousCharIdx].StartIndex < charIndex)
                        previousCharIdx++;
                    if (previousCharIdx < previousChars.Count && previousChars[previousCharIdx].StartIndex == charIndex)
                        renderChar.FloatTransition = previousChars[previousCharIdx].FloatTransition;
                }

                syllable.ChildrenRenderLyricsChars.Add(renderChar);
                PrimaryRenderChars.Add(renderChar);
            }

            RenderCharsReady = true;
            _cachedPrimaryLineHeight = PrimaryRenderChars.Count > 0 ? PrimaryRenderChars[0].LayoutRect.Height + strokeWidth : 0;
        }

        public bool EnsureGlyphClusterMasks(ICanvasResourceCreator resourceCreator)
            => EnsureGlyphClusterMasks(resourceCreator, _cachedStrokeWidth);

        public bool EnsureGlyphClusterMasks(ICanvasResourceCreator resourceCreator, double strokeWidth)
        {
            if (CachedFill is null || !RenderCharsReady || PrimaryTextLayout is not { } layout
                || PrimaryTextRegions is not { } regions || PrimaryRenderChars.Count == 0)
                return false;

            float width = (float)Math.Max(0, strokeWidth);
            if (_glyphMaskStrokeWidth != width)
            {
                DisposeGlyphClusterMasks();
                _primaryGlyphClusters = LyricsGlyphClusterCapture.Capture(resourceCreator,
                    layout, PrimaryRenderChars, regions, CachedPrimaryPosition, width);
                _glyphMaskStrokeWidth = width;
            }

            return _primaryGlyphClusters is { Count: > 0 };
        }

        public void DisposeGlyphClusterMasks()
        {
            var clusters = _primaryGlyphClusters;
            _primaryGlyphClusters = null;
            _glyphMaskStrokeWidth = null;
            RenderLyricsGlyphCluster.DisposeAllMasks(clusters);
        }

        public void DisposeGlyphClusterShadows()
            => RenderLyricsGlyphCluster.DisposeAllShadows(_primaryGlyphClusters);

        public void EnsureCaches(ICanvasResourceCreator resourceCreator, double strokeWidth)
        {
            if (CachedStroke != null && CachedFill != null) return;

            // The playback coordinator measures the whole song but outlines only the draw range.
            if ((int)strokeWidth > 0 && PrimaryCanvasGeometry is null) RecreateTextGeometry();
            CachedPrimaryPosition = PrimaryPosition;

            CachedFill = new CanvasCommandList(resourceCreator);
            using (var ds = CachedFill.CreateDrawingSession())
            {
                if (PrimaryTextLayout != null)
                    ds.DrawTextLayout(PrimaryTextLayout, PrimaryPosition, Microsoft.UI.Colors.White);
            }

            CachedStroke = new CanvasCommandList(resourceCreator);
            if (strokeWidth > 0)
            {
                using var roundStrokeStyle = new CanvasStrokeStyle
                {
                    LineJoin = CanvasLineJoin.Round,
                    StartCap = CanvasCapStyle.Round,
                    EndCap = CanvasCapStyle.Round,
                };
                using var ds = CachedStroke.CreateDrawingSession();
                if (PrimaryCanvasGeometry != null)
                    ds.DrawGeometry(PrimaryCanvasGeometry, PrimaryPosition, Microsoft.UI.Colors.White, (float)strokeWidth, roundStrokeStyle);
            }

            UnplayedFillTint = new TintEffect { Source = CachedFill, Color = Microsoft.UI.Colors.White };
            UnplayedStrokeTint = new TintEffect { Source = CachedStroke, Color = Microsoft.UI.Colors.White };
            UnplayedComposite = new CompositeEffect
            {
                Sources = { UnplayedStrokeTint, UnplayedFillTint },
                Mode = CanvasComposite.SourceOver
            };

            CachedCropEffect ??= new CropEffect { Source = UnplayedComposite, BorderMode = EffectBorderMode.Hard };
            CachedBlurEffect ??= new GaussianBlurEffect { Source = CachedCropEffect, BorderMode = EffectBorderMode.Soft };
            CachedOpacityEffect ??= new OpacityEffect { Source = CachedBlurEffect };

            _cachedStrokeWidth = (float)Math.Max(0, strokeWidth);
            EnsureRampFill(resourceCreator);

            if (PrimaryTextRegions != null && RampFillCommandList != null && BandFillCommandList != null
                && (RenderLyricsRegions == null || RenderLyricsRegions.Length != PrimaryTextRegions.Length))
            {
                DisposeRenderLyricsRegions();
                RenderLyricsRegions = new RenderLyricsRegion[PrimaryTextRegions.Length];
                for (int i = 0; i < PrimaryTextRegions.Length; i++)
                {
                    RenderLyricsRegions[i] = new RenderLyricsRegion(resourceCreator, CachedFill, RampFillCommandList, BandFillCommandList);
                }
            }
        }

        /// <summary>
        /// 布局期录制白→黑渐变 CommandList（覆盖所有字符 region 的并集）。
        /// 渐变值 v = 1 - xl/Width（xl 相对主文本 LayoutBounds 左缘），供
        /// <see cref="Advance.Renderer.LyricsLineRenderer"/> 的 ColorMatrix 切片
        /// 把"已播/淡出/未播"映射到 [0,1] 区间做线性颜色插值。
        /// 填充范围取字符 region 并集而非仅 LayoutBounds，保证 wrap 多行时
        /// 后续行的 crop 采样不会落在 CL 的透明区域（透明输入 alpha=0 会让
        /// ColorMatrix 输出 alpha=0，整片 slice 不可见）。
        /// </summary>
        private void EnsureRampFill(ICanvasResourceCreator resourceCreator)
        {
            RampFillCommandList?.Dispose();
            RampFillCommandList = null;
            BandFillCommandList?.Dispose();
            BandFillCommandList = null;
            if (PrimaryTextLayout == null || PrimaryTextRegions == null || PrimaryTextRegions.Length == 0) return;

            // Preserve the layout's sweep axis while covering glyph overhang outside hit-test regions.
            var bounds = PrimaryTextLayout.LayoutBounds;
            var ink = PrimaryTextLayout.DrawBounds;
            float x0 = (float)(PrimaryPosition.X + bounds.X);
            float w = Math.Max(1f, (float)bounds.Width);

            float minX = (float)bounds.Left, minY = (float)bounds.Top;
            float maxX = (float)bounds.Right, maxY = (float)bounds.Bottom;
            if (!ink.IsEmpty)
            {
                minX = Math.Min(minX, (float)ink.Left);
                minY = Math.Min(minY, (float)ink.Top);
                maxX = Math.Max(maxX, (float)ink.Right);
                maxY = Math.Max(maxY, (float)ink.Bottom);
            }

            float fadeWMax = 0f;
            for (int i = 0; i < PrimaryTextRegions.Length; i++)
            {
                var r = PrimaryTextRegions[i].LayoutBounds;
                minX = Math.Min(minX, (float)r.Left);
                minY = Math.Min(minY, (float)r.Top);
                maxX = Math.Max(maxX, (float)r.Right);
                maxY = Math.Max(maxY, (float)r.Bottom);

                float regionFadeMax = 0.5f * (float)r.Width / Math.Max(1, PrimaryTextRegions[i].CharacterCount);
                fadeWMax = Math.Max(fadeWMax, regionFadeMax);
            }

            if (maxX <= minX || maxY <= minY) return;
            FadeBandWidthMax = Math.Max(1f, fadeWMax);
            float pad = 4f + _cachedStrokeWidth / 2;
            float fillW = maxX - minX + pad * 2;
            float fillH = maxY - minY + pad * 2;
            GlyphPaintBounds = new Rect(minX - pad, minY - pad, fillW, fillH);
            float x = PrimaryPosition.X + (float)GlyphPaintBounds.X;
            float y = PrimaryPosition.Y + (float)GlyphPaintBounds.Y;

            RampFillCommandList = new CanvasCommandList(resourceCreator);
            using (var ds = RampFillCommandList.CreateDrawingSession())
            {
                using var brush = new CanvasLinearGradientBrush(resourceCreator, s_rampStops)
                {
                    // 渐变轴保持与 fade 矩阵一致（文本左缘 x0 起，宽度 w），Y 方向无梯度。
                    StartPoint = new Vector2(x0, y),
                    EndPoint = new Vector2(x0 + w, y)
                };
                ds.FillRectangle(x, y, fillW, fillH, brush);
            }

            // 带宽渐变 CL：白→黑全量程铺满 fadeWMax px → fade 带内恒 ≥1 电平/px，
            // 与直接绘制渐变的 8-bit 输出逐像素一致（消除全行 Ramp 采样的量化断层）。
            // 录制在画布原点，运行时由 Transform2DEffect 平移；填充带 pad 边距，
            // 保证分数 DPI 下采样到 band 边缘时仍在不透明内容内（轴外钳制为黑）。
            BandFillCommandList = new CanvasCommandList(resourceCreator);
            using (var ds = BandFillCommandList.CreateDrawingSession())
            {
                using var brush = new CanvasLinearGradientBrush(resourceCreator, s_rampStops)
                {
                    StartPoint = new Vector2(0, y),
                    EndPoint = new Vector2(FadeBandWidthMax, y)
                };
                ds.FillRectangle(-pad, y, FadeBandWidthMax + pad * 2, fillH, brush);
            }
        }

        public void DisposeCaches()
        {
            DisposeGlyphClusterMasks();
            GlyphPaintBounds = default;
            TranslationLayer.DisposeCache();
            PronunciationLayer.DisposeCache();
            _entryGlowHalo?.Dispose();
            _entryGlowHalo = null;
            _hdrEntryGlowInk?.Dispose();
            _hdrEntryGlowInk = null;
            _entryGlowInk?.Dispose();
            _entryGlowInk = null;
            _entryGlowUsesHdr = false;
            UnplayedComposite?.Dispose();
            UnplayedStrokeTint?.Dispose();
            UnplayedFillTint?.Dispose();
            CachedStroke?.Dispose();
            CachedFill?.Dispose();
            CachedCropEffect?.Dispose();
            CachedBlurEffect?.Dispose();
            _hdrUnplayed?.Dispose();
            _hdrUnplayed = null;
            CachedOpacityEffect?.Dispose();

            UnplayedComposite = null;
            UnplayedStrokeTint = null;
            UnplayedFillTint = null;
            CachedStroke = null;
            CachedFill = null;
            CachedCropEffect = null;
            CachedBlurEffect = null;
            CachedOpacityEffect = null;

            DisposeRenderLyricsRegions();
            RampFillCommandList?.Dispose();
            RampFillCommandList = null;
            BandFillCommandList?.Dispose();
            BandFillCommandList = null;
            DisposePrimaryRenderCharsEffects();
        }

        private void DisposeRenderLyricsRegions()
        {
            if (RenderLyricsRegions != null)
            {
                foreach (var region in RenderLyricsRegions)
                    region?.Dispose();
                RenderLyricsRegions = null;
            }
        }

        private void DisposePrimaryRenderCharsEffects()
        {
            foreach (var ch in PrimaryRenderChars)
                ch?.DisposeEffects();
        }

        public void Update(TimeSpan elapsedTime)
        {
            ScaleTransition.Update(elapsedTime);
            BlurAmountTransition.Update(elapsedTime);

            PlayedPrimaryOpacityTransition.Update(elapsedTime);
            EntryGlowTransition?.Update(elapsedTime);
            UnplayedPrimaryOpacityTransition.Update(elapsedTime);
            SecondaryOpacityTransition.Update(elapsedTime);

            PrimaryXOffsetTransition.Update(elapsedTime);
            SecondaryXOffsetTransition.Update(elapsedTime);
            YOffsetTransition.Update(elapsedTime);
        }
    }
}
