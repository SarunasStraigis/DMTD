using JitterMeasurement.Core;
using JitterMeasurement.Core.Models;
using JitterMeasurement.Module.ViewModels;
using Microsoft.Win32;
using PhaseLab.UI;
using ScottPlot;
using ScottPlot.Plottables;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace JitterMeasurement.Module.Views;

public partial class JitterView : UserControl
{
    private const string DefaultHoverText = "Hover spectrum for frequency and level readout";

    private readonly MainViewModel _viewModel;
    private bool _timeInitialScaled;
    private bool _fftInitialScaled;
    private bool _fftRightAxisScaled;
    private PhaseDetectorCal? _lastScaledCalibration;
    private bool _themeSubscribed;
    private ScottPlot.IYAxis? _fftRightAxis;

    public JitterView(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        _viewModel.SnapshotUpdated += OnSnapshotUpdated;
        _viewModel.CaptureSessionStarted += ResetPlotScaling;
        _viewModel.FftViewRangeChanged += ResetFftScaling;
        _viewModel.FftOverlayChanged += RedrawFftPreservingLimits;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        ConfigurePlots();
        UpdateToolbarToggleButtons();
    }

    private bool IsLogX => _viewModel.FftLogXAxis;

    private bool IsPhaseNoiseMode => _viewModel.SelectedFftDisplayMode == FftDisplayMode.PhaseNoiseDbcPerHz;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_themeSubscribed)
        {
            ThemeService.ThemeChanged += OnThemeChanged;
            _themeSubscribed = true;
        }

        ApplyThemeToPlots();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_themeSubscribed)
        {
            ThemeService.ThemeChanged -= OnThemeChanged;
            _themeSubscribed = false;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.TimeContinuousAutoscale)
            or nameof(MainViewModel.FftContinuousAutoscale)
            or nameof(MainViewModel.FftLogXAxis)
            or nameof(MainViewModel.MaxHoldEnabled)
            or nameof(MainViewModel.SubtractNoiseFloor)
            or nameof(MainViewModel.HasReferenceTrace)
            or nameof(MainViewModel.HasActiveOptionHighlight))
        {
            UpdateToolbarToggleButtons();
        }
    }

    private void OnThemeChanged(AppTheme theme)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, ApplyThemeToPlots);
    }

    private void ApplyThemeToPlots()
    {
        ApplyPlotChrome();
        if (_viewModel.LatestSnapshot is not null)
        {
            UpdatePlots(_viewModel.LatestSnapshot);
        }
        else
        {
            ConfigureFftAxesChrome();
            TimePlot.Refresh();
            FftPlot.Refresh();
        }
    }

    private void ResetPlotScaling()
    {
        _timeInitialScaled = false;
        _fftInitialScaled = false;
        _fftRightAxisScaled = false;
        _lastScaledCalibration = null;
    }

    private void ResetFftScaling()
    {
        _fftInitialScaled = false;
        _fftRightAxisScaled = false;
        if (_viewModel.LatestSnapshot is not null)
        {
            UpdateFftPlot(_viewModel.LatestSnapshot);
        }
        else
        {
            ConfigureFftAxesChrome();
            FftPlot.Refresh();
        }
    }

    private void RedrawFftPreservingLimits()
    {
        if (_viewModel.LatestSnapshot is not null)
        {
            UpdateFftPlot(_viewModel.LatestSnapshot);
        }
    }

    private void ConfigurePlots()
    {
        TimePlot.Plot.Axes.ContinuouslyAutoscale = false;
        TimePlot.Plot.Axes.Bottom.Label.Text = "Time (s)";
        TimePlot.Plot.Axes.Left.Label.Text = "Amplitude (FS)";

        FftPlot.Plot.Axes.ContinuouslyAutoscale = false;
        _fftRightAxis = FftPlot.Plot.Axes.Right;
        ConfigureFftAxesChrome();
        ConfigureRightAxis(hasCumulative: false);

        ApplyPlotChrome();
    }

    private void ConfigureFftAxesChrome()
    {
        FftPlot.Plot.Axes.Left.Label.Text = IsPhaseNoiseMode
            ? "Phase noise L(f) (dBc/Hz)"
            : "Magnitude (dBFS)";

        if (IsLogX)
        {
            FftPlot.Plot.Axes.Bottom.Label.Text = "Frequency (Hz, log)";
            FftPlot.Plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic
            {
                MinorTickGenerator = new ScottPlot.TickGenerators.LogMinorTickGenerator(),
                IntegerTicksOnly = true,
                LabelFormatter = FormatLogFrequencyTick
            };
            FftPlot.Plot.Grid.MinorLineWidth = 1;
            FftPlot.Plot.Grid.MinorLineColor = FftPlot.Plot.Grid.MajorLineColor.WithAlpha(28);
        }
        else
        {
            FftPlot.Plot.Axes.Bottom.Label.Text = "Frequency (Hz)";
            FftPlot.Plot.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic();
            FftPlot.Plot.Grid.MinorLineWidth = 0;
        }
    }

    private void ConfigureRightAxis(bool hasCumulative)
    {
        var rightAxis = FftPlot.Plot.Axes.Right;
        if (hasCumulative)
        {
            rightAxis.Label.Text = "Integrated jitter (fs)";
            if (rightAxis.TickGenerator is not ScottPlot.TickGenerators.NumericAutomatic)
            {
                rightAxis.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic();
            }

            rightAxis.MinimumSize = 54;
        }
        else
        {
            rightAxis.Label.Text = string.Empty;
            rightAxis.TickGenerator = new ScottPlot.TickGenerators.EmptyTickGenerator();
            rightAxis.MinimumSize = 0;
        }
    }

    private void ApplyPlotChrome()
    {
        PlotThemeHelper.ApplyChrome(TimePlot);
        PlotThemeHelper.ApplyChrome(FftPlot);
        ConfigureFftAxesChrome();
        TimePlot.Refresh();
        FftPlot.Refresh();
    }

    private void OnSnapshotUpdated(AnalysisSnapshot snapshot) =>
        Dispatcher.Invoke(() => UpdatePlots(snapshot));

    private void UpdatePlots(AnalysisSnapshot snapshot)
    {
        UpdateTimePlot(snapshot);
        UpdateFftPlot(snapshot);
    }

    private void UpdateTimePlot(AnalysisSnapshot snapshot)
    {
        TimePlot.Plot.Clear();
        if (snapshot.TimeSeconds.Length > 0)
        {
            StyleSignal(TimePlot.Plot.Add.SignalXY(snapshot.TimeSeconds, snapshot.TimeVolts));
            if (_viewModel.TimeContinuousAutoscale || !_timeInitialScaled)
            {
                ApplyTimeLimits(snapshot);
                _timeInitialScaled = true;
            }
        }

        TimePlot.Refresh();
    }

    private void UpdateFftPlot(AnalysisSnapshot snapshot)
    {
        FftPlot.Plot.Clear();
        _fftRightAxis = FftPlot.Plot.Axes.Right;
        ConfigureFftAxesChrome();

        var (primaryFreqs, primaryValues) = GetPrimarySeries(snapshot);
        var hasPrimary = primaryFreqs.Length > 0 && primaryValues.Length == primaryFreqs.Length;

        if (hasPrimary)
        {
            AddIntegrationMarkers(FftPlot.Plot, snapshot.IntegrationBandLowHz, snapshot.IntegrationBandHighHz);
            AddMainsMarkers(FftPlot.Plot, snapshot.FftViewMaxHz);

            var (refFreqs, refValues) = GetReferenceSeries(snapshot);
            if (refFreqs.Length > 0 && refValues.Length == refFreqs.Length)
            {
                var (rx, ry) = PrepareXY(refFreqs, refValues, IsLogX);
                if (rx.Length > 0)
                {
                    var refTrace = FftPlot.Plot.Add.SignalXY(rx, ry);
                    refTrace.Color = GetReferenceTraceColor();
                    refTrace.LineWidth = 1.25f;
                    refTrace.LinePattern = LinePattern.Dashed;
                    refTrace.LegendText = "Reference";
                }
            }

            if (_viewModel.MaxHoldEnabled)
            {
                var (maxFreqs, maxValues) = GetMaxHoldSeries(snapshot);
                if (maxFreqs.Length > 0 && maxValues.Length == maxFreqs.Length)
                {
                    var (mx, my) = PrepareXY(maxFreqs, maxValues, IsLogX);
                    if (mx.Length > 0)
                    {
                        var maxTrace = FftPlot.Plot.Add.SignalXY(mx, my);
                        maxTrace.Color = GetMaxHoldColor();
                        maxTrace.LineWidth = 1.25f;
                        maxTrace.LinePattern = LinePattern.DenselyDashed;
                        maxTrace.LegendText = "Max hold";
                    }
                }
            }

            var (px, py) = PrepareXY(primaryFreqs, primaryValues, IsLogX);
            if (px.Length > 0)
            {
                var primary = FftPlot.Plot.Add.SignalXY(px, py);
                StyleSignal(primary);
                primary.LegendText = IsPhaseNoiseMode ? "L(f) (dBc/Hz)" : "Magnitude (dBFS)";
            }

            var (cumulativeFreqHz, cumulativeJitterFs) = GetVisibleCumulativeJitter(snapshot);
            var (cx, cy) = PrepareXY(cumulativeFreqHz, cumulativeJitterFs, IsLogX);
            var hasCumulative = cx.Length > 0;
            ConfigureRightAxis(hasCumulative);
            if (hasCumulative)
            {
                var cumulative = FftPlot.Plot.Add.SignalXY(cx, cy);
                cumulative.Axes.YAxis = _fftRightAxis;
                cumulative.Color = PlotThemeHelper.GetSecondarySignalColor();
                cumulative.LineWidth = 1.5f;
                cumulative.LegendText = "Integrated jitter (fs)";
            }

            PlotThemeHelper.ApplyLegend(FftPlot.Plot);

            if (_viewModel.FftContinuousAutoscale || !_fftInitialScaled)
            {
                ApplyFftLimits(snapshot, primaryFreqs, primaryValues);
                _fftInitialScaled = true;
            }
            else if (_fftRightAxis is not null &&
                     (!_fftRightAxisScaled || !ReferenceEquals(snapshot.Calibration, _lastScaledCalibration)))
            {
                ApplyFftRightAxisLimits(snapshot);
            }
        }
        else
        {
            ConfigureRightAxis(hasCumulative: false);
            FftPlot.Plot.Legend.IsVisible = false;
            if (IsPhaseNoiseMode && snapshot.FftFrequenciesHz.Length > 0)
            {
                var note = FftPlot.Plot.Add.Annotation(
                    "Calibrate (or enter Vpp / Kpd) to view phase noise L(f) in dBc/Hz",
                    Alignment.MiddleCenter);
                note.LabelFontColor = FftPlot.Plot.Axes.Bottom.Label.ForeColor;
                note.LabelBackgroundColor = FftPlot.Plot.FigureBackground.Color.WithAlpha(220);
                note.LabelBorderColor = FftPlot.Plot.Axes.Bottom.Label.ForeColor.WithAlpha(80);
                note.LabelShadowColor = ScottPlot.Colors.Transparent;
            }
        }

        FftPlot.Refresh();
    }

    private (double[] Freqs, double[] Values) GetPrimarySeries(AnalysisSnapshot snapshot) =>
        IsPhaseNoiseMode
            ? (snapshot.PsdFrequenciesHz, snapshot.PhaseNoiseDbcPerHz)
            : (snapshot.FftFrequenciesHz, snapshot.FftMagnitudeDb);

    private (double[] Freqs, double[] Values) GetMaxHoldSeries(AnalysisSnapshot snapshot) =>
        IsPhaseNoiseMode
            ? (snapshot.PsdFrequenciesHz, snapshot.MaxHoldPhaseNoiseDbcPerHz)
            : (snapshot.FftFrequenciesHz, snapshot.MaxHoldMagnitudeDb);

    private (double[] Freqs, double[] Values) GetReferenceSeries(AnalysisSnapshot snapshot) =>
        IsPhaseNoiseMode
            ? (snapshot.ReferencePsdFrequenciesHz, snapshot.ReferencePhaseNoiseDbcPerHz)
            : (snapshot.ReferenceMagFrequenciesHz, snapshot.ReferenceMagnitudeDb);

    private static (double[] Xs, double[] Ys) PrepareXY(double[] freqs, double[] values, bool logX)
    {
        var n = Math.Min(freqs.Length, values.Length);
        if (n == 0)
        {
            return (Array.Empty<double>(), Array.Empty<double>());
        }

        var count = 0;
        for (var i = 0; i < n; i++)
        {
            if ((!logX || freqs[i] > 0) && double.IsFinite(freqs[i]) && double.IsFinite(values[i]))
            {
                count++;
            }
        }

        if (count == 0)
        {
            return (Array.Empty<double>(), Array.Empty<double>());
        }

        var xs = new double[count];
        var ys = new double[count];
        var idx = 0;
        for (var i = 0; i < n; i++)
        {
            if ((!logX || freqs[i] > 0) && double.IsFinite(freqs[i]) && double.IsFinite(values[i]))
            {
                xs[idx] = logX ? Math.Log10(freqs[i]) : freqs[i];
                ys[idx] = values[i];
                idx++;
            }
        }

        return (xs, ys);
    }

    private static (double[] FrequenciesHz, double[] JitterFs) GetVisibleCumulativeJitter(AnalysisSnapshot snapshot)
    {
        var freqs = snapshot.CumulativeJitterFreqHz;
        var jitterFs = snapshot.CumulativeJitterFs;
        if (freqs.Length == 0 || jitterFs.Length != freqs.Length)
        {
            return (Array.Empty<double>(), Array.Empty<double>());
        }

        var xMax = snapshot.FftViewMaxHz;
        var lowHz = snapshot.IntegrationBandLowHz;
        var count = 0;
        for (var i = 0; i < freqs.Length; i++)
        {
            if (freqs[i] > xMax || freqs[i] < lowHz || jitterFs[i] <= 0)
            {
                continue;
            }

            count++;
        }

        if (count == 0)
        {
            return (Array.Empty<double>(), Array.Empty<double>());
        }

        var xs = new double[count];
        var ys = new double[count];
        var index = 0;
        for (var i = 0; i < freqs.Length; i++)
        {
            if (freqs[i] > xMax || freqs[i] < lowHz || jitterFs[i] <= 0)
            {
                continue;
            }

            xs[index] = freqs[i];
            ys[index] = jitterFs[i];
            index++;
        }

        return (xs, ys);
    }

    private static void StyleSignal(SignalXY signal)
    {
        signal.Color = PlotThemeHelper.GetSignalColor();
        signal.LineWidth = 2;
    }

    private void AddIntegrationMarkers(Plot plot, double lowHz, double highHz)
    {
        var color = PlotThemeHelper.GetIntegrationLineColor();
        if (!IsLogX || lowHz > 0)
        {
            var lowLine = plot.Add.VerticalLine(ToPlotX(lowHz));
            lowLine.Color = color;
            lowLine.LineWidth = 1;
            lowLine.LinePattern = LinePattern.Dashed;
        }

        if (!IsLogX || highHz > 0)
        {
            var highLine = plot.Add.VerticalLine(ToPlotX(highHz));
            highLine.Color = color;
            highLine.LineWidth = 1;
            highLine.LinePattern = LinePattern.Dashed;
        }
    }

    private void AddMainsMarkers(Plot plot, double xMaxHz)
    {
        var mode = _viewModel.SelectedMainsMarkers;
        if (mode == MainsMarkersMode.Off)
        {
            return;
        }

        var baseHz = mode == MainsMarkersMode.Hz50 ? 50.0 : 60.0;
        var color = GetMainsMarkerColor();
        for (var harmonic = 1; harmonic <= 10; harmonic++)
        {
            var freq = baseHz * harmonic;
            if (freq > xMaxHz)
            {
                break;
            }

            var line = plot.Add.VerticalLine(ToPlotX(freq));
            line.Color = color;
            line.LineWidth = 1;
            line.LinePattern = LinePattern.Dotted;
            if (harmonic == 1)
            {
                line.LegendText = $"{baseHz:0} Hz harmonics";
            }
        }
    }

    private double ToPlotX(double freqHz) => IsLogX ? Math.Log10(freqHz) : freqHz;

    private double FromPlotX(double plotX) => IsLogX ? Math.Pow(10.0, plotX) : plotX;

    private void ApplyTimeLimits(AnalysisSnapshot snapshot)
    {
        var (yMin, yMax) = PlotScaleHelper.RangeWithPadding(snapshot.TimeVolts);
        TimePlot.Plot.Axes.SetLimitsX(snapshot.TimeSeconds[0], snapshot.TimeSeconds[^1]);
        TimePlot.Plot.Axes.SetLimitsY(yMin, yMax);
    }

    private void ApplyFftLimits(AnalysisSnapshot snapshot, double[] freqs, double[] values)
    {
        var xMaxHz = snapshot.FftViewMaxHz;
        var visibleValues = GetVisibleValues(freqs, values, xMaxHz, IsLogX);
        var (yMin, yMax) = PlotScaleHelper.RangeWithPadding(visibleValues);

        if (IsLogX)
        {
            var minPosHz = FindMinPositiveFrequency(freqs);
            var logMin = Math.Log10(Math.Max(0.1, minPosHz));
            var logMax = Math.Log10(Math.Max(minPosHz * 10.0, xMaxHz));
            FftPlot.Plot.Axes.SetLimitsX(logMin, logMax);
        }
        else
        {
            FftPlot.Plot.Axes.SetLimitsX(0, xMaxHz);
        }

        FftPlot.Plot.Axes.SetLimitsY(yMin, yMax);
        ApplyFftRightAxisLimits(snapshot);
    }

    private void ApplyFftRightAxisLimits(AnalysisSnapshot snapshot)
    {
        if (_fftRightAxis is null)
        {
            return;
        }

        var (_, cumulativeJitterFs) = GetVisibleCumulativeJitter(snapshot);
        if (cumulativeJitterFs.Length > 0)
        {
            var (rightMin, rightMax) = PlotScaleHelper.RangeWithPadding(cumulativeJitterFs);
            _fftRightAxis.Min = rightMin;
            _fftRightAxis.Max = rightMax;
            _fftRightAxisScaled = true;
            _lastScaledCalibration = snapshot.Calibration;
        }
    }

    private static double FindMinPositiveFrequency(double[] freqs)
    {
        for (var i = 0; i < freqs.Length; i++)
        {
            if (freqs[i] > 0)
            {
                return freqs[i];
            }
        }

        return 1.0;
    }

    private static double[] GetVisibleValues(double[] freqs, double[] values, double xMaxHz, bool skipZero)
    {
        var n = Math.Min(freqs.Length, values.Length);
        var count = 0;
        for (var i = 0; i < n; i++)
        {
            if ((!skipZero || freqs[i] > 0) && freqs[i] <= xMaxHz && double.IsFinite(values[i]))
            {
                count++;
            }
        }

        if (count == 0)
        {
            return values;
        }

        var result = new double[count];
        var idx = 0;
        for (var i = 0; i < n; i++)
        {
            if ((!skipZero || freqs[i] > 0) && freqs[i] <= xMaxHz && double.IsFinite(values[i]))
            {
                result[idx++] = values[i];
            }
        }

        return result;
    }

    private static string FormatLogFrequencyTick(double log10Value)
    {
        var hz = Math.Pow(10.0, log10Value);
        if (hz >= 1_000_000.0)
        {
            return $"{hz / 1_000_000.0:0.##}M";
        }

        if (hz >= 1_000.0)
        {
            return $"{hz / 1_000.0:0.##}k";
        }

        return hz >= 1.0 ? $"{hz:0.##}" : $"{hz:0.###}";
    }

    private static ScottPlot.Color GetMaxHoldColor() =>
        ThemeService.CurrentTheme == AppTheme.Dark
            ? ScottPlot.Color.FromHex("#FFB74D")
            : ScottPlot.Color.FromHex("#E65100");

    private static ScottPlot.Color GetReferenceTraceColor() =>
        ThemeService.CurrentTheme == AppTheme.Dark
            ? ScottPlot.Color.FromHex("#90A4AE").WithAlpha(190)
            : ScottPlot.Color.FromHex("#546E7A").WithAlpha(180);

    private static ScottPlot.Color GetMainsMarkerColor() =>
        ThemeService.CurrentTheme == AppTheme.Dark
            ? ScottPlot.Color.FromHex("#EF9A9A").WithAlpha(115)
            : ScottPlot.Color.FromHex("#C62828").WithAlpha(95);

    private void FftPlot_MouseMove(object sender, MouseEventArgs e)
    {
        var snapshot = _viewModel.LatestSnapshot;
        if (snapshot is null)
        {
            return;
        }

        var (freqs, values) = GetPrimarySeries(snapshot);
        if (freqs.Length == 0 || values.Length != freqs.Length)
        {
            FftHoverReadout.Text = DefaultHoverText;
            return;
        }

        var pos = e.GetPosition(FftPlot);
        var dpi = VisualTreeHelper.GetDpi(FftPlot);
        var pixel = new Pixel((float)(pos.X * dpi.DpiScaleX), (float)(pos.Y * dpi.DpiScaleY));
        var dataRect = FftPlot.Plot.RenderManager.LastRender.DataRect;
        if (!dataRect.Contains(pixel))
        {
            FftHoverReadout.Text = DefaultHoverText;
            return;
        }

        var coords = FftPlot.Plot.GetCoordinates(pixel);
        var hoverFreqHz = FromPlotX(coords.X);
        if (!double.IsFinite(hoverFreqHz) || hoverFreqHz < 0)
        {
            FftHoverReadout.Text = DefaultHoverText;
            return;
        }

        var idx = FindNearestIndex(freqs, hoverFreqHz, IsLogX);
        if (idx < 0)
        {
            FftHoverReadout.Text = DefaultHoverText;
            return;
        }

        var binFreq = freqs[idx];
        var unit = IsPhaseNoiseMode ? "dBc/Hz" : "dBFS";
        var label = IsPhaseNoiseMode ? "L(f)" : "Mag";
        var text = $"f = {NoiseAnalysis.FormatFrequencyShort(binFreq)}  |  {label} = {values[idx]:F1} {unit}";

        if (_viewModel.MaxHoldEnabled)
        {
            var (maxFreqs, maxVals) = GetMaxHoldSeries(snapshot);
            if (idx < maxVals.Length && maxFreqs.Length == freqs.Length)
            {
                text += $"  |  Max = {maxVals[idx]:F1} {unit}";
            }
        }

        if (snapshot.CumulativeJitterFreqHz.Length > 0 &&
            snapshot.CumulativeJitterFs.Length == snapshot.CumulativeJitterFreqHz.Length)
        {
            var cumIdx = FindNearestIndex(snapshot.CumulativeJitterFreqHz, binFreq, skipZero: false);
            if (cumIdx >= 0 && snapshot.CumulativeJitterFs[cumIdx] > 0)
            {
                text += $"  |  Cum = {snapshot.CumulativeJitterFs[cumIdx]:F1} fs";
            }
        }

        FftHoverReadout.Text = text;
    }

    private void FftPlot_MouseLeave(object sender, MouseEventArgs e)
    {
        FftHoverReadout.Text = DefaultHoverText;
    }

    private static int FindNearestIndex(double[] sortedArray, double target, bool skipZero)
    {
        if (sortedArray.Length == 0)
        {
            return -1;
        }

        var minIndex = skipZero && sortedArray.Length > 1 && sortedArray[0] <= 0 ? 1 : 0;
        var index = Array.BinarySearch(sortedArray, minIndex, sortedArray.Length - minIndex, target);
        if (index >= 0)
        {
            return index;
        }

        var insertion = ~index;
        if (insertion <= minIndex)
        {
            return minIndex;
        }

        if (insertion >= sortedArray.Length)
        {
            return sortedArray.Length - 1;
        }

        return Math.Abs(sortedArray[insertion] - target) < Math.Abs(sortedArray[insertion - 1] - target)
            ? insertion
            : insertion - 1;
    }

    private void CommitOnEnter_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox tb)
        {
            tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            e.Handled = true;
        }
    }

    private void TimeAutoscaleButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.TimeContinuousAutoscale = !_viewModel.TimeContinuousAutoscale;
        if (_viewModel.TimeContinuousAutoscale && _viewModel.LatestSnapshot is { TimeSeconds.Length: > 0 } snapshot)
        {
            ApplyTimeLimits(snapshot);
        }

        UpdateToolbarToggleButtons();
        TimePlot.Refresh();
    }

    private void FftAutoscaleButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.FftContinuousAutoscale = !_viewModel.FftContinuousAutoscale;
        if (_viewModel.FftContinuousAutoscale && _viewModel.LatestSnapshot is { } snapshot)
        {
            var (freqs, values) = GetPrimarySeries(snapshot);
            if (freqs.Length > 0 && values.Length == freqs.Length)
            {
                ApplyFftLimits(snapshot, freqs, values);
            }
        }

        UpdateToolbarToggleButtons();
        FftPlot.Refresh();
    }

    private void FftLogXButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.FftLogXAxis = !_viewModel.FftLogXAxis;
        UpdateToolbarToggleButtons();
    }

    private void OpenMenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
        {
            return;
        }

        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.DataContext = DataContext;
        menu.IsOpen = true;
    }

    private void MaxHoldButton_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.MaxHoldEnabled = !_viewModel.MaxHoldEnabled;
        UpdateToolbarToggleButtons();
    }

    private void ExportPngButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export FFT Chart PNG",
            Filter = "PNG Image (*.png)|*.png|All files (*.*)|*.*",
            DefaultExt = ".png",
            FileName = $"jitter-fft-{DateTime.Now:yyyyMMdd-HHmmss}.png"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            FftPlot.Plot.SavePng(dialog.FileName, 1400, 700);
            _viewModel.SetStatus($"Exported PNG: {Path.GetFileName(dialog.FileName)}");
        }
        catch (Exception ex)
        {
            _viewModel.SetStatus($"PNG export failed: {ex.Message}");
        }
    }

    private void UpdateToolbarToggleButtons()
    {
        SetToggleButtonState(TimeAutoscaleButton, _viewModel.TimeContinuousAutoscale,
            _viewModel.TimeContinuousAutoscale ? "Auto: On" : "Auto: Off");
        SetToggleButtonState(FftAutoscaleButton, _viewModel.FftContinuousAutoscale,
            _viewModel.FftContinuousAutoscale ? "Auto: On" : "Auto: Off");
        SetToggleButtonState(FftLogXButton, _viewModel.FftLogXAxis,
            _viewModel.FftLogXAxis ? "X: Log" : "X: Linear");
        SetToggleButtonState(MaxHoldButton, _viewModel.MaxHoldEnabled, "Max Hold");
        SetButtonHighlight(RefMenuButton, _viewModel.HasReferenceTrace || _viewModel.SubtractNoiseFloor);
        SetButtonHighlight(OptionsMenuButton, _viewModel.HasActiveOptionHighlight);
    }

    private static void SetToggleButtonState(Button button, bool active, string label)
    {
        button.Content = label;
        SetButtonHighlight(button, active);
    }

    private static void SetButtonHighlight(Button button, bool active) =>
        button.SetResourceReference(
            Control.BorderBrushProperty,
            active ? "AccentBrush" : "SurfaceBorderBrush");
}
