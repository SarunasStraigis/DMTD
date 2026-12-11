namespace JitterMeasurement.Core;

public sealed class SpectralAveragerResult
{
    public double[] MagnitudeDb { get; init; } = Array.Empty<double>();
    public double[] Psd { get; init; } = Array.Empty<double>();
    public double[] MaxHoldMagnitudeDb { get; init; } = Array.Empty<double>();
    public double[] MaxHoldPsd { get; init; } = Array.Empty<double>();
    public double[] ReferenceMagFrequenciesHz { get; init; } = Array.Empty<double>();
    public double[] ReferenceMagnitudeDb { get; init; } = Array.Empty<double>();
    public double[] ReferencePsdFrequenciesHz { get; init; } = Array.Empty<double>();
    public double[] ReferencePsd { get; init; } = Array.Empty<double>();
    public int CurrentAverages { get; init; }
    public int TargetAverages { get; init; }
    public bool HasReference { get; init; }
    public bool NoiseFloorSubtracted { get; init; }
}

/// <summary>
/// Thread-safe power-domain spectral averager with Max Hold and Reference / Noise-Floor capture.
/// Averages magnitude spectra in linear power (10^(dB/10)) and Welch PSD in linear FS^2/Hz.
/// Uses exact linear averaging up to TargetAverages frames, then exponential moving averaging (alpha = 1 / TargetAverages).
/// </summary>
public sealed class SpectralAverager
{
    private const double MinPowerFloor = 1e-20;
    private const double MinDbFloor = -200.0;

    private readonly object _sync = new();

    private int _targetAverages = 1;
    private int _frameCount;
    private double _lastSampleRate;
    private FftWindowType _lastWindowType;

    private double[] _lastMagFreqs = Array.Empty<double>();
    private double[] _avgMagPower = Array.Empty<double>();
    private double[] _maxHoldMagPower = Array.Empty<double>();

    private double[] _lastPsdFreqs = Array.Empty<double>();
    private double[] _avgPsd = Array.Empty<double>();
    private double[] _maxHoldPsd = Array.Empty<double>();

    private double _refSampleRate;
    private double[] _refMagFreqs = Array.Empty<double>();
    private double[] _refMagPower = Array.Empty<double>();
    private double[] _refPsdFreqs = Array.Empty<double>();
    private double[] _refPsd = Array.Empty<double>();

    public int TargetAverages
    {
        get
        {
            lock (_sync)
            {
                return _targetAverages;
            }
        }
        set
        {
            var clamped = Math.Clamp(value, 1, 1024);
            lock (_sync)
            {
                if (_targetAverages == clamped)
                {
                    return;
                }

                _targetAverages = clamped;
                if (clamped == 1)
                {
                    _frameCount = 0;
                    _avgMagPower = Array.Empty<double>();
                    _avgPsd = Array.Empty<double>();
                }
                else if (_frameCount > clamped)
                {
                    _frameCount = clamped;
                }
            }
        }
    }

    public int CurrentAverages
    {
        get
        {
            lock (_sync)
            {
                return Math.Min(_frameCount, _targetAverages);
            }
        }
    }

    public bool HasReference
    {
        get
        {
            lock (_sync)
            {
                return _refMagPower.Length > 0 || _refPsd.Length > 0;
            }
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            ResetRunningStateLocked();
        }
    }

    public void ResetMaxHold()
    {
        lock (_sync)
        {
            _maxHoldMagPower = Array.Empty<double>();
            _maxHoldPsd = Array.Empty<double>();
        }
    }

    public bool CaptureReference()
    {
        lock (_sync)
        {
            if (_avgMagPower.Length == 0 && _avgPsd.Length == 0)
            {
                return false;
            }

            _refSampleRate = _lastSampleRate;
            _refMagFreqs = (double[])_lastMagFreqs.Clone();
            _refMagPower = (double[])_avgMagPower.Clone();
            _refPsdFreqs = (double[])_lastPsdFreqs.Clone();
            _refPsd = (double[])_avgPsd.Clone();
            return true;
        }
    }

    public void ClearReference()
    {
        lock (_sync)
        {
            _refSampleRate = 0;
            _refMagFreqs = Array.Empty<double>();
            _refMagPower = Array.Empty<double>();
            _refPsdFreqs = Array.Empty<double>();
            _refPsd = Array.Empty<double>();
        }
    }

    public SpectralAveragerResult Update(
        double[] magFreqs,
        double[] magDb,
        double[] psdFreqs,
        double[] psd,
        double sampleRate,
        FftWindowType windowType,
        bool maxHoldEnabled,
        bool subtractNoiseFloor)
    {
        lock (_sync)
        {
            if (ShouldResetLocked(magDb.Length, psd.Length, sampleRate, windowType))
            {
                ResetRunningStateLocked();
            }

            _lastSampleRate = sampleRate;
            _lastWindowType = windowType;
            _lastMagFreqs = magFreqs.Length > 0 ? (double[])magFreqs.Clone() : Array.Empty<double>();
            _lastPsdFreqs = psdFreqs.Length > 0 ? (double[])psdFreqs.Clone() : Array.Empty<double>();

            _frameCount++;
            var alpha = _targetAverages <= 1
                ? 1.0
                : _frameCount <= _targetAverages
                    ? 1.0 / _frameCount
                    : 1.0 / _targetAverages;

            UpdateMagPowerLocked(magDb, alpha, maxHoldEnabled);
            UpdatePsdLocked(psd, alpha, maxHoldEnabled);

            return BuildResultLocked(sampleRate, maxHoldEnabled, subtractNoiseFloor);
        }
    }

    /// <summary>
    /// Re-evaluates the current averaged/max-hold/reference output without advancing the averaging state.
    /// Falls back to the provided raw arrays when no frames have been averaged yet.
    /// </summary>
    public SpectralAveragerResult GetSnapshot(
        double[] fallbackMagFreqs,
        double[] fallbackMagDb,
        double[] fallbackPsdFreqs,
        double[] fallbackPsd,
        double sampleRate,
        FftWindowType windowType,
        bool maxHoldEnabled,
        bool subtractNoiseFloor)
    {
        lock (_sync)
        {
            if (_frameCount == 0 ||
                ShouldResetLocked(fallbackMagDb.Length, fallbackPsd.Length, sampleRate, windowType))
            {
                return Update(
                    fallbackMagFreqs,
                    fallbackMagDb,
                    fallbackPsdFreqs,
                    fallbackPsd,
                    sampleRate,
                    windowType,
                    maxHoldEnabled,
                    subtractNoiseFloor);
            }

            return BuildResultLocked(sampleRate, maxHoldEnabled, subtractNoiseFloor);
        }
    }

    private bool ShouldResetLocked(int magLength, int psdLength, double sampleRate, FftWindowType windowType) =>
        _frameCount > 0 &&
        (Math.Abs(_lastSampleRate - sampleRate) > 1e-6 ||
         _lastWindowType != windowType ||
         _avgMagPower.Length != magLength ||
         _avgPsd.Length != psdLength);

    private void ResetRunningStateLocked()
    {
        _frameCount = 0;
        _avgMagPower = Array.Empty<double>();
        _maxHoldMagPower = Array.Empty<double>();
        _avgPsd = Array.Empty<double>();
        _maxHoldPsd = Array.Empty<double>();
    }

    private void UpdateMagPowerLocked(double[] magDb, double alpha, bool maxHoldEnabled)
    {
        if (magDb.Length == 0)
        {
            _avgMagPower = Array.Empty<double>();
            _maxHoldMagPower = Array.Empty<double>();
            return;
        }

        if (_avgMagPower.Length != magDb.Length)
        {
            _avgMagPower = new double[magDb.Length];
            for (var i = 0; i < magDb.Length; i++)
            {
                _avgMagPower[i] = DbToLinearPower(magDb[i]);
            }
        }
        else if (alpha >= 1.0)
        {
            for (var i = 0; i < magDb.Length; i++)
            {
                _avgMagPower[i] = DbToLinearPower(magDb[i]);
            }
        }
        else
        {
            for (var i = 0; i < magDb.Length; i++)
            {
                var p = DbToLinearPower(magDb[i]);
                _avgMagPower[i] += alpha * (p - _avgMagPower[i]);
            }
        }

        if (maxHoldEnabled)
        {
            if (_maxHoldMagPower.Length != _avgMagPower.Length)
            {
                _maxHoldMagPower = (double[])_avgMagPower.Clone();
            }
            else
            {
                for (var i = 0; i < _avgMagPower.Length; i++)
                {
                    if (_avgMagPower[i] > _maxHoldMagPower[i])
                    {
                        _maxHoldMagPower[i] = _avgMagPower[i];
                    }
                }
            }
        }
    }

    private void UpdatePsdLocked(double[] psd, double alpha, bool maxHoldEnabled)
    {
        if (psd.Length == 0)
        {
            _avgPsd = Array.Empty<double>();
            _maxHoldPsd = Array.Empty<double>();
            return;
        }

        if (_avgPsd.Length != psd.Length)
        {
            _avgPsd = new double[psd.Length];
            for (var i = 0; i < psd.Length; i++)
            {
                _avgPsd[i] = Math.Max(0.0, psd[i]);
            }
        }
        else if (alpha >= 1.0)
        {
            for (var i = 0; i < psd.Length; i++)
            {
                _avgPsd[i] = Math.Max(0.0, psd[i]);
            }
        }
        else
        {
            for (var i = 0; i < psd.Length; i++)
            {
                var value = Math.Max(0.0, psd[i]);
                _avgPsd[i] += alpha * (value - _avgPsd[i]);
            }
        }

        if (maxHoldEnabled)
        {
            if (_maxHoldPsd.Length != _avgPsd.Length)
            {
                _maxHoldPsd = (double[])_avgPsd.Clone();
            }
            else
            {
                for (var i = 0; i < _avgPsd.Length; i++)
                {
                    if (_avgPsd[i] > _maxHoldPsd[i])
                    {
                        _maxHoldPsd[i] = _avgPsd[i];
                    }
                }
            }
        }
    }

    private SpectralAveragerResult BuildResultLocked(double sampleRate, bool maxHoldEnabled, bool subtractNoiseFloor)
    {
        var canSubtractMag = subtractNoiseFloor &&
                             _refMagPower.Length > 0 &&
                             _refMagPower.Length == _avgMagPower.Length &&
                             Math.Abs(_refSampleRate - sampleRate) < 1e-3;

        var canSubtractPsd = subtractNoiseFloor &&
                             _refPsd.Length > 0 &&
                             _refPsd.Length == _avgPsd.Length &&
                             Math.Abs(_refSampleRate - sampleRate) < 1e-3;

        var magDbOut = new double[_avgMagPower.Length];
        for (var i = 0; i < _avgMagPower.Length; i++)
        {
            var power = canSubtractMag
                ? Math.Max(MinPowerFloor, _avgMagPower[i] - _refMagPower[i])
                : _avgMagPower[i];
            magDbOut[i] = LinearPowerToDb(power);
        }

        var psdOut = new double[_avgPsd.Length];
        for (var i = 0; i < _avgPsd.Length; i++)
        {
            psdOut[i] = canSubtractPsd
                ? Math.Max(0.0, _avgPsd[i] - _refPsd[i])
                : _avgPsd[i];
        }

        var maxMagDbOut = Array.Empty<double>();
        var maxPsdOut = Array.Empty<double>();
        if (maxHoldEnabled)
        {
            if (_maxHoldMagPower.Length > 0)
            {
                maxMagDbOut = new double[_maxHoldMagPower.Length];
                for (var i = 0; i < _maxHoldMagPower.Length; i++)
                {
                    var power = canSubtractMag && _refMagPower.Length == _maxHoldMagPower.Length
                        ? Math.Max(MinPowerFloor, _maxHoldMagPower[i] - _refMagPower[i])
                        : _maxHoldMagPower[i];
                    maxMagDbOut[i] = LinearPowerToDb(power);
                }
            }

            if (_maxHoldPsd.Length > 0)
            {
                maxPsdOut = new double[_maxHoldPsd.Length];
                for (var i = 0; i < _maxHoldPsd.Length; i++)
                {
                    maxPsdOut[i] = canSubtractPsd && _refPsd.Length == _maxHoldPsd.Length
                        ? Math.Max(0.0, _maxHoldPsd[i] - _refPsd[i])
                        : _maxHoldPsd[i];
                }
            }
        }

        var refMagDb = _refMagPower.Length > 0 ? new double[_refMagPower.Length] : Array.Empty<double>();
        for (var i = 0; i < _refMagPower.Length; i++)
        {
            refMagDb[i] = LinearPowerToDb(_refMagPower[i]);
        }

        return new SpectralAveragerResult
        {
            MagnitudeDb = magDbOut,
            Psd = psdOut,
            MaxHoldMagnitudeDb = maxMagDbOut,
            MaxHoldPsd = maxPsdOut,
            ReferenceMagFrequenciesHz = _refMagFreqs.Length > 0 ? (double[])_refMagFreqs.Clone() : Array.Empty<double>(),
            ReferenceMagnitudeDb = refMagDb,
            ReferencePsdFrequenciesHz = _refPsdFreqs.Length > 0 ? (double[])_refPsdFreqs.Clone() : Array.Empty<double>(),
            ReferencePsd = _refPsd.Length > 0 ? (double[])_refPsd.Clone() : Array.Empty<double>(),
            CurrentAverages = Math.Min(_frameCount, _targetAverages),
            TargetAverages = _targetAverages,
            HasReference = _refMagPower.Length > 0 || _refPsd.Length > 0,
            NoiseFloorSubtracted = canSubtractMag || canSubtractPsd
        };
    }

    private static double DbToLinearPower(double db) =>
        double.IsFinite(db) && db > MinDbFloor
            ? Math.Pow(10.0, db / 10.0)
            : MinPowerFloor;

    private static double LinearPowerToDb(double power) =>
        power > MinPowerFloor
            ? 10.0 * Math.Log10(power)
            : MinDbFloor;
}
