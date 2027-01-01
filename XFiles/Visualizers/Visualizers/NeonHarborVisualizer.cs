using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace XFiles.Visualizers.Visualizers
{
    /// <summary>
    /// Pixel-art cyberpunk harbor parallax visualizer inspired by neon-harbor-parallax:
    /// 7 depth-layered indexed color-cycling strips (sky + clouds, far skyline, mid towers
    /// with neon signs &amp; hologram megatower, suspension bridge, harbor boats, near framing
    /// towers, elevated waterfront avenue) composited with flying hovercars, dual-lane traffic,
    /// wavy mirrored harbor reflections, rain ripple rings, slanted rain, and 3 cycling moods.
    /// Audio reactivity drives parallax kick, neon sign/window/hologram luminance, water
    /// ripple intensity, and rain shimmer.
    /// </summary>
    public sealed class NeonHarborVisualizer : IAudioVisualizer
    {
        public string Name => "Neon Harbor";
        public string Id => "neon-harbor";

        private const int ArtH = 300;
        private const int LayerW = 2048;
        private const int LayerCount = 7;
        private const int Waterline = 188;
        private const int SignCount = 8;
        private const float MoodSeconds = 90f;
        private const float AudioSmooth = 0.22f;

        // Layers back to front: sky, far skyline, mid towers, bridge, boats, near towers, avenue
        // Smooth sub-pixel GPU scrolling eliminates integer-pixel staircase judder.
        private static readonly float[] BaseSpeed = { 0.45f, 1.35f, 2.85f, 4.10f, 5.10f, 7.60f, 10.50f };
        private static readonly float[] LayerBassKick = { 0.20f, 0.35f, 0.55f, 0.70f, 0.80f, 1.00f, 1.25f };
        private static readonly float[] FlyVel = { 34f, -26f, 22f };
        private static readonly float[] FlyYs = { 60f, 82f, 112f };

        // Active vertical crop [y0..y1) for each layer strip in ArtH=300 (cuts CPU fill & upload cost)
        private static readonly int[] LayerY0 = { 0, 62, 0, 66, 188, 0, 206 };
        private static readonly int[] LayerY1 = { Waterline, Waterline, Waterline, Waterline, 240, ArtH, ArtH };

        private static readonly int[] Bayer =
        {
            0, 8, 2, 10,
            12, 4, 14, 6,
            3, 11, 1, 9,
            15, 7, 13, 5
        };

        private static readonly float[] PatMarq = { 1f, 1f, 0.12f, 0.12f, 1f, 1f, 0.12f, 0.12f };
        private static readonly float[] PatFlk = { 1f, 1f, 1f, 1f, 0.10f, 1f, 0.45f, 1f };
        private static readonly float[] PatBlink = { 1f, 0.25f, 0f, 0f, 0f, 0f, 0f, 0f };
        private static readonly float[] PatWin = { 1f, 0.85f, 0.95f, 0.70f, 1f, 0.05f, 0.90f, 0.80f };
        private static readonly float[] PatNeon = { 1f, 0.75f, 0.45f, 0.25f, 0.15f, 0.15f, 0.25f, 0.55f };
        private static readonly float[] PatHolo = { 1f, 0.75f, 0.50f, 0.36f, 0.30f, 0.27f, 0.25f, 0.25f, 0.26f, 0.28f, 0.34f, 0.50f };

        // Fixed palette layout (<= 256 entries, 0 = transparent)
        private const int RNone = 0;
        private const int RSky = 1, NSky = 20;
        private const int RCloud = 21, NCloud = 6;
        private const int RBldF = 27, NBldF = 4;
        private const int RBldM = 31, NBldM = 5;
        private const int RBldN = 36, NBldN = 5;
        private const int RWinW = 41, NWinW = 8;
        private const int RWinC = 49, NWinC = 8;
        private const int RBlink = 57, NBlink = 8;
        private const int RSignsBase = 65; // 8 signs * (8 tube + 2 steady/glow) = 80 -> 65..144
        private const int RDock = 145, NDock = 5;
        private const int RLamp = 150, NLamp = 3;
        private const int RWater = 153, NWater = 5;
        private const int RWrip = 158;
        private const int RRainC = 159;
        private const int RLaneA = 160;
        private const int RLaneB = 161;
        private const int RLaneC = 162;
        private const int RSteel = 163, NSteel = 4;
        private const int RBridgeL = 167, NBridgeL = 8;
        private const int RNeon = 175, NNeon = 8;
        private const int RHolo = 183, NHolo = 12;
        private const int PaletteUsed = 195;

        private static int SignTubeBase(int i) => RSignsBase + i * 10;
        private static int SignGlowBase(int i) => RSignsBase + i * 10 + 8;

        private struct CycleDef
        {
            public int BaseIdx;
            public int Count;
            public float Rate;
            public bool Blend;
            public int BandIndex; // -1 = none, 0..25 = audio band boost
        }

        private static readonly CycleDef[] Cycles =
        {
            new CycleDef { BaseIdx = RWinW, Count = NWinW, Rate = 0.35f, Blend = true, BandIndex = 2 },
            new CycleDef { BaseIdx = RWinC, Count = NWinC, Rate = 0.30f, Blend = true, BandIndex = 12 },
            new CycleDef { BaseIdx = RBlink, Count = NBlink, Rate = 2.5f, Blend = false, BandIndex = 20 },
            new CycleDef { BaseIdx = RSignsBase + 0 * 10, Count = 8, Rate = 7.0f, Blend = false, BandIndex = 1 },
            new CycleDef { BaseIdx = RSignsBase + 1 * 10, Count = 8, Rate = 2.1f, Blend = false, BandIndex = 5 },
            new CycleDef { BaseIdx = RSignsBase + 2 * 10, Count = 8, Rate = 5.0f, Blend = false, BandIndex = 9 },
            new CycleDef { BaseIdx = RSignsBase + 3 * 10, Count = 8, Rate = 3.1f, Blend = false, BandIndex = 13 },
            new CycleDef { BaseIdx = RSignsBase + 4 * 10, Count = 8, Rate = 6.0f, Blend = false, BandIndex = 16 },
            new CycleDef { BaseIdx = RSignsBase + 5 * 10, Count = 8, Rate = 2.7f, Blend = false, BandIndex = 19 },
            new CycleDef { BaseIdx = RSignsBase + 6 * 10, Count = 8, Rate = 4.2f, Blend = false, BandIndex = 22 },
            new CycleDef { BaseIdx = RSignsBase + 7 * 10, Count = 8, Rate = 1.7f, Blend = false, BandIndex = 24 },
            new CycleDef { BaseIdx = RBridgeL, Count = NBridgeL, Rate = 2.5f, Blend = true, BandIndex = 8 },
            new CycleDef { BaseIdx = RNeon, Count = NNeon, Rate = 9.0f, Blend = true, BandIndex = 18 },
            new CycleDef { BaseIdx = RHolo, Count = NHolo, Rate = 7.0f, Blend = true, BandIndex = 11 }
        };

        // Pre-baked 7-layer indexed atlas + disguised building-window VU maps (mid & near towers)
        private byte[] _atlas;
        private byte[] _vuHeightMid;   // 0 = not a VU window, 1..255 = normalized floor height (0=base, 1=roof)
        private byte[] _vuBandMid;     // 0..25 FFT band index per tower column (Layer 2)
        private byte[] _vuHeightNear;  // same for Layer 5 framing towers
        private byte[] _vuBandNear;
        private float[][] _moodPals;
        private readonly float[] _curPal = new float[256 * 3];
        private readonly float[] _tmpPal = new float[256 * 3];
        private readonly float[] _palR = new float[256];
        private readonly float[] _palG = new float[256];
        private readonly float[] _palB = new float[256];

        // Scroll accumulators (continuous, audio-reactive, wrapped mod LayerW)
        private readonly float[] _layerOff = new float[LayerCount];
        private readonly float[] _laneOff = new float[4];
        private readonly float[] _flyOff = new float[3];
        private readonly float[] _cyclePhase = new float[14];

        // Audio state (including snappy VU bar levels + peak-hold per band for building lights)
        private float _smoothBass, _smoothMid, _smoothTreble, _smoothBeat;
        private readonly float[] _smoothBands = new float[26];
        private readonly float[] _vuLevels = new float[26];
        private readonly float[] _vuPeaks = new float[26];
        private float _time;
        private float _moodTime;

        // Win2D GPU-layered sub-pixel resources
        private CanvasDevice _device;
        private readonly CanvasBitmap[] _layerBitmaps = new CanvasBitmap[LayerCount];
        private readonly byte[][] _layerBytes = new byte[LayerCount][];
        private CanvasRenderTarget _sceneTarget;
        private CanvasLinearGradientBrush _waterGradBrush;
        private int _stripW;
        private float _width, _height;
        private float _dpi = 96f;
        private readonly object _resLock = new object();

        public void Initialize(CanvasDevice device)
        {
            _device = device;
            if (_atlas == null)
            {
                _atlas = new byte[LayerW * ArtH * LayerCount];
                _vuHeightMid = new byte[LayerW * ArtH];
                _vuBandMid = new byte[LayerW];
                _vuHeightNear = new byte[LayerW * ArtH];
                _vuBandNear = new byte[LayerW];
                BuildAtlas();
            }
            if (_moodPals == null)
            {
                _moodPals = BuildMoodPalettes();
            }
        }

        public void Update(AudioData data, TimeSpan elapsed)
        {
            float dt = (float)elapsed.TotalSeconds;
            if (dt <= 0f || dt > 0.25f) dt = 0.016f;
            _time += dt;
            _moodTime += dt * (1f + _smoothBass * 0.25f);

            if (data.BandLevels != null && data.BandLevels.Length > 0)
            {
                int n = data.BandLevels.Length;
                for (int i = 0; i < 26 && i < n; i++)
                {
                    float raw = data.BandLevels[i];
                    _smoothBands[i] += (raw - _smoothBands[i]) * AudioSmooth;

                    // Snappy VU bar envelope for building windows: fast attack, smooth gravity decay
                    float boosted = Math.Clamp(raw * 1.35f, 0f, 1f);
                    if (boosted > _vuLevels[i])
                        _vuLevels[i] += (boosted - _vuLevels[i]) * 0.58f;
                    else
                        _vuLevels[i] = Math.Max(0f, _vuLevels[i] - dt * 1.45f);

                    if (_vuLevels[i] >= _vuPeaks[i])
                        _vuPeaks[i] = _vuLevels[i];
                    else
                        _vuPeaks[i] = Math.Max(_vuLevels[i], _vuPeaks[i] - dt * 0.38f);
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
                _smoothBeat += (data.Beat - _smoothBeat) * 0.38f;
            }

            // Advance parallax offsets smoothly with bass kick (never snaps)
            for (int l = 0; l < LayerCount; l++)
            {
                float spd = BaseSpeed[l] * (1f + _smoothBass * LayerBassKick[l]);
                _layerOff[l] = ModF(_layerOff[l] + spd * dt, LayerW);
            }

            float aveSpd = BaseSpeed[6] * (1f + _smoothBass * LayerBassKick[6]);
            float brSpd = BaseSpeed[3] * (1f + _smoothBass * LayerBassKick[3]);
            float trafficBoost = 1f + _smoothMid * 0.5f + _smoothBeat * 0.35f;
            _laneOff[0] = ModF(_laneOff[0] + (aveSpd - 13f * trafficBoost) * dt, LayerW);
            _laneOff[1] = ModF(_laneOff[1] + (aveSpd + 16f * trafficBoost) * dt, LayerW);
            _laneOff[2] = ModF(_laneOff[2] + (brSpd - 9f * trafficBoost) * dt, LayerW);
            _laneOff[3] = ModF(_laneOff[3] + (brSpd + 10f * trafficBoost) * dt, LayerW);

            for (int j = 0; j < 3; j++)
                _flyOff[j] = ModF(_flyOff[j] + (2.2f - FlyVel[j] * (1f + _smoothTreble * 0.45f)) * dt, LayerW);

            for (int i = 0; i < Cycles.Length; i++)
            {
                float band = Cycles[i].BandIndex >= 0 ? _smoothBands[Cycles[i].BandIndex] : 0f;
                float mult = 1f + band * 1.15f + _smoothBeat * 0.4f;
                _cyclePhase[i] = ModF(_cyclePhase[i] + Cycles[i].Rate * mult * dt, Cycles[i].Count);
            }
        }

        public void Draw(CanvasDrawingSession ds)
        {
            if (_device == null || _atlas == null || _width <= 0f || _height <= 0f) return;

            if (ds.Dpi > 0f && MathF.Abs(ds.Dpi - _dpi) > 0.1f)
                _dpi = ds.Dpi;

            int targetArtW = Math.Clamp((int)MathF.Round(ArtH * (_width / Math.Max(1f, _height))), 320, 640);
            int targetStripW = targetArtW + 2; // +2 cols cover sub-pixel fractional left shift cleanly

            lock (_resLock)
            {
                if (_device == null) return;
                EnsureResources(targetStripW);
                if (_sceneTarget == null || _layerBitmaps[0] == null) return;

                UpdatePalette();
                RenderAllLayerStrips(targetStripW);
                CompositeSubPixelScene(ds, targetArtW);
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
                for (int i = 0; i < LayerCount; i++)
                {
                    _layerBitmaps[i]?.Dispose();
                    _layerBitmaps[i] = null;
                }
                _sceneTarget?.Dispose();
                _sceneTarget = null;
                _waterGradBrush?.Dispose();
                _waterGradBrush = null;
                _device = null;
            }
        }

        public void ConfigurePipeline(PostProcessPipeline pipeline)
        {
            pipeline.FeedbackOpacity = 0f;
            pipeline.FeedbackZoom = 1f;
            pipeline.BloomEnabled = true;
            pipeline.BloomAmount = 0.44f;
            pipeline.BloomBlur = 3.8f;
            pipeline.BloomThreshold = 0.34f;
            pipeline.ChromaticAberration = 0f; // Avoids 2 extra full-screen passes for locked 60fps
            pipeline.VignetteEnabled = true;
            pipeline.VignetteAmount = 0.32f;
            pipeline.NoiseGrainEnabled = true;
            pipeline.NoiseGrainAmount = 0.03f;
            pipeline.NightTintEnabled = false;
            pipeline.WaterRippleEnabled = false;
        }

        private void EnsureResources(int stripW)
        {
            bool rebuildStrips = _layerBitmaps[0] == null || _stripW != stripW || MathF.Abs(_layerBitmaps[0].Dpi - _dpi) > 0.1f;
            if (rebuildStrips)
            {
                _stripW = stripW;
                for (int l = 0; l < LayerCount; l++)
                {
                    _layerBitmaps[l]?.Dispose();
                    _layerBitmaps[l] = null;
                    int lh = LayerY1[l] - LayerY0[l];
                    _layerBytes[l] = new byte[stripW * lh * 4];
                    _layerBitmaps[l] = CanvasBitmap.CreateFromBytes(
                        _device, _layerBytes[l], stripW, lh, DirectXPixelFormat.B8G8R8A8UIntNormalized, _dpi);
                }
            }

            float horizonScreenH = Math.Max(1f, MathF.Ceiling(_height * (Waterline / (float)ArtH)));
            bool rebuildScene = _sceneTarget == null
                || MathF.Abs((float)_sceneTarget.Size.Width - _width) > 0.5f
                || MathF.Abs((float)_sceneTarget.Size.Height - horizonScreenH) > 0.5f
                || MathF.Abs(_sceneTarget.Dpi - _dpi) > 0.1f;
            if (rebuildScene)
            {
                _sceneTarget?.Dispose();
                _sceneTarget = null;
                _sceneTarget = new CanvasRenderTarget(_device, Math.Max(1f, _width), horizonScreenH, _dpi);
            }
        }

        // ===== Palette Cycling + Audio Modulation =====

        private void UpdatePalette()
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
                float fr = c.Blend ? (s - si) : 0f;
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

            // Subtle audio luminance boost on signs, windows, hologram, bridge & neon strip
            float winBoost = 1f + _smoothBass * 0.22f + _smoothBeat * 0.14f;
            float holoBoost = 1f + _smoothMid * 0.35f + _smoothBeat * 0.28f;
            float neonBoost = 1f + _smoothTreble * 0.32f + _smoothBeat * 0.25f;

            BoostRamp(RWinW, NWinW, winBoost);
            BoostRamp(RWinC, NWinC, 1f + _smoothMid * 0.24f + _smoothBeat * 0.12f);
            BoostRamp(RHolo, NHolo, holoBoost);
            BoostRamp(RNeon, NNeon, neonBoost);
            BoostRamp(RBridgeL, NBridgeL, 1f + _smoothBass * 0.25f + _smoothBeat * 0.20f);
            BoostRamp(RWrip, 1, 1f + _smoothTreble * 0.30f);

            for (int s = 0; s < SignCount; s++)
            {
                float band = _smoothBands[Math.Min(25, 2 + s * 3)];
                float sb = 1f + band * 0.38f + _smoothBeat * 0.18f;
                BoostRamp(SignTubeBase(s), 8, sb);
                BoostRamp(SignGlowBase(s), 2, 1f + band * 0.30f);
            }

            // Convert to 0..1 floats for fast compositing
            for (int i = 0; i < PaletteUsed; i++)
            {
                _palR[i] = Math.Clamp(_curPal[i * 3] * (1f / 255f), 0f, 1.35f);
                _palG[i] = Math.Clamp(_curPal[i * 3 + 1] * (1f / 255f), 0f, 1.35f);
                _palB[i] = Math.Clamp(_curPal[i * 3 + 2] * (1f / 255f), 0f, 1.35f);
            }
        }

        private void BoostRamp(int baseIdx, int count, float mult)
        {
            for (int i = baseIdx; i < baseIdx + count; i++)
            {
                int o = i * 3;
                _curPal[o] = Math.Min(255f, _curPal[o] * mult);
                _curPal[o + 1] = Math.Min(255f, _curPal[o + 1] * mult);
                _curPal[o + 2] = Math.Min(255f, _curPal[o + 2] * mult);
            }
        }

        // ===== Fast Per-Layer Strip Renderer + 60 FPS Sub-Pixel GPU Compositor =====

        private unsafe void RenderAllLayerStrips(int w)
        {
            byte[] atlas = _atlas;
            float[] palR = _palR, palG = _palG, palB = _palB;
            float[] vuLevels = _vuLevels;
            float[] vuPeaks = _vuPeaks;

            float hazeR = palR[RSky + 16], hazeG = palG[RSky + 16], hazeB = palB[RSky + 16];
            float dock1R = palR[RDock + 1], dock1G = palG[RDock + 1], dock1B = palB[RDock + 1];
            float dock2R = palR[RDock + 2], dock2G = palG[RDock + 2], dock2B = palB[RDock + 2];
            float dock3R = palR[RDock + 3], dock3G = palG[RDock + 3], dock3B = palB[RDock + 3];
            float k0R = palR[SignGlowBase(0)], k0G = palG[SignGlowBase(0)], k0B = palB[SignGlowBase(0)];
            float winCR = palR[RWinC], winCG = palG[RWinC], winCB = palB[RWinC];

            float vuLoR = palR[RWinW], vuLoG = palG[RWinW], vuLoB = palB[RWinW];
            float vuMidR = palR[SignGlowBase(1)], vuMidG = palG[SignGlowBase(1)], vuMidB = palB[SignGlowBase(1)];
            float vuHiR = palR[SignGlowBase(0)], vuHiG = palG[SignGlowBase(0)], vuHiB = palB[SignGlowBase(0)];
            float vuDarkMR = palR[RBldM], vuDarkMG = palG[RBldM], vuDarkMB = palB[RBldM];
            float vuDarkNR = palR[RBldN], vuDarkNG = palG[RBldN], vuDarkNB = palB[RBldN];

            int lane0 = (int)_laneOff[0];
            int lane1 = (int)_laneOff[1];
            int lane2 = (int)_laneOff[2];
            int lane3 = (int)_laneOff[3];

            const int LMask = LayerW - 1;

            fixed (byte* pAtlas = atlas)
            fixed (byte* pVuHMid = _vuHeightMid)
            fixed (byte* pVuBMid = _vuBandMid)
            fixed (byte* pVuHNear = _vuHeightNear)
            fixed (byte* pVuBNear = _vuBandNear)
            {
                for (int ly = 0; ly < LayerCount; ly++)
                {
                    int off = (int)MathF.Floor(_layerOff[ly]);
                    int y0 = LayerY0[ly];
                    int y1 = LayerY1[ly];
                    float hazeBase = ly == 1 ? 0.38f : ly == 2 ? 0.16f : ly == 3 ? 0.12f : ly == 4 ? 0.06f : 0f;

                    fixed (byte* pDstBytes = _layerBytes[ly])
                    {
                        uint* pDst = (uint*)pDstBytes;
                        for (int y = y0; y < y1; y++)
                        {
                            int srcRow = (ly * ArtH + y) * LayerW;
                            int vuRow = y * LayerW;
                            uint* dstRow = pDst + (y - y0) * w;
                            float hz = hazeBase * (0.45f + 0.55f * Smooth(Math.Clamp((y - (Waterline - 100f)) / 100f, 0f, 1f)));

                            for (int x = 0; x < w; x++)
                            {
                                int ax = (x + off) & LMask;
                                int idx = pAtlas[srcRow + ax];
                                if (idx == 0)
                                {
                                    dstRow[x] = 0u;
                                    continue;
                                }

                                float r, g, b;
                                if (ly == 6 && (idx == RLaneA || idx == RLaneB))
                                {
                                    float cr, cg, cb, ca;
                                    if (idx == RLaneA)
                                        EvalCarA(x, y, lane0, dock1R, dock1G, dock1B, dock3R, dock3G, dock3B, k0R, k0G, k0B, winCR, winCG, winCB, out cr, out cg, out cb, out ca);
                                    else
                                        EvalCarB(x, y, lane1, dock1R, dock1G, dock1B, dock2R, dock2G, dock2B, k0R, k0G, k0B, out cr, out cg, out cb, out ca);

                                    if (ca <= 0.001f) { dstRow[x] = 0u; continue; }
                                    uint a8 = (uint)(Math.Clamp(ca, 0f, 1f) * 255f);
                                    // Premultiplied BGRA for semi-transparent headlight/taillight glow
                                    uint rb8 = (uint)(Math.Clamp(cr * ca, 0f, 1f) * 255f);
                                    uint gb8 = (uint)(Math.Clamp(cg * ca, 0f, 1f) * 255f);
                                    uint bb8 = (uint)(Math.Clamp(cb * ca, 0f, 1f) * 255f);
                                    dstRow[x] = (a8 << 24) | (rb8 << 16) | (gb8 << 8) | bb8;
                                    continue;
                                }
                                if (ly == 3 && idx == RLaneC)
                                {
                                    EvalBridgeCar(x, y, lane2, lane3, out float cr, out float cg, out float cb, out float ca);
                                    if (ca <= 0.001f) { dstRow[x] = 0u; continue; }
                                    uint a8 = (uint)(Math.Clamp(ca, 0f, 1f) * 255f);
                                    uint rb8 = (uint)(Math.Clamp(cr * ca, 0f, 1f) * 255f);
                                    uint gb8 = (uint)(Math.Clamp(cg * ca, 0f, 1f) * 255f);
                                    uint bb8 = (uint)(Math.Clamp(cb * ca, 0f, 1f) * 255f);
                                    dstRow[x] = (a8 << 24) | (rb8 << 16) | (gb8 << 8) | bb8;
                                    continue;
                                }

                                if (ly == 2)
                                {
                                    byte vh = pVuHMid[vuRow + ax];
                                    if (vh != 0)
                                    {
                                        EvalBuildingVu(vh, pVuBMid[ax], vuLevels, vuPeaks,
                                            vuLoR, vuLoG, vuLoB, vuMidR, vuMidG, vuMidB, vuHiR, vuHiG, vuHiB,
                                            vuDarkMR, vuDarkMG, vuDarkMB, palR[idx], palG[idx], palB[idx],
                                            out r, out g, out b);
                                    }
                                    else { r = palR[idx]; g = palG[idx]; b = palB[idx]; }
                                }
                                else if (ly == 5)
                                {
                                    byte vh = pVuHNear[vuRow + ax];
                                    if (vh != 0)
                                    {
                                        EvalBuildingVu(vh, pVuBNear[ax], vuLevels, vuPeaks,
                                            vuLoR, vuLoG, vuLoB, vuMidR, vuMidG, vuMidB, vuHiR, vuHiG, vuHiB,
                                            vuDarkNR, vuDarkNG, vuDarkNB, palR[idx], palG[idx], palB[idx],
                                            out r, out g, out b);
                                    }
                                    else { r = palR[idx]; g = palG[idx]; b = palB[idx]; }
                                }
                                else
                                {
                                    r = palR[idx]; g = palG[idx]; b = palB[idx];
                                }

                                if (hz > 0f)
                                {
                                    r += (hazeR - r) * hz;
                                    g += (hazeG - g) * hz;
                                    b += (hazeB - b) * hz;
                                }

                                uint r8 = (uint)(Math.Clamp(r, 0f, 1f) * 255f);
                                uint g8 = (uint)(Math.Clamp(g, 0f, 1f) * 255f);
                                uint b8 = (uint)(Math.Clamp(b, 0f, 1f) * 255f);
                                dstRow[x] = 0xFF000000u | (r8 << 16) | (g8 << 8) | b8;
                            }
                        }
                    }

                    _layerBitmaps[ly].SetPixelBytes(_layerBytes[ly]);
                }
            }
        }

        private void CompositeSubPixelScene(CanvasDrawingSession ds, int artW)
        {
            float scaleX = _width / artW;
            float scaleY = _height / ArtH;
            float horizonY = Waterline * scaleY;

            // 1. Compose sky + far skyline + mid towers + hovercars + bridge into _sceneTarget
            //    with exact floating-point sub-pixel X offset for each parallax layer!
            using (var sds = _sceneTarget.CreateDrawingSession())
            {
                sds.Clear(Colors.Black);
                DrawLayerSubPixel(sds, 0, scaleX, scaleY);
                DrawLayerSubPixel(sds, 1, scaleX, scaleY);
                DrawLayerSubPixel(sds, 2, scaleX, scaleY);
                DrawFlyingCarsGpu(sds, artW, scaleX, scaleY);
                DrawLayerSubPixel(sds, 3, scaleX, scaleY);
            }

            // Blit upper skyline cleanly
            ds.DrawImage(_sceneTarget, new Rect(0, 0, _width, horizonY), _sceneTarget.Bounds,
                1f, CanvasImageInterpolation.Linear);

            // 2. Smooth 60fps GPU-mirrored harbor water reflections + shimmer streaks + ripples
            DrawHarborWaterGpu(ds, horizonY, scaleX, scaleY);

            // 3. Foreground layers (boats, near framing towers, elevated avenue) with sub-pixel smoothness
            DrawLayerSubPixel(ds, 4, scaleX, scaleY);
            DrawLayerSubPixel(ds, 5, scaleX, scaleY);
            DrawLayerSubPixel(ds, 6, scaleX, scaleY);

            // 4. Native 60fps slanted neon rain overlay
            DrawSlantedRainGpu(ds);
        }

        private void DrawLayerSubPixel(CanvasDrawingSession ds, int ly, float scaleX, float scaleY)
        {
            float frac = _layerOff[ly] - MathF.Floor(_layerOff[ly]);
            float dx = -frac * scaleX;
            float dy = LayerY0[ly] * scaleY;
            float dw = _stripW * scaleX;
            float dh = (LayerY1[ly] - LayerY0[ly]) * scaleY;

            // NearestNeighbor keeps crisp pixel-art edges while floating-point dx scrolls
            // every building smoothly by sub-pixel increments on 1080p/4K at full 60fps!
            ds.DrawImage(_layerBitmaps[ly], new Rect(dx, dy, dw, dh), _layerBitmaps[ly].Bounds,
                1f, CanvasImageInterpolation.NearestNeighbor);
        }

        private void DrawFlyingCarsGpu(CanvasDrawingSession ds, int artW, float scaleX, float scaleY)
        {
            for (int j = 0; j < 3; j++)
            {
                float dir = j == 1 ? -1f : 1f;
                float sy = FlyYs[j] * scaleY;
                float off = _flyOff[j];
                int startCell = (int)MathF.Floor(off / 256f) - 1;
                int endCell = (int)MathF.Ceiling((off + artW) / 256f) + 1;

                for (int id = startCell; id <= endCell; id++)
                {
                    int idw = id & 7;
                    if (Hash11Fast(idw * 31 + j * 113 + 7) > 0.8f) continue;
                    float localX = Hash11Fast(idw * 17 + j * 53 + 3) * 200f;
                    float screenArtX = id * 256f + localX - off;
                    if (screenArtX < -28f || screenArtX > artW + 28f) continue;

                    float sx = screenArtX * scaleX;
                    float tailLen = 20f * scaleX * dir;
                    ds.DrawLine(sx - tailLen, sy, sx, sy, Color.FromArgb(70, 255, 42, 56), Math.Max(1.5f, scaleY * 0.9f));
                    ds.FillRectangle(sx, sy - scaleY * 0.5f, scaleX * 1.8f, scaleY * 1.1f, Color.FromArgb(255, 255, 42, 56));
                    ds.FillRectangle(sx + dir * scaleX * 1.5f, sy - scaleY * 0.5f, scaleX * 1.5f, scaleY * 1.1f, Color.FromArgb(255, 255, 238, 199));
                }
            }
        }

        private void DrawHarborWaterGpu(CanvasDrawingSession ds, float horizonY, float scaleX, float scaleY)
        {
            float waterH = _height - horizonY;
            if (waterH <= 1f) return;

            Color deepTop = Color.FromArgb(255,
                (byte)Math.Clamp(_palR[RWater + 2] * 255f, 0f, 255f),
                (byte)Math.Clamp(_palG[RWater + 2] * 255f, 0f, 255f),
                (byte)Math.Clamp(_palB[RWater + 2] * 255f, 0f, 255f));
            Color deepBot = Color.FromArgb(255,
                (byte)Math.Clamp(_palR[RWater] * 255f, 0f, 255f),
                (byte)Math.Clamp(_palG[RWater] * 255f, 0f, 255f),
                (byte)Math.Clamp(_palB[RWater] * 255f, 0f, 255f));

            // Base harbor water (tracks live mood palette + cached depth darkening gradient)
            ds.FillRectangle(0, horizonY, _width, waterH, deepTop);
            if (_waterGradBrush == null && _device != null)
            {
                _waterGradBrush = new CanvasLinearGradientBrush(_device,
                    Color.FromArgb(0, 0, 0, 0),
                    Color.FromArgb(145, 0, 0, 0));
            }
            if (_waterGradBrush != null)
            {
                _waterGradBrush.StartPoint = new Vector2(0, horizonY);
                _waterGradBrush.EndPoint = new Vector2(0, _height);
                ds.FillRectangle(0, horizonY, _width, waterH, _waterGradBrush);
            }

            // Vertically mirrored wavy strips of _sceneTarget at full 60fps sub-pixel fluidity
            const int strips = 24;
            float bassWob = (1f + _smoothBass * 0.85f + _smoothBeat * 0.40f) * scaleX;
            var prev = ds.Transform;
            float sceneH = (float)_sceneTarget.Size.Height;

            for (int i = 0; i < strips; i++)
            {
                float t0 = (float)i / strips;
                float t1 = (float)(i + 1) / strips;
                float y0 = horizonY + t0 * waterH;
                float y1 = horizonY + t1 * waterH;
                float sh = y1 - y0;

                float srcBot = sceneH * (1f - t0 * 0.88f);
                float srcTop = Math.Max(0f, sceneH * (1f - t1 * 0.88f));
                float srcH = srcBot - srcTop;
                if (srcH <= 0.5f) continue;

                float wob = (MathF.Sin(_time * 2.1f + i * 0.72f) * (1.2f + t0 * 4.5f)
                           + MathF.Sin(_time * 3.8f - i * 1.45f) * 0.9f) * bassWob;
                float alpha = 0.58f - 0.26f * t0;

                float midY = y0 + sh * 0.5f;
                ds.Transform = Matrix3x2.CreateScale(1f, -1f, new Vector2(0f, midY)) * prev;
                ds.DrawImage(_sceneTarget,
                    new Rect(wob - 12f, y0, _width + 24f, sh + 0.6f),
                    new Rect(0, srcTop, _width, srcH),
                    alpha, CanvasImageInterpolation.Linear);
            }
            ds.Transform = prev;

            // Shimmering water streaks + expanding rain ripples
            byte wr = (byte)Math.Clamp(_palR[RWrip] * 255f, 0f, 255f);
            byte wg = (byte)Math.Clamp(_palG[RWrip] * 255f, 0f, 255f);
            byte wb = (byte)Math.Clamp(_palB[RWrip] * 255f, 0f, 255f);

            for (int k = 0; k < 28; k++)
            {
                float fy = Hash11Fast(k * 97 + 13);
                float spd = (18f + fy * 34f) * (1f + _smoothBass * 0.6f);
                float x = ((Hash11Fast(k * 53 + 7) * (_width + 120f) - _time * spd) % (_width + 120f) + (_width + 120f)) % (_width + 120f) - 60f;
                float y = horizonY + fy * waterH * 0.94f;
                float len = (10f + Hash11Fast(k * 71 + 3) * 28f) * (0.7f + fy * 0.6f);
                float glow = 0.45f + 0.55f * MathF.Sin(_time * 2.4f + k * 1.9f);
                byte a = (byte)Math.Clamp((45f + 65f * glow) * (1f + _smoothTreble * 0.35f), 0f, 200f);
                ds.FillRectangle(x, y, len, Math.Max(1.2f, scaleY * 0.55f), Color.FromArgb(a, wr, wg, wb));
            }

            for (int k = 0; k < 14; k++)
            {
                float ph = (_time * 0.52f + Hash11Fast(k * 131 + 5)) % 1f;
                float rx = Hash11Fast(k * 47 + 29) * _width;
                float ry = horizonY + (0.08f + 0.84f * Hash11Fast(k * 83 + 17)) * waterH;
                float rad = (4f + ph * 22f) * (0.6f + 0.6f * ((ry - horizonY) / waterH));
                byte a = (byte)Math.Clamp((1f - ph) * (85f + _smoothTreble * 45f), 0f, 180f);
                ds.DrawEllipse(rx, ry, rad, rad * 0.32f, Color.FromArgb(a, wr, wg, wb), 1.1f);
            }
        }

        private void DrawSlantedRainGpu(CanvasDrawingSession ds)
        {
            byte rr = (byte)Math.Clamp(_palR[RRainC] * 255f, 0f, 255f);
            byte rg = (byte)Math.Clamp(_palG[RRainC] * 255f, 0f, 255f);
            byte rb = (byte)Math.Clamp(_palB[RRainC] * 255f, 0f, 255f);
            float alphaScale = 0.65f + _smoothTreble * 0.45f;

            const int dropCount = 72;
            for (int i = 0; i < dropCount; i++)
            {
                bool near = (i & 3) == 0;
                float speed = near ? 780f : 480f;
                float len = near ? 26f : 15f;
                float slant = near ? -8f : -4.5f;
                float seedX = Hash11Fast(i * 197 + 11);
                float seedY = Hash11Fast(i * 313 + 23);

                float y = ((seedY * (_height + 80f) + _time * speed) % (_height + 80f)) - 40f;
                float x = ((seedX * (_width + 120f) - _time * (near ? 140f : 80f)) % (_width + 120f) + (_width + 120f)) % (_width + 120f) - 60f;
                byte a = (byte)Math.Clamp((near ? 76f : 42f) * alphaScale, 0f, 165f);
                ds.DrawLine(x, y, x + slant, y + len, Color.FromArgb(a, rr, rg, rb), near ? 1.3f : 0.9f);
            }
        }

        private static void EvalBuildingVu(
            byte vh, byte band, float[] vuLevels, float[] vuPeaks,
            float loR, float loG, float loB,
            float midR, float midG, float midB,
            float hiR, float hiG, float hiB,
            float darkR, float darkG, float darkB,
            float baseR, float baseG, float baseB,
            out float r, out float g, out float b)
        {
            float hNorm = vh * (1f / 255f);
            float lvl = vuLevels[band];
            float peak = vuPeaks[band];

            // Peak-hold penthouse bar: crisp neon highlight floating at peak floor
            if (peak > 0.14f && MathF.Abs(hNorm - peak) < 0.042f)
            {
                r = Math.Min(1.25f, hiR * 1.12f + 0.18f);
                g = Math.Min(1.25f, hiG * 1.12f + 0.18f);
                b = Math.Min(1.25f, hiB * 1.12f + 0.18f);
                return;
            }

            if (hNorm <= lvl)
            {
                // Disguised VU gradient: warm window glow -> cyan/neon mid -> hot magenta/gold peak
                if (hNorm < 0.48f)
                {
                    float u = hNorm / 0.48f;
                    r = loR + (midR - loR) * (u * 0.45f);
                    g = loG + (midG - loG) * (u * 0.45f);
                    b = loB + (midB - loB) * (u * 0.45f);
                }
                else
                {
                    float u = (hNorm - 0.48f) / 0.52f;
                    r = midR + (hiR - midR) * u;
                    g = midG + (hiG - midG) * u;
                    b = midB + (hiB - midB) * u;
                }
                // Slight boost so active floors pop clearly against dark silhouettes
                r = Math.Min(1.2f, r * 1.08f);
                g = Math.Min(1.2f, g * 1.08f);
                b = Math.Min(1.2f, b * 1.08f);
                return;
            }

            // Unlit upper floor: dark glass with subtle ambient hint from pre-baked room state
            r = darkR * 0.82f + baseR * 0.18f;
            g = darkG * 0.82f + baseG * 0.18f;
            b = darkB * 0.82f + baseB * 0.18f;
        }

        private static unsafe void SampleBack(
            byte* pAtlas, byte* pVuHMid, byte* pVuBMid, float[] vuLevels, float[] vuPeaks,
            float vuLoR, float vuLoG, float vuLoB,
            float vuMidR, float vuMidG, float vuMidB,
            float vuHiR, float vuHiG, float vuHiB,
            float vuDarkMR, float vuDarkMG, float vuDarkMB,
            int x, int y,
            int off0, int off1, int off2, int off3,
            int lane2, int lane3,
            float hzFar, float hzMid, float hzBr,
            float hazeR, float hazeG, float hazeB,
            float[] palR, float[] palG, float[] palB,
            out float r, out float g, out float b)
        {
            const int LMask = LayerW - 1;
            int i3 = pAtlas[(3 * ArtH + y) * LayerW + ((x + off3) & LMask)];
            float bcR = 0f, bcG = 0f, bcB = 0f, bcA = 0f;

            if (i3 == RLaneC)
            {
                EvalBridgeCar(x, y, lane2, lane3, out bcR, out bcG, out bcB, out bcA);
                if (bcA >= 1f)
                {
                    r = bcR + (hazeR - bcR) * 0.10f;
                    g = bcG + (hazeG - bcG) * 0.10f;
                    b = bcB + (hazeB - bcB) * 0.10f;
                    return;
                }
                i3 = 0;
            }

            if (i3 != 0)
            {
                r = palR[i3] + (hazeR - palR[i3]) * hzBr;
                g = palG[i3] + (hazeG - palG[i3]) * hzBr;
                b = palB[i3] + (hazeB - palB[i3]) * hzBr;
                return;
            }

            int ax2 = (x + off2) & LMask;
            int i2 = pAtlas[(2 * ArtH + y) * LayerW + ax2];
            if (i2 != 0)
            {
                float pr, pg, pb;
                byte vh2 = pVuHMid[y * LayerW + ax2];
                if (vh2 != 0)
                {
                    EvalBuildingVu(vh2, pVuBMid[ax2], vuLevels, vuPeaks,
                        vuLoR, vuLoG, vuLoB, vuMidR, vuMidG, vuMidB, vuHiR, vuHiG, vuHiB,
                        vuDarkMR, vuDarkMG, vuDarkMB, palR[i2], palG[i2], palB[i2],
                        out pr, out pg, out pb);
                }
                else
                {
                    pr = palR[i2]; pg = palG[i2]; pb = palB[i2];
                }
                r = pr + (hazeR - pr) * hzMid + bcR * bcA;
                g = pg + (hazeG - pg) * hzMid + bcG * bcA;
                b = pb + (hazeB - pb) * hzMid + bcB * bcA;
                return;
            }

            int i1 = pAtlas[(1 * ArtH + y) * LayerW + ((x + off1) & LMask)];
            if (i1 != 0)
            {
                r = palR[i1] + (hazeR - palR[i1]) * hzFar + bcR * bcA;
                g = palG[i1] + (hazeG - palG[i1]) * hzFar + bcG * bcA;
                b = palB[i1] + (hazeB - palB[i1]) * hzFar + bcB * bcA;
                return;
            }

            int i0 = pAtlas[(0 * ArtH + y) * LayerW + ((x + off0) & LMask)];
            r = palR[i0] + bcR * bcA;
            g = palG[i0] + bcG * bcA;
            b = palB[i0] + bcB * bcA;
        }

        private static void ApplyFlyingCar(int x, int j, int flyOff, ref float r, ref float g, ref float b)
        {
            float dir = j == 1 ? -1f : 1f;
            int pf = x + flyOff;
            int id = pf >> 8;
            int u = pf & 255;
            int idw = id & 7;
            if (Hash11Fast(idw * 31 + j * 113 + 7) > 0.8f) return;
            float uu = (u - (int)(Hash11Fast(idw * 17 + j * 53 + 3) * 200f)) * dir;
            if (uu >= 0f && uu < 3f)
            {
                if (uu > 1.5f) { r = 1.0f; g = 0.93f; b = 0.78f; }
                else { r = 1.0f; g = 0.16f; b = 0.22f; }
            }
            else if (uu < 0f && uu > -22f)
            {
                float k = 0.22f * (1f + uu / 22f);
                r += 1.0f * k; g += 0.16f * k; b += 0.22f * k;
            }
        }

        private static void EvalBridgeCar(int x, int y, int lane2, int lane3, out float r, out float g, out float b, out float a)
        {
            int ry = y - 166;
            int pf = x + (ry <= 0 ? lane2 : lane3);
            int id = pf >> 4;
            int u = pf & 15;
            int idw = id & 127;
            if (Hash11Fast(idw * 23 + ry * 71 + 11) > 0.45f) { r = g = b = a = 0f; return; }
            int uu = u - (int)(Hash11Fast(idw * 51 + ry * 13 + 5) * 10f);
            float cr = ry <= 0 ? 0.90f : 1.00f;
            float cg = ry <= 0 ? 0.84f : 0.16f;
            float cb = ry <= 0 ? 0.70f : 0.22f;
            if (uu >= 0 && uu < 2) { r = cr; g = cg; b = cb; a = 1f; return; }
            int tr = ry <= 0 ? -uu : (uu - 1);
            if (tr > 0 && tr < 7) { r = cr; g = cg; b = cb; a = 0.30f * (1f - tr / 7f); return; }
            r = g = b = a = 0f;
        }

        private static void EvalCarA(
            int x, int y, int lane0,
            float d1R, float d1G, float d1B, float d3R, float d3G, float d3B,
            float k0R, float k0G, float k0B, float wcR, float wcG, float wcB,
            out float r, out float g, out float b, out float a)
        {
            int ry = y - 245;
            int pf = x + lane0;
            int id = pf >> 5;
            int u = pf & 31;
            int idw = id & 63;
            if (Hash11Fast(idw * 137 + 31) > 0.62f) { r = g = b = a = 0f; return; }
            int uu = u - (int)(Hash11Fast(idw * 211 + 7) * 14f);
            if (uu < 0 || uu > 11)
            {
                if (ry == 3 && uu < 0 && uu > -10) { r = 1.0f; g = 0.16f; b = 0.22f; a = 0.28f * (1f + uu / 10f); return; }
                if (ry >= 3 && uu > 11 && uu < 20) { r = 1.0f; g = 0.93f; b = 0.78f; a = 0.18f * (1f - (uu - 11f) / 9f); return; }
                r = g = b = a = 0f; return;
            }
            float h = Hash11Fast(idw * 431 + 2);
            float mult = 0.7f + 0.8f * h;
            float br = d1R * mult + 0.02f, bg = d1G * mult + 0.02f, bb = d1B * mult + 0.02f;
            if (h > 0.86f) { br += (0.75f - br) * 0.6f; bg += (0.55f - bg) * 0.6f; bb += (0.10f - bb) * 0.6f; }
            float lr = d3R + (k0R - d3R) * 0.25f, lg = d3G + (k0G - d3G) * 0.25f, lb = d3B + (k0B - d3B) * 0.25f;
            if (ry < 2)
            {
                if (uu < 3 || uu > 8) { r = g = b = a = 0f; return; }
                if (ry < 1) { r = lr; g = lg; b = lb; a = 1f; return; }
                r = (br + wcR) * 0.5f; g = (bg + wcG) * 0.5f; b = (bb + wcB) * 0.5f; a = 1f; return;
            }
            if (ry == 3 && uu >= 11) { r = 1.0f; g = 0.93f; b = 0.78f; a = 1f; return; }
            if (ry == 3 && uu <= 0) { r = 1.0f; g = 0.16f; b = 0.22f; a = 1f; return; }
            if (ry == 2) { r = lr * 0.8f; g = lg * 0.8f; b = lb * 0.8f; a = 1f; return; }
            r = br; g = bg; b = bb; a = 1f;
        }

        private static void EvalCarB(
            int x, int y, int lane1,
            float d1R, float d1G, float d1B, float d2R, float d2G, float d2B,
            float k0R, float k0G, float k0B,
            out float r, out float g, out float b, out float a)
        {
            int ry = y - 241;
            int pf = x + lane1;
            int id = pf >> 5;
            int u = pf & 31;
            int idw = id & 63;
            if (Hash11Fast(idw * 271 + 93) > 0.55f) { r = g = b = a = 0f; return; }
            int uu = u - (int)(Hash11Fast(idw * 331 + 19) * 18f);
            if (uu < 0 || uu > 8)
            {
                if (ry == 2 && uu > 8 && uu < 17) { r = 1.0f; g = 0.16f; b = 0.22f; a = 0.25f * (1f - (uu - 8f) / 9f); return; }
                if (ry >= 2 && uu < 0 && uu > -8) { r = 1.0f; g = 0.93f; b = 0.78f; a = 0.15f * (1f + uu / 8f); return; }
                r = g = b = a = 0f; return;
            }
            float h = Hash11Fast(idw * 613 + 4);
            float mult = 0.6f + 0.6f * h;
            float br = d1R * mult, bg = d1G * mult, bb = d1B * mult;
            float lr = d2R + (k0R - d2R) * 0.20f, lg = d2G + (k0G - d2G) * 0.20f, lb = d2B + (k0B - d2B) * 0.20f;
            if (ry < 1)
            {
                if (uu < 2 || uu > 5) { r = g = b = a = 0f; return; }
                r = lr; g = lg; b = lb; a = 1f; return;
            }
            if (ry == 2 && uu <= 0) { r = 0.90f; g = 0.84f; b = 0.70f; a = 1f; return; }
            if (ry == 2 && uu >= 8) { r = 0.90f; g = 0.14f; b = 0.20f; a = 1f; return; }
            if (ry == 1) { r = lr * 0.8f; g = lg * 0.8f; b = lb * 0.8f; a = 1f; return; }
            r = br; g = bg; b = bb; a = 1f;
        }

        private static float EvalRainDrop(int col, int y, float dens, float period, float len, float shift, int seed)
        {
            if (Hash11Fast(col * 73 + seed * 197) > dens) return 0f;
            float ph = (y - shift) / period + Hash11Fast(col * 137 + seed * 313);
            ph -= MathF.Floor(ph);
            float f = ph * (period / len);
            return f < 1f ? 1f - 0.6f * f : 0f;
        }

        // ===== One-Time Indexed 7-Layer Atlas Generator =====

        private void BuildAtlas()
        {
            Array.Clear(_atlas, 0, _atlas.Length);
            Array.Clear(_vuHeightMid, 0, _vuHeightMid.Length);
            Array.Clear(_vuBandMid, 0, _vuBandMid.Length);
            Array.Clear(_vuHeightNear, 0, _vuHeightNear.Length);
            Array.Clear(_vuBandNear, 0, _vuBandNear.Length);
            var rng = new Mulberry32(90210u);

            // Layer 0: sky + low rain clouds lit from below
            int ly = 0;
            for (int y = 0; y < ArtH; y++)
            {
                float sv = MathF.Pow(Math.Clamp(Math.Min(y, Waterline - 1) / (float)Waterline, 0f, 1f), 1.3f);
                for (int x = 0; x < LayerW; x++)
                    Put(ly, x, y, Dq(RSky, NSky, sv, x, y));
            }
            for (int y = 0; y < 82; y++)
            {
                float thr = 0.44f + y / 160f;
                for (int x = 0; x < LayerW; x++)
                {
                    float c = FbmP(x / 128f, y * 0.05f, 5, 5, 16);
                    if (c < thr) continue;
                    float th = Math.Clamp((c - thr) / 0.15f, 0f, 1f);
                    float below = FbmP(x / 128f, (y + 2) * 0.05f, 5, 5, 16);
                    float cv = 0.2f + 0.65f * (1f - th) * (0.35f + y / 82f) + (below < c ? 0.15f : 0f);
                    Put(ly, x, y, Dq(RCloud, NCloud, cv, x, y));
                }
            }

            // Layer 1: far hazy skyline + needle spires
            ly = 1;
            for (int x = 0; x < LayerW - 8;)
            {
                int tw = 7 + (int)MathF.Round(rng.Next() * 16f);
                DrawTower(ly, x, tw, 112 + (int)MathF.Round(rng.Next() * 50f), Waterline, RBldF, NBldF, 1000 + x, 0.3f, true, false);
                x += tw - 1 + (int)MathF.Round(rng.Next() * 3f);
            }
            for (int s = 0; s < 7; s++)
            {
                int sx = (int)MathF.Round(rng.Next() * LayerW);
                int sw = 3 + (int)MathF.Round(rng.Next() * 3f);
                DrawTower(ly, sx, sw, 78 + (int)MathF.Round(rng.Next() * 30f), Waterline, RBldF, NBldF, 1500 + s, 0.2f, true, false);
            }

            // Layer 2: mid towers, signs, cell towers, skybridges, hologram megatower
            ly = 2;
            const int mega = 1024;
            var mids = new List<(int x, int w, int top)>();
            for (int x = 0; x < LayerW - 24;)
            {
                int tw = 16 + (int)MathF.Round(rng.Next() * 26f);
                int top = 56 + (int)MathF.Round(rng.Next() * 86f);
                if (MathF.Abs(x + tw * 0.5f - mega) > 34f)
                {
                    DrawTower(ly, x, tw, top, Waterline, RBldM, NBldM, 2000 + x, 0.4f, false, false);
                    mids.Add((x, tw, top));
                }
                x += tw + 2 + (int)MathF.Round(rng.Next() * 14f);
            }

            int si = 0;
            for (int i = 0; i < mids.Count; i++)
            {
                var t = mids[i];
                float r = rng.Next();
                if (r < 0.2f)
                {
                    DrawCellTower(ly, t.x + t.w / 2, t.top, 16 + (int)MathF.Round(rng.Next() * 8f), RBldM, NBldM, i);
                }
                else if (r < 0.42f)
                {
                    if (rng.Next() < 0.5f)
                        DrawSign(ly, si % SignCount, t.x - 3, t.top + 10, 7, 24 + (int)MathF.Round(rng.Next() * 30f), true, 300 + i);
                    else
                        DrawSign(ly, si % SignCount, t.x + 3, t.top + 7, t.w - 6, 7, false, 300 + i);
                    si++;
                }

                if (i + 1 < mids.Count)
                {
                    var n = mids[i + 1];
                    if (n.x - (t.x + t.w) <= 14 && rng.Next() < 0.45f)
                    {
                        int sy = Math.Max(t.top, n.top) + 8 + (int)MathF.Round(rng.Next() * 24f);
                        if (sy < Waterline - 24)
                            DrawSkybridge(ly, t.x + t.w, n.x - 1, sy, RBldM, NBldM, RWinC, NWinC);
                    }
                }
            }

            // Hologram megatower — clear VU mask inside the hologram billboard so the sign stays crisp
            DrawTower(ly, mega - 17, 34, 34, Waterline, RBldM, NBldM, 2999, 0.45f, false, false);
            foreach (int sx in new[] { mega - 22, mega + 21 })
                for (int y = 40; y < 74; y++) Put(ly, sx, y, Dq(RBldM, NBldM, 0.5f, sx, y));
            for (int y = 42; y < 72; y++)
            {
                for (int x = mega - 26; x <= mega + 25; x++)
                {
                    _vuHeightMid[y * LayerW + (x & (LayerW - 1))] = 0;
                    if (y == 42 || y == 71 || x == mega - 26 || x == mega + 25)
                    {
                        Put(ly, x, y, (byte)SignGlowBase(1));
                        continue;
                    }
                    if (HashI(x, y, 501) < 0.08f) continue;
                    Put(ly, x, y, At(RHolo, NHolo, y + (x & 1)));
                }
            }
            for (int y = 45; y < 69; y++)
            {
                for (int x = mega - 23; x < mega + 2; x++)
                {
                    float d = MathF.Sqrt((x - (mega - 11)) * (x - (mega - 11)) + (y - 57) * (y - 57));
                    if (MathF.Abs(d - 9f) < 1.1f || (d < 4f && HashI(x, y, 9) < 0.7f))
                        Put(ly, x, y, (byte)SignGlowBase(0));
                }
            }
            for (int gy = 46; gy + 5 <= 68; gy += 7)
                for (int gx = mega + 4; gx + 3 <= mega + 23; gx += 4)
                    DrawGlyph(ly, gx, gy, (byte)(RBldN + 1), 600 + gy);
            DrawSign(ly, 2, mega - 15, 98, 30, 7, false, 77);

            // Layer 3: suspension bridge across the harbor
            ly = 3;
            int[] pyl = { 330, 900, 1470 };
            const int pt = 80, deck = 168, al = 110, ar = 1690;
            for (int x = al; x <= ar; x++)
            {
                Put(ly, x, deck - 2, RLaneC);
                Put(ly, x, deck - 1, RLaneC);
                int cy = (int)MathF.Round(BridgeCableY(x, al, ar, pt, deck, pyl));
                if (x % 4 == 0)
                    for (int yy = cy + 1; yy < deck - 2; yy++)
                        if (HashI(x, yy, 41) < 0.8f) Put(ly, x, yy, Dq(RSteel, NSteel, 0.3f, x, yy));
                Put(ly, x, cy, x % 6 == 0 ? At(RBridgeL, NBridgeL, x / 6) : Dq(RSteel, NSteel, 0.7f, x, cy));
            }
            foreach (int px in pyl)
            {
                for (int y = pt - 2; y < Waterline; y++)
                    for (int x = px - 4; x <= px + 4; x++)
                        Put(ly, x, y, Dq(RSteel, NSteel, x == px - 4 ? 0.7f : x == px + 4 ? 0.12f : 0.38f + (x == px ? 0.08f : 0f), x, y));
                for (int x = px - 5; x <= px + 5; x++)
                {
                    Put(ly, x, pt - 3, Dq(RSteel, NSteel, 0.75f, x, pt - 3));
                    Put(ly, x, 124, Dq(RSteel, NSteel, 0.55f, x, 124));
                    Put(ly, x, 125, Dq(RSteel, NSteel, 0.55f, x, 125));
                    Put(ly, x, deck + 9, Dq(RSteel, NSteel, 0.55f, x, deck + 9));
                }
                for (int y = Waterline - 6; y < Waterline; y++)
                    for (int x = px - 7; x <= px + 7; x++)
                        Put(ly, x, y, Dq(RSteel, NSteel, 0.2f, x, y));
                for (int i = 1; i < 6; i++) Put(ly, px, pt - 3 - i, Dq(RSteel, NSteel, 0.5f, px, pt - 3 - i));
                Put(ly, px, pt - 9, At(RBlink, NBlink, px));
            }
            for (int x = al - 6; x <= ar + 6; x++)
            {
                Put(ly, x, deck, Dq(RSteel, NSteel, 0.8f, x, deck));
                Put(ly, x, deck + 1, x % 10 == 0 ? (byte)(RLamp + 2) : Dq(RSteel, NSteel, 0.4f, x, deck + 1));
                Put(ly, x, deck + 2, Dq(RSteel, NSteel, 0.32f, x, deck + 2));
                Put(ly, x, deck + 3, Dq(RSteel, NSteel, 0.14f, x, deck + 3));
                for (int y = deck + 4; y < deck + 7; y++)
                {
                    int k = y - deck - 4;
                    if (ModI(x + k, 6) == 0 || ModI(x - k, 6) == 0 || y == deck + 6)
                        Put(ly, x, y, Dq(RSteel, NSteel, 0.3f, x, y));
                }
            }
            foreach (int ax in new[] { al - 20, ar - 4 })
                for (int y = deck - 5; y < Waterline; y++)
                    for (int x = ax; x < ax + 24; x++)
                        Put(ly, x, y, Dq(RSteel, NSteel, y == deck - 5 ? 0.6f : x == ax ? 0.45f : 0.18f, x, y));

            // Layer 4: harbor boats + buoys
            ly = 4;
            DrawBoat(ly, 520, 204, 70, 6, 2, true, 3);
            DrawBoat(ly, 1180, 218, 30, 5, 1, true, 5);
            DrawBoat(ly, 1650, 200, 46, 5, 1, false, 7);
            DrawBoat(ly, 180, 226, 22, 4, 1, true, 1);
            int[] buoyX = { 900, 1420, 1950 };
            int[] buoyY = { 212, 224, 208 };
            for (int i = 0; i < buoyX.Length; i++)
            {
                for (int y = buoyY[i]; y < buoyY[i] + 6; y++) Put(ly, buoyX[i], y, Dq(RDock, NDock, 0.4f, buoyX[i], y));
                Put(ly, buoyX[i], buoyY[i] - 1, At(RBlink, NBlink, buoyX[i]));
            }

            // Layer 5: near towers framing the view
            ly = 5;
            for (int x = 60; x < LayerW - 220;)
            {
                int tw = 36 + (int)MathF.Round(rng.Next() * 30f);
                int top = 12 + (int)MathF.Round(rng.Next() * 92f);
                DrawTower(ly, x, tw, top, ArtH, RBldN, NBldN, 3000 + x, 0.3f, false, true);
                DrawSign(ly, si++ % SignCount, x - 5, top + 16 + (int)MathF.Round(rng.Next() * 20f), 9, 46 + (int)MathF.Round(rng.Next() * 40f), true, 400 + x);
                if (rng.Next() < 0.5f)
                    DrawSign(ly, si++ % SignCount, x + 4, 196 + (int)MathF.Round(rng.Next() * 16f), tw - 8, 9, false, 450 + x);
                int end = x + tw;
                if (rng.Next() < 0.6f)
                {
                    int g = 10 + (int)MathF.Round(rng.Next() * 12f);
                    int w2 = 26 + (int)MathF.Round(rng.Next() * 26f);
                    int top2 = 34 + (int)MathF.Round(rng.Next() * 84f);
                    DrawTower(ly, x + tw + g, w2, top2, ArtH, RBldN, NBldN, 3500 + x, 0.3f, false, true);
                    DrawSkybridge(ly, x + tw, x + tw + g - 1, Math.Max(top, top2) + 12 + (int)MathF.Round(rng.Next() * 26f), RBldN, NBldN, RWinC, NWinC);
                    if (rng.Next() < 0.6f) DrawCellTower(ly, x + tw + g + w2 / 2, top2, 20, RBldN, NBldN, x);
                    end = x + tw + g + w2;
                }
                else if (rng.Next() < 0.5f)
                {
                    DrawCellTower(ly, x + tw / 2, top, 22, RBldN, NBldN, x);
                }
                x = end + 230 + (int)MathF.Round(rng.Next() * 240f);
            }

            // Layer 6: elevated waterfront avenue
            ly = 6;
            for (int x = 0; x < LayerW; x++)
            {
                for (int y = 241; y < 245; y++) Put(ly, x, y, RLaneB);
                for (int y = 245; y < 250; y++) Put(ly, x, y, RLaneA);
                Put(ly, x, 250, Dq(RDock, NDock, 0.85f, x, 250));
                Put(ly, x, 251, At(RNeon, NNeon, x >> 1));
                for (int y = 252; y < 255; y++)
                    Put(ly, x, y, Dq(RDock, NDock, x % 32 == 0 ? 0.15f : 0.42f - (y - 252) * 0.06f, x, y));
                for (int y = 255; y < 262; y++)
                    Put(ly, x, y, Dq(RDock, NDock, y == 255 ? 0.18f : y == 261 ? 0.10f : 0.26f + 0.08f * HashI(x >> 2, y, 7), x, y));
                if (x % 16 == 8) Put(ly, x, 259, (byte)(RLamp + 1));
            }
            for (int cx = 40; cx < LayerW; cx += 128)
            {
                for (int y = 262; y < 265; y++)
                    for (int x = cx - 7; x < cx + 7; x++) Put(ly, x, y, Dq(RDock, NDock, y == 262 ? 0.40f : 0.22f, x, y));
                for (int y = 265; y < ArtH; y++)
                    for (int x = cx - 5; x < cx + 5; x++) Put(ly, x, y, Dq(RDock, NDock, x == cx - 5 ? 0.42f : x >= cx + 3 ? 0.08f : 0.22f, x, y));
            }
            for (int lx = 20; lx < LayerW; lx += 64)
            {
                for (int y = 222; y < 250; y++) Put(ly, lx, y, Dq(RDock, NDock, 0.50f, lx, y));
                for (int x = lx; x <= lx + 5; x++) Put(ly, x, 222, Dq(RDock, NDock, 0.55f, x, 222));
                for (int y = 217; y < 229; y++)
                {
                    for (int x = lx - 1; x <= lx + 12; x++)
                    {
                        float dx = x - lx - 5.5f, dy = (y - 223.5f) * 1.3f;
                        float d = MathF.Sqrt(dx * dx + dy * dy);
                        if (d > 1.5f && d < 6f && Get(ly, x, y) == 0 && HashI(x, y, 96) < 0.45f * (1f - d / 6f))
                            Put(ly, x, y, (byte)(RLamp + (d < 3f ? 1 : 0)));
                    }
                }
                Put(ly, lx + 4, 223, (byte)(RLamp + 1));
                Put(ly, lx + 5, 223, (byte)(RLamp + 2));
                Put(ly, lx + 6, 223, (byte)(RLamp + 2));
            }
            foreach (int gx in new[] { 300, 1100, 1750 })
            {
                foreach (int px in new[] { gx, gx + 64 })
                    for (int y = 212; y < 250; y++)
                        for (int x = px; x < px + 2; x++) Put(ly, x, y, Dq(RDock, NDock, x == px ? 0.75f : 0.45f, x, y));
                for (int x = gx; x < gx + 66; x++)
                    for (int y = 212; y < 215; y++) Put(ly, x, y, Dq(RDock, NDock, y == 212 ? 0.60f : 0.30f, x, y));
                for (int y = 215; y < 227; y++)
                    for (int x = gx + 6; x < gx + 60; x++)
                        Put(ly, x, y, (y == 215 || y == 226 || x == gx + 6 || x == gx + 59) ? (byte)(RLamp + 1) : (byte)(SignGlowBase(3) + 1));
                for (int gxx = gx + 9; gxx + 3 <= gx + 57; gxx += 4)
                    DrawGlyph(ly, gxx, 218, (byte)(RLamp + 2), gx);
            }
        }

        private void DrawTower(int ly, int x0, int w, int top, int baseY, int rampBase, int rampN, int seed, float dens, bool far, bool big)
        {
            var r = new Mulberry32((uint)seed);
            bool warm = r.Next() < 0.55f;
            int style = (int)(r.Next() * 3f);
            int set = r.Next() < 0.45f ? Math.Max(1, (int)MathF.Round(w * 0.18f)) : 0;
            int setH = 5 + (int)MathF.Round(r.Next() * 10f);

            // Assign a musical FFT band across the skyline so neighboring towers form a disguised VU spectrum
            byte[] vuH = ly == 2 ? _vuHeightMid : (ly == 5 ? _vuHeightNear : null);
            byte[] vuB = ly == 2 ? _vuBandMid : (ly == 5 ? _vuBandNear : null);
            byte band = (byte)(ModI((x0 / 28) * 2 + (ly == 5 ? 1 : 0), 22));
            if (vuB != null)
            {
                for (int x = x0; x < x0 + w; x++)
                    vuB[x & (LayerW - 1)] = band;
            }
            float towerH = Math.Max(1f, baseY - top);

            for (int y = top; y < baseY; y++)
            {
                byte floorByte = (byte)Math.Clamp((int)MathF.Round(((baseY - y) / towerH) * 250f) + 4, 1, 255);
                for (int x = x0; x < x0 + w; x++)
                {
                    bool inSet = set > 0 && y < top + setH;
                    if (inSet && (x < x0 + set || x >= x0 + w - set)) continue;
                    int lx = x - x0, ly0 = y - top;
                    float v = 0.30f + (lx % 7 == 3 ? 0.06f : 0f);
                    if (lx == 0 || (inSet && lx == set)) v = 0.62f;
                    else if (lx >= w - 2) v = 0.10f;
                    if (ly0 == 0 || (set > 0 && ly0 == setH)) v = 0.55f;

                    int wx = big ? (lx >> 1) : lx;
                    int wy = big ? (ly0 >> 1) : ly0;
                    bool winX = style == 0 ? (wx % 2 == 1) : style == 1 ? (wx % 3 != 0) : (wx % 4 == 1 || wx % 4 == 2);
                    bool winY = style == 1 ? (wy % 4 == 2) : (wy % 3 == 1);
                    if (lx > 1 && lx < w - 2 && ly0 > 3 && winX && winY)
                    {
                        int hx = big ? ((x0 + wx) >> (style == 1 ? 2 : 0)) : (style == 1 ? (x >> 2) : x);
                        int hy = big ? wy : y;
                        bool on = HashI(hx, hy, seed) < dens;
                        if (far)
                            Put(ly, x, y, on ? Dq(rampBase, rampN, 0.85f + 0.3f * HashI(x, y, seed), x, y) : Dq(rampBase, rampN, 0.12f, x, y));
                        else
                        {
                            Put(ly, x, y, on ? At(warm ? RWinW : RWinC, NWinW, (int)(HashI(big ? x0 + wx : x, big ? wy : y, seed + 1) * 8f)) : Dq(rampBase, rampN, 0.12f, x, y));
                            // Register window pixel in disguised VU height map (leave ~15% gaps so facade still looks architectural)
                            if (vuH != null && y >= 0 && y < ArtH && HashI(hx, hy, seed + 91) < 0.86f)
                                vuH[y * LayerW + (x & (LayerW - 1))] = floorByte;
                        }
                        continue;
                    }
                    Put(ly, x, y, Dq(rampBase, rampN, v, x, y));
                }
            }

            if (!far && r.Next() < 0.45f)
            {
                int ax = x0 + (int)MathF.Round(w * (0.3f + r.Next() * 0.4f));
                int ah = 4 + (int)MathF.Round(r.Next() * 10f);
                for (int i = 0; i < ah; i++) Put(ly, ax, top - 1 - i, Dq(rampBase, rampN, 0.45f, ax, top - 1 - i));
                Put(ly, ax, top - ah - 1, At(RBlink, NBlink, (int)(r.Next() * 8f)));
            }
        }

        private void DrawCellTower(int ly, int cx, int baseY, int h, int rampBase, int rampN, int seed)
        {
            for (int i = 0; i < h; i++)
            {
                int y = baseY - 1 - i;
                int half = Math.Max(1, (int)MathF.Round(3.5f * (1f - i / (float)h)));
                Put(ly, cx - half, y, Dq(rampBase, rampN, 0.55f, cx - half, y));
                Put(ly, cx + half, y, Dq(rampBase, rampN, 0.40f, cx + half, y));
                if (i % 4 == 0)
                {
                    for (int x = cx - half; x <= cx + half; x++) Put(ly, x, y, Dq(rampBase, rampN, 0.45f, x, y));
                }
                else
                {
                    float t = (i % 4) * 0.25f;
                    Put(ly, (int)MathF.Round(cx - half + t * 2 * half), y, Dq(rampBase, rampN, 0.40f, cx, y));
                    Put(ly, (int)MathF.Round(cx + half - t * 2 * half), y, Dq(rampBase, rampN, 0.35f, cx, y));
                }
            }
            foreach (int yy in new[] { baseY - h + 2, baseY - h + 7 })
                foreach (int d in new[] { -2, 2 })
                    for (int j = 0; j < 3; j++) Put(ly, cx + d, yy + j, Dq(rampBase, rampN, 0.65f, cx + d, yy + j));
            for (int i = 0; i < 5; i++) Put(ly, cx, baseY - h - i, Dq(rampBase, rampN, 0.50f, cx, baseY - h - i));
            Put(ly, cx, baseY - h - 5, At(RBlink, NBlink, seed));
            Put(ly, cx + 3, baseY - h / 2, At(RBlink, NBlink, seed + 4));
        }

        private void DrawSkybridge(int ly, int x0, int x1, int y, int rampBase, int rampN, int winBase, int winN)
        {
            for (int x = x0; x <= x1; x++)
            {
                Put(ly, x, y, Dq(rampBase, rampN, 0.62f, x, y));
                Put(ly, x, y + 4, Dq(rampBase, rampN, 0.45f, x, y + 4));
                Put(ly, x, y + 5, Dq(rampBase, rampN, 0.12f, x, y + 5));
                for (int yy = y + 1; yy < y + 4; yy++)
                    Put(ly, x, yy, (yy < y + 3 && x % 4 != 0) ? At(winBase, winN, (int)(x * 0.7f + yy)) : Dq(rampBase, rampN, 0.25f, x, yy));
            }
        }

        private void DrawGlyph(int ly, int gx, int gy, byte idxOn, int seed)
        {
            int bits = 0;
            for (int t = 0; t < 4 && CountBits(bits) < 6; t++)
                bits = (int)(HashI(gx, gy, seed + t) * 32768f);
            for (int j = 0; j < 15; j++)
                if ((bits & (1 << j)) != 0) Put(ly, gx + (j % 3), gy + (j / 3), idxOn);
        }

        private void DrawSign(int ly, int signIdx, int x0, int y0, int w, int h, bool vertical, int seed)
        {
            bool marquee = (signIdx % 2) == 0;
            int tubeBase = SignTubeBase(signIdx);
            int glowBase = SignGlowBase(signIdx);
            byte[] vuH = ly == 2 ? _vuHeightMid : (ly == 5 ? _vuHeightNear : null);

            for (int y = y0 - 5; y < y0 + h + 5; y++)
            {
                for (int x = x0 - 5; x < x0 + w + 5; x++)
                {
                    int dx = Math.Max(x0 - x, Math.Max(0, x - (x0 + w - 1)));
                    int dy = Math.Max(y0 - y, Math.Max(0, y - (y0 + h - 1)));
                    float d = MathF.Sqrt(dx * dx + dy * dy);
                    if (d > 0f && d < 5f && HashI(x, y, seed) < 0.5f * (1f - d / 5f))
                        Put(ly, x, y, (byte)(glowBase + 1));
                }
            }
            for (int y = y0; y < y0 + h; y++)
            {
                for (int x = x0; x < x0 + w; x++)
                {
                    if (vuH != null && y >= 0 && y < ArtH)
                        vuH[y * LayerW + (x & (LayerW - 1))] = 0;
                    int lx = x - x0, ly0 = y - y0;
                    if (lx == 0 || ly0 == 0 || lx == w - 1 || ly0 == h - 1)
                    {
                        int p = ly0 == 0 ? lx
                            : lx == w - 1 ? (w - 1) + ly0
                            : ly0 == h - 1 ? (w - 1) + (h - 1) + (w - 1 - lx)
                            : 2 * (w - 1) + (h - 1) + (h - 1 - ly0);
                        Put(ly, x, y, At(tubeBase, 8, marquee ? p : 0));
                    }
                    else
                    {
                        Put(ly, x, y, RBldN);
                    }
                }
            }

            byte on = (byte)(marquee ? glowBase : tubeBase);
            if (h < 9 && !vertical)
            {
                for (int x = x0 + 2; x < x0 + w - 2; x++)
                    if (HashI(x >> 1, 0, seed) < 0.7f)
                        for (int y = y0 + 2; y < y0 + h - 2; y++) Put(ly, x, y, on);
                return;
            }
            if (vertical)
                for (int gy = y0 + 2; gy + 5 <= y0 + h - 2; gy += 6) DrawGlyph(ly, x0 + (w - 3) / 2, gy, on, seed);
            else
                for (int gx = x0 + 2; gx + 3 <= x0 + w - 2; gx += 4) DrawGlyph(ly, gx, y0 + (h - 5) / 2, on, seed);
        }

        private void DrawBoat(int ly, int bx, int by, int len, int h, int decks, bool mast, int seed)
        {
            for (int y = by; y < by + h; y++)
                for (int x = bx + (y - by); x < bx + len - (y - by) * 2; x++)
                    Put(ly, x, y, Dq(RDock, NDock, y == by ? 0.80f : 0.32f - (y - by) * 0.04f, x, y));

            for (int c = 0; c < decks; c++)
            {
                int cw = (int)MathF.Round(len * (0.55f - c * 0.17f));
                int cx = bx + (int)MathF.Round(len * 0.18f) + c * 5;
                int cy = by - 6 * (c + 1);
                for (int y = cy; y < cy + 6; y++)
                    for (int x = cx; x < cx + cw; x++)
                        Put(ly, x, y, (y == cy + 3 && x > cx + 1 && x < cx + cw - 2 && x % 3 != 0)
                            ? At((c & 1) != 0 ? RWinC : RWinW, NWinW, x)
                            : Dq(RDock, NDock, y == cy ? 0.70f : 0.38f, x, y));
            }
            if (mast)
            {
                int mx = bx + (int)MathF.Round(len * 0.45f);
                int top = by - 6 * decks - 14;
                for (int y = top; y < by - 6 * decks; y++) Put(ly, mx, y, Dq(RDock, NDock, 0.45f, mx, y));
                Put(ly, mx, top - 1, At(RBlink, NBlink, seed));
            }
            for (int y = by + h; y < by + h + 12; y++)
            {
                float k = (y - by - h) / 12f;
                for (int x = bx; x < bx + len; x++)
                {
                    if (k < 0.25f && HashI(x, y, seed) < 0.55f) Put(ly, x, y, Dq(RWater, NWater, 0.05f, x, y));
                    else if (HashI(x, y, seed + 1) < 0.14f * (1f - k) && VNoiseP(x * 0.5f, y * 0.9f, seed, 1024) > 0.55f)
                        Put(ly, x, y, At(RWinW, NWinW, x + y));
                }
            }
        }

        private static float BridgeCableY(int x, int al, int ar, int pt, int deck, int[] pyl)
        {
            if (x < pyl[0]) return Span(x, al, deck - 4f, pyl[0], pt, 14f);
            if (x < pyl[1]) return Span(x, pyl[0], pt, pyl[1], pt, deck - 8f - pt);
            if (x < pyl[2]) return Span(x, pyl[1], pt, pyl[2], pt, deck - 8f - pt);
            return Span(x, pyl[2], pt, ar, deck - 4f, 14f);
        }

        private static float Span(float x, float x0, float y0, float x1, float y1, float sag)
        {
            float u = (x - x0) / (x1 - x0);
            return y0 + (y1 - y0) * u + sag * 4f * u * (1f - u);
        }

        private void Put(int ly, int x, int y, byte idx)
        {
            if (y < 0 || y >= ArtH) return;
            _atlas[(ly * ArtH + y) * LayerW + (x & (LayerW - 1))] = idx;
        }

        private byte Get(int ly, int x, int y)
        {
            y = Math.Clamp(y, 0, ArtH - 1);
            return _atlas[(ly * ArtH + y) * LayerW + (x & (LayerW - 1))];
        }

        // ===== Mood Palettes (Magenta Haze, Teal Haze, Violet Deep Night) =====

        private static float[][] BuildMoodPalettes()
        {
            return new[]
            {
                BuildMood(
                    sky: new[] { C(10,6,24), C(30,12,48), C(80,24,84), C(170,50,120), C(240,110,150) },
                    cloud: new[] { C(20,10,34), C(52,22,64), C(120,44,104), C(200,86,146) },
                    bldF: new[] { C(56,26,80), C(80,40,104), C(112,60,132), C(210,150,190) },
                    bldM: new[] { C(16,10,30), C(30,18,50), C(52,30,74), C(100,56,120) },
                    bldN: new[] { C(5,4,12), C(14,10,26), C(28,18,44), C(66,38,86) },
                    winOff: C(26,16,40), winW: C(255,200,120), winC: C(120,230,255),
                    signOff: C(30,14,40),
                    signs: new[] { C(255,60,200), C(60,240,255), C(255,170,50), C(80,255,140), C(190,110,255) },
                    water: new[] { C(4,3,12), C(12,8,26), C(30,16,50), C(80,30,90), C(150,60,130) },
                    wrip: C(230,110,180), rain: C(220,170,230),
                    dock: new[] { C(8,6,16), C(26,18,40), C(56,36,70), C(110,70,110), C(190,120,160) },
                    lamp: new[] { C(70,40,50), C(200,130,90), C(255,220,150) }
                ),
                BuildMood(
                    sky: new[] { C(4,10,22), C(10,26,44), C(18,56,80), C(40,120,130), C(120,210,200) },
                    cloud: new[] { C(8,18,30), C(20,46,64), C(40,96,110), C(90,170,170) },
                    bldF: new[] { C(24,60,80), C(36,82,100), C(54,110,124), C(160,220,210) },
                    bldM: new[] { C(6,14,24), C(12,28,42), C(22,48,64), C(50,96,110) },
                    bldN: new[] { C(3,6,10), C(8,16,24), C(16,30,40), C(36,66,80) },
                    winOff: C(12,26,36), winW: C(255,206,130), winC: C(130,255,240),
                    signOff: C(14,26,34),
                    signs: new[] { C(255,70,190), C(70,250,255), C(255,180,60), C(90,255,150), C(170,130,255) },
                    water: new[] { C(2,6,10), C(6,14,22), C(12,34,46), C(30,80,96), C(70,150,160) },
                    wrip: C(110,230,220), rain: C(170,230,230),
                    dock: new[] { C(4,8,12), C(14,28,36), C(32,58,68), C(66,106,114), C(130,180,180) },
                    lamp: new[] { C(40,50,50), C(190,150,100), C(255,226,160) }
                ),
                BuildMood(
                    sky: new[] { C(4,4,14), C(12,10,32), C(30,22,64), C(70,40,110), C(140,76,160) },
                    cloud: new[] { C(10,8,24), C(26,18,50), C(60,36,90), C(120,70,140) },
                    bldF: new[] { C(34,26,70), C(50,38,90), C(70,52,112), C(170,140,200) },
                    bldM: new[] { C(8,6,22), C(18,14,40), C(32,24,60), C(70,50,104) },
                    bldN: new[] { C(3,2,10), C(8,6,20), C(18,12,36), C(44,30,72) },
                    winOff: C(16,12,34), winW: C(255,190,110), winC: C(110,210,255),
                    signOff: C(20,12,36),
                    signs: new[] { C(255,50,180), C(50,220,255), C(255,150,40), C(70,240,130), C(200,100,255) },
                    water: new[] { C(2,2,8), C(6,6,18), C(18,14,40), C(50,30,80), C(100,60,130) },
                    wrip: C(180,120,230), rain: C(190,170,230),
                    dock: new[] { C(4,3,10), C(16,12,32), C(38,28,62), C(76,56,104), C(140,110,170) },
                    lamp: new[] { C(50,34,50), C(190,120,90), C(255,210,140) }
                )
            };
        }

        private struct Rgb { public float R, G, B; }
        private static Rgb C(float r, float g, float b) => new Rgb { R = r, G = g, B = b };
        private static Rgb Mix(Rgb a, Rgb b, float t) => new Rgb { R = a.R + (b.R - a.R) * t, G = a.G + (b.G - a.G) * t, B = a.B + (b.B - a.B) * t };

        private static float[] BuildMood(
            Rgb[] sky, Rgb[] cloud, Rgb[] bldF, Rgb[] bldM, Rgb[] bldN,
            Rgb winOff, Rgb winW, Rgb winC, Rgb signOff, Rgb[] signs,
            Rgb[] water, Rgb wrip, Rgb rain, Rgb[] dock, Rgb[] lamp)
        {
            var p = new float[256 * 3];
            FillGrad(p, RSky, NSky, sky);
            FillGrad(p, RCloud, NCloud, cloud);
            FillGrad(p, RBldF, NBldF, bldF);
            FillGrad(p, RBldM, NBldM, bldM);
            FillGrad(p, RBldN, NBldN, bldN);
            FillGrad(p, RWater, NWater, water);
            FillGrad(p, RDock, NDock, dock);
            FillGrad(p, RLamp, NLamp, lamp);
            FillGrad(p, RSteel, NSteel, new[] { bldN[1], bldM[1], bldM[2], bldF[2] });
            SetRgb(p, RWrip, wrip);
            SetRgb(p, RRainC, rain);

            for (int k = 0; k < NWinW; k++) SetRgb(p, RWinW + k, Mix(winOff, winW, PatWin[k]));
            for (int k = 0; k < NWinC; k++) SetRgb(p, RWinC + k, Mix(winOff, winC, PatWin[(k + 3) % 8]));
            for (int k = 0; k < NBlink; k++) SetRgb(p, RBlink + k, Mix(bldN[1], C(255, 50, 60), PatBlink[k]));

            for (int i = 0; i < SignCount; i++)
            {
                Rgb sc = i < 5 ? signs[i] : Mix(signs[i - 5], signs[(i - 3) % 5], 0.5f);
                float[] pat = (i % 2) == 0 ? PatMarq : PatFlk;
                int tb = SignTubeBase(i);
                for (int k = 0; k < 8; k++) SetRgb(p, tb + k, Mix(signOff, sc, pat[k]));
                int gb = SignGlowBase(i);
                SetRgb(p, gb, sc);
                SetRgb(p, gb + 1, Mix(bldN[1], sc, 0.4f));
            }

            for (int k = 0; k < NBridgeL; k++)
                SetRgb(p, RBridgeL + k, Mix(bldM[1], lamp[2], 0.3f + 0.7f * (0.5f + 0.5f * MathF.Cos(2f * MathF.PI * k / 8f))));
            for (int k = 0; k < NNeon; k++)
                SetRgb(p, RNeon + k, Mix(signOff, signs[1], PatNeon[k]));
            Rgb holoTint = Mix(signs[1], C(235, 255, 255), 0.15f);
            for (int k = 0; k < NHolo; k++)
                SetRgb(p, RHolo + k, Mix(bldM[1], holoTint, 0.85f * PatHolo[k]));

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

        // ===== Math / Noise / Dither Helpers =====

        private static byte Dq(int baseIdx, int n, float v, int x, int y)
        {
            float q = Math.Clamp(v, 0f, 1f) * (n - 1);
            int i = (int)q;
            float b = (Bayer[((y & 3) << 2) | (x & 3)] + 0.5f) * (1f / 16f);
            if (q - i > b) i++;
            return (byte)(baseIdx + Math.Min(i, n - 1));
        }

        private static byte At(int baseIdx, int n, int k) => (byte)(baseIdx + ModI(k, n));
        private static int ModI(int a, int n) { int r = a % n; return r < 0 ? r + n : r; }
        private static float ModF(float a, float n) { float r = a % n; return r < 0f ? r + n : r; }
        private static float Smooth(float t) => t * t * (3f - 2f * t);

        private static int CountBits(int b)
        {
            int c = 0;
            while (b != 0) { c += b & 1; b >>= 1; }
            return c;
        }

        private static float HashI(int x, int y, int s)
        {
            unchecked
            {
                uint h = (uint)(x * 374761393) ^ (uint)(y * 668265263) ^ (uint)(s * 1442695041);
                h = (h ^ (h >> 13)) * 1274126177u;
                return (h ^ (h >> 16)) * (1f / 4294967296f);
            }
        }

        private static float Hash11Fast(int p)
        {
            unchecked
            {
                uint h = (uint)(p * 747796405 + 2891336453);
                h = ((h >> ((int)(h >> 28) + 4)) ^ h) * 277803737u;
                return ((h >> 22) ^ h) * (1f / 4294967296f);
            }
        }

        private static float Hash21Fast(int x, int y, int s) => HashI(x, y, s);

        private static float Noise1D(float x)
        {
            int i = (int)MathF.Floor(x);
            float f = x - i;
            float u = f * f * (3f - 2f * f);
            float a = Hash11Fast(i);
            float b = Hash11Fast(i + 1);
            return a + (b - a) * u;
        }

        private static float VNoiseP(float x, float y, int s, int period)
        {
            int xi = (int)MathF.Floor(x);
            int yi = (int)MathF.Floor(y);
            float xf = x - xi, yf = y - yi;
            float u = xf * xf * (3f - 2f * xf);
            float v = yf * yf * (3f - 2f * yf);
            int x0 = ModI(xi, period);
            int x1 = ModI(xi + 1, period);
            float a = HashI(x0, yi, s), b = HashI(x1, yi, s);
            float c = HashI(x0, yi + 1, s), d = HashI(x1, yi + 1, s);
            return a + (b - a) * u + (c - a) * v + (a - b - c + d) * u * v;
        }

        private static float FbmP(float x, float y, int s, int oct, int period)
        {
            float sum = 0f, amp = 0.5f, freq = 1f, norm = 0f;
            for (int i = 0; i < oct; i++)
            {
                sum += amp * VNoiseP(x * freq, y * freq, s + i * 17, period * (int)freq);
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
