using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Windows.UI;

namespace XFiles.Visualizers.Visualizers
{
    /// <summary>
    /// Twin-arm logarithmic galaxy spiral spectrum visualizer.
    /// Renders a genuine expanding golden-angle dual-arm spiral with 64 radiant
    /// outward-pointing spectrum bars, peak-hold starlight tips, counter-harmonic
    /// ribbon, concentric orbital guide rings, and drifting cosmic frequency sparks.
    /// Zero per-frame heap allocations.
    /// </summary>
    public sealed class SpiralSpectrumVisualizer : IAudioVisualizer
    {
        public string Name => "Spiral Spectrum";
        public string Id => "spiral-spectrum";

        private CanvasDevice _device;
        private float _width, _height, _time;
        private float _spinAngle;

        private const int BarCount = 64;
        private readonly float[] _bars = new float[BarCount];
        private readonly float[] _peaks = new float[BarCount];
        private readonly float[] _smoothBands = new float[AudioData.BandCount];
        private float _smoothBass, _smoothMid, _smoothTreble, _smoothBeat;
        private float _beatPulse;

        // Cached backdrop radial gradient brush
        private CanvasRadialGradientBrush _bgBrush;
        private float _cachedW, _cachedH;

        // Orbiting spiral sparks
        private const int SparkCount = 48;
        private readonly float[] _sparkT = new float[SparkCount];
        private readonly float[] _sparkSpeed = new float[SparkCount];
        private readonly float[] _sparkArm = new float[SparkCount];
        private readonly float[] _sparkOffset = new float[SparkCount];
        private readonly float[] _sparkSize = new float[SparkCount];
        private readonly Random _rng = new Random(1618);

        public void Initialize(CanvasDevice device)
        {
            _device = device;
            for (int i = 0; i < SparkCount; i++)
            {
                _sparkT[i] = (float)_rng.NextDouble();
                _sparkSpeed[i] = 0.08f + (float)_rng.NextDouble() * 0.16f;
                _sparkArm[i] = (i & 1) == 0 ? 0f : MathF.PI;
                _sparkOffset[i] = ((float)_rng.NextDouble() - 0.5f) * 0.35f;
                _sparkSize[i] = 1.2f + (float)_rng.NextDouble() * 2.2f;
            }
        }

        public void Resize(float width, float height)
        {
            _width = width;
            _height = height;
        }

        public void Dispose()
        {
            _bgBrush?.Dispose();
            _bgBrush = null;
            _device = null;
        }

        private void EnsureBrush()
        {
            if (_device == null || _width <= 0 || _height <= 0) return;
            if (_bgBrush != null && MathF.Abs(_cachedW - _width) < 1f && MathF.Abs(_cachedH - _height) < 1f)
                return;
            _bgBrush?.Dispose();
            _cachedW = _width;
            _cachedH = _height;
            float r = MathF.Max(_width, _height) * 0.65f;
            _bgBrush = new CanvasRadialGradientBrush(_device, new[]
            {
                new CanvasGradientStop { Position = 0.0f, Color = Color.FromArgb(255, 16, 10, 34) },
                new CanvasGradientStop { Position = 0.5f, Color = Color.FromArgb(255, 6, 5, 18) },
                new CanvasGradientStop { Position = 1.0f, Color = Color.FromArgb(255, 2, 2, 7) }
            })
            {
                Center = new Vector2(_width * 0.5f, _height * 0.5f),
                RadiusX = r,
                RadiusY = r
            };
        }

        public void Update(AudioData data, TimeSpan elapsed)
        {
            float dt = Math.Clamp((float)elapsed.TotalSeconds, 0.001f, 0.05f);
            _time += dt;

            if (data.BandLevels == null || data.BandLevels.Length == 0) return;
            int n = data.BandLevels.Length;

            float bass = 0, mid = 0, treble = 0;
            int bEnd = Math.Min(6, n);
            int mStart = Math.Min(8, n), mEnd = Math.Min(18, n);
            int tStart = Math.Min(18, n), tEnd = Math.Min(28, n);
            for (int i = 0; i < bEnd; i++) bass += data.BandLevels[i];
            bass /= Math.Max(1, bEnd);
            for (int i = mStart; i < mEnd; i++) mid += data.BandLevels[i];
            mid /= Math.Max(1, mEnd - mStart);
            for (int i = tStart; i < tEnd; i++) treble += data.BandLevels[i];
            treble /= Math.Max(1, tEnd - tStart);

            _smoothBass += (bass - _smoothBass) * 0.24f;
            _smoothMid += (mid - _smoothMid) * 0.24f;
            _smoothTreble += (treble - _smoothTreble) * 0.24f;
            _smoothBeat += (data.Beat - _smoothBeat) * 0.35f;
            _beatPulse = Math.Max(_beatPulse * MathF.Pow(0.06f, dt), data.Beat);

            int bc = Math.Min(AudioData.BandCount, n);
            for (int i = 0; i < bc; i++)
                _smoothBands[i] += (data.BandLevels[i] - _smoothBands[i]) * 0.28f;

            // Interpolate 32 FFT bands smoothly into 64 spiral bars (inner = bass, outer = treble)
            for (int i = 0; i < BarCount; i++)
            {
                float fIdx = (i / (float)(BarCount - 1)) * (bc - 1);
                int i0 = (int)fIdx;
                int i1 = Math.Min(bc - 1, i0 + 1);
                float frac = fIdx - i0;
                float target = _smoothBands[i0] * (1f - frac) + _smoothBands[i1] * frac;
                // Gentle high-frequency presence lift so outer spiral arms dance vividly
                target = Math.Clamp(target * (0.95f + 0.55f * (i / (float)BarCount)), 0f, 1.3f);

                float rate = target > _bars[i] ? 0.50f : 0.16f;
                _bars[i] += (target - _bars[i]) * rate;

                if (_bars[i] > _peaks[i]) _peaks[i] = _bars[i];
                else _peaks[i] = MathF.Max(_bars[i], _peaks[i] - dt * 0.65f);
            }

            _spinAngle += (0.42f + _smoothBass * 0.85f + _beatPulse * 0.6f) * dt;

            for (int i = 0; i < SparkCount; i++)
            {
                _sparkT[i] += _sparkSpeed[i] * (0.8f + _smoothMid * 1.4f + _beatPulse * 0.9f) * dt;
                if (_sparkT[i] > 1.0f) _sparkT[i] -= 1.0f;
            }
        }

        public void Draw(CanvasDrawingSession ds)
        {
            if (_device == null || _width <= 0 || _height <= 0) return;

            EnsureBrush();
            if (_bgBrush != null) ds.FillRectangle(0, 0, _width, _height, _bgBrush);
            else ds.Clear(Color.FromArgb(255, 3, 3, 10));

            float cx = _width * 0.5f;
            float cy = _height * 0.5f;
            float minDim = MathF.Min(_width, _height);
            float rMin = minDim * (0.055f + _beatPulse * 0.012f);
            float rMax = minDim * 0.43f;
            const float Turns = 2.85f;
            float totalAngle = Turns * MathF.PI * 2f;
            var stroke = AudioVisualizerBase.RoundCapStroke;

            // 1. Subtle concentric orbital rings
            for (int ring = 1; ring <= 4; ring++)
            {
                float rr = rMin + (ring / 4f) * (rMax - rMin);
                byte a = (byte)(14 + _smoothBass * 16);
                ds.DrawCircle(cx, cy, rr, Color.FromArgb(a, 110, 145, 220), 1.0f);
            }

            // 2. Twin counter-arm harmonic ribbon (180 deg offset — gives galaxy double-helix symmetry)
            DrawArmRibbon(ds, cx, cy, rMin, rMax, totalAngle, MathF.PI, hueOffset: 0.48f, alphaScale: 0.55f, stroke);

            // 3. Primary spiral spine ribbon
            DrawArmRibbon(ds, cx, cy, rMin, rMax, totalAngle, 0f, hueOffset: 0.0f, alphaScale: 0.92f, stroke);

            // 4. 64 radiant spectrum bars jutting outward perpendicular to BOTH spiral arms
            float barMaxLen = minDim * 0.095f;
            for (int arm = 0; arm < 2; arm++)
            {
                float armPhase = arm == 0 ? 0f : MathF.PI;
                float armHueOff = arm == 0 ? 0f : 0.48f;
                float armScale = arm == 0 ? 1.0f : 0.72f;

                for (int i = 0; i < BarCount; i++)
                {
                    float t = i / (float)(BarCount - 1);
                    float level = _bars[i];
                    float peak = _peaks[i];
                    float rBase = rMin + MathF.Pow(t, 1.12f) * (rMax - rMin);
                    float theta = _spinAngle + armPhase + t * totalAngle;
                    float cos = MathF.Cos(theta);
                    float sin = MathF.Sin(theta);

                    float len = (4f + level * barMaxLen * (0.55f + 0.65f * t)) * armScale;
                    float x0 = cx + cos * rBase;
                    float y0 = cy + sin * rBase;
                    float x1 = cx + cos * (rBase + len);
                    float y1 = cy + sin * (rBase + len);

                    float hue = (0.54f + t * 0.46f + armHueOff + _time * 0.045f) % 1f;
                    Color col = HslToRgb(hue, 0.92f, 0.48f + level * 0.28f);
                    float thick = (1.8f + t * 2.4f + level * 2.2f) * armScale;

                    // Soft glow stroke + crisp neon bar
                    byte glowA = (byte)Math.Clamp((32f + level * 70f) * armScale, 15f, 110f);
                    byte mainA = (byte)Math.Clamp((135f + level * 120f) * armScale, 80f, 255f);
                    ds.DrawLine(x0, y0, x1, y1, Color.FromArgb(glowA, col.R, col.G, col.B), thick * 2.6f, stroke);
                    ds.DrawLine(x0, y0, x1, y1, Color.FromArgb(mainA, col.R, col.G, col.B), thick, stroke);

                    // Peak-hold star tip on primary arm
                    if (arm == 0 && peak > 0.06f)
                    {
                        float pLen = (4f + peak * barMaxLen * (0.55f + 0.65f * t)) * armScale + 3.5f;
                        float px = cx + cos * (rBase + pLen);
                        float py = cy + sin * (rBase + pLen);
                        ds.FillCircle(px, py, 1.8f + t * 1.3f, Color.FromArgb(235, 245, 252, 255));
                    }
                }
            }

            // 5. Drifting orbital sparks riding the spiral arms
            for (int i = 0; i < SparkCount; i++)
            {
                float t = _sparkT[i];
                float r = rMin + MathF.Pow(t, 1.12f) * (rMax - rMin);
                float theta = _spinAngle + _sparkArm[i] + t * totalAngle + _sparkOffset[i];
                float sx = cx + MathF.Cos(theta) * r;
                float sy = cy + MathF.Sin(theta) * r;
                float env = MathF.Sin(t * MathF.PI);
                float hue = (0.54f + t * 0.46f + _time * 0.045f) % 1f;
                Color c = HslToRgb(hue, 0.85f, 0.72f);
                byte a = (byte)Math.Clamp(env * (140f + _smoothTreble * 110f), 0f, 245f);
                ds.FillCircle(sx, sy, _sparkSize[i] * (0.8f + _beatPulse * 0.4f), Color.FromArgb(a, c.R, c.G, c.B));
            }

            // 6. Radiant pulsing center vortex core
            float coreR = rMin * (0.95f + _smoothBass * 0.45f + _beatPulse * 0.35f);
            Color coreCol = HslToRgb((0.56f + _time * 0.06f) % 1f, 0.92f, 0.60f);
            ds.FillCircle(cx, cy, coreR * 2.4f, Color.FromArgb(36, coreCol.R, coreCol.G, coreCol.B));
            ds.FillCircle(cx, cy, coreR * 1.45f, Color.FromArgb(95, coreCol.R, coreCol.G, coreCol.B));
            ds.FillCircle(cx, cy, coreR * 0.85f, Color.FromArgb(230, coreCol.R, coreCol.G, coreCol.B));
            ds.FillCircle(cx, cy, coreR * 0.42f, Color.FromArgb(255, 255, 255, 255));
        }

        private void DrawArmRibbon(
            CanvasDrawingSession ds, float cx, float cy, float rMin, float rMax,
            float totalAngle, float armPhase, float hueOffset, float alphaScale,
            Microsoft.Graphics.Canvas.Geometry.CanvasStrokeStyle stroke)
        {
            const int Segs = 96;
            float prevX = 0f, prevY = 0f;
            for (int s = 0; s <= Segs; s++)
            {
                float t = s / (float)Segs;
                int bIdx = Math.Clamp((int)(t * (BarCount - 1)), 0, BarCount - 1);
                float lvl = _bars[bIdx];
                float r = rMin + MathF.Pow(t, 1.12f) * (rMax - rMin) + lvl * 8f;
                float theta = _spinAngle + armPhase + t * totalAngle;
                float x = cx + MathF.Cos(theta) * r;
                float y = cy + MathF.Sin(theta) * r;

                if (s > 0)
                {
                    float hue = (0.54f + t * 0.46f + hueOffset + _time * 0.045f) % 1f;
                    Color c = HslToRgb(hue, 0.90f, 0.55f + lvl * 0.2f);
                    float w = (1.6f + t * 2.2f + lvl * 2.4f) * alphaScale;
                    byte glowA = (byte)Math.Clamp(42f * alphaScale, 10f, 90f);
                    byte lineA = (byte)Math.Clamp((150f + lvl * 105f) * alphaScale, 40f, 255f);
                    ds.DrawLine(prevX, prevY, x, y, Color.FromArgb(glowA, c.R, c.G, c.B), w * 3.2f, stroke);
                    ds.DrawLine(prevX, prevY, x, y, Color.FromArgb(lineA, c.R, c.G, c.B), w, stroke);
                }
                prevX = x;
                prevY = y;
            }
        }

        private static Color HslToRgb(float h, float s, float l)
        {
            h -= MathF.Floor(h);
            float hue = h * 360f;
            float c = (1f - Math.Abs(2f * l - 1f)) * s;
            float x = c * (1f - Math.Abs((hue / 60f) % 2f - 1f));
            float m = l - c / 2f;
            float r, g, b;
            if (hue < 60f) { r = c; g = x; b = 0f; }
            else if (hue < 120f) { r = x; g = c; b = 0f; }
            else if (hue < 180f) { r = 0f; g = c; b = x; }
            else if (hue < 240f) { r = 0f; g = x; b = c; }
            else if (hue < 300f) { r = x; g = 0f; b = c; }
            else { r = c; g = 0f; b = x; }
            return Color.FromArgb(255,
                (byte)Math.Clamp((r + m) * 255f, 0f, 255f),
                (byte)Math.Clamp((g + m) * 255f, 0f, 255f),
                (byte)Math.Clamp((b + m) * 255f, 0f, 255f));
        }

        public void ConfigurePipeline(PostProcessPipeline pipeline)
        {
            pipeline.FeedbackOpacity = 0.48f;
            pipeline.FeedbackZoom = 1.006f;
            pipeline.FeedbackDecay = 0.02f;
            pipeline.BloomEnabled = true;
            pipeline.BloomAmount = 0.42f;
            pipeline.BloomBlur = 7.5f;
            pipeline.BloomThreshold = 0.22f;
            pipeline.VignetteEnabled = true;
            pipeline.VignetteAmount = 0.22f;
        }
    }
}
