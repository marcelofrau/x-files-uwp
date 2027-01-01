using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace XFiles.Visualizers.Visualizers
{
    public sealed class ComancheVisualizer : IAudioVisualizer
    {
        public string Name => "Comanche Terrain";
        public string Id => "comanche-terrain";

        private static readonly Color SkyTop = Color.FromArgb(255, 28, 22, 42);
        private static readonly Color SkyHorizon = Color.FromArgb(255, 255, 150, 118);
        private static readonly Color ColorValley = Color.FromArgb(255, 38, 66, 40);
        private static readonly Color ColorLowland = Color.FromArgb(255, 92, 108, 58);
        private static readonly Color ColorHighland = Color.FromArgb(255, 130, 105, 62);
        private static readonly Color ColorRock = Color.FromArgb(255, 145, 112, 78);
        private static readonly Color ColorSnow = Color.FromArgb(255, 230, 220, 205);

        private const int BufW = 320;
        private const int BufH = 180;
        private const int MaxStepsPerColumn = 58;
        private const float NearZ = 1.2f;
        private const float MaxDistance = 260f;
        private const float StepGrowth = 1.048f;
        private const float BaseStep = 1.4f;
        private const float MaxHeightScale = 42f;
        private const float HoverOffset = 12f;
        private const float HorizonFraction = 0.50f;
        private const float NearBoostRadius = 40f;
        private const float SpikeScale = 10f;
        private const float FovDeg = 75f;
        private const float NoiseScale = 0.045f;

        private CanvasDevice _device;
        private CanvasLinearGradientBrush _skyBrush;
        private float _skyBrushHorizonY;
        private CanvasBitmap _terrainBitmap;
        private readonly byte[] _terrainBytes = new byte[BufW * BufH * 4];
        private float _width, _height, _time;

        private float _camX, _camZ, _camAngle, _camHeight;
        private float _smoothBass, _smoothBeat;
        private float[] _smoothBands;

        private CloudParticle[] _clouds;
        private const int CloudCount = 14;

        private struct CloudParticle
        {
            public float X, Y, W, H, Speed, BaseAlpha;
        }

        public void Initialize(CanvasDevice device) { _device = device; }

        public void Update(AudioData data, TimeSpan elapsed)
        {
            _time = data.Time;
            float dt = Math.Clamp((float)elapsed.TotalSeconds, 0.001f, 0.1f);

            _smoothBeat += (data.Beat - _smoothBeat) * 0.35f;
            int bassBands = Math.Min(6, data.BandLevels.Length);
            float bass = 0f;
            for (int i = 0; i < bassBands; i++) bass += data.BandLevels[i];
            bass /= Math.Max(1, bassBands);
            _smoothBass += (bass - _smoothBass) * 0.2f;

            if (_smoothBands == null || _smoothBands.Length != data.BandLevels.Length)
                _smoothBands = new float[data.BandLevels.Length];
            for (int i = 0; i < data.BandLevels.Length; i++)
                _smoothBands[i] += (data.BandLevels[i] - _smoothBands[i]) * 0.25f;

            float forwardSpeed = 9f + _smoothBass * 15f + _smoothBeat * 9f;
            _camAngle += MathF.Sin(_time * 0.09f) * 0.28f * dt + _smoothBeat * 0.15f * dt;
            _camX += MathF.Cos(_camAngle) * forwardSpeed * dt;
            _camZ += MathF.Sin(_camAngle) * forwardSpeed * dt;

            float groundHeight = FractalHeight(_camX, _camZ);
            float desiredHeight = groundHeight + HoverOffset + _smoothBass * 6f;
            float followRate = 1f - MathF.Exp(-2.4f * dt);
            _camHeight += (desiredHeight - _camHeight) * followRate;

            UpdateClouds(dt);
        }

        public void Draw(CanvasDrawingSession ds)
        {
            if (_device == null || _width <= 0 || _height <= 0) return;
            ds.Clear(SkyTop);
            DrawSky(ds);
            DrawSunGlow(ds);
            DrawTerrain(ds);
            DrawClouds(ds);
        }

        public void Resize(float width, float height) { _width = width; _height = height; }
        public void Dispose()
        {
            _skyBrush?.Dispose();
            _skyBrush = null;
            _terrainBitmap?.Dispose();
            _terrainBitmap = null;
            _device = null;
        }

        private void DrawSky(CanvasDrawingSession ds)
        {
            float horizonY = _height * HorizonFraction;
            if (_skyBrush == null || Math.Abs(_skyBrushHorizonY - horizonY) > 0.5f)
            {
                _skyBrush?.Dispose();
                _skyBrush = new CanvasLinearGradientBrush(_device, SkyTop, SkyHorizon)
                {
                    StartPoint = new Vector2(0, 0),
                    EndPoint = new Vector2(0, horizonY)
                };
                _skyBrushHorizonY = horizonY;
            }
            ds.FillRectangle(0, 0, _width, horizonY, _skyBrush);
            ds.FillRectangle(0, horizonY, _width, _height - horizonY, SkyHorizon);
        }

        private void DrawSunGlow(CanvasDrawingSession ds)
        {
            float cx = _width * 0.5f;
            float cy = _height * 0.5f;
            float r = _height * 0.09f * (1f + _smoothBeat * 0.25f);
            ds.FillEllipse(cx, cy, r * 1.8f, r * 1.8f, Color.FromArgb(40, 255, 200, 140));
            ds.FillEllipse(cx, cy, r, r, Color.FromArgb(220, 255, 225, 180));
        }

        private void InitClouds()
        {
            _clouds = new CloudParticle[CloudCount];
            var rng = new Random(137);
            for (int i = 0; i < CloudCount; i++)
            {
                _clouds[i] = new CloudParticle
                {
                    X = (float)rng.NextDouble() * _width,
                    Y = (float)rng.NextDouble() * _height * 0.32f,
                    W = 40f + (float)rng.NextDouble() * 120f,
                    H = 12f + (float)rng.NextDouble() * 20f,
                    Speed = 6f + (float)rng.NextDouble() * 10f,
                    BaseAlpha = 0.08f + (float)rng.NextDouble() * 0.12f
                };
            }
        }

        private void DrawClouds(CanvasDrawingSession ds)
        {
            if (_clouds == null) return;
            float beatPulse = 1f + _smoothBeat * 0.4f;
            float bandBoost = _smoothBass * 0.3f;
            foreach (var cloud in _clouds)
            {
                float alpha = Math.Min(cloud.BaseAlpha + bandBoost, 0.35f);
                float w = cloud.W * beatPulse;
                float h = cloud.H * beatPulse;
                ds.FillRoundedRectangle(cloud.X - w * 0.5f, cloud.Y - h * 0.5f, w, h, h * 0.5f, h * 0.5f,
                    Color.FromArgb((byte)(alpha * 255f), 220, 225, 235));
            }
        }

        private void UpdateClouds(float dt)
        {
            if (_clouds == null && _width > 0 && _height > 0)
                InitClouds();
            if (_clouds == null) return;
            float wind = 1f + _smoothBass * 0.5f + _smoothBeat * 0.3f;
            for (int i = 0; i < _clouds.Length; i++)
            {
                _clouds[i].X += _clouds[i].Speed * wind * dt;
                if (_clouds[i].X - _clouds[i].W > _width)
                    _clouds[i].X = -_clouds[i].W;
            }
        }

        private unsafe void DrawTerrain(CanvasDrawingSession ds)
        {
            if (_terrainBitmap == null)
            {
                _terrainBitmap = CanvasBitmap.CreateFromBytes(
                    _device, _terrainBytes, BufW, BufH, DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    ds.Dpi > 0f ? ds.Dpi : 96f);
            }

            float horizonY = BufH * HorizonFraction;
            float fovRad = FovDeg * MathF.PI / 180f;
            float scaleY = BufH * 1.42f;

            fixed (byte* pBytes = _terrainBytes)
            {
                uint* pDst = (uint*)pBytes;
                int total = BufW * BufH;
                for (int i = 0; i < total; i++) pDst[i] = 0u; // transparent sky so DrawSky + Sun show cleanly

                for (int c = 0; c < BufW; c++)
                {
                    float t = (c + 0.5f) / BufW - 0.5f;
                    float rayAngle = _camAngle + t * fovRad;
                    float cosA = MathF.Cos(rayAngle), sinA = MathF.Sin(rayAngle);

                    float bandEnergy = 0f;
                    if (_smoothBands != null && _smoothBands.Length > 0)
                    {
                        int bandIdx = (int)((float)c / BufW * _smoothBands.Length);
                        bandEnergy = _smoothBands[Math.Min(bandIdx, _smoothBands.Length - 1)];
                    }

                    int currentTop = BufH;
                    float distance = NearZ;
                    float step = BaseStep;

                    for (int s = 0; s < MaxStepsPerColumn && distance < MaxDistance; s++)
                    {
                        float sx = _camX + cosA * distance;
                        float sz = _camZ + sinA * distance;
                        float h = FractalHeight(sx, sz);

                        if (distance < NearBoostRadius)
                            h += bandEnergy * SpikeScale * (1f - distance / NearBoostRadius);

                        float heightFade = Math.Clamp((distance - NearZ) / 45f, 0f, 1f);
                        heightFade = heightFade * heightFade * (3f - 2f * heightFade);
                        h *= heightFade;

                        int screenY = (int)(horizonY + (_camHeight - h) / distance * scaleY);
                        if (screenY < 0) screenY = 0;

                        if (screenY < currentTop)
                        {
                            float fogT = Math.Clamp(distance / MaxDistance, 0f, 1f);
                            fogT *= fogT;
                            Color terrainCol = GetTerrainColor(h);
                            Color finalCol = LerpColor(terrainCol, SkyHorizon, fogT);
                            uint px = 0xFF000000u | ((uint)finalCol.R << 16) | ((uint)finalCol.G << 8) | finalCol.B;

                            for (int y = screenY; y < currentTop; y++)
                                pDst[y * BufW + c] = px;

                            currentTop = screenY;
                            if (currentTop <= 0) break;
                        }

                        distance += step;
                        step *= StepGrowth;
                    }
                }
            }

            _terrainBitmap.SetPixelBytes(_terrainBytes);
            ds.DrawImage(_terrainBitmap, new Rect(0, 0, _width, _height), _terrainBitmap.Bounds,
                1f, CanvasImageInterpolation.Linear);
        }

        private static Color GetTerrainColor(float h)
        {
            float n = Math.Clamp(h / MaxHeightScale, 0f, 1.5f);
            if (n < 0.28f) return LerpColor(ColorValley, ColorLowland, n / 0.28f);
            if (n < 0.60f) return LerpColor(ColorLowland, ColorHighland, (n - 0.28f) / 0.32f);
            if (n < 0.90f) return LerpColor(ColorHighland, ColorRock, (n - 0.60f) / 0.30f);
            return LerpColor(ColorRock, ColorSnow, Math.Clamp((n - 0.90f) / 0.15f, 0f, 1f));
        }

        private static Color LerpColor(Color a, Color b, float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            return Color.FromArgb(
                (byte)(a.A + (b.A - a.A) * t),
                (byte)(a.R + (b.R - a.R) * t),
                (byte)(a.G + (b.G - a.G) * t),
                (byte)(a.B + (b.B - a.B) * t));
        }

        private float FractalHeight(float x, float z)
        {
            float amp = 1f, freq = NoiseScale, sum = 0f, acc = 0f;
            for (int oct = 0; oct < 3; oct++)
            {
                acc += ValueNoise(x * freq, z * freq) * amp;
                sum += amp;
                amp *= 0.5f;
                freq *= 2f;
            }
            float n = acc / sum;
            float ridge = 1f - MathF.Abs(n * 2f - 1f);
            float shaped = MathF.Pow(Math.Clamp(ridge, 0f, 1f), 1.6f);
            return shaped * MaxHeightScale * (0.65f + _smoothBass * 0.25f);
        }

        private static float ValueNoise(float x, float z)
        {
            int xi = (int)MathF.Floor(x);
            int zi = (int)MathF.Floor(z);
            float xf = x - xi;
            float zf = z - zi;

            float v00 = Hash(xi, zi);
            float v10 = Hash(xi + 1, zi);
            float v01 = Hash(xi, zi + 1);
            float v11 = Hash(xi + 1, zi + 1);

            float u = xf * xf * (3f - 2f * xf);
            float v = zf * zf * (3f - 2f * zf);

            float top = v00 + (v10 - v00) * u;
            float bottom = v01 + (v11 - v01) * u;
            return top + (bottom - top) * v;
        }

        private static float Hash(int x, int z)
        {
            unchecked
            {
                int n = x * 374761393 + z * 668265263;
                n = (n ^ (n >> 13)) * 1274126177;
                n ^= n >> 16;
                return (n & 0x7fffffff) / (float)0x7fffffff;
            }
        }

        public void ConfigurePipeline(PostProcessPipeline pipeline)
        {
            pipeline.FeedbackOpacity = 0f;
            pipeline.FeedbackZoom = 1f;
            pipeline.BloomAmount = 0.14f;
            pipeline.BloomBlur = 4.5f;
            pipeline.BloomThreshold = 0.55f;
            pipeline.VignetteEnabled = true;
        }
    }
}
