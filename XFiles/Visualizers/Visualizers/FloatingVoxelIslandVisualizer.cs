using System;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace XFiles.Visualizers.Visualizers
{
    /// <summary>
    /// Orbiting isometric 3D floating voxel archipelago diorama: rocky floating island
    /// underbelly, terraced emerald/obsidian cliffs, cascading voxel waterfall particles,
    /// and a central crystal equalizer citadel whose shaded 3D voxel columns and floating
    /// peak-hold caps pulse across 26 FFT bands.
    /// Zero per-frame heap/Win2D allocations (software-rasterized 384x216 BGRA CanvasBitmap).
    /// </summary>
    public sealed class FloatingVoxelIslandVisualizer : IAudioVisualizer
    {
        public string Name => "Voxel Archipelago";
        public string Id => "voxel-archipelago";

        private const int BufW = 384;
        private const int BufH = 216;
        private const int GridSize = 11; // 11x11 floating island footprint
        private const int MaxCols = GridSize * GridSize;
        private const int DropCount = 42;
        private const float AudioSmooth = 0.22f;

        private struct IslandCell
        {
            public bool Present;
            public bool IsCrystalVu;
            public bool IsWaterSource;
            public int GridX, GridZ;
            public int BandIdx;
            public float BaseTop;
            public float UndersideDepth;
            public float Hue;
        }

        private struct RenderItem
        {
            public int CellIdx;
            public float Depth;
            public float ScreenX;
            public float ScreenY;
        }

        private struct WaterDrop
        {
            public float X, Y, Z, Vy, Life;
        }

        private readonly IslandCell[] _cells = new IslandCell[MaxCols];
        private readonly RenderItem[] _renderList = new RenderItem[MaxCols];
        private int _cellCount;
        private readonly WaterDrop[] _drops = new WaterDrop[DropCount];

        private readonly float[] _vuLevels = new float[26];
        private readonly float[] _vuPeaks = new float[26];
        private float _smoothBass, _smoothMid, _smoothTreble, _smoothBeat;
        private float _time;
        private float _orbitAngle = 0.65f;

        private CanvasDevice _device;
        private CanvasBitmap _bitmap;
        private readonly byte[] _pixels = new byte[BufW * BufH * 4];
        private float _width, _height;
        private float _dpi = 96f;
        private readonly object _resLock = new object();

        public void Initialize(CanvasDevice device)
        {
            _device = device;
            BuildIsland();
            InitDrops();
        }

        private void BuildIsland()
        {
            _cellCount = 0;
            float half = (GridSize - 1) * 0.5f;
            int crystalIndex = 0;

            for (int gz = 0; gz < GridSize; gz++)
            {
                for (int gx = 0; gx < GridSize; gx++)
                {
                    float dx = gx - half;
                    float dz = gz - half;
                    float r = MathF.Sqrt(dx * dx + dz * dz);
                    float edgeNoise = (Hash01(gx, gz, 17) - 0.5f) * 1.15f;
                    if (r + edgeNoise > half + 0.35f) continue;

                    bool isCore = MathF.Abs(dx) <= 2.2f && MathF.Abs(dz) <= 2.2f;
                    bool isWater = !isCore && gx == GridSize - 2 && MathF.Abs(dz) <= 1.2f;

                    // Map crystal towers smoothly around the inner citadel across all 26 bands
                    int band = isCore
                        ? (crystalIndex++ * 26 / 25) % 26
                        : Math.Clamp((int)((r / (half + 0.5f)) * 24f), 0, 25);

                    float coreBias = Math.Clamp(1f - r / (half + 0.8f), 0f, 1f);
                    float baseTop = isCore
                        ? 1.4f + coreBias * 1.2f
                        : (isWater ? 0.5f : 0.6f + coreBias * 1.8f + Hash01(gx, gz, 31) * 0.7f);
                    float under = 1.2f + coreBias * coreBias * 4.8f + Hash01(gx, gz, 53) * 1.4f;

                    _cells[_cellCount++] = new IslandCell
                    {
                        Present = true,
                        IsCrystalVu = isCore,
                        IsWaterSource = isWater,
                        GridX = gx,
                        GridZ = gz,
                        BandIdx = band,
                        BaseTop = baseTop,
                        UndersideDepth = under,
                        Hue = (0.48f + (band / 26f) * 0.38f) % 1f
                    };
                }
            }
        }

        private void InitDrops()
        {
            for (int i = 0; i < DropCount; i++)
                ResetDrop(i, initial: true);
        }

        private void ResetDrop(int i, bool initial)
        {
            float half = (GridSize - 1) * 0.5f;
            _drops[i] = new WaterDrop
            {
                X = (GridSize - 1.4f) - half + (Hash01(i, 1, 71) - 0.5f) * 0.7f,
                Z = (Hash01(i, 2, 73) - 0.5f) * 2.1f,
                Y = initial ? -(Hash01(i, 3, 79) * 11f) : 0.4f,
                Vy = 3.2f + Hash01(i, 4, 83) * 2.4f,
                Life = 1f
            };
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
                    float raw = Math.Clamp(data.BandLevels[i] * 1.42f, 0f, 1f);
                    if (raw > _vuLevels[i]) _vuLevels[i] += (raw - _vuLevels[i]) * 0.56f;
                    else _vuLevels[i] = Math.Max(0f, _vuLevels[i] - dt * 1.50f);

                    if (_vuLevels[i] >= _vuPeaks[i]) _vuPeaks[i] = _vuLevels[i];
                    else _vuPeaks[i] = Math.Max(_vuLevels[i], _vuPeaks[i] - dt * 0.38f);
                }

                float bass = AvgRange(data.BandLevels, 0, 6);
                float mid = AvgRange(data.BandLevels, 10, 16);
                float treble = AvgRange(data.BandLevels, 20, 26);

                _smoothBass += (bass - _smoothBass) * AudioSmooth;
                _smoothMid += (mid - _smoothMid) * AudioSmooth;
                _smoothTreble += (treble - _smoothTreble) * AudioSmooth;
                _smoothBeat += (data.Beat - _smoothBeat) * 0.38f;
            }

            _orbitAngle += (0.20f + _smoothMid * 0.16f) * dt;

            float fallBoost = 1f + _smoothBass * 0.9f;
            for (int i = 0; i < DropCount; i++)
            {
                _drops[i].Y -= _drops[i].Vy * fallBoost * dt;
                if (_drops[i].Y < -11.5f)
                    ResetDrop(i, initial: false);
            }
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

                RenderIsland();
                _bitmap.SetPixelBytes(_pixels);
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
            pipeline.BloomAmount = 0.44f;
            pipeline.BloomBlur = 4.2f;
            pipeline.BloomThreshold = 0.30f;
            pipeline.VignetteEnabled = true;
            pipeline.VignetteAmount = 0.34f;
            pipeline.NoiseGrainEnabled = true;
            pipeline.NoiseGrainAmount = 0.02f;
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

        private unsafe void RenderIsland()
        {
            float half = (GridSize - 1) * 0.5f;
            float cosA = MathF.Cos(_orbitAngle);
            float sinA = MathF.Sin(_orbitAngle);
            float bobY = MathF.Sin(_time * 1.15f) * 4.2f + _smoothBass * 3.5f;

            const float tileW = 14.5f; // half-width of isometric diamond
            const float tileH = 7.4f;  // half-height of isometric diamond
            const float unitY = 8.4f;  // vertical pixels per height unit
            float originX = BufW * 0.5f;
            float originY = BufH * 0.54f + bobY;

            // Project & sort cells back-to-front (insertion sort: O(N) on near-sorted frames, 0 allocs)
            for (int i = 0; i < _cellCount; i++)
            {
                ref readonly var c = ref _cells[i];
                float lx = c.GridX - half;
                float lz = c.GridZ - half;
                float rx = lx * cosA - lz * sinA;
                float rz = lx * sinA + lz * cosA;
                _renderList[i] = new RenderItem
                {
                    CellIdx = i,
                    Depth = rx + rz,
                    ScreenX = originX + (rx - rz) * tileW,
                    ScreenY = originY + (rx + rz) * tileH
                };
            }
            for (int i = 1; i < _cellCount; i++)
            {
                var key = _renderList[i];
                int j = i - 1;
                while (j >= 0 && _renderList[j].Depth > key.Depth)
                {
                    _renderList[j + 1] = _renderList[j];
                    j--;
                }
                _renderList[j + 1] = key;
            }

            fixed (byte* pBytes = _pixels)
            {
                uint* pDst = (uint*)pBytes;

                // 1. Deep starry aurora twilight sky + soft island backlight halo
                float haloCy = originY - 8f;
                float auraBoost = 0.35f + _smoothBass * 0.45f + _smoothBeat * 0.25f;
                for (int y = 0; y < BufH; y++)
                {
                    float t = (float)y / BufH;
                    float sr = 7f + 22f * t;
                    float sg = 11f + 24f * t;
                    float sb = 26f + 46f * t;
                    float dy = (y - haloCy) * 1.35f;
                    float dy2 = dy * dy;
                    uint* row = pDst + y * BufW;

                    for (int x = 0; x < BufW; x++)
                    {
                        float r = sr, g = sg, b = sb;
                        float dx = x - originX;
                        float d2 = dx * dx + dy2;
                        if (d2 < 12500f)
                        {
                            float h = 1f - MathF.Sqrt(d2) * (1f / 112f);
                            float h2 = h * h * auraBoost;
                            r += 35f * h2;
                            g += 115f * h2;
                            b += 145f * h2;
                        }
                        int st = HashInt(x, y);
                        if ((st & 511) == 0)
                        {
                            float tw = 0.45f + 0.55f * MathF.Sin(_time * 2.2f + (st & 63));
                            float v = (80f + 130f * tw) * (1f - t * 0.6f);
                            r += v; g += v; b += v * 1.15f;
                        }
                        row[x] = PackRgb(r, g, b);
                    }
                }

                // 2. Cascading waterfall voxel droplets (behind/around island)
                for (int i = 0; i < DropCount; i++)
                {
                    ref readonly var d = ref _drops[i];
                    float rx = d.X * cosA - d.Z * sinA;
                    float rz = d.X * sinA + d.Z * cosA;
                    int sx = (int)(originX + (rx - rz) * tileW);
                    int sy = (int)(originY + (rx + rz) * tileH - d.Y * unitY);
                    float fade = Math.Clamp(1f + d.Y / 11.5f, 0.1f, 1f);
                    uint dropCol = PackRgb(70f * fade, 210f * fade, 255f * fade);
                    FillRectFast(pDst, sx - 1, sy - 1, 3, 4, dropCol);
                }

                // 3. Draw sorted 3D voxel columns (back-to-front painter's order)
                const int halfW = 10;
                const int halfH = 5;

                for (int i = 0; i < _cellCount; i++)
                {
                    ref readonly var item = ref _renderList[i];
                    ref readonly var cell = ref _cells[item.CellIdx];

                    int cx = (int)item.ScreenX;
                    int baseY = (int)item.ScreenY;
                    float vu = _vuLevels[cell.BandIdx];
                    float pk = _vuPeaks[cell.BandIdx];

                    // Rocky underside stalactite pillar
                    int underH = (int)(cell.UndersideDepth * unitY);
                    DrawIsoColumn(pDst, cx, baseY + underH, underH, halfW - 1, halfH - 1,
                        PackRgb(42, 46, 66), PackRgb(28, 31, 48), PackRgb(18, 20, 34));

                    if (cell.IsCrystalVu)
                    {
                        // Inner crystal equalizer tower rising smoothly with FFT band
                        float totalUnits = cell.BaseTop + vu * 7.8f + _smoothBeat * 0.65f;
                        int colH = Math.Max(4, (int)(totalUnits * unitY));
                        float lum = Math.Clamp(0.36f + vu * 0.36f + _smoothBeat * 0.08f, 0.25f, 0.85f);
                        HslToRgb(cell.Hue, 0.88f, lum, out float cr, out float cg, out float cb);

                        uint topCol = PackRgb(cr * 1.22f + 24f, cg * 1.22f + 24f, cb * 1.22f + 24f);
                        uint leftCol = PackRgb(cr * 0.82f, cg * 0.82f, cb * 0.82f);
                        uint rightCol = PackRgb(cr * 0.52f, cg * 0.52f, cb * 0.52f);

                        DrawIsoColumn(pDst, cx, baseY, colH, halfW, halfH, topCol, leftCol, rightCol);

                        // Floating peak-hold crystal cap above tower
                        if (pk > vu + 0.05f && pk > 0.14f)
                        {
                            int pkY = baseY - (int)((cell.BaseTop + pk * 7.8f) * unitY) - 2;
                            uint capTop = PackRgb(220f, 250f, 255f);
                            uint capSide = PackRgb(cr * 0.9f, cg * 0.9f, cb * 0.9f);
                            DrawIsoColumn(pDst, cx, pkY, 3, halfW - 1, halfH - 1, capTop, capSide, capSide);
                        }
                    }
                    else if (cell.IsWaterSource)
                    {
                        int colH = Math.Max(3, (int)((cell.BaseTop + vu * 0.8f) * unitY));
                        float sh = 0.78f + 0.22f * MathF.Sin(_time * 4f + cell.GridZ);
                        DrawIsoColumn(pDst, cx, baseY, colH, halfW, halfH,
                            PackRgb(70f * sh, 225f * sh, 255f * sh),
                            PackRgb(38f * sh, 155f * sh, 210f * sh),
                            PackRgb(24f * sh, 110f * sh, 175f * sh));
                    }
                    else
                    {
                        // Outer terraced cliff + subtle ambient moss/earth response to bass
                        int colH = Math.Max(4, (int)((cell.BaseTop + vu * 1.15f) * unitY));
                        float glow = 1f + vu * 0.35f;
                        DrawIsoColumn(pDst, cx, baseY, colH, halfW, halfH,
                            PackRgb(56f * glow, 146f * glow, 116f * glow),
                            PackRgb(58f, 64f, 88f),
                            PackRgb(34f, 38f, 58f));
                    }
                }
            }
        }

        private static unsafe void DrawIsoColumn(
            uint* pDst, int cx, int baseY, int colH, int hw, int hh,
            uint topCol, uint leftCol, uint rightCol)
        {
            int topY = baseY - colH;

            // Left & right vertical walls (each column x in [-hw..hw])
            for (int dx = -hw; dx <= hw; dx++)
            {
                int sx = cx + dx;
                if (sx < 0 || sx >= BufW) continue;
                int distEdge = hw - Math.Abs(dx);
                int yOffset = (distEdge * hh) / Math.Max(1, hw); // 0 at outer edge, hh at center ridge

                int wallTop = topY + yOffset;
                int wallBot = baseY + yOffset;
                uint col = dx <= 0 ? leftCol : rightCol;

                int y0 = Math.Max(0, wallTop);
                int y1 = Math.Min(BufH - 1, wallBot);
                for (int y = y0; y <= y1; y++)
                    pDst[y * BufW + sx] = col;

                // Top diamond cap spans [topY - yOffset .. topY + yOffset]
                int d0 = Math.Max(0, topY - yOffset);
                int d1 = Math.Min(BufH - 1, topY + yOffset);
                for (int y = d0; y <= d1; y++)
                    pDst[y * BufW + sx] = topCol;
            }
        }

        private static unsafe void FillRectFast(uint* pDst, int x0, int y0, int w, int h, uint col)
        {
            int xStart = Math.Max(0, x0);
            int xEnd = Math.Min(BufW - 1, x0 + w - 1);
            int yStart = Math.Max(0, y0);
            int yEnd = Math.Min(BufH - 1, y0 + h - 1);
            for (int y = yStart; y <= yEnd; y++)
            {
                uint* row = pDst + y * BufW;
                for (int x = xStart; x <= xEnd; x++)
                    row[x] = col;
            }
        }

        private static uint PackRgb(float r, float g, float b)
        {
            uint r8 = (uint)Math.Clamp((int)r, 0, 255);
            uint g8 = (uint)Math.Clamp((int)g, 0, 255);
            uint b8 = (uint)Math.Clamp((int)b, 0, 255);
            return 0xFF000000u | (r8 << 16) | (g8 << 8) | b8;
        }

        private static void HslToRgb(float h, float s, float l, out float rOut, out float gOut, out float bOut)
        {
            h -= MathF.Floor(h);
            float hue = h * 360f;
            float c = (1f - MathF.Abs(2f * l - 1f)) * s;
            float x = c * (1f - MathF.Abs((hue / 60f) % 2f - 1f));
            float m = l - c * 0.5f;
            float r, g, b;
            if (hue < 60f) { r = c; g = x; b = 0f; }
            else if (hue < 120f) { r = x; g = c; b = 0f; }
            else if (hue < 180f) { r = 0f; g = c; b = x; }
            else if (hue < 240f) { r = 0f; g = x; b = c; }
            else if (hue < 300f) { r = x; g = 0f; b = c; }
            else { r = c; g = 0f; b = x; }
            rOut = (r + m) * 255f;
            gOut = (g + m) * 255f;
            bOut = (b + m) * 255f;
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
