using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Storage;
using Windows.Storage.Streams;

namespace XFiles.Audio
{
    public sealed class AudioLevelService : IDisposable
    {
        public static AudioLevelService Instance { get; } = new AudioLevelService();
        public const int BandCount = 26;
        public const int FftSize = 2048;
        public int QuantumSkipN { get; set; } = 1; // process every Nth quantum callback

        private AudioGraph _graph;
        private AudioFileInputNode _fileInputNode;
        private MediaSourceAudioInputNode _mediaSourceNode;
        private AudioDeviceOutputNode _deviceOutputNode;
        private AudioFrameOutputNode _frameOutputNode;
        private FileStream _activeFileStream;
        private IRandomAccessStream _activeRandomStream;
        private MediaSource _activeMediaSource;
        private int _channels;
        private int _sampleRate;

#if AUDIO_ANALYSIS
        private readonly float[] _fftReal = new float[FftSize];
        private readonly float[] _fftImag = new float[FftSize];
        private readonly float[] _windowedBuffer = new float[FftSize];
        private readonly float[] _magnitudes = new float[FftSize / 2];
        private readonly float[] _bandDb = new float[BandCount];
        private readonly float[] _bandLevels = new float[BandCount];
        private readonly float[] _bandPeaks = new float[BandCount];
        private readonly float[] _bandPeakHoldTimers = new float[BandCount];
        private readonly int[] _bandBinStart = new int[BandCount];
        private readonly int[] _bandBinEnd = new int[BandCount];

        // Waveform: time-domain samples for visualizers
        private readonly float[] _waveformBuffer = new float[FftSize];
        private int _waveformCount;

        // Beat detector
        private float _beat;
        private float _beatDecay = 0.92f;
        private float _energyHistory;
        private float _energyInstant;
        private const float BeatThreshold = 1.5f;
        private const float BeatEnergySmoothing = 0.05f;

        // Background FFT worker — keeps heavy work off the AudioGraph quantum thread
        private readonly object _frameSwapLock = new object();
        private float[] _frameWriteBuffer = new float[FftSize];
        private float[] _frameReadBuffer = new float[FftSize];
        private int _frameWriteCount;
        private volatile bool _frameReady;
        private volatile bool _fftRunning;
        private Thread _fftWorker;
        private ManualResetEventSlim _fftSignal = new ManualResetEventSlim(false);
#else
        private readonly float[] _bandLevels = new float[BandCount];
        private readonly float[] _bandPeaks = new float[BandCount];
#endif

        private bool _isAnalyzing;
        private int _isProcessing;
        private int _quantumSkipCount;

        private int _swapRequest;
        private float _decayFactor = 0.85f;
        private float _peakHoldDuration = 1.5f;
        private float _peakDecayFactor = 0.92f;
        private int _quantumLogCounter;
        private bool _firstBandDataLogged;
        private bool _quantumTidLogged;
        private string _currentFilePath;

        private CancellationTokenSource _driftCts;
        private long _driftStartTicks;
        private TimeSpan _driftStartPos;
        private int _driftWarnCount;

        private int _silenceRunQuantums;
        private int _silenceRunStartQuantum;
        private long _silenceGapTotal;

#if AUDIO_ANALYSIS
        public float[] BandLevels => _bandLevels;
        public float[] BandPeaks => _bandPeaks;
        public float[] Magnitudes => _magnitudes;
        public float[] Waveform => _waveformBuffer;
        public int WaveformCount => _waveformCount;
        public float Beat => _beat;
        public bool IsAnalyzing => _isAnalyzing;
#else
        public float[] BandLevels => _bandLevels;
        public float[] BandPeaks => _bandPeaks;
        public float[] Magnitudes => System.Array.Empty<float>();
        public float[] Waveform => System.Array.Empty<float>();
        public int WaveformCount => 0;
        public float Beat => 0f;
        public bool IsAnalyzing => false;
#endif

        private bool _isGraphRunning;
        private bool _remoteStreamNode;
        private int _loadGeneration;
        public bool IsPlaying => _isGraphRunning;
        public string CurrentFilePath => _currentFilePath;
        public bool IsFileLoaded => _fileInputNode != null || _mediaSourceNode != null;
        public bool IsGraphLive => _graph != null;

        public TimeSpan Position
        {
            get
            {
                var ms = _mediaSourceNode;
                if (ms != null) return ms.Position;
                var fn = _fileInputNode;
                return fn?.Position ?? TimeSpan.Zero;
            }
        }

        public TimeSpan Duration
        {
            get
            {
                var ms = _mediaSourceNode;
                if (ms != null) return ms.Duration;
                var fn = _fileInputNode;
                return fn?.Duration ?? TimeSpan.Zero;
            }
        }

        public event EventHandler MediaOpened;
        public event EventHandler MediaEnded;
        public event EventHandler MediaFailed;

        private AudioLevelService()
        {
#if AUDIO_ANALYSIS
            InitBandMappings(48000);
#endif
        }

#if AUDIO_ANALYSIS
        private void InitBandMappings(int sampleRate)
        {
            double minFreq = 40.0;
            double maxFreq = 20000.0;
            double binWidth = (double)sampleRate / FftSize;

            for (int i = 0; i < BandCount; i++)
            {
                double t = (double)i / (BandCount - 1);
                double lowFreq = minFreq * Math.Pow(maxFreq / minFreq, t);
                double highFreq;
                if (i < BandCount - 1)
                {
                    double nextT = (double)(i + 1) / (BandCount - 1);
                    highFreq = minFreq * Math.Pow(maxFreq / minFreq, nextT);
                }
                else
                {
                    highFreq = maxFreq;
                }

                _bandBinStart[i] = Math.Max(1, (int)(lowFreq / binWidth));
                _bandBinEnd[i] = Math.Min(FftSize / 2 - 1, (int)(highFreq / binWidth));

                if (_bandBinEnd[i] < _bandBinStart[i])
                    _bandBinEnd[i] = _bandBinStart[i];
            }
        }
#endif

        public async Task LoadAndPlay(string filePath, bool forceStream = false)
        {
            await LoadInternal(filePath, createDeviceOutput: true, forceStream: forceStream);
        }

        /// <summary>
        /// Plays a remote (network) stream directly through the graph — no local
        /// file is involved. The caller supplies a blocking IRandomAccessStream
        /// (e.g. RemoteStream over an SMB read) whose reads pull data on demand,
        /// so playback starts as soon as the first bytes arrive.
        /// </summary>
        public async Task PlayRemoteStreamAsync(IRandomAccessStream stream, string mimeType, bool autoPlay = true,
            bool reuseGraph = false)
        {
            int request = Interlocked.Increment(ref _swapRequest);
            var elapsed = Stopwatch.StartNew();
            Log.Dbg("AudioLevelService.PlayRemoteStreamAsync: requesting _loadLock autoPlay={AutoPlay}", autoPlay);
            await _loadLock.WaitAsync();
            Log.Dbg("AudioLevelService.PlayRemoteStreamAsync: acquired _loadLock");
            try
            {
                if (request != _swapRequest)
                {
                    DisposeSwapResource(stream);
                    return;
                }
                await LoadRemoteStreamCore(stream, mimeType, autoPlay, reuseGraph, request);
                if (request == _swapRequest)
                    Log.Info("AudioLevelService: remote source ready in {Elapsed}ms (playing={Playing})",
                        elapsed.ElapsedMilliseconds, IsPlaying);
            }
            finally
            {
                _loadLock.Release();
                Log.Dbg("AudioLevelService.PlayRemoteStreamAsync: released _loadLock");
            }
        }

        private async Task LoadRemoteStreamCore(IRandomAccessStream stream, string mimeType, bool autoPlay,
            bool reuseGraph, int request)
        {
            if (!reuseGraph && _graph != null)
                StopCore();
            int gen = _loadGeneration;
            bool IsCurrent() => gen == _loadGeneration && request == _swapRequest;
            Log.Info("AudioLevelService: playing remote stream mime={Mime} autoPlay={AutoPlay} gen={Gen}", mimeType, autoPlay, gen);

            MediaSource mediaSource = null;
            try
            {
                Log.Dbg("AudioLevelService: MediaSource.CreateFromStream start (offloaded to thread pool)");
                mediaSource = await Task.Run(() => MediaSource.CreateFromStream(stream, mimeType));
                Log.Dbg("AudioLevelService: MediaSource.CreateFromStream done");

                if (!IsCurrent())
                {
                    Log.Dbg("AudioLevelService: gen changed after CreateFromStream ({Old}→{New}), aborting", gen, _loadGeneration);
                    try { mediaSource?.Dispose(); } catch { }
                    try { stream.Dispose(); } catch { }
                    return;
                }
                Log.Dbg("AudioLevelService: CreateGraphCommon start");
                if (_graph == null && !await CreateGraphCommon(true))
                {
                    DisposeSwapResource(mediaSource);
                    DisposeSwapResource(stream);
                    return;
                }
                Log.Dbg("AudioLevelService: CreateGraphCommon done");

                if (!IsCurrent())
                {
                    Log.Dbg("AudioLevelService: gen changed after CreateGraph ({Old}→{New}), aborting", gen, _loadGeneration);
                    try { mediaSource?.Dispose(); } catch { }
                    try { stream.Dispose(); } catch { }
                    return;
                }
                Log.Dbg("AudioLevelService: CreateMediaSourceAudioInputNode start");
                var nodeResult = await _graph.CreateMediaSourceAudioInputNodeAsync(mediaSource);
                Log.Dbg("AudioLevelService: CreateMediaSourceAudioInputNode done status={Status}", nodeResult.Status);
                if (!IsCurrent())
                {
                    DisposeSwapResource(nodeResult.Node);
                    DisposeSwapResource(mediaSource);
                    DisposeSwapResource(stream);
                    return;
                }
                if (nodeResult.Status != MediaSourceAudioInputNodeCreationStatus.Success)
                {
                    Log.Warn("AudioLevelService: remote MediaSourceAudioInputNode failed: {Status}", nodeResult.Status);
                    try { mediaSource?.Dispose(); } catch { }
                    try { stream.Dispose(); } catch { }
                    MediaFailed?.Invoke(this, EventArgs.Empty);
                    StopCore();
                    return;
                }

                ReleaseTrackNodes();
                _currentFilePath = "(network stream)";
                _activeMediaSource = mediaSource;
                _activeRandomStream = stream;
                _mediaSourceNode = nodeResult.Node;
                _mediaSourceNode.AddOutgoingConnection(_deviceOutputNode);
                _mediaSourceNode.AddOutgoingConnection(_frameOutputNode);

                _quantumLogCounter = 0;
                _remoteStreamNode = true;

                if (autoPlay)
                {
                    Log.Info("AudioLevelService: remote stream loaded dur={Dur:F1}s — starting playback",
                        _mediaSourceNode.Duration.TotalSeconds);

                    _mediaSourceNode.Start();
                    _isAnalyzing = true;
                    Log.Info("AudioLevelService: IsAnalyzing=true (remote stream)");

                    if (!_isGraphRunning) _graph.Start();
                    _isGraphRunning = true;
                    StartDriftMonitor();
                    MediaOpened?.Invoke(this, EventArgs.Empty);
                }
                else
                {
                    // Load-only (inline preview): the graph and source node are
                    // prepared but not started — playback begins on TogglePlayPause.
                    _isGraphRunning = false;
                    Log.Info("AudioLevelService: remote stream prepared (load-only) dur={Dur:F1}s",
                        _mediaSourceNode.Duration.TotalSeconds);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("AudioLevelService: PlayRemoteStream failed", ex);
                if (!ReferenceEquals(_activeMediaSource, mediaSource))
                    try { mediaSource?.Dispose(); } catch { }
                if (!ReferenceEquals(_activeRandomStream, stream))
                    try { stream.Dispose(); } catch { }
                if (!IsCurrent()) return;
                MediaFailed?.Invoke(this, EventArgs.Empty);
                StopCore();
            }
        }

        public async Task StartAnalysis(string filePath)
        {
            await LoadInternal(filePath, createDeviceOutput: false);
        }

        private readonly SemaphoreSlim _loadLock = new SemaphoreSlim(1, 1);
        private string _pendingLoadPath;
        private bool _pendingCreateDeviceOutput;
        private bool _pendingForceStream;

        private async Task LoadInternal(string filePath, bool createDeviceOutput, bool forceStream = false)
        {
            if (!await _loadLock.WaitAsync(0))
            {
                Log.Info("AudioLevelService: load already in progress, queuing {Path}", filePath);
                _pendingLoadPath = filePath;
                _pendingCreateDeviceOutput = createDeviceOutput;
                _pendingForceStream = forceStream;
                return;
            }

            try
            {
                await LoadInternalCore(filePath, createDeviceOutput, forceStream);
            }
            finally
            {
                _loadLock.Release();

                if (_pendingLoadPath != null)
                {
                    var pending = _pendingLoadPath;
                    var pendingDevice = _pendingCreateDeviceOutput;
                    var pendingStream = _pendingForceStream;
                    _pendingLoadPath = null;
                    _ = LoadInternal(pending, pendingDevice, pendingStream);
                }
            }
        }

        private async Task LoadInternalCore(string filePath, bool createDeviceOutput, bool forceStream = false)
        {
            if (_graph != null)
                StopCore();
            int generation = _loadGeneration;
            _currentFilePath = filePath;
            Log.Info("AudioLevelService: loading {Path}", filePath);

            if (forceStream)
            {
                Log.Info("AudioLevelService: forceStream requested — using stream via MediaSourceAudioInputNode");
                await LoadViaStream(filePath, createDeviceOutput, mimeType: "audio/wav");
                return;
            }

            StorageFile storageFile = null;

            try
            {
                storageFile = await StorageFile.GetFileFromPathAsync(filePath);
                Log.Info("AudioLevelService: StorageFile acquired via GetFileFromPathAsync");
            }
            catch (Exception ex)
            {
                Log.Warn("AudioLevelService: GetFileFromPathAsync failed", ex);
            }
            if (generation != _loadGeneration) return;

            if (storageFile == null)
            {
                try
                {
                    var dir = Path.GetDirectoryName(filePath);
                    var fileName = Path.GetFileName(filePath);
                    var folder = await StorageFolder.GetFolderFromPathAsync(dir);
                    storageFile = await folder.GetFileAsync(fileName);
                    Log.Info("AudioLevelService: StorageFile acquired via folder+GetFileAsync");
                }
                catch (Exception ex)
                {
                    Log.Warn("AudioLevelService: folder+GetFileAsync failed", ex);
                }
            }

            if (generation != _loadGeneration) return;
            if (storageFile != null)
            {
                await LoadViaStorageFile(storageFile, createDeviceOutput);
            }
            else
            {
                Log.Info("AudioLevelService: no StorageFile — falling back to stream via MediaSourceAudioInputNode");
                await LoadViaStream(filePath, createDeviceOutput);
            }
        }

        private async Task<bool> CreateGraphCommon(bool createDeviceOutput)
        {
            int generation = _loadGeneration;
            var settings = new AudioGraphSettings(Windows.Media.Render.AudioRenderCategory.GameMedia);
            settings.DesiredSamplesPerQuantum = 4800;
            var graphResult = await AudioGraph.CreateAsync(settings);
            if (graphResult.Status != AudioGraphCreationStatus.Success)
            {
                throw new Exception($"AudioGraph creation failed: {graphResult.Status}");
            }

            var localGraph = graphResult.Graph;
            _channels = (int)localGraph.EncodingProperties.ChannelCount;
            _sampleRate = (int)localGraph.EncodingProperties.SampleRate;
#if AUDIO_ANALYSIS
            InitBandMappings(_sampleRate);
#endif

            Log.Info("AudioLevelService: graph enc={Enc} rate={Rate} ch={Ch} quantum={QuantumMs:F1}ms desiredSamples={Desired}",
                localGraph.EncodingProperties.Subtype, _sampleRate, _channels,
                4800.0 / _sampleRate * 1000.0, 4800);

            var deviceResult = await localGraph.CreateDeviceOutputNodeAsync();
            if (deviceResult.Status != AudioDeviceNodeCreationStatus.Success)
            {
                localGraph.Dispose();
                throw new Exception($"Device output node failed: {deviceResult.Status}");
            }
            // Apply persisted media volume
            var deviceNode = deviceResult.DeviceOutputNode;
            try
            {
                int vol = await Settings.XFilesSettings.GetMediaVolumeAsync();
                deviceNode.OutgoingGain = vol / 100.0;
            }
            catch (Exception ex) { Log.Warn("AudioLevelService: could not read media volume", ex); }

            if (generation != _loadGeneration)
            {
                deviceNode.Dispose();
                localGraph.Dispose();
                return false;
            }
            _deviceOutputNode = deviceNode;

            if (createDeviceOutput)
            {
                Log.Info("AudioLevelService: playback mode (device output connected)");
            }
            else
            {
                Log.Info("AudioLevelService: analysis mode (device output for clock only)");
            }

            _frameOutputNode = localGraph.CreateFrameOutputNode();
            localGraph.QuantumStarted += OnQuantumStarted;
            _graph = localGraph;
#if AUDIO_ANALYSIS
            StartFftWorker();
#endif
            return true;
        }

        private async Task LoadViaStorageFile(StorageFile storageFile, bool createDeviceOutput)
        {
            int generation = _loadGeneration;
            int request = _swapRequest;
            try
            {
                if (!await CreateGraphCommon(createDeviceOutput)) return;

                var fileResult = await _graph.CreateFileInputNodeAsync(storageFile);
                if (generation != _loadGeneration || request != _swapRequest)
                {
                    fileResult.FileInputNode?.Dispose();
                    return;
                }
                if (fileResult.Status != AudioFileNodeCreationStatus.Success)
                {
                    Log.Warn("AudioLevelService: file node failed: {Status}", fileResult.Status);
                    MediaFailed?.Invoke(this, EventArgs.Empty);
                    StopCore();
                    return;
                }

                _fileInputNode = fileResult.FileInputNode;
                _fileInputNode.FileCompleted += OnFileCompleted;

                if (createDeviceOutput)
                    _fileInputNode.AddOutgoingConnection(_deviceOutputNode);
                _fileInputNode.AddOutgoingConnection(_frameOutputNode);

                _quantumLogCounter = 0;

                Log.Info("AudioLevelService: file loaded dur={Dur:F1}s — starting playback",
                    _fileInputNode.Duration.TotalSeconds);

                _fileInputNode.Start();

                _isAnalyzing = true;
                Log.Info("AudioLevelService: IsAnalyzing=true (LoadViaStorageFile)");
                _graph.Start();
                _isGraphRunning = true;
                StartDriftMonitor();
                MediaOpened?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                Log.Warn("AudioLevelService: LoadViaStorageFile failed", ex);
                if (generation != _loadGeneration || request != _swapRequest) return;
                MediaFailed?.Invoke(this, EventArgs.Empty);
                StopCore();
            }
        }

        private async Task LoadViaStream(string filePath, bool createDeviceOutput, string mimeType = null)
        {
            mimeType = mimeType ?? AudioFormatMimeType(filePath);
            int generation = _loadGeneration;
            int request = _swapRequest;
            FileStream fileStream = null;
            IRandomAccessStream stream = null;
            MediaSource mediaSource = null;
            try
            {
                // A streaming chiptune render may still be writing "{path}.tmp" — open
                // whichever exists (the renderer renames .tmp -> final on completion).
                filePath = XFiles.Audio.RetroAudioPlayer.ResolveChiptuneWavPath(filePath);
                fileStream = new FileStream(filePath,
                    FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Write | FileShare.Delete,
                    bufferSize: 1048576, useAsync: true);

                stream = fileStream.AsRandomAccessStream();
                mediaSource = MediaSource.CreateFromStream(stream, mimeType);

                Log.Info("AudioLevelService: stream path mime={Mime} size={Size}MB",
                    mimeType, fileStream.Length / (1024.0 * 1024.0));

                if (!await CreateGraphCommon(createDeviceOutput))
                {
                    mediaSource.Dispose();
                    stream.Dispose();
                    fileStream.Dispose();
                    return;
                }

                int wavRate = LogWavHeader(filePath);
                if (wavRate > 0 && wavRate != _sampleRate)
                {
                    Log.Warn("AudioLevelService: WAV rate {WavRate} != graph device rate {GraphRate} — in-graph resample (glitch risk on Xbox)",
                        wavRate, _sampleRate);
                }

                var nodeResult = await _graph.CreateMediaSourceAudioInputNodeAsync(mediaSource);
                if (generation != _loadGeneration || request != _swapRequest)
                {
                    nodeResult.Node?.Dispose();
                    mediaSource.Dispose();
                    stream.Dispose();
                    fileStream.Dispose();
                    return;
                }
                if (nodeResult.Status != MediaSourceAudioInputNodeCreationStatus.Success)
                {
                    Log.Warn("AudioLevelService: MediaSourceAudioInputNode failed: {Status}", nodeResult.Status);
                    try { mediaSource.Dispose(); } catch { }
                    try { stream.Dispose(); } catch { }
                    try { fileStream.Dispose(); } catch { }
                    MediaFailed?.Invoke(this, EventArgs.Empty);
                    StopCore();
                    return;
                }

                _activeMediaSource = mediaSource;
                _activeRandomStream = stream;
                _activeFileStream = fileStream;
                _mediaSourceNode = nodeResult.Node;

                if (createDeviceOutput)
                    _mediaSourceNode.AddOutgoingConnection(_deviceOutputNode);
                _mediaSourceNode.AddOutgoingConnection(_frameOutputNode);

                _quantumLogCounter = 0;

                Log.Info("AudioLevelService: stream loaded dur={Dur:F1}s — starting playback",
                    _mediaSourceNode.Duration.TotalSeconds);

                _mediaSourceNode.Start();

                _isAnalyzing = true;
                Log.Info("AudioLevelService: IsAnalyzing=true (LoadViaStream)");
                _graph.Start();
                _isGraphRunning = true;
                StartDriftMonitor();
                MediaOpened?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                Log.Warn("AudioLevelService: LoadViaStream failed", ex);
                if (!ReferenceEquals(_activeMediaSource, mediaSource)) try { mediaSource?.Dispose(); } catch { }
                if (!ReferenceEquals(_activeRandomStream, stream)) try { stream?.Dispose(); } catch { }
                if (!ReferenceEquals(_activeFileStream, fileStream)) try { fileStream?.Dispose(); } catch { }
                if (generation != _loadGeneration || request != _swapRequest) return;
                MediaFailed?.Invoke(this, EventArgs.Empty);
                StopCore();
            }
        }

        private void OnFileCompleted(AudioFileInputNode sender, object args)
        {
            if (!ReferenceEquals(sender, _fileInputNode)) return;
            Log.Info("AudioLevelService: {File} — FileCompleted fired, invoking MediaEnded", _currentFilePath ?? "(null)");
            MediaEnded?.Invoke(this, EventArgs.Empty);
        }

        public void Pause()
        {
            var graph = _graph;
            if (graph == null) return;
            try
            {
                if (_remoteStreamNode && _mediaSourceNode != null)
                {
                    try { _mediaSourceNode.Stop(); } catch { }
                }
                graph.Stop();
                _isGraphRunning = false;
                _driftCts?.Cancel();
                Log.Info("AudioLevelService: paused");
            }
            catch (Exception ex)
            {
                Log.Warn("AudioLevelService: pause failed", ex);
            }
        }

        public void Resume()
        {
            var graph = _graph;
            if (graph == null) { Log.Dbg("AudioLevelService.Resume: _graph is null, returning"); return; }
            try
            {
                Log.Dbg("AudioLevelService.Resume: remoteStreamNode={Remote} mediaSourceNode={Node} graphLive={Graph}",
                    _remoteStreamNode, _mediaSourceNode != null, graph != null);
                if (_remoteStreamNode && _mediaSourceNode != null)
                {
                    try { _mediaSourceNode.Start(); } catch { }
                }
                graph.Start();
                _isGraphRunning = true;
                StartDriftMonitor();
                _isAnalyzing = true;
                Log.Dbg("AudioLevelService.Resume: graph started, IsPlaying={Playing}", _isGraphRunning);
                MediaOpened?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                Log.Warn("AudioLevelService: resume failed", ex);
            }
        }

        public void TogglePlayPause()
        {
            if (_graph == null) return;
            if (_isGraphRunning)
                Pause();
            else
                Resume();
        }

        public void Seek(TimeSpan position)
        {
            try
            {
                if (_mediaSourceNode != null)
                {
                    _mediaSourceNode.Seek(position);
                }
                else if (_fileInputNode != null)
                {
                    _fileInputNode.Seek(position);
                }
                StartDriftMonitor();
            }
            catch (Exception ex)
            {
                Log.Warn("AudioLevelService: Seek failed", ex);
            }
        }

        private void DisposeActiveMediaResources()
        {
            var ms = _activeMediaSource;
            _activeMediaSource = null;
            if (ms != null) { try { ms.Dispose(); } catch { } }

            var rs = _activeRandomStream;
            _activeRandomStream = null;
            if (rs != null) { try { rs.Dispose(); } catch { } }

            var fs = _activeFileStream;
            _activeFileStream = null;
            if (fs != null) { try { fs.Dispose(); } catch { } }
        }

        public void Stop()
        {
            Interlocked.Increment(ref _swapRequest);
            _pendingLoadPath = null;
            StopCore();
        }

        private void StopCore()
        {
            Interlocked.Increment(ref _loadGeneration);
            _isAnalyzing = false;
            _isGraphRunning = false;
            _remoteStreamNode = false;
            Interlocked.Exchange(ref _isProcessing, 0);

            if (_mediaSourceNode != null)
            {
                try { _mediaSourceNode.Dispose(); } catch { }
                _mediaSourceNode = null;
            }

            if (_graph != null)
            {
                try { _graph.Stop(); } catch { }
                try { _graph.QuantumStarted -= OnQuantumStarted; } catch { }

                if (_fileInputNode != null)
                {
                    try { _fileInputNode.FileCompleted -= OnFileCompleted; } catch { }
                    try { _fileInputNode.Dispose(); } catch { }
                    _fileInputNode = null;
                }

                try { _frameOutputNode?.Dispose(); } catch { }
                try { _deviceOutputNode?.Dispose(); } catch { }
                try { _graph.Dispose(); } catch { }

                _deviceOutputNode = null;
                _frameOutputNode = null;
                _graph = null;
            }

            DisposeActiveMediaResources();

            _driftCts?.Cancel();
            _driftCts?.Dispose();
            _driftCts = null;
            _driftWarnCount = 0;

            _currentFilePath = null;
            _firstBandDataLogged = false;

#if AUDIO_ANALYSIS
            _frameReady = false;
            _frameWriteCount = 0;
            StopFftWorker();

            for (int i = 0; i < BandCount; i++)
            {
                _bandLevels[i] = 0f;
                _bandPeaks[i] = 0f;
                _bandPeakHoldTimers[i] = 0f;
                _bandDb[i] = 0f;
            }

            _beat = 0f;
            _energyHistory = 0f;
            _waveformCount = 0;
            _silenceRunQuantums = 0;
            _silenceGapTotal = 0;
#endif

            Log.Info("AudioLevelService: stopped");
        }

        public async Task SwapSourceAsync(string filePath, bool forceStream = false)
        {
            if (string.IsNullOrEmpty(filePath))
                return;

            int request = Interlocked.Increment(ref _swapRequest);
            var elapsed = Stopwatch.StartNew();
            await _loadLock.WaitAsync();
            try
            {
                if (request != _swapRequest) return;
                if (_graph == null)
                    await LoadInternalCore(filePath, createDeviceOutput: true, forceStream: forceStream);
                else
                    await SwapSourceCoreAsync(filePath, forceStream, request);
                if (request == _swapRequest)
                    Log.Info("AudioLevelService: track switch completed in {Elapsed}ms (playing={Playing})",
                        elapsed.ElapsedMilliseconds, IsPlaying);
            }
            finally
            {
                _loadLock.Release();
            }
        }

        private async Task SwapSourceCoreAsync(string filePath, bool forceStream, int request)
        {
            var graph = _graph;
            bool IsCurrent() => request == _swapRequest && ReferenceEquals(graph, _graph);
            Log.Info("AudioLevelService: swapping source to {Path}", filePath);
            AudioFileInputNode fileNode = null;
            MediaSourceAudioInputNode streamNode = null;
            FileStream fileStream = null;
            IRandomAccessStream randomStream = null;
            MediaSource mediaSource = null;
            try
            {
                if (!forceStream)
                {
                    try
                    {
                        var storageFile = await StorageFile.GetFileFromPathAsync(filePath);
                        if (!IsCurrent()) return;
                        var result = await graph.CreateFileInputNodeAsync(storageFile);
                        if (result.Status == AudioFileNodeCreationStatus.Success)
                            fileNode = result.FileInputNode;
                        else
                            Log.Dbg("AudioLevelService: file node unavailable ({Status}), trying stream", result.Status);
                    }
                    catch (Exception ex) { Log.Dbg("AudioLevelService: file node unavailable, trying stream: {Error}", ex.Message); }
                    if (!IsCurrent()) return;
                }

                if (fileNode == null)
                {
                    string actualPath = RetroAudioPlayer.ResolveChiptuneWavPath(filePath);
                    fileStream = await Task.Run(() => new FileStream(actualPath, FileMode.Open, FileAccess.Read,
                        FileShare.Read | FileShare.Write | FileShare.Delete, 65536, true));
                    if (!IsCurrent()) return;
                    randomStream = fileStream.AsRandomAccessStream();
                    mediaSource = MediaSource.CreateFromStream(randomStream,
                        forceStream ? "audio/wav" : AudioFormatMimeType(filePath));
                    var result = await graph.CreateMediaSourceAudioInputNodeAsync(mediaSource);
                    if (result.Status != MediaSourceAudioInputNodeCreationStatus.Success)
                        throw new IOException($"Audio stream node failed: {result.Status}");
                    streamNode = result.Node;
                }

                if (!IsCurrent()) return;

                // Keep the old track connected until the replacement node is ready.
                ReleaseTrackNodes();
                _remoteStreamNode = false;

                if (fileNode != null)
                {
                    _fileInputNode = fileNode;
                    fileNode = null;
                    _fileInputNode.FileCompleted += OnFileCompleted;
                    _fileInputNode.AddOutgoingConnection(_deviceOutputNode);
                    _fileInputNode.AddOutgoingConnection(_frameOutputNode);
                    _fileInputNode.Start();
                }
                else
                {
                    _mediaSourceNode = streamNode;
                    streamNode = null;
                    _activeMediaSource = mediaSource;
                    mediaSource = null;
                    _activeRandomStream = randomStream;
                    randomStream = null;
                    _activeFileStream = fileStream;
                    fileStream = null;
                    _mediaSourceNode.AddOutgoingConnection(_deviceOutputNode);
                    _mediaSourceNode.AddOutgoingConnection(_frameOutputNode);
                    _mediaSourceNode.Start();
                }

                _currentFilePath = filePath;
                _isAnalyzing = true;
                if (!_isGraphRunning) graph.Start();
                _isGraphRunning = true;
                StartDriftMonitor();
                MediaOpened?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                if (IsCurrent())
                {
                    Log.Warn("AudioLevelService: SwapSource failed", ex);
                    StopCore();
                    MediaFailed?.Invoke(this, EventArgs.Empty);
                }
            }
            finally
            {
                DisposeSwapResource(fileNode);
                DisposeSwapResource(streamNode);
                DisposeSwapResource(mediaSource);
                DisposeSwapResource(randomStream);
                DisposeSwapResource(fileStream);
            }
        }

        private void ReleaseTrackNodes()
        {
            var previousFile = _fileInputNode;
            var previousStream = _mediaSourceNode;
            _fileInputNode = null;
            _mediaSourceNode = null;
            if (previousFile != null) previousFile.FileCompleted -= OnFileCompleted;
            DisposeSwapResource(previousFile);
            DisposeSwapResource(previousStream);
            DisposeActiveMediaResources();
        }

        private static void DisposeSwapResource(IDisposable resource)
        {
            try { resource?.Dispose(); }
            catch (Exception ex) { Log.Warn("AudioLevelService: audio source cleanup failed", ex); }
        }

        internal static string AudioFormatMimeType(string path)
        {
            switch (Path.GetExtension(path)?.ToLowerInvariant())
            {
                case ".wav": return "audio/wav";
                case ".flac": return "audio/flac";
                case ".ogg": case ".oga": return "audio/ogg";
                case ".opus": return "audio/opus";
                case ".m4a": return "audio/mp4";
                case ".aac": return "audio/aac";
                case ".wma": return "audio/x-ms-wma";
                default: return "audio/mpeg";
            }
        }

        private unsafe void OnQuantumStarted(AudioGraph sender, object args)
        {
            if (!_isAnalyzing) return;
            if (Interlocked.CompareExchange(ref _isProcessing, 1, 0) != 0) return;
            if (++_quantumSkipCount % QuantumSkipN != 0) { Interlocked.Exchange(ref _isProcessing, 0); return; }

            var frameOutput = _frameOutputNode;
            if (frameOutput == null) { Interlocked.Exchange(ref _isProcessing, 0); return; }

            if (!_quantumTidLogged)
            {
                _quantumTidLogged = true;
                Log.Info("AudioLevelService: OnQuantumStarted first call TID={Tid}", Environment.CurrentManagedThreadId);
            }

            AudioFrame frame = null;
            try { frame = frameOutput.GetFrame(); }
            catch { Interlocked.Exchange(ref _isProcessing, 0); return; }

            if (frame == null) { Interlocked.Exchange(ref _isProcessing, 0); return; }

            try
            {
#if AUDIO_ANALYSIS
                CopyFrameToBuffer(frame);

                _quantumLogCounter++;

                float bandsSum = 0f;
                for (int i = 0; i < BandCount; i++) bandsSum += _bandLevels[i];

                if (!_firstBandDataLogged && bandsSum > 0.001f)
                {
                    _firstBandDataLogged = true;
                    Log.Info("AudioLevelService: FIRST non-zero band data quantum#{Cnt} rate={Rate} ch={Ch} sum={Sum:F4} lvl0={L0:F4} lvl5={L5:F4}",
                        _quantumLogCounter, _sampleRate, _channels, bandsSum, _bandLevels[0], _bandLevels[5]);
                }

                // Live silence-gap detector: consecutive near-silent quantums mid-playback
                // point to underrun (source starved) or gaps baked into the source.
                const float SilenceSum = 0.0005f;
                if (_quantumLogCounter > 20)
                {
                    if (bandsSum < SilenceSum)
                    {
                        if (_silenceRunQuantums == 0)
                            _silenceRunStartQuantum = _quantumLogCounter;
                        _silenceRunQuantums++;
                        if (_silenceRunQuantums == 3)
                        {
                            _silenceGapTotal++;
                            int qMs = (int)(4800.0 / _sampleRate * 1000.0);
                            Log.Warn("AudioLevelService: AUDIO SILENCE GAP quantum#{Start}-#{End} dur={Dur}ms sum={Sum:F5} gapsTotal={Total}",
                                _silenceRunStartQuantum, _quantumLogCounter,
                                _silenceRunQuantums * qMs, bandsSum, _silenceGapTotal);
                        }
                    }
                    else
                    {
                        _silenceRunQuantums = 0;
                    }
                }

#if AUDIO_LEVEL_DEBUG
                if (_quantumLogCounter <= 5 || (_quantumLogCounter % 1000 == 0 && _quantumLogCounter <= 10000))
                {
                    Log.Info("AudioLevelService: quantum#{Cnt} rate={Rate} ch={Ch} bandsSum={Sum:F4} lvl0={L0:F4} lvl5={L5:F4}",
                        _quantumLogCounter, _sampleRate, _channels, bandsSum, _bandLevels[0], _bandLevels[5]);
                }
#endif
#endif
            }
            catch (Exception ex)
            {
                Log.Warn("AudioLevelService: OnQuantumStarted error", ex);
            }
            finally
            {
                try { frame.Dispose(); } catch { }
                Interlocked.Exchange(ref _isProcessing, 0);
            }
        }

#if AUDIO_ANALYSIS
        private unsafe void CopyFrameToBuffer(AudioFrame frame)
        {
            using (var buffer = frame.LockBuffer(Windows.Media.AudioBufferAccessMode.Read))
            using (var reference = buffer.CreateReference())
            {
                var byteAccess = reference as IMemoryBufferByteAccess;
                if (byteAccess == null) return;

                byte* dataByte;
                uint capacity;
                byteAccess.GetBuffer(out dataByte, out capacity);

                int channels = _channels;
                if (channels <= 0) return;

                int floatCount = (int)(capacity / sizeof(float));
                int totalSamples = floatCount / channels;
                int fftSamples = Math.Min(FftSize, totalSamples);
                if (fftSamples <= 0) return;

#if AUDIO_LEVEL_DEBUG
                if (_quantumLogCounter <= 3)
                {
                    Log.Dbg("AudioLevelService.CopyFrameToBuffer: q#{Cnt} cap={Cap} flt={Flt} ch={Ch} total={Total} fft={Fft}",
                        _quantumLogCounter, capacity, floatCount, channels, totalSamples, fftSamples);
                }
#endif

                int channelsToAvg = Math.Min(2, channels);
                float[] dst;
                lock (_frameSwapLock)
                {
                    dst = _frameWriteBuffer;
                    for (int i = 0; i < fftSamples; i++)
                    {
                        float sum = 0f;
                        for (int ch = 0; ch < channelsToAvg; ch++)
                            sum += ((float*)dataByte)[i * channels + ch];
                        dst[i] = sum / channelsToAvg;
                    }
                    _frameWriteCount = fftSamples;
                    _frameReady = true;
                }
                _fftSignal.Set();
            }
        }

        private void ProcessFrameFromBuffer()
        {
            try
            {
            int fftSamples;
            float[] src;
            lock (_frameSwapLock)
            {
                if (!_frameReady) return;
                _frameReady = false;
                fftSamples = _frameWriteCount;
                // Swap front/back buffers so the audio quantum thread never tears FFT reads
                src = _frameWriteBuffer;
                _frameWriteBuffer = _frameReadBuffer;
                _frameReadBuffer = src;
            }

            if (fftSamples <= 0 || fftSamples > FftSize)
            {
                Log.Warn("AudioLevelService: ProcessFrameFromBuffer invalid count {Count}", fftSamples);
                return;
            }

            Array.Copy(src, _windowedBuffer, fftSamples);
            for (int i = fftSamples; i < FftSize; i++)
                _windowedBuffer[i] = 0f;

            _waveformCount = fftSamples;
            Array.Copy(_windowedBuffer, _waveformBuffer, fftSamples);
            for (int i = fftSamples; i < FftSize; i++)
                _waveformBuffer[i] = 0f;

            FftHelper.ApplyHammingWindow(_windowedBuffer, FftSize);

            for (int i = 0; i < FftSize; i++)
            {
                _fftReal[i] = _windowedBuffer[i];
                _fftImag[i] = 0f;
            }

            FftHelper.Compute(_fftReal, _fftImag, false);

            int binCount = FftSize / 2;
            float normFactor = FftSize / 2f;
            for (int i = 0; i < binCount; i++)
                _magnitudes[i] = (float)Math.Sqrt(_fftReal[i] * _fftReal[i] + _fftImag[i] * _fftImag[i]) / normFactor;

            for (int b = 0; b < BandCount; b++)
            {
                float maxMag = 0f;
                for (int k = _bandBinStart[b]; k <= _bandBinEnd[b] && k < binCount; k++)
                {
                    if (_magnitudes[k] > maxMag) maxMag = _magnitudes[k];
                }

                if (maxMag < 0.00001f) maxMag = 0.00001f;

                float db = 20f * (float)Math.Log10(maxMag);

                float trebleBoost = (b / (float)(BandCount - 1)) * 32f;
                db += trebleBoost;

                db = Math.Max(-60f, Math.Min(0f, db));
                float normalized = (db + 60f) / 60f;
                _bandDb[b] = Math.Min(1f, normalized * 2.0f);
            }

            int sr = _sampleRate > 0 ? _sampleRate : 48000;
            float dt = (float)FftSize / sr;
            for (int b = 0; b < BandCount; b++)
            {
                float target = _bandDb[b];

                if (target > _bandLevels[b])
                    _bandLevels[b] = target;
                else
                    _bandLevels[b] *= _decayFactor;

                if (_bandLevels[b] > _bandPeaks[b])
                {
                    _bandPeaks[b] = _bandLevels[b];
                    _bandPeakHoldTimers[b] = _peakHoldDuration;
                }
                else
                {
                    _bandPeakHoldTimers[b] -= dt;
                    if (_bandPeakHoldTimers[b] <= 0f)
                    {
                        _bandPeaks[b] *= _peakDecayFactor;
                        if (_bandPeaks[b] < 0.01f) _bandPeaks[b] = 0f;
                    }
                }

                _bandLevels[b] = Math.Max(0f, Math.Min(1f, _bandLevels[b]));
                _bandPeaks[b] = Math.Max(0f, Math.Min(1f, _bandPeaks[b]));
            }

            float energy = 0f;
            for (int b = 0; b < BandCount; b++)
                energy += _bandLevels[b];
            energy /= BandCount;

            _energyHistory = _energyHistory * (1f - BeatEnergySmoothing) + energy * BeatEnergySmoothing;
            if (energy > _energyHistory * BeatThreshold)
                _beat = 1f;
            else
                _beat *= _beatDecay;
            if (_beat < 0.01f) _beat = 0f;
            }
            catch (Exception ex)
            {
                Log.Err("AudioLevelService: ProcessFrameFromBuffer error", ex);
            }
        }
#endif

        public void SetVolume(double volume)
        {
            var gain = Math.Max(0.0, Math.Min(1.0, volume));
            try
            {
                if (_deviceOutputNode != null)
                    _deviceOutputNode.OutgoingGain = gain;

                // Persist for next session
                _ = Settings.XFilesSettings.SetMediaVolumeAsync((int)(gain * 100));
            }
            catch (Exception ex)
            {
                Log.Warn("AudioLevelService: SetVolume failed", ex);
            }
        }

        private TimeSpan CurrentNodePosition()
        {
            var ms = _mediaSourceNode;
            if (ms != null) return ms.Position;
            var fn = _fileInputNode;
            if (fn != null) return fn.Position;
            return TimeSpan.Zero;
        }

        private TimeSpan CurrentNodeDuration()
        {
            var ms = _mediaSourceNode;
            if (ms != null) return ms.Duration;
            var fn = _fileInputNode;
            if (fn != null) return fn.Duration;
            return TimeSpan.Zero;
        }

        private void StartDriftMonitor()
        {
            _driftCts?.Cancel();
            _driftCts?.Dispose();
            _driftCts = new CancellationTokenSource();
            _driftStartTicks = Stopwatch.GetTimestamp();
            _driftStartPos = CurrentNodePosition();
            _ = DriftMonitorLoopAsync(_driftCts.Token);
        }

        private async Task DriftMonitorLoopAsync(CancellationToken ct)
        {
            int beat = 0;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(5000, ct).ConfigureAwait(false);
                    if (!_isGraphRunning) continue;
                    if (_mediaSourceNode == null && _fileInputNode == null) continue;

                    TimeSpan pos = CurrentNodePosition();
                    TimeSpan dur = CurrentNodeDuration();
                    TimeSpan expected = _driftStartPos +
                        TimeSpan.FromSeconds((double)(Stopwatch.GetTimestamp() - _driftStartTicks) / Stopwatch.Frequency);
                    double driftMs = (pos - expected).TotalMilliseconds;
                    beat++;

                    if (Math.Abs(driftMs) > 750.0)
                    {
                        _driftWarnCount++;
                        Log.Warn("AudioLevelService: PLAYBACK DRIFT pos={Pos:F1}s expected={Exp:F1}s dur={Dur:F1}s drift={Drift:+#0;-0;0}ms warn#{W} — underrun/stutter suspect",
                            pos.TotalSeconds, expected.TotalSeconds, dur.TotalSeconds, driftMs, _driftWarnCount);
                        _driftStartTicks = Stopwatch.GetTimestamp();
                        _driftStartPos = pos;
                    }
                    else if (beat % 3 == 0)
                    {
                        Log.Info("AudioLevelService: playback heartbeat pos={Pos:F1}s / {Dur:F1}s drift={Drift:+#0;-0;0}ms q={Q} gaps={Gaps}",
                            pos.TotalSeconds, dur.TotalSeconds, driftMs, _quantumLogCounter, _silenceGapTotal);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Warn("AudioLevelService: drift monitor error", ex);
            }
        }

        private static int LogWavHeader(string filePath)
        {
            try
            {
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    byte[] head = new byte[64];
                    int n = fs.Read(head, 0, head.Length);
                    if (n < 12 || head[0] != 'R' || head[1] != 'I' || head[2] != 'F' || head[3] != 'F')
                    {
                        Log.Info("AudioLevelService: {Path} not RIFF (n={N}) — skipping WAV header log", filePath, n);
                        return 0;
                    }

                    int rate = 0, ch = 0, bits = 0;
                    long dataBytes = -1;
                    int off = 12;
                    while (off + 8 <= n)
                    {
                        var id = System.Text.Encoding.ASCII.GetString(head, off, 4);
                        uint uSize = (uint)(head[off + 4] | (head[off + 5] << 8) | (head[off + 6] << 16) | (head[off + 7] << 24));
                        if (id == "fmt ")
                        {
                            if (off + 24 <= n)
                            {
                                ch = head[off + 10] | (head[off + 11] << 8);
                                rate = head[off + 12] | (head[off + 13] << 8) | (head[off + 14] << 16) | (head[off + 15] << 24);
                                bits = head[off + 22] | (head[off + 23] << 8);
                            }
                        }
                        else if (id == "data")
                        {
                            dataBytes = uSize;
                            break;
                        }
                        long next = (long)off + 8 + uSize + (uSize & 1u);
                        if (next <= off || next > n) break;
                        off = (int)next;
                    }

                    if (rate > 0)
                    {
                        double durSec = dataBytes > 0 ? dataBytes / (double)(rate * Math.Max(ch, 1) * Math.Max(bits / 8, 1)) : -1;
                        Log.Info("AudioLevelService: WAV header {Path}: rate={Rate} ch={Ch} bits={Bits} dataBytes={Data} dur={Dur:F1}s",
                            filePath, rate, ch, bits, dataBytes, durSec);
                    }
                    return rate;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("AudioLevelService: LogWavHeader failed for {Path}", ex, filePath);
                return 0;
            }
        }

#if AUDIO_ANALYSIS
        private void StartFftWorker()
        {
            if (_fftWorker != null && _fftWorker.IsAlive) return;
            _fftRunning = true;
            _fftWorker = new Thread(FftWorkerLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "AudioLevelService.FFT"
            };
            _fftWorker.Start();
        }

        private void StopFftWorker()
        {
            var worker = _fftWorker;
            if (worker == null) return;
            _fftRunning = false;
            _fftSignal.Set();
            try { worker.Join(500); } catch { }
            _fftWorker = null;
            _fftSignal.Reset();
        }

        private void FftWorkerLoop()
        {
            Log.Dbg("AudioLevelService: FFT worker started");
            while (_fftRunning)
            {
                if (_fftSignal.Wait(100))
                {
                    _fftSignal.Reset();
                }
                if (!_fftRunning) break;
                if (_isAnalyzing && _frameReady)
                {
                    ProcessFrameFromBuffer();
                }
            }
            Log.Dbg("AudioLevelService: FFT worker stopped");
        }
#endif

        public void Dispose()
        {
            Stop();
        }
    }
}
