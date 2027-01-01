using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace XFiles.Visualizers.Visualizers
{
    /// <summary>
    /// Volumetric fire visualizer combining a multi-pass GPU Gaussian-blurred
    /// flame body (additive soft plumes + audio-reactive hearth tongues) with
    /// crisp rising embers and spark streaks on top.
    /// </summary>
    public sealed class FireParticlesVisualizer : IAudioVisualizer
    {
        public string Name => "Fire Particles";
        public string Id => "fire-particles";

        private CanvasDevice _device;
        private float _width, _height, _time, _deltaTime;
        private float _dpi = 96f;

        // Offscreen half-res flame buffers + cached GPU blur effects (zero per-frame alloc)
        private CanvasRenderTarget _flameTarget;
        private GaussianBlurEffect _wideBlur;
        private GaussianBlurEffect _coreBlur;
        private CanvasLinearGradientBrush _hearthBrush;
        private float _cachedW, _cachedH, _cachedDpi;

        // Volumetric flame plumes
        private const int MaxFlames = 320;
        private float[] _fx, _fy, _fvx, _fvy, _flife, _fmaxLife, _fsize, _fphase;
        private bool[] _factive;
        private int _nextFlame;

        // Crisp flying embers / sparks
        private const int MaxEmbers = 160;
        private float[] _ex, _ey, _evx, _evy, _elife, _emaxLife, _esize, _ephase;
        private bool[] _eactive;
        private int _nextEmber;

        // Audio state (with 24-band hearth flame tongues)
        private float _smoothBass, _smoothMid, _smoothTreble, _smoothBeat;
        private readonly float[] _hearthBands = new float[24];
        private const float AudioSmooth = 0.24f;
        private float _emitAccum, _emberAccum, _burstCooldown;

        private readonly Random _rng = new Random(77);

        public void Initialize(CanvasDevice device)
        {
            _device = device;
            InitParticles();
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
            _wideBlur?.Dispose(); _wideBlur = null;
            _coreBlur?.Dispose(); _coreBlur = null;
            _flameTarget?.Dispose(); _flameTarget = null;
            _hearthBrush?.Dispose(); _hearthBrush = null;
            _cachedW = 0;
            _cachedH = 0;
        }

        private void EnsureGpuResources(float dpi)
        {
            if (_device == null || _width <= 0 || _height <= 0) return;
            if (dpi <= 0f) dpi = 96f;
            if (_flameTarget != null && MathF.Abs(_cachedW - _width) < 1f && MathF.Abs(_cachedH - _height) < 1f && MathF.Abs(_cachedDpi - dpi) < 0.5f)
                return;

            DisposeGpuResources();
            _cachedW = _width;
            _cachedH = _height;
            _cachedDpi = dpi;
            _dpi = dpi;

            // Half-res render target gives ultra-creamy organic flame blur at minimal GPU cost
            float fw = MathF.Max(160f, _width * 0.5f);
            float fh = MathF.Max(90f, _height * 0.5f);
            _flameTarget = new CanvasRenderTarget(_device, fw, fh, dpi, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);

            _wideBlur = new GaussianBlurEffect
            {
                Source = _flameTarget,
                BlurAmount = 14f,
                Optimization = EffectOptimization.Speed,
                BorderMode = EffectBorderMode.Soft
            };

            _coreBlur = new GaussianBlurEffect
            {
                Source = _flameTarget,
                BlurAmount = 4.5f,
                Optimization = EffectOptimization.Speed,
                BorderMode = EffectBorderMode.Soft
            };

            _hearthBrush = new CanvasLinearGradientBrush(_device, new[]
            {
                new CanvasGradientStop { Position = 0.0f, Color = Color.FromArgb(0, 60, 8, 0) },
                new CanvasGradientStop { Position = 0.52f, Color = Color.FromArgb(45, 130, 22, 0) },
                new CanvasGradientStop { Position = 0.82f, Color = Color.FromArgb(145, 220, 62, 6) },
                new CanvasGradientStop { Position = 1.0f, Color = Color.FromArgb(225, 255, 155, 32) }
            })
            {
                StartPoint = new Vector2(0f, fh * 0.35f),
                EndPoint = new Vector2(0f, fh)
            };
        }

        private void InitParticles()
        {
            _fx = new float[MaxFlames]; _fy = new float[MaxFlames];
            _fvx = new float[MaxFlames]; _fvy = new float[MaxFlames];
            _flife = new float[MaxFlames]; _fmaxLife = new float[MaxFlames];
            _fsize = new float[MaxFlames]; _fphase = new float[MaxFlames];
            _factive = new bool[MaxFlames];

            _ex = new float[MaxEmbers]; _ey = new float[MaxEmbers];
            _evx = new float[MaxEmbers]; _evy = new float[MaxEmbers];
            _elife = new float[MaxEmbers]; _emaxLife = new float[MaxEmbers];
            _esize = new float[MaxEmbers]; _ephase = new float[MaxEmbers];
            _eactive = new bool[MaxEmbers];
        }

        public void Update(AudioData data, TimeSpan elapsed)
        {
            float dt = Math.Clamp((float)elapsed.TotalSeconds, 0.001f, 0.05f);
            _deltaTime = dt;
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
            _smoothBeat += (data.Beat - _smoothBeat) * 0.42f;

            // Symmetrical 24-band hearth fire tongues (bass in center, treble toward edges)
            for (int i = 0; i < 24; i++)
            {
                float centerDist = MathF.Abs((i - 11.5f) / 11.5f);
                int bandIdx = Math.Clamp((int)(centerDist * Math.Min(22, n - 1)), 0, n - 1);
                float target = data.BandLevels[bandIdx];
                float rate = target > _hearthBands[i] ? 0.42f : 0.14f;
                _hearthBands[i] += (target - _hearthBands[i]) * rate;
            }

            if (_width <= 0 || _height <= 0) return;

            // Beat flame eruption
            _burstCooldown -= dt;
            if (data.Beat > 0.52f && _burstCooldown <= 0f)
            {
                int burstFlames = 18 + (int)(_smoothBass * 28f);
                for (int k = 0; k < burstFlames; k++) EmitFlame(isBurst: true);
                int burstEmbers = 10 + (int)(_smoothBass * 18f);
                for (int k = 0; k < burstEmbers; k++) EmitEmber(isBurst: true);
                _burstCooldown = 0.09f;
            }

            // Continuous flame plume emission
            float flameRate = 110f + _smoothBass * 170f;
            _emitAccum += flameRate * dt;
            while (_emitAccum >= 1f)
            {
                EmitFlame(isBurst: false);
                _emitAccum -= 1f;
            }

            // Continuous rising sparks / embers
            float emberRate = 24f + _smoothTreble * 55f + _smoothBass * 30f;
            _emberAccum += emberRate * dt;
            while (_emberAccum >= 1f)
            {
                EmitEmber(isBurst: false);
                _emberAccum -= 1f;
            }

            // Simulate volumetric flame plumes
            float heightScale = _height / 720f;
            for (int i = 0; i < MaxFlames; i++)
            {
                if (!_factive[i]) continue;
                _flife[i] -= dt;
                if (_flife[i] <= 0f) { _factive[i] = false; continue; }

                float lifeRatio = _flife[i] / _fmaxLife[i];
                // Curl inward slightly as flames rise like a real campfire vortex
                float centerPull = (_width * 0.5f - _fx[i]) * (0.45f + (1f - lifeRatio) * 0.5f);
                float turb = MathF.Sin(_time * 7.5f + _fy[i] * 0.018f + _fphase[i]) * 115f
                           + MathF.Cos(_time * 13f + _fx[i] * 0.012f - _fphase[i]) * 55f;

                _fvx[i] += (turb + centerPull) * dt * heightScale;
                _fvy[i] -= (180f + lifeRatio * 140f + _smoothBass * 160f) * dt * heightScale;

                _fvx[i] *= MathF.Pow(0.22f, dt);
                _fvy[i] *= MathF.Pow(0.65f, dt);

                _fx[i] += _fvx[i] * dt;
                _fy[i] += _fvy[i] * dt;
            }

            // Simulate crisp embers
            for (int i = 0; i < MaxEmbers; i++)
            {
                if (!_eactive[i]) continue;
                _elife[i] -= dt;
                if (_elife[i] <= 0f) { _eactive[i] = false; continue; }

                float sway = MathF.Sin(_time * 4.5f + _ephase[i] + _ey[i] * 0.015f) * 95f;
                _evx[i] += sway * dt * heightScale;
                _evy[i] -= (60f + _smoothBass * 90f) * dt * heightScale;
                _evx[i] *= MathF.Pow(0.35f, dt);

                _ex[i] += _evx[i] * dt;
                _ey[i] += _evy[i] * dt;
            }
        }

        private void EmitFlame(bool isBurst)
        {
            int i = _nextFlame;
            _nextFlame = (_nextFlame + 1) % MaxFlames;
            _factive[i] = true;

            // Bell-curve distribution across hearth (denser in center, tapering to edges)
            float u = (float)(_rng.NextDouble() + _rng.NextDouble() - 1.0); // [-1, 1] triangular
            int bandIdx = Math.Clamp((int)((u * 0.5f + 0.5f) * 23f), 0, 23);
            float localBand = _hearthBands[bandIdx];

            float spread = _width * 0.44f;
            _fx[i] = _width * 0.5f + u * spread;
            _fy[i] = _height * (0.95f + (float)_rng.NextDouble() * 0.07f);

            float heightScale = _height / 720f;
            float upSpeed = (isBurst ? 260f : 125f) + localBand * 220f + _smoothBass * 140f + (float)_rng.NextDouble() * 90f;
            _fvx[i] = ((float)_rng.NextDouble() * 2f - 1f) * (isBurst ? 130f : 45f) * heightScale;
            _fvy[i] = -upSpeed * heightScale;

            float life = (isBurst ? 0.55f : 0.72f) + (float)_rng.NextDouble() * 0.75f + localBand * 0.35f;
            _flife[i] = life;
            _fmaxLife[i] = life;
            _fsize[i] = (18f + (float)_rng.NextDouble() * 26f + localBand * 22f + _smoothBass * 14f) * heightScale;
            _fphase[i] = (float)(_rng.NextDouble() * Math.PI * 2.0);
        }

        private void EmitEmber(bool isBurst)
        {
            int i = _nextEmber;
            _nextEmber = (_nextEmber + 1) % MaxEmbers;
            _eactive[i] = true;

            float u = (float)(_rng.NextDouble() * 2.0 - 1.0);
            _ex[i] = _width * 0.5f + u * _width * 0.42f;
            _ey[i] = _height * (0.82f + (float)_rng.NextDouble() * 0.16f);

            float heightScale = _height / 720f;
            _evx[i] = ((float)_rng.NextDouble() * 2f - 1f) * (isBurst ? 190f : 70f) * heightScale;
            _evy[i] = -(140f + (float)_rng.NextDouble() * 210f + _smoothBass * 160f) * heightScale;

            float life = 1.0f + (float)_rng.NextDouble() * 1.8f;
            _elife[i] = life;
            _emaxLife[i] = life;
            _esize[i] = (1.3f + (float)_rng.NextDouble() * 2.4f) * heightScale;
            _ephase[i] = (float)(_rng.NextDouble() * Math.PI * 2.0);
        }

        public void Draw(CanvasDrawingSession ds)
        {
            if (_device == null || _width <= 0 || _height <= 0) return;

            EnsureGpuResources(ds.Dpi);

            // Deep warm-charcoal background
            ds.Clear(Color.FromArgb(255, 6, 2, 1));

            if (_flameTarget != null)
            {
                // 1. Render additive volumetric flames into half-res target
                using (var fds = _flameTarget.CreateDrawingSession())
                {
                    fds.Clear(Color.FromArgb(0, 0, 0, 0));
                    float fw = (float)_flameTarget.Size.Width;
                    float fh = (float)_flameTarget.Size.Height;

                    // Warm glowing hearth bed along the bottom
                    if (_hearthBrush != null)
                    {
                        _hearthBrush.Opacity = 0.72f + _smoothBass * 0.28f;
                        fds.FillRectangle(0, fh * 0.35f, fw, fh * 0.65f, _hearthBrush);
                    }

                    fds.Blend = CanvasBlend.Add;

                    // Subtle 24-band audio-driven hearth flame tongues
                    float bandW = fw / 24f;
                    for (int b = 0; b < 24; b++)
                    {
                        float lvl = _hearthBands[b];
                        float centerWeight = 1f - MathF.Abs((b - 11.5f) / 13f) * 0.55f;
                        float tongueH = fh * (0.14f + lvl * 0.42f * centerWeight);
                        float tx = (b + 0.5f) * bandW + MathF.Sin(_time * 8f + b * 0.9f) * bandW * 0.22f;
                        float ty = fh - tongueH * 0.42f;
                        byte a1 = (byte)Math.Clamp(50f + lvl * 95f, 35f, 155f);
                        byte a2 = (byte)Math.Clamp(65f + lvl * 120f, 45f, 195f);

                        fds.FillEllipse(tx, ty, bandW * 1.15f, tongueH * 0.68f, Color.FromArgb(a1, 240, 58, 4));
                        fds.FillEllipse(tx, fh - tongueH * 0.22f, bandW * 0.72f, tongueH * 0.42f, Color.FromArgb(a2, 255, 170, 35));
                    }

                    // Volumetric billowing flame plumes (mapped to half-res)
                    for (int i = 0; i < MaxFlames; i++)
                    {
                        if (!_factive[i]) continue;
                        float lifeRatio = Math.Clamp(_flife[i] / _fmaxLife[i], 0f, 1f);
                        // Smooth fade-in at spawn, gradual fade-out at tip
                        float env = lifeRatio > 0.85f
                            ? (1f - lifeRatio) / 0.15f
                            : MathF.Pow(lifeRatio / 0.85f, 0.85f);

                        float x = _fx[i] * 0.5f;
                        float y = _fy[i] * 0.5f;
                        float rx = _fsize[i] * 0.5f * (0.45f + lifeRatio * 0.85f);
                        float ry = rx * (1.45f + (1f - lifeRatio) * 0.6f); // elongated upward flame tongue

                        Color col = FireColor(lifeRatio);
                        byte a = (byte)Math.Clamp(env * 125f, 0f, 185f);
                        fds.FillEllipse(x, y, rx, ry, Color.FromArgb(a, col.R, col.G, col.B));

                        // White-gold incandescent core near the base of young flames
                        if (lifeRatio > 0.52f)
                        {
                            float coreT = (lifeRatio - 0.52f) / 0.48f;
                            byte ca = (byte)Math.Clamp(coreT * env * 150f, 0f, 210f);
                            fds.FillEllipse(x, y + ry * 0.15f, rx * 0.48f, ry * 0.55f, Color.FromArgb(ca, 255, 240, 175));
                        }
                    }

                    fds.Blend = CanvasBlend.SourceOver;
                }

                // 2. Composite wide soft atmospheric fire blur + tighter hot-flame blur (additive)
                var dest = new Rect(0, 0, _width, _height);
                var src = new Rect(0, 0, _flameTarget.Size.Width, _flameTarget.Size.Height);

                ds.Blend = CanvasBlend.Add;
                if (_wideBlur != null)
                {
                    _wideBlur.BlurAmount = 14f + _smoothBass * 6f;
                    ds.DrawImage(_wideBlur, dest, src, 0.92f, CanvasImageInterpolation.Linear);
                }
                if (_coreBlur != null)
                {
                    _coreBlur.BlurAmount = 3.8f + _smoothMid * 2.2f;
                    ds.DrawImage(_coreBlur, dest, src, 0.88f, CanvasImageInterpolation.Linear);
                }
                ds.Blend = CanvasBlend.SourceOver;
            }

            // 3. Sharp glowing embers & flying spark streaks on top of the blurred blaze
            DrawEmbers(ds);
        }

        private void DrawEmbers(CanvasDrawingSession ds)
        {
            var stroke = AudioVisualizerBase.RoundCapStroke;
            for (int i = 0; i < MaxEmbers; i++)
            {
                if (!_eactive[i]) continue;
                float t = Math.Clamp(_elife[i] / _emaxLife[i], 0f, 1f);
                float flicker = 0.55f + 0.45f * MathF.Sin(_time * 18f + _ephase[i]);
                float alpha = t * flicker;
                if (alpha < 0.04f) continue;

                float x = _ex[i];
                float y = _ey[i];
                float sz = _esize[i] * (0.5f + 0.5f * t);

                // Short motion-blurred spark trail
                float tx = x - _evx[i] * 0.032f;
                float ty = y - _evy[i] * 0.032f;

                byte glowA = (byte)Math.Clamp(alpha * 75f, 0f, 120f);
                byte trailA = (byte)Math.Clamp(alpha * 165f, 0f, 220f);
                byte coreA = (byte)Math.Clamp(alpha * 255f, 0f, 255f);

                ds.FillCircle(x, y, sz * 3.2f, Color.FromArgb(glowA, 255, 110, 20));
                ds.DrawLine(tx, ty, x, y, Color.FromArgb(trailA, 255, 165, 45), MathF.Max(1.0f, sz * 0.85f), stroke);
                ds.FillCircle(x, y, sz, Color.FromArgb(coreA, 255, 235, 155));
            }
        }

        /// <summary>
        /// Authentic blackbody fire gradient: white-gold -> amber-yellow -> fiery orange -> deep crimson -> ember smoke.
        /// </summary>
        private static Color FireColor(float t)
        {
            t = Math.Clamp(t, 0f, 1f);
            if (t > 0.78f)
            {
                float f = (t - 0.78f) / 0.22f;
                return Color.FromArgb(255, 255, (byte)(205 + f * 50), (byte)(70 + f * 155));
            }
            if (t > 0.48f)
            {
                float f = (t - 0.48f) / 0.30f;
                return Color.FromArgb(255, 255, (byte)(75 + f * 130), (byte)(8 + f * 62));
            }
            if (t > 0.20f)
            {
                float f = (t - 0.20f) / 0.28f;
                return Color.FromArgb(255, (byte)(170 + f * 85), (byte)(14 + f * 61), 2);
            }
            float fEnd = t / 0.20f;
            return Color.FromArgb(255, (byte)(170 * fEnd), (byte)(14 * fEnd), 0);
        }

        public void ConfigurePipeline(PostProcessPipeline pipeline)
        {
            pipeline.Rotation = 0f;
            pipeline.SlideX = 0f;
            pipeline.SlideY = -0.005f;
            pipeline.FeedbackOpacity = 0.52f;
            pipeline.FeedbackZoom = 1.003f;
            pipeline.FeedbackDecay = 0.025f;
            pipeline.BloomEnabled = true;
            pipeline.BloomAmount = 0.42f;
            pipeline.BloomBlur = 10f;
            pipeline.BloomThreshold = 0.22f;
            pipeline.VignetteEnabled = true;
            pipeline.VignetteAmount = 0.25f;
        }
    }
}
