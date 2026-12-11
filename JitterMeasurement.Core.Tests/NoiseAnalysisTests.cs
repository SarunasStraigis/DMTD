using JitterMeasurement.Core;
using JitterMeasurement.Core.Models;
using System.Globalization;
using Xunit;

namespace JitterMeasurement.Core.Tests;

public sealed class NoiseAnalysisTests
{
    [Fact]
    public void ComputeDecadeBudget_SumOfDecadeVariancesMatchesTotalIntegratedJitter()
    {
        const double sampleRate = 48_000;
        const int fftSize = 16_384;
        const double kpd = 0.5;
        const double harmonicHz = 100_000_000;
        var psd = new double[fftSize / 2 + 1];
        for (var i = 1; i < psd.Length; i++)
        {
            // Synthetic 1/f + white noise floor.
            var f = i * sampleRate / fftSize;
            psd[i] = 1e-9 / Math.Max(1.0, f) + 1e-12;
        }

        const double lowHz = 10.0;
        const double highHz = 10_000.0;
        var totalV = SignalProcessor.IntegrateBand(psd, sampleRate, fftSize, lowHz, highHz);
        var totalFs = SignalProcessor.VoltageJitterToFemtoseconds(totalV, kpd, harmonicHz);

        var budget = NoiseAnalysis.ComputeDecadeBudget(psd, sampleRate, fftSize, lowHz, highHz, kpd, harmonicHz);

        Assert.Equal(3, budget.Count);
        Assert.Equal(10.0, budget[0].LowHz);
        Assert.Equal(100.0, budget[0].HighHz);
        Assert.Equal(100.0, budget[1].LowHz);
        Assert.Equal(1_000.0, budget[1].HighHz);
        Assert.Equal(1_000.0, budget[2].LowHz);
        Assert.Equal(10_000.0, budget[2].HighHz);

        var rssFs = Math.Sqrt(budget.Sum(b => b.JitterFs * b.JitterFs));
        var totalPct = budget.Sum(b => b.VariancePercent);

        Assert.InRange(rssFs, totalFs * 0.9999, totalFs * 1.0001);
        Assert.InRange(totalPct, 99.99, 100.01);
    }

    [Fact]
    public void FindTopSpurs_DetectsInjectedDiscreteSpurFrequencyAndJitter()
    {
        const double sampleRate = 48_000;
        const int sampleCount = 48_000; // 1 s window
        const double spurHz = 300.0;
        const double spurAmp = 0.005; // V_rms = 0.005 / sqrt(2)
        const double kpd = 0.5;
        const double harmonicHz = 100_000_000;

        var rng = new Random(99);
        var samples = new float[sampleCount];
        for (var i = 0; i < sampleCount; i++)
        {
            var noise = 5e-5 * (rng.NextDouble() * 2.0 - 1.0);
            var tone = spurAmp * Math.Sin(2.0 * Math.PI * spurHz * i / sampleRate);
            samples[i] = (float)(tone + noise);
        }

        var ac = SignalProcessor.RemoveDc(samples);
        var segLen = JitterAnalyzer.ChooseWelchSegmentLength(ac.Length);
        var fftSize = JitterAnalyzer.ChooseWelchFftSize(ac.Length);
        var psd = SignalProcessor.ComputeWelchPsd(ac, sampleRate, segLen, segLen / 2, FftWindowType.Hann);

        var spurs = NoiseAnalysis.FindTopSpurs(psd, sampleRate, fftSize, 10.0, 5_000.0, kpd, harmonicHz, FftWindowType.Hann);

        Assert.NotEmpty(spurs);
        var top = spurs[0];
        var binWidth = sampleRate / fftSize;
        Assert.InRange(top.FrequencyHz, spurHz - binWidth * 1.5, spurHz + binWidth * 1.5);

        var expectedVRms = spurAmp / Math.Sqrt(2.0);
        var expectedFs = SignalProcessor.VoltageJitterToFemtoseconds(expectedVRms, kpd, harmonicHz);
        Assert.InRange(top.JitterFs, expectedFs * 0.85, expectedFs * 1.15);
    }

    [Fact]
    public void ExportSnapshotCsv_UsesInvariantCultureUnderCommaDecimalLocale()
    {
        var cal = CalibrationService.FromManualKpd(0.5);
        var settings = new AppSettings
        {
            SampleRate = 48_000,
            FundamentalHz = 100_000_000,
            HarmonicNumber = 1,
            IntegrationBandLowHz = 10,
            IntegrationBandHighHz = 10_000,
            WindowType = FftWindowType.BlackmanHarris
        };

        var samples = new float[4096];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(0.002 * Math.Sin(2.0 * Math.PI * 500.0 * i / settings.SampleRate));
        }

        var averager = new SpectralAverager { TargetAverages = 4 };
        var snapshot = MeasurementEngine.AnalyzeWindow(samples, settings, cal, averager, maxHoldEnabled: true);

        Assert.NotEmpty(snapshot.PhaseNoiseDbcPerHz);
        Assert.NotEmpty(snapshot.MaxHoldPhaseNoiseDbcPerHz);
        Assert.NotEmpty(snapshot.DecadeBudget);
        Assert.Equal(FftWindowType.BlackmanHarris, snapshot.WindowType);

        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("lt-LT");
            var csv = NoiseAnalysis.ExportSnapshotCsv(snapshot, settings, DateTimeOffset.UnixEpoch);

            Assert.Contains("# PhaseLab Jitter Spectrum Export", csv);
            Assert.Contains("# Window: BlackmanHarris", csv);
            Assert.Contains("# CalibrationSource: Manual", csv);
            Assert.Contains("# CalibrationKpdFSPerRad: 0.5", csv);
            Assert.Contains("freq_hz,psd_fs2_per_hz,phase_noise_dbc_per_hz,cumulative_jitter_fs", csv);

            var dataLines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(l => !l.StartsWith('#'))
                .Skip(1)
                .ToList();

            Assert.Equal(snapshot.PsdFrequenciesHz.Length, dataLines.Count);
            foreach (var line in dataLines.Take(10))
            {
                var cols = line.Trim().Split(',');
                Assert.Equal(4, cols.Length);
                Assert.True(double.TryParse(cols[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _));
                Assert.True(double.TryParse(cols[1], NumberStyles.Float, CultureInfo.InvariantCulture, out _));
                Assert.True(double.TryParse(cols[2], NumberStyles.Float, CultureInfo.InvariantCulture, out _));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }
}
