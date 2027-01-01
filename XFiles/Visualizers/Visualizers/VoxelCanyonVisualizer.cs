using System;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace XFiles.Visualizers.Visualizers
{
    /// <summary>
    /// Voxel-space raycasted canyon flyover: carves a winding terraced gorge with glowing
    /// mineral strata, a shimmering cyan river on the canyon floor, twilight nebula sky,
    /// and disguised horizon energy monoliths acting as a subtle 24-band VU equalizer.
    /// Zero per-frame allocations (320x180 unsafe BGRA pixel buffer -> single DrawImage).
    /// </summary>
    public sealed class VoxelCanyonVisualizer : IAudioVisualizer
    {
        public string Name => "Voxel Canyon";
        public string Id => "voxel-canyon";

        private const int BufW = 320;
        private const int BufH = 180;
        private const int MaxSteps = 68;
        private const float NearZ = 1.5f;
        private const float MaxDistance = 240f;
        private const float BaseStep = 1.25f;
        private const float StepGrowth = 1.042f;
        private const float FovRad = 1.26f; // ~72 deg
        private const float HorizonFrac = 0.44f;
        private const float AudioSmooth = 0.22f;

        private CanvasDevice _device;
        private CanvasBitmap _bitmap;
        private readonly byte[] _pixels = new byte[BufW * BufH * 4];
        private float _width, _height, _time;
        private float _dpi = 96f;

        private float _camZ;
        private float _camX;
        private float _camYaw;
        private float _camY = 26f;

        private float _smoothBass, _smoothMid, _smoothTreble, _smoothBeat;
        private readonly float[] _vuLevels = new float[26];
        private readonly float[] _vuPeaks = new float[26];
        private readonly object _resLock = new object();

        public void Initialize(CanvasDevice device)
        {
            _device = device;
            _camZ = 0f;
            _camX = CanyonCenterX(0f);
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
                    float raw = Math.Clamp(data.BandLevels[i] * 1.38f, 0f, 1f);
                    if (raw > _vuLevels[i]) _vuLevels[i] += (raw - _vuLevels[i]) * 0.58f;
                    else _vuLevels[i] = Math.Max(0f, _vuLevels[i] - dt * 1.45f);

                    if (_vuLevels[i] >= _vuPeaks[i]) _vuPeaks[i] = _vuLevels[i];
                    else _vuPeaks[i] = Math.Max(_vuLevels[i], _vuPeaks[i] - dt * 0.36f);
                }

                float bass = AvgRange(data.BandLevels, 0, 6);
                float mid = AvgRange(data.BandLevels, 10, 16);
                float treble = AvgRange(data.BandLevels, 20, 26);

                _smoothBass += (bass - _smoothBass) * AudioSmooth;
                _smoothMid += (mid - _smoothMid) * AudioSmooth;
                _smoothTreble += (treble - _smoothTreble) * AudioSmooth;
                _smoothBeat += (data.Beat - _smoothBeat) * 0.38f;
            }

            // Fly down the canyon spline smoothly, banking gently into curves
            float speed = 16f + _smoothBass * 22f + _smoothBeat * 10f;
            _camZ += speed * dt;

            float targetX = CanyonCenterX(_camZ);
            float lookAheadX = CanyonCenterX(_camZ + 28f);
            float desiredYaw = MathF.Atan2(lookAheadX - targetX, 28f);

            float follow = 1f - MathF.Exp(-3.5f * dt);
            _camX += (targetX - _camX) * follow;
            _camYaw += (desiredYaw - _camYaw) * follow;

            float desiredY = 22f + MathF.Sin(_time * 0.7f) * 3.5f + _smoothBass * 7f;
            _camY += (desiredY - _camY) * follow;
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

                RenderCanyon();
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
            pipeline.BloomAmount = 0.42f;
            pipeline.BloomBlur = 4.0f;
            pipeline.BloomThreshold = 0.30f;
            pipeline.VignetteEnabled = true;
            pipeline.VignetteAmount = 0.36f;
            pipeline.NoiseGrainEnabled = true;
            pipeline.NoiseGrainAmount = 0.025f;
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

        private unsafe void RenderCanyon()
        {
            int horizonY = (int)(BufH * HorizonFrac);
            float scaleY = BufH * 1.18f;
            float strataPulse = 0.35f + _smoothMid * 0.85f + _smoothBeat * 0.45f;
            float riverPulse = 0.55f + _smoothBass * 0.55f + _smoothTreble * 0.35f;

            // Fog color (deep twilight violet-crimson)
            const float fogR = 54f, fogG = 22f, fogB = 62f;

            fixed (byte* pBytes = _pixels)
            {
                uint* pDst = (uint*)pBytes;

                // 1. Twilight sky gradient + faint stars + distant sun/moon orb
                float orbX = BufW * 0.5f - _camYaw * 95f;
                float orbY = horizonY - 22f;
                float orbR = 16f + _smoothBeat * 3.5f;
                float orbR2 = orbR * orbR;
                float haloR2 = (orbR * 3.2f) * (orbR * 3.2f);

                for (int y = 0; y < BufH; y++)
                {
                    uint* row = pDst + y * BufW;
                    if (y < horizonY + 12)
                    {
                        float t = Math.Clamp((float)y / (horizonY + 12), 0f, 1f);
                        float t2 = t * t;
                        float sr = 10f + 56f * t2;
                        float sg = 8f + 18f * t2;
                        float sb = 26f + 42f * t;

                        float dy = y - orbY;
                        float dy2 = dy * dy;
                        for (int x = 0; x < BufW; x++)
                        {
                            float r = sr, g = sg, b = sb;
                            float dx = x - orbX;
                            float d2 = dx * dx + dy2;
                            if (d2 < haloR2)
                            {
                                if (d2 < orbR2)
                                {
                                    float u = 1f - d2 / orbR2;
                                    r = 245f; g = 140f + 95f * u; b = 130f + 95f * u;
                                }
                                else
                                {
                                    float h = 1f - MathF.Sqrt(d2) / (orbR * 3.2f);
                                    float h2 = h * h * (0.48f + _smoothBass * 0.28f);
                                    r += 190f * h2; g += 62f * h2; b += 110f * h2;
                                }
                            }
                            else if (y < horizonY - 10)
                            {
                                int st = HashInt(x, y);
                                if ((st & 511) == 0)
                                {
                                    float tw = 0.5f + 0.5f * MathF.Sin(_time * 2.5f + (st & 63));
                                    float v = (90f + 120f * tw) * (1f - t);
                                    r += v; g += v * 0.95f; b += v * 1.1f;
                                }
                            }

                            uint rb = (uint)Math.Clamp((int)r, 0, 255);
                            uint gb = (uint)Math.Clamp((int)g, 0, 255);
                            uint bb = (uint)Math.Clamp((int)b, 0, 255);
                            row[x] = 0xFF000000u | (rb << 16) | (gb << 8) | bb;
                        }
                    }
                    else
                    {
                        uint fogPx = 0xFF000000u | ((uint)fogR << 16) | ((uint)fogG << 8) | (uint)fogB;
                        for (int x = 0; x < BufW; x++) row[x] = fogPx;
                    }
                }

                // 2. Subtle disguised horizon monolith VU spires (drawn behind canyon walls!)
                const int vuBars = 24;
                int bandSpan = BufW - 40;
                for (int b = 0; b < vuBars; b++)
                {
                    int x0 = 20 + b * bandSpan / vuBars + 2;
                    int x1 = 20 + (b + 1) * bandSpan / vuBars - 2;
                    float lvl = _vuLevels[b];
                    float pk = _vuPeaks[b];
                    int barH = (int)(lvl * 38f);
                    int yTop = Math.Max(4, horizonY - barH);

                    for (int y = yTop; y <= horizonY; y++)
                    {
                        float grad = 1f - (float)(y - yTop) / Math.Max(1, barH);
                        float alpha = 0.14f + 0.24f * grad * (0.4f + lvl * 0.6f);
                        float cr = 50f + 185f * grad;
                        float cg = 195f - 80f * grad;
                        float cb = 245f;

                        uint* row = pDst + y * BufW;
                        for (int x = x0; x <= x1; x++)
                        {
                            uint bg = row[x];
                            float br = (bg >> 16) & 0xFF;
                            float bgc = (bg >> 8) & 0xFF;
                            float bb = bg & 0xFF;
                            uint nr = (uint)Math.Clamp((int)(br + cr * alpha), 0, 255);
                            uint ng = (uint)Math.Clamp((int)(bgc + cg * alpha), 0, 255);
                            uint nb = (uint)Math.Clamp((int)(bb + cb * alpha), 0, 255);
                            row[x] = 0xFF000000u | (nr << 16) | (ng << 8) | nb;
                        }
                    }

                    // Peak crystal cap
                    int pkY = horizonY - (int)(pk * 38f);
                    if (pk > 0.12f && pkY >= 2 && pkY < BufH)
                    {
                        uint* pkRow = pDst + pkY * BufW;
                        for (int x = x0; x <= x1; x++)
                        {
                            uint bg = pkRow[x];
                            uint nr = (uint)Math.Clamp((int)(((bg >> 16) & 0xFF) + 140), 0, 255);
                            uint ng = (uint)Math.Clamp((int)(((bg >> 8) & 0xFF) + 210), 0, 255);
                            uint nb = (uint)Math.Clamp((int)((bg & 0xFF) + 255), 0, 255);
                            pkRow[x] = 0xFF000000u | (nr << 16) | (ng << 8) | nb;
                        }
                    }
                }

                // 3. Front-to-back voxel canyon raycast
                for (int col = 0; col < BufW; col++)
                {
                    float u = (col + 0.5f) / BufW - 0.5f;
                    float rayAngle = _camYaw + u * FovRad;
                    float dx = MathF.Sin(rayAngle);
                    float dz = MathF.Cos(rayAngle);

                    int bandIdx = Math.Clamp((col * 26) / BufW, 0, 25);
                    float bandEnergy = _vuLevels[bandIdx];

                    int yMin = BufH;
                    float dist = NearZ;
                    float step = BaseStep;

                    for (int s = 0; s < MaxSteps && dist < MaxDistance; s++)
                    {
                        float wx = _camX + dx * dist;
                        float wz = _camZ + dz * dist;

                        float h = SampleCanyonHeight(wx, wz, out bool isRiver, out float wallFactor);
                        if (!isRiver && dist < 75f)
                            h += bandEnergy * 6.5f * wallFactor * (1f - dist / 75f);

                        int screenY = (int)(horizonY + (_camY - h) / dist * scaleY);
                        if (screenY < 0) screenY = 0;

                        if (screenY < yMin)
                        {
                            float fogT = dist / MaxDistance;
                            fogT *= fogT;

                            float cr, cg, cb;
                            if (isRiver)
                            {
                                // Glowing reflective canyon river with moving ripples
                                float rip = 0.5f + 0.5f * MathF.Sin(wz * 0.45f - _time * 4.5f + MathF.Sin(wx * 0.35f) * 2f);
                                cr = (14f + 35f * rip) * riverPulse;
                                cg = (95f + 115f * rip + bandEnergy * 55f) * riverPulse;
                                cb = (155f + 90f * rip) * riverPulse;
                            }
                            else
                            {
                                // Terraced crimson/obsidian sandstone with glowing mineral strata
                                float hNorm = Math.Clamp(h / 46f, 0f, 1f);
                                float strata = MathF.Sin(h * 0.85f + wz * 0.04f);
                                bool glowBand = strata > 0.84f;

                                // Base rocky cliff shading (dark obsidian gorge -> burnt sienna mesas)
                                float shade = 0.52f + 0.48f * MathF.Cos((wx - CanyonCenterX(wz)) * 0.14f);
                                cr = (42f + 148f * hNorm) * shade;
                                cg = (20f + 56f * hNorm) * shade;
                                cb = (48f + 46f * (1f - hNorm)) * shade;

                                if (glowBand)
                                {
                                    float gAmt = Math.Clamp((strata - 0.84f) * 6.2f * strataPulse * (0.35f + bandEnergy * 0.9f), 0f, 1f);
                                    cr += (255f - cr) * gAmt * 0.45f;
                                    cg += (220f - cg) * gAmt * 0.85f;
                                    cb += (255f - cb) * gAmt;
                                }
                            }

                            // Distance atmospheric haze
                            uint r8 = (uint)Math.Clamp((int)(cr + (fogR - cr) * fogT), 0, 255);
                            uint g8 = (uint)Math.Clamp((int)(cg + (fogG - cg) * fogT), 0, 255);
                            uint b8 = (uint)Math.Clamp((int)(cb + (fogB - cb) * fogT), 0, 255);
                            uint px = 0xFF000000u | (r8 << 16) | (g8 << 8) | b8;

                            // Subtle bright rim pixel on top cliff ledge
                            uint rimPx = px;
                            if (!isRiver && fogT < 0.72f)
                            {
                                uint rr = (uint)Math.Min(255, (int)r8 + (int)(40 * (1f - fogT)));
                                uint rg = (uint)Math.Min(255, (int)g8 + (int)(26 * (1f - fogT)));
                                uint rb = (uint)Math.Min(255, (int)b8 + (int)(32 * (1f - fogT)));
                                rimPx = 0xFF000000u | (rr << 16) | (rg << 8) | rb;
                            }

                            pDst[screenY * BufW + col] = rimPx;
                            for (int y = screenY + 1; y < yMin; y++)
                                pDst[y * BufW + col] = px;

                            yMin = screenY;
                            if (yMin <= 0) break;
                        }

                        dist += step;
                        step *= StepGrowth;
                    }
                }
            }
        }

        private static float CanyonCenterX(float z)
        {
            return MathF.Sin(z * 0.022f) * 26f + MathF.Cos(z * 0.009f) * 14f;
        }

        private static float SampleCanyonHeight(float x, float z, out bool isRiver, out float wallFactor)
        {
            float cx = CanyonCenterX(z);
            float d = MathF.Abs(x - cx);
            float riverHalfW = 7.5f + MathF.Sin(z * 0.05f) * 2.2f;

            if (d < riverHalfW)
            {
                isRiver = true;
                wallFactor = 0f;
                return 2.0f;
            }

            isRiver = false;
            float t = Math.Clamp((d - riverHalfW) / 26f, 0f, 1f);
            // Smooth canyon wall ramp + terraced voxel steps
            wallFactor = t * t * (3f - 2f * t);
            float n = ValueNoise(x * 0.055f, z * 0.055f) * 0.65f + ValueNoise(x * 0.13f, z * 0.13f) * 0.35f;
            float rawH = 3.5f + wallFactor * (26f + n * 24f);

            // Quantize slightly into crisp geological terraces
            float terraced = MathF.Floor(rawH * 0.45f) / 0.45f;
            return rawH * 0.35f + terraced * 0.65f;
        }

        private static float ValueNoise(float x, float z)
        {
            int xi = (int)MathF.Floor(x);
            int zi = (int)MathF.Floor(z);
            float xf = x - xi;
            float zf = z - zi;
            float u = xf * xf * (3f - 2f * xf);
            float v = zf * zf * (3f - 2f * zf);

            float v00 = Hash01(xi, zi);
            float v10 = Hash01(xi + 1, zi);
            float v01 = Hash01(xi, zi + 1);
            float v11 = Hash01(xi + 1, zi + 1);
            return (v00 + (v10 - v00) * u) + ((v01 + (v11 - v01) * u) - (v00 + (v10 - v00) * u)) * v;
        }

        private static float Hash01(int x, int z) => (HashInt(x, z) & 0x7fffffff) * (1f / 0x7fffffff);

        private static int HashInt(int x, int z)
        {
            unchecked
            {
                int n = x * 374761393 + z * 668265263;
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
