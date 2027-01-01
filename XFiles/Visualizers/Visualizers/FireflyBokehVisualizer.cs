using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace XFiles.Visualizers.Visualizers
{
    /// <summary>
    /// Atmospheric twilight meadow visualizer inspired by elegant-blur/firefly-bokeh:
    /// dusk sky with warm horizon glow, gently undulating emerald-to-violet aurora
    /// curtain, soft twinkling stars, blurred distant treeline, twilight meadow with
    /// rim-lit grass ridge, wandering fireflies with persistence-of-vision glow trails,
    /// swaying out-of-focus foreground grass blades, and drifting near-lens bokeh discs.
    /// Audio animates the aurora, firefly pulse/energy, breeze sway, and bokeh swell.
    /// </summary>
    public sealed class FireflyBokehVisualizer : IAudioVisualizer
    {
        public string Name => "Firefly Bokeh";
        public string Id => "firefly-bokeh";

        private const int StarCount = 72;
        private const int FireflyCount = 68;
        private const int TrailLen = 11;
        private const int BokehCount = 26;
        private const int SpriteSize = 96;
        private const float AudioSmooth = 0.22f;

        private struct Star { public float X, Y, Size, Phase, Speed; }

        private struct Firefly
        {
            public float BaseX, BaseY;
            public float FreqX1, FreqX2, FreqY1, FreqY2;
            public float PhaseA, PhaseB, BlinkSpeed, BlinkPhase;
            public float Depth; // 0 = far, 1 = near
            public int ColorVariant; // 0 = lime-gold, 1 = warm-gold
            public int BandIdx;
            public float CurX, CurY, CurAlpha;
        }

        private struct BokehOrb
        {
            public float X, Y, Radius, Phase, BlinkSpeed, Alpha;
            public int ColorVariant;
            public int BandIdx;
        }

        private readonly Star[] _stars = new Star[StarCount];
        private readonly Firefly[] _flies = new Firefly[FireflyCount];
        private readonly float[] _trailX = new float[FireflyCount * TrailLen];
        private readonly float[] _trailY = new float[FireflyCount * TrailLen];
        private readonly float[] _trailA = new float[FireflyCount * TrailLen];
        private int _trailHead;
        private bool _trailsSeeded;

        private readonly BokehOrb[] _bokeh = new BokehOrb[BokehCount];
        private readonly float[] _smoothBands = new float[26];
        private readonly float[] _vuLevels = new float[24];
        private readonly float[] _vuPeaks = new float[24];
        private float _smoothBass, _smoothMid, _smoothTreble, _smoothBeat;
        private float _time;
        private float _flyClock;
        private float _width, _height;
        private float _dpi = 96f;

        private CanvasDevice _device;
        private CanvasLinearGradientBrush _skyBrush;
        private CanvasRadialGradientBrush _horizonGlowBrush;
        private CanvasLinearGradientBrush _meadowBrush;
        private CanvasLinearGradientBrush _auroraBrush;
        private float _cachedBgH;

        private CanvasBitmap _glowLime;
        private CanvasBitmap _glowGold;
        private CanvasBitmap _bokehLime;
        private CanvasBitmap _bokehGold;
        private CanvasRenderTarget _treeBackdrop;
        private CanvasRenderTarget _fgGrassSprite;
        private float _bgW, _bgH, _bgDpi;

        private readonly object _resLock = new object();

        public void Initialize(CanvasDevice device)
        {
            _device = device;
            InitEntities();
        }

        private void InitEntities()
        {
            var rng = new Mulberry32(0xF1F1E5u);

            for (int i = 0; i < StarCount; i++)
            {
                _stars[i] = new Star
                {
                    X = rng.Next(),
                    Y = 0.03f + rng.Next() * 0.40f,
                    Size = 1.2f + rng.Next() * 2.0f,
                    Phase = rng.Next() * MathF.PI * 2f,
                    Speed = 0.5f + rng.Next() * 1.1f
                };
            }

            for (int i = 0; i < FireflyCount; i++)
            {
                // Lower on screen (larger Y) = nearer = larger
                float y = 0.48f + rng.Next() * 0.46f;
                float depth = Math.Clamp((y - 0.46f) / 0.48f, 0f, 1f);
                _flies[i] = new Firefly
                {
                    BaseX = 0.04f + rng.Next() * 0.92f,
                    BaseY = y,
                    FreqX1 = 0.14f + rng.Next() * 0.12f,
                    FreqX2 = 0.90f + rng.Next() * 0.55f,
                    FreqY1 = 0.11f + rng.Next() * 0.10f,
                    FreqY2 = 1.05f + rng.Next() * 0.45f,
                    PhaseA = rng.Next() * 40f,
                    PhaseB = rng.Next() * 25f,
                    BlinkSpeed = 0.45f + rng.Next() * 0.45f,
                    BlinkPhase = rng.Next() * 60f,
                    Depth = depth,
                    ColorVariant = rng.Next() < 0.55f ? 0 : 1,
                    BandIdx = 6 + (i % 18)
                };
            }

            for (int i = 0; i < BokehCount; i++)
            {
                _bokeh[i] = new BokehOrb
                {
                    X = rng.Next() * 1.3f,
                    Y = 0.20f + rng.Next() * 0.78f,
                    Radius = 0.045f + rng.Next() * 0.065f,
                    Phase = rng.Next() * 50f,
                    BlinkSpeed = 0.20f + rng.Next() * 0.18f,
                    Alpha = 0.055f + rng.Next() * 0.075f,
                    ColorVariant = rng.Next() < 0.5f ? 0 : 1,
                    BandIdx = i % 10
                };
            }
        }

        public void Update(AudioData data, TimeSpan elapsed)
        {
            float dt = (float)elapsed.TotalSeconds;
            if (dt <= 0f || dt > 0.25f) dt = 0.016f;
            _time += dt;

            if (data.BandLevels != null && data.BandLevels.Length > 0)
            {
                int n = data.BandLevels.Length;
                for (int i = 0; i < 26 && i < n; i++)
                    _smoothBands[i] += (data.BandLevels[i] - _smoothBands[i]) * AudioSmooth;

                for (int i = 0; i < 24 && i < n; i++)
                {
                    float v = Math.Clamp(data.BandLevels[i] * 1.25f, 0f, 1f);
                    if (v > _vuLevels[i]) _vuLevels[i] += (v - _vuLevels[i]) * 0.50f;
                    else _vuLevels[i] = Math.Max(0f, _vuLevels[i] - dt * 1.30f);

                    if (_vuLevels[i] >= _vuPeaks[i]) _vuPeaks[i] = _vuLevels[i];
                    else _vuPeaks[i] = Math.Max(_vuLevels[i], _vuPeaks[i] - dt * 0.32f);
                }

                float bass = 0f, mid = 0f, treble = 0f;
                int b6 = Math.Clamp(n, 0, 6);
                int m6 = Math.Clamp(n - 10, 0, 6);
                int t6 = Math.Clamp(n - 20, 0, 6);
                for (int i = 0; i < b6; i++) bass += data.BandLevels[i];
                for (int i = 10; i < 10 + m6; i++) mid += data.BandLevels[i];
                for (int i = 20; i < 20 + t6; i++) treble += data.BandLevels[i];
                bass /= Math.Max(1, b6);
                mid /= Math.Max(1, m6);
                treble /= Math.Max(1, t6);

                _smoothBass += (bass - _smoothBass) * AudioSmooth;
                _smoothMid += (mid - _smoothMid) * AudioSmooth;
                _smoothTreble += (treble - _smoothTreble) * AudioSmooth;
                _smoothBeat += (data.Beat - _smoothBeat) * 0.36f;
            }

            _flyClock += dt * (1f + _smoothMid * 0.55f + _smoothBeat * 0.35f);
            float t = _flyClock;

            _trailHead = (_trailHead + 1) % TrailLen;
            for (int i = 0; i < FireflyCount; i++)
            {
                ref Firefly f = ref _flies[i];
                float band = _smoothBands[f.BandIdx];
                float wanderX = 0.048f * MathF.Sin(t * f.FreqX1 + f.PhaseA) + 0.012f * MathF.Sin(t * f.FreqX2 + f.PhaseB);
                float wanderY = 0.042f * MathF.Cos(t * f.FreqY1 + f.PhaseB) + 0.010f * MathF.Cos(t * f.FreqY2 + f.PhaseA);

                float x = f.BaseX + wanderX * (0.85f + f.Depth * 0.45f);
                float y = f.BaseY + wanderY * (0.85f + f.Depth * 0.45f);

                float blink = 0.12f + 0.88f * SmoothStep(-0.30f, 0.88f, MathF.Sin(_time * f.BlinkSpeed + f.BlinkPhase));
                float alpha = Math.Clamp(blink * (0.72f + band * 0.70f + _smoothBeat * 0.25f), 0.05f, 1f);

                f.CurX = x;
                f.CurY = y;
                f.CurAlpha = alpha;

                if (!_trailsSeeded)
                {
                    int row = i * TrailLen;
                    for (int k = 0; k < TrailLen; k++)
                    {
                        _trailX[row + k] = x;
                        _trailY[row + k] = y;
                        _trailA[row + k] = alpha;
                    }
                }
                else
                {
                    int slot = i * TrailLen + _trailHead;
                    _trailX[slot] = x;
                    _trailY[slot] = y;
                    _trailA[slot] = alpha;
                }
            }
            _trailsSeeded = true;
        }

        public void Draw(CanvasDrawingSession ds)
        {
            if (_device == null || _width <= 0f || _height <= 0f) return;

            if (ds.Dpi > 0f && MathF.Abs(ds.Dpi - _dpi) > 0.1f)
                _dpi = ds.Dpi;

            lock (_resLock)
            {
                if (_device == null) return;
                EnsureResources();

                DrawSkyAndAurora(ds);
                DrawStars(ds);
                if (_treeBackdrop != null) ds.DrawImage(_treeBackdrop);
                DrawDisguisedMeadowVu(ds);
                DrawFireflies(ds);
                DrawForegroundGrass(ds);
                DrawNearLensBokeh(ds);
            }
        }

        public void Resize(float width, float height)
        {
            _width = width;
            _height = height;
        }

        public void Dispose()
        {
            lock (_resLock)
            {
                _skyBrush?.Dispose(); _skyBrush = null;
                _horizonGlowBrush?.Dispose(); _horizonGlowBrush = null;
                _meadowBrush?.Dispose(); _meadowBrush = null;
                _auroraBrush?.Dispose(); _auroraBrush = null;
                _glowLime?.Dispose(); _glowLime = null;
                _glowGold?.Dispose(); _glowGold = null;
                _bokehLime?.Dispose(); _bokehLime = null;
                _bokehGold?.Dispose(); _bokehGold = null;
                _treeBackdrop?.Dispose(); _treeBackdrop = null;
                _fgGrassSprite?.Dispose(); _fgGrassSprite = null;
                _device = null;
            }
        }

        public void ConfigurePipeline(PostProcessPipeline pipeline)
        {
            pipeline.FeedbackOpacity = 0f; // Trails are drawn cleanly per-firefly
            pipeline.FeedbackZoom = 1f;
            pipeline.BloomEnabled = true;
            pipeline.BloomAmount = 0.45f;
            pipeline.BloomBlur = 5.0f;
            pipeline.BloomThreshold = 0.18f;
            pipeline.VignetteEnabled = true;
            pipeline.VignetteAmount = 0.36f;
            pipeline.NoiseGrainEnabled = true;
            pipeline.NoiseGrainAmount = 0.028f;
            pipeline.NightTintEnabled = false;
            pipeline.WaterRippleEnabled = false;
        }

        private void EnsureResources()
        {
            if (_skyBrush == null || MathF.Abs(_cachedBgH - _height) > 0.5f)
            {
                _skyBrush?.Dispose();
                var skyStops = new CanvasGradientStop[]
                {
                    new CanvasGradientStop { Position = 0.00f, Color = Color.FromArgb(255, 5, 8, 23) },
                    new CanvasGradientStop { Position = 0.38f, Color = Color.FromArgb(255, 16, 22, 46) },
                    new CanvasGradientStop { Position = 0.58f, Color = Color.FromArgb(255, 76, 51, 61) },
                    new CanvasGradientStop { Position = 1.00f, Color = Color.FromArgb(255, 8, 13, 18) }
                };
                _skyBrush = new CanvasLinearGradientBrush(_device, skyStops)
                {
                    StartPoint = new Vector2(0, 0),
                    EndPoint = new Vector2(0, _height)
                };

                _meadowBrush?.Dispose();
                var mStops = new CanvasGradientStop[]
                {
                    new CanvasGradientStop { Position = 0f, Color = Color.FromArgb(255, 12, 19, 22) },
                    new CanvasGradientStop { Position = 1f, Color = Color.FromArgb(255, 4, 7, 9) }
                };
                _meadowBrush = new CanvasLinearGradientBrush(_device, mStops)
                {
                    StartPoint = new Vector2(0, _height * 0.60f),
                    EndPoint = new Vector2(0, _height)
                };

                _auroraBrush?.Dispose();
                var aStops = new CanvasGradientStop[]
                {
                    new CanvasGradientStop { Position = 0.00f, Color = Color.FromArgb(0, 82, 51, 140) },
                    new CanvasGradientStop { Position = 0.30f, Color = Color.FromArgb(105, 82, 51, 140) },
                    new CanvasGradientStop { Position = 0.62f, Color = Color.FromArgb(150, 26, 140, 102) },
                    new CanvasGradientStop { Position = 1.00f, Color = Color.FromArgb(0, 26, 140, 102) }
                };
                _auroraBrush = new CanvasLinearGradientBrush(_device, aStops)
                {
                    StartPoint = new Vector2(0, _height * 0.14f),
                    EndPoint = new Vector2(0, _height * 0.44f)
                };

                _cachedBgH = _height;
            }

            if (_horizonGlowBrush == null)
            {
                var hStops = new CanvasGradientStop[]
                {
                    new CanvasGradientStop { Position = 0f, Color = Color.FromArgb(115, 138, 72, 34) },
                    new CanvasGradientStop { Position = 1f, Color = Color.FromArgb(0, 128, 66, 30) }
                };
                _horizonGlowBrush = new CanvasRadialGradientBrush(_device, hStops, CanvasEdgeBehavior.Clamp, CanvasAlphaMode.Premultiplied);
            }

            EnsureSprites();
            EnsureSceneLayers();
        }

        private void EnsureSprites()
        {
            if (_glowLime != null) return;
            byte[] buf = new byte[SpriteSize * SpriteSize * 4];

            BakeFireflyGlow(buf, 0.80f, 1.00f, 0.40f);
            _glowLime = CanvasBitmap.CreateFromBytes(_device, buf, SpriteSize, SpriteSize, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96f);

            BakeFireflyGlow(buf, 1.00f, 0.85f, 0.40f);
            _glowGold = CanvasBitmap.CreateFromBytes(_device, buf, SpriteSize, SpriteSize, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96f);

            BakeBokehDisc(buf, 0.75f, 1.00f, 0.45f);
            _bokehLime = CanvasBitmap.CreateFromBytes(_device, buf, SpriteSize, SpriteSize, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96f);

            BakeBokehDisc(buf, 1.00f, 0.78f, 0.42f);
            _bokehGold = CanvasBitmap.CreateFromBytes(_device, buf, SpriteSize, SpriteSize, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96f);
        }

        private static void BakeFireflyGlow(byte[] dst, float cr, float cg, float cb)
        {
            float half = SpriteSize * 0.5f;
            int o = 0;
            for (int y = 0; y < SpriteSize; y++)
            {
                float dy = (y + 0.5f - half) / half;
                for (int x = 0; x < SpriteSize; x++)
                {
                    float dx = (x + 0.5f - half) / half;
                    float d = MathF.Sqrt(dx * dx + dy * dy);
                    float core = MathF.Exp(-d * d * 28f);
                    float halo = MathF.Exp(-d * 4.5f) * 0.42f * SmoothStep(1.0f, 0.70f, d);
                    float v = Math.Clamp(core + halo, 0f, 1f);
                    // Hot white-tinted center fading to firefly tint
                    float r = Math.Clamp((cr + (1f - cr) * core * 0.65f) * v, 0f, 1f);
                    float g = Math.Clamp((cg + (1f - cg) * core * 0.65f) * v, 0f, 1f);
                    float b = Math.Clamp((cb + (1f - cb) * core * 0.65f) * v, 0f, 1f);
                    dst[o++] = (byte)(b * 255f);
                    dst[o++] = (byte)(g * 255f);
                    dst[o++] = (byte)(r * 255f);
                    dst[o++] = (byte)(v * 255f);
                }
            }
        }

        private static void BakeBokehDisc(byte[] dst, float cr, float cg, float cb)
        {
            float half = SpriteSize * 0.5f;
            int o = 0;
            for (int y = 0; y < SpriteSize; y++)
            {
                float dy = (y + 0.5f - half) / half;
                for (int x = 0; x < SpriteSize; x++)
                {
                    float dx = (x + 0.5f - half) / half;
                    float d = MathF.Sqrt(dx * dx + dy * dy);
                    float disc = SmoothStep(1f, 0.84f, d) * (0.60f + 0.40f * SmoothStep(0.30f, 0.96f, d));
                    dst[o++] = (byte)(Math.Clamp(cb * disc, 0f, 1f) * 255f);
                    dst[o++] = (byte)(Math.Clamp(cg * disc, 0f, 1f) * 255f);
                    dst[o++] = (byte)(Math.Clamp(cr * disc, 0f, 1f) * 255f);
                    dst[o++] = (byte)(Math.Clamp(disc, 0f, 1f) * 255f);
                }
            }
        }

        private void EnsureSceneLayers()
        {
            if (_treeBackdrop != null &&
                MathF.Abs(_bgW - _width) < 1f &&
                MathF.Abs(_bgH - _height) < 1f &&
                MathF.Abs(_bgDpi - _dpi) < 0.1f)
            {
                return;
            }

            _treeBackdrop?.Dispose();
            _fgGrassSprite?.Dispose();
            _bgW = _width;
            _bgH = _height;
            _bgDpi = _dpi;

            // 1. Blurred far treeline + mid twilight meadow with rim light
            var rawTrees = new CanvasRenderTarget(_device, _width, _height, _dpi);
            _treeBackdrop = new CanvasRenderTarget(_device, _width, _height, _dpi);
            try
            {
                using (var sds = rawTrees.CreateDrawingSession())
                {
                    sds.Clear(Colors.Transparent);
                    using (var pb = new CanvasPathBuilder(_device))
                    {
                        const int segs = 160;
                        pb.BeginFigure(0f, _height);
                        for (int i = 0; i <= segs; i++)
                        {
                            float u = i / (float)segs;
                            float px = (u - 0.5f) * (_width / Math.Max(1f, _height));
                            float canopy = 0.53f
                                - 0.068f * Fbm1D(px * 2.6f + 3f)
                                - 0.036f * MathF.Pow(Fbm1D(px * 11f + 7f), 2f);
                            pb.AddLine(u * _width, canopy * _height);
                        }
                        pb.AddLine(_width, _height);
                        pb.EndFigure(CanvasFigureLoop.Closed);
                        using (var geom = CanvasGeometry.CreatePath(pb))
                            sds.FillGeometry(geom, Color.FromArgb(255, 8, 10, 19));
                    }
                }

                using (var blur = new GaussianBlurEffect
                {
                    Source = rawTrees,
                    BlurAmount = Math.Max(4f, _height * 0.008f),
                    BorderMode = EffectBorderMode.Hard,
                    Optimization = EffectOptimization.Speed
                })
                using (var bds = _treeBackdrop.CreateDrawingSession())
                {
                    bds.Clear(Colors.Transparent);
                    bds.DrawImage(blur);

                    // Mid meadow ridge on top of blurred treeline
                    using (var pb = new CanvasPathBuilder(_device))
                    {
                        const int segs = 180;
                        pb.BeginFigure(0f, _height);
                        for (int i = 0; i <= segs; i++)
                        {
                            float u = i / (float)segs;
                            float px = (u - 0.5f) * (_width / Math.Max(1f, _height));
                            float n = HashNoise1D(px * 70f);
                            float y = (0.63f - 0.035f * MathF.Sin(px * 1.3f + 0.5f) - 0.011f * n * n) * _height;
                            pb.AddLine(u * _width, y);
                        }
                        pb.AddLine(_width, _height);
                        pb.EndFigure(CanvasFigureLoop.Closed);
                        using (var geom = CanvasGeometry.CreatePath(pb))
                        {
                            bds.FillGeometry(geom, _meadowBrush);
                            bds.DrawGeometry(geom, Color.FromArgb(40, 120, 96, 70), 1.5f);
                        }
                    }
                }
            }
            finally
            {
                rawTrees.Dispose();
            }

            // 2. Very out-of-focus foreground swaying grass blades (extra width so horizontal sway never clips)
            float fgW = _width * 1.12f;
            float fgH = _height * 0.42f;
            var rawGrass = new CanvasRenderTarget(_device, fgW, fgH, _dpi);
            _fgGrassSprite = new CanvasRenderTarget(_device, fgW, fgH, _dpi);
            try
            {
                using (var gds = rawGrass.CreateDrawingSession())
                {
                    gds.Clear(Colors.Transparent);
                    using (var pb = new CanvasPathBuilder(_device))
                    {
                        const int segs = 220;
                        pb.BeginFigure(0f, fgH);
                        for (int i = 0; i <= segs; i++)
                        {
                            float u = i / (float)segs;
                            float x = (u - 0.5f) * (fgW / Math.Max(1f, _height));
                            float b1 = MathF.Pow(Math.Max(0f, MathF.Sin(x * 6.3f + 1f)), 14f);
                            float b2 = MathF.Pow(Math.Max(0f, MathF.Sin(x * 11.7f + 2f)), 18f);
                            float b3 = MathF.Pow(Math.Max(0f, MathF.Sin(x * 17.9f + 4f)), 22f);
                            float bladeH = (0.04f + 0.04f * MathF.Sin(x * 2.1f) + 0.26f * b1 + 0.18f * b2 + 0.12f * b3) * _height;
                            pb.AddLine(u * fgW, fgH - bladeH);
                        }
                        pb.AddLine(fgW, fgH);
                        pb.EndFigure(CanvasFigureLoop.Closed);
                        using (var geom = CanvasGeometry.CreatePath(pb))
                            gds.FillGeometry(geom, Color.FromArgb(245, 2, 3, 4));
                    }
                }
                using (var blur = new GaussianBlurEffect
                {
                    Source = rawGrass,
                    BlurAmount = Math.Max(10f, _height * 0.018f),
                    BorderMode = EffectBorderMode.Hard,
                    Optimization = EffectOptimization.Speed
                })
                using (var bds = _fgGrassSprite.CreateDrawingSession())
                {
                    bds.Clear(Colors.Transparent);
                    bds.DrawImage(blur);
                }
            }
            finally
            {
                rawGrass.Dispose();
            }
        }

        private void DrawSkyAndAurora(CanvasDrawingSession ds)
        {
            ds.FillRectangle(0, 0, _width, _height, _skyBrush);

            // Warm dusk glow along the horizon
            float hy = _height * 0.56f;
            _horizonGlowBrush.Center = new Vector2(_width * 0.5f, hy);
            _horizonGlowBrush.RadiusX = _width * 0.72f;
            _horizonGlowBrush.RadiusY = _height * (0.14f + _smoothBass * 0.03f);
            _horizonGlowBrush.Opacity = Math.Clamp(0.68f + _smoothBass * 0.25f, 0f, 1f);
            ds.FillEllipse(_width * 0.5f, hy, _width * 0.72f, _height * 0.16f, _horizonGlowBrush);

            // Faint undulating aurora curtain in the upper sky (vertical translucent ribbons)
            const int strips = 48;
            float colW = _width / strips;
            float auroraEnergy = 0.52f + _smoothMid * 0.55f + _smoothBass * 0.25f + _smoothBeat * 0.20f;
            for (int i = 0; i < strips; i++)
            {
                float u = (i + 0.5f) / strips;
                float px = (u - 0.5f) * 1.8f;
                float yCenter = 0.28f - 0.05f * MathF.Sin(px * 1.8f + _time * 0.10f) - 0.025f * MathF.Sin(px * 4.3f - _time * 0.14f);
                float streak = 0.35f + 0.65f * MathF.Pow(0.5f + 0.5f * MathF.Sin(px * 6.5f + _time * 0.18f + MathF.Sin(px * 2.7f - _time * 0.09f)), 1.6f);
                float band = _smoothBands[i * 26 / strips];
                float h = _height * (0.14f + 0.10f * streak + band * 0.07f);
                float yTop = yCenter * _height - h * 0.5f;

                _auroraBrush.StartPoint = new Vector2(0, yTop);
                _auroraBrush.EndPoint = new Vector2(0, yTop + h);
                _auroraBrush.Opacity = Math.Clamp(streak * auroraEnergy * (0.28f + band * 0.35f), 0.02f, 0.75f);
                ds.FillRectangle(i * colW, yTop, colW + 1.2f, h, _auroraBrush);
            }
        }

        private void DrawStars(CanvasDrawingSession ds)
        {
            float trebleBoost = 0.70f + _smoothTreble * 0.45f;
            for (int i = 0; i < StarCount; i++)
            {
                ref readonly Star s = ref _stars[i];
                float tw = 0.55f + 0.45f * MathF.Sin(_time * s.Speed + s.Phase);
                byte a = (byte)Math.Clamp(tw * trebleBoost * 155f, 12f, 220f);
                ds.FillCircle(s.X * _width, s.Y * _height, s.Size * 0.6f, Color.FromArgb(a, 195, 210, 255));
            }
        }

        /// <summary>
        /// Subtle 24-band disguised VU equalizer: soft vertical streams of rising
        /// firefly spores &amp; peak glints drifting up from the twilight meadow ridge.
        /// </summary>
        private void DrawDisguisedMeadowVu(CanvasDrawingSession ds)
        {
            if (_glowLime == null || _glowGold == null) return;
            var srcRect = new Rect(0, 0, SpriteSize, SpriteSize);
            const int cols = 24;
            const int maxDots = 8;
            float marginX = _width * 0.06f;
            float colStep = (_width - marginX * 2f) / cols;
            float baseY = _height * 0.65f;
            float maxBarH = _height * 0.22f;
            float dotR = Math.Clamp(_height * 0.0085f, 4f, 11f);

            for (int c = 0; c < cols; c++)
            {
                float lvl = _vuLevels[c];
                float peak = _vuPeaks[c];
                if (peak < 0.03f) continue;

                float baseX = marginX + (c + 0.5f) * colStep;
                var sprite = (c & 1) == 0 ? _glowLime : _glowGold;

                int lit = (int)MathF.Floor(lvl * maxDots);
                for (int s = 0; s < lit; s++)
                {
                    float frac = (s + 0.5f) / maxDots;
                    // Gentle organic horizontal sway so bars feel like rising firefly wisps
                    float sway = MathF.Sin(_time * 1.6f + c * 0.9f + s * 0.7f) * colStep * 0.14f;
                    float cx = baseX + sway;
                    float cy = baseY - frac * maxBarH;
                    float a = (0.14f + 0.16f * frac) * (0.85f + lvl * 0.3f);
                    float r = dotR * (0.75f + 0.35f * (1f - frac));
                    ds.DrawImage(sprite,
                        new Rect(cx - r, cy - r, r * 2f, r * 2f),
                        srcRect, a, CanvasImageInterpolation.Linear, CanvasComposite.Add);
                }

                if (peak > 0.10f)
                {
                    float swayP = MathF.Sin(_time * 1.9f + c * 1.1f) * colStep * 0.14f;
                    float px = baseX + swayP;
                    float py = baseY - peak * maxBarH;
                    float pr = dotR * 1.15f;
                    ds.DrawImage(_glowGold,
                        new Rect(px - pr, py - pr, pr * 2f, pr * 2f),
                        srcRect, 0.36f, CanvasImageInterpolation.Linear, CanvasComposite.Add);
                }
            }
        }

        private void DrawFireflies(CanvasDrawingSession ds)
        {
            var srcRect = new Rect(0, 0, SpriteSize, SpriteSize);

            for (int i = 0; i < FireflyCount; i++)
            {
                ref readonly Firefly f = ref _flies[i];
                var sprite = f.ColorVariant == 0 ? _glowLime : _glowGold;
                if (sprite == null) continue;

                float baseR = _height * (0.008f + f.Depth * 0.011f);
                int row = i * TrailLen;

                // Draw persistence-of-vision trail oldest -> newest
                for (int age = TrailLen - 1; age >= 1; age--)
                {
                    int slot = (_trailHead - age + TrailLen) % TrailLen;
                    float fade = (1f - age / (float)TrailLen);
                    float a = _trailA[row + slot] * fade * fade * 0.42f;
                    if (a < 0.02f) continue;

                    float tx = _trailX[row + slot] * _width;
                    float ty = _trailY[row + slot] * _height;
                    float tr = baseR * (0.55f + 0.45f * fade);
                    ds.DrawImage(sprite,
                        new Rect(tx - tr, ty - tr, tr * 2f, tr * 2f),
                        srcRect, a, CanvasImageInterpolation.Linear, CanvasComposite.Add);
                }

                // Draw bright firefly core + glow
                float cx = f.CurX * _width;
                float cy = f.CurY * _height;
                float r = baseR * (1f + _smoothBands[f.BandIdx] * 0.35f + _smoothBeat * 0.15f);
                ds.DrawImage(sprite,
                    new Rect(cx - r, cy - r, r * 2f, r * 2f),
                    srcRect, f.CurAlpha, CanvasImageInterpolation.Linear, CanvasComposite.Add);
            }
        }

        private void DrawForegroundGrass(CanvasDrawingSession ds)
        {
            if (_fgGrassSprite == null) return;
            float sway = MathF.Sin(_time * 0.55f) * _width * (0.012f + _smoothBass * 0.008f);
            float x = -_width * 0.06f + sway;
            float y = _height - (float)_fgGrassSprite.Size.Height;
            ds.DrawImage(_fgGrassSprite, new Vector2(x, y));
        }

        private void DrawNearLensBokeh(CanvasDrawingSession ds)
        {
            var srcRect = new Rect(0, 0, SpriteSize, SpriteSize);
            for (int i = 0; i < BokehCount; i++)
            {
                ref readonly BokehOrb b = ref _bokeh[i];
                var sprite = b.ColorVariant == 0 ? _bokehLime : _bokehGold;
                if (sprite == null) continue;

                float band = _smoothBands[b.BandIdx];
                float xNorm = ModF(b.X - _time * 0.0045f + 0.025f * MathF.Sin(_time * 0.08f + b.Phase), 1.3f) - 0.15f;
                float yNorm = b.Y + 0.020f * MathF.Cos(_time * 0.06f + b.Phase * 0.7f);
                float blink = SmoothStep(0.05f, 0.95f, MathF.Sin(_time * b.BlinkSpeed + b.Phase));
                float a = Math.Clamp(b.Alpha * (0.35f + 0.65f * blink) * (0.9f + band * 0.8f + _smoothBeat * 0.3f), 0f, 0.45f);
                if (a < 0.01f) continue;

                float r = b.Radius * _height * (1f + band * 0.18f + _smoothBeat * 0.08f);
                float cx = xNorm * _width;
                float cy = yNorm * _height;
                ds.DrawImage(sprite,
                    new Rect(cx - r, cy - r, r * 2f, r * 2f),
                    srcRect, a, CanvasImageInterpolation.Linear, CanvasComposite.Add);
            }
        }

        private static float HashNoise1D(float x)
        {
            int i = (int)MathF.Floor(x);
            float f = x - i;
            float u = f * f * (3f - 2f * f);
            float a = Hash1(i), b = Hash1(i + 1);
            return a + (b - a) * u;
        }

        private static float Fbm1D(float x)
        {
            float v = 0f, amp = 0.5f, freq = 1f;
            for (int i = 0; i < 4; i++)
            {
                v += amp * HashNoise1D(x * freq + i * 19.7f);
                freq *= 2.02f;
                amp *= 0.5f;
            }
            return v;
        }

        private static float Hash1(int p)
        {
            unchecked
            {
                uint h = (uint)(p * 747796405 + 2891336453);
                h = ((h >> ((int)(h >> 28) + 4)) ^ h) * 277803737u;
                return ((h >> 22) ^ h) * (1f / 4294967296f);
            }
        }

        private static float SmoothStep(float e0, float e1, float x)
        {
            float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private static float ModF(float a, float n) { float r = a % n; return r < 0f ? r + n : r; }

        private struct Mulberry32
        {
            private uint _a;
            public Mulberry32(uint seed) { _a = seed; }
            public float Next()
            {
                unchecked
                {
                    _a += 0x6D2B79F5u;
                    uint t = (_a ^ (_a >> 15)) * (1u | _a);
                    t = (t + ((t ^ (t >> 7)) * (61u | t))) ^ t;
                    return (t ^ (t >> 14)) * (1f / 4294967296f);
                }
            }
        }
    }
}
