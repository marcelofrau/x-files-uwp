using System;
using System.Collections.Generic;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace XFiles.Visualizers
{
    public sealed class AudioVisualizerBase : UserControl
    {
        public static readonly CanvasStrokeStyle RoundCapStroke = new CanvasStrokeStyle
        {
            StartCap = CanvasCapStyle.Round,
            EndCap = CanvasCapStyle.Round
        };

        public static readonly CanvasStrokeStyle SquareCapStroke = new CanvasStrokeStyle
        {
            StartCap = CanvasCapStyle.Square,
            EndCap = CanvasCapStyle.Square
        };

        private readonly CanvasAnimatedControl _canvas;
        private readonly object _lock = new object();
        private readonly object _drawLock = new object();
        private readonly List<IAudioVisualizer> _pendingDispose = new List<IAudioVisualizer>();
        private IAudioVisualizer _visualizer;
        private Audio.AudioLevelService _service;
        private PostProcessPipeline _pipeline;
        private readonly Action<CanvasDrawingSession> _drawSceneAction;
        private float _elapsed;
        private bool _initialized;
        private float _cachedWidth;
        private float _cachedHeight;
        private bool _pendingResize;

        private float _bassLevel;
        private float _beatLevel;
        private int _gcLogCounter;
        private long _lastAllocBytes;

        private readonly float[] _bandBuffer = new float[AudioData.BandCount];
        private readonly float[] _peakBuffer = new float[AudioData.BandCount];
        private readonly float[] _magBuffer = new float[AudioData.FftBinCount];
        private readonly float[] _waveBuffer = new float[Audio.AudioLevelService.FftSize];

        public AudioVisualizerBase()
        {
            _canvas = new CanvasAnimatedControl
            {
                ClearColor = Windows.UI.Colors.Black,
                Paused = true
            };
            _drawSceneAction = OnDrawScene;

            _canvas.CreateResources += OnCanvasCreateResources;
            _canvas.Draw += OnCanvasDraw;
            _canvas.Update += OnCanvasUpdate;
            _canvas.SizeChanged += OnCanvasSizeChanged;
            Unloaded += OnUnloaded;

            Content = _canvas;
        }

        private void OnCanvasCreateResources(CanvasAnimatedControl sender, CanvasCreateResourcesEventArgs args)
        {
            // Device-lost or initial creation: force clean GPU resource re-init on next draw.
            lock (_lock)
            {
                _initialized = false;
            }
            Log.Dbg("AudioVisualizerBase.CreateResources: reason={Reason}", args.Reason);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            Deactivate();
            DrainPendingDispose();
            _pipeline?.Dispose();
            _pipeline = null;
        }

        private void OnDrawScene(CanvasDrawingSession sceneDs)
        {
            var vis = _activeDrawVis;
            if (vis != null)
            {
                vis.Draw(sceneDs);
            }
        }

        private IAudioVisualizer _activeDrawVis;

        /// <summary>
        /// Attach an audio service to feed data to the visualizer.
        /// </summary>
        public void AttachService(Audio.AudioLevelService service)
        {
            _service = service;
        }

        /// <summary>
        /// Detach the audio service (e.g. on stop or track change).
        /// </summary>
        public void DetachService()
        {
            _service = null;
        }

        /// <summary>
        /// Activate this visualizer with the given implementation.
        /// Actual device init is deferred to the first Draw call.
        /// </summary>
        public void Activate(IAudioVisualizer visualizer)
        {
            lock (_lock)
            {
                if (_visualizer != null)
                    _pendingDispose.Add(_visualizer);
                _visualizer = visualizer;
                _initialized = false;
                _pendingResize = true;
            }
            _canvas.Paused = false;
        }

        /// <summary>
        /// Deactivate the current visualizer. Disposal executes safely on the
        /// render thread (never racing an in-flight Draw/Update call).
        /// </summary>
        public void Deactivate()
        {
            lock (_lock)
            {
                if (_visualizer != null)
                {
                    _pendingDispose.Add(_visualizer);
                    _visualizer = null;
                }
                _initialized = false;
            }
            _canvas.Paused = true;
            DrainPendingDispose();
        }

        private void DrainPendingDispose()
        {
            List<IAudioVisualizer> toDispose = null;
            lock (_lock)
            {
                if (_pendingDispose.Count > 0)
                {
                    toDispose = new List<IAudioVisualizer>(_pendingDispose);
                    _pendingDispose.Clear();
                }
            }
            if (toDispose != null)
            {
                lock (_drawLock)
                {
                    foreach (var old in toDispose)
                    {
                        try { old.Dispose(); }
                        catch (Exception ex) { Log.Warn("AudioVisualizerBase: visualizer Dispose failed", ex); }
                    }
                }
            }
        }

        private void OnCanvasDraw(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
        {
            DrainPendingDispose();

            IAudioVisualizer vis;
            bool needInit;
            bool needResize;
            float w, h;
            lock (_lock)
            {
                vis = _visualizer;
                needInit = !_initialized;
                needResize = _pendingResize;
                _pendingResize = false;
                w = _cachedWidth;
                h = _cachedHeight;
            }

            if (vis == null)
            {
                lock (_drawLock)
                {
                    if (_pipeline != null)
                    {
                        _pipeline.Dispose();
                        _pipeline = null;
                    }
                }
                return;
            }

            lock (_drawLock)
            {
                // Re-check visualizer after acquiring draw lock in case Deactivate raced us
                lock (_lock)
                {
                    if (!ReferenceEquals(_visualizer, vis)) return;
                }

                try
                {
                    float dpi = args.DrawingSession.Dpi > 0f ? args.DrawingSession.Dpi : 96f;

                    if (needInit)
                    {
                        vis.Initialize(args.DrawingSession.Device);

                        _pipeline?.Dispose();
                        _pipeline = new PostProcessPipeline();
                        _pipeline.Initialize(args.DrawingSession.Device, dpi);

                        if (w > 0 && h > 0)
                        {
                            vis.Resize(w, h);
                            _pipeline.Resize(w, h, dpi);
                        }

                        lock (_lock)
                        {
                            if (ReferenceEquals(_visualizer, vis))
                                _initialized = true;
                        }
                    }
                    else if (needResize && w > 0 && h > 0)
                    {
                        vis.Resize(w, h);
                        _pipeline?.Resize(w, h, dpi);
                    }

                    _gcLogCounter++;
                    if (_gcLogCounter % 60 == 0)
                    {
                        long now = GC.GetAllocatedBytesForCurrentThread();
                        long delta = now - _lastAllocBytes;
                        _lastAllocBytes = now;
                        int tid = Environment.CurrentManagedThreadId;
                        Log.Verb("VIS-ALLOC[TID={Tid}]: allocRate={Rate}KB/s perFrame={Frame}B totalThread={Thread}KB heap={Heap}KB",
                            tid, delta / 1024, delta / 60, now / 1024, GC.GetTotalMemory(false) / 1024);
                        _gcLogCounter = 0;
                    }

                    var ds = args.DrawingSession;
                    _activeDrawVis = vis;
                    try
                    {
                        if (_pipeline != null)
                        {
                            vis.ConfigurePipeline(_pipeline);
                            _pipeline.Draw(ds, _drawSceneAction, _bassLevel, _beatLevel);
                        }
                        else
                        {
                            vis.Draw(ds);
                        }
                    }
                    finally
                    {
                        _activeDrawVis = null;
                    }
                }
                catch (Exception ex)
                {
                    Log.Err("AudioVisualizerBase.OnCanvasDraw", ex);
                }
            }
        }

        private void OnCanvasUpdate(ICanvasAnimatedControl sender, CanvasAnimatedUpdateEventArgs args)
        {
            _elapsed += (float)args.Timing.ElapsedTime.TotalSeconds;

            IAudioVisualizer vis;
            bool isInit;
            lock (_lock)
            {
                vis = _visualizer;
                isInit = _initialized;
            }

            if (vis == null || !isInit) return;

            try
            {
                if (_service != null && _service.IsAnalyzing)
                {
                    var data = AudioData.FromService(_service, _elapsed, _bandBuffer, _peakBuffer, _magBuffer, _waveBuffer);
                    vis.Update(data, args.Timing.ElapsedTime);

                    // Cache bass/beat for pipeline
                    float bass = 0;
                    for (int i = 0; i < 6; i++) bass += data.BandLevels[i];
                    _bassLevel = Math.Min(1f, bass / 6f);
                    _beatLevel = data.Beat;
                }
            }
            catch (Exception ex)
            {
                Log.Err("AudioVisualizerBase.OnCanvasUpdate", ex);
            }
        }

        private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e)
        {
            lock (_lock)
            {
                _cachedWidth = (float)e.NewSize.Width;
                _cachedHeight = (float)e.NewSize.Height;
                _pendingResize = true;
            }
        }
    }
}
