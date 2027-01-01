using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace XFiles.Visualizers.Visualizers
{
    /// <summary>
    /// True optical mirror-chamber kaleidoscope visualizer.
    /// Renders an animated chamber of stained-glass gems, facets, arcs, ribbons,
    /// and audio-reactive crystal elements into an offscreen source texture, then
    /// clips and mirror-tiles 12 symmetrical 30-degree wedges (alternating direct
    /// and reflected transforms) so every single detail mirrors seamlessly across
    /// all 6 mirror planes — just like peering through a real glass kaleidoscope.
    /// </summary>
    public sealed class KaleidoscopeVisualizer : IAudioVisualizer
    {
        public string Name => "Kaleidoscope";
        public string Id => "kaleidoscope";

        private CanvasDevice _device;
        private float _width, _height, _time;
        private float _chamberAngle, _viewRotation, _hueDrift;

        private const int Symmetry = 12; // 6 mirror pairs (30 deg per wedge)
        private const int SourceSize = 512;

        // Cached GPU resources (created on init/resize, zero per-frame allocations)
        private CanvasRenderTarget _chamberTarget;
        private CanvasGeometry _wedgeClip;
        private CanvasRadialGradientBrush _chamberBgBrush;
        private CanvasRadialGradientBrush _eyepieceMaskBrush;
        private float _cachedW, _cachedH, _cachedDpi;
        private float _wedgeRadius;

        // Audio smoothing
        private readonly float[] _smoothBands = new float[AudioData.BandCount];
        private float _smoothBass, _smoothMid, _smoothTreble, _smoothBeat;
        private float _beatPulse;
        private const float AudioSmooth = 0.22f;

        // Tumbling stained-glass gems / beads inside the optical chamber
        private enum GemKind { Diamond, Circle, Ring, Triangle, Petal, Crescent }

        private struct GlassGem
        {
            public float OrbitR;
            public float OrbitAngle;
            public float OrbitSpeed;
            public float RadialSpeed;
            public float RadialPhase;
            public float Spin;
            public float SpinSpeed;
            public float Size;
            public float HueOffset;
            public float Alpha;
            public int BandIndex;
            public GemKind Kind;
        }

        private const int GemCount = 54;
        private readonly GlassGem[] _gems = new GlassGem[GemCount];
        private readonly Vector2[] _diamondPts = new Vector2[4];
        private readonly Vector2[] _triPts = new Vector2[3];
        private readonly Random _rng = new Random(2026);

        public void Initialize(CanvasDevice device)
        {
            _device = device;
            InitGems();
        }

        public void Resize(float width, float height)
        {
            _width = width;
            _height = height;
        }

        public void Dispose()
        {
            DisposeGpuResources();
            _device = null;
        }

        private void DisposeGpuResources()
        {
            _chamberTarget?.Dispose(); _chamberTarget = null;
            _wedgeClip?.Dispose(); _wedgeClip = null;
            _chamberBgBrush?.Dispose(); _chamberBgBrush = null;
            _eyepieceMaskBrush?.Dispose(); _eyepieceMaskBrush = null;
            _cachedW = 0;
            _cachedH = 0;
        }

        private void EnsureGpuResources(float dpi)
        {
            if (_device == null || _width <= 0 || _height <= 0) return;
            if (dpi <= 0f) dpi = 96f;
            if (_chamberTarget != null && MathF.Abs(_cachedW - _width) < 1f && MathF.Abs(_cachedH - _height) < 1f && MathF.Abs(_cachedDpi - dpi) < 0.5f)
                return;

            DisposeGpuResources();
            _cachedW = _width;
            _cachedH = _height;
            _cachedDpi = dpi;

            _chamberTarget = new CanvasRenderTarget(
                _device, SourceSize, SourceSize, dpi,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);

            // Radius that covers the full screen diagonal from center (or crisp full-bleed optical aperture)
            _wedgeRadius = MathF.Sqrt(_width * _width + _height * _height) * 0.54f;

            // Single 30-degree wedge geometry anchored at (0, 0) with tiny angular overlap (0.008 rad)
            // to eliminate hairline sub-pixel seams between mirrored slices
            float halfAngle = (MathF.PI / Symmetry) + 0.008f;
            using (var pb = new CanvasPathBuilder(_device))
            {
                pb.BeginFigure(0f, 0f);
                pb.AddLine(MathF.Cos(-halfAngle) * _wedgeRadius, MathF.Sin(-halfAngle) * _wedgeRadius);
                pb.AddArc(
                    new Vector2(MathF.Cos(halfAngle) * _wedgeRadius, MathF.Sin(halfAngle) * _wedgeRadius),
                    _wedgeRadius, _wedgeRadius, 0f, CanvasSweepDirection.Clockwise, CanvasArcSize.Small);
                pb.EndFigure(CanvasFigureLoop.Closed);
                _wedgeClip = CanvasGeometry.CreatePath(pb);
            }

            _chamberBgBrush = new CanvasRadialGradientBrush(_device, new[]
            {
                new CanvasGradientStop { Position = 0.0f, Color = Color.FromArgb(255, 22, 10, 44) },
                new CanvasGradientStop { Position = 0.55f, Color = Color.FromArgb(255, 8, 5, 22) },
                new CanvasGradientStop { Position = 1.0f, Color = Color.FromArgb(255, 2, 1, 8) }
            })
            {
                Center = new Vector2(SourceSize * 0.35f, SourceSize * 0.5f),
                RadiusX = SourceSize * 0.85f,
                RadiusY = SourceSize * 0.85f
            };

            // Subtle circular optical tube shadow near outer corners
            float tubeR = MathF.Max(_width, _height) * 0.58f;
            _eyepieceMaskBrush = new CanvasRadialGradientBrush(_device, new[]
            {
                new CanvasGradientStop { Position = 0.0f, Color = Color.FromArgb(0, 0, 0, 0) },
                new CanvasGradientStop { Position = 0.72f, Color = Color.FromArgb(0, 0, 0, 0) },
                new CanvasGradientStop { Position = 0.92f, Color = Color.FromArgb(140, 2, 1, 8) },
                new CanvasGradientStop { Position = 1.0f, Color = Color.FromArgb(235, 1, 0, 4) }
            })
            {
                Center = new Vector2(_width * 0.5f, _height * 0.5f),
                RadiusX = tubeR,
                RadiusY = tubeR
            };
        }

        private void InitGems()
        {
            var kinds = (GemKind[])Enum.GetValues(typeof(GemKind));
            for (int i = 0; i < GemCount; i++)
            {
                float tier = (float)i / GemCount;
                _gems[i] = new GlassGem
                {
                    OrbitR = 0.08f + tier * 0.84f,
                    OrbitAngle = (float)(_rng.NextDouble() * Math.PI * 2.0),
                    OrbitSpeed = (0.14f + (float)_rng.NextDouble() * 0.38f) * (_rng.Next(2) == 0 ? 1f : -1f),
                    RadialSpeed = 0.3f + (float)_rng.NextDouble() * 0.7f,
                    RadialPhase = (float)(_rng.NextDouble() * Math.PI * 2.0),
                    Spin = (float)(_rng.NextDouble() * Math.PI * 2.0),
                    SpinSpeed = (0.4f + (float)_rng.NextDouble() * 1.4f) * (_rng.Next(2) == 0 ? 1f : -1f),
                    Size = 14f + (float)_rng.NextDouble() * 44f,
                    HueOffset = (float)_rng.NextDouble(),
                    Alpha = 0.45f + (float)_rng.NextDouble() * 0.45f,
                    BandIndex = i % AudioData.BandCount,
                    Kind = kinds[i % kinds.Length]
                };
            }
        }

        public void Update(AudioData data, TimeSpan elapsed)
        {
            float dt = Math.Clamp((float)elapsed.TotalSeconds, 0.001f, 0.05f);
            _time += dt;

            if (data.BandLevels == null || data.BandLevels.Length == 0) return;
            int n = data.BandLevels.Length;

            float bass = 0, mid = 0, treble = 0;
            int bEnd = Math.Min(6, n);
            int mStart = Math.Min(8, n), mEnd = Math.Min(16, n);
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
            _beatPulse = Math.Max(_beatPulse * MathF.Pow(0.08f, dt), data.Beat);

            int bc = Math.Min(AudioData.BandCount, n);
            for (int i = 0; i < bc; i++)
                _smoothBands[i] += (data.BandLevels[i] - _smoothBands[i]) * AudioSmooth;

            // Smooth optical barrel rotation + tumbling gem chamber motion
            _chamberAngle += (0.28f + _smoothMid * 0.65f + _beatPulse * 0.45f) * dt;
            _viewRotation += (0.09f + _smoothBass * 0.18f) * dt;
            _hueDrift = (_hueDrift + (0.025f + _smoothTreble * 0.045f) * dt) % 1f;

            for (int i = 0; i < GemCount; i++)
            {
                var g = _gems[i];
                g.OrbitAngle += g.OrbitSpeed * (1f + _smoothMid * 1.1f) * dt;
                g.Spin += g.SpinSpeed * (1f + _smoothTreble * 1.2f) * dt;
                _gems[i] = g;
            }
        }

        public void Draw(CanvasDrawingSession ds)
        {
            if (_device == null || _width <= 0 || _height <= 0) return;
            EnsureGpuResources(ds.Dpi);
            if (_chamberTarget == null || _wedgeClip == null) return;

            // 1. Render the animated stained-glass gem chamber into _chamberTarget
            DrawSourceChamber();

            // 2. Mirror-tile the 30-degree wedge 12 times around screen center
            ds.Clear(Color.FromArgb(255, 3, 1, 10));
            float cx = _width * 0.5f;
            float cy = _height * 0.5f;
            float sliceAngle = (MathF.PI * 2f) / Symmetry;

            // Scale source chamber to span the full wedge radius
            float imgScale = (_wedgeRadius * 1.04f) / SourceSize;
            float zoomPulse = 1.0f + _smoothBass * 0.14f + _beatPulse * 0.08f;
            float finalScale = imgScale * zoomPulse;

            // Source region anchored so left-middle (0, SourceSize/2) sits at the kaleidoscope apex (0,0)
            var destRect = new Rect(0, -SourceSize * 0.5f * finalScale, SourceSize * finalScale, SourceSize * finalScale);
            var srcRect = new Rect(0, 0, SourceSize, SourceSize);

            var savedTransform = ds.Transform;

            for (int s = 0; s < Symmetry; s++)
            {
                bool mirror = (s & 1) == 1;
                float angle = s * sliceAngle + _viewRotation;

                // Mirror odd slices vertically across the wedge bisector so adjacent edges match pixel-for-pixel
                Matrix3x2 mat = mirror
                    ? Matrix3x2.CreateScale(1f, -1f) * Matrix3x2.CreateRotation(angle) * Matrix3x2.CreateTranslation(cx, cy)
                    : Matrix3x2.CreateRotation(angle) * Matrix3x2.CreateTranslation(cx, cy);

                ds.Transform = mat;
                using (ds.CreateLayer(1f, _wedgeClip))
                {
                    ds.DrawImage(_chamberTarget, destRect, srcRect, 1f, CanvasImageInterpolation.Linear);
                }
            }

            ds.Transform = savedTransform;

            // 3. Subtle mirror-seam crystal glints & circular eyepiece frame
            DrawOpticalFinish(ds, cx, cy);
        }

        private void DrawSourceChamber()
        {
            using (var cds = _chamberTarget.CreateDrawingSession())
            {
                if (_chamberBgBrush != null)
                    cds.FillRectangle(0, 0, SourceSize, SourceSize, _chamberBgBrush);
                else
                    cds.Clear(Color.FromArgb(255, 8, 4, 20));

                float cy = SourceSize * 0.5f;
                var stroke = AudioVisualizerBase.RoundCapStroke;

                // Layer A: Flowing stained-glass spectrum ribbons (curves that create interlocking petals when mirrored!)
                for (int r = 0; r < 4; r++)
                {
                    float baseX = SourceSize * (0.18f + r * 0.22f);
                    float hue = (_hueDrift + r * 0.22f) % 1f;
                    Color col = HslToRgb(hue, 0.88f, 0.48f + _smoothMid * 0.15f);
                    byte a = (byte)(95 + _smoothBass * 75);

                    float prevX = 0, prevY = 0;
                    const int steps = 20;
                    for (int k = 0; k <= steps; k++)
                    {
                        float t = k / (float)steps;
                        float y = t * SourceSize;
                        int band = (r * 7 + k) % AudioData.BandCount;
                        float lvl = _smoothBands[band];
                        float wave = MathF.Sin(t * MathF.PI * 3f + _chamberAngle * (1.2f + r * 0.3f) + r) * (36f + lvl * 80f);
                        float x = baseX + wave;
                        if (k > 0)
                        {
                            cds.DrawLine(prevX, prevY, x, y, Color.FromArgb((byte)(a * 0.4f), col.R, col.G, col.B), 16f + lvl * 18f, stroke);
                            cds.DrawLine(prevX, prevY, x, y, Color.FromArgb(a, col.R, col.G, col.B), 4.5f + lvl * 5f, stroke);
                        }
                        prevX = x;
                        prevY = y;
                    }
                }

                // Layer B: Tumbling faceted stained-glass gems, diamonds, rings & petals
                // Because the chamber spans the wedge apex (0, cy) to outer rim (SourceSize, cy),
                // placing gems in polar coordinates around a shifting focal center produces classic
                // continuously morphing mandala rosettes!
                float focusX = SourceSize * (0.46f + MathF.Sin(_chamberAngle * 0.45f) * 0.14f);
                float focusY = cy + MathF.Cos(_chamberAngle * 0.37f) * SourceSize * 0.18f;

                for (int i = 0; i < GemCount; i++)
                {
                    var g = _gems[i];
                    float bandLvl = _smoothBands[g.BandIndex];
                    float r = (g.OrbitR + MathF.Sin(_time * g.RadialSpeed + g.RadialPhase) * 0.08f) * SourceSize * 0.56f;
                    float gx = focusX + MathF.Cos(g.OrbitAngle + _chamberAngle * 0.35f) * r;
                    float gy = focusY + MathF.Sin(g.OrbitAngle + _chamberAngle * 0.35f) * r;

                    float sz = g.Size * (0.78f + bandLvl * 0.72f + _beatPulse * 0.22f);
                    float hue = (_hueDrift + g.HueOffset + bandLvl * 0.08f) % 1f;
                    Color fill = HslToRgb(hue, 0.90f, 0.46f + bandLvl * 0.22f);
                    Color rim = HslToRgb(hue + 0.08f, 0.95f, 0.78f);
                    byte fa = (byte)Math.Clamp(g.Alpha * (165f + bandLvl * 90f), 55f, 235f);
                    byte ra = (byte)Math.Clamp(fa * 0.95f, 80f, 255f);

                    switch (g.Kind)
                    {
                        case GemKind.Diamond:
                            DrawFacetedDiamond(cds, gx, gy, sz, g.Spin, Color.FromArgb(fa, fill.R, fill.G, fill.B), Color.FromArgb(ra, rim.R, rim.G, rim.B));
                            break;
                        case GemKind.Triangle:
                            DrawFacetedTriangle(cds, gx, gy, sz, g.Spin, Color.FromArgb(fa, fill.R, fill.G, fill.B), Color.FromArgb(ra, rim.R, rim.G, rim.B));
                            break;
                        case GemKind.Ring:
                            cds.DrawCircle(gx, gy, sz * 0.75f, Color.FromArgb((byte)(fa * 0.45f), fill.R, fill.G, fill.B), 8f);
                            cds.DrawCircle(gx, gy, sz * 0.75f, Color.FromArgb(ra, rim.R, rim.G, rim.B), 2.5f);
                            break;
                        case GemKind.Petal:
                            DrawPetal(cds, gx, gy, sz, g.Spin, Color.FromArgb(fa, fill.R, fill.G, fill.B), Color.FromArgb(ra, rim.R, rim.G, rim.B));
                            break;
                        case GemKind.Crescent:
                            cds.FillCircle(gx, gy, sz * 0.62f, Color.FromArgb(fa, fill.R, fill.G, fill.B));
                            cds.FillCircle(gx + MathF.Cos(g.Spin) * sz * 0.26f, gy + MathF.Sin(g.Spin) * sz * 0.26f,
                                sz * 0.48f, Color.FromArgb(190, 10, 4, 24));
                            break;
                        default: // Circle jewel with specular glint
                            cds.FillCircle(gx, gy, sz * 0.65f, Color.FromArgb(fa, fill.R, fill.G, fill.B));
                            cds.DrawCircle(gx, gy, sz * 0.65f, Color.FromArgb(ra, rim.R, rim.G, rim.B), 2f);
                            cds.FillCircle(gx - sz * 0.18f, gy - sz * 0.18f, sz * 0.2f, Color.FromArgb(180, 255, 255, 255));
                            break;
                    }
                }

                // Layer C: Audio-reactive crystal prism spikes near apex (forms a crisp pulsing lotus/star core when mirrored!)
                for (int b = 0; b < 12; b++)
                {
                    float lvl = _smoothBands[b * 2];
                    float px = 16f + b * (SourceSize * 0.075f);
                    float py = cy + MathF.Sin(_chamberAngle * 1.4f + b * 0.6f) * (18f + lvl * 55f);
                    float radius = 6f + lvl * 28f;
                    Color c = HslToRgb((_hueDrift + b * 0.07f) % 1f, 0.95f, 0.65f);
                    cds.FillCircle(px, py, radius, Color.FromArgb((byte)(110 + lvl * 130), c.R, c.G, c.B));
                    cds.FillCircle(px, py, radius * 0.35f, Color.FromArgb(200, 255, 255, 245));
                }
            }
        }

        private void DrawFacetedDiamond(CanvasDrawingSession ds, float x, float y, float sz, float angle, Color fill, Color rim)
        {
            float c = MathF.Cos(angle), s = MathF.Sin(angle);
            float rx = sz * 0.95f, ry = sz * 0.52f;
            _diamondPts[0] = new Vector2(x + c * rx, y + s * rx);
            _diamondPts[1] = new Vector2(x - s * ry, y + c * ry);
            _diamondPts[2] = new Vector2(x - c * rx, y - s * rx);
            _diamondPts[3] = new Vector2(x + s * ry, y - c * ry);
            using (var geo = CanvasGeometry.CreatePolygon(ds, _diamondPts))
            {
                ds.FillGeometry(geo, fill);
                ds.DrawGeometry(geo, rim, 2f);
            }
            ds.DrawLine(_diamondPts[0], _diamondPts[2], Color.FromArgb(110, 255, 255, 255), 1.2f);
        }

        private void DrawFacetedTriangle(CanvasDrawingSession ds, float x, float y, float sz, float angle, Color fill, Color rim)
        {
            for (int k = 0; k < 3; k++)
            {
                float a = angle + k * (MathF.PI * 2f / 3f);
                _triPts[k] = new Vector2(x + MathF.Cos(a) * sz * 0.78f, y + MathF.Sin(a) * sz * 0.78f);
            }
            using (var geo = CanvasGeometry.CreatePolygon(ds, _triPts))
            {
                ds.FillGeometry(geo, fill);
                ds.DrawGeometry(geo, rim, 2f);
            }
        }

        private static void DrawPetal(CanvasDrawingSession ds, float x, float y, float sz, float angle, Color fill, Color rim)
        {
            var prev = ds.Transform;
            ds.Transform = Matrix3x2.CreateRotation(angle) * Matrix3x2.CreateTranslation(x, y);
            ds.FillEllipse(0, 0, sz * 0.9f, sz * 0.34f, fill);
            ds.DrawEllipse(0, 0, sz * 0.9f, sz * 0.34f, rim, 1.8f);
            ds.Transform = prev;
        }

        private void DrawOpticalFinish(CanvasDrawingSession ds, float cx, float cy)
        {
            // Very delicate mirror-seam reflections (gives authentic optical glass-prism depth)
            float sliceAngle = (MathF.PI * 2f) / Symmetry;
            float halfAngle = sliceAngle * 0.5f;
            byte seamA = (byte)Math.Clamp(16f + _smoothTreble * 26f, 12f, 44f);
            Color seamCol = Color.FromArgb(seamA, 225, 240, 255);
            for (int s = 0; s < Symmetry; s++)
            {
                float a = s * sliceAngle + halfAngle + _viewRotation;
                ds.DrawLine(cx, cy, cx + MathF.Cos(a) * _wedgeRadius, cy + MathF.Sin(a) * _wedgeRadius, seamCol, 0.8f);
            }

            // Subtle optical eyepiece rim shading at far corners
            if (_eyepieceMaskBrush != null)
            {
                ds.FillRectangle(0, 0, _width, _height, _eyepieceMaskBrush);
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
            pipeline.Rotation = 0.002f;
            pipeline.FeedbackOpacity = 0.52f;
            pipeline.FeedbackZoom = 1.010f;
            pipeline.FeedbackDecay = 0.018f;
            pipeline.BloomEnabled = true;
            pipeline.BloomAmount = 0.36f;
            pipeline.BloomBlur = 7.5f;
            pipeline.BloomThreshold = 0.26f;
            pipeline.VignetteEnabled = true;
            pipeline.VignetteAmount = 0.22f;
        }
    }
}
