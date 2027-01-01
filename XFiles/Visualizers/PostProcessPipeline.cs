using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace XFiles.Visualizers
{
    public sealed class PostProcessPipeline : IDisposable
    {
        private CanvasDevice _device;
        private CanvasRenderTarget _feedbackBuffer;
        private CanvasRenderTarget _sceneBuffer;
        private CanvasRenderTarget _bloomQuarter;
        private CanvasRenderTarget _bloomQuarterBlur;
        private CanvasRenderTarget _tempBuffer;
        private CanvasRenderTarget _rippleBackup;

        // Cached static/resize-only GPU resources (zero per-frame allocations)
        private CanvasBitmap _noiseTile;
        private CanvasImageBrush _noiseBrush;
        private CanvasRenderTarget _scanlineTile;
        private CanvasImageBrush _scanlineBrush;
        private float _scanlineCachedSpacing;
        private CanvasRadialGradientBrush _vignetteBrush;
        private float _vignetteCachedW;
        private float _vignetteCachedH;

        // Cached Win2D post-process effects (zero per-frame effect allocations)
        private BrightnessEffect _bloomBright;
        private GaussianBlurEffect _bloomBlur;
        private ColorMatrixEffect _caRedEffect;
        private ColorMatrixEffect _caBlueEffect;
        private ColorMatrixEffect _nightTintEffect;
        private TurbulenceEffect _rippleTurb;
        private Transform2DEffect _rippleScroll;
        private BorderEffect _rippleBorder;
        private DisplacementMapEffect _rippleDisplace;

        private float _width, _height;
        private float _dpi = 96f;
        private bool _disposed;
        private float _time;

        private float _bassLevel;
        private float _beatLevel;

        // Feedback trails
        public float FeedbackOpacity { get; set; } = 0.55f;
        public float FeedbackZoom { get; set; } = 1.0008f;
        public float FeedbackDecay { get; set; } = 0f;
        public float FeedbackOffsetY { get; set; } = 0f;

        // Bloom
        public bool BloomEnabled { get; set; } = true;
        public float BloomAmount { get; set; } = 0.12f;
        public float BloomBlur { get; set; } = 4f;
        public float BloomThreshold { get; set; } = 0.05f;

        // Vignette
        public bool VignetteEnabled { get; set; } = true;
        public float VignetteAmount { get; set; } = 0.2f;

        // Motion
        public float SlideX { get; set; } = 0f;
        public float SlideY { get; set; } = 0f;
        public float Rotation { get; set; } = 0f;
        private float _cumulativeSlideX;
        private float _cumulativeSlideY;

        // Chromatic aberration (pixels)
        public float ChromaticAberration { get; set; } = 0f;

        // Scanlines
        public bool ScanlinesEnabled { get; set; } = false;
        public float ScanlineIntensity { get; set; } = 0.15f;
        public float ScanlineCount { get; set; } = 300f;

        // Film grain
        public bool NoiseGrainEnabled { get; set; } = false;
        public float NoiseGrainAmount { get; set; } = 0.06f;

        // Night color grade (deep navy shadows + subtle desaturation)
        public bool NightTintEnabled { get; set; } = false;
        public float NightTintStrength { get; set; } = 0.5f;

        // Water ripple: turbulence-driven displacement masked to the region
        // below WaterTopFraction. Disabled by default (WaterTopFraction = 0).
        public bool WaterRippleEnabled { get; set; } = false;
        public float WaterTopFraction { get; set; } = 0f;
        public float WaterRippleAmount { get; set; } = 3f;
        public float WaterRippleSpeed { get; set; } = 6f;
        private float _rippleScrollX;
        private float _rippleScrollY;

        public void Initialize(CanvasDevice device, float dpi = 96f)
        {
            _device = device;
            _dpi = dpi > 0f ? dpi : 96f;
        }

        public void Resize(float width, float height, float dpi = 0f)
        {
            // NEVER dispose GPU resources here: Resize may be called from the UI
            // thread while Draw runs on the render thread. Ensure* methods
            // rebuild render targets lazily on the render thread when dimensions
            // or DPI change.
            _width = width;
            _height = height;
            if (dpi > 0f) _dpi = dpi;
        }

        public void Draw(CanvasDrawingSession mainDs, Action<CanvasDrawingSession> drawContent, float bassLevel, float beatLevel)
        {
            if (_device == null || _width <= 0 || _height <= 0) return;

            if (mainDs.Dpi > 0f) _dpi = mainDs.Dpi;

            _bassLevel = bassLevel;
            _beatLevel = beatLevel;
            _time += 0.016f;
            _cumulativeSlideX = (_cumulativeSlideX + SlideX * 0.5f) % Math.Max(1f, _width);
            _cumulativeSlideY = (_cumulativeSlideY + SlideY * 0.5f) % Math.Max(1f, _height);
            bool useFeedback = FeedbackOpacity > 0.001f;
            EnsureBuffers(useFeedback);

            using (var sceneDs = _sceneBuffer.CreateDrawingSession())
            {
                sceneDs.Clear(Color.FromArgb(255, 2, 2, 5));

                // 1. Draw new content first (visualizers call ds.Clear internally)
                {
                    bool hasTransform = Math.Abs(Rotation) > 0.0001f || Math.Abs(SlideX) > 0.0001f || Math.Abs(SlideY) > 0.0001f;
                    if (hasTransform)
                    {
                        var prevTransform = sceneDs.Transform;
                        var center = new Vector2(_width * 0.5f, _height * 0.5f);
                        Matrix3x2 contentMat = Matrix3x2.CreateRotation(Rotation * _time * 0.3f, center)
                                             * Matrix3x2.CreateTranslation(SlideX * 0.5f, SlideY * 0.5f);
                        sceneDs.Transform = contentMat;
                        drawContent(sceneDs);
                        sceneDs.Transform = prevTransform;
                    }
                    else
                    {
                        drawContent(sceneDs);
                    }
                }

                // 2. Feedback trails with ADDITIVE blending on top of content (skipped entirely when disabled)
                if (useFeedback && _feedbackBuffer != null)
                {
                    float opacity = Math.Min(0.90f, FeedbackOpacity + _bassLevel * 0.06f - FeedbackDecay * 0.1f);
                    opacity = Math.Max(0f, opacity);
                    if (opacity > 0.001f)
                    {
                        float zoom = FeedbackZoom + _beatLevel * 0.008f;
                        var center = new Vector2(_width * 0.5f, _height * 0.5f);

                        Matrix3x2 slideMat = Matrix3x2.CreateTranslation(_cumulativeSlideX, _cumulativeSlideY + FeedbackOffsetY);
                        Matrix3x2 rotMat = Matrix3x2.CreateRotation(Rotation * _time, center);
                        Matrix3x2 zoomMat = Matrix3x2.CreateScale(zoom, center);
                        Matrix3x2 feedbackMatrix = slideMat * rotMat * zoomMat;

                        var prevTransform = sceneDs.Transform;
                        sceneDs.Transform = feedbackMatrix;
                        sceneDs.DrawImage(_feedbackBuffer, Vector2.Zero, _feedbackBuffer.Bounds,
                            opacity, CanvasImageInterpolation.Linear, CanvasComposite.Add);
                        sceneDs.Transform = prevTransform;
                    }
                }
            }

            // 3. Save clean composite to feedback BEFORE bloom/overlays (only when feedback enabled)
            if (useFeedback && _feedbackBuffer != null)
            {
                using (var copyDs = _feedbackBuffer.CreateDrawingSession())
                {
                    copyDs.DrawImage(_sceneBuffer);
                }
            }

            // 4. Post-processing on display output only
            if (BloomEnabled && BloomAmount > 0f)
                ApplyBloom();

            if (ChromaticAberration > 0.5f)
                ApplyChromaticAberration();

            if (NightTintEnabled && NightTintStrength > 0f)
                ApplyNightTint();

            if (WaterRippleEnabled && WaterTopFraction > 0.01f && WaterTopFraction < 0.99f)
                ApplyWaterRipple();

            mainDs.DrawImage(_sceneBuffer);

            if (ScanlinesEnabled && ScanlineIntensity > 0f)
                ApplyScanlines(mainDs);

            if (NoiseGrainEnabled && NoiseGrainAmount > 0f)
                ApplyNoiseGrain(mainDs);

            if (VignetteEnabled && VignetteAmount > 0f)
                DrawVignette(mainDs);
        }

        private void ApplyBloom()
        {
            float blurAmount = Math.Max(1.8f, (BloomBlur + _beatLevel * 10f) * 0.72f);
            float intensity = Math.Min(1f, BloomAmount * 1.45f * (0.75f + _beatLevel * 0.45f));

            EnsureQuarterBloomBuffers();

            var halfBounds = new Rect(0, 0, _bloomQuarter.Size.Width, _bloomQuarter.Size.Height);
            var fullBounds = new Rect(0, 0, _width, _height);

            // Step 1: Downsample + threshold scene into 1/2-res buffer (4x less fillrate, silky glow)
            using (var downDs = _bloomQuarter.CreateDrawingSession())
            {
                downDs.Clear(Colors.Transparent);
                if (BloomThreshold > 0.01f)
                {
                    if (_bloomBright == null)
                        _bloomBright = new BrightnessEffect { WhitePoint = new Vector2(1f, 1f) };
                    _bloomBright.Source = _sceneBuffer;
                    _bloomBright.BlackPoint = new Vector2(BloomThreshold * 0.75f, 0f);
                    downDs.DrawImage(_bloomBright, halfBounds, fullBounds);
                }
                else
                {
                    downDs.DrawImage(_sceneBuffer, halfBounds, fullBounds);
                }
            }

            // Step 2: Gaussian blur at 1/2 resolution into _bloomQuarterBlur
            if (_bloomBlur == null)
            {
                _bloomBlur = new GaussianBlurEffect
                {
                    BorderMode = EffectBorderMode.Soft,
                    Optimization = EffectOptimization.Speed
                };
            }
            _bloomBlur.Source = _bloomQuarter;
            _bloomBlur.BlurAmount = blurAmount;
            using (var blurDs = _bloomQuarterBlur.CreateDrawingSession())
            {
                blurDs.Clear(Colors.Transparent);
                blurDs.DrawImage(_bloomBlur);
            }

            // Step 3: Additively composite bloom foreground onto _sceneBuffer
            using (var sceneDs = _sceneBuffer.CreateDrawingSession())
            {
                sceneDs.DrawImage(_bloomQuarterBlur, fullBounds, halfBounds,
                    intensity, CanvasImageInterpolation.Linear, CanvasComposite.Add);
            }
        }

        private void ApplyChromaticAberration()
        {
            float offset = ChromaticAberration;
            EnsureTempBuffer();

            // Pass 1: red + green shifted left
            if (_caRedEffect == null)
            {
                _caRedEffect = new ColorMatrixEffect
                {
                    ColorMatrix = new Matrix5x4
                    {
                        M11 = 1, M12 = 0, M13 = 0, M14 = 0,
                        M21 = 0, M22 = 1, M23 = 0, M24 = 0,
                        M31 = 0, M32 = 0, M33 = 0, M34 = 0,
                        M41 = 0, M42 = 0, M43 = 0, M44 = 1,
                        M51 = 0, M52 = 0, M53 = 0, M54 = 0
                    }
                };
            }
            _caRedEffect.Source = _sceneBuffer;
            using (var redDs = _tempBuffer.CreateDrawingSession())
            {
                redDs.Clear(Colors.Transparent);
                redDs.Transform = Matrix3x2.CreateTranslation(-offset, 0);
                redDs.DrawImage(_caRedEffect);
            }

            // Pass 2: blue shifted right, added on top
            if (_caBlueEffect == null)
            {
                _caBlueEffect = new ColorMatrixEffect
                {
                    ColorMatrix = new Matrix5x4
                    {
                        M11 = 0, M12 = 0, M13 = 0, M14 = 0,
                        M21 = 0, M22 = 0, M23 = 0, M24 = 0,
                        M31 = 0, M32 = 0, M33 = 1, M34 = 0,
                        M41 = 0, M42 = 0, M43 = 0, M44 = 1,
                        M51 = 0, M52 = 0, M53 = 0, M54 = 0
                    }
                };
            }
            _caBlueEffect.Source = _sceneBuffer;
            using (var blueDs = _tempBuffer.CreateDrawingSession())
            {
                blueDs.Transform = Matrix3x2.CreateTranslation(offset, 0);
                blueDs.DrawImage(_caBlueEffect,
                    new Rect(0, 0, _width, _height),
                    new Rect(0, 0, _width, _height),
                    1f, CanvasImageInterpolation.Linear, CanvasComposite.Add);
            }

            using (var copyDs = _sceneBuffer.CreateDrawingSession())
            {
                copyDs.DrawImage(_tempBuffer);
            }
        }

        private void ApplyNightTint()
        {
            float s = NightTintStrength;
            var m = new Matrix5x4
            {
                M11 = 1f - (1f - 0.86f) * s,
                M22 = 1f - (1f - 0.90f) * s,
                M33 = 1f - (1f - 0.95f) * s,
                M44 = 1f,
                M51 = 0.03f * s,
                M52 = 0.05f * s,
                M53 = 0.10f * s
            };

            EnsureTempBuffer();

            if (_nightTintEffect == null)
                _nightTintEffect = new ColorMatrixEffect();
            _nightTintEffect.Source = _sceneBuffer;
            _nightTintEffect.ColorMatrix = m;
            using (var tintDs = _tempBuffer.CreateDrawingSession())
            {
                tintDs.Clear(Colors.Transparent);
                tintDs.DrawImage(_nightTintEffect);
            }

            using (var copyDs = _sceneBuffer.CreateDrawingSession())
            {
                copyDs.DrawImage(_tempBuffer);
            }
        }

        private void ApplyWaterRipple()
        {
            float amp = WaterRippleAmount * (0.5f + _bassLevel * 1.2f) * (1f + _beatLevel * 0.3f);
            if (amp < 0.05f) return;

            float waterY = _height * WaterTopFraction;
            var waterRect = new Rect(0, waterY, _width, _height - waterY);

            _rippleScrollX += WaterRippleSpeed * 0.016f;
            _rippleScrollY += WaterRippleSpeed * 0.4f * 0.016f;

            EnsureTempBuffer();
            EnsureRippleBackupBuffer();

            // Pass 1: displaced scene into _tempBuffer (cached Win2D effect graph)
            if (_rippleTurb == null)
            {
                _rippleTurb = new TurbulenceEffect
                {
                    Frequency = new Vector2(0.020f, 0.045f),
                    Octaves = 2,
                    Seed = 1337
                };
                _rippleScroll = new Transform2DEffect { Source = _rippleTurb };
                _rippleBorder = new BorderEffect
                {
                    Source = _rippleScroll,
                    ExtendX = CanvasEdgeBehavior.Wrap,
                    ExtendY = CanvasEdgeBehavior.Wrap
                };
                _rippleDisplace = new DisplacementMapEffect
                {
                    Displacement = _rippleBorder,
                    XChannelSelect = EffectChannelSelect.Red,
                    YChannelSelect = EffectChannelSelect.Green
                };
            }
            _rippleTurb.Size = new Vector2(_width, _height);
            _rippleScroll.TransformMatrix = Matrix3x2.CreateTranslation(
                -(_rippleScrollX % _width),
                -(_rippleScrollY % _height));
            _rippleDisplace.Source = _sceneBuffer;
            _rippleDisplace.Amount = amp;

            using (var dispDs = _tempBuffer.CreateDrawingSession())
            {
                dispDs.Clear(Colors.Transparent);
                dispDs.DrawImage(_rippleDisplace);
            }

            // Pass 2: snapshot original composite
            using (var saveDs = _rippleBackup.CreateDrawingSession())
            {
                saveDs.DrawImage(_sceneBuffer);
            }

            // Pass 3: original everywhere, displaced below horizon
            using (var compDs = _sceneBuffer.CreateDrawingSession())
            {
                compDs.DrawImage(_rippleBackup);
                using (var layer = compDs.CreateLayer(1.0f, waterRect))
                {
                    compDs.DrawImage(_tempBuffer);
                }
            }
        }

        private void ApplyScanlines(CanvasDrawingSession ds)
        {
            float lineSpacing = Math.Max(2f, _height / Math.Max(1f, ScanlineCount));
            EnsureScanlineBrush(lineSpacing);
            _scanlineBrush.Opacity = Math.Min(1f, Math.Max(0f, ScanlineIntensity));
            ds.FillRectangle(0, 0, _width, _height, _scanlineBrush);
        }

        private void ApplyNoiseGrain(CanvasDrawingSession ds)
        {
            // Uses a pre-generated 128x128 tileable noise texture drawn in a SINGLE
            // FillRectangle call with animated UV offset (replaces the old 16,200-rect
            // post-draw loop that allocated new Random() every frame and drew offscreen).
            EnsureNoiseBrush();
            float ox = (_time * 173.7f) % 128f;
            float oy = (_time * 241.3f) % 128f;
            _noiseBrush.Transform = Matrix3x2.CreateTranslation(ox, oy);
            _noiseBrush.Opacity = Math.Min(1f, Math.Max(0f, NoiseGrainAmount));
            ds.FillRectangle(0, 0, _width, _height, _noiseBrush);
        }

        private void EnsureNoiseBrush()
        {
            if (_noiseBrush != null) return;

            const int TileSize = 128;
            byte[] pixels = new byte[TileSize * TileSize * 4];
            var rng = new Random(0x5F3759DF);
            for (int i = 0; i < pixels.Length; i += 4)
            {
                // Sparse subtle film grain (premultiplied BGRA)
                if (rng.Next(4) == 0)
                {
                    byte v = (byte)rng.Next(90, 210);
                    byte a = (byte)rng.Next(30, 140);
                    byte pv = (byte)(v * a / 255);
                    pixels[i] = pv;
                    pixels[i + 1] = pv;
                    pixels[i + 2] = pv;
                    pixels[i + 3] = a;
                }
            }

            _noiseTile = CanvasBitmap.CreateFromBytes(
                _device, pixels, TileSize, TileSize, DirectXPixelFormat.B8G8R8A8UIntNormalized, _dpi);
            _noiseBrush = new CanvasImageBrush(_device, _noiseTile)
            {
                ExtendX = CanvasEdgeBehavior.Wrap,
                ExtendY = CanvasEdgeBehavior.Wrap,
                Interpolation = CanvasImageInterpolation.NearestNeighbor
            };
        }

        private void EnsureScanlineBrush(float lineSpacing)
        {
            int tileH = Math.Max(2, (int)Math.Round(lineSpacing));
            if (_scanlineBrush != null && Math.Abs(_scanlineCachedSpacing - tileH) < 0.01f &&
                _scanlineTile != null && Math.Abs(_scanlineTile.Dpi - _dpi) < 0.1f)
            {
                return;
            }

            _scanlineBrush?.Dispose();
            _scanlineTile?.Dispose();
            _scanlineTile = new CanvasRenderTarget(_device, 4, tileH, _dpi);
            using (var sds = _scanlineTile.CreateDrawingSession())
            {
                sds.Clear(Colors.Transparent);
                sds.FillRectangle(0, 0, 4, 1, Colors.Black);
            }
            _scanlineBrush = new CanvasImageBrush(_device, _scanlineTile)
            {
                ExtendX = CanvasEdgeBehavior.Wrap,
                ExtendY = CanvasEdgeBehavior.Wrap,
                Interpolation = CanvasImageInterpolation.NearestNeighbor
            };
            _scanlineCachedSpacing = tileH;
        }

        private void DrawVignette(CanvasDrawingSession ds)
        {
            float amount = Math.Min(1f, Math.Max(0f, VignetteAmount + (1f - _bassLevel) * 0.1f));
            EnsureVignetteBrush();
            _vignetteBrush.Opacity = amount;
            ds.FillRectangle(0, 0, _width, _height, _vignetteBrush);
        }

        private void EnsureVignetteBrush()
        {
            if (_vignetteBrush != null &&
                Math.Abs(_vignetteCachedW - _width) < 0.5f &&
                Math.Abs(_vignetteCachedH - _height) < 0.5f)
            {
                return;
            }

            _vignetteBrush?.Dispose();
            float cx = _width * 0.5f;
            float cy = _height * 0.5f;
            float radius = (float)Math.Sqrt(cx * cx + cy * cy);

            var stops = new CanvasGradientStop[]
            {
                new CanvasGradientStop { Position = 0f, Color = Color.FromArgb(0, 0, 0, 0) },
                new CanvasGradientStop { Position = 0.5f, Color = Color.FromArgb(0, 0, 0, 0) },
                new CanvasGradientStop { Position = 1f, Color = Color.FromArgb(255, 0, 0, 0) }
            };

            _vignetteBrush = new CanvasRadialGradientBrush(
                _device, stops, CanvasEdgeBehavior.Clamp, CanvasAlphaMode.Premultiplied)
            {
                Center = new Vector2(cx, cy),
                RadiusX = radius * 1.2f,
                RadiusY = radius * 1.2f
            };
            _vignetteCachedW = _width;
            _vignetteCachedH = _height;
        }

        private bool TargetMatches(CanvasRenderTarget rt, float w, float h)
        {
            return rt != null &&
                   Math.Abs(rt.Size.Width - w) < 0.5f &&
                   Math.Abs(rt.Size.Height - h) < 0.5f &&
                   Math.Abs(rt.Dpi - _dpi) < 0.1f;
        }

        private void EnsureBuffers(bool needFeedback)
        {
            if (!TargetMatches(_sceneBuffer, _width, _height))
            {
                _sceneBuffer?.Dispose();
                _sceneBuffer = new CanvasRenderTarget(_device, _width, _height, _dpi);
            }
            if (needFeedback && !TargetMatches(_feedbackBuffer, _width, _height))
            {
                _feedbackBuffer?.Dispose();
                _feedbackBuffer = new CanvasRenderTarget(_device, _width, _height, _dpi);
            }
        }

        private void EnsureQuarterBloomBuffers()
        {
            float hw = Math.Max(1f, (float)Math.Floor(_width * 0.5f));
            float hh = Math.Max(1f, (float)Math.Floor(_height * 0.5f));
            if (!TargetMatches(_bloomQuarter, hw, hh))
            {
                _bloomQuarter?.Dispose();
                _bloomQuarter = new CanvasRenderTarget(_device, hw, hh, _dpi);
            }
            if (!TargetMatches(_bloomQuarterBlur, hw, hh))
            {
                _bloomQuarterBlur?.Dispose();
                _bloomQuarterBlur = new CanvasRenderTarget(_device, hw, hh, _dpi);
            }
        }

        private void EnsureTempBuffer()
        {
            if (!TargetMatches(_tempBuffer, _width, _height))
            {
                _tempBuffer?.Dispose();
                _tempBuffer = new CanvasRenderTarget(_device, _width, _height, _dpi);
            }
        }

        private void EnsureRippleBackupBuffer()
        {
            if (!TargetMatches(_rippleBackup, _width, _height))
            {
                _rippleBackup?.Dispose();
                _rippleBackup = new CanvasRenderTarget(_device, _width, _height, _dpi);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _feedbackBuffer?.Dispose(); _sceneBuffer?.Dispose();
            _bloomQuarter?.Dispose(); _bloomQuarterBlur?.Dispose();
            _tempBuffer?.Dispose(); _rippleBackup?.Dispose();
            _noiseBrush?.Dispose(); _noiseTile?.Dispose();
            _scanlineBrush?.Dispose(); _scanlineTile?.Dispose();
            _vignetteBrush?.Dispose();
            _bloomBright?.Dispose(); _bloomBlur?.Dispose();
            _caRedEffect?.Dispose(); _caBlueEffect?.Dispose();
            _nightTintEffect?.Dispose();
            _rippleDisplace?.Dispose(); _rippleBorder?.Dispose();
            _rippleScroll?.Dispose(); _rippleTurb?.Dispose();
            _feedbackBuffer = null; _sceneBuffer = null;
            _bloomQuarter = null; _bloomQuarterBlur = null;
            _tempBuffer = null; _rippleBackup = null;
            _noiseBrush = null; _noiseTile = null;
            _scanlineBrush = null; _scanlineTile = null;
            _vignetteBrush = null;
            _bloomBright = null; _bloomBlur = null;
            _caRedEffect = null; _caBlueEffect = null;
            _nightTintEffect = null;
            _rippleDisplace = null; _rippleBorder = null;
            _rippleScroll = null; _rippleTurb = null;
            _device = null;
        }
    }
}
