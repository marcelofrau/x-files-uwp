using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace XFiles.Visualizers.Visualizers
{
    /// <summary>
    /// Luminous silk-ribbon long-exposure visualizer inspired by elegant-blur/light-trails:
    /// 4 twisting 3D silk ribbons of light (amber gold, rose magenta, electric violet, cyan)
    /// featuring parallel silk threads, glowing edges, blazing edge-on specular glints,
    /// travelling pulses, smooth long-exposure persistence trails, and drifting bokeh dust motes.
    /// Each ribbon is driven by a frequency band group (sub-bass, low-mid, high-mid, treble)
    /// plus real-time spectrum modulation along X.
    /// </summary>
    public sealed class LightTrailsVisualizer : IAudioVisualizer
    {
        public string Name => "Light Trails";
        public string Id => "light-trails";

        private const int RibbonCount = 4;
        private const int Segments = 56;
        private const int ThreadCount = 5;
        private const int DustCount = 46;
        private const int DustSpriteSize = 64;
        private const float AudioSmooth = 0.22f;

        private static readonly (float r, float g, float b)[] RibbonColors =
        {
            (1.00f, 0.70f, 0.36f), // warm amber gold
            (1.00f, 0.36f, 0.52f), // rose magenta
            (0.62f, 0.44f, 1.00f), // electric violet
            (0.32f, 0.82f, 1.00f)  // cyan ice
        };

        private static readonly float[] ThreadOffsets = { -0.86f, -0.44f, 0f, 0.44f, 0.86f };

        private struct DustMote
        {
            public float X, Y, Radius, Phase, Speed, Alpha;
            public int ColorIdx; // 0 = warm peach, 1 = periwinkle
            public int BandIdx;
        }

        private readonly DustMote[] _dust = new DustMote[DustCount];
        private readonly float[] _smoothBands = new float[26];
        private readonly float[] _vuLevels = new float[26];
        private readonly float[] _vuPeaks = new float[26];
        private readonly float[] _ribbonEnergy = new float[RibbonCount];
        private readonly float[] _ribbonY = new float[Segments + 1];
        private readonly float[] _ribbonHw = new float[Segments + 1];
        private readonly float[] _ribbonFace = new float[Segments + 1];
        private readonly float[] _ribbonPulse = new float[Segments + 1];

        private float _smoothBass, _smoothMid, _smoothTreble, _smoothBeat;
        private float _time;
        private float _flowTime;
        private float _width, _height;
        private float _dpi = 96f;

        private CanvasDevice _device;
        private CanvasLinearGradientBrush _bgBrush;
        private CanvasRadialGradientBrush _nebulaBrush;
        private float _bgBrushH;
        private CanvasRenderTarget _trailA;
        private CanvasRenderTarget _trailB;
        private CanvasBitmap _dustWarm;
        private CanvasBitmap _dustCool;
        private CanvasBitmap _glintSprite;
        private ArithmeticCompositeEffect _fadeEffect;

        private readonly object _resLock = new object();

        public void Initialize(CanvasDevice device)
        {
            _device = device;
            InitDust();
        }

        private void InitDust()
        {
            var rng = new Mulberry32(0x11647u);
            for (int i = 0; i < DustCount; i++)
            {
                _dust[i] = new DustMote
                {
                    X = rng.Next() * 1.2f,
                    Y = rng.Next() * 1.2f,
                    Radius = 0.008f + rng.Next() * 0.022f,
                    Phase = rng.Next() * 40f,
                    Speed = 0.25f + rng.Next() * 0.35f,
                    Alpha = 0.04f + rng.Next() * 0.09f,
                    ColorIdx = rng.Next() < 0.5f ? 0 : 1,
                    BandIdx = 10 + (i % 16)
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
                {
                    float raw = data.BandLevels[i];
                    _smoothBands[i] += (raw - _smoothBands[i]) * AudioSmooth;

                    float v = Math.Clamp(raw * 1.25f, 0f, 1f);
                    if (v > _vuLevels[i]) _vuLevels[i] += (v - _vuLevels[i]) * 0.54f;
                    else _vuLevels[i] = Math.Max(0f, _vuLevels[i] - dt * 1.40f);

                    if (_vuLevels[i] >= _vuPeaks[i]) _vuPeaks[i] = _vuLevels[i];
                    else _vuPeaks[i] = Math.Max(_vuLevels[i], _vuPeaks[i] - dt * 0.34f);
                }

                float bass = AvgRange(data.BandLevels, 0, 6);
                float lowMid = AvgRange(data.BandLevels, 6, 12);
                float hiMid = AvgRange(data.BandLevels, 12, 19);
                float treble = AvgRange(data.BandLevels, 19, 26);

                _smoothBass += (bass - _smoothBass) * AudioSmooth;
                _smoothMid += ((lowMid + hiMid) * 0.5f - _smoothMid) * AudioSmooth;
                _smoothTreble += (treble - _smoothTreble) * AudioSmooth;
                _smoothBeat += (data.Beat - _smoothBeat) * 0.38f;

                _ribbonEnergy[0] += (bass - _ribbonEnergy[0]) * 0.26f;
                _ribbonEnergy[1] += (lowMid - _ribbonEnergy[1]) * 0.26f;
                _ribbonEnergy[2] += (hiMid - _ribbonEnergy[2]) * 0.26f;
                _ribbonEnergy[3] += (treble - _ribbonEnergy[3]) * 0.26f;
            }

            float avgE = (_smoothBass + _smoothMid + _smoothTreble) * (1f / 3f);
            _flowTime += dt * (1f + avgE * 0.85f + _smoothBeat * 0.45f);
        }

        private static float AvgRange(float[] arr, int start, int end)
        {
            int s = Math.Clamp(start, 0, arr.Length);
            int e = Math.Clamp(end, s, arr.Length);
            if (e <= s) return 0f;
            float sum = 0f;
            for (int i = s; i < e; i++) sum += arr[i];
            return sum / (e - s);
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

                // 1. Update long-exposure ribbon trail buffer (cached fade effect, zero per-frame alloc)
                float decay = Math.Clamp(0.84f + _smoothBass * 0.06f, 0.78f, 0.91f);
                if (_fadeEffect == null)
                {
                    _fadeEffect = new ArithmeticCompositeEffect
                    {
                        Source2Amount = 0f,
                        MultiplyAmount = 0f,
                        Offset = -0.004f // prevents 8-bit ghost residue
                    };
                }
                _fadeEffect.Source1 = _trailA;
                _fadeEffect.Source2 = _trailA;
                _fadeEffect.Source1Amount = decay;
                using (var tds = _trailB.CreateDrawingSession())
                {
                    tds.Clear(Colors.Transparent);
                    tds.DrawImage(_fadeEffect);
                    DrawRibbons(tds);
                }

                // Swap ping-pong buffers
                var tmp = _trailA;
                _trailA = _trailB;
                _trailB = tmp;

                // 2. Composite deep violet backdrop + subtle disguised silk VU + luminous trails + dust motes
                DrawBackdrop(ds);
                DrawDisguisedRibbonVu(ds);
                ds.DrawImage(_trailA, Vector2.Zero, _trailA.Bounds, 1f, CanvasImageInterpolation.Linear, CanvasComposite.Add);
                DrawDustMotes(ds);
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
                _bgBrush?.Dispose(); _bgBrush = null;
                _nebulaBrush?.Dispose(); _nebulaBrush = null;
                _trailA?.Dispose(); _trailA = null;
                _trailB?.Dispose(); _trailB = null;
                _dustWarm?.Dispose(); _dustWarm = null;
                _dustCool?.Dispose(); _dustCool = null;
                _glintSprite?.Dispose(); _glintSprite = null;
                _fadeEffect?.Dispose(); _fadeEffect = null;
                _device = null;
            }
        }

        public void ConfigurePipeline(PostProcessPipeline pipeline)
        {
            pipeline.FeedbackOpacity = 0f; // Long-exposure persistence is handled cleanly in _trailA/_trailB
            pipeline.FeedbackZoom = 1f;
            pipeline.BloomEnabled = true;
            pipeline.BloomAmount = 0.56f;
            pipeline.BloomBlur = 6.0f;
            pipeline.BloomThreshold = 0.14f;
            pipeline.VignetteEnabled = true;
            pipeline.VignetteAmount = 0.36f;
            pipeline.NoiseGrainEnabled = true;
            pipeline.NoiseGrainAmount = 0.028f;
            pipeline.NightTintEnabled = false;
            pipeline.WaterRippleEnabled = false;
        }

        private void EnsureResources()
        {
            if (_bgBrush == null || MathF.Abs(_bgBrushH - _height) > 0.5f)
            {
                _bgBrush?.Dispose();
                var stops = new CanvasGradientStop[]
                {
                    new CanvasGradientStop { Position = 0f, Color = Color.FromArgb(255, 3, 4, 11) },
                    new CanvasGradientStop { Position = 1f, Color = Color.FromArgb(255, 10, 5, 18) }
                };
                _bgBrush = new CanvasLinearGradientBrush(_device, stops)
                {
                    StartPoint = new Vector2(0, 0),
                    EndPoint = new Vector2(0, _height)
                };
                _bgBrushH = _height;
            }

            if (_nebulaBrush == null)
            {
                var nStops = new CanvasGradientStop[]
                {
                    new CanvasGradientStop { Position = 0f, Color = Color.FromArgb(60, 48, 24, 72) },
                    new CanvasGradientStop { Position = 0.6f, Color = Color.FromArgb(24, 24, 18, 46) },
                    new CanvasGradientStop { Position = 1f, Color = Color.FromArgb(0, 12, 10, 26) }
                };
                _nebulaBrush = new CanvasRadialGradientBrush(_device, nStops, CanvasEdgeBehavior.Clamp, CanvasAlphaMode.Premultiplied);
            }

            if (_dustWarm == null)
            {
                byte[] buf = new byte[DustSpriteSize * DustSpriteSize * 4];
                BakeBokehDust(buf, 1.00f, 0.72f, 0.55f);
                _dustWarm = CanvasBitmap.CreateFromBytes(_device, buf, DustSpriteSize, DustSpriteSize, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96f);

                BakeBokehDust(buf, 0.60f, 0.70f, 1.00f);
                _dustCool = CanvasBitmap.CreateFromBytes(_device, buf, DustSpriteSize, DustSpriteSize, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96f);

                BakeGlintSprite(buf);
                _glintSprite = CanvasBitmap.CreateFromBytes(_device, buf, DustSpriteSize, DustSpriteSize, DirectXPixelFormat.B8G8R8A8UIntNormalized, 96f);
            }

            bool needTrail = _trailA == null
                || MathF.Abs((float)_trailA.Size.Width - _width) > 0.5f
                || MathF.Abs((float)_trailA.Size.Height - _height) > 0.5f
                || MathF.Abs(_trailA.Dpi - _dpi) > 0.1f;

            if (needTrail)
            {
                _trailA?.Dispose();
                _trailB?.Dispose();
                _trailA = new CanvasRenderTarget(_device, _width, _height, _dpi);
                _trailB = new CanvasRenderTarget(_device, _width, _height, _dpi);
                using (var ds = _trailA.CreateDrawingSession()) ds.Clear(Colors.Transparent);
                using (var ds = _trailB.CreateDrawingSession()) ds.Clear(Colors.Transparent);
            }
        }

        private static void BakeBokehDust(byte[] dst, float cr, float cg, float cb)
        {
            float half = DustSpriteSize * 0.5f;
            int o = 0;
            for (int y = 0; y < DustSpriteSize; y++)
            {
                float dy = (y + 0.5f - half) / half;
                for (int x = 0; x < DustSpriteSize; x++)
                {
                    float dx = (x + 0.5f - half) / half;
                    float d = MathF.Sqrt(dx * dx + dy * dy);
                    float disc = SmoothStep(1f, 0.80f, d) * (0.55f + 0.45f * SmoothStep(0.38f, 0.94f, d));
                    dst[o++] = (byte)(Math.Clamp(cb * disc, 0f, 1f) * 255f);
                    dst[o++] = (byte)(Math.Clamp(cg * disc, 0f, 1f) * 255f);
                    dst[o++] = (byte)(Math.Clamp(cr * disc, 0f, 1f) * 255f);
                    dst[o++] = (byte)(Math.Clamp(disc, 0f, 1f) * 255f);
                }
            }
        }

        private static void BakeGlintSprite(byte[] dst)
        {
            float half = DustSpriteSize * 0.5f;
            int o = 0;
            for (int y = 0; y < DustSpriteSize; y++)
            {
                float dy = (y + 0.5f - half) / half;
                for (int x = 0; x < DustSpriteSize; x++)
                {
                    float dx = (x + 0.5f - half) / half;
                    float d = MathF.Sqrt(dx * dx + dy * dy);
                    float core = MathF.Exp(-d * d * 18f);
                    float streak = MathF.Exp(-MathF.Abs(dy) * 14f) * MathF.Exp(-dx * dx * 4.5f) * 0.65f;
                    float v = Math.Clamp(core + streak, 0f, 1f) * SmoothStep(1f, 0.72f, d);
                    byte b = (byte)(v * 255f);
                    dst[o++] = b; dst[o++] = b; dst[o++] = b; dst[o++] = b;
                }
            }
        }

        private void DrawBackdrop(CanvasDrawingSession ds)
        {
            ds.FillRectangle(0, 0, _width, _height, _bgBrush);

            float cx = _width * 0.5f + MathF.Sin(_time * 0.08f) * _width * 0.05f;
            float cy = _height * 0.5f;
            float rx = _width * (0.58f + _smoothBass * 0.08f);
            float ry = _height * (0.34f + _smoothMid * 0.06f);
            _nebulaBrush.Center = new Vector2(cx, cy);
            _nebulaBrush.RadiusX = rx;
            _nebulaBrush.RadiusY = ry;
            _nebulaBrush.Opacity = Math.Clamp(0.85f + _smoothBass * 0.35f, 0f, 1f);
            ds.FillEllipse(cx, cy, rx, ry, _nebulaBrush);
        }

        private void DrawRibbons(CanvasDrawingSession ds)
        {
            float aspect = _width / Math.Max(1f, _height);
            float t = _flowTime;
            var glintSrc = new Rect(0, 0, DustSpriteSize, DustSpriteSize);

            for (int ri = 0; ri < RibbonCount; ri++)
            {
                float fi = ri;
                float ph = fi * 2.399f;
                float rEnergy = _ribbonEnergy[ri];
                var col = RibbonColors[ri];
                byte cr = (byte)(col.r * 255f);
                byte cg = (byte)(col.g * 255f);
                byte cb = (byte)(col.b * 255f);

                float ampScale = 1f + rEnergy * 0.55f + _smoothBeat * 0.14f;

                // Evaluate ribbon centerline, twist width, face orientation, and travelling pulses
                for (int s = 0; s <= Segments; s++)
                {
                    float u = s / (float)Segments;
                    float qx = (u - 0.5f) * aspect;

                    // Subtle FFT modulation mapped smoothly along the ribbon
                    int bandIdx = Math.Clamp((int)(u * 25f), 0, 25);
                    float fftLift = _smoothBands[bandIdx] * 0.055f * MathF.Sin(qx * 3.1f + ph);

                    float yc = (fi - 1.5f) * 0.11f
                        + (0.18f * MathF.Sin(qx * 0.85f + t * 0.23f + ph)
                         + 0.075f * MathF.Sin(qx * 1.9f - t * 0.17f + ph * 1.7f)
                         + 0.035f * MathF.Sin(qx * 3.6f + t * 0.35f + ph * 0.6f)) * ampScale
                        + fftLift;

                    float tw = qx * 1.15f - t * 0.28f + ph * 1.3f;
                    float face = MathF.Abs(MathF.Sin(tw));
                    float hw = (0.004f + (0.048f + rEnergy * 0.022f) * face) * _height;
                    float pulse = 0.32f + 0.68f * MathF.Pow(0.5f + 0.5f * MathF.Sin(qx * 1.45f - t * 0.78f + ph * 2f), 4f);

                    _ribbonY[s] = (0.5f + yc) * _height;
                    _ribbonHw[s] = hw;
                    _ribbonFace[s] = face;
                    _ribbonPulse[s] = pulse;
                }

                // Draw soft halo pass + silk threads + glowing outer edges
                float dx = _width / Segments;
                for (int s = 0; s < Segments; s++)
                {
                    float u = (s + 0.5f) / Segments;
                    float edgeFade = SmoothStep(0f, 0.16f, u) * SmoothStep(1f, 0.84f, u);
                    float fade = 0.14f + 0.86f * edgeFade;

                    float x0 = s * dx;
                    float x1 = (s + 1) * dx;
                    float y0 = _ribbonY[s];
                    float y1 = _ribbonY[s + 1];
                    float hw0 = _ribbonHw[s];
                    float hw1 = _ribbonHw[s + 1];
                    float face = (_ribbonFace[s] + _ribbonFace[s + 1]) * 0.5f;
                    float pulse = (_ribbonPulse[s] + _ribbonPulse[s + 1]) * 0.5f;
                    float intensity = fade * (0.45f + 0.55f * pulse) * (0.80f + rEnergy * 0.65f + _smoothBeat * 0.25f);

                    // Translucent silk body halo
                    byte haloA = (byte)Math.Clamp(intensity * (16f + 22f * face), 2f, 80f);
                    ds.DrawLine(x0, y0, x1, y1, Color.FromArgb(haloA, cr, cg, cb), Math.Max(3f, (hw0 + hw1) * 0.95f), AudioVisualizerBase.RoundCapStroke);

                    // 5 fine parallel silk threads across the twisting ribbon face
                    float facePower = 0.16f + 0.48f * MathF.Pow(face, 0.6f);
                    for (int ti = 0; ti < ThreadCount; ti++)
                    {
                        float off = ThreadOffsets[ti];
                        bool isEdge = ti == 0 || ti == ThreadCount - 1;
                        float strandBoost = isEdge ? 1.45f : 0.78f;
                        byte a = (byte)Math.Clamp(intensity * facePower * strandBoost * 155f, 4f, 225f);
                        float strokeW = isEdge ? 1.8f : 1.15f;
                        ds.DrawLine(x0, y0 + hw0 * off, x1, y1 + hw1 * off,
                            Color.FromArgb(a, cr, cg, cb), strokeW, AudioVisualizerBase.RoundCapStroke);
                    }

                    // Edge-on specular glint when ribbon twists sideways (face -> 0)
                    if (face < 0.16f && _glintSprite != null)
                    {
                        float glint = MathF.Pow(1f - face / 0.16f, 2.2f) * intensity;
                        if (glint > 0.08f)
                        {
                            float gx = (x0 + x1) * 0.5f;
                            float gy = (y0 + y1) * 0.5f;
                            float gr = _height * (0.022f + glint * 0.028f + _smoothBeat * 0.012f);
                            ds.DrawImage(_glintSprite,
                                new Rect(gx - gr * 1.4f, gy - gr, gr * 2.8f, gr * 2f),
                                glintSrc, Math.Clamp(glint * 0.85f, 0f, 1f),
                                CanvasImageInterpolation.Linear, CanvasComposite.Add);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Subtle 26-band disguised equalizer rendered as translucent silk-light
        /// filaments rising softly from the lower horizon in the 4 ribbon hues.
        /// </summary>
        private void DrawDisguisedRibbonVu(CanvasDrawingSession ds)
        {
            const int cols = 26;
            const int segs = 10;
            float marginX = _width * 0.08f;
            float usableW = _width - marginX * 2f;
            float step = usableW / cols;
            float barW = Math.Max(3f, step * 0.42f);
            float baseY = _height * 0.94f;
            float maxH = _height * 0.22f;
            float segStep = maxH / segs;
            float segH = Math.Max(2f, segStep * 0.56f);

            for (int c = 0; c < cols; c++)
            {
                float lvl = _vuLevels[c];
                float peak = _vuPeaks[c];
                if (peak < 0.03f) continue;

                // Blend smoothly across the 4 ribbon colors (amber -> rose -> violet -> cyan)
                float t = c / (float)(cols - 1) * (RibbonCount - 1);
                int idx = Math.Min((int)t, RibbonCount - 2);
                float f = t - idx;
                var c0 = RibbonColors[idx];
                var c1 = RibbonColors[idx + 1];
                byte cr = (byte)((c0.r + (c1.r - c0.r) * f) * 255f);
                byte cg = (byte)((c0.g + (c1.g - c0.g) * f) * 255f);
                byte cb = (byte)((c0.b + (c1.b - c0.b) * f) * 255f);

                float x = marginX + (c + 0.5f) * step - barW * 0.5f;
                int lit = (int)MathF.Floor(lvl * segs);
                for (int s = 0; s < lit; s++)
                {
                    float frac = (s + 1f) / segs;
                    float y = baseY - (s + 1) * segStep;
                    byte a = (byte)Math.Clamp((22f + 46f * frac) * (0.8f + lvl * 0.3f), 10f, 88f);
                    ds.FillRoundedRectangle(x, y, barW, segH, 1.5f, 1.5f, Color.FromArgb(a, cr, cg, cb));
                }

                if (peak > 0.09f)
                {
                    float py = baseY - peak * maxH;
                    ds.FillRoundedRectangle(x, py, barW, segH, 1.5f, 1.5f, Color.FromArgb(95, cr, cg, cb));
                }
            }
        }

        private void DrawDustMotes(CanvasDrawingSession ds)
        {
            var srcRect = new Rect(0, 0, DustSpriteSize, DustSpriteSize);
            for (int i = 0; i < DustCount; i++)
            {
                ref readonly DustMote m = ref _dust[i];
                var sprite = m.ColorIdx == 0 ? _dustWarm : _dustCool;
                if (sprite == null) continue;

                float band = _smoothBands[m.BandIdx];
                float xNorm = ModF(m.X - _time * 0.006f + 0.03f * MathF.Sin(_time * 0.09f + m.Phase), 1.2f) - 0.1f;
                float yNorm = ModF(m.Y - _time * 0.002f + 0.025f * MathF.Cos(_time * 0.07f + m.Phase * 0.7f), 1.2f) - 0.1f;
                float tw = 0.60f + 0.40f * MathF.Sin(_time * m.Speed + m.Phase);
                float a = Math.Clamp(m.Alpha * tw * (0.85f + band * 1.1f + _smoothTreble * 0.4f), 0f, 0.35f);
                if (a < 0.01f) continue;

                float r = m.Radius * _height * (1f + band * 0.25f);
                float cx = xNorm * _width;
                float cy = yNorm * _height;
                ds.DrawImage(sprite,
                    new Rect(cx - r, cy - r, r * 2f, r * 2f),
                    srcRect, a, CanvasImageInterpolation.Linear, CanvasComposite.Add);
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
