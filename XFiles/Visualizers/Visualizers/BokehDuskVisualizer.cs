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
    /// Photographic twilight bokeh visualizer inspired by elegant-blur/bokeh-dusk:
    /// rich dusk sky gradient, sinking warm sun glow, softly defocused layered hill
    /// silhouettes with warm city haze along the ridge, and ~470 additive optical
    /// bokeh discs across 3 depth tiers (distant hillside city lights, mid-ground
    /// defocused orbs, huge foreground aperture discs) with baked chromatic fringe
    /// and bright lens-rim rings. Audio drives gentle pan kick, twinkle, and bokeh swell.
    /// </summary>
    public sealed class BokehDuskVisualizer : IAudioVisualizer
    {
        public string Name => "Bokeh Dusk";
        public string Id => "bokeh-dusk";

        private const float Span = 1.4f;
        private const float Tau = MathF.PI * 2f;
        private const int FarCount = 340;
        private const int MidCount = 68;
        private const int NearCount = 22;
        private const int TotalDiscs = FarCount + MidCount + NearCount;
        private const int PaletteCount = 5;
        private const int SpriteSize = 96;
        private const float AudioSmooth = 0.22f;

        private struct Disc
        {
            public float X, Y, Z;
            public float Intensity;
            public int ColorIdx;
            public float TwinkleSpeed;
            public float Phase;
            public int SpriteVariant; // 0 = round, 1 = soft hex
            public float Angle;
            public int BandIdx;
        }

        private readonly Disc[] _discs = new Disc[TotalDiscs];
        private readonly float[] _smoothBands = new float[26];
        private readonly float[] _vuLevels = new float[24];
        private readonly float[] _vuPeaks = new float[24];
        private float _smoothBass, _smoothMid, _smoothTreble, _smoothBeat;
        private float _time;
        private float _pan;
        private float _width, _height;
        private float _dpi = 96f;

        private CanvasDevice _device;
        private CanvasLinearGradientBrush _skyBrush;
        private float _skyBrushH;
        private CanvasRadialGradientBrush _sunBrush;
        private CanvasRadialGradientBrush _hazeBrush;
        // Pre-baked optical bokeh sprites: [PaletteCount * 2] (5 colors x round/hex with chromatic fringe)
        private readonly CanvasBitmap[] _bokehSprites = new CanvasBitmap[PaletteCount * 2];
        // Pre-baked horizontally tiling hill strip (defocused once via GaussianBlurEffect)
        private CanvasRenderTarget _hillFarStrip;
        private CanvasRenderTarget _hillNearStrip;
        private float _hillStripW, _hillStripH, _hillStripDpi;

        private readonly object _resLock = new object();

        private static readonly (float r, float g, float b)[] PaletteRgb =
        {
            (1.00f, 0.62f, 0.26f), // warm amber
            (1.00f, 0.85f, 0.62f), // soft gold
            (1.00f, 0.42f, 0.40f), // coral red
            (0.45f, 0.75f, 1.00f), // sky blue
            (0.75f, 0.55f, 1.00f)  // twilight violet
        };

        public void Initialize(CanvasDevice device)
        {
            _device = device;
            InitDiscs();
        }

        private void InitDiscs()
        {
            var rng = new Mulberry32(0xD05Cu);
            int idx = 0;

            // Distant hillside city lights (ride the near ridge)
            for (int i = 0; i < FarCount; i++, idx++)
            {
                float x = rng.Next() * Span;
                float z = rng.Next() * 0.12f;
                float yUp = Ridge(x, 1f) - 0.018f - MathF.Pow(rng.Next(), 2.2f) * 0.25f;
                _discs[idx] = new Disc
                {
                    X = x,
                    Y = 1f - yUp, // convert Y-up to Win2D Y-down
                    Z = z,
                    Intensity = 0.70f + rng.Next() * 0.70f,
                    ColorIdx = PickPalette(rng.Next() * 0.8f),
                    TwinkleSpeed = 0.4f + rng.Next() * 1.6f,
                    Phase = rng.Next(),
                    SpriteVariant = rng.Next() < 0.5f ? 0 : 1,
                    Angle = rng.Next() * 1.047f,
                    BandIdx = 12 + (i % 14)
                };
            }

            // Mid-ground defocused orbs
            for (int i = 0; i < MidCount; i++, idx++)
            {
                float x = rng.Next() * Span;
                float z = 0.30f + rng.Next() * 0.30f;
                float yUp = 0.02f + rng.Next() * 0.44f;
                _discs[idx] = new Disc
                {
                    X = x,
                    Y = 1f - yUp,
                    Z = z,
                    Intensity = 0.18f + rng.Next() * 0.16f,
                    ColorIdx = PickPalette(rng.Next()),
                    TwinkleSpeed = 0.30f,
                    Phase = rng.Next(),
                    SpriteVariant = rng.Next() < 0.45f ? 0 : 1,
                    Angle = rng.Next() * 1.047f,
                    BandIdx = 4 + (i % 12)
                };
            }

            // Huge foreground lens orbs
            for (int i = 0; i < NearCount; i++, idx++)
            {
                float x = rng.Next() * Span;
                float z = 0.65f + rng.Next() * 0.35f;
                float yUp = rng.Next() * 0.95f;
                _discs[idx] = new Disc
                {
                    X = x,
                    Y = 1f - yUp,
                    Z = z,
                    Intensity = 0.06f + rng.Next() * 0.07f,
                    ColorIdx = PickPalette(rng.Next()),
                    TwinkleSpeed = 0.20f,
                    Phase = rng.Next(),
                    SpriteVariant = 1,
                    Angle = rng.Next() * 1.047f,
                    BandIdx = i % 6
                };
            }
        }

        private static int PickPalette(float k)
        {
            if (k < 0.45f) return 0;
            if (k < 0.65f) return 1;
            if (k < 0.80f) return 2;
            if (k < 0.92f) return 3;
            return 4;
        }

        private static float Ridge(float x, float k)
        {
            float a = Tau * x / Span;
            return 0.30f + k * (0.035f * MathF.Sin(a * 2f + 1f) + 0.02f * MathF.Sin(a * 5f + 2f) + 0.01f * MathF.Sin(a * 11f));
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
                    if (v > _vuLevels[i]) _vuLevels[i] += (v - _vuLevels[i]) * 0.52f;
                    else _vuLevels[i] = Math.Max(0f, _vuLevels[i] - dt * 1.35f);

                    if (_vuLevels[i] >= _vuPeaks[i]) _vuPeaks[i] = _vuLevels[i];
                    else _vuPeaks[i] = Math.Max(_vuLevels[i], _vuPeaks[i] - dt * 0.34f);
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
                _smoothBeat += (data.Beat - _smoothBeat) * 0.35f;
            }

            // Gentle photographic camera pan accelerated subtly by bass
            float panSpeed = 0.0038f * (1f + _smoothBass * 1.1f);
            _pan += panSpeed * dt;
            if (_pan > Span * 100f) _pan -= Span * 100f;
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

                DrawSkyAndSun(ds);
                DrawDefocusedHills(ds);
                DrawDisguisedBokehVu(ds);
                DrawBokehDiscs(ds);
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
                _sunBrush?.Dispose(); _sunBrush = null;
                _hazeBrush?.Dispose(); _hazeBrush = null;
                _hillFarStrip?.Dispose(); _hillFarStrip = null;
                _hillNearStrip?.Dispose(); _hillNearStrip = null;
                for (int i = 0; i < _bokehSprites.Length; i++)
                {
                    _bokehSprites[i]?.Dispose();
                    _bokehSprites[i] = null;
                }
                _device = null;
            }
        }

        public void ConfigurePipeline(PostProcessPipeline pipeline)
        {
            pipeline.FeedbackOpacity = 0.06f;
            pipeline.FeedbackZoom = 1.0002f;
            pipeline.BloomEnabled = true;
            pipeline.BloomAmount = 0.28f;
            pipeline.BloomBlur = 5.5f;
            pipeline.BloomThreshold = 0.22f;
            pipeline.VignetteEnabled = true;
            pipeline.VignetteAmount = 0.38f;
            pipeline.NoiseGrainEnabled = true;
            pipeline.NoiseGrainAmount = 0.03f;
            pipeline.NightTintEnabled = false;
            pipeline.WaterRippleEnabled = false;
        }

        private void EnsureResources()
        {
            if (_skyBrush == null || MathF.Abs(_skyBrushH - _height) > 0.5f)
            {
                _skyBrush?.Dispose();
                var stops = new CanvasGradientStop[]
                {
                    new CanvasGradientStop { Position = 0.00f, Color = Color.FromArgb(255, 3, 6, 22) },
                    new CanvasGradientStop { Position = 0.36f, Color = Color.FromArgb(255, 31, 18, 54) },
                    new CanvasGradientStop { Position = 0.60f, Color = Color.FromArgb(255, 128, 56, 56) },
                    new CanvasGradientStop { Position = 0.72f, Color = Color.FromArgb(255, 235, 128, 77) },
                    new CanvasGradientStop { Position = 1.00f, Color = Color.FromArgb(255, 18, 12, 28) }
                };
                _skyBrush = new CanvasLinearGradientBrush(_device, stops)
                {
                    StartPoint = new Vector2(0, 0),
                    EndPoint = new Vector2(0, _height)
                };
                _skyBrushH = _height;
            }

            if (_sunBrush == null)
            {
                var stops = new CanvasGradientStop[]
                {
                    new CanvasGradientStop { Position = 0.00f, Color = Color.FromArgb(145, 255, 130, 62) },
                    new CanvasGradientStop { Position = 0.45f, Color = Color.FromArgb(60, 255, 105, 48) },
                    new CanvasGradientStop { Position = 1.00f, Color = Color.FromArgb(0, 255, 90, 40) }
                };
                _sunBrush = new CanvasRadialGradientBrush(_device, stops, CanvasEdgeBehavior.Clamp, CanvasAlphaMode.Premultiplied);
            }

            if (_hazeBrush == null)
            {
                var stops = new CanvasGradientStop[]
                {
                    new CanvasGradientStop { Position = 0.00f, Color = Color.FromArgb(55, 255, 130, 66) },
                    new CanvasGradientStop { Position = 1.00f, Color = Color.FromArgb(0, 255, 128, 64) }
                };
                _hazeBrush = new CanvasRadialGradientBrush(_device, stops, CanvasEdgeBehavior.Clamp, CanvasAlphaMode.Premultiplied);
            }

            EnsureBokehSprites();
            EnsureHillStrips();
        }

        private void EnsureBokehSprites()
        {
            if (_bokehSprites[0] != null) return;

            byte[] buf = new byte[SpriteSize * SpriteSize * 4];
            for (int c = 0; c < PaletteCount; c++)
            {
                var col = PaletteRgb[c];
                for (int variant = 0; variant < 2; variant++)
                {
                    float hexAmt = variant == 0 ? 0.18f : 0.62f;
                    BakeBokehSprite(buf, col.r, col.g, col.b, hexAmt);
                    _bokehSprites[c * 2 + variant] = CanvasBitmap.CreateFromBytes(
                        _device, buf, SpriteSize, SpriteSize, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96f);
                }
            }
        }

        /// <summary>
        /// Renders an optical bokeh aperture disc with authentic chromatic fringe
        /// (red slightly wider, blue slightly tighter) and bright outer lens ring.
        /// Stored as premultiplied BGRA ready for additive compositing.
        /// </summary>
        private static void BakeBokehSprite(byte[] dst, float cr, float cg, float cb, float hexAmt)
        {
            float half = SpriteSize * 0.5f;
            float invHalf = 1f / half;
            const float soft = 0.14f;

            int o = 0;
            for (int y = 0; y < SpriteSize; y++)
            {
                float py = ((y + 0.5f) * invHalf - 1f) * 1.12f;
                for (int x = 0; x < SpriteSize; x++)
                {
                    float px = ((x + 0.5f) * invHalf - 1f) * 1.12f;
                    float qx = MathF.Abs(px), qy = MathF.Abs(py);
                    float hex = Math.Max(qx * 0.8660254f + qy * 0.5f, qy) * 1.05f;
                    float rad = MathF.Sqrt(px * px + py * py);
                    float s = rad + (hex - rad) * hexAmt;

                    // Chromatic fringe: red slightly larger, blue slightly smaller
                    float mr = SmoothStep(1f, 1f - soft, s * 0.972f);
                    float mg = SmoothStep(1f, 1f - soft, s);
                    float mb = SmoothStep(1f, 1f - soft, s * 1.032f);

                    float body = 0.72f + 0.38f * SmoothStep(0.55f, 0.97f, s) + 0.025f * MathF.Sin(s * 26f);

                    float r = Math.Clamp(cr * mr * body, 0f, 1f);
                    float g = Math.Clamp(cg * mg * body, 0f, 1f);
                    float b = Math.Clamp(cb * mb * body, 0f, 1f);
                    float a = Math.Max(mr, Math.Max(mg, mb));

                    // Additive premultiplied BGRA
                    dst[o++] = (byte)(b * 255f);
                    dst[o++] = (byte)(g * 255f);
                    dst[o++] = (byte)(r * 255f);
                    dst[o++] = (byte)(a * 255f);
                }
            }
        }

        private void EnsureHillStrips()
        {
            float stripW = MathF.Max(64f, _width * Span);
            float stripH = MathF.Max(64f, _height * 0.55f);
            if (_hillFarStrip != null &&
                MathF.Abs(_hillStripW - stripW) < 1f &&
                MathF.Abs(_hillStripH - stripH) < 1f &&
                MathF.Abs(_hillStripDpi - _dpi) < 0.1f)
            {
                return;
            }

            _hillFarStrip?.Dispose();
            _hillNearStrip?.Dispose();
            _hillStripW = stripW;
            _hillStripH = stripH;
            _hillStripDpi = _dpi;

            _hillFarStrip = BakeHillStrip(stripW, stripH, isNear: false);
            _hillNearStrip = BakeHillStrip(stripW, stripH, isNear: true);
        }

        private CanvasRenderTarget BakeHillStrip(float stripW, float stripH, bool isNear)
        {
            var raw = new CanvasRenderTarget(_device, stripW, stripH, _dpi);
            var blurred = new CanvasRenderTarget(_device, stripW, stripH, _dpi);
            try
            {
                using (var sds = raw.CreateDrawingSession())
                {
                    sds.Clear(Colors.Transparent);
                    using (var pb = new CanvasPathBuilder(_device))
                    {
                        const int segs = 128;
                        pb.BeginFigure(0f, stripH);
                        for (int i = 0; i <= segs; i++)
                        {
                            float u = i / (float)segs;
                            float xWorld = u * Span;
                            float yUp = isNear
                                ? Ridge(xWorld, 1.0f)
                                : Ridge(xWorld * 0.8f + 0.3f, 0.7f) + 0.035f;
                            // Convert full-screen Y-up into strip-local Y (strip covers bottom 55% of screen)
                            float screenY = (1f - yUp) * _height;
                            float localY = screenY - (_height - stripH);
                            pb.AddLine(u * stripW, localY);
                        }
                        pb.AddLine(stripW, stripH);
                        pb.EndFigure(CanvasFigureLoop.Closed);
                        using (var geom = CanvasGeometry.CreatePath(pb))
                        {
                            Color hillCol = isNear
                                ? Color.FromArgb(255, 11, 9, 22)
                                : Color.FromArgb(218, 51, 26, 46);
                            sds.FillGeometry(geom, hillCol);
                        }
                    }
                }

                // Soft photographic lens defocus on the hill edge
                using (var blur = new GaussianBlurEffect
                {
                    Source = raw,
                    BlurAmount = isNear ? Math.Max(8f, _height * 0.018f) : Math.Max(5f, _height * 0.010f),
                    BorderMode = EffectBorderMode.Hard,
                    Optimization = EffectOptimization.Speed
                })
                using (var bds = blurred.CreateDrawingSession())
                {
                    bds.Clear(Colors.Transparent);
                    bds.DrawImage(blur);
                }
            }
            finally
            {
                raw.Dispose();
            }
            return blurred;
        }

        private void DrawSkyAndSun(CanvasDrawingSession ds)
        {
            ds.FillRectangle(0, 0, _width, _height, _skyBrush);

            // Warm sinking sun glow right of center
            float sunX = _width * 0.68f;
            float sunY = _height * 0.70f;
            float sunR = _height * (0.42f + _smoothBass * 0.08f + _smoothBeat * 0.04f);
            _sunBrush.Center = new Vector2(sunX, sunY);
            _sunBrush.RadiusX = sunR * 1.35f;
            _sunBrush.RadiusY = sunR;
            _sunBrush.Opacity = Math.Clamp(0.82f + _smoothBass * 0.25f + _smoothBeat * 0.15f, 0f, 1f);
            ds.FillEllipse(sunX, sunY, sunR * 1.35f, sunR, _sunBrush);
        }

        private void DrawDefocusedHills(CanvasDrawingSession ds)
        {
            float topY = _height - _hillStripH;

            // Far hazy hill
            if (_hillFarStrip != null)
            {
                float offF = ModF(_pan * 0.35f, Span) * _width;
                ds.DrawImage(_hillFarStrip, new Vector2(-offF, topY));
                ds.DrawImage(_hillFarStrip, new Vector2(-offF + _hillStripW, topY));
            }

            // Warm city haze hugging the near ridge
            float hazeY = _height * 0.70f;
            _hazeBrush.Center = new Vector2(_width * 0.5f, hazeY);
            _hazeBrush.RadiusX = _width * 0.70f;
            _hazeBrush.RadiusY = _height * 0.09f;
            _hazeBrush.Opacity = Math.Clamp(0.55f + _smoothBass * 0.35f + _smoothMid * 0.2f, 0f, 1f);
            ds.FillEllipse(_width * 0.5f, hazeY, _width * 0.70f, _height * 0.09f, _hazeBrush);

            // Near dark defocused hill
            if (_hillNearStrip != null)
            {
                float offN = ModF(_pan + 0.2f, Span) * _width;
                ds.DrawImage(_hillNearStrip, new Vector2(-offN, topY));
                ds.DrawImage(_hillNearStrip, new Vector2(-offN + _hillStripW, topY));
            }
        }

        /// <summary>
        /// Subtle 24-band disguised VU equalizer woven into the twilight valley
        /// as soft vertical columns of out-of-focus bokeh orbs + peak-hold glow.
        /// </summary>
        private void DrawDisguisedBokehVu(CanvasDrawingSession ds)
        {
            var srcRect = new Rect(0, 0, SpriteSize, SpriteSize);
            const int cols = 24;
            const int maxDots = 9;
            float marginX = _width * 0.06f;
            float usableW = _width - marginX * 2f;
            float colStep = usableW / cols;
            float baseY = _height * 0.965f;
            float maxBarH = _height * 0.25f;
            float orbR = Math.Clamp(colStep * 0.34f, 5f, 18f);

            for (int c = 0; c < cols; c++)
            {
                float lvl = _vuLevels[c];
                float peak = _vuPeaks[c];
                if (peak < 0.03f) continue;

                float cx = marginX + (c + 0.5f) * colStep;
                // Warm amber/gold at bass -> coral mid -> sky/violet on treble
                int palIdx = c < 8 ? 0 : c < 14 ? 1 : c < 19 ? 2 : c < 22 ? 3 : 4;
                var sprite = _bokehSprites[palIdx * 2];
                if (sprite == null) continue;

                int litDots = (int)MathF.Floor(lvl * maxDots);
                for (int s = 0; s < litDots; s++)
                {
                    float frac = (s + 0.5f) / maxDots;
                    float cy = baseY - frac * maxBarH;
                    float a = (0.11f + 0.16f * frac) * (0.85f + lvl * 0.35f);
                    float r = orbR * (0.85f + 0.25f * frac);
                    ds.DrawImage(sprite,
                        new Rect(cx - r, cy - r, r * 2f, r * 2f),
                        srcRect, a, CanvasImageInterpolation.Linear, CanvasComposite.Add);
                }

                // Soft peak-hold bokeh orb hovering at the crest
                if (peak > 0.10f)
                {
                    float py = baseY - peak * maxBarH;
                    float pr = orbR * 0.95f;
                    var peakSprite = _bokehSprites[1 * 2]; // soft gold glint
                    if (peakSprite != null)
                    {
                        ds.DrawImage(peakSprite,
                            new Rect(cx - pr, py - pr, pr * 2f, pr * 2f),
                            srcRect, 0.26f, CanvasImageInterpolation.Linear, CanvasComposite.Add);
                    }
                }
            }
        }

        private void DrawBokehDiscs(CanvasDrawingSession ds)
        {
            var prevTransform = ds.Transform;
            var srcRect = new Rect(0, 0, SpriteSize, SpriteSize);

            for (int i = 0; i < TotalDiscs; i++)
            {
                ref readonly Disc d = ref _discs[i];
                float z = d.Z;
                float band = _smoothBands[d.BandIdx];

                float xNorm = ModF(d.X - _pan * (1f + Math.Max(z - 0.15f, 0f) * 1.6f), Span) - 0.2f;
                float cx = xNorm * _width;
                float baseR = (0.0065f + (0.11f - 0.0065f) * z * z) * _height;
                float r = baseR * (1f + band * (0.18f + z * 0.22f) + _smoothBeat * z * 0.08f);

                if (cx + r < -8f || cx - r > _width + 8f) continue;

                float yFloat = (d.Y - 0.012f * z * MathF.Sin(_time * 0.18f + d.X * 31f)) * _height;
                float twinkle = (0.55f + 0.45f * MathF.Sin(_time * d.TwinkleSpeed + d.Phase * Tau));
                float tw = twinkle + (1f - twinkle) * z;
                float audioBoost = 0.85f + band * (0.55f + (1f - z) * 0.45f) + _smoothBeat * 0.18f;
                float opacity = Math.Clamp(d.Intensity * tw * audioBoost, 0.01f, 1.0f);

                var sprite = _bokehSprites[d.ColorIdx * 2 + d.SpriteVariant];
                if (sprite == null) continue;

                float drawR = r * 1.12f;
                if (d.SpriteVariant == 1 && r > 10f)
                {
                    ds.Transform = Matrix3x2.CreateRotation(d.Angle, new Vector2(cx, yFloat)) * prevTransform;
                    ds.DrawImage(sprite,
                        new Rect(cx - drawR, yFloat - drawR, drawR * 2f, drawR * 2f),
                        srcRect, opacity, CanvasImageInterpolation.Linear, CanvasComposite.Add);
                    ds.Transform = prevTransform;
                }
                else
                {
                    ds.DrawImage(sprite,
                        new Rect(cx - drawR, yFloat - drawR, drawR * 2f, drawR * 2f),
                        srcRect, opacity, CanvasImageInterpolation.Linear, CanvasComposite.Add);
                }
            }
            ds.Transform = prevTransform;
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
