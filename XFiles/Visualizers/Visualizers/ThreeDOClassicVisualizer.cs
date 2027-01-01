using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace XFiles.Visualizers.Visualizers
{
    /// <summary>
    /// Faithful recreation of the iconic 1993 3DO CD Audio Player visualizer:
    /// a unified, connected 3D undulating "magic carpet" woven from the repeating
    /// 3DO logo symbols (purple rounded block, glossy yellow ovoid, crimson diamond)
    /// gliding continuously toward the viewer over a marbled grey-teal stone backdrop
    /// (periodically fading to classic 3DO deep royal navy).
    /// Every shape is bilinearly mapped onto the shared vertices of a continuous
    /// waving 3D mesh so the entire carpet ripples, sways, and tilts as one cohesive
    /// surface driven by live audio waves.
    /// Zero per-frame heap allocations; marble texture baked once on init.
    /// </summary>
    public sealed class ThreeDOClassicVisualizer : IAudioVisualizer
    {
        public string Name => "3DO Classic Runway";
        public string Id => "threedo-classic";

        private CanvasDevice _device;
        private float _width, _height, _time;

        // Pre-baked seamless 3DO marbled stone backdrop (256x256)
        private CanvasBitmap _marbleBitmap;
        private CanvasImageBrush _marbleBrush;

        // Cached glossy yellow ovoid brush
        private CanvasRadialGradientBrush _yellowSphereBrush;

        // Unified connected 3D carpet mesh: 3 lanes (4 vertex columns) x 14 rows (15 vertex rows)
        private const int LaneCount = 3;
        private const int RowCount = 14;
        private const int GridCols = LaneCount + 1;
        private const int GridRows = RowCount + 1;

        // Shared projected mesh vertices for main carpet + ground shadow + echo layer
        private readonly Vector2[,] _meshPts = new Vector2[GridCols, GridRows];
        private readonly Vector2[,] _echoPts = new Vector2[GridCols, GridRows];
        private readonly Vector2[,] _shadowPts = new Vector2[GridCols, GridRows];
        private readonly float[,] _meshHeight = new float[GridCols, GridRows];

        // Smooth scrolling wave state
        private float _scrollZ;
        private int _rowCounter;
        private float _wavePhase;
        private float _bgCycleTimer;

        // Travelling audio wave buffer along the carpet (continuous cloth wave)
        private readonly float[] _waveHistory = new float[GridRows];
        private float _smoothBass, _smoothMid, _smoothTreble, _beatPulse;
        private float _audioActivity; // 0 when silent/paused, smoothly rises to 1 with music

        // Reusable polygon buffers for bilinearly warped carpet symbols (zero alloc)
        private readonly Vector2[] _diamondPts = new Vector2[4];
        private readonly Vector2[] _blockPts = new Vector2[8];
        private readonly Vector2[] _ovalPts = new Vector2[16];

        // Precomputed unit-space UV outlines for the 3 iconic 3DO logo shapes inside a [0..1]x[0..1] carpet cell
        private static readonly Vector2[] BlockUv = new[]
        {
            new Vector2(0.14f, 0.14f),
            new Vector2(0.86f, 0.14f),
            new Vector2(0.94f, 0.28f),
            new Vector2(0.94f, 0.72f),
            new Vector2(0.86f, 0.86f),
            new Vector2(0.14f, 0.86f),
            new Vector2(0.06f, 0.72f),
            new Vector2(0.06f, 0.28f)
        };

        private static readonly Vector2[] DiamondUv = new[]
        {
            new Vector2(0.50f, 0.08f),
            new Vector2(0.94f, 0.50f),
            new Vector2(0.50f, 0.92f),
            new Vector2(0.06f, 0.50f)
        };

        private static readonly Vector2[] OvalUv = BuildOvalUv(16);

        private static Vector2[] BuildOvalUv(int count)
        {
            var pts = new Vector2[count];
            for (int i = 0; i < count; i++)
            {
                float a = (i / (float)count) * MathF.PI * 2f;
                pts[i] = new Vector2(0.50f + MathF.Cos(a) * 0.43f, 0.50f + MathF.Sin(a) * 0.42f);
            }
            return pts;
        }

        public void Initialize(CanvasDevice device)
        {
            _device = device;
            BuildResources();
        }

        public void Resize(float width, float height)
        {
            _width = width;
            _height = height;
        }

        public void Dispose()
        {
            _marbleBrush?.Dispose(); _marbleBrush = null;
            _marbleBitmap?.Dispose(); _marbleBitmap = null;
            _yellowSphereBrush?.Dispose(); _yellowSphereBrush = null;
            _device = null;
        }

        private void BuildResources()
        {
            if (_device == null) return;
            _marbleBrush?.Dispose();
            _marbleBitmap?.Dispose();
            _yellowSphereBrush?.Dispose();

            // Pre-bake iconic 1993 3DO grey-teal diagonal veined marble texture (256x256 seamless)
            const int Size = 256;
            byte[] pixels = new byte[Size * Size * 4];
            for (int y = 0; y < Size; y++)
            {
                float ny = (y / (float)Size) * MathF.PI * 2f;
                for (int x = 0; x < Size; x++)
                {
                    float nx = (x / (float)Size) * MathF.PI * 2f;
                    float warp =
                        MathF.Sin(nx * 2f + ny * 1f) * 1.1f +
                        MathF.Sin(nx * 3f - ny * 4f) * 0.55f +
                        MathF.Cos(nx * 5f + ny * 3f) * 0.30f +
                        MathF.Sin(nx * 8f - ny * 7f) * 0.16f +
                        MathF.Cos(nx * 13f + ny * 11f) * 0.08f;

                    float vein = MathF.Sin((nx * 2f - ny * 2f) + warp * 2.15f);
                    float ridge = MathF.Pow(MathF.Abs(vein), 0.55f);
                    float grain = 0.5f + 0.5f * MathF.Sin(nx * 17f + ny * 19f + warp * 4f);
                    float tone = Math.Clamp(0.36f + ridge * 0.44f + grain * 0.09f, 0f, 1f);

                    byte r = (byte)Math.Clamp(tone * 172f + 16f, 0f, 255f);
                    byte g = (byte)Math.Clamp(tone * 190f + 22f, 0f, 255f);
                    byte b = (byte)Math.Clamp(tone * 184f + 20f, 0f, 255f);

                    int idx = (y * Size + x) * 4;
                    pixels[idx + 0] = b;
                    pixels[idx + 1] = g;
                    pixels[idx + 2] = r;
                    pixels[idx + 3] = 255;
                }
            }

            _marbleBitmap = CanvasBitmap.CreateFromBytes(
                _device, pixels, Size, Size, DirectXPixelFormat.B8G8R8A8UIntNormalized);
            _marbleBrush = new CanvasImageBrush(_device, _marbleBitmap)
            {
                ExtendX = CanvasEdgeBehavior.Wrap,
                ExtendY = CanvasEdgeBehavior.Wrap,
                Interpolation = CanvasImageInterpolation.Linear
            };

            _yellowSphereBrush = new CanvasRadialGradientBrush(_device, new[]
            {
                new CanvasGradientStop { Position = 0.0f, Color = Color.FromArgb(255, 255, 255, 200) },
                new CanvasGradientStop { Position = 0.35f, Color = Color.FromArgb(255, 246, 232, 34) },
                new CanvasGradientStop { Position = 0.78f, Color = Color.FromArgb(255, 194, 176, 12) },
                new CanvasGradientStop { Position = 1.0f, Color = Color.FromArgb(255, 122, 110, 8) }
            });
        }

        public void Update(AudioData data, TimeSpan elapsed)
        {
            float dt = Math.Clamp((float)elapsed.TotalSeconds, 0.001f, 0.05f);
            _time += dt;
            _bgCycleTimer += dt;

            float rawEnergy = 0f;
            if (data.BandLevels != null && data.BandLevels.Length > 0)
            {
                int n = data.BandLevels.Length;
                float bass = 0f, mid = 0f, treble = 0f;
                int bEnd = Math.Min(6, n);
                int mStart = Math.Min(6, n), mEnd = Math.Min(16, n);
                int tStart = Math.Min(16, n), tEnd = Math.Min(26, n);
                for (int i = 0; i < bEnd; i++) bass += data.BandLevels[i];
                bass /= Math.Max(1, bEnd);
                for (int i = mStart; i < mEnd; i++) mid += data.BandLevels[i];
                mid /= Math.Max(1, mEnd - mStart);
                for (int i = tStart; i < tEnd; i++) treble += data.BandLevels[i];
                treble /= Math.Max(1, tEnd - tStart);

                _smoothBass += (bass - _smoothBass) * 0.28f;
                _smoothMid += (mid - _smoothMid) * 0.26f;
                _smoothTreble += (treble - _smoothTreble) * 0.26f;
                _beatPulse = Math.Max(_beatPulse * MathF.Pow(0.05f, dt), data.Beat);
                rawEnergy = bass + mid + treble;
            }
            else
            {
                _smoothBass *= MathF.Pow(0.08f, dt);
                _smoothMid *= MathF.Pow(0.08f, dt);
                _smoothTreble *= MathF.Pow(0.08f, dt);
                _beatPulse *= MathF.Pow(0.04f, dt);
            }

            // Smooth activity gate: goes to 0 when music is paused/silent so carpet stays flat & calm
            float targetActivity = rawEnergy > 0.015f ? Math.Clamp(rawEnergy * 2.2f, 0f, 1f) : 0f;
            _audioActivity += (targetActivity - _audioActivity) * MathF.Min(1f, dt * (targetActivity > _audioActivity ? 8f : 3.5f));

            // Wave phase only advances with audio energy
            _wavePhase += _audioActivity * (2.2f + _smoothBass * 3.8f + _beatPulse * 2.0f) * dt;

            // Gentle glide when calm, faster runway slide with music
            float rowsPerSec = 0.65f + _audioActivity * (1.8f + _smoothBass * 2.8f + _beatPulse * 1.1f);
            _scrollZ += rowsPerSec * dt;

            // Inject live audio amplitude at the far end so subtle ripples travel along the flat carpet
            float liveEnergy = _audioActivity * (_smoothBass * 0.60f + _smoothMid * 0.35f + _beatPulse * 0.25f);
            _waveHistory[0] += (liveEnergy - _waveHistory[0]) * MathF.Min(1f, dt * 12f);

            while (_scrollZ >= 1.0f)
            {
                _scrollZ -= 1.0f;
                _rowCounter++;
                for (int r = GridRows - 1; r > 0; r--)
                    _waveHistory[r] = _waveHistory[r - 1];
                _waveHistory[0] = liveEnergy;
            }
        }

        public void Draw(CanvasDrawingSession ds)
        {
            if (_device == null || _width <= 0 || _height <= 0) return;

            // 1. Marbled 3DO stone backdrop (periodically visiting classic 3DO deep royal navy)
            float navyWave = MathF.Sin(_bgCycleTimer * 0.22f - 0.6f);
            float navyMix = Math.Clamp((navyWave - 0.45f) / 0.45f, 0f, 1f);

            if (_marbleBrush != null)
            {
                float tileScale = MathF.Max(_width, _height) / 480f;
                float scrollPx = _time * 12f;
                _marbleBrush.Transform =
                    Matrix3x2.CreateScale(tileScale, tileScale) *
                    Matrix3x2.CreateTranslation(scrollPx * 0.5f, scrollPx * 0.85f);
                ds.FillRectangle(0, 0, _width, _height, _marbleBrush);
            }
            else
            {
                ds.Clear(Color.FromArgb(255, 118, 134, 132));
            }

            if (navyMix > 0.01f)
            {
                byte na = (byte)(navyMix * 255f);
                ds.FillRectangle(0, 0, _width, _height, Color.FromArgb(na, 8, 26, 82));
            }

            // 2. Build the ONE unified connected 3D undulating carpet mesh (4x15 shared vertices)
            float cx = _width * 0.5f;
            float horizonY = _height * 0.07f;
            float groundY = _height * 0.22f;
            float focal = MathF.Min(_width, _height) * 1.18f;

            // Keep the carpet flat at rest; subtle roll & sway ONLY when music plays
            float globalRoll = MathF.Sin(_time * 0.75f) * _audioActivity * (0.04f + _smoothMid * 0.08f);
            float cosRoll = MathF.Cos(globalRoll);
            float sinRoll = MathF.Sin(globalRoll);

            for (int r = 0; r < GridRows; r++)
            {
                float rowPos = (r + _scrollZ) / (float)RowCount; // 0 = far horizon, 1+ = foreground
                float z = 14.2f - rowPos * 11.9f;
                if (z < 1.1f) z = 1.1f;
                float invZ = 1f / z;

                // Subtle, flatter wave amplitude — strictly zero when music is silent/paused
                float hist = _waveHistory[r];
                float clothAmp = _audioActivity * (hist * 0.42f + _smoothBass * 0.16f);

                // Subtle horizontal ribbon sway (strictly audio-gated)
                float ribbonSwayX = MathF.Sin(_time * 0.95f - rowPos * 3.2f) * _audioActivity * (0.14f + _smoothMid * 0.28f);
                // Gentle longitudinal ripple across the flat carpet
                float longWaveY = MathF.Sin(_wavePhase - rowPos * 5.8f) * clothAmp;

                for (int c = 0; c < GridCols; c++)
                {
                    float laneX = (c - LaneCount * 0.5f) * 1.48f;
                    float crossWaveY = MathF.Cos(_wavePhase * 0.7f + c * 1.1f - rowPos * 3.0f) * _audioActivity * _smoothTreble * 0.12f;

                    float wx = laneX * cosRoll + ribbonSwayX;
                    float tiltY = laneX * sinRoll;
                    float waveLift = longWaveY + crossWaveY + tiltY;

                    float worldY = 1.68f - waveLift;
                    float echoWorldY = worldY + (0.08f + hist * 0.24f);
                    float shadowWorldY = 1.98f;

                    _meshHeight[c, r] = waveLift;
                    _meshPts[c, r] = new Vector2(cx + wx * focal * invZ, horizonY + groundY + worldY * focal * invZ);
                    _echoPts[c, r] = new Vector2(cx + wx * focal * invZ, horizonY + groundY + echoWorldY * focal * invZ);
                    _shadowPts[c, r] = new Vector2(cx + wx * focal * invZ, horizonY + groundY + shadowWorldY * focal * invZ);
                }
            }

            // 3. Draw every woven cell back-to-front using the shared waving-carpet vertices!
            for (int r = 0; r < RowCount; r++)
            {
                float rowPos = (r + 0.5f + _scrollZ) / (float)RowCount;
                float farFade = Math.Clamp(rowPos * 4.5f, 0f, 1f);
                float nearFade = Math.Clamp((1.05f - rowPos) * 7.5f, 0f, 1f);
                float alpha = farFade * nearFade;
                if (alpha < 0.02f) continue;

                // Cyclic row offset anchored to _rowCounter so symbols slide smoothly with the mesh!
                int rowPhase = ((_rowCounter - r) % 3 + 3) % 3;

                for (int lane = 0; lane < LaneCount; lane++)
                {
                    int shapeType = (rowPhase + lane) % 3;

                    // Exact 4 shared corners of this carpet cell (P00=far-left, P10=far-right, P11=near-right, P01=near-left)
                    Vector2 p00 = _meshPts[lane, r];
                    Vector2 p10 = _meshPts[lane + 1, r];
                    Vector2 p11 = _meshPts[lane + 1, r + 1];
                    Vector2 p01 = _meshPts[lane, r + 1];

                    Vector2 e00 = _echoPts[lane, r];
                    Vector2 e10 = _echoPts[lane + 1, r];
                    Vector2 e11 = _echoPts[lane + 1, r + 1];
                    Vector2 e01 = _echoPts[lane, r + 1];

                    Vector2 s00 = _shadowPts[lane, r];
                    Vector2 s10 = _shadowPts[lane + 1, r];
                    Vector2 s11 = _shadowPts[lane + 1, r + 1];
                    Vector2 s01 = _shadowPts[lane, r + 1];

                    // Subtle directional wave shading based on cloth slope (front-to-back & left-to-right tilt)
                    float slopeZ = (_meshHeight[lane, r + 1] - _meshHeight[lane, r]);
                    float shade = Math.Clamp(0.92f + slopeZ * 0.28f + _beatPulse * 0.08f, 0.68f, 1.25f);

                    DrawWovenCellShape(ds, shapeType, p00, p10, p11, p01, e00, e10, e11, e01, s00, s10, s11, s01, shade, alpha, navyMix);
                }
            }
        }

        private void DrawWovenCellShape(
            CanvasDrawingSession ds, int shapeType,
            Vector2 p00, Vector2 p10, Vector2 p11, Vector2 p01,
            Vector2 e00, Vector2 e10, Vector2 e11, Vector2 e01,
            Vector2 s00, Vector2 s10, Vector2 s11, Vector2 s01,
            float shade, float alpha, float navyMix)
        {
            byte shadowA = (byte)Math.Clamp(alpha * (navyMix > 0.5f ? 38f : 56f), 0f, 85f);
            byte echoA = (byte)Math.Clamp(alpha * 92f, 0f, 120f);
            byte mainA = (byte)Math.Clamp(alpha * 246f, 0f, 255f);

            if (shapeType == 0)
            {
                // ── PURPLE 3DO CURVED BLOCK (warped into connected carpet cell) ──
                MapUvPoly(BlockUv, _blockPts, s00, s10, s11, s01);
                FillPoly(ds, _blockPts, Color.FromArgb(shadowA, 22, 8, 40));

                MapUvPoly(BlockUv, _blockPts, e00, e10, e11, e01);
                FillPoly(ds, _blockPts, Color.FromArgb(echoA, 120, 26, 200));

                MapUvPoly(BlockUv, _blockPts, p00, p10, p11, p01);
                byte r = (byte)Math.Clamp(124f * shade, 0f, 220f);
                byte g = (byte)Math.Clamp(22f * shade, 0f, 95f);
                byte b = (byte)Math.Clamp(202f * shade, 0f, 255f);
                FillPoly(ds, _blockPts, Color.FromArgb(mainA, r, g, b));

                // Subtle top bevel glint
                ds.DrawLine(_blockPts[0], _blockPts[1], Color.FromArgb((byte)(alpha * 115f), 220, 165, 255), 1.3f);
            }
            else if (shapeType == 1)
            {
                // ── GLOSSY YELLOW 3DO OVOID (warped into connected carpet cell) ──
                MapUvPoly(OvalUv, _ovalPts, s00, s10, s11, s01);
                FillPoly(ds, _ovalPts, Color.FromArgb(shadowA, 38, 34, 8));

                MapUvPoly(OvalUv, _ovalPts, e00, e10, e11, e01);
                FillPoly(ds, _ovalPts, Color.FromArgb(echoA, 225, 205, 32));

                MapUvPoly(OvalUv, _ovalPts, p00, p10, p11, p01);
                if (_yellowSphereBrush != null)
                {
                    Vector2 center = (p00 + p10 + p11 + p01) * 0.25f;
                    float rx = MathF.Max(4f, Vector2.Distance(p00, p10) * 0.48f);
                    float ry = MathF.Max(3f, Vector2.Distance(p00, p01) * 0.48f);
                    _yellowSphereBrush.Center = center;
                    _yellowSphereBrush.OriginOffset = new Vector2(-rx * 0.28f, -ry * 0.30f);
                    _yellowSphereBrush.RadiusX = rx * 1.1f;
                    _yellowSphereBrush.RadiusY = ry * 1.1f;
                    _yellowSphereBrush.Opacity = alpha;
                    using (var geo = CanvasGeometry.CreatePolygon(ds, _ovalPts))
                    {
                        ds.FillGeometry(geo, _yellowSphereBrush);
                        ds.DrawGeometry(geo, Color.FromArgb((byte)(alpha * 115f), 96, 86, 6), 1.1f);
                    }
                }
                else
                {
                    FillPoly(ds, _ovalPts, Color.FromArgb(mainA, 236, 220, 28));
                }
            }
            else
            {
                // ── CRIMSON RED 3DO DIAMOND (warped into connected carpet cell) ──
                MapUvPoly(DiamondUv, _diamondPts, s00, s10, s11, s01);
                FillPoly(ds, _diamondPts, Color.FromArgb(shadowA, 42, 6, 6));

                MapUvPoly(DiamondUv, _diamondPts, e00, e10, e11, e01);
                FillPoly(ds, _diamondPts, Color.FromArgb(echoA, 222, 34, 34));

                MapUvPoly(DiamondUv, _diamondPts, p00, p10, p11, p01);
                byte r = (byte)Math.Clamp(225f * shade, 0f, 255f);
                byte g = (byte)Math.Clamp(24f * shade, 0f, 95f);
                byte b = (byte)Math.Clamp(22f * shade, 0f, 75f);
                FillPoly(ds, _diamondPts, Color.FromArgb(mainA, r, g, b));

                ds.DrawLine(_diamondPts[0], _diamondPts[1], Color.FromArgb((byte)(alpha * 110f), 255, 160, 150), 1.2f);
            }
        }

        private static void MapUvPoly(
            Vector2[] uvs, Vector2[] dst,
            Vector2 p00, Vector2 p10, Vector2 p11, Vector2 p01)
        {
            for (int i = 0; i < uvs.Length; i++)
            {
                float u = uvs[i].X;
                float v = uvs[i].Y;
                Vector2 top = Vector2.Lerp(p00, p10, u);
                Vector2 bot = Vector2.Lerp(p01, p11, u);
                dst[i] = Vector2.Lerp(top, bot, v);
            }
        }

        private static void FillPoly(CanvasDrawingSession ds, Vector2[] pts, Color color)
        {
            using (var geo = CanvasGeometry.CreatePolygon(ds, pts))
                ds.FillGeometry(geo, color);
        }

        public void ConfigurePipeline(PostProcessPipeline pipeline)
        {
            pipeline.FeedbackOpacity = 0.24f;
            pipeline.FeedbackZoom = 1.002f;
            pipeline.FeedbackDecay = 0.04f;
            pipeline.BloomEnabled = true;
            pipeline.BloomAmount = 0.20f;
            pipeline.BloomBlur = 5.0f;
            pipeline.BloomThreshold = 0.42f;
            pipeline.VignetteEnabled = true;
            pipeline.VignetteAmount = 0.22f;
        }
    }
}
