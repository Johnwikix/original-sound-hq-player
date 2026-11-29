#nullable enable
using AnimatedWin2dControls.Shaders;
using ComputeSharp.D2D1.WinUI;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using System;
using Windows.Foundation;

namespace AnimatedWin2dControls.Controls.AnimatedLyricsLineControl.Advance
{
    public class RenderLyricsChar : BaseRenderLyrics
    {
        public Rect LayoutRect { get; set; }

        /// <summary>The share of the shaped advance used by this UTF-16 timing cell.</summary>
        public double Advance { get; internal set; }

        public ValueTransition<double> ScaleTransition { get; set; }
        public ValueTransition<double> GlowTransition { get; set; }
        public ValueTransition<double> FloatTransition { get; set; }

        /// <summary>Captures the outgoing glow radius so its opacity can fade from the current image state.</summary>
        public double GlowExitStartAmount { get; internal set; }

        private bool _useFloatPrecision;
        private CropEffect? _crop;
        private GaussianBlurEffect? _glow;
        private PixelShaderEffect<PlaybackTextGlowCoreEffect>? _hdrHalo;
        private PixelShaderEffect<PlaybackTextGlowCoreEffect>? _hdrGlow;

        /// <summary>Gets the cached crop effect when this character first needs native drawing.</summary>
        public CropEffect Crop => _crop ??= new CropEffect { BorderMode = EffectBorderMode.Hard };

        /// <summary>Gets the cached glow effect when glow or retirement blur is actually drawn.</summary>
        public GaussianBlurEffect Glow => _glow ??= new GaussianBlurEffect { Source = Crop, BorderMode = EffectBorderMode.Soft };

        internal void SetEffectPrecision(bool useFloatPrecision)
        {
            if (_useFloatPrecision == useFloatPrecision) return;
            CanvasBufferPrecision? precision = useFloatPrecision ? CanvasBufferPrecision.Precision16Float : null;
            Crop.BufferPrecision = precision;
            Glow.BufferPrecision = precision;
            _useFloatPrecision = useFloatPrecision;
        }

        internal PixelShaderEffect<PlaybackTextGlowCoreEffect> GetHdrHalo()
        {
            if (_hdrHalo is null)
            {
                _hdrHalo = new PixelShaderEffect<PlaybackTextGlowCoreEffect>();
                _hdrHalo.Sources[0] = Glow;
            }
            return _hdrHalo;
        }

        internal PixelShaderEffect<PlaybackTextGlowCoreEffect> GetHdrGlow()
            => _hdrGlow ??= new PixelShaderEffect<PlaybackTextGlowCoreEffect>();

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
    }
}
