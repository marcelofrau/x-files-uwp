using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace XFiles.Visualizers.Visualizers
{
    /// <summary>
    /// Faceted 3D low-poly mountain range scrolling under a twilight synth-dawn sky:
    /// true perspective-projected triangle mesh with per-face 3D cross-product normals,
    /// directional sunset/moonlight flat shading, snow-capped peaks sculpted by live FFT
    /// bands, and a subtle aurora-curtain VU equalizer shimmering above the skyline.
    /// Zero per-frame heap/Win2D allocations (426x240 software flat-triangle rasterizer).
    /// </summary>
    public sealed class LowPolyMountainsVisualizer : IAudioVisualizer
    {
        public string Name => "Low-Poly Peaks";
        public string Id => "low-poly-peaks";

        private const int BufW = 426;
        private const int BufH = 240;
        private const int Cols = 28;
        private const int Rows = 22;
        private const float CellW = 2.55f;
        private const float CellD = 2.35f;
        private const float HorizonFrac = 0.50f;
        private const float AudioSmooth = 0.22f;

        private readonly Vector3[,] _worldPts = new Vector3[Cols, Rows];
        private readonly float[,] _screenX = new float[Cols, Rows];
        private readonly float[,] _screenY = new float[Cols, Rows];

        private readonly float[] _vuLevels = new float[26];
        private readonly float[] _vuPeaks = new float[26];
        private float _smoothBass, _smoothMid, _smoothTreble, _smoothBeat;
        private float _time;
        private float _scrollZ;

        private CanvasDevice _device;
        private CanvasBitmap _bitmap;
        private readonly byte[] _pixels = new byte[BufW * BufH * 4];
        private float _width, _height;
        private float _dpi = 96f;
        private readonly object _resLock = new object();

        public void Initialize(CanvasDevice device)
        {
            _device = device;
        }

        public void Update(AudioData data, TimeSpan elapsed)
        {
            float dt = Math.Clamp((float)elapsed.TotalSeconds, 0.001f, 0.1f);
            _time += dt;

            if (data.BandLevels != null && data.BandLevels.Length > 0)
            {
                int n = data.BandLevels.Length;
                for (int i = 0; i < 26 && i < n; i++)
                {
                    float raw = Math.Clamp(data.BandLevels[i] * 1.40f, 0f, 1f);
                    if (raw > _vuLevels[i]) _vuLevels[i] += (raw - _vuLevels[i]) * 0.56f;
                    else _vuLevels[i] = Math.Max(0f, _vuLevels[i] - dt * 1.45f);

                    if (_vuLevels[i] >= _vuPeaks[i]) _vuPeaks[i] = _vuLevels[i];
                    else _vuPeaks[i] = Math.Max(_vuLevels[i], _vuPeaks[i] - dt * 0.35f);
                }

                float bass = AvgRange(data.BandLevels, 0, 6);
                float mid = AvgRange(data.BandLevels, 10, 16);
                float treble = AvgRange(data.BandLevels, 20, 26);

                _smoothBass += (bass - _smoothBass) * AudioSmooth;
                _smoothMid += (mid - _smoothMid) * AudioSmooth;
                _smoothTreble += (treble - _smoothTreble) * AudioSmooth;
                _smoothBeat += (data.Beat - _smoothBeat) * 0.38f;
            }

            float speed = 4.2f + _smoothBass * 5.5f + _smoothBeat * 2.5f;
            _scrollZ += speed * dt;
        }

        public void Draw(CanvasDrawingSession ds)
        {
            if (_device == null || _width <= 0f || _height <= 0f) return;

            if (ds.Dpi > 0f && MathF.Abs(ds.Dpi - _dpi) > 0.1f)
                _dpi = ds.Dpi;

            lock (_resLock)
            {
                if (_device == null) return;
                EnsureBitmap();
                if (_bitmap == null) return;

                RenderScene();
                _bitmap.SetPixelBytes(_pixels);
                ds.DrawImage(_bitmap, new Rect(0, 0, _width, _height), _bitmap.Bounds,
                    1f, CanvasImageInterpolation.Linear);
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
                _bitmap?.Dispose();
                _bitmap = null;
                _device = null;
            }
        }

        public void ConfigurePipeline(PostProcessPipeline pipeline)
        {
            pipeline.FeedbackOpacity = 0f;
            pipeline.FeedbackZoom = 1f;
            pipeline.BloomEnabled = true;
            pipeline.BloomAmount = 0.40f;
            pipeline.BloomBlur = 4.5f;
            pipeline.BloomThreshold = 0.34f;
            pipeline.VignetteEnabled = true;
            pipeline.VignetteAmount = 0.34f;
            pipeline.NoiseGrainEnabled = true;
            pipeline.NoiseGrainAmount = 0.024f;
            pipeline.NightTintEnabled = false;
            pipeline.WaterRippleEnabled = false;
        }

        private void EnsureBitmap()
        {
            if (_bitmap != null && MathF.Abs(_bitmap.Dpi - _dpi) < 0.1f) return;
            _bitmap?.Dispose();
            _bitmap = null;
            _bitmap = CanvasBitmap.CreateFromBytes(
                _device, _pixels, BufW, BufH, DirectXPixelFormat.B8G8R8A8UIntNormalized, _dpi);
        }

        private unsafe void RenderScene()
        {
            int horizonY = (int)(BufH * HorizonFrac);
            float cx = BufW * 0.5f;
            float fov = BufW * 0.70f;
            float camY = 6.8f + MathF.Sin(_time * 0.55f) * 0.75f + _smoothBass * 1.1f;
            float camSwayX = MathF.Sin(_time * 0.32f) * 4.4f;

            // Directional light (crisp side-angled sunset light for dramatic faceted mountain contrast)
            var lightDir = Vector3.Normalize(new Vector3(0.72f, 0.48f, 0.50f));

            // Integer grid scroll for rock-solid vertex locking (zero swimming facets!)
            int baseRowIdx = (int)MathF.Floor(_scrollZ / CellD);
            float fracZ = _scrollZ - baseRowIdx * CellD;

            // 1. Build 3D vertex grid & project to 2D screen space
            float halfCols = (Cols - 1) * 0.5f;
            for (int r = 0; r < Rows; r++)
            {
                int worldRow = baseRowIdx + r;
                float wz = (r + 1) * CellD - fracZ + 1.8f;
                float invZ = 1f / wz;

                for (int c = 0; c < Cols; c++)
                {
                    float wx = (c - halfCols) * CellW;
                    float h = SamplePeakHeight(c, worldRow);

                    _worldPts[c, r] = new Vector3(wx, h, wz);
                    _screenX[c, r] = cx + (wx - camSwayX) * fov * invZ;
                    _screenY[c, r] = horizonY + (camY - h) * fov * invZ;
                }
            }

            fixed (byte* pBytes = _pixels)
            {
                uint* pDst = (uint*)pBytes;

                // 2. Twilight synth-dawn sky gradient + glowing moon + stars
                float sunX = BufW * 0.64f - camSwayX * 2.2f;
                float sunY = horizonY - 46f;
                float sunR = 19f + _smoothBeat * 3.5f;
                float sunR2 = sunR * sunR;
                float haloR = sunR * 3.4f;
                float haloR2 = haloR * haloR;

                const float fogR = 52f, fogG = 30f, fogB = 72f;

                for (int y = 0; y < BufH; y++)
                {
                    uint* row = pDst + y * BufW;
                    float t = Math.Clamp((float)y / Math.Max(1, horizonY + 14), 0f, 1f);
                    float sr = 10f + 62f * t * t;
                    float sg = 14f + 26f * t * t;
                    float sb = 34f + 46f * t;

                    if (y <= horizonY + 14)
                    {
                        float dy = y - sunY;
                        float dy2 = dy * dy;
                        for (int x = 0; x < BufW; x++)
                        {
                            float r = sr, g = sg, b = sb;
                            float dx = x - sunX;
                            float d2 = dx * dx + dy2;
                            if (d2 < haloR2)
                            {
                                if (d2 < sunR2)
                                {
                                    float u = 1f - d2 / sunR2;
                                    r = 255f; g = 185f + 65f * u; b = 155f + 85f * u;
                                }
                                else
                                {
                                    float h = 1f - MathF.Sqrt(d2) / haloR;
                                    float h2 = h * h * (0.45f + _smoothBass * 0.25f);
                                    r += 210f * h2; g += 95f * h2; b += 115f * h2;
                                }
                            }
                            else if (y < horizonY - 8)
                            {
                                int st = HashInt(x, y);
                                if ((st & 511) == 0)
                                {
                                    float tw = 0.5f + 0.5f * MathF.Sin(_time * 2.1f + (st & 63));
                                    float v = (95f + 135f * tw) * (1f - t);
                                    r += v; g += v * 0.96f; b += v * 1.08f;
                                }
                            }
                            row[x] = PackRgb(r, g, b);
                        }
                    }
                    else
                    {
                        uint groundBg = PackRgb(12f, 8f, 22f);
                        for (int x = 0; x < BufW; x++) row[x] = groundBg;
                    }
                }

                // 3. Subtle disguised aurora-curtain VU equalizer shimmering in the sky above the peaks
                const int vuCount = 24;
                int span = BufW - 44;
                for (int b = 0; b < vuCount; b++)
                {
                    int x0 = 22 + b * span / vuCount + 1;
                    int x1 = 22 + (b + 1) * span / vuCount - 2;
                    float lvl = _vuLevels[b];
                    float pk = _vuPeaks[b];
                    int curH = (int)(lvl * 48f);
                    int yTop = Math.Max(4, horizonY - curH);
                    float wavePhase = MathF.Sin(_time * 1.5f + b * 0.45f) * 0.5f + 0.5f;

                    for (int y = yTop; y <= horizonY; y++)
                    {
                        float grad = 1f - (float)(y - yTop) / Math.Max(1, curH);
                        float alpha = (0.09f + 0.20f * grad) * (0.35f + lvl * 0.65f);
                        float ar = 60f + 145f * wavePhase * grad;
                        float ag = 210f * (1f - grad * 0.25f);
                        float ab = 235f;

                        uint* row = pDst + y * BufW;
                        for (int x = x0; x <= x1; x++)
                        {
                            uint bg = row[x];
                            float br = (bg >> 16) & 0xFF;
                            float bgc = (bg >> 8) & 0xFF;
                            float bb = bg & 0xFF;
                            row[x] = PackRgb(br + ar * alpha, bgc + ag * alpha, bb + ab * alpha);
                        }
                    }

                    // Soft peak aurora shimmer
                    int pkY = horizonY - (int)(pk * 48f);
                    if (pk > 0.14f && pkY >= 2 && pkY < BufH)
                    {
                        uint* row = pDst + pkY * BufW;
                        for (int x = x0; x <= x1; x++)
                        {
                            uint bg = row[x];
                            row[x] = PackRgb(((bg >> 16) & 0xFF) + 95f, ((bg >> 8) & 0xFF) + 180f, (bg & 0xFF) + 210f);
                        }
                    }
                }

                // 4. Painter's-order back-to-front flat-shaded low-poly triangles
                for (int r = Rows - 2; r >= 0; r--)
                {
                    float fogT = (float)r / (Rows - 1);
                    fogT *= fogT;

                    for (int c = 0; c < Cols - 1; c++)
                    {
                        // Quad vertices: (c,r)=TL, (c+1,r)=TR, (c,r+1)=BL, (c+1,r+1)=BR
                        var p00 = _worldPts[c, r];
                        var p10 = _worldPts[c + 1, r];
                        var p01 = _worldPts[c, r + 1];
                        var p11 = _worldPts[c + 1, r + 1];

                        float x00 = _screenX[c, r], y00 = _screenY[c, r];
                        float x10 = _screenX[c + 1, r], y10 = _screenY[c + 1, r];
                        float x01 = _screenX[c, r + 1], y01 = _screenY[c, r + 1];
                        float x11 = _screenX[c + 1, r + 1], y11 = _screenY[c + 1, r + 1];

                        // Alternate diagonal per cell for organic faceted crystal/rock triangulation
                        if (((c + baseRowIdx + r) & 1) == 0)
                        {
                            uint colA = ShadeFace(p00, p10, p11, lightDir, fogT, fogR, fogG, fogB);
                            FillTriangle(pDst, x00, y00, x10, y10, x11, y11, colA);

                            uint colB = ShadeFace(p00, p11, p01, lightDir, fogT, fogR, fogG, fogB);
                            FillTriangle(pDst, x00, y00, x11, y11, x01, y01, colB);
                        }
                        else
                        {
                            uint colA = ShadeFace(p00, p10, p01, lightDir, fogT, fogR, fogG, fogB);
                            FillTriangle(pDst, x00, y00, x10, y10, x01, y01, colA);

                            uint colB = ShadeFace(p10, p11, p01, lightDir, fogT, fogR, fogG, fogB);
                            FillTriangle(pDst, x10, y10, x11, y11, x01, y01, colB);
                        }
                    }
                }
            }
        }

        private float SamplePeakHeight(int col, int worldRow)
        {
            // Deep central flight corridor framed by towering jagged alpine spires on both flanks
            float centerNorm = MathF.Abs((col - (Cols - 1) * 0.5f) / ((Cols - 1) * 0.5f));
            float valley = MathF.Pow(centerNorm, 1.12f);

            float h1 = Hash01(col, worldRow, 19);
            float h2 = Hash01(col >> 1, worldRow >> 1, 73); // broader massif clusters
            // Occasional towering Matterhorn-like spire peaks
            float megaSpire = h1 > 0.72f ? MathF.Pow((h1 - 0.72f) / 0.28f, 1.3f) * 11.5f : 0f;
            float ridgeWave = MathF.Sin(col * 0.46f + worldRow * 0.26f) * 0.5f + 0.5f;

            float baseH = valley * (9.0f + h1 * 10.5f + h2 * 5.5f + ridgeWave * 3.8f + megaSpire)
                        + h1 * 1.4f;

            // Live FFT sculpting: towering flanks surge dramatically with matching frequency bands
            int band = Math.Clamp((col * 26) / Cols, 0, 25);
            float audioLift = _vuLevels[band] * (1.1f + valley * 8.2f) + _smoothBeat * valley * 2.4f;
            return baseH + audioLift;
        }

        private uint ShadeFace(
            Vector3 a, Vector3 b, Vector3 c, Vector3 lightDir,
            float fogT, float fogR, float fogG, float fogB)
        {
            var n = Vector3.Cross(b - a, c - a);
            float len = n.Length();
            if (len > 1e-5f) n /= len;
            if (n.Y < 0f) n = -n; // ensure upward-facing normal

            float ndl = Math.Clamp(Vector3.Dot(n, lightDir), 0f, 1f);
            float avgH = (a.Y + b.Y + c.Y) * (1f / 3f);
            float hNorm = Math.Clamp(avgH / 23.0f, 0f, 1f);

            // High-contrast low-poly alpine palette: deep indigo valleys -> violet-crimson rock -> crisp snowcaps
            float baseR, baseG, baseB;
            if (hNorm < 0.28f)
            {
                float u = hNorm / 0.28f;
                baseR = 20f + 50f * u;
                baseG = 22f + 22f * u;
                baseB = 64f + 52f * u;
            }
            else if (hNorm < 0.58f)
            {
                float u = (hNorm - 0.28f) / 0.30f;
                baseR = 70f + 115f * u;
                baseG = 44f + 44f * u;
                baseB = 116f + 42f * u;
            }
            else
            {
                float u = (hNorm - 0.58f) / 0.42f;
                baseR = 185f + 70f * u;
                baseG = 88f + 158f * u;
                baseB = 158f + 97f * u;
            }

            // Punchy faceted shading so every low-poly cliff face pops clearly
            float light = 0.22f + 0.92f * ndl + _smoothBeat * 0.08f;
            float cr = baseR * light + ndl * 30f;
            float cg = baseG * light + ndl * 16f;
            float cb = baseB * light + (1f - ndl) * 24f;

            // Blend smoothly into twilight horizon fog
            cr += (fogR - cr) * fogT;
            cg += (fogG - cg) * fogT;
            cb += (fogB - cb) * fogT;
            return PackRgb(cr, cg, cb);
        }

        private static unsafe void FillTriangle(
            uint* pDst, float x0, float y0, float x1, float y1, float x2, float y2, uint col)
        {
            // Sort vertices by Y ascending
            if (y0 > y1) { (x0, x1) = (x1, x0); (y0, y1) = (y1, y0); }
            if (y1 > y2) { (x1, x2) = (x2, x1); (y1, y2) = (y2, y1); }
            if (y0 > y1) { (x0, x1) = (x1, x0); (y0, y1) = (y1, y0); }

            int iy0 = (int)MathF.Ceiling(y0);
            int iy1 = (int)MathF.Ceiling(y1);
            int iy2 = (int)MathF.Floor(y2);
            if (iy2 < 0 || iy0 >= BufH || y2 - y0 < 0.25f) return;

            float inv02 = 1f / (y2 - y0);
            float inv01 = y1 - y0 > 0.25f ? 1f / (y1 - y0) : 0f;
            float inv12 = y2 - y1 > 0.25f ? 1f / (y2 - y1) : 0f;

            // Upper half
            int yStart = Math.Max(0, iy0);
            int yMid = Math.Min(BufH - 1, iy1 - 1);
            if (inv01 > 0f)
            {
                for (int y = yStart; y <= yMid; y++)
                {
                    float fy = y;
                    float xa = x0 + (x2 - x0) * ((fy - y0) * inv02);
                    float xb = x0 + (x1 - x0) * ((fy - y0) * inv01);
                    DrawSpan(pDst + y * BufW, xa, xb, col);
                }
            }

            // Lower half
            int yLowStart = Math.Max(0, iy1);
            int yEnd = Math.Min(BufH - 1, iy2);
            if (inv12 > 0f)
            {
                for (int y = yLowStart; y <= yEnd; y++)
                {
                    float fy = y;
                    float xa = x0 + (x2 - x0) * ((fy - y0) * inv02);
                    float xb = x1 + (x2 - x1) * ((fy - y1) * inv12);
                    DrawSpan(pDst + y * BufW, xa, xb, col);
                }
            }
        }

        private static unsafe void DrawSpan(uint* row, float xa, float xb, uint col)
        {
            if (xa > xb) { float t = xa; xa = xb; xb = t; }
            int ix0 = Math.Max(0, (int)MathF.Floor(xa));
            int ix1 = Math.Min(BufW - 1, (int)MathF.Ceiling(xb));
            for (int x = ix0; x <= ix1; x++)
                row[x] = col;
        }

        private static uint PackRgb(float r, float g, float b)
        {
            uint r8 = (uint)Math.Clamp((int)r, 0, 255);
            uint g8 = (uint)Math.Clamp((int)g, 0, 255);
            uint b8 = (uint)Math.Clamp((int)b, 0, 255);
            return 0xFF000000u | (r8 << 16) | (g8 << 8) | b8;
        }

        private static float Hash01(int x, int z, int seed)
        {
            unchecked
            {
                int n = x * 374761393 + z * 668265263 + seed * 1442695041;
                n = (n ^ (n >> 13)) * 1274126177;
                n ^= n >> 16;
                return (n & 0x7fffffff) * (1f / 0x7fffffff);
            }
        }

        private static int HashInt(int x, int y)
        {
            unchecked
            {
                int n = x * 374761393 + y * 668265263;
                n = (n ^ (n >> 13)) * 1274126177;
                return n ^ (n >> 16);
            }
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
    }
}
