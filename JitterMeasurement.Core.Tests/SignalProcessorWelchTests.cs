using JitterMeasurement.Core;
using Xunit;

namespace JitterMeasurement.Core.Tests;

public sealed class SignalProcessorWelchTests
{
    private const double SampleRate = 192_000;
    private const int SegmentLength = 4096;
    private const int Overlap = SegmentLength / 2;

    private static int NextPowerOfTwo(int value)
    {
        var power = 1;
        while (power < value)
        {
            power <<= 1;
        }

        return power;
    }

    private static (double TimeRms, double IntegratedRms, int FftSize) AnalyzeAcBand(
        float[] acSamples,
        double lowHz,
        double highHz)
    {
        var fftSize = NextPowerOfTwo(SegmentLength);
        var timeRms = SignalProcessor.ComputeRms(acSamples);
        var psd = SignalProcessor.ComputeWelchPsd(acSamples, SampleRate, SegmentLength, Overlap);
        var integratedRms = SignalProcessor.IntegrateBand(psd, SampleRate, fftSize, lowHz, highHz);
        return (timeRms, integratedRms, fftSize);
    }

    [Fact]
    public void WhiteNoise_Parseval_IntegratedMatchesTimeRmsWithinTolerance()
    {
        const int sampleCount = (int)(SampleRate * 0.25);
        var rng = new Random(42);
        var samples = new float[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            samples[i] = (float)NextGaussian(rng);
        }

        var ac = SignalProcessor.RemoveDc(samples);
        var nyquist = SampleRate / 2.0;
        var (timeRms, integratedRms, _) = AnalyzeAcBand(ac, 0, nyquist);

        Assert.True(timeRms > 0.9 && timeRms < 1.1, $"time RMS expected ~1, got {timeRms}");
        var ratio = integratedRms / timeRms;
        Assert.InRange(ratio, 0.75, 1.35);
    }

    [Fact]
    public void SingleTone_IntegratedCapturesTonePower()
    {
        const double toneHz = 5_000;
        const double amplitude = 0.5;
        const int sampleCount = (int)(SampleRate * 0.25);
        var samples = new float[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            var t = i / SampleRate;
            samples[i] = (float)(amplitude * Math.Sin(2 * Math.PI * toneHz * t));
        }

        var ac = SignalProcessor.RemoveDc(samples);
        var expectedRms = amplitude / Math.Sqrt(2);
        var (timeRms, integratedRms, _) = AnalyzeAcBand(ac, toneHz * 0.5, toneHz * 1.5);

        Assert.InRange(timeRms, expectedRms * 0.98, expectedRms * 1.02);
        var ratio = integratedRms / timeRms;
        Assert.InRange(ratio, 0.85, 1.15);
    }

    [Fact]
    public void ComputeWelchPsd_IncludesNyquistBin()
    {
        var samples = new float[SegmentLength * 2];
        var psd = SignalProcessor.ComputeWelchPsd(samples, SampleRate, SegmentLength, Overlap);
        Assert.Equal(SegmentLength / 2 + 1, psd.Length);
    }

    [Fact]
    public void ComputeMagnitudeSpectrum_HannCoherentGain_MatchesTrueToneAmplitude()
    {
        const int n = 4096;
        const double amplitude = 0.5;
        const int toneBin = 64;
        var toneHz = toneBin * SampleRate / n;
        var samples = new float[n];
        for (var i = 0; i < n; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2.0 * Math.PI * toneHz * i / SampleRate));
        }

        var (freqs, magDb) = SignalProcessor.ComputeMagnitudeSpectrum(samples, SampleRate);
        Assert.Equal(n / 2 + 1, freqs.Length);

        var expectedDb = 20.0 * Math.Log10(amplitude); // -6.0206 dBFS
        Assert.InRange(magDb[toneBin], expectedDb - 0.15, expectedDb + 0.15);
    }

    [Fact]
    public void JitterAnalyzer_LongWindow_ResolvesLowFrequencyTone()
    {
        const double toneHz = 15.0;
        const double amplitude = 0.05;
        const int sampleCount = (int)(SampleRate * 0.5); // 500 ms -> 96,000 samples
        var samples = new float[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2.0 * Math.PI * toneHz * i / SampleRate));
        }

        var cal = new JitterMeasurement.Core.Models.PhaseDetectorCal
        {
            Vpp = 1.0,
            Vpk = 0.5,
            KpdVPerRad = 0.5,
            KpdVPerDeg = 0.5 * (Math.PI / 180.0),
            BeatFrequencyHz = 0,
            IsClipping = false,
            IsValid = true
        };

        var result = JitterAnalyzer.Analyze(
            samples,
            SampleRate,
            cal,
            fundamentalHz: 65_000_000,
            harmonicNumber: 1,
            integrationLowHz: 10,
            integrationHighHz: 30);

        Assert.True(result.IsValid);
        Assert.InRange(result.IntegratedTFs / result.SigmaTFs, 0.85, 1.15);
    }

    [Fact]
    public void JitterAnalyzer_ShortWindowBetween64And255Samples_ReturnsNonZeroIntegratedJitter()
    {
        var rng = new Random(123);
        var samples = new float[128];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(0.05 * NextGaussian(rng));
        }

        var cal = new JitterMeasurement.Core.Models.PhaseDetectorCal
        {
            Vpp = 1.0,
            Vpk = 0.5,
            KpdVPerRad = 0.5,
            KpdVPerDeg = 0.5 * (Math.PI / 180.0),
            BeatFrequencyHz = 0,
            IsClipping = false,
            IsValid = true
        };

        var result = JitterAnalyzer.Analyze(
            samples,
            SampleRate,
            cal,
            fundamentalHz: 65_000_000,
            harmonicNumber: 1,
            integrationLowHz: 10,
            integrationHighHz: SampleRate / 2.0);

        Assert.True(result.IsValid);
        Assert.True(result.IntegratedTFs > 0);
    }

    [Theory]
    [InlineData(FftWindowType.Hann)]
    [InlineData(FftWindowType.BlackmanHarris)]
    [InlineData(FftWindowType.FlatTop)]
    public void ComputeMagnitudeSpectrum_AllWindows_MatchTrueToneAmplitude(FftWindowType windowType)
    {
        const int n = 4096;
        const double amplitude = 0.5;
        const int toneBin = 64;
        var toneHz = toneBin * SampleRate / n;
        var samples = new float[n];
        for (var i = 0; i < n; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2.0 * Math.PI * toneHz * i / SampleRate));
        }

        var (_, magDb) = SignalProcessor.ComputeMagnitudeSpectrum(samples, SampleRate, removeDc: true, windowType);

        var expectedDb = 20.0 * Math.Log10(amplitude); // -6.0206 dBFS
        Assert.InRange(magDb[toneBin], expectedDb - 0.15, expectedDb + 0.15);
    }

    [Theory]
    [InlineData(FftWindowType.Hann)]
    [InlineData(FftWindowType.BlackmanHarris)]
    [InlineData(FftWindowType.FlatTop)]
    public void ComputeWelchPsd_AllWindows_PreserveTonePower(FftWindowType windowType)
    {
        const double toneHz = 5_000;
        const double amplitude = 0.5;
        const int sampleCount = (int)(SampleRate * 0.25);
        var samples = new float[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2 * Math.PI * toneHz * i / SampleRate));
        }

        var ac = SignalProcessor.RemoveDc(samples);
        var expectedRms = amplitude / Math.Sqrt(2);
        var fftSize = NextPowerOfTwo(SegmentLength);
        var psd = SignalProcessor.ComputeWelchPsd(ac, SampleRate, SegmentLength, Overlap, windowType);
        var integratedRms = SignalProcessor.IntegrateBand(psd, SampleRate, fftSize, toneHz * 0.5, toneHz * 1.5);

        Assert.InRange(integratedRms / expectedRms, 0.90, 1.10);
    }

    [Fact]
    public void ComputePhaseNoiseDbcPerHz_KnownPsdAndKpd_MatchesFormula()
    {
        // S_V = 2e-10 FS^2/Hz, Kpd = 0.5 FS/rad => S_phi = 8e-10 rad^2/Hz => L(f) = 10*log10(4e-10) = -93.9794 dBc/Hz
        var psd = new[] { 0.0, 2e-10, 2e-12 };
        const double kpd = 0.5;

        var phaseNoise = SignalProcessor.ComputePhaseNoiseDbcPerHz(psd, kpd);

        Assert.Equal(3, phaseNoise.Length);
        Assert.Equal(-250.0, phaseNoise[0], 6);
        Assert.InRange(phaseNoise[1], -93.985, -93.975);
        Assert.InRange(phaseNoise[2], -113.985, -113.975);
    }

    private static double NextGaussian(Random rng)
    {
        var u1 = 1.0 - rng.NextDouble();
        var u2 = 1.0 - rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }
}
