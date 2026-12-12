using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Windows.Foundation;

namespace AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance
{
    public class LyricsLayoutManager
    {
        private static double GetHorizontalPadding(double lyricsWidth)
            => Math.Clamp((lyricsWidth - 1) / 2, 0, 20);

        public static void MeasureAndArrange(
            ICanvasResourceCreator resourceCreator,
            IList<RenderLyricsLine>? lines,
            int originalFontSize,
            int translatedFontSize,
            string fontFamily,
            CanvasHorizontalAlignment horizontalAlignment,
            double lyricsWidth,
            double lyricsHeight,
            int strokeWidth,
            int fontWeight = 700,
            bool showTranslation = true,
            bool showPronunciation = true,
            bool preserveFloatTransitions = true,
            bool deferRenderChars = false)
        {
            if (lines == null || resourceCreator == null) return;

            var layout = new TextLayout(originalFontSize, translatedFontSize, fontFamily, horizontalAlignment,
                lyricsWidth, lyricsHeight, fontWeight, showTranslation, showPronunciation);
            layout.Measure(resourceCreator, lines);
            if (strokeWidth > 0 || !deferRenderChars)
            {
                foreach (var line in lines)
                {
                    if (line is null) continue;
                    if (strokeWidth > 0) line.RecreateTextGeometry();
                    if (!deferRenderChars) line.RecreateRenderChars(strokeWidth, preserveFloatTransitions);
                }
            }
            ArrangeCurrentHeights(lines, originalFontSize, horizontalAlignment, lyricsWidth);
        }

        // A batch shares one format. Only a fully measured snapshot may be arranged or hit-tested.
        internal readonly record struct TextLayout(int FontSize, int TranslationSize, string Family,
            CanvasHorizontalAlignment Alignment, double Width, double Height, int Weight,
            bool ShowTranslation, bool ShowPronunciation)
        {
            internal int Measure(ICanvasResourceCreator creator, IList<RenderLyricsLine> lines,
                int start = 0, double budgetMs = 0)
            {
                long begin = budgetMs > 0 ? Stopwatch.GetTimestamp() : 0;
                double layoutWidth = Math.Max(0, Width - GetHorizontalPadding(Width) * 2);
                using var format = new CanvasTextFormat
                {
                    FontFamily = Family,
                    FontWeight = new Windows.UI.Text.FontWeight((ushort)Weight),
                    VerticalAlignment = CanvasVerticalAlignment.Top,
                    WordWrapping = CanvasWordWrapping.WholeWord
                };
                for (int i = start; i < lines.Count; i++)
                {
                    var line = lines[i];
                    if (line is null) continue;
                    line.ApplyDisplayOptions(ShowTranslation, ShowPronunciation);
                    line.RecreateTextLayout(creator, FontSize, TranslationSize, Family, layoutWidth, Height,
                        Alignment, format);
                    line.DisposeCaches();
                    if (budgetMs > 0 && Stopwatch.GetElapsedTime(begin).TotalMilliseconds >= budgetMs)
                        return i + 1;
                }
                return lines.Count;
            }
        }

        public static void ArrangeCurrentHeights(
            IList<RenderLyricsLine>? lines,
            int originalFontSize,
            CanvasHorizontalAlignment horizontalAlignment,
            double lyricsWidth)
        {
            if (lines == null) return;
            ArrangeCurrentHeights(lines, originalFontSize, horizontalAlignment, lyricsWidth,
                GetHorizontalPadding(lyricsWidth));
        }

        private static void ArrangeCurrentHeights(
            IList<RenderLyricsLine> lines,
            int originalFontSize,
            CanvasHorizontalAlignment horizontalAlignment,
            double lyricsWidth,
            double horizontalPadding)
        {
            double layoutWidth = Math.Max(0, lyricsWidth - horizontalPadding * 2);
            double currentX = horizontalPadding;
            double currentY = 0;

            // 每帧重排使用索引，避免 IList 枚举器装箱。调用方的 renderGate 持有列表所有权。
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line == null) continue;
                double actualWidth = 0;
                line.TopLeftPosition = new Vector2((float)currentX, (float)currentY);

                line.PronunciationLayer.Position = new Vector2((float)currentX, (float)currentY);
                currentY += line.PronunciationLayer.SlotHeight(line.LayerSpacing);
                if (line.PronunciationLayer.Height > 0)
                    actualWidth = Math.Max(actualWidth, line.PronunciationLayer.Layout!.LayoutBounds.Width);

                if (line.PrimaryTextLayout != null)
                {
                    line.PrimaryPosition = new Vector2((float)currentX, (float)currentY);
                    currentY += line.PrimaryTextLayout.LayoutBounds.Height;
                    actualWidth = Math.Max(actualWidth, line.PrimaryTextLayout.LayoutBounds.Width);
                }

                line.TranslationLayer.Position = new Vector2((float)currentX,
                    (float)(currentY + line.LayerSpacing * line.TranslationLayer.Reveal.Value));
                currentY += line.TranslationLayer.SlotHeight(line.LayerSpacing);
                if (line.TranslationLayer.Height > 0)
                    actualWidth = Math.Max(actualWidth, line.TranslationLayer.Layout!.LayoutBounds.Width);

                line.BottomRightPosition = new Vector2((float)currentX + (float)actualWidth, (float)currentY);
                line.TopLeftPosition = horizontalAlignment switch
                {
                    CanvasHorizontalAlignment.Left => line.TopLeftPosition,
                    CanvasHorizontalAlignment.Center => line.TopLeftPosition.AddX((float)((layoutWidth - actualWidth) / 2)),
                    CanvasHorizontalAlignment.Right => line.TopLeftPosition.AddX((float)(layoutWidth - actualWidth)),
                    _ => line.TopLeftPosition
                };
                line.BottomRightPosition = horizontalAlignment switch
                {
                    CanvasHorizontalAlignment.Left => line.BottomRightPosition,
                    CanvasHorizontalAlignment.Center => line.BottomRightPosition.AddX((float)((layoutWidth - actualWidth) / 2)),
                    CanvasHorizontalAlignment.Right => line.BottomRightPosition.AddX((float)(layoutWidth - actualWidth)),
                    _ => line.BottomRightPosition
                };

                double centerY = (line.TopLeftPosition.Y + line.BottomRightPosition.Y) / 2;
                line.CenterPosition = horizontalAlignment switch
                {
                    CanvasHorizontalAlignment.Left => new Vector2(0, (float)centerY),
                    CanvasHorizontalAlignment.Center => new Vector2((float)(lyricsWidth / 2), (float)centerY),
                    CanvasHorizontalAlignment.Right => new Vector2((float)lyricsWidth, (float)centerY),
                    _ => new Vector2(0, (float)centerY),
                };
                currentY += originalFontSize * 0.75;
            }
        }

        public static double? CalculateTargetScrollOffset(IList<RenderLyricsLine>? lines, int playingLineIndex)
        {
            if (lines == null || lines.Count == 0) return null;
            if (playingLineIndex < 0 || playingLineIndex >= lines.Count) return null;
            var currentLine = lines[playingLineIndex];
            if (currentLine?.PrimaryTextLayout == null) return null;
            return -currentLine.CenterPosition.Y;
        }

        public static (int Start, int End) CalculateVisibleRange(
            IList<RenderLyricsLine>? lines,
            double currentScrollOffset,
            double lyricsY,
            double lyricsHeight,
            double canvasHeight,
            double playingLineTopOffsetFactor,
            bool independentScroll = false,
            double mouseScrollOffset = 0)
        {
            if (lines == null || lines.Count == 0) return (-1, -1);

            if (independentScroll)
            {
                int first = -1, last = -1;
                // Staggered rows need not remain sorted during seeks/retargets.
                for (int i = 0; i < lines.Count; i++)
                {
                    var line = lines[i];
                    double y = lyricsY + lyricsHeight * playingLineTopOffsetFactor
                        + line.ScrollMotion.Value + mouseScrollOffset;
                    double scale = line.ScaleTransition.Value;
                    double top = line.CenterPosition.Y + (line.TopLeftPosition.Y - line.CenterPosition.Y) * scale + y;
                    double bottom = line.CenterPosition.Y + (line.BottomRightPosition.Y - line.CenterPosition.Y) * scale + y;
                    if (bottom < 0 || top > canvasHeight) continue;
                    if (first < 0) first = i;
                    last = i;
                }
                return (first, last);
            }

            double offset = currentScrollOffset + lyricsY + lyricsHeight * playingLineTopOffsetFactor;

            int start = FindFirstVisibleLine(lines, offset);
            int end = FindLastVisibleLine(lines, offset, canvasHeight);

            if (start != -1 && end == -1)
                end = lines.Count - 1;

            return (start, end);
        }

        public static int FindMouseHoverLineIndex(
            IList<RenderLyricsLine>? lines,
            bool isMouseInLyricsArea,
            Point mousePosition,
            double currentScrollOffset,
            double lyricsHeight,
            double playingLineTopOffsetFactor,
            bool independentScroll = false,
            double mouseScrollOffset = 0)
        {
            if (!isMouseInLyricsArea || lines == null || lines.Count == 0) return -1;

            if (independentScroll)
            {
                // Reverse draw order selects the topmost rendered row on overlap.
                for (int i = lines.Count - 1; i >= 0; i--)
                {
                    var line = lines[i];
                    if (line.PrimaryTextLayout == null) continue;
                    double scale = line.ScaleTransition.Value;
                    if (scale <= 0) continue;
                    double y = line.ScrollMotion.Value + mouseScrollOffset + lyricsHeight * playingLineTopOffsetFactor;
                    double localX = line.CenterPosition.X + (mousePosition.X - line.CenterPosition.X) / scale;
                    double localY = line.CenterPosition.Y + (mousePosition.Y - y - line.CenterPosition.Y) / scale;
                    if (localX >= line.TopLeftPosition.X && localX <= line.BottomRightPosition.X
                        && localY >= line.TopLeftPosition.Y && localY <= line.BottomRightPosition.Y)
                        return i;
                }
                return -1;
            }

            double yOffset = currentScrollOffset + lyricsHeight * playingLineTopOffsetFactor;

            int left = 0, right = lines.Count - 1, result = -1;
            while (left <= right)
            {
                int mid = (left + right) / 2;
                var line = lines[mid];
                if (line.PrimaryTextLayout == null) break;
                double lineBottomY = yOffset + line.BottomRightPosition.Y;
                if (lineBottomY >= mousePosition.Y)
                {
                    result = mid;
                    right = mid - 1;
                }
                else { left = mid + 1; }
            }

            if (result != -1)
            {
                var line = lines[result];
                double lineLeftX = line.TopLeftPosition.X;
                double lineRightX = line.BottomRightPosition.X;
                double lineTopY = yOffset + line.TopLeftPosition.Y;
                if (mousePosition.X < lineLeftX || mousePosition.X > lineRightX || mousePosition.Y < lineTopY)
                    result = -1;
            }

            return result;
        }

        private static int FindFirstVisibleLine(IList<RenderLyricsLine> lines, double offset)
        {
            int left = 0, right = lines.Count - 1, result = -1;
            while (left <= right)
            {
                int mid = (left + right) / 2;
                var line = lines[mid];
                if (line.PrimaryTextLayout == null) break;
                double value = offset + line.BottomRightPosition.Y;
                if (value >= 0) { result = mid; right = mid - 1; }
                else { left = mid + 1; }
            }
            return result;
        }

        private static int FindLastVisibleLine(IList<RenderLyricsLine> lines, double offset, double canvasHeight)
        {
            int left = 0, right = lines.Count - 1, result = -1;
            while (left <= right)
            {
                int mid = (left + right) / 2;
                var line = lines[mid];
                if (line.PrimaryTextLayout == null) break;
                double value = offset + line.BottomRightPosition.Y;
                if (value >= canvasHeight) { result = mid; right = mid - 1; }
                else { left = mid + 1; }
            }
            return result;
        }
    }
}
