using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Windows.Foundation;
using Windows.UI;

namespace XFiles.Visualizers.Visualizers
{
    /// <summary>
    /// Deep-space warp starfield visualizer with multi-layer perspective stars,
    /// drifting colorful nebulae, a distant spiral galaxy, shaded ringed planets
    /// with moons, occasional comets, and a subtle pulsar spectrum aperture.
    /// Zero per-frame heap allocations; all brushes cached on init/resize.
    /// </summary>
    public sealed class StarfieldVisualizer : IAudioVisualizer
    {
        public string Name => "Starfield";
        public string Id => "starfield";

        private CanvasDevice _device;
        private float _width, _height, _time;
        private readonly Random _rng = new Random(42);

        // Smoothed audio state
        private float _smoothBass, _smoothMid, _smoothTreble, _smoothBeat, _smoothEnergy;
        private float _beatPulse;
        private float _warpBoost;
        private readonly float[] _vuBands = new float[32];
        private const float AudioSmooth = 0.22f;

        // Layer 1: Distant twinkling backdrop stars
        private const int BgStarCount = 240;
        private float[] _bgX, _bgY, _bgSize, _bgPhase, _bgTwinkleSpeed;
        private Color[] _bgColor;

        // Layer 2: 3D warp-field stars
        private const int StarCount = 720;
        private float[] _starX, _starY, _starZ, _starPrevZ, _starSpeed, _starBrightness;
        private Color[] _starColor;

        // Layer 3: Nebula clouds (cached radial brushes)
        private const int NebulaCount = 5;
        private float[] _nebX, _nebY, _nebRx, _nebRy, _nebDriftX, _nebDriftY, _nebPhase;
        private CanvasRadialGradientBrush[] _nebBrushes;

        // Layer 4: Distant spiral galaxy
        private const int GalaxyStarCount = 140;
        private float[] _galAngle, _galRadius, _galSize;
        private Color[] _galColor;
        private float _galRotation;
        private CanvasRadialGradientBrush _galaxyCoreBrush;

        // Layer 5: Shaded 3D planets (with optional rings & moon)
        private const int PlanetCount = 4;
        private float[] _planetX, _planetY, _planetZ, _planetRadius, _planetTilt, _planetHue;
        private bool[] _planetHasRing, _planetHasMoon;
        private float[] _planetMoonAngle;
        private readonly int[] _planetOrder = new int[PlanetCount];

        // Layer 6: Comets / shooting stars
        private const int CometCount = 3;
        private float[] _cometX, _cometY, _cometVx, _cometVy, _cometLife, _cometMaxLife, _cometCooldown;
        private Color[] _cometColor;

        // Cached backdrop brush
        private CanvasRadialGradientBrush _spaceBgBrush;

        // Realistic stellar spectral palette (O/B blue, A white, F cream, G gold, K amber, M rose)
        private static readonly Color[] StarPalette = new[]
        {
            Color.FromArgb(255, 165, 205, 255), // O/B blue-white
            Color.FromArgb(255, 205, 225, 255), // B ice-blue
            Color.FromArgb(255, 248, 250, 255), // A pure white
            Color.FromArgb(255, 255, 246, 228), // F warm white
            Color.FromArgb(255, 255, 228, 178), // G solar gold
            Color.FromArgb(255, 255, 196, 145), // K pale amber
            Color.FromArgb(255, 215, 195, 255), // faint violet-white
        };

        public void Initialize(CanvasDevice device)
        {
            _device = device;
            InitBackdropStars();
            InitWarpStars();
            InitNebulae();
            InitGalaxy();
            InitPlanets();
            InitComets();
            RebuildBrushes();
        }

        public void Resize(float width, float height)
        {
            _width = width;
            _height = height;
            if (_starX == null)
            {
                InitBackdropStars();
                InitWarpStars();
                InitNebulae();
                InitGalaxy();
                InitPlanets();
                InitComets();
            }
            RebuildBrushes();
        }

        public void Update(AudioData data, TimeSpan elapsed)
        {
            if (data.BandLevels == null || data.BandLevels.Length == 0) return;
            float dt = Math.Clamp((float)elapsed.TotalSeconds, 0.001f, 0.05f);
            _time += dt;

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

            _smoothBass += (bass - _smoothBass) * AudioSmooth;
            _smoothMid += (mid - _smoothMid) * AudioSmooth;
            _smoothTreble += (treble - _smoothTreble) * AudioSmooth;
            _smoothBeat += (data.Beat - _smoothBeat) * 0.35f;
            float energy = (bass + mid + treble) / 3f;
            _smoothEnergy += (energy - _smoothEnergy) * AudioSmooth;

            _beatPulse = Math.Max(_beatPulse * MathF.Pow(0.06f, dt), data.Beat);
            _warpBoost += ((_smoothBass * 1.4f + _beatPulse * 1.2f) - _warpBoost) * Math.Min(1f, dt * 8f);

            // Smooth 32-band spectrum for the subtle pulsar aperture
            for (int i = 0; i < 32; i++)
            {
                float target = i < n ? data.BandLevels[i] : 0f;
                float rate = target > _vuBands[i] ? 0.45f : 0.14f;
                _vuBands[i] += (target - _vuBands[i]) * rate;
            }

            // Advance 3D warp stars (keep _starPrevZ for true inward perspective streaks)
            float baseSpeed = (0.28f + _warpBoost * 0.65f) * dt;
            for (int i = 0; i < StarCount; i++)
            {
                _starPrevZ[i] = _starZ[i];
                _starZ[i] -= baseSpeed * _starSpeed[i];
                if (_starZ[i] <= 0.025f)
                {
                    ResetWarpStar(i, farSpawn: true);
                }
            }

            // Slow galaxy rotation
            _galRotation += (0.045f + _smoothMid * 0.08f) * dt;

            // Advance planets & orbiting moons
            float planetSpeed = (0.045f + _smoothBass * 0.07f) * dt;
            for (int i = 0; i < PlanetCount; i++)
            {
                _planetZ[i] -= planetSpeed;
                _planetMoonAngle[i] += (0.9f + i * 0.25f) * dt;
                if (_planetZ[i] <= 0.14f)
                {
                    ResetPlanet(i, farSpawn: true);
                }
            }

            // Update comets
            for (int i = 0; i < CometCount; i++)
            {
                if (_cometLife[i] > 0f)
                {
                    _cometX[i] += _cometVx[i] * dt;
                    _cometY[i] += _cometVy[i] * dt;
                    _cometLife[i] -= dt;
                }
                else
                {
                    _cometCooldown[i] -= dt * (1f + _smoothTreble * 2.5f + _beatPulse * 2f);
                    if (_cometCooldown[i] <= 0f)
                    {
                        SpawnComet(i);
                    }
                }
            }
        }

        public void Draw(CanvasDrawingSession ds)
        {
            if (_device == null || _width <= 0 || _height <= 0) return;

            // Gentle vanishing-point sway (like slowly banking through deep space)
            float cx = _width * 0.5f + MathF.Sin(_time * 0.23f) * _width * 0.045f;
            float cy = _height * 0.5f + MathF.Cos(_time * 0.17f) * _height * 0.04f;

            // 1. Deep space background
            if (_spaceBgBrush != null)
            {
                ds.FillRectangle(0, 0, _width, _height, _spaceBgBrush);
            }
            else
            {
                ds.Clear(Color.FromArgb(255, 2, 3, 9));
            }

            // 2. Layered drifting nebulae
            DrawNebulae(ds);

            // 3. Distant spiral galaxy
            DrawGalaxy(ds);

            // 4. Static twinkling deep-space starfield backdrop
            DrawBackdropStars(ds);

            // 5. Occasional comets streaking across deep sky
            DrawComets(ds);

            // 6. Subtle cosmic pulsar spectrum ring around vanishing point
            DrawPulsarAperture(ds, cx, cy);

            // 7. 3D perspective warp stars
            DrawWarpStars(ds, cx, cy);

            // 8. Shaded 3D planets (depth-sorted far to near)
            DrawPlanets(ds, cx, cy);
        }

        public void ConfigurePipeline(PostProcessPipeline pipeline)
        {
            pipeline.FeedbackOpacity = 0.38f;
            pipeline.FeedbackZoom = 1.006f;
            pipeline.FeedbackDecay = 0.025f;
            pipeline.BloomEnabled = true;
            pipeline.BloomAmount = 0.34f;
            pipeline.BloomBlur = 6.5f;
            pipeline.BloomThreshold = 0.25f;
        }

        public void Dispose()
        {
            DisposeBrushes();
            _device = null;
        }

        private void DisposeBrushes()
        {
            _spaceBgBrush?.Dispose();
            _spaceBgBrush = null;
            _galaxyCoreBrush?.Dispose();
            _galaxyCoreBrush = null;
            if (_nebBrushes != null)
            {
                for (int i = 0; i < _nebBrushes.Length; i++)
                {
                    _nebBrushes[i]?.Dispose();
                    _nebBrushes[i] = null;
                }
            }
        }

        private void RebuildBrushes()
        {
            DisposeBrushes();
            if (_device == null || _width <= 0 || _height <= 0) return;

            float maxR = MathF.Sqrt(_width * _width + _height * _height) * 0.65f;
            _spaceBgBrush = new CanvasRadialGradientBrush(_device, new[]
            {
                new CanvasGradientStop { Position = 0.0f, Color = Color.FromArgb(255, 7, 10, 24) },
                new CanvasGradientStop { Position = 0.55f, Color = Color.FromArgb(255, 3, 5, 14) },
                new CanvasGradientStop { Position = 1.0f, Color = Color.FromArgb(255, 1, 2, 6) }
            })
            {
                Center = new Vector2(_width * 0.5f, _height * 0.5f),
                RadiusX = maxR,
                RadiusY = maxR
            };

            // 5 rich cosmic nebula palette stops (deep indigo, magenta, cyan-teal, violet, warm rose)
            Color[] nebColors = new[]
            {
                Color.FromArgb(44, 58, 92, 220),
                Color.FromArgb(38, 165, 52, 195),
                Color.FromArgb(34, 24, 155, 195),
                Color.FromArgb(36, 110, 48, 210),
                Color.FromArgb(30, 210, 72, 130)
            };

            _nebBrushes = new CanvasRadialGradientBrush[NebulaCount];
            for (int i = 0; i < NebulaCount; i++)
            {
                Color c = nebColors[i % nebColors.Length];
                _nebBrushes[i] = new CanvasRadialGradientBrush(_device, new[]
                {
                    new CanvasGradientStop { Position = 0.0f, Color = c },
                    new CanvasGradientStop { Position = 0.45f, Color = Color.FromArgb((byte)(c.A * 0.45f), c.R, c.G, c.B) },
                    new CanvasGradientStop { Position = 1.0f, Color = Color.FromArgb(0, c.R, c.G, c.B) }
                });
            }

            _galaxyCoreBrush = new CanvasRadialGradientBrush(_device, new[]
            {
                new CanvasGradientStop { Position = 0.0f, Color = Color.FromArgb(145, 255, 242, 215) },
                new CanvasGradientStop { Position = 0.35f, Color = Color.FromArgb(65, 175, 155, 255) },
                new CanvasGradientStop { Position = 1.0f, Color = Color.FromArgb(0, 70, 95, 210) }
            });
        }

        private void InitBackdropStars()
        {
            _bgX = new float[BgStarCount];
            _bgY = new float[BgStarCount];
            _bgSize = new float[BgStarCount];
            _bgPhase = new float[BgStarCount];
            _bgTwinkleSpeed = new float[BgStarCount];
            _bgColor = new Color[BgStarCount];

            for (int i = 0; i < BgStarCount; i++)
            {
                _bgX[i] = (float)_rng.NextDouble();
                _bgY[i] = (float)_rng.NextDouble();
                float r = (float)_rng.NextDouble();
                _bgSize[i] = 0.6f + r * r * 1.6f;
                _bgPhase[i] = (float)(_rng.NextDouble() * Math.PI * 2.0);
                _bgTwinkleSpeed[i] = 1.2f + (float)_rng.NextDouble() * 3.5f;
                _bgColor[i] = StarPalette[_rng.Next(StarPalette.Length)];
            }
        }

        private void InitWarpStars()
        {
            _starX = new float[StarCount];
            _starY = new float[StarCount];
            _starZ = new float[StarCount];
            _starPrevZ = new float[StarCount];
            _starSpeed = new float[StarCount];
            _starBrightness = new float[StarCount];
            _starColor = new Color[StarCount];

            for (int i = 0; i < StarCount; i++)
                ResetWarpStar(i, farSpawn: false);
        }

        private void ResetWarpStar(int i, bool farSpawn)
        {
            // Distribute stars around the entire viewport, keeping a tiny dead-center clear hole
            // so stars don't pop directly onto the vanishing point
            float angle = (float)(_rng.NextDouble() * Math.PI * 2.0);
            float radius = 0.04f + MathF.Pow((float)_rng.NextDouble(), 0.65f) * 1.45f;
            _starX[i] = MathF.Cos(angle) * radius;
            _starY[i] = MathF.Sin(angle) * radius * 0.72f;
            _starZ[i] = farSpawn
                ? 0.92f + (float)_rng.NextDouble() * 0.35f
                : 0.05f + (float)_rng.NextDouble() * 1.22f;
            _starPrevZ[i] = _starZ[i];
            _starSpeed[i] = 0.55f + (float)_rng.NextDouble() * 1.35f;
            _starBrightness[i] = 0.45f + (float)_rng.NextDouble() * 0.55f;
            _starColor[i] = StarPalette[_rng.Next(StarPalette.Length)];
        }

        private void InitNebulae()
        {
            _nebX = new float[] { 0.22f, 0.76f, 0.62f, 0.32f, 0.80f };
            _nebY = new float[] { 0.28f, 0.30f, 0.72f, 0.74f, 0.68f };
            _nebRx = new float[] { 0.34f, 0.30f, 0.32f, 0.28f, 0.26f };
            _nebRy = new float[] { 0.26f, 0.24f, 0.25f, 0.22f, 0.22f };
            _nebDriftX = new float[] { 0.04f, -0.035f, 0.03f, -0.025f, -0.03f };
            _nebDriftY = new float[] { 0.025f, 0.03f, -0.025f, -0.02f, 0.025f };
            _nebPhase = new float[] { 0.0f, 1.4f, 2.7f, 4.1f, 5.3f };
        }

        private void InitGalaxy()
        {
            _galAngle = new float[GalaxyStarCount];
            _galRadius = new float[GalaxyStarCount];
            _galSize = new float[GalaxyStarCount];
            _galColor = new Color[GalaxyStarCount];

            for (int i = 0; i < GalaxyStarCount; i++)
            {
                int arm = i % 2;
                float t = (float)_rng.NextDouble();
                float r = 0.08f + t * 0.92f;
                float scatter = ((float)_rng.NextDouble() - 0.5f) * (0.45f + t * 0.6f);
                _galAngle[i] = arm * MathF.PI + r * 3.8f + scatter;
                _galRadius[i] = r;
                _galSize[i] = 0.7f + (1f - t) * 1.4f;
                _galColor[i] = t < 0.3f
                    ? Color.FromArgb(170, 255, 232, 195)
                    : (i % 3 == 0 ? Color.FromArgb(145, 165, 195, 255) : Color.FromArgb(135, 205, 175, 255));
            }
        }

        private void InitPlanets()
        {
            _planetX = new float[PlanetCount];
            _planetY = new float[PlanetCount];
            _planetZ = new float[PlanetCount];
            _planetRadius = new float[PlanetCount];
            _planetTilt = new float[PlanetCount];
            _planetHue = new float[PlanetCount];
            _planetHasRing = new bool[PlanetCount];
            _planetHasMoon = new bool[PlanetCount];
            _planetMoonAngle = new float[PlanetCount];

            for (int i = 0; i < PlanetCount; i++)
            {
                ResetPlanet(i, farSpawn: false);
                _planetZ[i] = 0.45f + i * 0.42f;
            }
        }

        private void ResetPlanet(int i, bool farSpawn)
        {
            // Place planets off-center around the periphery so they sail dramatically past
            float angle = (float)(_rng.NextDouble() * Math.PI * 2.0);
            float dist = 0.28f + (float)_rng.NextDouble() * 0.42f;
            _planetX[i] = MathF.Cos(angle) * dist;
            _planetY[i] = MathF.Sin(angle) * dist * 0.62f;
            _planetZ[i] = farSpawn ? 1.55f + (float)_rng.NextDouble() * 0.45f : 0.55f + (float)_rng.NextDouble() * 1.25f;
            _planetRadius[i] = 16f + (float)_rng.NextDouble() * 20f;
            _planetTilt[i] = -0.35f + (float)_rng.NextDouble() * 0.7f;
            // Curated cosmic hues: gas-giant ochre, ice-neptune blue, crimson mars, violet titan, emerald teal
            float[] paletteHues = { 0.07f, 0.58f, 0.96f, 0.76f, 0.48f, 0.12f };
            _planetHue[i] = paletteHues[_rng.Next(paletteHues.Length)] + ((float)_rng.NextDouble() - 0.5f) * 0.04f;
            _planetHasRing[i] = _rng.Next(100) < 48;
            _planetHasMoon[i] = !_planetHasRing[i] && _rng.Next(100) < 65;
            _planetMoonAngle[i] = (float)(_rng.NextDouble() * Math.PI * 2.0);
        }

        private void InitComets()
        {
            _cometX = new float[CometCount];
            _cometY = new float[CometCount];
            _cometVx = new float[CometCount];
            _cometVy = new float[CometCount];
            _cometLife = new float[CometCount];
            _cometMaxLife = new float[CometCount];
            _cometCooldown = new float[CometCount];
            _cometColor = new Color[CometCount];

            for (int i = 0; i < CometCount; i++)
            {
                _cometLife[i] = 0f;
                _cometCooldown[i] = 0.8f + i * 2.2f;
            }
        }

        private void SpawnComet(int i)
        {
            bool fromLeft = _rng.Next(2) == 0;
            _cometX[i] = fromLeft ? -0.05f : 1.05f;
            _cometY[i] = 0.06f + (float)_rng.NextDouble() * 0.42f;
            float speed = 0.48f + (float)_rng.NextDouble() * 0.35f;
            float dirX = fromLeft ? 1f : -1f;
            _cometVx[i] = dirX * speed;
            _cometVy[i] = 0.16f + (float)_rng.NextDouble() * 0.22f;
            _cometMaxLife[i] = 1.2f + (float)_rng.NextDouble() * 0.9f;
            _cometLife[i] = _cometMaxLife[i];
            _cometCooldown[i] = 2.5f + (float)_rng.NextDouble() * 4.5f;
            _cometColor[i] = _rng.Next(2) == 0
                ? Color.FromArgb(255, 170, 230, 255)
                : Color.FromArgb(255, 255, 230, 185);
        }

        private void DrawNebulae(CanvasDrawingSession ds)
        {
            if (_nebBrushes == null) return;
            float breath = 1f + _smoothBass * 0.16f + _beatPulse * 0.08f;
            float alphaBoost = 0.72f + _smoothEnergy * 0.55f;

            for (int i = 0; i < NebulaCount; i++)
            {
                var brush = _nebBrushes[i];
                if (brush == null) continue;
                float nx = (_nebX[i] + MathF.Sin(_time * 0.11f + _nebPhase[i]) * _nebDriftX[i]) * _width;
                float ny = (_nebY[i] + MathF.Cos(_time * 0.09f + _nebPhase[i]) * _nebDriftY[i]) * _height;
                float rx = _nebRx[i] * _width * breath;
                float ry = _nebRy[i] * _height * breath;

                brush.Center = new Vector2(nx, ny);
                brush.RadiusX = rx;
                brush.RadiusY = ry;
                brush.Opacity = Math.Clamp(alphaBoost, 0.5f, 1.0f);
                ds.FillEllipse(nx, ny, rx, ry, brush);
            }
        }

        private void DrawGalaxy(CanvasDrawingSession ds)
        {
            float gx = _width * 0.78f + MathF.Sin(_time * 0.08f) * _width * 0.015f;
            float gy = _height * 0.24f + MathF.Cos(_time * 0.07f) * _height * 0.015f;
            float scale = Math.Min(_width, _height) * 0.13f;

            if (_galaxyCoreBrush != null)
            {
                _galaxyCoreBrush.Center = new Vector2(gx, gy);
                _galaxyCoreBrush.RadiusX = scale * 0.55f;
                _galaxyCoreBrush.RadiusY = scale * 0.24f;
                _galaxyCoreBrush.Opacity = 0.75f + _smoothMid * 0.25f;
                ds.FillEllipse(gx, gy, scale * 0.55f, scale * 0.24f, _galaxyCoreBrush);
            }

            // Tilted spiral arm stars
            const float tiltCos = 0.92f;
            const float tiltSin = -0.39f;
            for (int i = 0; i < GalaxyStarCount; i++)
            {
                float a = _galAngle[i] + _galRotation;
                float r = _galRadius[i] * scale;
                float lx = MathF.Cos(a) * r;
                float ly = MathF.Sin(a) * r * 0.42f; // perspective foreshortening
                float px = gx + lx * tiltCos - ly * tiltSin;
                float py = gy + lx * tiltSin + ly * tiltCos;
                ds.FillCircle(px, py, _galSize[i], _galColor[i]);
            }
        }

        private void DrawBackdropStars(CanvasDrawingSession ds)
        {
            float driftX = MathF.Sin(_time * 0.05f) * 6f;
            float driftY = MathF.Cos(_time * 0.04f) * 4f;
            float twinkleBoost = 0.25f + _smoothTreble * 0.5f;

            for (int i = 0; i < BgStarCount; i++)
            {
                float twinkle = 0.55f + 0.45f * MathF.Sin(_time * _bgTwinkleSpeed[i] + _bgPhase[i]);
                float alpha = Math.Clamp(0.28f + twinkle * (0.45f + twinkleBoost * 0.3f), 0.12f, 0.95f);
                Color c = _bgColor[i];
                byte a = (byte)(alpha * 255f);
                float sx = _bgX[i] * _width + driftX;
                float sy = _bgY[i] * _height + driftY;
                ds.FillCircle(sx, sy, _bgSize[i], Color.FromArgb(a, c.R, c.G, c.B));
            }
        }

        private void DrawComets(CanvasDrawingSession ds)
        {
            var stroke = AudioVisualizerBase.RoundCapStroke;
            for (int i = 0; i < CometCount; i++)
            {
                if (_cometLife[i] <= 0f) continue;
                float progress = 1f - (_cometLife[i] / _cometMaxLife[i]);
                float env = MathF.Sin(progress * MathF.PI); // smooth fade in & out
                float hx = _cometX[i] * _width;
                float hy = _cometY[i] * _height;
                float tailScale = 0.16f + _smoothTreble * 0.08f;
                float tx = hx - _cometVx[i] * _width * tailScale;
                float ty = hy - _cometVy[i] * _height * tailScale;
                float mx = (hx + tx) * 0.5f;
                float my = (hy + ty) * 0.5f;

                Color c = _cometColor[i];
                byte tailA = (byte)Math.Clamp(env * 75f, 0f, 255f);
                byte midA = (byte)Math.Clamp(env * 180f, 0f, 255f);
                byte headA = (byte)Math.Clamp(env * 255f, 0f, 255f);

                ds.DrawLine(tx, ty, mx, my, Color.FromArgb(tailA, c.R, c.G, c.B), 1.4f, stroke);
                ds.DrawLine(mx, my, hx, hy, Color.FromArgb(midA, c.R, c.G, c.B), 2.4f, stroke);
                ds.FillCircle(hx, hy, 4.5f, Color.FromArgb(tailA, c.R, c.G, c.B));
                ds.FillCircle(hx, hy, 2.0f, Color.FromArgb(headA, 255, 255, 255));
            }
        }

        private void DrawPulsarAperture(CanvasDrawingSession ds, float cx, float cy)
        {
            float minDim = Math.Min(_width, _height);
            float baseR = minDim * (0.11f + _beatPulse * 0.014f);
            float maxBar = minDim * 0.075f;
            var stroke = AudioVisualizerBase.RoundCapStroke;

            // Subtle faint orbital guide ring
            byte ringA = (byte)Math.Clamp(22f + _smoothEnergy * 42f, 16f, 80f);
            ds.DrawCircle(cx, cy, baseR, Color.FromArgb(ringA, 120, 195, 255), 1.2f);

            // 32 radial VU ticks around the warp aperture (mirroring stereo symmetry)
            const int ticks = 32;
            float step = (MathF.PI * 2f) / ticks;
            float rot = _time * 0.14f;
            for (int i = 0; i < ticks; i++)
            {
                float level = _vuBands[i];
                if (level < 0.015f) continue;

                float angle = i * step + rot;
                float cos = MathF.Cos(angle);
                float sin = MathF.Sin(angle);
                float r0 = baseR + 3f;
                float r1 = r0 + level * maxBar;

                // Subtle cyan -> indigo -> warm highlight gradient by band
                float hue = 0.54f + (i / (float)ticks) * 0.18f;
                Color c = HslToRgb(hue, 0.72f, 0.62f + level * 0.2f);
                byte a = (byte)Math.Clamp(55f + level * 165f, 30f, 220f);
                byte glowA = (byte)(a * 0.28f);

                float x0 = cx + cos * r0, y0 = cy + sin * r0;
                float x1 = cx + cos * r1, y1 = cy + sin * r1;
                ds.DrawLine(x0, y0, x1, y1, Color.FromArgb(glowA, c.R, c.G, c.B), 4.5f, stroke);
                ds.DrawLine(x0, y0, x1, y1, Color.FromArgb(a, c.R, c.G, c.B), 1.8f, stroke);
            }
        }

        private void DrawWarpStars(CanvasDrawingSession ds, float cx, float cy)
        {
            float fov = Math.Min(_width, _height) * 0.95f;
            var stroke = AudioVisualizerBase.RoundCapStroke;
            float streakBoost = 1.0f + _warpBoost * 2.4f;

            for (int i = 0; i < StarCount; i++)
            {
                float z = _starZ[i];
                if (z <= 0.02f) continue;

                float invZ = 1f / z;
                float sx = cx + _starX[i] * invZ * fov;
                float sy = cy + _starY[i] * invZ * fov;
                if (sx < -60f || sx > _width + 60f || sy < -60f || sy > _height + 60f) continue;

                float depth = Math.Clamp(1.18f - z, 0f, 1f);
                float alpha = depth * depth * _starBrightness[i];
                if (alpha < 0.02f) continue;

                float size = Math.Clamp(invZ * 1.15f * (1f + _beatPulse * 0.25f), 0.7f, 4.6f);
                Color c = _starColor[i];
                byte a = (byte)Math.Clamp(alpha * 255f, 0f, 255f);

                // True perspective warp streak trailing INWARD toward the vanishing point
                float trailZ = z + (_starPrevZ[i] - z) * (1.8f + streakBoost * 2.8f);
                if (trailZ > z + 0.001f)
                {
                    float invPrev = 1f / trailZ;
                    float tx = cx + _starX[i] * invPrev * fov;
                    float ty = cy + _starY[i] * invPrev * fov;
                    float dx = sx - tx, dy = sy - ty;
                    if (dx * dx + dy * dy > 2.2f)
                    {
                        byte streakA = (byte)Math.Clamp(alpha * (110f + _warpBoost * 85f), 0f, 210f);
                        ds.DrawLine(tx, ty, sx, sy, Color.FromArgb(streakA, c.R, c.G, c.B),
                            Math.Max(0.9f, size * 0.65f), stroke);
                    }
                }

                // Soft glow halo + 4-point diffraction spikes on bright foreground stars
                if (z < 0.36f && size > 2.1f)
                {
                    byte haloA = (byte)Math.Clamp(alpha * 55f, 0f, 90f);
                    ds.FillCircle(sx, sy, size * 3.0f, Color.FromArgb(haloA, c.R, c.G, c.B));

                    if (size > 2.8f)
                    {
                        float spike = size * (2.6f + _beatPulse * 1.4f);
                        byte spikeA = (byte)Math.Clamp(alpha * 130f, 0f, 180f);
                        Color sc = Color.FromArgb(spikeA, 235, 245, 255);
                        ds.DrawLine(sx - spike, sy, sx + spike, sy, sc, 0.9f);
                        ds.DrawLine(sx, sy - spike, sx, sy + spike, sc, 0.9f);
                    }
                }

                ds.FillCircle(sx, sy, size, Color.FromArgb(a, c.R, c.G, c.B));
                if (size > 1.7f)
                {
                    byte coreA = (byte)Math.Clamp(a * 0.95f, 0f, 255f);
                    ds.FillCircle(sx, sy, size * 0.45f, Color.FromArgb(coreA, 255, 255, 255));
                }
            }
        }

        private void DrawPlanets(CanvasDrawingSession ds, float cx, float cy)
        {
            // Sort planets far-to-near (insertion sort on 4 items, zero alloc)
            for (int i = 0; i < PlanetCount; i++) _planetOrder[i] = i;
            for (int i = 1; i < PlanetCount; i++)
            {
                int key = _planetOrder[i];
                int j = i - 1;
                while (j >= 0 && _planetZ[_planetOrder[j]] < _planetZ[key])
                {
                    _planetOrder[j + 1] = _planetOrder[j];
                    j--;
                }
                _planetOrder[j + 1] = key;
            }

            float fov = Math.Min(_width, _height) * 0.95f;
            var stroke = AudioVisualizerBase.RoundCapStroke;

            for (int k = 0; k < PlanetCount; k++)
            {
                int i = _planetOrder[k];
                float z = _planetZ[i];
                if (z <= 0.14f) continue;

                float sx = cx + (_planetX[i] / z) * fov;
                float sy = cy + (_planetY[i] / z) * fov;
                float radius = Math.Clamp(_planetRadius[i] / z, 4f, Math.Min(_width, _height) * 0.22f);
                if (sx < -radius * 3.5f || sx > _width + radius * 3.5f ||
                    sy < -radius * 3.5f || sy > _height + radius * 3.5f)
                    continue;

                float depthFade = Math.Clamp((1.85f - z) / 1.4f, 0f, 1f);
                if (depthFade < 0.03f) continue;

                Color litColor = HslToRgb(_planetHue[i], 0.56f, 0.52f);
                Color midColor = HslToRgb(_planetHue[i], 0.52f, 0.32f);
                Color shadowColor = HslToRgb(_planetHue[i] + 0.04f, 0.45f, 0.10f);
                Color atmoColor = HslToRgb(_planetHue[i] - 0.04f, 0.70f, 0.65f);

                byte atmoA = (byte)Math.Clamp(depthFade * (52f + _smoothBass * 28f), 0f, 110f);
                byte bodyA = (byte)Math.Clamp(depthFade * 245f, 0f, 255f);

                // Back ring half (drawn behind planet)
                if (_planetHasRing[i])
                {
                    DrawPlanetRing(ds, sx, sy, radius, _planetTilt[i], _planetHue[i], depthFade, frontHalf: false, stroke);
                }

                // Atmospheric rim glow
                ds.FillCircle(sx, sy, radius * 1.24f, Color.FromArgb(atmoA, atmoColor.R, atmoColor.G, atmoColor.B));

                // Shaded sphere (dark base + sunlit offset hemisphere + bright specular limb)
                ds.FillCircle(sx, sy, radius, Color.FromArgb(bodyA, shadowColor.R, shadowColor.G, shadowColor.B));
                ds.FillCircle(sx - radius * 0.16f, sy - radius * 0.14f, radius * 0.84f,
                    Color.FromArgb((byte)(bodyA * 0.90f), midColor.R, midColor.G, midColor.B));
                ds.FillCircle(sx - radius * 0.28f, sy - radius * 0.25f, radius * 0.58f,
                    Color.FromArgb((byte)(bodyA * 0.78f), litColor.R, litColor.G, litColor.B));

                // Subtle sunlit crescent rim highlight
                byte rimA = (byte)Math.Clamp(depthFade * 115f, 0f, 160f);
                ds.DrawCircle(sx - radius * 0.04f, sy - radius * 0.04f, radius * 0.96f,
                    Color.FromArgb(rimA, atmoColor.R, atmoColor.G, atmoColor.B), Math.Max(1f, radius * 0.04f));

                // Front ring half (drawn in front of planet)
                if (_planetHasRing[i])
                {
                    DrawPlanetRing(ds, sx, sy, radius, _planetTilt[i], _planetHue[i], depthFade, frontHalf: true, stroke);
                }

                // Orbiting moon
                if (_planetHasMoon[i] && radius > 12f)
                {
                    float ma = _planetMoonAngle[i];
                    float mx = sx + MathF.Cos(ma) * radius * 1.85f;
                    float my = sy + MathF.Sin(ma) * radius * 0.55f;
                    float mr = Math.Max(2.2f, radius * 0.16f);
                    ds.FillCircle(mx, my, mr, Color.FromArgb(bodyA, 155, 162, 180));
                    ds.FillCircle(mx - mr * 0.25f, my - mr * 0.2f, mr * 0.65f, Color.FromArgb(bodyA, 225, 232, 245));
                }
            }
        }

        private static void DrawPlanetRing(
            CanvasDrawingSession ds, float sx, float sy, float radius, float tilt,
            float hue, float depthFade, bool frontHalf, CanvasStrokeStyle stroke)
        {
            float rx = radius * 2.15f;
            float ry = radius * 0.48f;
            float cosT = MathF.Cos(tilt);
            float sinT = MathF.Sin(tilt);

            Color ringOuter = HslToRgb(hue + 0.06f, 0.36f, 0.66f);
            Color ringInner = HslToRgb(hue + 0.02f, 0.42f, 0.52f);
            byte aOuter = (byte)Math.Clamp(depthFade * 130f, 0f, 175f);
            byte aInner = (byte)Math.Clamp(depthFade * 95f, 0f, 130f);

            const int segs = 16;
            float startA = frontHalf ? 0f : MathF.PI;
            float endA = frontHalf ? MathF.PI : MathF.PI * 2f;
            float step = (endA - startA) / segs;

            float prevOx = 0, prevOy = 0, prevIx = 0, prevIy = 0;
            for (int s = 0; s <= segs; s++)
            {
                float a = startA + s * step;
                float ca = MathF.Cos(a);
                float sa = MathF.Sin(a);

                float lx = ca * rx, ly = sa * ry;
                float ox = sx + lx * cosT - ly * sinT;
                float oy = sy + lx * sinT + ly * cosT;

                float ilx = ca * rx * 0.78f, ily = sa * ry * 0.78f;
                float ix = sx + ilx * cosT - ily * sinT;
                float iy = sy + ilx * sinT + ily * cosT;

                if (s > 0)
                {
                    ds.DrawLine(prevOx, prevOy, ox, oy,
                        Color.FromArgb(aOuter, ringOuter.R, ringOuter.G, ringOuter.B),
                        Math.Max(1.4f, radius * 0.11f), stroke);
                    ds.DrawLine(prevIx, prevIy, ix, iy,
                        Color.FromArgb(aInner, ringInner.R, ringInner.G, ringInner.B),
                        Math.Max(1.0f, radius * 0.07f), stroke);
                }

                prevOx = ox; prevOy = oy;
                prevIx = ix; prevIy = iy;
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
    }
}
