using JitterMeasurement.Core;
using JitterMeasurement.Core.Models;
using JitterMeasurement.Module.Api;
using JitterMeasurement.Module.Services;
using Microsoft.Win32;
using PhaseLab.UI;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace JitterMeasurement.Module.ViewModels;

public sealed record EnumOption<T>(T Value, string Label);

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private const int MinRingCapacity = 8192;
    private const int MaxRingCapacity = 12_000_000;

    private readonly AudioCaptureService _capture = new();
    private readonly AudioRingBuffer _ringBuffer;
    private readonly SpectralAverager _averager = new();
    private readonly DispatcherTimer _uiTimer;
    private readonly AppSettings _settings = new();
    private readonly SavedSettings _savedSettings;
    private readonly ObservableCollection<AudioDeviceInfo> _devices = new();

    private PhaseDetectorCal? _storedCalibration;
    private AnalysisSnapshot? _latestSnapshot;
    private float[]? _lastSamples;
    private int _lastSampleRate;
    private bool _isCapturing;
    private string _statusText = "Ready";
    private AudioDeviceInfo? _selectedDevice;
    private string _primaryMetricTitle = "Integrated jitter";
    private string _primaryMetricValue = "—";
    private string _primaryMetricUnit = "fs";
    private string _secondaryMetricTitle = "Jitter RMS (full bandwidth)";
    private string _secondaryMetricValue = "—";
    private string _secondaryMetricUnit = "fs";
    private string _detailMetrics = "Start capture, then Calibrate while unlocked.";
    private string _manualVppText = string.Empty;
    private string _manualKpdText = string.Empty;
    private string _decadeBudgetText = "Calibrate to view per-decade jitter budget.";
    private string _topSpursText = "Calibrate to detect discrete spurs.";
    private bool _showClipWarning;
    private int _deviceMixSampleRateHz;
    private int? _actualCaptureSampleRateHz;
    private int _analysisInFlight;
    private int _analysisGeneration;

    public MainViewModel()
    {
        _savedSettings = SettingsStore.Load();
        CopyMeasurementSettings(_savedSettings.Measurement, _settings);

        _savedSettings.AverageCount = AverageCountOptions.Contains(_savedSettings.AverageCount)
            ? _savedSettings.AverageCount
            : 1;
        _averager.TargetAverages = _savedSettings.AverageCount;

        _ringBuffer = new AudioRingBuffer(ComputeRingCapacity(_settings.SampleRate, _settings.TimeWindowMs));

        Devices = _devices;
        foreach (var device in AudioDeviceEnumerator.GetInputDevices())
        {
            _devices.Add(device);
        }

        _selectedDevice = ResolveDevice(_settings.DeviceId);
        _storedCalibration = _savedSettings.Calibration is { IsValid: true, KpdVPerRad: > 0 } cal ? cal : null;
        SyncCalibrationFields();

        SampleRates = AudioCaptureSampleRates.Standard;

        StartStopCommand = new RelayCommand(ToggleCapture, () => SelectedDevice is not null);
        RefreshDevicesCommand = new RelayCommand(RefreshDevices);
        CalibrateCommand = new RelayCommand(() => _ = TryCalibrateNow(), () => IsCapturing);
        ClearCalibrationCommand = new RelayCommand(ClearCalibration, () => HasCalibration);
        ResetAverageCommand = new RelayCommand(ResetAverage);
        CaptureReferenceCommand = new RelayCommand(CaptureReference, () => _latestSnapshot is not null);
        ClearReferenceCommand = new RelayCommand(ClearReference, () => HasReferenceTrace);
        ExportCsvCommand = new RelayCommand(ExportCsv, () => _latestSnapshot is { PsdFrequenciesHz.Length: > 0 });

        _capture.SamplesAvailable += OnSamplesAvailable;
        _capture.ErrorOccurred += OnCaptureError;

        _uiTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _uiTimer.Tick += (_, _) => ScheduleAnalysis();
        RefreshDeviceMixFormat();
        UpdateMetricDisplay();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<AnalysisSnapshot>? SnapshotUpdated;
    public event Action? CaptureSessionStarted;
    public event Action? FftViewRangeChanged;
    public event Action? FftOverlayChanged;

    public IReadOnlyList<AudioDeviceInfo> Devices { get; }
    public int CaptureSampleRate => _capture.SampleRate;
    public IReadOnlyList<int> SampleRates { get; }
    public IReadOnlyList<int> InputChannels { get; } = [1, 2];

    public IReadOnlyList<EnumOption<FftDisplayMode>> FftDisplayModeOptions { get; } =
    [
        new(FftDisplayMode.MagnitudeDbfs, "Magnitude (dBFS)"),
        new(FftDisplayMode.PhaseNoiseDbcPerHz, "Phase Noise L(f)")
    ];

    public IReadOnlyList<EnumOption<FftWindowType>> WindowTypeOptions { get; } =
    [
        new(FftWindowType.Hann, "Hann"),
        new(FftWindowType.BlackmanHarris, "Blackman-Harris"),
        new(FftWindowType.FlatTop, "Flat-Top")
    ];

    public IReadOnlyList<int> AverageCountOptions { get; } = [1, 4, 8, 16, 32, 64];

    public IReadOnlyList<EnumOption<int>> AverageCountDisplayOptions { get; } =
    [
        new(1, "Avg: 1×"),
        new(4, "Avg: 4×"),
        new(8, "Avg: 8×"),
        new(16, "Avg: 16×"),
        new(32, "Avg: 32×"),
        new(64, "Avg: 64×")
    ];

    public IReadOnlyList<EnumOption<MainsMarkersMode>> MainsMarkersOptions { get; } =
    [
        new(MainsMarkersMode.Off, "Off"),
        new(MainsMarkersMode.Hz50, "50 Hz"),
        new(MainsMarkersMode.Hz60, "60 Hz")
    ];

    public bool TimeContinuousAutoscale
    {
        get => _savedSettings.TimeContinuousAutoscale;
        set
        {
            if (_savedSettings.TimeContinuousAutoscale == value)
            {
                return;
            }

            _savedSettings.TimeContinuousAutoscale = value;
            OnPropertyChanged();
            PersistSettings();
        }
    }

    public bool FftContinuousAutoscale
    {
        get => _savedSettings.FftContinuousAutoscale;
        set
        {
            if (_savedSettings.FftContinuousAutoscale == value)
            {
                return;
            }

            _savedSettings.FftContinuousAutoscale = value;
            OnPropertyChanged();
            PersistSettings();
        }
    }

    public bool FftLogXAxis
    {
        get => _savedSettings.FftLogXAxis;
        set
        {
            if (_savedSettings.FftLogXAxis == value)
            {
                return;
            }

            _savedSettings.FftLogXAxis = value;
            OnPropertyChanged();
            PersistSettings();
            FftViewRangeChanged?.Invoke();
        }
    }

    public FftDisplayMode SelectedFftDisplayMode
    {
        get => _savedSettings.FftDisplayMode;
        set
        {
            if (_savedSettings.FftDisplayMode == value)
            {
                return;
            }

            _savedSettings.FftDisplayMode = value;
            OnPropertyChanged();
            PersistSettings();
            FftViewRangeChanged?.Invoke();
        }
    }

    public FftWindowType SelectedWindowType
    {
        get => _settings.WindowType;
        set
        {
            if (_settings.WindowType == value)
            {
                return;
            }

            _settings.WindowType = value;
            _averager.Reset();
            OnPropertyChanged();
            OnPropertyChanged(nameof(CurrentAveragesText));
            NotifyOptionsMenuProperties();
            PersistSettings();
            RecomputeIfPaused();
        }
    }

    public bool IsWindowHann
    {
        get => SelectedWindowType == FftWindowType.Hann;
        set
        {
            if (value) SelectedWindowType = FftWindowType.Hann;
            else OnPropertyChanged();
        }
    }

    public bool IsWindowBlackmanHarris
    {
        get => SelectedWindowType == FftWindowType.BlackmanHarris;
        set
        {
            if (value) SelectedWindowType = FftWindowType.BlackmanHarris;
            else OnPropertyChanged();
        }
    }

    public bool IsWindowFlatTop
    {
        get => SelectedWindowType == FftWindowType.FlatTop;
        set
        {
            if (value) SelectedWindowType = FftWindowType.FlatTop;
            else OnPropertyChanged();
        }
    }

    public int SelectedAverageCount
    {
        get => _savedSettings.AverageCount;
        set
        {
            var clamped = Math.Clamp(value, 1, 64);
            if (_savedSettings.AverageCount == clamped)
            {
                return;
            }

            _savedSettings.AverageCount = clamped;
            _averager.TargetAverages = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CurrentAveragesText));
            OnPropertyChanged(nameof(ShowResetAverageButton));
            OnPropertyChanged(nameof(ShowAveragesProgress));
            PersistSettings();
        }
    }

    public string CurrentAveragesText =>
        SelectedAverageCount <= 1
            ? "Live"
            : $"{_averager.CurrentAverages}/{SelectedAverageCount}";

    public bool ShowResetAverageButton => SelectedAverageCount > 1 || MaxHoldEnabled;

    public bool ShowAveragesProgress => SelectedAverageCount > 1;

    public bool MaxHoldEnabled
    {
        get => _savedSettings.MaxHoldEnabled;
        set
        {
            if (_savedSettings.MaxHoldEnabled == value)
            {
                return;
            }

            _savedSettings.MaxHoldEnabled = value;
            if (value)
            {
                _averager.ResetMaxHold();
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowResetAverageButton));
            PersistSettings();
            RecomputeCurrentState();
        }
    }

    public bool HasReferenceTrace => _averager.HasReference;

    public string RefButtonLabel =>
        HasReferenceTrace && SubtractNoiseFloor ? "Ref (−) ▾"
        : HasReferenceTrace ? "Ref (●) ▾"
        : "Ref ▾";

    public bool SubtractNoiseFloor
    {
        get => _savedSettings.SubtractNoiseFloor;
        set
        {
            if (_savedSettings.SubtractNoiseFloor == value)
            {
                return;
            }

            _savedSettings.SubtractNoiseFloor = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RefButtonLabel));
            PersistSettings();
            RecomputeCurrentState();
        }
    }

    public MainsMarkersMode SelectedMainsMarkers
    {
        get => _savedSettings.MainsMarkers;
        set
        {
            if (_savedSettings.MainsMarkers == value)
            {
                return;
            }

            _savedSettings.MainsMarkers = value;
            OnPropertyChanged();
            NotifyOptionsMenuProperties();
            PersistSettings();
            FftOverlayChanged?.Invoke();
        }
    }

    public bool IsMainsOff
    {
        get => SelectedMainsMarkers == MainsMarkersMode.Off;
        set
        {
            if (value) SelectedMainsMarkers = MainsMarkersMode.Off;
            else OnPropertyChanged();
        }
    }

    public bool IsMains50Hz
    {
        get => SelectedMainsMarkers == MainsMarkersMode.Hz50;
        set
        {
            if (value) SelectedMainsMarkers = MainsMarkersMode.Hz50;
            else OnPropertyChanged();
        }
    }

    public bool IsMains60Hz
    {
        get => SelectedMainsMarkers == MainsMarkersMode.Hz60;
        set
        {
            if (value) SelectedMainsMarkers = MainsMarkersMode.Hz60;
            else OnPropertyChanged();
        }
    }

    public bool HasActiveOptionHighlight =>
        SelectedWindowType != FftWindowType.Hann || SelectedMainsMarkers != MainsMarkersMode.Off;

    public string OptionsToolTip
    {
        get
        {
            var win = WindowTypeOptions.FirstOrDefault(o => o.Value == SelectedWindowType)?.Label ?? SelectedWindowType.ToString();
            var mains = MainsMarkersOptions.FirstOrDefault(o => o.Value == SelectedMainsMarkers)?.Label ?? "Off";
            return $"FFT options — Window: {win} • Mains markers: {mains}";
        }
    }

    private void NotifyOptionsMenuProperties()
    {
        OnPropertyChanged(nameof(IsWindowHann));
        OnPropertyChanged(nameof(IsWindowBlackmanHarris));
        OnPropertyChanged(nameof(IsWindowFlatTop));
        OnPropertyChanged(nameof(IsMainsOff));
        OnPropertyChanged(nameof(IsMains50Hz));
        OnPropertyChanged(nameof(IsMains60Hz));
        OnPropertyChanged(nameof(HasActiveOptionHighlight));
        OnPropertyChanged(nameof(OptionsToolTip));
    }

    public bool HasCalibration => _storedCalibration is { KpdVPerRad: > 0 };

    public string CalibrationSourceLabel => _storedCalibration switch
    {
        { IsValid: true, KpdVPerRad: > 0, IsManual: true } => "Manual",
        { IsValid: true, KpdVPerRad: > 0 } => "Measured",
        _ => "Not set"
    };

    public string ManualVppText
    {
        get => _manualVppText;
        set
        {
            if (string.Equals(_manualVppText, value, StringComparison.Ordinal))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                ClearCalibration();
                return;
            }

            if (TryParsePositiveDouble(value, out var vpp))
            {
                ApplyManualCalibration(CalibrationService.FromManualVpp(vpp));
            }
            else
            {
                StatusText = "Enter a positive number for Vpp (FS).";
                SyncCalibrationFields();
            }
        }
    }

    public string ManualKpdText
    {
        get => _manualKpdText;
        set
        {
            if (string.Equals(_manualKpdText, value, StringComparison.Ordinal))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                ClearCalibration();
                return;
            }

            if (TryParsePositiveDouble(value, out var kpd))
            {
                ApplyManualCalibration(CalibrationService.FromManualKpd(kpd));
            }
            else
            {
                StatusText = "Enter a positive number for Kpd (FS/rad).";
                SyncCalibrationFields();
            }
        }
    }

    public AudioDeviceInfo? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (SetField(ref _selectedDevice, value))
            {
                _settings.DeviceId = value?.Id;
                PersistSettings();
                RefreshDeviceMixFormat();
                TryApplyDeviceMixRateDefault();
            }
        }
    }

    public int DeviceMixSampleRateHz => _deviceMixSampleRateHz;

    public int? ActualCaptureSampleRateHz => _actualCaptureSampleRateHz;

    public bool ShowSampleRateMismatchWarning =>
        _deviceMixSampleRateHz > 0 &&
        ((_actualCaptureSampleRateHz is int actual && actual != SelectedSampleRate) ||
         SelectedSampleRate != _deviceMixSampleRateHz);

    public string SampleRateMismatchToolTip =>
        _deviceMixSampleRateHz > 0
            ? SampleRateMismatchText.BuildToolTip(SelectedSampleRate, _deviceMixSampleRateHz)
            : string.Empty;

    public int SelectedInputChannel
    {
        get => _settings.InputChannel;
        set
        {
            var channel = Math.Max(1, value);
            if (_settings.InputChannel == channel)
            {
                return;
            }

            _settings.InputChannel = channel;
            OnPropertyChanged();
            PersistSettings();
        }
    }

    public int SelectedSampleRate
    {
        get => _settings.SampleRate;
        set
        {
            if (_settings.SampleRate == value)
            {
                return;
            }

            _settings.SampleRate = value;
            _averager.Reset();
            OnPropertyChanged();
            OnPropertyChanged(nameof(CurrentAveragesText));
            RebuildRingBuffer();
            PersistSettings();
            UpdateMetricDisplay();
            NotifySampleRateWarningProperties();
        }
    }

    public double FundamentalMHz
    {
        get => _settings.FundamentalHz / 1_000_000.0;
        set
        {
            if (!double.IsFinite(value))
            {
                OnPropertyChanged();
                return;
            }

            var clampedMhz = Math.Clamp(value, 0.001, 100_000.0);
            var hz = clampedMhz * 1_000_000.0;
            if (Math.Abs(_settings.FundamentalHz - hz) > double.Epsilon)
            {
                _settings.FundamentalHz = hz;
                PersistSettings();
                RecomputeCurrentState();
            }

            OnPropertyChanged();
        }
    }

    public int HarmonicNumber
    {
        get => _settings.HarmonicNumber;
        set
        {
            var clamped = Math.Clamp(value, 1, 1000);
            if (_settings.HarmonicNumber != clamped)
            {
                _settings.HarmonicNumber = clamped;
                PersistSettings();
                RecomputeCurrentState();
            }

            OnPropertyChanged();
        }
    }

    public double IntegrationLowHz
    {
        get => _settings.IntegrationBandLowHz;
        set
        {
            if (!double.IsFinite(value))
            {
                OnPropertyChanged();
                return;
            }

            var clamped = Math.Clamp(value, 0.0, 1_000_000.0);
            if (Math.Abs(_settings.IntegrationBandLowHz - clamped) > double.Epsilon)
            {
                _settings.IntegrationBandLowHz = clamped;
                PersistSettings();
                RecomputeCurrentState();
            }

            OnPropertyChanged();
        }
    }

    public double IntegrationHighHz
    {
        get => _settings.IntegrationBandHighHz;
        set
        {
            if (!double.IsFinite(value))
            {
                OnPropertyChanged();
                return;
            }

            var clamped = Math.Clamp(value, 0.0, 1_000_000.0);
            if (Math.Abs(_settings.IntegrationBandHighHz - clamped) > double.Epsilon)
            {
                _settings.IntegrationBandHighHz = clamped;
                PersistSettings();
                FftViewRangeChanged?.Invoke();
                RecomputeCurrentState();
            }

            OnPropertyChanged();
        }
    }

    public string IntegrationBandToolTip =>
        "Welch √(∫ PSD) band in Hz. Upper limit is capped at Nyquist (sample rate ÷ 2), e.g. 96 kHz at 192 kHz. Default 10 Hz–10 kHz excludes slow wander.";

    public string IntegratedJitterToolTip =>
        "Integrated jitter: √(∫ one-sided PSD) over the band above, via windowed Welch segments. Differs from time RMS when power is outside the band or at very low frequency.";

    public string RmsJitterToolTip =>
        "Time-domain RMS over the full capture window after one DC removal (all frequencies in the window). Soundcard AC coupling does not make this equal to integrated jitter.";

    public double FftViewMaxKHz
    {
        get => _settings.FftViewMaxHz / 1000.0;
        set
        {
            if (!double.IsFinite(value))
            {
                OnPropertyChanged();
                return;
            }

            var hz = value <= 0 ? 0 : Math.Clamp(value, 0.01, 1000.0) * 1000.0;
            if (Math.Abs(_settings.FftViewMaxHz - hz) > double.Epsilon)
            {
                _settings.FftViewMaxHz = hz;
                PersistSettings();
                RecomputeCurrentState();
                FftViewRangeChanged?.Invoke();
            }

            OnPropertyChanged();
        }
    }

    public double TimeWindowMs
    {
        get => _settings.TimeWindowMs;
        set
        {
            if (!double.IsFinite(value))
            {
                OnPropertyChanged();
                return;
            }

            var clamped = Math.Clamp(value, 10.0, 30_000.0);
            if (Math.Abs(_settings.TimeWindowMs - clamped) > double.Epsilon)
            {
                _settings.TimeWindowMs = clamped;
                _averager.Reset();
                OnPropertyChanged(nameof(CurrentAveragesText));
                RebuildRingBuffer();
                PersistSettings();
            }

            OnPropertyChanged();
        }
    }

    public bool IsCapturing
    {
        get => _isCapturing;
        private set
        {
            if (SetField(ref _isCapturing, value))
            {
                OnPropertyChanged(nameof(StartStopButtonText));
            }
        }
    }

    public string StartStopButtonText => IsCapturing ? "Stop" : "Start";

    public string StatusText
    {
        get => _statusText;
        private set => SetField(ref _statusText, value);
    }

    public void SetStatus(string message) => StatusText = message;

    public string PrimaryMetricTitle
    {
        get => _primaryMetricTitle;
        private set => SetField(ref _primaryMetricTitle, value);
    }

    public string PrimaryMetricValue
    {
        get => _primaryMetricValue;
        private set => SetField(ref _primaryMetricValue, value);
    }

    public string PrimaryMetricUnit
    {
        get => _primaryMetricUnit;
        private set => SetField(ref _primaryMetricUnit, value);
    }

    public string SecondaryMetricTitle
    {
        get => _secondaryMetricTitle;
        private set => SetField(ref _secondaryMetricTitle, value);
    }

    public string SecondaryMetricValue
    {
        get => _secondaryMetricValue;
        private set => SetField(ref _secondaryMetricValue, value);
    }

    public string SecondaryMetricUnit
    {
        get => _secondaryMetricUnit;
        private set => SetField(ref _secondaryMetricUnit, value);
    }

    public string DetailMetrics
    {
        get => _detailMetrics;
        private set => SetField(ref _detailMetrics, value);
    }

    public string DecadeBudgetText
    {
        get => _decadeBudgetText;
        private set => SetField(ref _decadeBudgetText, value);
    }

    public string TopSpursText
    {
        get => _topSpursText;
        private set => SetField(ref _topSpursText, value);
    }

    public bool ShowClipWarning
    {
        get => _showClipWarning;
        private set => SetField(ref _showClipWarning, value);
    }

    public ICommand StartStopCommand { get; }
    public ICommand RefreshDevicesCommand { get; }
    public ICommand CalibrateCommand { get; }
    public ICommand ClearCalibrationCommand { get; }
    public ICommand ResetAverageCommand { get; }
    public ICommand CaptureReferenceCommand { get; }
    public ICommand ClearReferenceCommand { get; }
    public ICommand ExportCsvCommand { get; }

    public AnalysisSnapshot? LatestSnapshot => _latestSnapshot;

    public JitterSnapshotData GetApiMetrics()
    {
        var snapshot = _latestSnapshot;
        var jitter = snapshot?.Jitter;
        var calibration = _storedCalibration ?? snapshot?.Calibration;

        return new JitterSnapshotData
        {
            JitterRmsFs = jitter?.IsValid == true ? jitter.SigmaTFs : null,
            IntegratedFs = jitter?.IsValid == true ? jitter.IntegratedTFs : null,
            SigmaVRms = jitter?.IsValid == true ? jitter.SigmaVRms : null,
            SigmaPhiRad = jitter?.IsValid == true ? jitter.SigmaPhiRad : null,
            HarmonicFrequencyHz = jitter?.IsValid == true ? jitter.HarmonicFrequencyHz : null,
            Calibrated = calibration is { KpdVPerRad: > 0 },
            Vpp = calibration?.Vpp,
            KpdVPerRad = calibration?.KpdVPerRad,
            IsClipping = jitter?.IsClipping ?? calibration?.IsClipping ?? false,
            IsValid = jitter?.IsValid ?? false,
            Message = jitter?.Message
        };
    }

    public void RefreshDevices()
    {
        var previousId = _selectedDevice?.Id ?? _settings.DeviceId;
        _devices.Clear();
        foreach (var device in AudioDeviceEnumerator.GetInputDevices())
        {
            _devices.Add(device);
        }

        SelectedDevice = ResolveDevice(previousId);
        RefreshDeviceMixFormat();
        StatusText = _devices.Count > 0
            ? $"Found {_devices.Count} input device(s)."
            : "No input devices found.";
    }

    private void ToggleCapture()
    {
        if (IsCapturing)
        {
            StopCapture();
        }
        else
        {
            StartCapture();
        }
    }

    private void StartCapture()
    {
        if (SelectedDevice is null)
        {
            StatusText = "Select an input device.";
            return;
        }

        try
        {
            Interlocked.Increment(ref _analysisGeneration);
            _averager.Reset();
            OnPropertyChanged(nameof(CurrentAveragesText));
            RebuildRingBuffer(SelectedSampleRate);
            _latestSnapshot = null;
            _lastSamples = null;
            CaptureSessionStarted?.Invoke();
            UpdateMetricDisplay();

            var requested = SelectedSampleRate;
            var result = _capture.Start(SelectedDevice.Id, requested, SelectedInputChannel - 1);
            if (result.HasMismatch)
            {
                RebuildRingBuffer(result.ActualSampleRateHz);
            }

            _actualCaptureSampleRateHz = result.ActualSampleRateHz;
            _uiTimer.Start();
            IsCapturing = true;
            StatusText = SampleRateMismatchText.BuildCaptureStatus(true, result);
            NotifySampleRateWarningProperties();
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
        }
    }

    private void StopCapture()
    {
        Interlocked.Increment(ref _analysisGeneration);
        _uiTimer.Stop();
        _capture.Stop();
        IsCapturing = false;
        _actualCaptureSampleRateHz = null;
        StatusText = string.Empty;
        NotifySampleRateWarningProperties();
    }

    public bool TryCalibrateNow()
    {
        var sampleRate = AnalysisSampleRate;
        var sampleCount = ComputeWindowSampleCount(sampleRate);
        var samples = _ringBuffer.CopyLatest(sampleCount);
        if (samples.Length < 64)
        {
            StatusText = "Not enough data to calibrate yet.";
            return false;
        }

        var calibration = CalibrationService.CalibrateFromVpp(samples);
        if (!calibration.IsValid || calibration.KpdVPerRad <= 0)
        {
            ShowClipWarning = calibration.IsClipping;
            StatusText = calibration.Message ?? "Calibration failed.";
            return false;
        }

        _storedCalibration = calibration;
        SyncCalibrationFields();
        StatusText = $"Calibrated Vpp={calibration.Vpp:F4} FS, Kpd={calibration.KpdVPerRad:F4} FS/rad";

        PersistSettings();
        RecomputeCurrentState();
        return true;
    }

    private void ApplyManualCalibration(PhaseDetectorCal calibration)
    {
        if (!calibration.IsValid || calibration.KpdVPerRad <= 0)
        {
            StatusText = calibration.Message ?? "Invalid calibration value.";
            SyncCalibrationFields();
            return;
        }

        _storedCalibration = calibration;
        SyncCalibrationFields();
        StatusText = $"Manual calibration: Vpp={calibration.Vpp:F4} FS, Kpd={calibration.KpdVPerRad:F4} FS/rad";
        PersistSettings();
        RecomputeCurrentState();
    }

    private void ClearCalibration()
    {
        _storedCalibration = null;
        SyncCalibrationFields();
        StatusText = "Calibration cleared.";
        PersistSettings();
        RecomputeCurrentState();
    }

    private void SyncCalibrationFields()
    {
        _manualVppText = _storedCalibration is { KpdVPerRad: > 0 } cal
            ? cal.Vpp.ToString("F4", CultureInfo.CurrentCulture)
            : string.Empty;
        _manualKpdText = _storedCalibration is { KpdVPerRad: > 0 } cal2
            ? cal2.KpdVPerRad.ToString("F4", CultureInfo.CurrentCulture)
            : string.Empty;

        OnPropertyChanged(nameof(ManualVppText));
        OnPropertyChanged(nameof(ManualKpdText));
        OnPropertyChanged(nameof(CalibrationSourceLabel));
        OnPropertyChanged(nameof(HasCalibration));
        CommandManager.InvalidateRequerySuggested();
    }

    private void ResetAverage()
    {
        _averager.Reset();
        OnPropertyChanged(nameof(CurrentAveragesText));
        StatusText = "Spectral average & max hold reset.";
        RecomputeIfPaused();
    }

    private void CaptureReference()
    {
        if (!_averager.CaptureReference())
        {
            StatusText = "Capture spectrum data before saving a reference trace.";
            return;
        }

        OnPropertyChanged(nameof(HasReferenceTrace));
        OnPropertyChanged(nameof(RefButtonLabel));
        CommandManager.InvalidateRequerySuggested();
        StatusText = "Reference / noise-floor trace captured.";
        RecomputeCurrentState();
    }

    private void ClearReference()
    {
        _averager.ClearReference();
        if (_savedSettings.SubtractNoiseFloor)
        {
            _savedSettings.SubtractNoiseFloor = false;
            OnPropertyChanged(nameof(SubtractNoiseFloor));
            PersistSettings();
        }

        OnPropertyChanged(nameof(HasReferenceTrace));
        OnPropertyChanged(nameof(RefButtonLabel));
        CommandManager.InvalidateRequerySuggested();
        StatusText = "Reference trace cleared.";
        RecomputeCurrentState();
    }

    private void ExportCsv()
    {
        var snapshot = _latestSnapshot;
        if (snapshot is null || snapshot.PsdFrequenciesHz.Length == 0)
        {
            StatusText = "No spectrum data available to export.";
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Export Jitter Spectrum CSV",
            Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
            DefaultExt = ".csv",
            FileName = $"jitter-spectrum-{DateTime.Now:yyyyMMdd-HHmmss}.csv"
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var settingsCopy = CreateAnalysisSettings((int)Math.Round(snapshot.SampleRate));
            var csv = NoiseAnalysis.ExportSnapshotCsv(snapshot, settingsCopy);
            File.WriteAllText(dialog.FileName, csv, Encoding.UTF8);
            StatusText = $"Exported CSV: {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex)
        {
            StatusText = $"CSV export failed: {ex.Message}";
        }
    }

    private void OnCaptureError(string message)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => StatusText = message, DispatcherPriority.DataBind);
            return;
        }

        StatusText = message;
    }

    private void OnSamplesAvailable(float[] samples)
    {
        _ringBuffer.Write(samples);
    }

    private void RecomputeCurrentState()
    {
        if (IsCapturing)
        {
            ScheduleAnalysis();
            return;
        }

        RecomputePausedSnapshot(advanceAverager: false);
    }

    private void RecomputeIfPaused()
    {
        if (!IsCapturing)
        {
            RecomputePausedSnapshot(advanceAverager: true);
        }
    }

    private void RecomputePausedSnapshot(bool advanceAverager)
    {
        var samples = _lastSamples;
        if (samples is null || samples.Length < 64)
        {
            UpdateMetricDisplay();
            return;
        }

        var sampleRate = _lastSampleRate > 0 ? _lastSampleRate : _settings.SampleRate;
        var analysisSettings = CreateAnalysisSettings(sampleRate);
        var snapshot = MeasurementEngine.AnalyzeWindow(
            samples,
            analysisSettings,
            _storedCalibration,
            _averager,
            MaxHoldEnabled,
            SubtractNoiseFloor,
            advanceAverager);

        _latestSnapshot = snapshot;
        OnPropertyChanged(nameof(CurrentAveragesText));
        SnapshotUpdated?.Invoke(snapshot);
        UpdateMetricDisplay();
        CommandManager.InvalidateRequerySuggested();
    }

    private void ScheduleAnalysis()
    {
        if (Interlocked.CompareExchange(ref _analysisInFlight, 1, 0) != 0)
        {
            return;
        }

        var sampleRate = AnalysisSampleRate;
        var sampleCount = ComputeWindowSampleCount(sampleRate);
        var analysisSettings = CreateAnalysisSettings(sampleRate);
        var calibration = _storedCalibration;
        var maxHold = MaxHoldEnabled;
        var subtractFloor = SubtractNoiseFloor;
        var generation = Volatile.Read(ref _analysisGeneration);

        Task.Run(() =>
        {
            try
            {
                var samples = _ringBuffer.CopyLatest(sampleCount);
                if (samples.Length < 64)
                {
                    return;
                }

                var snapshot = MeasurementEngine.AnalyzeWindow(
                    samples,
                    analysisSettings,
                    calibration,
                    _averager,
                    maxHold,
                    subtractFloor,
                    advanceAverager: true);

                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is null)
                {
                    return;
                }

                dispatcher.BeginInvoke(() =>
                {
                    if (generation != Volatile.Read(ref _analysisGeneration) || !IsCapturing)
                    {
                        return;
                    }

                    _lastSamples = samples;
                    _lastSampleRate = sampleRate;
                    _latestSnapshot = snapshot;
                    OnPropertyChanged(nameof(CurrentAveragesText));
                    SnapshotUpdated?.Invoke(snapshot);
                    UpdateMetricDisplay();
                    CommandManager.InvalidateRequerySuggested();
                }, DispatcherPriority.DataBind);
            }
            finally
            {
                Interlocked.Exchange(ref _analysisInFlight, 0);
            }
        });
    }

    private void UpdateMetricDisplay()
    {
        var sampleRate = AnalysisSampleRate;
        var (bandLowHz, bandHighHz) = IntegrationBand.Clamp(
            IntegrationLowHz,
            IntegrationHighHz,
            sampleRate);
        PrimaryMetricTitle = $"Integrated jitter ({bandLowHz:F0}–{bandHighHz:F0} Hz)";
        SecondaryMetricTitle = "Jitter RMS (full bandwidth)";
        PrimaryMetricUnit = "fs";
        SecondaryMetricUnit = "fs";

        if (_latestSnapshot is null)
        {
            PrimaryMetricValue = "—";
            SecondaryMetricValue = "—";
            DetailMetrics = _storedCalibration is null
                ? "Start capture, then Calibrate while unlocked or enter Vpp / Kpd."
                : FormatCalibrationDetail(_storedCalibration) + "\n\nWaiting for data...";
            DecadeBudgetText = "Waiting for spectrum data...";
            TopSpursText = "Waiting for spectrum data...";
            ShowClipWarning = false;
            return;
        }

        var jitter = _latestSnapshot.Jitter;
        if (jitter is null || !jitter.IsValid)
        {
            PrimaryMetricValue = "—";
            SecondaryMetricValue = "—";
            DetailMetrics = _storedCalibration is null
                ? "Click Calibrate while unlocked or enter Vpp / Kpd manually."
                : FormatCalibrationDetail(_storedCalibration) + "\n\n" +
                  (jitter?.Message ?? "Waiting for locked signal...");
            DecadeBudgetText = "Calibrate to view per-decade jitter budget.";
            TopSpursText = "Calibrate to detect discrete spurs.";
            ShowClipWarning = _latestSnapshot.Calibration?.IsClipping == true;
            return;
        }

        var avgLine = _latestSnapshot.TargetAverages > 1
            ? $"Averages: {_latestSnapshot.CurrentAverages}/{_latestSnapshot.TargetAverages} ({_latestSnapshot.WindowType})"
            : $"Window: {_latestSnapshot.WindowType}";
        if (_latestSnapshot.NoiseFloorSubtracted)
        {
            avgLine += " • Floor sub";
        }

        PrimaryMetricValue = jitter.IntegratedTFs.ToString("F1");
        SecondaryMetricValue = jitter.SigmaTFs.ToString("F1");
        DetailMetrics =
            $"RMS error: {jitter.SigmaVRms * 1000:F3} mFS\n" +
            $"Phase: {jitter.SigmaPhiRad * 1000:F2} mrad\n" +
            $"Harmonic: {jitter.HarmonicFrequencyHz / 1e6:F3} MHz\n" +
            avgLine +
            (jitter.Message is not null ? $"\n{jitter.Message}" : string.Empty);

        DecadeBudgetText = FormatDecadeBudget(_latestSnapshot.DecadeBudget);
        TopSpursText = FormatTopSpurs(_latestSnapshot.TopSpurs);
        ShowClipWarning = jitter.IsClipping;
    }

    private static string FormatDecadeBudget(IReadOnlyList<DecadeJitterEntry> budget)
    {
        if (budget.Count == 0)
        {
            return "No bins in selected integration band.";
        }

        var sb = new StringBuilder();
        for (var i = 0; i < budget.Count; i++)
        {
            var entry = budget[i];
            if (i > 0)
            {
                sb.AppendLine();
            }

            var range = $"{NoiseAnalysis.FormatFrequencyShort(entry.LowHz)}–{NoiseAnalysis.FormatFrequencyShort(entry.HighHz)}";
            sb.Append($"{range,-15} {entry.JitterFs,6:F1} fs ({entry.VariancePercent,4:F0}%)");
        }

        return sb.ToString();
    }

    private static string FormatTopSpurs(IReadOnlyList<SpurEntry> spurs)
    {
        if (spurs.Count == 0)
        {
            return "No discrete spurs > 6 dB above floor.";
        }

        var sb = new StringBuilder();
        for (var i = 0; i < spurs.Count; i++)
        {
            var spur = spurs[i];
            if (i > 0)
            {
                sb.AppendLine();
            }

            var freq = NoiseAnalysis.FormatFrequencyShort(spur.FrequencyHz);
            sb.Append($"{freq,-10} {spur.PhaseNoiseDbcPerHz,6:F1} dBc/Hz ({spur.JitterFs,5:F1} fs)");
        }

        return sb.ToString();
    }

    private static string FormatCalibrationDetail(PhaseDetectorCal? calibration)
    {
        if (calibration is null)
        {
            return "Calibration: not set";
        }

        var source = calibration.IsManual ? "manual" : "measured";
        return
            $"Calibration ({source}, FS):\n" +
            $"Vpp: {calibration.Vpp:F4} FS\n" +
            $"Kpd: {calibration.KpdVPerRad:F4} FS/rad";
    }

    private static bool TryParsePositiveDouble(string text, out double value)
    {
        var trimmed = text.Trim();
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out value) &&
            double.IsFinite(value) &&
            value > 1e-9)
        {
            return true;
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value) &&
            value > 1e-9)
        {
            return true;
        }

        value = 0;
        return false;
    }

    private void RebuildRingBuffer(int? sampleRate = null)
    {
        var capacity = ComputeRingCapacity(sampleRate ?? AnalysisSampleRate, _settings.TimeWindowMs);
        _ringBuffer.Resize(capacity);
    }

    private int ComputeWindowSampleCount(int sampleRate)
    {
        var windowMs = double.IsFinite(_settings.TimeWindowMs) && _settings.TimeWindowMs > 0
            ? _settings.TimeWindowMs
            : 100.0;
        var desired = Math.Round(Math.Max(1, sampleRate) * (windowMs / 1000.0));
        return (int)Math.Clamp(desired, 64, MaxRingCapacity);
    }

    private static int ComputeRingCapacity(int sampleRate, double timeWindowMs)
    {
        var rate = Math.Max(1, sampleRate);
        var windowMs = double.IsFinite(timeWindowMs) && timeWindowMs > 0 ? timeWindowMs : 100.0;
        var desired = Math.Ceiling(rate * (windowMs / 1000.0) * 2.0);
        if (desired <= MinRingCapacity)
        {
            return MinRingCapacity;
        }

        return desired >= MaxRingCapacity ? MaxRingCapacity : (int)desired;
    }

    private int AnalysisSampleRate => IsCapturing ? _capture.SampleRate : _settings.SampleRate;

    private AppSettings CreateAnalysisSettings(int sampleRate) => new()
    {
        FundamentalHz = _settings.FundamentalHz,
        HarmonicNumber = _settings.HarmonicNumber,
        SampleRate = sampleRate,
        IntegrationBandLowHz = _settings.IntegrationBandLowHz,
        IntegrationBandHighHz = _settings.IntegrationBandHighHz,
        TimeWindowMs = _settings.TimeWindowMs,
        DeviceId = _settings.DeviceId,
        InputChannel = _settings.InputChannel,
        FftViewMaxHz = _settings.FftViewMaxHz,
        WindowType = _settings.WindowType
    };

    private AudioDeviceInfo? ResolveDevice(string? deviceId)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            var match = Devices.FirstOrDefault(d => d.Id == deviceId);
            if (match is not null)
            {
                return match;
            }
        }

        return Devices.FirstOrDefault(d =>
            d.Name.Contains("Focusrite", StringComparison.OrdinalIgnoreCase)) ?? Devices.FirstOrDefault();
    }

    private static void CopyMeasurementSettings(AppSettings source, AppSettings target)
    {
        target.FundamentalHz = source.FundamentalHz;
        target.HarmonicNumber = source.HarmonicNumber;
        target.SampleRate = source.SampleRate;
        target.IntegrationBandLowHz = source.IntegrationBandLowHz;
        target.IntegrationBandHighHz = source.IntegrationBandHighHz;
        target.TimeWindowMs = source.TimeWindowMs;
        target.FftViewMaxHz = source.FftViewMaxHz;
        target.DeviceId = source.DeviceId;
        target.InputChannel = source.InputChannel;
        target.WindowType = source.WindowType;
    }

    private void PersistSettings()
    {
        CopyMeasurementSettings(_settings, _savedSettings.Measurement);
        _savedSettings.Calibration = _storedCalibration is { KpdVPerRad: > 0 } ? _storedCalibration : null;
        SettingsStore.Save(_savedSettings);
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private void RefreshDeviceMixFormat()
    {
        try
        {
            var mix = WasapiCaptureFormat.GetCaptureMixFormat(_settings.DeviceId);
            _deviceMixSampleRateHz = mix.SampleRateHz;
        }
        catch
        {
            _deviceMixSampleRateHz = 0;
        }

        NotifySampleRateWarningProperties();
    }

    private void TryApplyDeviceMixRateDefault()
    {
        if (_deviceMixSampleRateHz > 0 && SampleRates.Contains(_deviceMixSampleRateHz))
        {
            SelectedSampleRate = _deviceMixSampleRateHz;
        }
    }

    private void NotifySampleRateWarningProperties()
    {
        OnPropertyChanged(nameof(ShowSampleRateMismatchWarning));
        OnPropertyChanged(nameof(SampleRateMismatchToolTip));
        OnPropertyChanged(nameof(DeviceMixSampleRateHz));
        OnPropertyChanged(nameof(ActualCaptureSampleRateHz));
    }

    public void Dispose()
    {
        _uiTimer.Stop();
        _capture.Dispose();
        PersistSettings();
    }
}
