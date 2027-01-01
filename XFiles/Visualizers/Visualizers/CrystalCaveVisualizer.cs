using System;
using System.Collections.Generic;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;
using Windows.Graphics.DirectX;

namespace XFiles.Visualizers.Visualizers
{
    /// <summary>
    /// HD indexed color-cycling cavern visualizer inspired by palette-cycling-hd/crystal-cave:
    /// an 8-bit indexed pixel-art grotto baked once per aspect ratio (stratified cave wall,
    /// stalactites &amp; stalagmites, dual-family hexagonal crystal clusters with dithered halos,
    /// diagonal volumetric light shafts, mirrored underground lake with shimmering glints,
    /// animated water drips &amp; ripple rings, floating dust motes), animated purely via 256-color
    /// palette rotation across 3 cycling moods (Blue Grotto, Golden Hour, Moonlight Night) with
    /// music-reactive crystal blaze, shaft glow, and water shimmer.
    /// </summary>
    public sealed class CrystalCaveVisualizer : IAudioVisualizer
    {
        public string Name => "Crystal Cave";
        public string Id => "crystal-cave";

        private const int ArtH = 360;
        private const float MoodSeconds = 90f;
        private const float AudioSmooth = 0.22f;

        private static readonly int[] Bayer =
        {
            0, 8, 2, 10,
            12, 4, 14, 6,
            3, 11, 1, 9,
            15, 7, 13, 5
        };

        private static readonly float[] GlintPat = { 0f, 0.05f, 0.25f, 0.80f, 1f, 0.45f, 0.12f, 0f, 0.04f, 0.30f, 0.55f, 0.12f };
        private static readonly float[] DripPat = { 1f, 0.35f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f };
        private static readonly float[] RipPat = { 0f, 0.50f, 1f, 0.50f, 0.10f, 0f, 0f, 0f, 0f, 0f, 0f, 0f };
        private static readonly float[] MotePat = { 0f, 0f, 0.20f, 0.80f, 1f, 0.50f, 0.10f, 0f };

        // Palette layout (total = 224 <= 256)
        // Family A: 0..59 (6 ramps * 10: A0, A1, A2, A3, Ah0, Ah1)
        // Family B: 60..119 (6 ramps * 10: B0, B1, B2, B3, Bh0, Bh1)
        private const int FamABase = 0;
        private const int FamBBase = 60;
        private const int FacetLen = 10;
        private const int RRock = 120, NRock = 14;
        private const int RFar = 134, NFar = 10;
        private const int RSky = 144, NSky = 8;
        private const int RSh0 = 152, NSh = 12;
        private const int RSh1 = 164;
        private const int RSh2 = 176;
        private const int RWater = 188, NWater = 6;
        private const int RGlint = 194, NGlint = 12;
        private const int RDrip = 206, NDrip = 12;
        private const int RRipple = 218, NRipple = 12;
        private const int RMote = 230, NMote = 8;
        private const int PaletteUsed = 238;

        private static int FacetBase(int fam, int facet) => (fam == 0 ? FamABase : FamBBase) + facet * FacetLen;
        private static bool InRange(byte idx, int baseIdx, int count) => idx >= baseIdx && idx < baseIdx + count;

        private struct CycleDef
        {
            public int BaseIdx;
            public int Count;
            public float Rate;
            public int Group; // 0=FamA, 1=FamB, 2=Shaft, 3=Water/Treble
        }

        private static readonly CycleDef[] Cycles = BuildCycleDefs();

        private static CycleDef[] BuildCycleDefs()
        {
            var list = new List<CycleDef>(19);
            for (int f = 0; f < 2; f++)
                for (int s = 0; s < 6; s++)
                    list.Add(new CycleDef { BaseIdx = FacetBase(f, s), Count = FacetLen, Rate = f == 0 ? 1.4f : 1.1f, Group = f });
            list.Add(new CycleDef { BaseIdx = RSh0, Count = NSh, Rate = 3.0f, Group = 2 });
            list.Add(new CycleDef { BaseIdx = RSh1, Count = NSh, Rate = 3.0f, Group = 2 });
            list.Add(new CycleDef { BaseIdx = RSh2, Count = NSh, Rate = 3.0f, Group = 2 });
            list.Add(new CycleDef { BaseIdx = RGlint, Count = NGlint, Rate = 2.2f, Group = 3 });
            list.Add(new CycleDef { BaseIdx = RDrip, Count = NDrip, Rate = 5.0f, Group = 3 });
            list.Add(new CycleDef { BaseIdx = RRipple, Count = NRipple, Rate = 4.0f, Group = 3 });
            list.Add(new CycleDef { BaseIdx = RMote, Count = NMote, Rate = 1.2f, Group = 2 });
            return list.ToArray();
        }

        private float[][] _moodPals;
        private readonly float[] _curPal = new float[256 * 3];
        private readonly float[] _tmpPal = new float[256 * 3];
        private readonly uint[] _lut = new uint[256];
        private readonly float[] _cyclePhase = new float[19];

        private byte[] _idx;
        private byte[] _bgra;
        private int _artW;
        private float _width, _height;
        private float _dpi = 96f;
        private float _moodTime;
        private float _smoothBass, _smoothMid, _smoothTreble, _smoothBeat;
        private readonly float[] _vuLevels = new float[24];
        private readonly float[] _vuPeaks = new float[24];

        private CanvasDevice _device;
        private CanvasBitmap _bitmap;
        private readonly object _resLock = new object();

        public void Initialize(CanvasDevice device)
        {
            _device = device;
            if (_moodPals == null)
                _moodPals = BuildMoodPalettes();
        }

        public void Update(AudioData data, TimeSpan elapsed)
        {
            float dt = (float)elapsed.TotalSeconds;
            if (dt <= 0f || dt > 0.25f) dt = 0.016f;

            if (data.BandLevels != null && data.BandLevels.Length > 0)
            {
                int n = data.BandLevels.Length;
                for (int i = 0; i < 24 && i < n; i++)
                {
                    float v = Math.Clamp(data.BandLevels[i] * 1.28f, 0f, 1f);
                    if (v > _vuLevels[i]) _vuLevels[i] += (v - _vuLevels[i]) * 0.54f;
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
                _smoothBeat += (data.Beat - _smoothBeat) * 0.36f;
            }

            float energy = (_smoothBass + _smoothMid + _smoothTreble) * (1f / 3f);
            _moodTime += dt * (1f + energy * 0.35f);

            for (int i = 0; i < Cycles.Length; i++)
            {
                var c = Cycles[i];
                float boost = c.Group == 0 ? (1f + _smoothBass * 1.4f + _smoothBeat * 0.6f)
                            : c.Group == 1 ? (1f + _smoothMid * 1.4f + _smoothTreble * 0.6f)
                            : c.Group == 2 ? (1f + energy * 0.9f)
                            : (1f + _smoothTreble * 1.2f + _smoothBeat * 0.5f);
                _cyclePhase[i] = ModF(_cyclePhase[i] + c.Rate * boost * dt, c.Count);
            }
        }

        public void Draw(CanvasDrawingSession ds)
        {
            if (_device == null || _width <= 0f || _height <= 0f) return;

            if (ds.Dpi > 0f && MathF.Abs(ds.Dpi - _dpi) > 0.1f)
                _dpi = ds.Dpi;

            int targetW = Math.Clamp((int)MathF.Round(ArtH * (_width / Math.Max(1f, _height))), 320, 720);

            lock (_resLock)
            {
                if (_device == null) return;
                EnsureScene(targetW);
                if (_bitmap == null || _idx == null) return;

                UpdatePaletteLut();
                BlitIndexed();
                _bitmap.SetPixelBytes(_bgra);
                ds.DrawImage(_bitmap, new Rect(0, 0, _width, _height), _bitmap.Bounds,
                    1f, CanvasImageInterpolation.NearestNeighbor);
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
            pipeline.BloomAmount = 0.30f;
            pipeline.BloomBlur = 4.2f;
            pipeline.BloomThreshold = 0.44f;
            pipeline.VignetteEnabled = true;
            pipeline.VignetteAmount = 0.22f;
            pipeline.NoiseGrainEnabled = false;
            pipeline.NightTintEnabled = false;
            pipeline.WaterRippleEnabled = false;
        }

        private void EnsureScene(int artW)
        {
            bool needBake = _idx == null || _artW != artW;
            if (!needBake && _bitmap != null && MathF.Abs(_bitmap.Dpi - _dpi) < 0.1f)
                return;

            _bitmap?.Dispose();
            _artW = artW;
            if (needBake)
            {
                _idx = new byte[artW * ArtH];
                _bgra = new byte[artW * ArtH * 4];
                BakeCave(artW, ArtH);
            }
            _bitmap = CanvasBitmap.CreateFromBytes(
                _device, _bgra, artW, ArtH, DirectXPixelFormat.B8G8R8A8UIntNormalized, _dpi);
        }

        private void UpdatePaletteLut()
        {
            int count = _moodPals.Length;
            float ph = (_moodTime / MoodSeconds) % count;
            if (ph < 0f) ph += count;
            int a = (int)MathF.Floor(ph);
            float f = Smooth(Math.Clamp((ph - a - 0.6f) / 0.4f, 0f, 1f));
            float[] palA = _moodPals[a];
            float[] palB = _moodPals[(a + 1) % count];

            for (int i = 0; i < PaletteUsed * 3; i++)
                _curPal[i] = palA[i] + (palB[i] - palA[i]) * f;

            Array.Copy(_curPal, _tmpPal, PaletteUsed * 3);

            for (int ci = 0; ci < Cycles.Length; ci++)
            {
                CycleDef c = Cycles[ci];
                float s = _cyclePhase[ci];
                int si = (int)MathF.Floor(s);
                float fr = s - si;
                int n = c.Count;
                for (int k = 0; k < n; k++)
                {
                    int p = (c.BaseIdx + ((k - si + n) % n)) * 3;
                    int q = (c.BaseIdx + ((k - si - 1 + 2 * n) % n)) * 3;
                    int o = (c.BaseIdx + k) * 3;
                    _curPal[o] = _tmpPal[p] + (_tmpPal[q] - _tmpPal[p]) * fr;
                    _curPal[o + 1] = _tmpPal[p + 1] + (_tmpPal[q + 1] - _tmpPal[p + 1]) * fr;
                    _curPal[o + 2] = _tmpPal[p + 2] + (_tmpPal[q + 2] - _tmpPal[p + 2]) * fr;
                }
            }

            // Music-reactive crystal glow, light shafts, and water glints
            float famABoost = 1f + _smoothBass * 0.42f + _smoothBeat * 0.30f;
            float famBBoost = 1f + _smoothMid * 0.42f + _smoothTreble * 0.25f;
            float shaftBoost = 1f + (_smoothBass + _smoothMid) * 0.16f + _smoothBeat * 0.12f;
            float glintBoost = 1f + _smoothTreble * 0.45f + _smoothBeat * 0.25f;

            BoostRange(FamABase, 6 * FacetLen, famABoost);
            BoostRange(FamBBase, 6 * FacetLen, famBBoost);
            BoostRange(RSh0, NSh * 3, shaftBoost);
            BoostRange(RMote, NMote, 1f + _smoothTreble * 0.35f + _smoothBeat * 0.25f);
            BoostRange(RGlint, NGlint, glintBoost);
            BoostRange(RRipple, NRipple, 1f + _smoothTreble * 0.28f);

            for (int i = 0; i < PaletteUsed; i++)
            {
                uint r = (uint)Math.Clamp(_curPal[i * 3], 0f, 255f);
                uint g = (uint)Math.Clamp(_curPal[i * 3 + 1], 0f, 255f);
                uint b = (uint)Math.Clamp(_curPal[i * 3 + 2], 0f, 255f);
                // DirectX B8G8R8A8 little-endian uint: 0xAARRGGBB
                _lut[i] = 0xFF000000u | (r << 16) | (g << 8) | b;
            }
        }

        private void BoostRange(int baseIdx, int count, float mult)
        {
            for (int i = baseIdx; i < baseIdx + count; i++)
            {
                int o = i * 3;
                _curPal[o] = Math.Min(255f, _curPal[o] * mult);
                _curPal[o + 1] = Math.Min(255f, _curPal[o + 1] * mult);
                _curPal[o + 2] = Math.Min(255f, _curPal[o + 2] * mult);
            }
        }

        private unsafe void BlitIndexed()
        {
            int n = _idx.Length;
            int w = _artW;
            const int h = ArtH;
            int lake = (int)MathF.Round(h * 0.70f);

            fixed (byte* pIdx = _idx)
            fixed (byte* pDstBytes = _bgra)
            fixed (uint* pLut = _lut)
            {
                uint* pDst = (uint*)pDstBytes;
                for (int i = 0; i < n; i++)
                    pDst[i] = pLut[pIdx[i]];

                // Subtle 24-band disguised crystal-reflection VU bars shimmering in the underground lake
                // (drawn only over water/glint/ripple pixels so foreground rock & crystal outcrops stay in front!)
                const int cols = 24;
                int xStart = (int)(w * 0.24f);
                int xEnd = (int)(w * 0.74f);
                int spanW = Math.Max(cols * 4, xEnd - xStart);
                int colStep = spanW / cols;
                int barW = Math.Max(2, colStep - 4);
                int maxDepth = Math.Max(12, h - lake - 14);
                int phaseA = (int)_cyclePhase[0] % FacetLen;
                int phaseB = (int)_cyclePhase[6] % FacetLen;

                for (int c = 0; c < cols; c++)
                {
                    float lvl = _vuLevels[c];
                    float peak = _vuPeaks[c];
                    if (peak < 0.04f) continue;

                    int bx0 = xStart + c * colStep + 2;
                    int bx1 = Math.Min(w - 1, bx0 + barW);
                    int litDepth = (int)(lvl * maxDepth);
                    int peakY = lake + 3 + (int)(peak * maxDepth);

                    // Use live cycling crystal family A/B colors from the current mood LUT
                    int famBase = (c & 1) == 0 ? FacetBase(0, 1) + phaseA : FacetBase(1, 1) + phaseB;
                    uint barCol = pLut[famBase];
                    uint br = (barCol >> 16) & 0xFFu;
                    uint bg = (barCol >> 8) & 0xFFu;
                    uint bb = barCol & 0xFFu;

                    // Draw shimmering horizontal reflection bands (every other row for water-ripple texture)
                    for (int dy = 3; dy <= litDepth; dy += 2)
                    {
                        int y = lake + dy;
                        if (y >= h - 4) break;
                        float fade = 0.22f + 0.30f * (1f - dy / (float)Math.Max(1, maxDepth));
                        uint alpha = (uint)(fade * 255f);
                        uint inv = 255u - alpha;
                        int row = y * w;
                        for (int x = bx0; x < bx1; x++)
                        {
                            byte origIdx = pIdx[row + x];
                            // Only tint open lake pixels (skip foreground rock/crystal silhouettes)
                            if (InRange(origIdx, RRock, NRock) || origIdx < FamBBase + 6 * FacetLen)
                            {
                                // Allow crystal reflection inside water, skip foreground rocks & bottom crystal outcrops
                                if (InRange(origIdx, RRock, NRock) || y > h - 44) continue;
                            }
                            uint dst = pDst[row + x];
                            uint dr = ((dst >> 16) & 0xFFu) * inv + br * alpha;
                            uint dg = ((dst >> 8) & 0xFFu) * inv + bg * alpha;
                            uint db = (dst & 0xFFu) * inv + bb * alpha;
                            pDst[row + x] = 0xFF000000u | ((dr >> 8) << 16) | ((dg >> 8) << 8) | (db >> 8);
                        }
                    }

                    // Sparkling peak-hold ripple line
                    if (peak > 0.12f && peakY < h - 4)
                    {
                        uint pkCol = pLut[RGlint + 4];
                        uint pr = (pkCol >> 16) & 0xFFu;
                        uint pg = (pkCol >> 8) & 0xFFu;
                        uint pb = pkCol & 0xFFu;
                        int row = peakY * w;
                        for (int x = bx0; x < bx1; x++)
                        {
                            byte origIdx = pIdx[row + x];
                            if (InRange(origIdx, RRock, NRock)) continue;
                            uint dst = pDst[row + x];
                            uint dr = (((dst >> 16) & 0xFFu) * 140u + pr * 115u) >> 8;
                            uint dg = (((dst >> 8) & 0xFFu) * 140u + pg * 115u) >> 8;
                            uint db = ((dst & 0xFFu) * 140u + pb * 115u) >> 8;
                            pDst[row + x] = 0xFF000000u | (dr << 16) | (dg << 8) | db;
                        }
                    }
                }
            }
        }

        // ===== One-Time HD Indexed Cave Scene Generator =====

        private void BakeCave(int W, int H)
        {
            Array.Clear(_idx, 0, _idx.Length);
            float S = H / 540f;
            var rng = new Mulberry32(90210u);
            int lake = (int)MathF.Round(H * 0.70f);
            float ox = W * 0.40f, oy = 0f, orx = W * 0.10f, ory = H * 0.085f;
            float tx = W * 0.56f, ty = lake + H * 0.04f;

            // Precompute ceiling & walls so inner loops stay fast
            var ceilY = new float[W];
            for (int x = 0; x < W; x++)
                ceilY[x] = H * (0.055f + 0.22f * MathF.Pow(MathF.Abs(x / (float)W - 0.42f) / 0.58f, 1.7f))
                         + (Fbm(x / (40f * S), 0f, 11, 4) - 0.5f) * 26f * S;

            var wallLX = new float[H];
            var wallRX = new float[H];
            for (int y = 0; y < H; y++)
            {
                float k = MathF.Pow(1f - y / (float)H, 2.2f);
                wallLX[y] = W * (0.05f + 0.12f * k) + (Fbm(y / (30f * S), 1f, 12, 4) - 0.5f) * 30f * S;
                wallRX[y] = W * (0.955f - 0.10f * k) + (Fbm(y / (30f * S), 2f, 13, 4) - 0.5f) * 30f * S;
            }

            // 1. Distant cave wall: strata + light falloff from shaft landing spot
            for (int y = 0; y < lake; y++)
            {
                for (int x = 0; x < W; x++)
                {
                    float strata = Fbm(x / (90f * S), y / (14f * S) + Fbm(x / (60f * S), y / (60f * S), 21, 3) * 3f, 22, 4);
                    float dx = (x - tx) / W;
                    float dy = (y - ty) / H * 1.4f;
                    float lit = MathF.Exp(-MathF.Sqrt(dx * dx + dy * dy) / 0.22f);
                    float v = 0.14f + 0.45f * lit + (strata - 0.5f) * 0.5f + (Fbm(x / (6f * S), y / (4f * S), 23, 2) - 0.5f) * 0.16f;
                    _idx[y * W + x] = Dq(RFar, NFar, v, x, y);
                }
            }

            // Distant stalagmites & back shore
            for (int i = 0; i < 26; i++)
            {
                float bx = W * (0.15f + 0.75f * rng.Next());
                float r1 = rng.Next();
                float bh = H * (0.03f + 0.12f * r1 * r1);
                float bw = bh * (0.18f + 0.20f * rng.Next());
                int yStart = Math.Max(0, (int)(lake - bh));
                for (int y = yStart; y <= lake && y < H; y++)
                {
                    float r = (y - (lake - bh)) / Math.Max(1f, bh);
                    float hw = bw * MathF.Pow(Math.Clamp(r, 0f, 1f), 0.7f);
                    int x0 = Math.Max(0, (int)MathF.Floor(bx - hw));
                    int x1 = Math.Min(W - 1, (int)(bx + hw));
                    for (int x = x0; x <= x1; x++)
                    {
                        float v = (x < bx ? 0.50f : 0.18f) + (Fbm(x / (3f * S), y / (5f * S), 30 + i, 2) - 0.5f) * 0.30f - r * 0.15f;
                        _idx[y * W + x] = Dq(RFar, NFar, v, x, y);
                    }
                }
            }
            for (int x = 0; x < W; x++)
            {
                float top = lake - H * (0.008f + 0.02f * Fbm(x / (70f * S), 0f, 31, 4));
                for (int y = Math.Max(0, (int)MathF.Floor(top)); y <= lake && y < H; y++)
                    _idx[y * W + x] = Dq(RFar, NFar, 0.22f + (Fbm(x / (4f * S), y / (2f * S), 32, 2) - 0.5f) * 0.30f, x, y);
            }

            // Back-wall crystal clusters (mask: Far only = bit 1)
            const float Up = -MathF.PI * 0.5f;
            DrawCluster(W, H, S, ref rng, W * 0.66f, lake - H * 0.01f, 9, H * 0.11f, 0, Up, 1.3f, H * 0.16f, HaloMaskFar);
            DrawCluster(W, H, S, ref rng, W * 0.31f, lake - H * 0.005f, 6, H * 0.07f, 1, Up, 1.2f, H * 0.11f, HaloMaskFar);
            DrawCluster(W, H, S, ref rng, W * 0.80f, H * 0.47f, 5, H * 0.05f, 1, Up - 0.4f, 1.0f, H * 0.10f, HaloMaskFar);
            foreach (float g in new[] { 0.17f, 0.24f, 0.45f, 0.50f, 0.56f, 0.76f, 0.84f })
            {
                int n = 1 + (int)(rng.Next() * 3f);
                for (int i = 0; i < n; i++)
                {
                    float x = W * (g + (rng.Next() - 0.5f) * 0.05f);
                    float rr = rng.Next();
                    DrawCluster(W, H, S, ref rng, x, lake - H * (0.002f + 0.006f * rng.Next()),
                        2 + (int)(rng.Next() * 5f), H * (0.015f + 0.05f * rr * rr),
                        rng.Next() < 0.6f ? 0 : 1, Up, 1.5f, H * 0.06f, HaloMaskFar);
                }
            }
            DrawCluster(W, H, S, ref rng, W * 0.17f, H * 0.40f, 4, H * 0.045f, 0, Up + 0.5f, 1.0f, H * 0.08f, HaloMaskFar);

            // Mid-distance columns
            float[] colX = { 0.20f, 0.79f, 0.90f };
            float[] colW = { 0.025f, 0.035f, 0.018f };
            for (int ci = 0; ci < colX.Length; ci++)
            {
                float cxp = W * colX[ci], cw = W * colW[ci];
                for (int y = 0; y < lake; y++)
                {
                    float r = y / (float)lake;
                    float hw = cw * (0.55f + 0.9f * MathF.Pow(MathF.Abs(r - 0.5f) * 2f, 2.5f))
                                  * (0.85f + 0.3f * Fbm(y / (12f * S), colX[ci] * 9f, 34, 3));
                    int x0 = Math.Max(0, (int)MathF.Floor(cxp - hw));
                    int x1 = Math.Min(W - 1, (int)(cxp + hw));
                    for (int x = x0; x <= x1; x++)
                    {
                        float u = (x - cxp) / Math.Max(0.5f, hw);
                        float rimSide = colX[ci] < 0.5f ? u : -u;
                        float v = 0.18f + (rimSide > 0.7f ? 0.30f : 0f) + (Fbm(x / (5f * S), y / (9f * S), 35, 3) - 0.5f) * 0.30f - MathF.Abs(u) * 0.08f;
                        _idx[y * W + x] = Dq(RRock, NRock, v, x, y);
                    }
                }
            }

            // 2. Light shafts from roof opening
            float bdx = tx - ox, bdy = ty - oy, bl = MathF.Sqrt(bdx * bdx + bdy * bdy);
            float ux = bdx / bl, uy = bdy / bl;
            var shaftT = new float[W * H];
            int shaftMaxY = Math.Min(H, (int)(lake + H * 0.08f));
            for (int y = 0; y < shaftMaxY; y++)
            {
                for (int x = 0; x < W; x++)
                {
                    float px = x - ox, py = y - oy;
                    float t = (px * ux + py * uy) / bl;
                    if (t < 0.02f || t > 1.05f) continue;
                    float d = -px * uy + py * ux;
                    float hw = W * 0.075f * (0.7f + t * 0.9f);
                    float dn = d / hw;
                    if (MathF.Abs(dn) >= 1f) continue;
                    float rays = 0.35f + 0.9f * MathF.Pow(VNoise(dn * 7f + 3f, 0f, 41), 1.3f) + 0.3f * VNoise(dn * 19f, 1f, 42);
                    float inten = MathF.Pow(1f - MathF.Abs(dn), 1.4f) * rays * (1f - 0.35f * t) * Smooth(Math.Clamp((1.05f - t) / 0.15f, 0f, 1f));
                    shaftT[y * W + x] = inten;
                    byte cur = _idx[y * W + x];
                    if (y >= lake || !(InRange(cur, RFar, NFar) || InRange(cur, FacetBase(0, 4), FacetLen) || InRange(cur, FacetBase(1, 4), FacetLen))) continue;
                    int tier = (int)MathF.Floor(inten * 3.3f + BayerVal(x, y) * 0.9f + HashI(x, y, 44) * 0.2f - 0.75f);
                    if (tier < 0) continue;
                    int shBase = tier == 0 ? RSh0 : tier == 1 ? RSh1 : RSh2;
                    _idx[y * W + x] = At(shBase, NSh, (int)MathF.Floor(t * 60f - MathF.Abs(dn) * 3f + VNoise(dn * 7f, 5f, 43) * 4f));
                }
            }

            // 3. Near-rock cavern frame, roof skylight, stalactites & dangling roots
            for (int y = 0; y < H; y++)
            {
                float wl = wallLX[y], wr = wallRX[y];
                for (int x = 0; x < W; x++)
                {
                    float c = ceilY[x];
                    float od = MathF.Sqrt(((x - ox) / orx) * ((x - ox) / orx) + ((y - oy) / ory) * ((y - oy) / ory));
                    bool open = od < 1f + (Fbm(MathF.Atan2(y - oy, x - ox) * 3f, 0f, 51, 3) - 0.5f) * 0.35f;
                    if (open)
                    {
                        if (y < c + 4f * S)
                            _idx[y * W + x] = Dq(RSky, NSky, 1f - od * 0.9f, x, y);
                        continue;
                    }
                    float rim = -1f;
                    if (y < c) rim = MathF.Exp(-(c - y) / (4f * S)) * (x > ox - orx * 2f && x < tx + W * 0.2f ? 1f : 0.4f);
                    else if (x < wl) rim = MathF.Exp(-(wl - x) / (5f * S)) * 0.8f;
                    else if (x > wr) rim = MathF.Exp(-(x - wr) / (5f * S)) * 0.5f;
                    if (rim < 0f) continue;
                    rim = Math.Max(rim, MathF.Exp(-(od - 1f) / 0.25f) * 0.9f);
                    _idx[y * W + x] = Dq(RRock, NRock, NearRockV(x, y, S, rim), x, y);
                }
            }

            var tips = new List<(float x, float y)>();
            int stalCount = (int)(46f * (W / 960f));
            for (int i = 0; i < stalCount; i++)
            {
                float sx = rng.Next() * W;
                int sxi = Math.Clamp((int)sx, 0, W - 1);
                float baseY = ceilY[sxi] - 2f * S;
                int byi = Math.Clamp((int)baseY, 0, H - 1);
                float od = MathF.Sqrt(((sx - ox) / orx) * ((sx - ox) / orx) + ((baseY + 3f * S - oy) / ory) * ((baseY + 3f * S - oy) / ory));
                bool isOpen = od < 1f + (Fbm(MathF.Atan2(baseY + 3f * S - oy, sx - ox) * 3f, 0f, 51, 3) - 0.5f) * 0.35f;
                if (isOpen || sx < wallLX[byi] || sx > wallRX[byi]) continue;

                float rr = rng.Next();
                float len = H * (0.02f + 0.13f * rr * rr);
                float w0 = len * (0.12f + 0.10f * rng.Next());
                int y0 = Math.Max(0, (int)baseY);
                int y1 = Math.Min(H - 1, (int)(baseY + len));
                for (int y = y0; y < y1; y++)
                {
                    float r = (y - baseY) / Math.Max(1f, len);
                    float hw = w0 * MathF.Pow(Math.Clamp(1f - r, 0f, 1f), 1.3f) + 0.3f;
                    float cx = sx + MathF.Sin(r * 3f + i) * 1.5f * S;
                    int x0 = Math.Max(0, (int)MathF.Floor(cx - hw));
                    int x1 = Math.Min(W - 1, (int)(cx + hw));
                    for (int x = x0; x <= x1; x++)
                        _idx[y * W + x] = Dq(RRock, NRock, NearRockV(x, y, S, x < cx - hw * 0.3f ? 0.45f : 0.05f), x, y);
                }
                tips.Add((sx + MathF.Sin(3f + i) * 1.5f * S, baseY + len));
            }

            // Dangling roots from skylight
            for (int i = 0; i < 14; i++)
            {
                float a = MathF.PI * (0.1f + 0.8f * rng.Next());
                float rx0 = ox + MathF.Cos(a) * orx * 0.95f;
                float ry0 = oy + MathF.Sin(a) * ory * 0.95f;
                float len = H * (0.03f + 0.10f * rng.Next());
                for (int j = 0; j < len; j++)
                {
                    int x = (int)(rx0 + MathF.Sin(j / (6f * S) + i) * 2f * S);
                    int y = (int)(ry0 + j);
                    if (x >= 0 && x < W && y >= 0 && y < H)
                        _idx[y * W + x] = (byte)(RRock + (j < 2 ? 5 : 3 + (HashI(i, j, 55) < 0.3f ? 1 : 0)));
                }
            }

            // Wall crystal outcrops on near rock
            DrawCluster(W, H, S, ref rng, W * 0.09f, H * 0.52f, 9, H * 0.11f, 1, -0.45f, 1.1f, H * 0.20f, HaloMaskRockFar);
            DrawCluster(W, H, S, ref rng, W * 0.05f, H * 0.30f, 6, H * 0.07f, 0, -0.20f, 1.0f, H * 0.13f, HaloMaskRockFar);
            DrawCluster(W, H, S, ref rng, W * 0.95f, H * 0.58f, 8, H * 0.09f, 1, MathF.PI + 0.5f, 1.1f, H * 0.17f, HaloMaskRockFar);
            DrawCluster(W, H, S, ref rng, W * 0.40f, H * 0.12f, 4, H * 0.04f, 1, MathF.PI * 0.5f + 0.1f, 0.8f, H * 0.08f, HaloMaskRock);
            DrawCluster(W, H, S, ref rng, W * 0.84f, H * 0.20f, 5, H * 0.05f, 0, MathF.PI * 0.5f - 0.4f, 0.9f, H * 0.09f, HaloMaskRock);
            DrawCluster(W, H, S, ref rng, W * 0.93f, H * 0.32f, 5, H * 0.06f, 0, MathF.PI + 0.4f, 1.0f, H * 0.10f, HaloMaskRock);
            DrawCluster(W, H, S, ref rng, W * 0.22f, H * 0.16f, 5, H * 0.055f, 0, MathF.PI * 0.5f + 0.3f, 1.0f, H * 0.09f, HaloMaskRock);
            DrawCluster(W, H, S, ref rng, W * 0.70f, H * 0.17f, 4, H * 0.045f, 1, MathF.PI * 0.5f - 0.2f, 0.9f, H * 0.08f, HaloMaskRock);

            // 4. Lake: rippled mirror of everything above + dark water lines + glints
            for (int y = lake + 1; y < H; y++)
            {
                int depth = y - lake;
                int dxOff = (int)MathF.Round((VNoise(y / (2.5f * S), 0f, 62) - 0.5f) * (1f + depth * 0.06f));
                int srcY = Math.Clamp(2 * lake - y, 0, H - 1);
                for (int x = 0; x < W; x++)
                {
                    float n = VNoise(x / (22f * S), y / (1.3f * S), 60);
                    float pool = shaftT[y * W + x];
                    if (depth < 2f * S) { _idx[y * W + x] = (byte)(RWater + 1); continue; }
                    if (n > 0.9f - pool * 0.45f) { _idx[y * W + x] = At(RGlint, NGlint, (int)(x / (3f * S) + y / S)); continue; }
                    if (n < 0.14f + depth / (float)H * 0.6f)
                    {
                        _idx[y * W + x] = Dq(RWater, NWater, 0.15f + 0.5f * HashI(x, y, 61) + pool * 0.6f, x, y);
                        continue;
                    }
                    int sx = Math.Clamp(x + dxOff, 0, W - 1);
                    byte src = _idx[srcY * W + sx];
                    _idx[y * W + x] = InRange(src, RSky, NSky) ? (byte)(RWater + 3) : src;
                }
            }

            // 5. Drips from stalactites + concentric ripple rings
            int dripsDrawn = 0;
            for (int ti = 0; ti < tips.Count && dripsDrawn < 4; ti++)
            {
                var d = tips[ti];
                int tyi = Math.Clamp((int)d.y, 0, H - 1);
                if (d.x <= wallLX[tyi] + 10f * S || d.x >= wallRX[tyi] - 10f * S || d.y >= lake - H * 0.1f) continue;
                dripsDrawn++;
                float landY = lake + H * (0.02f + 0.08f * rng.Next());
                int dx = Math.Clamp((int)d.x, 0, W - 1);
                for (int y = (int)(d.y + 1); y < landY && y < H; y++)
                {
                    if (y % 3 != 0) continue;
                    byte cur = _idx[y * W + dx];
                    if (InRange(cur, RFar, NFar) || InRange(cur, RSh0, NSh * 3) || y > lake)
                        _idx[y * W + dx] = At(RDrip, NDrip, -(int)((y - d.y) / (5f * S)));
                }
                for (float r = 2f * S; r < 22f * S; r += 2.5f * S)
                {
                    float step = 0.7f / Math.Max(1f, r);
                    for (float a = 0f; a < MathF.PI * 2f; a += step)
                    {
                        int rx = (int)(d.x + MathF.Cos(a) * r);
                        int ry = (int)(landY + MathF.Sin(a) * r * 0.22f);
                        if (rx >= 0 && rx < W && ry > lake + 1 && ry < H && HashI(rx, ry, 63) < 0.4f)
                            _idx[ry * W + rx] = At(RRipple, NRipple, -(int)(r / (2.5f * S)));
                    }
                }
            }

            // 6. Foreground shore rocks & big crystal outcrops
            for (int x = 0; x < W; x++)
            {
                float yl = H - H * 0.12f * MathF.Pow(Math.Clamp(1f - x / (W * 0.30f), 0f, 1f), 0.8f) - (Fbm(x / (20f * S), 0f, 70, 4) - 0.5f) * 20f * S;
                float yr = H - H * 0.22f * MathF.Pow(Math.Clamp((x - W * 0.66f) / (W * 0.34f), 0f, 1f), 0.6f) - (Fbm(x / (20f * S), 1f, 71, 4) - 0.5f) * 24f * S;
                float top = Math.Min(yl, yr);
                for (int y = Math.Max(0, (int)MathF.Floor(top)); y < H; y++)
                    _idx[y * W + x] = Dq(RRock, NRock, NearRockV(x, y, S, MathF.Exp(-(y - top) / (3f * S)) * 0.7f), x, y);
            }
            DrawCluster(W, H, S, ref rng, W * 0.86f, H * 0.86f, 13, H * 0.20f, 0, Up + 0.15f, 1.5f, H * 0.26f, HaloMaskAll);
            DrawCluster(W, H, S, ref rng, W * 0.74f, H * 0.93f, 6, H * 0.09f, 1, Up - 0.30f, 1.2f, H * 0.12f, HaloMaskRockWater);
            DrawCluster(W, H, S, ref rng, W * 0.12f, H * 0.95f, 11, H * 0.15f, 1, Up + 0.35f, 1.4f, H * 0.22f, HaloMaskRockWater);
            DrawCluster(W, H, S, ref rng, W * 0.25f, H * 0.98f, 5, H * 0.06f, 0, Up + 0.20f, 1.1f, H * 0.10f, HaloMaskRockWater);

            // 7. Floating dust motes inside light shafts
            int moteCount = (int)(520f * (W / 960f));
            for (int i = 0; i < moteCount; i++)
            {
                int x = Math.Clamp((int)(rng.Next() * W), 0, W - 1);
                int y = Math.Clamp((int)(rng.Next() * lake), 0, lake - 1);
                if (shaftT[y * W + x] > 0.18f && InRange(_idx[y * W + x], RSh0, NSh * 3))
                    _idx[y * W + x] = At(RMote, NMote, (int)(rng.Next() * NMote));
            }
        }

        private const int HaloMaskFar = 1;
        private const int HaloMaskRock = 2;
        private const int HaloMaskRockFar = 3;
        private const int HaloMaskRockWater = 2 | 4 | 8;
        private const int HaloMaskAll = 1 | 2 | 4 | 8;

        private static bool MatchesHaloMask(byte cur, int mask)
        {
            if ((mask & 1) != 0 && InRange(cur, RFar, NFar)) return true;
            if ((mask & 2) != 0 && InRange(cur, RRock, NRock)) return true;
            if ((mask & 4) != 0 && InRange(cur, RWater, NWater)) return true;
            if ((mask & 8) != 0 && InRange(cur, RGlint, NGlint)) return true;
            return false;
        }

        private void DrawCluster(int W, int H, float S, ref Mulberry32 rng, float cx, float cy, int n, float size, int fam, float baseAng, float spread, float radius, int haloMask)
        {
            float ph = rng.Next() * 10f;
            DrawHalo(W, H, cx, cy - size * 0.3f, radius, fam, ph, haloMask);

            var list = new List<(float ang, float len, float w, float ox, float oy)>(n);
            for (int i = 0; i < n; i++)
            {
                float ang = baseAng + (rng.Next() - 0.5f) * spread;
                float len = size * (0.35f + 0.65f * rng.Next());
                list.Add((ang, len, size * (0.07f + 0.06f * rng.Next()), (rng.Next() - 0.5f) * size * 0.35f, (rng.Next() - 0.5f) * size * 0.08f));
            }
            list.Sort((a, b) => b.len.CompareTo(a.len));
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                DrawPrism(W, H, S, cx + p.ox, cy + p.oy, p.ang, p.len, p.w, fam, ph);
            }
        }

        private void DrawHalo(int W, int H, float cx, float cy, float R, int fam, float ph, int mask)
        {
            int y0 = Math.Max(0, (int)MathF.Floor(cy - R));
            int y1 = Math.Min(H - 1, (int)(cy + R));
            int x0 = Math.Max(0, (int)MathF.Floor(cx - R));
            int x1 = Math.Min(W - 1, (int)(cx + R));
            for (int y = y0; y <= y1; y++)
            {
                float dy = (y - cy) * 1.15f;
                for (int x = x0; x <= x1; x++)
                {
                    float dx = x - cx;
                    float d = MathF.Sqrt(dx * dx + dy * dy) / R;
                    if (d >= 1f) continue;
                    byte cur = _idx[y * W + x];
                    if (!MatchesHaloMask(cur, mask)) continue;
                    float p = MathF.Pow(1f - d, 1.6f);
                    if (BayerVal(x, y) < p * 1.25f)
                    {
                        int facet = (d < 0.42f && BayerVal(x + 2, y + 1) < (0.42f - d) * 4f) ? 5 : 4;
                        _idx[y * W + x] = At(FacetBase(fam, facet), FacetLen, (int)MathF.Floor(ph - d * 4f));
                    }
                }
            }
        }

        private void DrawPrism(int W, int H, float S, float bx, float by, float ang, float len, float w, int fam, float ph)
        {
            float ca = MathF.Cos(ang), sa = MathF.Sin(ang), tip = w * 1.7f;
            float ex = bx + ca * len, ey = by + sa * len, pad = w + 2f;
            int y0 = Math.Max(0, (int)MathF.Floor(Math.Min(by, ey) - pad));
            int y1 = Math.Min(H - 1, (int)(Math.Max(by, ey) + pad));
            int x0 = Math.Max(0, (int)MathF.Floor(Math.Min(bx, ex) - pad));
            int x1 = Math.Min(W - 1, (int)(Math.Max(bx, ex) + pad));

            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    float dx = x - bx, dy = y - by;
                    float a = dx * ca + dy * sa;
                    if (a < 0f || a > len) continue;
                    float b = -dx * sa + dy * ca;
                    float lim = a > len - tip ? w * (len - a) / Math.Max(0.1f, tip) : w;
                    if (MathF.Abs(b) > lim) continue;
                    float bn = b / Math.Max(0.5f, lim);
                    int facet;
                    if (a > len - tip) facet = b < 0f ? 1 : 2;
                    else facet = bn < -0.38f ? 0 : bn > 0.38f ? 2 : 1;
                    bool edge = MathF.Abs(MathF.Abs(bn) - 0.38f) < 0.09f || MathF.Abs(b) > lim - 0.7f || (a > len - tip - 0.7f && a < len - tip + 0.7f);
                    if (edge && HashI(x, y, 3) < 0.65f) facet = 3;
                    if (facet == 1 && HashI(x, y, 4) < 0.025f) facet = 3;
                    _idx[y * W + x] = At(FacetBase(fam, facet), FacetLen, (int)MathF.Floor(ph + a / (14f * S)));
                }
            }
        }

        private static float NearRockV(int x, int y, float S, float rim)
        {
            return 0.20f + 0.50f * rim
                + (Fbm(x / (26f * S), y / (9f * S), 52, 4) - 0.5f) * 0.40f
                + (Fbm(x / (4f * S), y / (3f * S), 53, 2) - 0.5f) * 0.18f
                - (VNoise(x / (2f * S), y / (12f * S), 54) > 0.8f ? 0.15f : 0f);
        }

        // ===== Mood Palettes (Blue Grotto, Golden Hour, Night) =====

        private struct Rgb { public float R, G, B; }
        private static Rgb C(float r, float g, float b) => new Rgb { R = r, G = g, B = b };
        private static Rgb Mix(Rgb a, Rgb b, float t) => new Rgb { R = a.R + (b.R - a.R) * t, G = a.G + (b.G - a.G) * t, B = a.B + (b.B - a.B) * t };

        private static float[][] BuildMoodPalettes()
        {
            return new[]
            {
                BuildMood(
                    sky: new[] { C(150,196,236), C(214,236,252), C(250,254,255) }, light: C(206,232,255), shaft: 0.75f,
                    famA: C(40,226,214), famB: C(156,96,246), glow: 1.0f,
                    rock: new[] { C(3,4,10), C(8,10,20), C(16,20,34), C(28,34,52), C(46,54,76), C(74,86,112), C(118,134,160) },
                    far: new[] { C(6,9,20), C(14,20,38), C(26,36,60), C(44,60,90), C(76,98,130) },
                    water: new[] { C(2,6,14), C(6,16,30), C(12,30,50), C(26,54,78) }, glint: C(214,246,255)
                ),
                BuildMood(
                    sky: new[] { C(250,160,96), C(255,206,146), C(255,240,204) }, light: C(255,196,126), shaft: 0.85f,
                    famA: C(70,236,140), famB: C(240,80,196), glow: 0.90f,
                    rock: new[] { C(6,3,6), C(14,8,14), C(28,18,26), C(46,30,38), C(72,48,52), C(108,74,70), C(160,112,92) },
                    far: new[] { C(10,6,12), C(24,14,24), C(44,28,38), C(74,48,54), C(118,80,72) },
                    water: new[] { C(6,4,10), C(16,10,22), C(32,22,38), C(60,42,54) }, glint: C(255,222,168)
                ),
                BuildMood(
                    sky: new[] { C(10,18,44), C(26,40,76), C(60,80,120) }, light: C(110,140,210), shaft: 0.40f,
                    famA: C(60,255,236), famB: C(196,112,255), glow: 1.35f,
                    rock: new[] { C(1,2,6), C(4,6,14), C(9,12,24), C(16,22,38), C(28,36,56), C(44,56,82), C(74,90,120) },
                    far: new[] { C(3,5,12), C(8,12,24), C(14,22,40), C(26,38,62), C(44,60,90) },
                    water: new[] { C(1,3,8), C(3,8,18), C(8,18,34), C(16,34,56) }, glint: C(170,230,255)
                )
            };
        }

        private static float[] BuildMood(
            Rgb[] sky, Rgb light, float shaft,
            Rgb famA, Rgb famB, float glow,
            Rgb[] rock, Rgb[] far, Rgb[] water, Rgb glint)
        {
            var p = new float[256 * 3];
            Rgb white = C(255, 255, 255);
            FillGrad(p, RRock, NRock, rock);
            FillGrad(p, RFar, NFar, far);
            FillGrad(p, RSky, NSky, sky);
            FillGrad(p, RWater, NWater, water);

            Rgb[] fams = { famA, famB };
            for (int fi = 0; fi < 2; fi++)
            {
                Rgb gCol = fams[fi];
                Rgb dark = rock[1];
                for (int k = 0; k < FacetLen; k++)
                {
                    float pulse = 0.5f + 0.5f * MathF.Sin(k / (float)FacetLen * MathF.PI * 2f);
                    SetRgb(p, FacetBase(fi, 0) + k, Mix(dark, gCol, Math.Clamp((0.22f + 0.20f * pulse) * glow, 0f, 1f)));
                    SetRgb(p, FacetBase(fi, 1) + k, Mix(dark, gCol, Math.Clamp((0.50f + 0.30f * pulse) * glow, 0f, 1f)));
                    SetRgb(p, FacetBase(fi, 2) + k, Mix(gCol, white, Math.Clamp(0.08f + 0.34f * pulse * glow, 0f, 1f)));
                    SetRgb(p, FacetBase(fi, 3) + k, Mix(gCol, white, Math.Clamp(0.50f + 0.45f * pulse, 0f, 1f)));
                    SetRgb(p, FacetBase(fi, 4) + k, Mix(rock[3], gCol, Math.Clamp((0.10f + 0.16f * pulse) * glow, 0f, 1f)));
                    SetRgb(p, FacetBase(fi, 5) + k, Mix(rock[4], gCol, Math.Clamp((0.26f + 0.26f * pulse) * glow, 0f, 1f)));
                }
            }

            float[] shLevels = { 0.09f, 0.22f, 0.42f };
            int[] shBases = { RSh0, RSh1, RSh2 };
            for (int s = 0; s < 3; s++)
            {
                for (int k = 0; k < NSh; k++)
                {
                    float w = 0.85f + 0.25f * MathF.Sin(k / (float)NSh * MathF.PI * 2f);
                    SetRgb(p, shBases[s] + k, Mix(far[2], light, Math.Clamp(shLevels[s] * shaft * w, 0f, 1f)));
                }
            }

            for (int k = 0; k < NGlint; k++) SetRgb(p, RGlint + k, Mix(water[2], glint, GlintPat[k]));
            for (int k = 0; k < NDrip; k++) SetRgb(p, RDrip + k, Mix(far[1], glint, DripPat[k] * 0.85f));
            for (int k = 0; k < NRipple; k++) SetRgb(p, RRipple + k, Mix(water[2], glint, RipPat[k] * 0.60f));
            Rgb moteBase = Mix(far[2], light, 0.30f * shaft);
            for (int k = 0; k < NMote; k++) SetRgb(p, RMote + k, Mix(moteBase, white, MotePat[k] * shaft));

            return p;
        }

        private static void SetRgb(float[] p, int idx, Rgb c)
        {
            int o = idx * 3;
            p[o] = c.R; p[o + 1] = c.G; p[o + 2] = c.B;
        }

        private static void FillGrad(float[] p, int baseIdx, int n, Rgb[] stops)
        {
            for (int k = 0; k < n; k++)
            {
                float t = n <= 1 ? 0f : k / (float)(n - 1);
                float s = Math.Clamp(t, 0f, 1f) * (stops.Length - 1);
                int i = Math.Min((int)MathF.Floor(s), stops.Length - 2);
                SetRgb(p, baseIdx + k, Mix(stops[i], stops[i + 1], s - i));
            }
        }

        // ===== Noise / Dither Helpers =====

        private static float BayerVal(int x, int y) => (Bayer[((y & 3) << 2) | (x & 3)] + 0.5f) * (1f / 16f);

        private static byte Dq(int baseIdx, int n, float v, int x, int y)
        {
            float q = Math.Clamp(v, 0f, 1f) * (n - 1);
            int i = (int)q;
            if (q - i > BayerVal(x, y) * 0.8f + HashI(x, y, 999) * 0.2f) i++;
            return (byte)(baseIdx + Math.Min(i, n - 1));
        }

        private static byte At(int baseIdx, int n, int k)
        {
            int m = k % n;
            if (m < 0) m += n;
            return (byte)(baseIdx + m);
        }

        private static float ModF(float a, float n) { float r = a % n; return r < 0f ? r + n : r; }
        private static float Smooth(float t) => t * t * (3f - 2f * t);

        private static float HashI(int x, int y, int s)
        {
            unchecked
            {
                uint h = (uint)(x * 374761393) ^ (uint)(y * 668265263) ^ (uint)(s * 1442695041);
                h = (h ^ (h >> 13)) * 1274126177u;
                return (h ^ (h >> 16)) * (1f / 4294967296f);
            }
        }

        private static float VNoise(float x, float y, int s)
        {
            int xi = (int)MathF.Floor(x);
            int yi = (int)MathF.Floor(y);
            float xf = x - xi, yf = y - yi;
            float u = xf * xf * (3f - 2f * xf);
            float v = yf * yf * (3f - 2f * yf);
            float a = HashI(xi, yi, s), b = HashI(xi + 1, yi, s);
            float c = HashI(xi, yi + 1, s), d = HashI(xi + 1, yi + 1, s);
            return a + (b - a) * u + (c - a) * v + (a - b - c + d) * u * v;
        }

        private static float Fbm(float x, float y, int s, int oct)
        {
            float sum = 0f, amp = 0.5f, freq = 1f, norm = 0f;
            for (int i = 0; i < oct; i++)
            {
                sum += amp * VNoise(x * freq, y * freq, s + i * 17);
                norm += amp;
                amp *= 0.5f;
                freq *= 2f;
            }
            return sum / norm;
        }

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
