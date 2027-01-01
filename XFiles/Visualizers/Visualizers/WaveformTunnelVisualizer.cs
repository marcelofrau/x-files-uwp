using System;
using Microsoft.Graphics.Canvas;
using Windows.UI;

namespace XFiles.Visualizers.Visualizers
{
    public sealed class WaveformTunnelVisualizer : IAudioVisualizer
    {
        public string Name => "Infinite Waveform Tunnel";
        public string Id => "waveform-tunnel";

        private CanvasDevice _device;
        private float _width, _height, _time;

        // Tunnel geometry (precomputed LUTs avoid thousands of Cos/Sin calls per frame)
        private const int RingCount = 24;
        private const int PointsPerRing = 56;
        private const float TunnelMaxZ = 1200f;
        private const float TunnelSpeed = 450f;

        private float _zOffset;
        private readonly float[] _ringCos = new float[PointsPerRing + 1];
        private readonly float[] _ringSin = new float[PointsPerRing + 1];
        private readonly int[] _ringBand = new int[PointsPerRing + 1];

        private struct TunnelParticle
        {
            public float X, Y, Z;
            public float Angle;
            public float Radius;
            public float Speed;
            public float BaseHue;
            public float Size;
        }

        private const int ParticleCount = 180;
        private readonly TunnelParticle[] _particles = new TunnelParticle[ParticleCount];
        private readonly Random _rand = new Random(0x70E1);

        private readonly float[] _smoothBands = new float[AudioData.BandCount];
        private float _smoothBass, _smoothBeat, _smoothTreble;
        private const float AudioSmooth = 0.18f;

        public void Initialize(CanvasDevice device)
        {
            _device = device;
            for (int i = 0; i <= PointsPerRing; i++)
            {
                float a = (float)i / PointsPerRing * MathF.PI * 2f;
                _ringCos[i] = MathF.Cos(a);
                _ringSin[i] = MathF.Sin(a);
                _ringBand[i] = (int)((float)(i % PointsPerRing) / PointsPerRing * AudioData.BandCount) % AudioData.BandCount;
            }
            InitParticles();
        }

        private void InitParticles()
        {
            for (int i = 0; i < ParticleCount; i++)
            {
                float angle = (float)(_rand.NextDouble() * Math.PI * 2);
                float radius = 80f + (float)_rand.NextDouble() * 320f;

                _particles[i] = new TunnelParticle
                {
                    Angle = angle,
                    Radius = radius,
                    X = MathF.Cos(angle) * radius,
                    Y = MathF.Sin(angle) * radius,
                    Z = (float)_rand.NextDouble() * TunnelMaxZ,
                    Speed = 300f + (float)_rand.NextDouble() * 500f,
                    BaseHue = (float)_rand.NextDouble(),
                    Size = 2.0f + (float)_rand.NextDouble() * 3.5f
                };
            }
        }

        public void Update(AudioData data, TimeSpan elapsed)
        {
            if (data.BandLevels == null || data.BandLevels.Length == 0) return;

            _time = data.Time;
            float dt = Math.Clamp((float)elapsed.TotalSeconds, 0.001f, 0.1f);

            float bass = 0, treble = 0;
            int bassBands = Math.Min(4, data.BandLevels.Length);
            for (int i = 0; i < bassBands; i++) bass += data.BandLevels[i];
            bass /= Math.Max(1, bassBands);

            int trebleStart = Math.Max(0, data.BandLevels.Length - 6);
            for (int i = trebleStart; i < data.BandLevels.Length; i++) treble += data.BandLevels[i];
            treble /= Math.Max(1, data.BandLevels.Length - trebleStart);

            _smoothBass += (bass - _smoothBass) * AudioSmooth;
            _smoothTreble += (treble - _smoothTreble) * AudioSmooth;
            _smoothBeat += (data.Beat - _smoothBeat) * 0.35f;

            for (int i = 0; i < Math.Min(AudioData.BandCount, data.BandLevels.Length); i++)
                _smoothBands[i] += (data.BandLevels[i] - _smoothBands[i]) * AudioSmooth;

            // Smoothly accumulate tunnel forward offset (never jerks backward on bass drop)
            float ringSpacing = TunnelMaxZ / RingCount;
            float currentSpeed = TunnelSpeed + _smoothBass * 580f + _smoothBeat * 340f;
            _zOffset = (_zOffset + currentSpeed * dt) % ringSpacing;

            for (int i = 0; i < ParticleCount; i++)
            {
                _particles[i].Z -= (_particles[i].Speed + currentSpeed * 0.5f) * dt;
                _particles[i].Angle += (0.4f + _smoothBass * 0.8f) * dt;
                _particles[i].X = MathF.Cos(_particles[i].Angle) * _particles[i].Radius;
                _particles[i].Y = MathF.Sin(_particles[i].Angle) * _particles[i].Radius;

                if (_particles[i].Z <= 10f)
                {
                    _particles[i].Z += TunnelMaxZ;
                    _particles[i].Angle = (float)(_rand.NextDouble() * Math.PI * 2);
                    _particles[i].Radius = 70f + (float)_rand.NextDouble() * 320f;
                }
            }
        }

        public void Draw(CanvasDrawingSession ds)
        {
            if (_device == null || _width <= 0 || _height <= 0) return;

            ds.Clear(Color.FromArgb(255, 2, 1, 8));

            float cx = _width * 0.5f;
            float cy = _height * 0.5f;
            float fov = Math.Min(_width, _height) * 0.65f;

            DrawTunnelRings(ds, cx, cy, fov);
            DrawTunnelParticles(ds, cx, cy, fov);
        }

        private void DrawTunnelRings(CanvasDrawingSession ds, float cx, float cy, float fov)
        {
            float ringSpacing = TunnelMaxZ / RingCount;
            float baseRadius = 210f + _smoothBass * 45f;

            for (int r = RingCount - 1; r >= 0; r--)
            {
                float z = (r + 1) * ringSpacing - _zOffset;
                if (z <= 12f) continue;

                float invZ = 1.0f / z;
                float fog = Math.Clamp(1.0f - (z / TunnelMaxZ), 0.05f, 1.0f);
                float ringRotation = _time * 0.6f + z * 0.003f;
                float cosRot = MathF.Cos(ringRotation);
                float sinRot = MathF.Sin(ringRotation);

                float ringRadius = baseRadius + MathF.Sin(z * 0.01f - _time * 3f) * 20f;
                float hue = (0.55f + (z / TunnelMaxZ) * 0.35f + _time * 0.05f) % 1.0f;
                Color ringColor = HslToRgb(hue, 0.90f, (0.35f + _smoothBeat * 0.25f) * fog);
                Color glowColor = Color.FromArgb((byte)Math.Clamp(110f * fog, 0f, 255f), ringColor.R, ringColor.G, ringColor.B);
                float lineThickness = Math.Max(1.0f, (3.2f * fov * invZ) * fog);
                float scale = fov * invZ;

                float prevX = 0f, prevY = 0f;
                for (int i = 0; i <= PointsPerRing; i++)
                {
                    float ca = _ringCos[i] * cosRot - _ringSin[i] * sinRot;
                    float sa = _ringSin[i] * cosRot + _ringCos[i] * sinRot;
                    float angle = (float)i / PointsPerRing * MathF.PI * 2f + ringRotation;
                    float waveDeform = MathF.Sin(angle * 8f + _time * 4f) * 12f * _smoothTreble;
                    float rDist = ringRadius + waveDeform + _smoothBands[_ringBand[i]] * 70f;

                    float px = cx + ca * rDist * scale;
                    float py = cy + sa * rDist * scale;
                    if (i > 0)
                        ds.DrawLine(prevX, prevY, px, py, ringColor, lineThickness);
                    prevX = px;
                    prevY = py;
                }

                if (r < RingCount - 1)
                {
                    float nextScale = fov / (z + ringSpacing);
                    float connThick = Math.Max(0.8f, lineThickness * 0.5f);
                    for (int step = 0; step < PointsPerRing; step += 7)
                    {
                        float ca = _ringCos[step] * cosRot - _ringSin[step] * sinRot;
                        float sa = _ringSin[step] * cosRot + _ringCos[step] * sinRot;
                        float rDist = ringRadius + _smoothBands[_ringBand[step]] * 70f;

                        ds.DrawLine(
                            cx + ca * rDist * scale, cy + sa * rDist * scale,
                            cx + ca * rDist * nextScale, cy + sa * rDist * nextScale,
                            glowColor, connThick);
                    }
                }
            }
        }

        private void DrawTunnelParticles(CanvasDrawingSession ds, float cx, float cy, float fov)
        {
            for (int i = 0; i < ParticleCount; i++)
            {
                var p = _particles[i];
                if (p.Z <= 10f) continue;

                float invZ = 1.0f / p.Z;
                float fog = Math.Clamp(1.0f - (p.Z / TunnelMaxZ), 0.0f, 1.0f);
                float sx = cx + (p.X * fov * invZ);
                float sy = cy + (p.Y * fov * invZ);

                if (sx > 0 && sx < _width && sy > 0 && sy < _height)
                {
                    float pSize = Math.Max(1.0f, (p.Size * fov * invZ) * (1.0f + _smoothBass));
                    float hue = (p.BaseHue + _time * 0.1f + _smoothBeat * 0.2f) % 1.0f;
                    Color pColor = HslToRgb(hue, 1.0f, 0.6f * fog);
                    ds.FillCircle(sx, sy, pSize, pColor);
                }
            }
        }

        public void Resize(float width, float height) { _width = width; _height = height; }
        public void Dispose() { _device = null; }

        private static Color HslToRgb(float h, float s, float l)
        {
            h -= MathF.Floor(h); float hue = h * 360f;
            float c = (1f - MathF.Abs(2f * l - 1f)) * s;
            float x = c * (1f - MathF.Abs((hue / 60f) % 2f - 1f));
            float m = l - c / 2f;
            float r, g, b;
            if (hue < 60) { r = c; g = x; b = 0; }
            else if (hue < 120) { r = x; g = c; b = 0; }
            else if (hue < 180) { r = 0; g = c; b = x; }
            else if (hue < 240) { r = 0; g = x; b = c; }
            else if (hue < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }
            return Color.FromArgb(255,
                (byte)Math.Clamp((r + m) * 255f, 0f, 255f),
                (byte)Math.Clamp((g + m) * 255f, 0f, 255f),
                (byte)Math.Clamp((b + m) * 255f, 0f, 255f));
        }

        public void ConfigurePipeline(PostProcessPipeline pipeline)
        {
            pipeline.FeedbackOpacity = 0.58f;
            pipeline.FeedbackZoom = 1.008f;
            pipeline.BloomAmount = 0.65f;
            pipeline.BloomBlur = 6.5f;
            pipeline.BloomThreshold = 0.12f;
        }
    }
}
