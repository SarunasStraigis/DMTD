using JitterMeasurement.Core;
using JitterMeasurement.Core.Models;
using JitterMeasurement.Module.Api;
using JitterMeasurement.Module.Services;
using PhaseLab.UI;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace JitterMeasurement.Module.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private const int MinRingCapacity = 8192;
    private const int MaxRingCapacity = 12_000_000;

    private readonly AudioCaptureService _capture = new();
    private readonly AudioRingBuffer _ringBuffer;
    private readonly DispatcherTimer _uiTimer;
    private readonly AppSettings _settings = new();
    private readonly SavedSettings _savedSettings;
    private readonly ObservableCollection<AudioDeviceInfo> _devices = new();

    private PhaseDetectorCal? _storedCalibration;
    private AnalysisSnapshot? _latestSnapshot;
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
    private bool _showClipWarning;
    private int _deviceMixSampleRateHz;
    private int? _actualCaptureSampleRateHz;
    private int _analysisInFlight;
    private int _analysisGeneration;

    public MainViewModel()
    {
        _savedSettings = SettingsStore.Load();
        CopyMeasurementSettings(_savedSettings.Measurement, _settings);

        _ringBuffer = new AudioRingBuffer(ComputeRingCapacity(_settings.SampleRate, _settings.TimeWindowMs));

        Devices = _devices;
        foreach (var device in AudioCaptureService.GetInputDevices())
        {
            _devices.Add(device);
        }

        _selectedDevice = ResolveDevice(_settings.DeviceId);
        _storedCalibration = _savedSettings.Calibration is { IsValid: true, KpdVPerRad: > 0 } cal ? cal : null;

        SampleRates = new[] { 44100, 48000, 88200, 96000, 176400, 192000 };

        StartStopCommand = new RelayCommand(ToggleCapture, () => SelectedDevice is not null);
        RefreshDevicesCommand = new RelayCommand(RefreshDevices);
        CalibrateCommand = new RelayCommand(() => _ = TryCalibrateNow(), () => IsCapturing);

        _capture.SamplesAvailable += OnSamplesAvailable;
        _capture.ErrorOccurred += OnCaptureError;

        _uiTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _uiTimer.Tick += (_, _) => ScheduleAnalysis();
        RefreshDeviceMixFormat();
    }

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

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<AnalysisSnapshot>? SnapshotUpdated;
    public event Action? CaptureSessionStarted;
    public event Action? FftViewRangeChanged;

    public IReadOnlyList<AudioDeviceInfo> Devices { get; }
    public int CaptureSampleRate => _capture.SampleRate;
    public IReadOnlyList<int> SampleRates { get; }
    public IReadOnlyList<int> InputChannels { get; } = new[] { 1, 2 };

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
            OnPropertyChanged();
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
                UpdateMetricDisplay();
                PersistSettings();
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
                UpdateMetricDisplay();
                PersistSettings();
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
                UpdateMetricDisplay();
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
                UpdateMetricDisplay();
            }

            OnPropertyChanged();
        }
    }

    public string IntegrationBandToolTip =>
        "Welch √(∫ PSD) band in Hz. Upper limit is capped at Nyquist (sample rate ÷ 2), e.g. 96 kHz at 192 kHz. Default 10 Hz–10 kHz excludes slow wander.";

    public string IntegratedJitterToolTip =>
        "Integrated jitter: √(∫ one-sided PSD) over the band above, via Hann-windowed Welch segments. Differs from time RMS when power is outside the band or at very low frequency.";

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

    public bool ShowClipWarning
    {
        get => _showClipWarning;
        private set => SetField(ref _showClipWarning, value);
    }

    public ICommand StartStopCommand { get; }
    public ICommand RefreshDevicesCommand { get; }
    public ICommand CalibrateCommand { get; }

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
        foreach (var device in AudioCaptureService.GetInputDevices())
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
            RebuildRingBuffer(SelectedSampleRate);
            _latestSnapshot = null;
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
        StatusText = $"Calibrated Vpp={calibration.Vpp:F4} FS, Kpd={calibration.KpdVPerRad:F4} FS/rad";

        PersistSettings();
        ScheduleAnalysis();
        return true;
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

                var snapshot = MeasurementEngine.AnalyzeWindow(samples, analysisSettings, calibration);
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

                    _latestSnapshot = snapshot;
                    SnapshotUpdated?.Invoke(snapshot);
                    UpdateMetricDisplay();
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
                ? "Start capture, then Calibrate while unlocked."
                : FormatCalibrationDetail(_storedCalibration) + "\n\nWaiting for data...";
            ShowClipWarning = false;
            return;
        }

        var jitter = _latestSnapshot.Jitter;
        if (jitter is null || !jitter.IsValid)
        {
            PrimaryMetricValue = "—";
            SecondaryMetricValue = "—";
            DetailMetrics = _storedCalibration is null
                ? "Click Calibrate while unlocked to set Vpp."
                : FormatCalibrationDetail(_storedCalibration) + "\n\n" +
                  (jitter?.Message ?? "Waiting for locked signal...");
            ShowClipWarning = _latestSnapshot.Calibration?.IsClipping == true;
            return;
        }

        PrimaryMetricValue = jitter.IntegratedTFs.ToString("F1");
        SecondaryMetricValue = jitter.SigmaTFs.ToString("F1");
        DetailMetrics =
            $"RMS error: {jitter.SigmaVRms * 1000:F3} mFS\n" +
            $"Phase: {jitter.SigmaPhiRad * 1000:F2} mrad\n" +
            $"Harmonic: {jitter.HarmonicFrequencyHz / 1e6:F3} MHz\n\n" +
            FormatCalibrationDetail(_storedCalibration) +
            (jitter.Message is not null ? $"\n\n{jitter.Message}" : string.Empty);
        ShowClipWarning = jitter.IsClipping;
    }

    private static string FormatCalibrationDetail(PhaseDetectorCal? calibration)
    {
        if (calibration is null)
        {
            return "Calibration: not set";
        }

        return
            $"Calibration (normalized FS):\n" +
            $"Vpp: {calibration.Vpp:F4} FS\n" +
            $"Kpd: {calibration.KpdVPerRad:F4} FS/rad";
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
        FftViewMaxHz = _settings.FftViewMaxHz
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

internal sealed class RelayCommand : ICommand
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

    public void Execute(object? parameter) => _execute();
}
