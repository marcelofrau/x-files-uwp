using System;
using System.Threading.Tasks;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.MediaProperties;
using Windows.Media.Render;

namespace XFiles.Audio
{
    public enum UiSoundKind
    {
        Tick = 0,     // D-pad / stick focus movement (ultra-soft short tap)
        Confirm = 1,  // A button / confirm (soft warm chime-click)
        Back = 2,     // B button / cancel (gentle descending muted tap)
        Switch = 3    // LB/RB / Y / X / View / Menu (crisp-soft toggle tick)
    }

    /// <summary>
    /// Ultra-low-latency synthesized UI feedback sounds via a dedicated AudioGraph
    /// (AudioFrameInputNode -> AudioDeviceOutputNode). Uses Xbox-safe GameMedia +
    /// SystemDefault quantum settings matching AudioLevelService, polyphonic 8-voice
    /// mixing, zero external assets, and gentle velvety waveforms.
    /// </summary>
    public sealed class UiSoundService : IDisposable
    {
        public static UiSoundService Instance { get; } = new UiSoundService();

        private const int MaxVoices = 8;
        private const int DebounceMs = 26;

        private struct Voice
        {
            public bool Active;
            public int SoundIndex;
            public int SamplePos;
            public float Gain;
        }

        private readonly object _lock = new object();
        private readonly Voice[] _voices = new Voice[MaxVoices];
        private readonly long[] _lastPlayTicks = new long[4];
        private readonly float[][] _clips = new float[4][];

        private AudioGraph _graph;
        private AudioFrameInputNode _inputNode;
        private AudioDeviceOutputNode _outputNode;
        private int _sampleRate = 48000;
        private int _channels = 2;
        private volatile bool _ready;
        private bool _initializing;
        private bool _disposed;

        /// <summary>Global enable toggle for UI tactile sounds.</summary>
        public bool IsEnabled { get; set; } = true;

        private UiSoundService()
        {
            SynthesizeClips(_sampleRate);
        }

        public async Task InitializeAsync()
        {
            if (_ready || _initializing || _disposed) return;
            _initializing = true;

            try
            {
                // Match AudioLevelService's proven Xbox-safe AudioGraph configuration:
                // GameMedia + SystemDefault quantum (LowestLatency + SoundEffects triggers
                // cross-partition section access errors on Xbox OS).
                var settings = new AudioGraphSettings(AudioRenderCategory.GameMedia)
                {
                    QuantumSizeSelectionMode = QuantumSizeSelectionMode.SystemDefault
                };

                var createRes = await AudioGraph.CreateAsync(settings);
                if (createRes.Status != AudioGraphCreationStatus.Success)
                {
                    Log.Warn("UiSoundService: AudioGraph.CreateAsync failed ({Status})", createRes.Status);
                    return;
                }

                var graph = createRes.Graph;
                var outRes = await graph.CreateDeviceOutputNodeAsync();
                if (outRes.Status != AudioDeviceNodeCreationStatus.Success)
                {
                    Log.Warn("UiSoundService: CreateDeviceOutputNodeAsync failed ({Status})", outRes.Status);
                    graph.Dispose();
                    return;
                }

                var graphProps = graph.EncodingProperties;
                int rate = graphProps.SampleRate > 0 ? (int)graphProps.SampleRate : 48000;
                int ch = graphProps.ChannelCount > 0 ? (int)graphProps.ChannelCount : 2;
                _sampleRate = rate;
                _channels = ch;
                SynthesizeClips(rate);

                var inProps = AudioEncodingProperties.CreatePcm((uint)rate, (uint)ch, 32);
                inProps.Subtype = MediaEncodingSubtypes.Float;
                var inputNode = graph.CreateFrameInputNode(inProps);
                inputNode.QuantumStarted += OnQuantumStarted;
                inputNode.AddOutgoingConnection(outRes.DeviceOutputNode);
                graph.UnrecoverableErrorOccurred += OnUnrecoverableError;

                _graph = graph;
                _outputNode = outRes.DeviceOutputNode;
                _inputNode = inputNode;

                _graph.Start();
                _ready = true;
                Log.Info("UiSoundService: initialized (AudioGraph {Rate}Hz {Ch}ch, quantum={Q})",
                    rate, ch, _graph.SamplesPerQuantum);
            }
            catch (Exception ex)
            {
                Log.Warn("UiSoundService: initialization failed (UI sounds disabled): {Msg}", ex.Message);
            }
            finally
            {
                _initializing = false;
            }
        }

        private void OnUnrecoverableError(AudioGraph sender, AudioGraphUnrecoverableErrorOccurredEventArgs args)
        {
            Log.Warn("UiSoundService: AudioGraph unrecoverable error ({Err}) — disabling UI sounds", args.Error);
            _ready = false;
        }

        /// <summary>
        /// Enqueues a subtle tactile sound without blocking the UI thread.
        /// GainMultiplier allows gentle ducking (e.g. 0.45f while fullscreen media plays).
        /// </summary>
        public void Play(UiSoundKind kind, float gainMultiplier = 1f)
        {
            if (!_ready || !IsEnabled || _disposed || gainMultiplier <= 0.01f) return;

            int idx = (int)kind;
            if (idx < 0 || idx >= _clips.Length) return;

            long nowMs = Environment.TickCount;
            lock (_lock)
            {
                if (unchecked(nowMs - _lastPlayTicks[idx]) < DebounceMs) return;
                _lastPlayTicks[idx] = nowMs;

                int slot = -1;
                int oldestPos = -1;
                int oldestSlot = 0;
                for (int i = 0; i < MaxVoices; i++)
                {
                    if (!_voices[i].Active) { slot = i; break; }
                    if (_voices[i].SamplePos > oldestPos)
                    {
                        oldestPos = _voices[i].SamplePos;
                        oldestSlot = i;
                    }
                }
                if (slot < 0) slot = oldestSlot;

                _voices[slot] = new Voice
                {
                    Active = true,
                    SoundIndex = idx,
                    SamplePos = 0,
                    Gain = Math.Clamp(gainMultiplier, 0f, 1.2f)
                };
            }
        }

        private unsafe void OnQuantumStarted(AudioFrameInputNode sender, FrameInputNodeQuantumStartedEventArgs args)
        {
            try
            {
                uint requiredSamples = (uint)args.RequiredSamples;
                if (requiredSamples == 0 || !_ready) return;

                bool anyActive = false;
                lock (_lock)
                {
                    for (int i = 0; i < MaxVoices; i++)
                    {
                        if (_voices[i].Active) { anyActive = true; break; }
                    }
                }
                if (!anyActive) return;

                int ch = _channels;
                uint byteSize = requiredSamples * (uint)ch * sizeof(float);
                var frame = new AudioFrame(byteSize);
                using (var buffer = frame.LockBuffer(AudioBufferAccessMode.Write))
                using (var reference = buffer.CreateReference())
                {
                    ((IMemoryBufferByteAccess)reference).GetBuffer(out byte* rawPtr, out uint cap);
                    float* dst = (float*)rawPtr;
                    int frames = (int)Math.Min(requiredSamples, cap / (uint)(ch * sizeof(float)));
                    int totalFloats = frames * ch;

                    for (int i = 0; i < totalFloats; i++) dst[i] = 0f;

                    lock (_lock)
                    {
                        for (int v = 0; v < MaxVoices; v++)
                        {
                            if (!_voices[v].Active) continue;
                            float[] clip = _clips[_voices[v].SoundIndex];
                            int pos = _voices[v].SamplePos;
                            float gain = _voices[v].Gain;
                            int remain = clip.Length - pos;
                            int count = Math.Min(frames, remain);

                            for (int s = 0; s < count; s++)
                            {
                                float sample = clip[pos + s] * gain;
                                int o = s * ch;
                                for (int c = 0; c < ch; c++) dst[o + c] += sample;
                            }

                            pos += count;
                            if (pos >= clip.Length)
                                _voices[v].Active = false;
                            else
                                _voices[v].SamplePos = pos;
                        }
                    }

                    for (int i = 0; i < totalFloats; i++)
                    {
                        float x = dst[i];
                        if (x > 0.35f) dst[i] = 0.35f;
                        else if (x < -0.35f) dst[i] = -0.35f;
                    }
                }

                sender.AddFrame(frame);
            }
            catch (Exception ex)
            {
                Log.Warn("UiSoundService.OnQuantumStarted: {Msg}", ex.Message);
                _ready = false;
            }
        }

        private void SynthesizeClips(int sampleRate)
        {
            _clips[(int)UiSoundKind.Tick] = BuildTone(
                sampleRate, durationMs: 18f, fStart: 680f, fEnd: 490f, harmonic2: 0.14f,
                attackMs: 1.8f, decayRate: 220f, amplitude: 0.055f);

            _clips[(int)UiSoundKind.Confirm] = BuildTone(
                sampleRate, durationMs: 34f, fStart: 620f, fEnd: 780f, harmonic2: 0.20f,
                attackMs: 2.0f, decayRate: 115f, amplitude: 0.070f);

            _clips[(int)UiSoundKind.Back] = BuildTone(
                sampleRate, durationMs: 30f, fStart: 520f, fEnd: 380f, harmonic2: 0.10f,
                attackMs: 2.0f, decayRate: 125f, amplitude: 0.062f);

            _clips[(int)UiSoundKind.Switch] = BuildTone(
                sampleRate, durationMs: 24f, fStart: 840f, fEnd: 690f, harmonic2: 0.18f,
                attackMs: 1.5f, decayRate: 165f, amplitude: 0.058f);
        }

        private static float[] BuildTone(
            int sampleRate, float durationMs, float fStart, float fEnd, float harmonic2,
            float attackMs, float decayRate, float amplitude)
        {
            int len = Math.Max(1, (int)(sampleRate * durationMs / 1000f));
            var buf = new float[len];
            float phase = 0f;
            float invRate = 1f / sampleRate;
            float attackSec = attackMs / 1000f;
            float durSec = durationMs / 1000f;

            for (int i = 0; i < len; i++)
            {
                float t = i * invRate;
                float u = t / durSec;
                float freq = fStart + (fEnd - fStart) * u;
                phase += 2f * MathF.PI * freq * invRate;

                float attack = t < attackSec ? 0.5f * (1f - MathF.Cos(MathF.PI * (t / attackSec))) : 1f;
                float decay = MathF.Exp(-decayRate * Math.Max(0f, t - attackSec * 0.5f));
                float tail = u > 0.85f ? (1f - u) / 0.15f : 1f;

                float wave = MathF.Sin(phase) + harmonic2 * MathF.Sin(phase * 2f);
                buf[i] = wave * attack * decay * tail * amplitude;
            }
            return buf;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _ready = false;
            try
            {
                if (_inputNode != null) _inputNode.QuantumStarted -= OnQuantumStarted;
                if (_graph != null) _graph.UnrecoverableErrorOccurred -= OnUnrecoverableError;
                _graph?.Stop();
                _inputNode?.Dispose();
                _outputNode?.Dispose();
                _graph?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warn("UiSoundService.Dispose: {Msg}", ex.Message);
            }
            _inputNode = null;
            _outputNode = null;
            _graph = null;
        }
    }
}
