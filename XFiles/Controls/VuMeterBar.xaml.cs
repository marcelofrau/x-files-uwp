using System;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;
using XFiles.Audio;

namespace XFiles.Controls
{
    public sealed partial class VuMeterBar : UserControl
    {
        private const int BarCount = 26;
        private const int SegmentsPerBar = 12;
        private const double SegmentHeight = 5.0;
        private const double SegmentGap = 1.0;
        private const double PeakHeight = 2.0;
        private const double BarGap = 3.0;

        private readonly Rectangle[][] _segments = new Rectangle[BarCount][];
        private readonly Rectangle[] _peakIndicators = new Rectangle[BarCount];

        private AudioLevelService _service;
        private DispatcherTimer _renderTimer;
        private bool _initialized;
        private bool _anyBarLit;
        private int _renderTickLogCounter;
        private readonly double[] _segmentYPositions = new double[SegmentsPerBar];
        private readonly float[] _prevLevels = new float[BarCount];
        private readonly float[] _prevPeaks = new float[BarCount];
        private readonly int[] _prevLitSegments = new int[BarCount];
        private readonly double[] _prevPeakY = new double[BarCount];
        private readonly double[] _prevPeakOpacity = new double[BarCount];

        private static readonly SolidColorBrush DimBrush = new SolidColorBrush(ColorFromHex("#1A1D23"));
        private static readonly SolidColorBrush GreenBrush = new SolidColorBrush(ColorFromHex("#93C43C"));
        private static readonly SolidColorBrush YellowBrush = new SolidColorBrush(ColorFromHex("#E0C040"));
        private static readonly SolidColorBrush RedBrush = new SolidColorBrush(ColorFromHex("#E04040"));

        public VuMeterBar()
        {
            this.InitializeComponent();
            this.Loaded += OnLoaded;
            this.Unloaded += OnUnloaded;
            this.SizeChanged += OnSizeChanged;
        }

        public void AttachService(AudioLevelService service)
        {
            Log.Info("VuMeterBar: AttachService called, initialized={Init}", _initialized);
            _service = service;
            if (_service != null)
            {
                if (!_initialized || BarsContainer.Children.Count != BarCount)
                {
                    BuildBars();
                    _initialized = true;
                }
                StartRendering();
            }
        }

        public void DetachService()
        {
            Log.Verb("VuMeterBar: DetachService");
            StopRendering();
            _service = null;
            ResetAllBars();
        }

        public void EnsureInitialized()
        {
            if (!_initialized && _service != null)
            {
                Log.Dbg("VuMeterBar: EnsureInitialized — building bars + starting (service attached before OnLoaded)");
                BuildBars();
                _initialized = true;
                StartRendering();
            }
            else if (_initialized && _service != null && (_renderTimer == null || !_renderTimer.IsEnabled))
            {
                Log.Dbg("VuMeterBar: EnsureInitialized — timer not running, restarting");
                StartRendering();
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (!_initialized || BarsContainer.Children.Count != BarCount)
            {
                Log.Info("VuMeterBar: OnLoaded — building bars");
                BuildBars();
                _initialized = true;
            }
            Log.Dbg("VuMeterBar: OnLoaded, service attached={HasService}", _service != null);
            if (_service != null)
                StartRendering();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            StopRendering();
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_service != null && !_initialized)
            {
                Log.Info("VuMeterBar: OnSizeChanged — panel became visible, rebuilding bars");
                BuildBars();
                _initialized = true;
                StartRendering();
            }
        }

        private void BuildBars()
        {
            BarsContainer.ColumnDefinitions.Clear();
            BarsContainer.Children.Clear();
            Array.Clear(_prevLevels, 0, _prevLevels.Length);
            Array.Clear(_prevPeaks, 0, _prevPeaks.Length);
            Array.Clear(_prevLitSegments, 0, _prevLitSegments.Length);
            Array.Clear(_prevPeakY, 0, _prevPeakY.Length);
            Array.Clear(_prevPeakOpacity, 0, _prevPeakOpacity.Length);
            _anyBarLit = false;

            for (int b = 0; b < BarCount; b++)
            {
                BarsContainer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });

                var barOuter = new Grid
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    Margin = new Thickness(0.5, 0, 0.5, 0),
                };

                var segs = new Rectangle[SegmentsPerBar];

                for (int s = 0; s < SegmentsPerBar; s++)
                {
                    int fromBottom = SegmentsPerBar - 1 - s;
                    double yPos = fromBottom * (SegmentHeight + SegmentGap);
                    _segmentYPositions[fromBottom] = yPos;
                    var rect = new Rectangle
                    {
                        Height = SegmentHeight,
                        Fill = DimBrush,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, yPos, 0, 0),
                    };
                    barOuter.Children.Add(rect);
                    segs[s] = rect;
                }

                // Peak indicator (thin colored line)
                var peak = new Rectangle
                {
                    Height = PeakHeight,
                    Fill = new SolidColorBrush(Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Top,
                    Opacity = 0,
                };
                barOuter.Children.Add(peak);

                _segments[b] = segs;
                _peakIndicators[b] = peak;
                Grid.SetColumn(barOuter, b);
                BarsContainer.Children.Add(barOuter);
            }
        }

        private void StartRendering()
        {
            if (_renderTimer != null && _renderTimer.IsEnabled) return;
            Log.Info("VuMeterBar.StartRendering: service={Svc} analyzing={Analyzing}", _service != null, _service?.IsAnalyzing);

            _renderTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(16) // ~60fps
            };
            _renderTimer.Tick += OnRenderTick;
            _renderTimer.Start();
        }

        private void StopRendering()
        {
            if (_renderTimer != null)
            {
                _renderTimer.Tick -= OnRenderTick;
                _renderTimer.Stop();
                _renderTimer = null;
            }
        }

        private void OnRenderTick(object sender, object e)
        {
            if (_service == null || !_service.IsAnalyzing)
            {
                if (_anyBarLit)
                    ResetAllBars();
                return;
            }

            _renderTickLogCounter++;
#if VUMETER_DEBUG
            if (_renderTickLogCounter == 1 || _renderTickLogCounter % 300 == 0)
            {
                float sampleLevel = _service.BandLevels.Length > 5 ? _service.BandLevels[5] : 0f;
                Log.Info("VuMeterBar: tick#{Tick} service={Svc} analyzing={Analyzing} sampleLevel[5]={Level:F3}",
                    _renderTickLogCounter, _service != null, _service?.IsAnalyzing, sampleLevel);
            }
#endif

            float[] levels = _service.BandLevels;
            float[] peaks = _service.BandPeaks;

            for (int b = 0; b < BarCount && b < levels.Length; b++)
            {
                float level = Math.Min(1.0f, levels[b]);
                float peak = Math.Min(1.0f, peaks[b]);

                int litSegments = (int)(level * SegmentsPerBar);
                litSegments = Math.Max(0, Math.Min(SegmentsPerBar, litSegments));

                if (litSegments == _prevLitSegments[b] && peak == _prevPeaks[b])
                    continue;

                _prevLitSegments[b] = litSegments;
                _prevPeaks[b] = peak;
                if (litSegments > 0 || peak > 0.01f) _anyBarLit = true;

                for (int s = 0; s < SegmentsPerBar; s++)
                {
                    bool isLit = s < litSegments;

                    if (isLit)
                    {
                        double ratio = (double)s / (SegmentsPerBar - 1);
                        _segments[b][s].Fill = GetSegmentColor(ratio);
                    }
                    else
                    {
                        _segments[b][s].Fill = DimBrush;
                    }
                }

                if (peak > 0.01f)
                {
                    int peakSegment = (int)(peak * SegmentsPerBar);
                    peakSegment = Math.Max(0, Math.Min(SegmentsPerBar - 1, peakSegment));

                    int peakFromBottom = SegmentsPerBar - 1 - peakSegment;
                    double peakY = _segmentYPositions[peakFromBottom];

                    if (Math.Abs(peakY - _prevPeakY[b]) > 0.001)
                    {
                        _prevPeakY[b] = peakY;
                        _peakIndicators[b].Margin = new Thickness(0, peakY, 0, 0);
                    }
                    if (Math.Abs(1.0 - _prevPeakOpacity[b]) > 0.001)
                    {
                        _prevPeakOpacity[b] = 1.0;
                        _peakIndicators[b].Opacity = 1.0;
                    }

                    double peakRatio = (double)peakSegment / (SegmentsPerBar - 1);
                    _peakIndicators[b].Fill = GetSegmentColor(peakRatio);
                }
                else
                {
                    if (Math.Abs(0.0 - _prevPeakOpacity[b]) > 0.001)
                    {
                        _prevPeakOpacity[b] = 0.0;
                        _peakIndicators[b].Opacity = 0;
                    }
                }
            }
        }

        private static SolidColorBrush GetSegmentColor(double ratio)
        {
            if (ratio < 0.55)
                return GreenBrush;
            if (ratio < 0.80)
                return YellowBrush;
            return RedBrush;
        }

        private void ResetAllBars()
        {
            _anyBarLit = false;
            if (!_initialized) return;

            for (int b = 0; b < BarCount; b++)
            {
                _prevLitSegments[b] = 0;
                _prevPeaks[b] = 0f;
                _prevPeakY[b] = -1;
                _prevPeakOpacity[b] = -1;

                for (int s = 0; s < SegmentsPerBar; s++)
                {
                    if (_segments[b] != null && _segments[b][s] != null)
                        _segments[b][s].Fill = DimBrush;
                }
                if (_peakIndicators[b] != null)
                    _peakIndicators[b].Opacity = 0;
            }
        }

        private static Color ColorFromHex(string hex)
        {
            hex = hex.TrimStart('#');
            if (hex.Length == 6)
            {
                byte r = byte.Parse(hex.Substring(0, 2), System.Globalization.NumberStyles.HexNumber);
                byte g = byte.Parse(hex.Substring(2, 2), System.Globalization.NumberStyles.HexNumber);
                byte bv = byte.Parse(hex.Substring(4, 2), System.Globalization.NumberStyles.HexNumber);
                return Color.FromArgb(255, r, g, bv);
            }
            return Colors.White;
        }
    }
}
