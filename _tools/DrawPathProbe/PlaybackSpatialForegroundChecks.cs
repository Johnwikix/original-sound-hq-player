using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AnimatedWin2dControls.Controls;
using AnimatedWin2dControls.Interop;
using AnimatedWin2dControls.Renderer.Background;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI;
using Windows.Foundation;
using Windows.Graphics.DirectX;

internal sealed partial class ProbeApplication
{
    private static void CheckSpatialForeground(string resultPath)
    {
        try
        {
            var device = CanvasDevice.GetSharedDevice();
            var sdr = CheckSpatialForeground(device, 96, 1, hdr: false);
            var hdr96 = CheckSpatialForeground(device, 96, 1, hdr: true);
            var hdr144 = CheckSpatialForeground(device, 144, 1.3f, hdr: true);
            File.WriteAllText(resultPath, JsonSerializer.Serialize(new { Status = "PASS", Sdr = sdr, Hdr96 = hdr96, Hdr144 = hdr144 }));
        }
        catch (Exception error)
        {
            Environment.ExitCode = 1;
            File.WriteAllText(resultPath, JsonSerializer.Serialize(new { Status = "FAIL", Error = error.ToString() }));
        }
    }

    private static object CheckSpatialForeground(CanvasDevice device, float dpi, float scale, bool hdr)
    {
        using var marker = new SpatialMarkerCover(device, hdr, radius: 0);
        using var roundedMarker = new SpatialMarkerCover(device, hdr, radius: 12);
        using var scene = new NowPlayingCanvas();
        var sceneType = typeof(NowPlayingCanvas);
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        sceneType.GetField("_background", privateInstance)!.SetValue(scene, new SpatialMarkerBackground());
        scene.SetSceneCover(marker);
        var baseBarsOptions = new PlaybackSpectrumOptions
        {
            Enabled = true,
            Placement = SpectrumPlacement.AroundArtwork,
            Style = SpectrumStyle.Bars,
            ColorMode = SpectrumColorMode.Custom,
            CustomArgb = 0xff00ff00,
            Opacity = 100,
            Glow = false,
        };
        scene.SpectrumOptions = baseBarsOptions;
        sceneType.GetMethod("SetActiveSpectrumSource", privateInstance)!.Invoke(scene, [new ConstantSpectrumSource()]);

        const float width = 480;
        const float height = 270;
        float pixelsPerDip = dpi / 96f * scale;
        using var target = new CanvasRenderTarget(device, width * scale, height * scale, dpi,
            DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
        int pixelWidth = (int)target.SizeInPixels.Width;
        var frame = new PlaybackCanvasFrame(device, new Size(width, height), dpi, hdr ? PaperWhite : default);
        var center = new Vector2(width / 2, height / 2);
        var pose = PlaybackSpatialProjection.CreatePerspective(center, new(13, -19, 14), 800, center);
        var silent = Draw(pose);
        if (marker.ArtworkBoundsReads != 0 || Measure(1, silent).Count != 0)
            throw new InvalidOperationException("The silent spectrum entered the projected artwork draw path.");

        var updateSpectrum = sceneType.GetMethod("UpdateSpectrum", privateInstance)!;
        updateSpectrum.Invoke(scene, [TimeSpan.FromSeconds(1)]);
        var neutral = Draw(Matrix4x4.Identity);
        var tilted = Draw(pose);
        var effectField = sceneType.GetField("_foregroundProjectionEffect", privateInstance)!;
        if (effectField.GetValue(scene) is not Transform3DEffect { Source: null })
            throw new InvalidOperationException("The projected foreground retained its command list.");
        var settled = Draw(Matrix4x4.Identity);
        if (effectField.GetValue(scene) is not null)
            throw new InvalidOperationException("The disabled effect retained its projection effect.");

        if (!neutral.AsSpan().SequenceEqual(settled))
            throw new InvalidOperationException("The production foreground did not restore its identity pixels.");
        var cover = Compare(0, "cover", neutral, tilted, .9f);
        var spectrum = Compare(1, "spectrum", neutral, tilted, .9f);
        var background = Measure(2, neutral);
        if (background.Count < 100 || Measure(2, tilted) != background)
            throw new InvalidOperationException($"The background marker moved or disappeared: {background} -> {Measure(2, tilted)}.");
        if (hdr && (cover.Peak < 2.45f || spectrum.Peak < 2.45f))
            throw new InvalidOperationException($"Projected foreground lost HDR paper white. Cover {cover.Peak}, spectrum {spectrum.Peak}.");

        // 1. Top / Bottom 频谱不随前景 3D 视差倾斜，在独立与带封面场景中均保持边缘位置不变。
        var optionsField = sceneType.GetField("_spectrumOptions", privateInstance)!;
        var edgePlacements = new[] { SpectrumPlacement.Top, SpectrumPlacement.Bottom };
        var styles = new[] { SpectrumStyle.Curve, SpectrumStyle.Bars };
        foreach (var placement in edgePlacements)
        {
            foreach (var style in styles)
            {
                optionsField.SetValue(scene, (baseBarsOptions with { Placement = placement, Style = style, Glow = true }).Normalize());
                updateSpectrum.Invoke(scene, [TimeSpan.FromMilliseconds(100)]);

                scene.SetSceneCover(null);
                var edgeNeutralNoCover = DrawRaw(Matrix4x4.Identity);
                var edgeTiltedNoCover = DrawRaw(pose);
                if (Measure(1, edgeNeutralNoCover, .15f).Count < 100)
                    throw new InvalidOperationException($"{placement}/{style} rendered too few spectrum pixels.");
                if (!edgeNeutralNoCover.AsSpan().SequenceEqual(edgeTiltedNoCover))
                    throw new InvalidOperationException($"{placement}/{style} moved under spatial projection.");

                scene.SetSceneCover(marker);
                var edgeNeutral = Draw(Matrix4x4.Identity);
                var edgeTilted = Draw(pose);
                var edgeStatNeutral = Measure(1, edgeNeutral, .15f, width * .5f);
                var edgeStatTilted = Measure(1, edgeTilted, .15f, width * .5f);
                if (edgeStatNeutral.Count < 100 || edgeStatNeutral != edgeStatTilted)
                    throw new InvalidOperationException($"{placement}/{style} changed with cover attached: {edgeStatNeutral} -> {edgeStatTilted}.");
                Compare(0, $"{placement}/{style} cover", edgeNeutral, edgeTilted, .9f);
            }
        }

        // 2. 环绕封面的曲线 + 辉光在圆角与直角封面下均正确跟随视差并完整恢复。
        foreach (var (coverLabel, testCover) in new[] { ("rounded", roundedMarker), ("sharp", marker) })
        {
            scene.SetSceneCover(testCover);
            optionsField.SetValue(scene, (baseBarsOptions with { Placement = SpectrumPlacement.AroundArtwork, Style = SpectrumStyle.Curve, Glow = true }).Normalize());
            updateSpectrum.Invoke(scene, [TimeSpan.FromMilliseconds(100)]);

            var curveNeutral = Draw(Matrix4x4.Identity);
            var curveTilted = Draw(pose);
            if (effectField.GetValue(scene) is not Transform3DEffect { Source: null })
                throw new InvalidOperationException($"AroundArtwork Curve ({coverLabel}) retained its command list.");
            var curveSettled = Draw(Matrix4x4.Identity);
            if (effectField.GetValue(scene) is not null)
                throw new InvalidOperationException($"AroundArtwork Curve ({coverLabel}) retained its projection effect on identity.");
            if (!curveNeutral.AsSpan().SequenceEqual(curveSettled))
                throw new InvalidOperationException($"AroundArtwork Curve ({coverLabel}) did not restore identity pixels.");

            var curveCompare = Compare(1, $"around-curve-{coverLabel}", curveNeutral, curveTilted, .15f);
            if (curveCompare.Count < 100)
                throw new InvalidOperationException($"AroundArtwork Curve ({coverLabel}) produced insufficient spectrum pixels.");
        }

        // 3. 边界条数 Count = 1 / 128 与关闭辉光后的资源释放验证。
        var spectrumField = sceneType.GetField("_spectrum", privateInstance)!;
        var rendererType = spectrumField.FieldType;
        var surfaceField = rendererType.GetField("_surface", privateInstance)!;
        var collarField = rendererType.GetField("_collarSurface", privateInstance)!;
        foreach (int count in new[] { 1, 128 })
        {
            foreach (var placement in new[] { SpectrumPlacement.AroundArtwork, SpectrumPlacement.Top, SpectrumPlacement.Bottom })
            {
                foreach (var style in styles)
                {
                    optionsField.SetValue(scene, (baseBarsOptions with { Placement = placement, Style = style, Count = count, Glow = true }).Normalize());
                    updateSpectrum.Invoke(scene, [TimeSpan.FromMilliseconds(16)]);
                    Draw(Matrix4x4.Identity);

                    optionsField.SetValue(scene, (baseBarsOptions with { Placement = placement, Style = style, Count = count, Glow = false }).Normalize());
                    updateSpectrum.Invoke(scene, [TimeSpan.FromMilliseconds(16)]);
                    Draw(Matrix4x4.Identity);

                    var renderer = spectrumField.GetValue(scene)!;
                    if (surfaceField.GetValue(renderer) is not null || collarField.GetValue(renderer) is not null)
                        throw new InvalidOperationException($"Glow = false retained glow surfaces for {placement}/{style}/{count}.");
                }
            }
        }

        return new
        {
            SilentArtworkBoundsReads = 0,
            ProjectionSourcesReleased = true,
            EdgeParallaxExempted = true,
            AroundCurveVerified = true,
            GlowResourcesReleased = true,
            Cover = new { cover.Count, cover.Movement, cover.Peak },
            Spectrum = new { spectrum.Count, spectrum.Movement, spectrum.Peak },
            Background = new { background.Count, X = background.Center.X, Y = background.Center.Y },
        };

        byte[] Draw(Matrix4x4 projection)
        {
            using (var drawing = target.CreateDrawingSession())
            {
                drawing.Clear(Colors.Transparent);
                drawing.EffectBufferPrecision = CanvasBufferPrecision.Precision16Float;
                drawing.Transform = Matrix3x2.CreateScale(scale);
                using var scope = CanvasDrawingSessionScope.Borrow(drawing);
                if (!DrawSpatialScene(scene, frame, scope.Context, projection))
                    throw new InvalidOperationException("The production route did not report a drawn cover.");
            }
            return target.GetPixelBytes();
        }

        byte[] DrawRaw(Matrix4x4 projection)
        {
            using (var drawing = target.CreateDrawingSession())
            {
                drawing.Clear(Colors.Transparent);
                drawing.EffectBufferPrecision = CanvasBufferPrecision.Precision16Float;
                drawing.Transform = Matrix3x2.CreateScale(scale);
                using var scope = CanvasDrawingSessionScope.Borrow(drawing);
                DrawSpatialScene(scene, frame, scope.Context, projection);
            }
            return target.GetPixelBytes();
        }

        (int Count, Vector2 Center, float Peak) Measure(int channel, byte[] pixels, float threshold = .9f, float minX = 0f)
        {
            int count = 0;
            Vector2 total = default;
            float peak = 0;
            for (int i = 0; i < pixels.Length / 8; i++)
            {
                float x = (i % pixelWidth + .5f) / pixelsPerDip;
                if (x < minX) continue;
                int offset = i * 8;
                float value = ReadChannel(pixels, offset + channel * 2);
                if (value < threshold || ReadChannel(pixels, offset + (channel + 1) % 3 * 2) > .03f
                    || ReadChannel(pixels, offset + (channel + 2) % 3 * 2) > .03f)
                    continue;
                peak = Math.Max(peak, value);
                total += new Vector2(x, (i / pixelWidth + .5f) / pixelsPerDip);
                count++;
            }
            return (count, total / Math.Max(1, count), peak);
        }

        (int Count, float Movement, float Peak) Compare(int channel, string label, byte[] neutralBytes, byte[] tiltedBytes, float threshold)
        {
            var original = Measure(channel, neutralBytes, threshold);
            var projected = Measure(channel, tiltedBytes, threshold);
            var expected = Vector4.Transform(new Vector4(original.Center, 0, 1), pose);
            var expectedCenter = new Vector2(expected.X, expected.Y) / expected.W;
            float movement = Vector2.Distance(original.Center, projected.Center);
            if (original.Count < 100 || projected.Count < original.Count / 2 || movement < 10
                || Vector2.Distance(expectedCenter, projected.Center) > 5)
                throw new InvalidOperationException($"The {label} did not follow the scene projection: {original} -> {projected}; expected near {expectedCenter}.");
            return (projected.Count, movement, projected.Peak);
        }

        static float ReadChannel(byte[] pixels, int offset)
            => (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(pixels, offset));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "DrawPlaybackScene")]
    private static extern bool DrawSpatialScene(NowPlayingCanvas scene, PlaybackCanvasFrame frame,
        CanvasDrawContext context, Matrix4x4? projection);

    private sealed class SpatialMarkerBackground : BaseBackgroundRenderer
    {
        public override void LoadResources() { }
        public override void Update(TimeSpan deltaTime) { }
        public override void Draw(PlaybackCanvasFrame frame, CanvasDrawContext session)
            => session.FillRectangle(new Rect(270, 170, 46, 37), Colors.Blue);
        public override void Dispose() { }
    }

    private sealed class SpatialMarkerCover : IPlaybackSceneCover, IDisposable
    {
        private static readonly Rect Bounds = new(80, 60, 50, 65);
        private readonly float _radius;
        private readonly CanvasGeometry _geometry;
        private readonly CanvasSolidColorBrush _brush;

        public SpatialMarkerCover(CanvasDevice device, bool hdr, float radius = 0)
        {
            _radius = radius;
            _geometry = radius > 0
                ? CanvasGeometry.CreateRoundedRectangle(device, Bounds, radius, radius)
                : CanvasGeometry.CreateRectangle(device, Bounds);
            _brush = new CanvasSolidColorBrush(device, Colors.Red);
            if (hdr) _brush.ColorHdr = new Vector4(2.5f, 0, 0, 1);
        }

        public bool Draw(PlaybackCanvasFrame frame, CanvasDrawContext session)
        {
            session.FillGeometry(_geometry, _brush);
            return true;
        }

        public int ArtworkBoundsReads { get; private set; }

        public bool TryGetArtworkBounds(out Rect bounds, out float radius)
        {
            ArtworkBoundsReads++;
            bounds = Bounds;
            radius = _radius;
            return true;
        }

        public void ReleaseDeviceResources(CanvasDevice? device) { }

        public void Dispose()
        {
            _geometry.Dispose();
            _brush.Dispose();
        }
    }

    private sealed class ConstantSpectrumSource : IPlaybackSpectrumSource
    {
        private readonly float[] _bins = Enumerable.Repeat(.5f, 513).ToArray();
        public void SetActive(bool active) { }
        public bool TryRead(out PlaybackSpectrumFrame frame)
        {
            frame = new(1, 1, Environment.TickCount64, 48000, 1024, _bins, _bins);
            return true;
        }
    }
}
