#nullable enable
using AnimatedWin2dControls.Interop;
using AnimatedWin2dControls.Shaders;
using ComputeSharp.D2D1.WinUI;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using System;
using Windows.Foundation;
using WinRT;

namespace AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance
{
    public class RenderLyricsChar : BaseRenderLyrics
    {
        public Rect LayoutRect { get; set; }

        /// <summary>The share of the shaped advance used by this UTF-16 timing cell.</summary>
        public double Advance { get; internal set; }
        internal bool IsSingleCellCluster { get; set; }

        public ValueTransition<double> ScaleTransition { get; set; }
        public ValueTransition<double> GlowTransition { get; set; }
        public ValueTransition<double> FloatTransition { get; set; }

        /// <summary>Captures the outgoing glow radius so its opacity can fade from the current image state.</summary>
        public double GlowExitStartAmount { get; internal set; }

        private bool _useFloatPrecision;
        private ICanvasImage? _glowSource;
        private CropEffect? _crop;
        private GaussianBlurEffect? _glow;
        private HdrGlowEffect? _hdrHalo;
        private HdrGlowEffect? _hdrGlow;

        /// <summary>Gets the cached crop effect when this character first needs native drawing.</summary>
        public CropEffect Crop => _crop ??= new CropEffect { BorderMode = EffectBorderMode.Hard };

        /// <summary>Gets the cached glow effect when glow or retirement blur is actually drawn.</summary>
        public GaussianBlurEffect Glow => _glow ??= new GaussianBlurEffect { Source = Crop, BorderMode = EffectBorderMode.Soft };

        internal GaussianBlurEffect GetGlow(ICanvasImage source)
        {
            if (!ReferenceEquals(_glowSource, source))
            {
                Crop.Source = source;
                _glowSource = source;
            }
            return Glow;
        }

        internal void SetEffectPrecision(bool useFloatPrecision)
        {
            if (_useFloatPrecision == useFloatPrecision) return;
            CanvasBufferPrecision? precision = useFloatPrecision ? CanvasBufferPrecision.Precision16Float : null;
            Crop.BufferPrecision = precision;
            Glow.BufferPrecision = precision;
            _useFloatPrecision = useFloatPrecision;
        }

        internal PixelShaderEffect<PlaybackTextGlowCoreEffect> GetHdrHalo(out IObjectReference? reference)
        {
            var halo = _hdrHalo ??= new HdrGlowEffect(Glow);
            reference = halo.Reference;
            return halo.Effect;
        }

        internal PixelShaderEffect<PlaybackTextGlowCoreEffect> GetHdrGlow(out IObjectReference? reference)
        {
            var glow = _hdrGlow ??= new HdrGlowEffect(null);
            reference = glow.Reference;
            return glow.Effect;
        }

        public double ProgressPlayed { get; set; }

        public RenderLyricsChar(Rect layoutRect)
        {
            ScaleTransition = new(1.0, EasingHelper.GetInterpolatorByEasingType<double>(EasingType.Sine), 0.3);
            GlowTransition = new(0, EasingHelper.GetInterpolatorByEasingType<double>(EasingType.Sine), 1.0);
            FloatTransition = new(0, EasingHelper.GetInterpolatorByEasingType<double>(EasingType.Sine), 0.45);
            LayoutRect = layoutRect;
        }

        public void Update(TimeSpan elapsedTime)
        {
            ScaleTransition.Update(elapsedTime);
            GlowTransition.Update(elapsedTime);
            FloatTransition.Update(elapsedTime);
        }

        public void DisposeEffects()
        {
            // 只退休已经创建的效果；设备/布局缓存重建允许同一字符再次惰性创建。
            var hdrGlow = _hdrGlow;
            var hdrHalo = _hdrHalo;
            var glow = _glow;
            var crop = _crop;
            _hdrGlow = null;
            _hdrHalo = null;
            _useFloatPrecision = false;
            _glowSource = null;
            _glow = null;
            _crop = null;
            try { hdrGlow?.Dispose(); }
            finally
            {
                try { hdrHalo?.Dispose(); }
                finally
                {
                    try { glow?.Dispose(); }
                    finally { crop?.Dispose(); }
                }
            }
        }

        private sealed class HdrGlowEffect : IDisposable
        {
            public PixelShaderEffect<PlaybackTextGlowCoreEffect> Effect { get; } = new();
            public IObjectReference Reference { get; }

            public HdrGlowEffect(ICanvasImage? source)
            {
                try
                {
                    if (source is not null) Effect.Sources[0] = source;
                    // Managed ComputeSharp effects otherwise acquire a CCW on every glyph draw.
                    Reference = CanvasDrawContext.RetainImageReference(Effect);
                }
                catch
                {
                    Effect.Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                try { Reference.Dispose(); }
                finally { Effect.Dispose(); }
            }
        }
    }
}
