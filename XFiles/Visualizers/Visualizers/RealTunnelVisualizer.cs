using System;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace XFiles.Visualizers.Visualizers
{
    /// <summary>
    /// Classic late-90s RealPlayer / demoscene curving tubular wormhole tunnel:
    /// flies endlessly inward through a cylindrical neon-ribbed energy tube that
    /// curves smoothly left/right/up/down, with precomputed 1/r polar LUT mapping
    /// (zero per-pixel trig), audio-reactive travelling shockwave rings shooting
    /// down the cylinder, 26 angular FFT wall ribs, and a luminous vanishing core.
    /// Zero per-frame heap allocations; locked 60 FPS on Xbox.
    /// </summary>
    public sealed class RealTunnelVisualizer : IAudioVisualizer
    {
        public string Name => "RealPlayer Tunnel";
        public string Id => "realplayer-tunnel";

        private const int BufW = 426;
        private const int BufH = 240;
        // Oversized LUT (2x viewport) lets us smoothly shift the vanishing point so the tube bends & curves!
        private const int LutW = BufW * 2;
        private const int LutH = BufH * 2;
        private const int TexSize = 256;
        private const int TexMask = TexSize - 1;

        private readonly ushort[] _lutDepth = new ushort[LutW * LutH];
        private readonly byte[] _lutAngle = new byte[LutW * LutH];
        private readonly byte[] _lutShade = new byte[LutW * LutH];
        private readonly byte[] _lutSector = new byte[LutW * LutH]; // 0..25 angular FFT sector

        // Procedural glowing neon ribbed cylinder texture (luminance + secondary accent channel)
        private readonly byte[] _texCore = new byte[TexSize * TexSize];
        private readonly byte[] _texAccent = new byte[TexSize * TexSize];

        private readonly byte[] _pixels = new byte[BufW * BufH * 4];
        private readonly float[] _sectorBands = new float[26];
        private readonly float[] _ringPulse = new float[4]; // travelling depth pulses down the tube
        private readonly bool[] _ringActive = new bool[4];
        private int _nextRing;
        private float _ringCooldown;

        private float _smoothBass, _smoothMid, _smoothTreble, _beatPulse;
        private float _time, _depthScroll, _angleScroll, _hueShift;
        private float _width, _height;
        private float _dpi = 96f;

        private CanvasDevice _device;
        private CanvasBitmap _bitmap;
        private readonly object _resLock = new object();

        public void Initialize(CanvasDevice device)
        {
            _device = device;
            BuildPolarLut();
            BuildTubeTexture();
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

        private void BuildPolarLut()
        {
            float cx = LutW * 0.5f;
            float cy = LutH * 0.5f;
            float depthScale = BufH * 36.0f;
            float maxDist = MathF.Sqrt(BufW * BufW * 0.25f + BufH * BufH * 0.25f);

            for (int y = 0; y < LutH; y++)
            {
                float dy = y - cy;
                int rowOff = y * LutW;
                for (int x = 0; x < LutW; x++)
                {
                    float dx = x - cx;
                    float dist = MathF.Sqrt(dx * dx + dy * dy);
                    float safeDist = MathF.Max(dist, 2.2f);

                    int depth = (int)(depthScale / safeDist);
                    float ang = MathF.Atan2(dy, dx); // -PI..PI
                    float angNorm = (ang / (MathF.PI * 2f)) + 0.5f; // 0..1
                    int u = ((int)(angNorm * TexSize)) & TexMask;
                    int sector = Math.Clamp((int)(angNorm * 26f), 0, 25);

                    // Depth-fog shading: pitch-dark vanishing point -> rich bright foreground tube wall
                    float shade = Math.Clamp((dist - 5f) / (maxDist * 0.85f), 0f, 1f);
                    shade = MathF.Pow(shade, 0.78f);

                    int idx = rowOff + x;
                    _lutDepth[idx] = (ushort)(depth & 0xFFFF);
                    _lutAngle[idx] = (byte)u;
                    _lutShade[idx] = (byte)(shade * 255f);
                    _lutSector[idx] = (byte)sector;
                }
            }
        }

        private void BuildTubeTexture()
        {
            // Classic RealPlayer / demoscene luminous ribbed cyber-tunnel texture (256x256 seamless)
            for (int v = 0; v < TexSize; v++)
            {
                float vf = (v / (float)TexSize) * MathF.PI * 2f;
                // Concentric glowing tunnel rings along depth (v)
                float ringBand = MathF.Pow(0.5f + 0.5f * MathF.Cos(vf * 6f), 4.0f);
                float fineRing = MathF.Pow(0.5f + 0.5f * MathF.Cos(vf * 18f), 6.0f);

                for (int u = 0; u < TexSize; u++)
                {
                    float uf = (u / (float)TexSize) * MathF.PI * 2f;

                    // Longitudinal glowing plasma ribs + twisting helix strands
                    float ribs = MathF.Pow(0.5f + 0.5f * MathF.Cos(uf * 13f), 5.0f);
                    float helix = MathF.Pow(0.5f + 0.5f * MathF.Sin(uf * 4f + vf * 4f), 3.5f);
                    float plasma = 0.5f + 0.5f * MathF.Sin(uf * 3f - vf * 2f + MathF.Sin(vf * 3f + uf * 2f));

                    // Crisp glowing tiles / tech cells inside the tube wall
                    int tileU = (u >> 4) & 1;
                    int tileV = (v >> 4) & 1;
                    float checker = ((tileU ^ tileV) == 0) ? 0.24f : 0.08f;

                    float core = Math.Clamp(checker + plasma * 0.34f + ringBand * 0.55f + ribs * 0.42f, 0f, 1f);
                    float accent = Math.Clamp(helix * 0.65f + fineRing * 0.55f + ringBand * ribs * 0.90f, 0f, 1f);

                    int idx = (v << 8) | u;
                    _texCore[idx] = (byte)(core * 255f);
                    _texAccent[idx] = (byte)(accent * 255f);
                }
            }
        }

        public void Update(AudioData data, TimeSpan elapsed)
        {
            float dt = Math.Clamp((float)elapsed.TotalSeconds, 0.001f, 0.05f);
            _time += dt;

            if (data.BandLevels != null && data.BandLevels.Length > 0)
            {
                int n = data.BandLevels.Length;
                float bass = 0f, mid = 0f, treble = 0f;
                int bEnd = Math.Min(6, n);
                int mStart = Math.Min(8, n), mEnd = Math.Min(16, n);
                int tStart = Math.Min(16, n), tEnd = Math.Min(26, n);
                for (int i = 0; i < bEnd; i++) bass += data.BandLevels[i];
                bass /= Math.Max(1, bEnd);
                for (int i = mStart; i < mEnd; i++) mid += data.BandLevels[i];
                mid /= Math.Max(1, mEnd - mStart);
                for (int i = tStart; i < tEnd; i++) treble += data.BandLevels[i];
                treble /= Math.Max(1, tEnd - tStart);

                _smoothBass += (bass - _smoothBass) * 0.28f;
                _smoothMid += (mid - _smoothMid) * 0.25f;
                _smoothTreble += (treble - _smoothTreble) * 0.25f;
                _beatPulse = Math.Max(_beatPulse * MathF.Pow(0.05f, dt), data.Beat);

                for (int i = 0; i < 26 && i < n; i++)
                {
                    float target = Math.Clamp(data.BandLevels[i] * 1.3f, 0f, 1.2f);
                    _sectorBands[i] += (target - _sectorBands[i]) * (target > _sectorBands[i] ? 0.50f : 0.16f);
                }

                // Launch luminous depth shockwave rings rushing outward from the tunnel core on beats
                _ringCooldown -= dt;
                if (data.Beat > 0.52f && _ringCooldown <= 0f)
                {
                    _ringCooldown = 0.24f;
                    int idx = _nextRing;
                    _nextRing = (_nextRing + 1) % _ringPulse.Length;
                    _ringActive[idx] = true;
                    _ringPulse[idx] = 240f; // starts deep inside the tunnel
                }
            }

            // Continuous inward flight speed (surges forward on bass & beats!)
            _depthScroll += (95f + _smoothBass * 185f + _beatPulse * 115f) * dt;
            // Smooth hypnotic barrel rotation (reverses slowly over time like classic RealPlayer)
            float spinDir = MathF.Sin(_time * 0.28f);
            _angleScroll += (18f + _smoothMid * 36f) * spinDir * dt;
            _hueShift = (_hueShift + (0.045f + _smoothTreble * 0.08f) * dt) % 1f;

            for (int i = 0; i < _ringPulse.Length; i++)
            {
                if (!_ringActive[i]) continue;
                _ringPulse[i] -= (140f + _smoothBass * 160f) * dt;
                if (_ringPulse[i] < 10f) _ringActive[i] = false;
            }
        }

        public void Draw(CanvasDrawingSession ds)
        {
            if (_device == null || _width <= 0 || _height <= 0) return;

            if (ds.Dpi > 0f && MathF.Abs(ds.Dpi - _dpi) > 0.1f)
                _dpi = ds.Dpi;

            lock (_resLock)
            {
                if (_device == null) return;
                EnsureBitmap();
                if (_bitmap == null) return;

                RenderTunnel();
                _bitmap.SetPixelBytes(_pixels);
                ds.DrawImage(_bitmap, new Rect(0, 0, _width, _height), _bitmap.Bounds,
                    1f, CanvasImageInterpolation.Linear);
            }
        }

        private void EnsureBitmap()
        {
            if (_bitmap != null && MathF.Abs(_bitmap.Dpi - _dpi) < 0.1f) return;
            _bitmap?.Dispose();
            _bitmap = CanvasBitmap.CreateFromBytes(
                _device, _pixels, BufW, BufH, DirectXPixelFormat.B8G8R8A8UIntNormalized, _dpi);
        }

        private unsafe void RenderTunnel()
        {
            // Smoothly shift the LUT sampling window so the vanishing point curves around organically!
            int shiftX = (BufW >> 1) + (int)(MathF.Sin(_time * 0.72f) * (BufW * 0.24f) + MathF.Cos(_time * 0.37f) * (BufW * 0.10f));
            int shiftY = (BufH >> 1) + (int)(MathF.Cos(_time * 0.58f) * (BufH * 0.24f) + MathF.Sin(_time * 0.43f) * (BufH * 0.08f));
            shiftX = Math.Clamp(shiftX, 4, LutW - BufW - 4);
            shiftY = Math.Clamp(shiftY, 4, LutH - BufH - 4);

            int depthOff = (int)_depthScroll;
            int angleOff = (int)_angleScroll;

            // Dynamic dual-tone RealPlayer palette (primary deep cyan/blue/purple + bright complementary highlight)
            HslToRgbFloat(_hueShift, 0.88f, 0.52f, out float pR, out float pG, out float pB);
            HslToRgbFloat((_hueShift + 0.34f) % 1f, 0.96f, 0.64f, out float aR, out float aG, out float aB);

            float beatGlow = 0.20f + _beatPulse * 0.45f;
            float coreCenterX = (LutW * 0.5f) - shiftX;
            float coreCenterY = (LutH * 0.5f) - shiftY;
            float coreHaloR = 46f + _smoothBass * 28f + _beatPulse * 20f;
            float invCoreHalo = 1f / coreHaloR;

            fixed (byte* pDstBytes = _pixels)
            fixed (ushort* pDepth = _lutDepth)
            fixed (byte* pAngle = _lutAngle)
            fixed (byte* pShade = _lutShade)
            fixed (byte* pSector = _lutSector)
            fixed (byte* pCore = _texCore)
            fixed (byte* pAccent = _texAccent)
            fixed (float* pBands = _sectorBands)
            {
                uint* pDst = (uint*)pDstBytes;

                for (int y = 0; y < BufH; y++)
                {
                    int lutRow = (y + shiftY) * LutW + shiftX;
                    uint* dstRow = pDst + y * BufW;
                    float dy = y - coreCenterY;
                    float dy2 = dy * dy;

                    for (int x = 0; x < BufW; x++)
                    {
                        int lIdx = lutRow + x;
                        int rawDepth = pDepth[lIdx];
                        int v = (rawDepth + depthOff) & TexMask;
                        // Subtle spiral twist down the tunnel length
                        int twist = rawDepth >> 2;
                        int u = (pAngle[lIdx] + angleOff + twist) & TexMask;

                        int tIdx = (v << 8) | u;
                        float core = pCore[tIdx] * (1f / 255f);
                        float acc = pAccent[tIdx] * (1f / 255f);
                        float shade = pShade[lIdx] * (1f / 255f);

                        // Subtle angular FFT wall-rib glow (26 sectors around the cylinder)
                        float bandBoost = pBands[pSector[lIdx]];
                        float wallGain = (0.65f + bandBoost * 0.95f) * shade;

                        // Check travelling beat shockwave rings inside the cylinder
                        float ringHit = 0f;
                        for (int k = 0; k < 4; k++)
                        {
                            if (!_ringActive[k]) continue;
                            float dRing = MathF.Abs(rawDepth - _ringPulse[k]);
                            if (dRing < 16f)
                            {
                                float f = 1f - dRing * (1f / 16f);
                                ringHit += f * f;
                            }
                        }

                        float r = (pR * core * wallGain + aR * acc * (wallGain + bandBoost * 0.35f)) + ringHit * (180f + aR * 0.4f) * shade;
                        float g = (pG * core * wallGain + aG * acc * (wallGain + bandBoost * 0.35f)) + ringHit * (210f + aG * 0.4f) * shade;
                        float b = (pB * core * wallGain + aB * acc * (wallGain + bandBoost * 0.35f)) + ringHit * (255f) * shade;

                        // Luminous central tunnel vanishing-point light portal (classic RealPlayer glow!)
                        float dx = x - coreCenterX;
                        float d2 = dx * dx + dy2;
                        if (d2 < coreHaloR * coreHaloR)
                        {
                            float cf = 1f - MathF.Sqrt(d2) * invCoreHalo;
                            float cf2 = cf * cf * (0.55f + beatGlow);
                            r += (130f + aR * 0.5f) * cf2;
                            g += (180f + aG * 0.5f) * cf2;
                            b += 255f * cf2;
                        }

                        uint r8 = (uint)Math.Clamp((int)r, 0, 255);
                        uint g8 = (uint)Math.Clamp((int)g, 0, 255);
                        uint b8 = (uint)Math.Clamp((int)b, 0, 255);
                        dstRow[x] = 0xFF000000u | (r8 << 16) | (g8 << 8) | b8;
                    }
                }
            }
        }

        private static void HslToRgbFloat(float h, float s, float l, out float r, out float g, out float b)
        {
            h -= MathF.Floor(h);
            float hue = h * 360f;
            float c = (1f - Math.Abs(2f * l - 1f)) * s;
            float x = c * (1f - Math.Abs((hue / 60f) % 2f - 1f));
            float m = l - c / 2f;
            float rf, gf, bf;
            if (hue < 60f) { rf = c; gf = x; bf = 0f; }
            else if (hue < 120f) { rf = x; gf = c; bf = 0f; }
            else if (hue < 180f) { rf = 0f; gf = c; bf = x; }
            else if (hue < 240f) { rf = 0f; gf = x; bf = c; }
            else if (hue < 300f) { rf = x; gf = 0f; bf = c; }
            else { rf = c; gf = 0f; bf = x; }
            r = (rf + m) * 255f;
            g = (gf + m) * 255f;
            b = (bf + m) * 255f;
        }

        public void ConfigurePipeline(PostProcessPipeline pipeline)
        {
            pipeline.FeedbackOpacity = 0.28f;
            pipeline.FeedbackZoom = 1.005f;
            pipeline.FeedbackDecay = 0.03f;
            pipeline.BloomEnabled = true;
            pipeline.BloomAmount = 0.42f;
            pipeline.BloomBlur = 7.5f;
            pipeline.BloomThreshold = 0.26f;
            pipeline.VignetteEnabled = true;
            pipeline.VignetteAmount = 0.24f;
        }
    }
}
