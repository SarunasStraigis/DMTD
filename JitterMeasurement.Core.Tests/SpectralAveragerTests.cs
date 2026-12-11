using JitterMeasurement.Core;
using Xunit;

namespace JitterMeasurement.Core.Tests;

public sealed class SpectralAveragerTests
{
    [Fact]
    public void Update_PowerAveraging_ReducesVarianceAndPreservesMean()
    {
        var averager = new SpectralAverager { TargetAverages = 32 };
        var rng = new Random(7);
        var freqs = new double[128];
        for (var i = 0; i < freqs.Length; i++)
        {
            freqs[i] = i * 10.0;
        }

        const double truePsd = 1e-6;
        double singleFrameVariance = 0;
        SpectralAveragerResult? final = null;

        for (var frame = 0; frame < 32; frame++)
        {
            var magDb = new double[freqs.Length];
            var psd = new double[freqs.Length];
            for (var i = 0; i < freqs.Length; i++)
            {
                // Exponential(1) chi-squared(2) periodogram noise has mean 1 and std 1.
                var mult = -Math.Log(1.0 - rng.NextDouble());
                psd[i] = truePsd * mult;
                magDb[i] = 10.0 * Math.Log10(Math.Max(1e-20, psd[i]));
            }

            if (frame == 0)
            {
                singleFrameVariance = Variance(psd);
            }

            final = averager.Update(
                freqs,
                magDb,
                freqs,
                psd,
                sampleRate: 48_000,
                FftWindowType.Hann,
                maxHoldEnabled: false,
                subtractNoiseFloor: false);
        }

        Assert.NotNull(final);
        Assert.Equal(32, final!.CurrentAverages);
        var averagedMean = final.Psd.Average();
        var averagedVariance = Variance(final.Psd);

        Assert.InRange(averagedMean, truePsd * 0.85, truePsd * 1.15);
        Assert.True(averagedVariance < singleFrameVariance * 0.12,
            $"Expected variance reduction by ~1/N; single={singleFrameVariance:E3}, avg={averagedVariance:E3}");
    }

    [Fact]
    public void Update_MaxHold_TracksPeakEnvelopeAndResetsCleanly()
    {
        var averager = new SpectralAverager { TargetAverages = 1 };
        var freqs = new[] { 0.0, 100.0, 200.0 };

        var r1 = averager.Update(freqs, [-80.0, -40.0, -70.0], freqs, [1e-8, 1e-4, 1e-7],
            48_000, FftWindowType.Hann, maxHoldEnabled: true, subtractNoiseFloor: false);
        var r2 = averager.Update(freqs, [-80.0, -60.0, -30.0], freqs, [1e-8, 1e-6, 1e-3],
            48_000, FftWindowType.Hann, maxHoldEnabled: true, subtractNoiseFloor: false);

        Assert.InRange(r1.MaxHoldMagnitudeDb[1], -40.01, -39.99);
        Assert.InRange(r2.MaxHoldMagnitudeDb[1], -40.01, -39.99); // Retains peak from frame 1
        Assert.InRange(r2.MaxHoldMagnitudeDb[2], -30.01, -29.99); // Updates to new peak from frame 2
        Assert.Equal(1e-4, r2.MaxHoldPsd[1], 10);
        Assert.Equal(1e-3, r2.MaxHoldPsd[2], 10);

        averager.ResetMaxHold();
        var r3 = averager.Update(freqs, [-80.0, -70.0, -70.0], freqs, [1e-8, 1e-7, 1e-7],
            48_000, FftWindowType.Hann, maxHoldEnabled: true, subtractNoiseFloor: false);
        Assert.InRange(r3.MaxHoldMagnitudeDb[1], -70.01, -69.99);
        Assert.InRange(r3.MaxHoldMagnitudeDb[2], -70.01, -69.99);
    }

    [Fact]
    public void CaptureReference_AndSubtractNoiseFloor_SubtractsBaselineAndClampsAtZero()
    {
        var averager = new SpectralAverager { TargetAverages = 1 };
        var freqs = new[] { 0.0, 50.0, 100.0 };

        averager.Update(freqs, [-80.0, -60.0, -60.0], freqs, [1e-8, 1e-6, 2e-6],
            48_000, FftWindowType.Hann, maxHoldEnabled: false, subtractNoiseFloor: false);
        Assert.True(averager.CaptureReference());
        Assert.True(averager.HasReference);

        var result = averager.Update(freqs, [-80.0, -50.0, -63.0], freqs, [1e-8, 5e-6, 1e-6],
            48_000, FftWindowType.Hann, maxHoldEnabled: false, subtractNoiseFloor: true);

        Assert.True(result.NoiseFloorSubtracted);
        Assert.Equal(0.0, result.Psd[0], 12);
        Assert.Equal(4e-6, result.Psd[1], 12);
        Assert.Equal(0.0, result.Psd[2], 12); // Clamped at 0 when live < reference
    }

    [Fact]
    public void Update_SampleRateOrBinCountChange_AutoResetsAverages()
    {
        var averager = new SpectralAverager { TargetAverages = 16 };
        var f1 = new[] { 0.0, 10.0, 20.0 };
        averager.Update(f1, [-60.0, -60.0, -60.0], f1, [1e-6, 1e-6, 1e-6],
            48_000, FftWindowType.Hann, false, false);
        averager.Update(f1, [-60.0, -60.0, -60.0], f1, [1e-6, 1e-6, 1e-6],
            48_000, FftWindowType.Hann, false, false);
        Assert.Equal(2, averager.CurrentAverages);

        var r = averager.Update(f1, [-40.0, -40.0, -40.0], f1, [1e-4, 1e-4, 1e-4],
            96_000, FftWindowType.Hann, false, false);
        Assert.Equal(1, r.CurrentAverages);
        Assert.Equal(1e-4, r.Psd[1], 12);
    }

    [Fact]
    public void GetSnapshot_DoesNotAdvanceFrameCount()
    {
        var averager = new SpectralAverager { TargetAverages = 16 };
        var freqs = new[] { 0.0, 10.0 };
        averager.Update(freqs, [-60.0, -50.0], freqs, [1e-6, 1e-5],
            48_000, FftWindowType.Hann, false, false);
        Assert.Equal(1, averager.CurrentAverages);

        var snap = averager.GetSnapshot(freqs, [-20.0, -20.0], freqs, [1e-2, 1e-2],
            48_000, FftWindowType.Hann, false, false);
        Assert.Equal(1, averager.CurrentAverages);
        Assert.Equal(1e-5, snap.Psd[1], 12);
    }

    private static double Variance(double[] values)
    {
        var mean = values.Average();
        return values.Select(v => (v - mean) * (v - mean)).Average();
    }
}
