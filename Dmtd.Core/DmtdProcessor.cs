using MathNet.Numerics.IntegralTransforms;
using System.Numerics;

namespace Dmtd.Core;

public sealed class DmtdProcessor
{
    private readonly int _sampleRate;
    private readonly double _beatFrequency;
    private readonly double _refFrequency;
    private readonly FreqEstimator _freqEstimator;
    private readonly FreqSource _freqSource;
    private readonly double _iqMinMag;
    private readonly IqWindow _iqWindow;

    private double? _prevRawA;
    private double? _prevRawB;
    private double _unwrapOffsetA;
    private double _unwrapOffsetB;
    private double? _prevRawDiff;
    private double _unwrapOffsetDiff;
    private double? _lastEstimatedFreq;
    private Complex[]? _fftBuffer;
    private double[]? _fftMag;

    public DmtdProcessor(DmtdSettings settings)
    {
        _sampleRate = settings.SampleRate;
        _beatFrequency = settings.BeatFrequency;
        _refFrequency = settings.RefFrequency;
        _freqEstimator = settings.FreqEstimator;
        _freqSource = settings.FreqSource;
        _iqMinMag = settings.IqMinMag;
        _iqWindow = settings.IqWindow;
    }

    public void Reset()
    {
        _prevRawA = null;
        _prevRawB = null;
        _unwrapOffsetA = 0;
        _unwrapOffsetB = 0;
        _prevRawDiff = null;
        _unwrapOffsetDiff = 0;
        _lastEstimatedFreq = null;
    }

    public DspUnwrapState ExportUnwrapState(DmtdSettings settings) =>
        new()
        {
            SampleRate = settings.SampleRate,
            FreqEstimator = settings.FreqEstimator,
            PrevRawA = _prevRawA,
            PrevRawB = _prevRawB,
            UnwrapOffsetA = _unwrapOffsetA,
            UnwrapOffsetB = _unwrapOffsetB,
            PrevRawDiff = _prevRawDiff,
            UnwrapOffsetDiff = _unwrapOffsetDiff,
            LastEstimatedFreq = _lastEstimatedFreq
        };

    public void RestoreUnwrapState(DspUnwrapState state)
    {
        RestorePhaseUnwrap(state);
        _lastEstimatedFreq = state.LastEstimatedFreq;
    }

    /// <summary>Restores IQ unwrap continuity only; beat tracking re-acquires from the spectrum.</summary>
    public void RestorePhaseUnwrap(DspUnwrapState state)
    {
        _prevRawA = state.PrevRawA;
        _prevRawB = state.PrevRawB;
        _unwrapOffsetA = state.UnwrapOffsetA;
        _unwrapOffsetB = state.UnwrapOffsetB;

        if (state.PrevRawDiff is not null)
        {
            _prevRawDiff = state.PrevRawDiff;
            _unwrapOffsetDiff = state.UnwrapOffsetDiff;
        }
        else if (state.PrevRawA is not null && state.PrevRawB is not null)
        {
            _prevRawDiff = PhaseMath.WrapPrincipal(state.PrevRawA.Value - state.PrevRawB.Value);
            _unwrapOffsetDiff = 0;
        }
        else
        {
            _prevRawDiff = null;
            _unwrapOffsetDiff = 0;
        }
    }

    public void ResetFrequencyTracking() => _lastEstimatedFreq = null;

    /// <summary>
    /// Demodulates stereo beat signals with block IQ.
    /// Sign convention: mixing with +cos/+sin yields arg(Z_A * conj(Z_B)) = phi_IF_B - phi_IF_A,
    /// which equals RF phase (phi_RF_A - phi_RF_B) under high-side LO injection (f_LO &gt; f_RF).
    /// </summary>
    public BlockProcessResult ProcessBlock(ReadOnlySpan<float> chA, ReadOnlySpan<float> chB)
    {
        var n = Math.Min(chA.Length, chB.Length);
        if (n <= 0)
        {
            throw new ArgumentException("Empty block.");
        }

        var beatFreq = EstimateFrequency(chA, chB, n);
        var (phaseDiffRad, unwrappedA, unwrappedB) = BlockIqDemodulate(chA, chB, n, beatFreq);

        var psPerRad = PhaseMath.PsPerRad(_refFrequency);
        var phaseDiffPs = phaseDiffRad * psPerRad;

        var degPerRad = 180.0 / Math.PI;
        return new BlockProcessResult
        {
            PhaseDiffRad = phaseDiffRad,
            PhaseDiffPs = phaseDiffPs,
            BeatFreq = beatFreq,
            PhaseAPs = unwrappedA * psPerRad,
            PhaseBPs = unwrappedB * psPerRad,
            PhaseADeg = unwrappedA * degPerRad,
            PhaseBDeg = unwrappedB * degPerRad,
            RmsA = ComputeRms(chA[..n]),
            RmsB = ComputeRms(chB[..n])
        };
    }

    private (double Diff, double A, double B) BlockIqDemodulate(
        ReadOnlySpan<float> chA,
        ReadOnlySpan<float> chB,
        int n,
        double beatFreq)
    {
        var nEff = IntegerCycleN(n, beatFreq);
        var (iDcA, qDcA, iDcB, qDcB) = ComputeWindowedIqMeans(chA, chB, nEff, beatFreq);

        var magA = double.Hypot(iDcA, qDcA);
        var magB = double.Hypot(iDcB, qDcB);

        var rawA = IqPhaseWithMagGate(iDcA, qDcA, magA, _prevRawA, _iqMinMag);
        var rawB = IqPhaseWithMagGate(iDcB, qDcB, magB, _prevRawB, _iqMinMag);
        var unwrappedA = UnwrapStep(rawA, ref _prevRawA, ref _unwrapOffsetA);
        var unwrappedB = UnwrapStep(rawB, ref _prevRawB, ref _unwrapOffsetB);

        // Compute differential phase directly from Z_A * conj(Z_B) so common-mode block-start
        // phase cancels identically and cannot trigger spurious ±2π unwrapping slips.
        double rawDiff;
        if ((magA < _iqMinMag || magB < _iqMinMag) && _prevRawDiff is not null)
        {
            rawDiff = _prevRawDiff.Value;
        }
        else
        {
            var crossRe = iDcA * iDcB + qDcA * qDcB;
            var crossIm = qDcA * iDcB - iDcA * qDcB;
            rawDiff = Math.Atan2(crossIm, crossRe);
        }

        var unwrappedDiff = UnwrapStep(rawDiff, ref _prevRawDiff, ref _unwrapOffsetDiff);
        return (unwrappedDiff, unwrappedA, unwrappedB);
    }

    private (double IA, double QA, double IB, double QB) ComputeWindowedIqMeans(
        ReadOnlySpan<float> chA,
        ReadOnlySpan<float> chB,
        int nEff,
        double beatFreq)
    {
        if (nEff <= 0)
        {
            return (0, 0, 0, 0);
        }

        var useHann = _iqWindow == IqWindow.Hann && nEff >= 4;
        var phaseStep = 2.0 * Math.PI * beatFreq / _sampleRate;
        var hannStep = useHann ? 2.0 * Math.PI / (nEff - 1) : 0.0;

        double wSum = 0;
        double iSumA = 0;
        double qSumA = 0;
        double iSumB = 0;
        double qSumB = 0;

        for (var i = 0; i < nEff; i++)
        {
            var phase = phaseStep * i;
            var cosRef = Math.Cos(phase);
            var sinRef = Math.Sin(phase);
            var w = useHann ? 0.5 - 0.5 * Math.Cos(hannStep * i) : 1.0;

            var a = chA[i];
            var b = chB[i];
            wSum += w;
            iSumA += a * cosRef * w;
            qSumA += a * sinRef * w;
            iSumB += b * cosRef * w;
            qSumB += b * sinRef * w;
        }

        if (wSum <= 0)
        {
            return (0, 0, 0, 0);
        }

        var invW = 1.0 / wSum;
        return (iSumA * invW, qSumA * invW, iSumB * invW, qSumB * invW);
    }

    private int IntegerCycleN(int n, double beatFreq)
    {
        if (beatFreq <= 0 || n <= 1 || _sampleRate <= 0)
        {
            return n;
        }

        var samplesPerCycle = _sampleRate / beatFreq;
        if (samplesPerCycle <= 0)
        {
            return n;
        }

        var cycles = (int)Math.Floor(n / samplesPerCycle);
        if (cycles < 1)
        {
            return n;
        }

        var nInt = (int)Math.Round(cycles * samplesPerCycle);
        return Math.Min(Math.Max(nInt, 1), n);
    }

    private static double IqPhaseWithMagGate(double iDc, double qDc, double mag, double? prevRaw, double minMag)
    {
        if (mag < minMag && prevRaw is not null)
        {
            return prevRaw.Value;
        }

        return Math.Atan2(qDc, iDc);
    }

    private static double UnwrapStep(double raw, ref double? prevRaw, ref double offset)
    {
        if (prevRaw is null)
        {
            prevRaw = raw;
            return raw + offset;
        }

        var jump = raw - prevRaw.Value;
        if (jump > Math.PI)
        {
            offset -= 2.0 * Math.PI;
        }
        else if (jump < -Math.PI)
        {
            offset += 2.0 * Math.PI;
        }

        prevRaw = raw;
        return raw + offset;
    }

    private double EstimateFrequency(ReadOnlySpan<float> chA, ReadOnlySpan<float> chB, int n)
    {
        if (_freqEstimator == FreqEstimator.Fixed)
        {
            return _beatFrequency;
        }

        var (fftMag, fftLen) = ComputeWindowedFft(chA, chB, n);
        var binHz = _sampleRate / (double)fftLen;
        var nyquist = 0.5 * _sampleRate;
        var minResolvableHz = Math.Max(1.0, 2.0 * _sampleRate / n);

        (double Freq, double Mag)? PeakInWindow(double lo, double hi)
        {
            var loClamped = Math.Max(minResolvableHz, lo);
            var hiClamped = Math.Min(nyquist * 0.98, hi);
            if (hiClamped <= loClamped)
            {
                return null;
            }

            var startBin = Math.Max(1, (int)Math.Ceiling(loClamped / binHz));
            var endBin = Math.Min(fftMag.Length - 1, (int)Math.Floor(hiClamped / binHz));
            if (endBin < startBin)
            {
                return null;
            }

            var bestMag = double.NegativeInfinity;
            var bestBin = -1;
            for (var i = startBin; i <= endBin; i++)
            {
                if (fftMag[i] > bestMag)
                {
                    bestMag = fftMag[i];
                    bestBin = i;
                }
            }

            if (bestBin < 0 || bestMag <= 0)
            {
                return null;
            }

            var refinedBin = (double)bestBin;
            if (bestBin > 1 && bestBin < fftMag.Length - 1)
            {
                var left = fftMag[bestBin - 1];
                var center = fftMag[bestBin];
                var right = fftMag[bestBin + 1];
                if (left > 0 && center > 0 && right > 0)
                {
                    var a = Math.Log(left);
                    var b = Math.Log(center);
                    var c = Math.Log(right);
                    var denom = a - 2.0 * b + c;
                    if (Math.Abs(denom) > 1e-12)
                    {
                        refinedBin += Math.Clamp(0.5 * (a - c) / denom, -0.5, 0.5);
                    }
                }
            }

            return (refinedBin * binHz, bestMag);
        }

        var broad = PeakInWindow(minResolvableHz, Math.Min(nyquist * 0.98, 20_000.0));
        if (broad is null || broad.Value.Mag <= 1e-12)
        {
            _lastEstimatedFreq = _beatFrequency;
            return _beatFrequency;
        }

        if (_lastEstimatedFreq is not null)
        {
            var guided = PeakInWindow(_lastEstimatedFreq.Value * 0.80, _lastEstimatedFreq.Value * 1.20);
            if (guided is not null && guided.Value.Mag >= 0.20 * broad.Value.Mag)
            {
                _lastEstimatedFreq = guided.Value.Freq;
                return guided.Value.Freq;
            }

            _lastEstimatedFreq = broad.Value.Freq;
            return broad.Value.Freq;
        }

        var nominalPeak = PeakInWindow(_beatFrequency * 0.80, _beatFrequency * 1.20);
        var chosen = nominalPeak is not null && nominalPeak.Value.Mag >= 0.20 * broad.Value.Mag
            ? nominalPeak.Value.Freq
            : broad.Value.Freq;

        _lastEstimatedFreq = chosen;
        return chosen;
    }

    private (double[] Mag, int FftLength) ComputeWindowedFft(ReadOnlySpan<float> chA, ReadOnlySpan<float> chB, int n)
    {
        var avgChannels = _freqSource == FreqSource.AvgAb;
        double mean = 0;
        for (var i = 0; i < n; i++)
        {
            mean += avgChannels ? 0.5 * (chA[i] + chB[i]) : chA[i];
        }

        mean /= n;

        var fftLen = NextPowerOfTwo(n);
        var spectrumLength = fftLen / 2 + 1;
        if (_fftBuffer is null || _fftBuffer.Length != fftLen)
        {
            _fftBuffer = new Complex[fftLen];
            _fftMag = new double[spectrumLength];
        }

        var buffer = _fftBuffer;
        var mag = _fftMag!;
        var useHann = n >= 4;
        var hannStep = useHann ? 2.0 * Math.PI / (n - 1) : 0.0;
        for (var i = 0; i < n; i++)
        {
            var sample = (avgChannels ? 0.5 * (chA[i] + chB[i]) : chA[i]) - mean;
            var w = useHann ? 0.5 - 0.5 * Math.Cos(hannStep * i) : 1.0;
            buffer[i] = new Complex(sample * w, 0);
        }

        if (fftLen > n)
        {
            Array.Clear(buffer, n, fftLen - n);
        }

        Fourier.Forward(buffer, FourierOptions.Matlab);

        for (var i = 0; i < spectrumLength; i++)
        {
            mag[i] = buffer[i].Magnitude;
        }

        return (mag, fftLen);
    }

    private static int NextPowerOfTwo(int value)
    {
        var power = 1;
        while (power < value && (power << 1) > 0)
        {
            power <<= 1;
        }

        return power;
    }

    private static double ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return 0;
        }

        double sum = 0;
        foreach (var s in samples)
        {
            sum += s * s;
        }

        return Math.Sqrt(sum / samples.Length);
    }
}
