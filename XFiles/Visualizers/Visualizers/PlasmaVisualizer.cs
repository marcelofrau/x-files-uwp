using System;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace XFiles.Visualizers.Visualizers
{
    public sealed class PlasmaVisualizer : IAudioVisualizer
    {
        public string Name => "Plasma";
        public string Id => "plasma";

        private CanvasDevice _device;
        private float _width, _height, _time;

        private float _smoothBass, _smoothMid, _smoothTreble, _smoothBeat, _smoothAvgEnergy;
        private const float SmoothFactor = 0.25f;

        // Low-res software fallback rendered into a single reusable CanvasBitmap
        // and upscaled on the GPU (1 DrawImage call vs 57,600 FillRectangle calls/frame).
        private const int CpuWidth = 160;
        private const int CpuHeight = 90;
        private readonly byte[] _cpuPixels = new byte[CpuWidth * CpuHeight * 4];
        private readonly float[] _wave1Row = new float[CpuWidth];
        private readonly float[] _vignetteLut = BuildVignetteLut();
        private CanvasBitmap _cpuBitmap;
        private float _cpuBitmapDpi;

        private static byte[] _shaderBytecode;
        private static volatile bool _shaderLoaded;
        private static bool _shaderLoading;
        private PixelShaderEffect _shaderEffect;

        private static readonly string[] ShaderBandLevelProps = BuildShaderProps("uBandLevels");
        private static readonly string[] ShaderBandPeakProps = BuildShaderProps("uBandPeaks");
        private readonly float[] _bandLevels = new float[AudioData.BandCount];

        private static string[] BuildShaderProps(string prefix)
        {
            var props = new string[AudioData.BandCount];
            for (int i = 0; i < AudioData.BandCount; i++)
                props[i] = $"{prefix}[{i}]";
            return props;
        }

        private static float[] BuildVignetteLut()
        {
            var lut = new float[CpuWidth * CpuHeight];
            for (int y = 0; y < CpuHeight; y++)
            {
                float dy = (y + 0.5f) / CpuHeight - 0.5f;
                for (int x = 0; x < CpuWidth; x++)
                {
                    float dx = (x + 0.5f) / CpuWidth - 0.5f;
                    float vig = 1f - MathF.Sqrt(dx * dx + dy * dy) * 1.2f;
                    lut[y * CpuWidth + x] = vig > 0f ? vig : 0f;
                }
            }
            return lut;
        }

        public void Initialize(CanvasDevice device)
        {
            _device = device;
            EnsureShaderLoading();
        }

        public void Update(AudioData data, TimeSpan elapsed)
        {
            _time = data.Time;
            float bass = 0, mid = 0, treble = 0;
            for (int i = 0; i < 6; i++) bass += data.BandLevels[i]; bass /= 6f;
            for (int i = 10; i < 16; i++) mid += data.BandLevels[i]; mid /= 6f;
            for (int i = 20; i < 26; i++) treble += data.BandLevels[i]; treble /= 6f;
            _smoothBass += (bass - _smoothBass) * SmoothFactor;
            _smoothMid += (mid - _smoothMid) * SmoothFactor;
            _smoothTreble += (treble - _smoothTreble) * SmoothFactor;
            _smoothBeat += (data.Beat - _smoothBeat) * 0.3f;
            float avg = (bass + mid + treble) / 3f;
            _smoothAvgEnergy += (avg - _smoothAvgEnergy) * SmoothFactor;
        }

        public void Draw(CanvasDrawingSession ds)
        {
            if (_device == null || _width == 0 || _height == 0) return;

            if (_shaderLoaded && TryDrawWithShader(ds)) return;
            DrawCpuFallback(ds);
        }

        public void Resize(float width, float height) { _width = width; _height = height; }

        public void Dispose()
        {
            _device = null;
            _shaderEffect?.Dispose();
            _shaderEffect = null;
            _cpuBitmap?.Dispose();
            _cpuBitmap = null;
        }

        private bool TryDrawWithShader(CanvasDrawingSession ds)
        {
            if (!_shaderLoaded || _shaderBytecode == null) return false;
            try
            {
                if (_shaderEffect == null)
                    _shaderEffect = new PixelShaderEffect(_shaderBytecode);

                var props = _shaderEffect.Properties;
                props["uResolution"] = new System.Numerics.Vector2(_width, _height);
                props["uTime"] = _time;
                props["uBeat"] = _smoothBeat;
                BuildBandLevels(_bandLevels);
                for (int i = 0; i < AudioData.BandCount; i++)
                    props[ShaderBandLevelProps[i]] = _bandLevels[i];
                for (int i = 0; i < AudioData.BandCount; i++)
                    props[ShaderBandPeakProps[i]] = 0f;
                ds.Clear(Colors.Black);
                ds.DrawImage(_shaderEffect);
                return true;
            }
            catch { _shaderLoaded = false; return false; }
        }

        private void BuildBandLevels(float[] levels)
        {
            for (int i = 0; i < AudioData.BandCount; i++)
            {
                if (i < 6) levels[i] = _smoothBass;
                else if (i < 10) levels[i] = (_smoothBass + _smoothMid) * 0.5f;
                else if (i < 16) levels[i] = _smoothMid;
                else if (i < 20) levels[i] = (_smoothMid + _smoothTreble) * 0.5f;
                else levels[i] = _smoothTreble;
            }
        }

        /// <summary>
        /// Load the embedded shader bytecode asynchronously (once per app run).
        /// Never blocks the Win2D draw thread; the bitmap fallback renders until ready.
        /// </summary>
        private static async Task EnsureShaderLoading()
        {
            if (_shaderLoaded || _shaderLoading) return;
            _shaderLoading = true;
            try
            {
                var file = await Windows.Storage.StorageFile.GetFileFromApplicationUriAsync(
                    new Uri("ms-appx:///Assets/Shaders/Plasma.cso"));
                var buffer = await Windows.Storage.FileIO.ReadBufferAsync(file);
                Windows.Security.Cryptography.CryptographicBuffer.CopyToByteArray(buffer, out byte[] data);
                _shaderBytecode = data;
                _shaderLoaded = data != null && data.Length > 0;
            }
            catch { _shaderLoaded = false; }
        }

        private void DrawCpuFallback(CanvasDrawingSession ds)
        {
            float dpi = ds.Dpi > 0f ? ds.Dpi : 96f;
            if (_cpuBitmap == null || Math.Abs(_cpuBitmapDpi - dpi) > 0.1f)
            {
                _cpuBitmap?.Dispose();
                _cpuBitmap = CanvasBitmap.CreateFromBytes(
                    _device, _cpuPixels, CpuWidth, CpuHeight,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized, dpi);
                _cpuBitmapDpi = dpi;
            }

            float freq1 = 3f + _smoothBass * 8f;
            float freq2 = 4f + _smoothMid * 6f;
            float freq3 = 5f + _smoothTreble * 10f;
            float t = _time;
            float sat = 0.7f + 0.3f * _smoothBeat;
            // Clamp lightness below 0.78 so high energy stays vibrant instead of washing to white
            float baseLightness = 0.45f + 0.32f * Math.Min(1f, _smoothAvgEnergy);
            float hueShift = t * 0.05f;
            const float InvW = 1f / CpuWidth;
            const float InvH = 1f / CpuHeight;

            for (int x = 0; x < CpuWidth; x++)
                _wave1Row[x] = MathF.Sin((x + 0.5f) * InvW * freq1 + t);

            int px = 0;
            int lutIdx = 0;
            for (int y = 0; y < CpuHeight; y++)
            {
                float v = (y + 0.5f) * InvH;
                float wave2 = MathF.Cos(v * freq2 + t * 0.7f);
                float vFreq3 = v * freq3 + t * 1.3f;
                for (int x = 0; x < CpuWidth; x++)
                {
                    float u = (x + 0.5f) * InvW;
                    float wave3 = MathF.Sin(u * freq3 + vFreq3);
                    float plasma = (_wave1Row[x] + wave2 + wave3) * (1f / 3f);
                    float hue = plasma * 0.5f + hueShift;
                    hue -= MathF.Floor(hue);

                    float l = baseLightness * _vignetteLut[lutIdx++];
                    HslToBgra(hue, sat, l, _cpuPixels, px);
                    px += 4;
                }
            }

            _cpuBitmap.SetPixelBytes(_cpuPixels);
            ds.DrawImage(_cpuBitmap, new Rect(0, 0, _width, _height), _cpuBitmap.Bounds,
                1f, CanvasImageInterpolation.Linear);
        }

        private static void HslToBgra(float h, float s, float l, byte[] dst, int offset)
        {
            float hue = h * 6f;
            float c = (1f - MathF.Abs(2f * l - 1f)) * s;
            float x = c * (1f - MathF.Abs(hue % 2f - 1f));
            float m = l - c * 0.5f;
            float r, g, b;
            if (hue < 1f) { r = c; g = x; b = 0f; }
            else if (hue < 2f) { r = x; g = c; b = 0f; }
            else if (hue < 3f) { r = 0f; g = c; b = x; }
            else if (hue < 4f) { r = 0f; g = x; b = c; }
            else if (hue < 5f) { r = x; g = 0f; b = c; }
            else { r = c; g = 0f; b = x; }

            dst[offset] = (byte)((b + m) * 255f);
            dst[offset + 1] = (byte)((g + m) * 255f);
            dst[offset + 2] = (byte)((r + m) * 255f);
            dst[offset + 3] = 255;
        }

        public void ConfigurePipeline(PostProcessPipeline pipeline)
        {
            pipeline.BloomEnabled = false;
            pipeline.FeedbackOpacity = 0.35f;
            pipeline.FeedbackZoom = 1.0f;
        }
    }
}
