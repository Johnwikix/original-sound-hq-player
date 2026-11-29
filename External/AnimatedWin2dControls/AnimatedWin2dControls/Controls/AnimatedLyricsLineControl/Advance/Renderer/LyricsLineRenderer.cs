using AnimatedWin2dControls.Enums;
using AnimatedWin2dControls.Interop;
using AnimatedWin2dControls.Shaders;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI;
using System;
using System.Numerics;
using Windows.Foundation;
using Windows.UI;
using WinRT;

namespace AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance
{
    public class LyricsLineRenderer
    {
        private PlaybackHdrColor _hdr;
        private float _hdrGlowPeak;
        private double _glowAmount;
        private double _hdrGlowFullStrengthRadius;

        internal void SetPlaybackColor(PlaybackHdrColor hdr, double glowAmount)
        {
            if (_hdr.IsEnabled && !hdr.IsEnabled)
                ClearSharedResources();
            _hdr = hdr;
            IsGlowEnabled = glowAmount > 0;
            _glowAmount = glowAmount;
            _hdrGlowPeak = Math.Min(float.Lerp(hdr.White, hdr.Peak, (float)(glowAmount / 10d)), hdr.Peak);
            _hdrGlowFullStrengthRadius = Math.Min(glowAmount, 1d);
        }

        private PlaybackHdrColor _lastHdr;

        public bool IsPlaying { get; set; }
        public WordByWordEffectMode WordByWordEffectMode { get; set; }
        public double CurrentProgressMs { get; set; }
        public RenderLyricsLine? Line { get; set; }

        public Color PlayedFillColor { get; set; } = Colors.White;
        public Color UnplayedFillColor { get; set; } = Colors.Black;

        public bool IsGlowEnabled { get; set; }
        public bool IsScaleEnabled { get; set; }
        public bool IsFloatEnabled { get; set; }

        /// <summary>Paint the outline from the same shaped glyph cluster as the animated ink.</summary>
        public bool IsStrokeEnabled { get; set; }

        public bool UsesGlyphEffects => IsPlaying && Line?.UsesWordAnimation(WordByWordEffectMode) == true
            && (IsFloatEnabled || IsGlowEnabled || IsScaleEnabled);

        /// <summary>Prepare the current line's independent ink masks when glyph effects are active.</summary>
        public bool PrepareGlyphEffects(ICanvasResourceCreator resourceCreator)
            => UsesGlyphEffects && Line!.RenderLyricsRegions is not null && Line.EnsureGlyphClusterMasks(resourceCreator);

        /// <summary>Draw a shadow using each glyph cluster's fill mask and animation transform.</summary>
        public void DrawGlyphShadows(CanvasDrawContext ds, Color color, float radius)
        {
            if (Line is not { } line) return;
            var origin = line.CachedPrimaryPosition;
            var clusters = line.PrimaryGlyphClusters;
            for (int i = 0; i < clusters.Count; i++)
            {
                var cluster = clusters[i];
                var source = cluster.GetSourceInk(origin).ExtendForGaussianBlur(radius);
                cluster.DrawAnimated(ds, cluster.GetShadow(color, radius), source, origin);
            }
        }

        public void Draw(ICanvasResourceCreator resourceCreator, CanvasDrawingSession ds)
        {
            using var scope = CanvasDrawingSessionScope.Borrow(ds);
            Draw(resourceCreator, scope.Context);
        }

        /// <summary>Draws cached lyric resources in the current native session.</summary>
        public void Draw(ICanvasResourceCreator resourceCreator, CanvasDrawContext ds)
        {
            DrawSecondaryText(resourceCreator, ds);
            DrawPrimaryText(resourceCreator, ds);
        }

        public void ClearSharedResources()
        {
            _lastFillLine = null;
        }

        private static readonly float CropHorizonPadding = 10f;
        /// <summary>属性更新脏检查阈值：进度变化不足 0.5px 时跳过，肉眼不可见。</summary>
        private const float DirtyEpsilonPx = 0.5f;

        // ── 行级填充矩阵（脏检查缓存）────────────────────────────────────
        private RenderLyricsLine? _lastFillLine;
        private Color _lastPlayedColor;
        private Color _lastUnplayedColor;
        private float _lastPlayedAlpha = float.NegativeInfinity;
        private float _lastUnplayedAlpha = float.NegativeInfinity;
        private Matrix5x4 _playedMatrix;
        private Matrix5x4 _unplayedMatrix;
        // straight（非预乘）端点（fade 线性插值用）。
        // ColorMatrixEffect 默认 AlphaMode=Premultiplied：矩阵在 straight 空间应用，
        // 输出再 premultiply，因此端点必须用 straight 分量（R/255 不带 ×alpha），
        // 否则 unplayed/fade 部分会被平方变暗。
        private float _playedR, _playedG, _playedB, _playedA;
        private float _unplayedR, _unplayedG, _unplayedB, _unplayedA;

        private void DrawSecondaryText(ICanvasResourceCreator creator, CanvasDrawContext ds)
        {
            if (Line == null) return;
            // The host already translates the cached primary origin to its live position.
            // Auxiliary caches use local coordinates and compensate for that translation.
            var offset = new Vector2(0, (float)Line.LayoutOffsetY);
            var color = Line.UnplayedFillTint?.Color ?? UnplayedFillColor;
            Line.PronunciationLayer.Draw(creator, ds, Line.PronunciationLayer.Position - offset,
                Line.SecondaryOpacityTransition.Value, Line.BlurAmountTransition.Value, 0, color, _hdr);
            Line.TranslationLayer.Draw(creator, ds, Line.TranslationLayer.Position - offset,
                Line.SecondaryOpacityTransition.Value, Line.BlurAmountTransition.Value, 0, color, _hdr);
        }

        private void DrawPrimaryText(ICanvasResourceCreator creator, CanvasDrawContext ds)
        {
            if (Line?.PrimaryTextLayout == null || Line.PrimaryTextRegions == null) return;
            if (Line.UnplayedComposite == null) return;

            var bounds = Line.PrimaryTextLayout.LayoutBounds;
            var srcRect = new Rect(
                bounds.X + Line.CachedPrimaryPosition.X - CropHorizonPadding,
                bounds.Y + Line.CachedPrimaryPosition.Y - CropHorizonPadding,
                bounds.Width + CropHorizonPadding * 2, bounds.Height + CropHorizonPadding * 2);
            var paintBounds = Line.GlyphPaintBounds;
            if (paintBounds.Width > 0 && paintBounds.Height > 0)
                srcRect.Union(paintBounds.AddX(Line.CachedPrimaryPosition.X).AddY(Line.CachedPrimaryPosition.Y));

            float entryGlowStrength = IsGlowEnabled && Line.EntryGlowTransition is { Value: > 0 } glow
                && !Line.UsesWordAnimation(WordByWordEffectMode) ? (float)glow.Value : 0;

            if (!IsPlaying)
            {
                var opacity = Math.Max(Line.PlayedPrimaryOpacityTransition.Value,
                    Line.UnplayedPrimaryOpacityTransition.Value);
                if (double.IsNaN(opacity) || opacity <= 0) return;

                var blur = Line.BlurAmountTransition.Value;
                if (Line.CachedCropEffect is { } crop && Line.CachedBlurEffect is { } blurFx && Line.CachedOpacityEffect is { } opacityFx)
                {
                    crop.SourceRectangle = srcRect;
                    blurFx.BlurAmount = (float)blur;
                    opacityFx.Opacity = (float)opacity;
                    var output = srcRect.ExtendForGaussianBlur(blur);
                    ICanvasImage ink = _hdr.IsEnabled ? Line.GetHdrUnplayed(opacityFx, _hdr.White) : opacityFx;
                    if (entryGlowStrength > 0)
                        ink = DrawEntryGlowHalo(ds, ink, output, entryGlowStrength);
                    ds.DrawImage(ink, output, output);
                }
                return;
            }

            var playedOpacity = Line.PlayedPrimaryOpacityTransition.Value;
            var unplayedOpacity = Line.UnplayedPrimaryOpacityTransition.Value;
            if (double.IsNaN(playedOpacity) || double.IsNaN(unplayedOpacity)) return;
            if (playedOpacity <= 0 && unplayedOpacity <= 0) return;

            if (entryGlowStrength > 0)
            {
                var color = BuildSolidMatrix(_hdr.GetRgb(PlayedFillColor), (float)playedOpacity);
                var ink = Line.GetEntryGlowFill(color);
                ds.DrawImage(DrawEntryGlowHalo(ds, ink, srcRect, entryGlowStrength));
                return;
            }

            if (PrepareGlyphEffects(creator))
                DrawPrimaryGlyphClusters(ds);
            else
                DrawPrimaryRegions(ds, Line.UsesWordAnimation(WordByWordEffectMode));
        }

        private ICanvasImage DrawEntryGlowHalo(CanvasDrawContext ds, ICanvasImage source, Rect bounds, float strength)
        {
            float radius = (float)(_glowAmount * strength);
            var (ink, halo) = Line!.PrepareEntryGlow(source, radius, _hdr, _hdrGlowPeak, strength);
            var haloBounds = bounds.ExtendForGaussianBlur(radius);
            ds.DrawImage(halo, haloBounds, haloBounds, strength);
            return ink;
        }

        private void DrawPrimaryRegions(CanvasDrawContext ds, bool useWordAnimation)
        {
            if (Line?.PrimaryTextRegions == null || Line.RenderLyricsRegions == null) return;

            var regions = Line.PrimaryTextRegions;
            var renderRegions = Line.RenderLyricsRegions;
            int regionCount = regions.Length;
            // 矩阵脏检查每 line 一次：同一 line 的所有 region 必须看到相同的
            // lineFillChanged（若在循环内逐 region 调用，只有第一个 region 能
            // 消费到 true，后续 region 的 ColorMatrix 停留在首次赋值的旧值，
            // 表现为 wrap 多行时第二行及之后扫光无效果）。
            bool lineFillChanged = UpdateLineFillMatrices();

            for (int i = 0; i < regionCount; i++)
            {
                var subLineRegion = regions[i];
                var renderRegion = renderRegions[i];
                if (renderRegion == null) continue;

                var subRect = subLineRegion.LayoutBounds;
                if (subRect.Width <= 0) continue;

                var origin = Line.CachedPrimaryPosition;
                var subLineRect = subRect.AddX(origin.X).AddY(origin.Y);
                var (progress, fade) = useWordAnimation ? ComputeRegionSweep(subLineRegion, false) : (1f, 0f);
                UpdateRegionFill(renderRegion, subLineRect, progress, fade, lineFillChanged);
                ds.DrawImage(renderRegion.FinalFillEffect);
            }
        }

        private void DrawPrimaryGlyphClusters(CanvasDrawContext ds)
        {
            var line = Line!;
            var regions = line.PrimaryTextRegions!;
            var renderRegions = line.RenderLyricsRegions!;
            var origin = line.CachedPrimaryPosition;
            var paintBounds = line.GlyphPaintBounds.AddX(origin.X).AddY(origin.Y);
            bool lineFillChanged = UpdateLineFillMatrices();
            bool drawHdrHalo = _hdr.IsEnabled && IsGlowEnabled;
            Vector4? strokeColor = IsStrokeEnabled
                ? _hdr.GetColor(line.UnplayedStrokeTint?.Color ?? UnplayedFillColor)
                : null;
            var clusters = line.PrimaryGlyphClusters;
            int regionIndex = -1;
            for (int i = 0; i < clusters.Count; i++)
            {
                var cluster = clusters[i];
                var region = renderRegions[cluster.RegionIndex];
                if (regionIndex != cluster.RegionIndex)
                {
                    // Clusters are in source order, making each region's timing run contiguous.
                    regionIndex = cluster.RegionIndex;
                    var textRegion = regions[regionIndex];
                    var logicalBounds = textRegion.LayoutBounds.AddX(origin.X).AddY(origin.Y);
                    var (progress, fade) = ComputeRegionSweep(textRegion, true);
                    UpdateRegionFill(region, logicalBounds, progress, fade, lineFillChanged, paintBounds, cluster.IsRightToLeft);
                }

                if (drawHdrHalo)
                {
                    var source = cluster.GetColoredInk(region, _hdr.IsEnabled);
                    DrawGlyphGlow(ds, line, region, cluster, source, cluster.GetSourceInk(origin), origin);
                }
                else
                {
                    DrawGlyph(ds, line, region, cluster, origin, strokeColor);
                }
            }

            if (!drawHdrHalo) return;

            // Finish all HDR halos before the solid ink, including at run boundaries.
            for (int i = 0; i < clusters.Count; i++)
            {
                var cluster = clusters[i];
                DrawGlyph(ds, line, renderRegions[cluster.RegionIndex], cluster, origin, strokeColor);
            }
        }

        /// <summary>
        /// 更新 region 的三切片（已播 / 淡出带 / 未播）裁剪矩形与颜色矩阵。
        /// 仅做属性写入，零资源创建；变化不足 DirtyEpsilonPx 时整体跳过。
        /// </summary>
        /// <param name="lineFillChanged">由调用方每 line 计算一次的矩阵脏标记（见 <see cref="UpdateLineFillMatrices"/>）。</param>
        private void UpdateRegionFill(RenderLyricsRegion region, Rect rect, float p, float fade, bool lineFillChanged,
            Rect? glyphPaintBounds = null, bool rightToLeft = false)
        {
            float rX = (float)rect.X, rY = (float)rect.Y;
            float rW = (float)rect.Width, rH = (float)rect.Height;

            bool useGlyphMasks = glyphPaintBounds.HasValue;
            if (!useGlyphMasks && rH <= 0) return;
            bool hasPlayed = p > 0;
            bool complete = p >= 1;
            if (useGlyphMasks && (!hasPlayed || complete)) fade = 0;

            float playedW = Math.Max(0f, p * rW);
            float unplayedX = p + fade;
            float unplayedW = Math.Max(0f, (1f - unplayedX) * rW);
            float fadeW = Math.Max(0f, fade * rW);

            bool regionDirty =
                Math.Abs(playedW - region.LastPlayedWidthPx) > DirtyEpsilonPx
                || Math.Abs(fadeW - region.LastFadeWidthPx) > DirtyEpsilonPx
                || useGlyphMasks != region.FillUsesGlyphMasks
                || (useGlyphMasks && (hasPlayed != region.GlyphFillHasPlayed || complete != region.GlyphFillComplete));

            // 注意 !FillMatricesApplied：布局重建可能用同一 line 对象重建 region，
            // 此时 lineFillChanged 不会命中，但新 region 的 ColorMatrix 初始为透明矩阵，
            // 必须强制赋值一次，否则切片永久显示透明（或恒等矩阵透传 Ramp 渐变）。
            if (!lineFillChanged && !regionDirty && region.FillMatricesApplied) return;

            // 几何（裁剪矩形 + fade 平移）与矩阵同门：新 region 的 Transform2DEffect
            // 初始为恒等矩阵，若沿用旧几何会按 [0, fadeWMax] 处采样（band 之外透明）。
            bool needGeometry = regionDirty || !region.FillMatricesApplied;
            if (needGeometry)
            {
                region.LastPlayedWidthPx = playedW;
                region.LastFadeWidthPx = fadeW;
                region.FillUsesGlyphMasks = useGlyphMasks;

                if (glyphPaintBounds is { } paint)
                {
                    double sweepX = rightToLeft ? rect.Right - playedW : rect.X + playedW;
                    UpdateGlyphRegionGeometry(region, paint, sweepX, fadeW, hasPlayed, complete, rightToLeft);
                }
                else
                {
                    region.FillCropPlayed.SourceRectangle = new Rect(rX, rY, playedW, rH);
                    region.FillCropUnplayed.SourceRectangle = new Rect(rX + unplayedX * rW, rY, unplayedW, rH);
                    region.FillCropFade.SourceRectangle = new Rect(rX + p * rW, rY, fadeW, rH);
                    region.FillTransformFade.TransformMatrix = Matrix3x2.CreateTranslation(rX + p * rW, 0);
                }
            }

            if (lineFillChanged || !region.FillMatricesApplied)
            {
                region.FillMatricesApplied = true;
                region.FillColorPlayed.ColorMatrix = _playedMatrix;
                region.FillColorUnplayed.ColorMatrix = _unplayedMatrix;
            }

            if (lineFillChanged || needGeometry)
            {
                region.SetHdr(_hdr,
                    new Vector4(_playedR, _playedG, _playedB, _playedA),
                    new Vector4(_unplayedR, _unplayedG, _unplayedB, _unplayedA),
                    Line!.FadeBandWidthMax / Math.Max(fadeW, DirtyEpsilonPx));
                if (!_hdr.IsEnabled && fadeW >= DirtyEpsilonPx)
                    region.FillColorFade.ColorMatrix = BuildFadeMatrix(fadeW);
            }
        }

        private static void UpdateGlyphRegionGeometry(RenderLyricsRegion region, Rect paint, double sweepX,
            float fadeWidth, bool hasPlayed, bool complete, bool rightToLeft)
        {
            region.GlyphFillHasPlayed = hasPlayed;
            region.GlyphFillComplete = complete;
            region.GlyphFillSweepX = sweepX;

            // The sweep follows logical advances. End colors extend to the full ink of
            // each masked cluster, including marks and overhang outside its layout row.
            var empty = new Rect(paint.X, paint.Y, 0, paint.Height);
            if (!hasPlayed || complete)
            {
                region.FillCropPlayed.SourceRectangle = complete ? paint : empty;
                region.FillCropUnplayed.SourceRectangle = complete ? empty : paint;
                region.FillCropFade.SourceRectangle = empty;
                return;
            }

            double edge = Math.Clamp(sweepX, paint.X, paint.Right);
            if (rightToLeft)
            {
                double fadeLeft = Math.Max(paint.X, edge - fadeWidth);
                region.FillCropPlayed.SourceRectangle = new Rect(edge, paint.Y, paint.Right - edge, paint.Height);
                region.FillCropUnplayed.SourceRectangle = new Rect(paint.X, paint.Y, fadeLeft - paint.X, paint.Height);
                region.FillCropFade.SourceRectangle = new Rect(fadeLeft, paint.Y, edge - fadeLeft, paint.Height);
                region.FillTransformFade.TransformMatrix = new Matrix3x2(-1f, 0f, 0f, 1f, (float)edge, 0f);
            }
            else
            {
                double fadeRight = Math.Min(paint.Right, edge + fadeWidth);
                region.FillCropPlayed.SourceRectangle = new Rect(paint.X, paint.Y, edge - paint.X, paint.Height);
                region.FillCropUnplayed.SourceRectangle = new Rect(fadeRight, paint.Y, paint.Right - fadeRight, paint.Height);
                region.FillCropFade.SourceRectangle = new Rect(edge, paint.Y, fadeRight - edge, paint.Height);
                region.FillTransformFade.TransformMatrix = Matrix3x2.CreateTranslation((float)edge, 0f);
            }
        }

        /// <summary>
        /// 行级填充矩阵脏检查：仅当颜色/不透明度（含过渡动画）/行对象变化时重建。
        /// </summary>
        private bool UpdateLineFillMatrices()
        {
            if (Line == null) return false;

            float playedAlpha = (float)Line.PlayedPrimaryOpacityTransition.Value;
            float unplayedAlpha = (float)Line.UnplayedPrimaryOpacityTransition.Value;

            bool changed = !ReferenceEquals(Line, _lastFillLine)
                || playedAlpha != _lastPlayedAlpha
                || unplayedAlpha != _lastUnplayedAlpha
                || _hdr != _lastHdr
                || PlayedFillColor != _lastPlayedColor
                || UnplayedFillColor != _lastUnplayedColor;
            if (!changed) return false;

            _lastFillLine = Line;
            _lastPlayedAlpha = playedAlpha;
            _lastUnplayedAlpha = unplayedAlpha;
            _lastPlayedColor = PlayedFillColor;
            _lastUnplayedColor = UnplayedFillColor;

            _lastHdr = _hdr;
            Vector3 playedRgb = _hdr.GetRgb(PlayedFillColor);
            Vector3 unplayedRgb = _hdr.GetRgb(UnplayedFillColor);
            _playedMatrix = BuildSolidMatrix(playedRgb, playedAlpha);
            _unplayedMatrix = BuildSolidMatrix(unplayedRgb, unplayedAlpha);

            (_playedR, _playedG, _playedB) = (playedRgb.X, playedRgb.Y, playedRgb.Z);
            _playedA = playedAlpha;
            (_unplayedR, _unplayedG, _unplayedB) = (unplayedRgb.X, unplayedRgb.Y, unplayedRgb.Z);
            _unplayedA = unplayedAlpha;

            return true;
        }

        /// <summary>
        /// 纯色切片矩阵：输出 straight 色 (R/255, G/255, B/255, alpha)。
        /// ColorMatrixEffect 默认 AlphaMode=Premultiplied 会先 un-premultiply 再应用
        /// 矩阵，输出后再 premultiply，故此处直接给 straight 分量即可与原始
        /// 渐变（straight stops → premultiply）逐像素一致。
        /// </summary>
        private static Matrix5x4 BuildSolidMatrix(Vector3 color, float alpha)
        {
            return new Matrix5x4
            {
                M44 = alpha,
                M51 = color.X,
                M52 = color.Y,
                M53 = color.Z,
            };
        }

        /// <summary>
        /// 淡出带切片矩阵：把 BandFill 局部渐变采样值 v = 1 - x_local/fadeWMax
        /// （x_local 相对 band 左缘，<see cref="RenderLyricsLine.BandFillCommandList"/>）
        /// 线性映射到 t∈[0,1]，在带内做 played→unplayed 的 straight 线性插值。
        /// 因 BandFill 全量程只铺 fadeWMax 像素（≥1 电平/px），带内输出与直接
        /// 渐变逐像素一致，不再出现全行 Ramp 采样放大 8-bit 量化造成的色阶断层。
        /// </summary>
        private Matrix5x4 BuildFadeMatrix(float fadePx)
        {
            if (Line == null) return _playedMatrix;
            float fadeWMax = Line.FadeBandWidthMax;
            if (fadePx <= 0 || fadeWMax <= 0) return _playedMatrix;

            float a = fadeWMax / fadePx;
            float b = -fadeWMax / fadePx;

            float kR = b * (_unplayedR - _playedR), cR = _playedR + a * (_unplayedR - _playedR);
            float kG = b * (_unplayedG - _playedG), cG = _playedG + a * (_unplayedG - _playedG);
            float kB = b * (_unplayedB - _playedB), cB = _playedB + a * (_unplayedB - _playedB);
            float kA = b * (_unplayedA - _playedA), cA = _playedA + a * (_unplayedA - _playedA);

            return new Matrix5x4
            {
                M11 = kR, M51 = cR,
                M12 = kG, M52 = cG,
                M13 = kB, M53 = cB,
                M14 = kA, M44 = cA,
            };
        }

        private (float Progress, float Fade) ComputeRegionSweep(CanvasTextLayoutRegion region, bool useGlyphMasks)
        {
            var characters = Line!.PrimaryRenderChars;
            int start = region.CharacterIndex;
            int end = Math.Min(characters.Count, start + region.CharacterCount);
            if (start >= end) return default;

            double firstProgress = characters[start].GetPlayProgress(CurrentProgressMs);
            if (!double.IsFinite(firstProgress)) return default;

            bool complete = true;
            double playedWidth = 0;
            for (int i = start; i < end; i++)
            {
                var character = characters[i];
                double progress = i == start ? firstProgress : character.GetPlayProgress(CurrentProgressMs);
                if (double.IsFinite(progress))
                    playedWidth += character.Advance * progress;
                if (progress >= 1) continue;
                complete = false;
                break;
            }

            double width = region.LayoutBounds.Width;
            float sweep = width > 0 ? (float)Math.Clamp(playedWidth / width, 0, 1) : (float)firstProgress;
            if (useGlyphMasks && complete) sweep = 1;
            return (sweep, 0.5f * (float)firstProgress / region.CharacterCount);
        }

        private void DrawGlyphGlow(CanvasDrawContext ds, RenderLyricsLine line, RenderLyricsRegion region,
            RenderLyricsGlyphCluster cluster, ICanvasImage source, Rect ink, Vector2 origin)
        {
            var character = cluster.Character;
            double radius = character.GlowTransition.Value;
            if (radius <= 0 || character.ProgressPlayed <= 0 || !region.GlyphFillHasPlayed) return;

            var litInk = ink;
            if (!region.GlyphFillComplete && cluster.LayoutBounds.Width > 0)
            {
                double edge = Math.Clamp(region.GlyphFillSweepX, ink.X, ink.Right);
                litInk = cluster.IsRightToLeft ? new Rect(edge, ink.Y, ink.Right - edge, ink.Height)
                    : new Rect(ink.X, ink.Y, edge - ink.X, ink.Height);
                if (litInk.Width <= 0) return;
            }

            character.SetEffectPrecision(_hdr.IsEnabled);
            var blur = character.GetGlow(source);
            character.Crop.SourceRectangle = litInk;
            blur.BlurAmount = (float)radius;

            // Reduce the light contribution as the outgoing blur approaches zero radius.
            float opacity = line.IsWordEffectsRetiring
                ? (character.GlowExitStartAmount > 0 ? (float)Math.Clamp(radius / character.GlowExitStartAmount, 0, 1) : 0)
                : 1;
            ICanvasImage glow = blur;
            IObjectReference? shaderReference = null;
            if (_hdr.IsEnabled && _hdrGlowPeak > _hdr.White)
            {
                var halo = character.GetHdrHalo(out shaderReference);
                // Reuse the SDR animation and alpha mask. Only the visible glow's RGB gets extra headroom.
                halo.ConstantBuffer = new PlaybackTextGlowCoreEffect(_hdr.White, _hdrGlowPeak, GetHdrGlowStrength(character));
                glow = halo;
            }

            var sourceBounds = litInk.ExtendForGaussianBlur(radius);
            cluster.DrawAnimated(ds, glow, sourceBounds, origin, opacity, shaderReference);
        }

        private float GetHdrGlowStrength(RenderLyricsChar character)
        {
            double radius = character.GlowTransition.Value;
            // Subpixel glow settings reach full strength at their configured radius.
            float strength = (float)Math.Clamp(radius / _hdrGlowFullStrengthRadius, 0d, 1d);
            if (!Line!.IsWordEffectsRetiring)
                return strength;
            double start = character.GlowExitStartAmount;
            return start > 0 ? strength * (float)Math.Clamp(radius / start, 0d, 1d) : 0;
        }

        private void DrawGlyph(CanvasDrawContext ds, RenderLyricsLine line, RenderLyricsRegion region,
            RenderLyricsGlyphCluster cluster, Vector2 origin, Vector4? strokeColor)
        {
            var character = cluster.Character;
            var ink = cluster.GetSourceInk(origin);
            ICanvasImage source = cluster.GetColoredInk(region, _hdr.IsEnabled);
            if (strokeColor is { } color && cluster.StrokeMask is not null)
                cluster.DrawAnimated(ds, cluster.GetStroke(color), ink, origin);

            if (!_hdr.IsEnabled && IsGlowEnabled)
                DrawGlyphGlow(ds, line, region, cluster, source, ink, origin);

            double blur = line.BlurAmountTransition.Value;
            if (line.IsWordEffectsRetiring && blur > 0)
            {
                // Retiring ink defocuses at paper white, independently of the fading halo.
                var sourceBounds = ink.ExtendForGaussianBlur(blur);
                cluster.DrawAnimated(ds, cluster.GetDefocus(source, (float)blur), sourceBounds, origin);
                return;
            }

            IObjectReference? shaderReference = null;
            if (_hdr.IsEnabled && IsGlowEnabled && _hdrGlowPeak > _hdr.White
                && character.GlowTransition.Value > 0 && character.ProgressPlayed > 0)
            {
                var litInk = character.GetHdrGlow(out shaderReference);
                if (!ReferenceEquals(litInk.Sources[0], source))
                    litInk.Sources[0] = source;
                float strength = GetHdrGlowStrength(character) * (float)character.ProgressPlayed;
                litInk.ConstantBuffer = new PlaybackTextGlowCoreEffect(_hdr.White, _hdrGlowPeak, strength);
                source = litInk;
            }

            cluster.DrawAnimated(ds, source, ink, origin, cachedReference: shaderReference);
        }
    }
}
