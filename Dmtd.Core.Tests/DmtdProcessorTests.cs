using Dmtd.Core;
using Xunit;

namespace Dmtd.Core.Tests;

public class DmtdProcessorTests
{
    [Fact]
    public void ProcessBlock_1kHzBeat_ProducesFinitePhase()
    {
        const int sampleRate = 48_000;
        const int n = 4800;
        const double beatHz = 1000.0;
        var settings = new DmtdSettings
        {
            SampleRate = sampleRate,
            BeatFrequency = beatHz,
            RefFrequency = 90_000_000,
            FreqEstimator = FreqEstimator.Fixed
        };

        var processor = new DmtdProcessor(settings);
        var chA = new float[n];
        var chB = new float[n];
        for (var i = 0; i < n; i++)
        {
            var t = i / (double)sampleRate;
            var phase = 2.0 * Math.PI * beatHz * t;
            chA[i] = (float)(0.5 * Math.Sin(phase));
            chB[i] = (float)(0.5 * Math.Sin(phase + 0.01));
        }

        var result = processor.ProcessBlock(chA, chB);
        Assert.True(double.IsFinite(result.PhaseDiffPs));
        Assert.InRange(result.RmsA, 0.01, 1.0);
        Assert.InRange(result.RmsB, 0.01, 1.0);
    }

    [Fact]
    public void WrapPrincipal_FoldsToPiRange()
    {
        var wrapped = PhaseMath.WrapPrincipal(4.0);
        Assert.InRange(wrapped, -Math.PI, Math.PI);
    }

    [Fact]
    public void ProcessBlock_HalfIntegerCyclesPerBlock_HasNoSpuriousPhaseSlips()
    {
        const int sampleRate = 48_000;
        const int n = 4800; // 0.1 s -> 1005 Hz gives 100.5 cycles/block (π jump every block)
        const double beatHz = 1005.0;
        var settings = new DmtdSettings
        {
            SampleRate = sampleRate,
            BeatFrequency = beatHz,
            RefFrequency = 90_000_000,
            FreqEstimator = FreqEstimator.Fixed
        };

        var processor = new DmtdProcessor(settings);
        var rng = new Random(7);
        const double trueOffsetRad = 0.04;

        for (var block = 0; block < 20; block++)
        {
            var chA = new float[n];
            var chB = new float[n];
            var start = block * n;
            var jitter = (rng.NextDouble() - 0.5) * 0.02;
            var expectedDiff = trueOffsetRad + jitter;
            for (var i = 0; i < n; i++)
            {
                var t = (start + i) / (double)sampleRate;
                var phaseA = 2.0 * Math.PI * beatHz * t;
                chA[i] = (float)(0.5 * Math.Sin(phaseA));
                chB[i] = (float)(0.5 * Math.Sin(phaseA + expectedDiff));
            }

            var result = processor.ProcessBlock(chA, chB);
            Assert.InRange(Math.Abs(result.PhaseDiffRad - expectedDiff), 0, 1e-3);
        }
    }

    [Fact]
    public void ProcessBlock_FftPeakEstimator_RefinesOffBinFrequency()
    {
        const int sampleRate = 48_000;
        const int n = 4800; // 10 Hz raw bin spacing
        const double trueBeatHz = 1003.7;
        var settings = new DmtdSettings
        {
            SampleRate = sampleRate,
            BeatFrequency = 1000.0,
            RefFrequency = 90_000_000,
            FreqEstimator = FreqEstimator.FftPeak,
            FreqSource = FreqSource.AvgAb
        };

        var processor = new DmtdProcessor(settings);
        var chA = new float[n];
        var chB = new float[n];
        for (var i = 0; i < n; i++)
        {
            var t = i / (double)sampleRate;
            var phase = 2.0 * Math.PI * trueBeatHz * t;
            chA[i] = (float)(0.5 * Math.Sin(phase) + 0.1); // include DC offset
            chB[i] = (float)(0.5 * Math.Sin(phase + 0.03) - 0.05);
        }

        var result = processor.ProcessBlock(chA, chB);
        Assert.InRange(result.BeatFreq, trueBeatHz - 0.15, trueBeatHz + 0.15);
        Assert.InRange(result.PhaseDiffRad, 0.025, 0.035);
    }

    [Fact]
    public void ProcessBlock_FftPeakEstimator_TracksLowFrequencyBelow20Hz()
    {
        const int sampleRate = 48_000;
        const int n = 48_000; // 1 s block
        const double trueBeatHz = 10.0;
        var settings = new DmtdSettings
        {
            SampleRate = sampleRate,
            BeatFrequency = 10.0,
            RefFrequency = 90_000_000,
            FreqEstimator = FreqEstimator.FftPeak
        };

        var processor = new DmtdProcessor(settings);
        var chA = new float[n];
        var chB = new float[n];
        for (var i = 0; i < n; i++)
        {
            var t = i / (double)sampleRate;
            var phase = 2.0 * Math.PI * trueBeatHz * t;
            chA[i] = (float)(0.5 * Math.Sin(phase));
            chB[i] = (float)(0.5 * Math.Sin(phase + 0.05));
        }

        var result = processor.ProcessBlock(chA, chB);
        Assert.InRange(result.BeatFreq, trueBeatHz - 0.1, trueBeatHz + 0.1);
        Assert.InRange(result.PhaseDiffRad, 0.048, 0.052);
    }

    [Fact]
    public void ProcessBlock_FftPeakEstimator_ReacquiresAfterLargeFrequencyJump()
    {
        const int sampleRate = 48_000;
        const int n = 4800;
        var settings = new DmtdSettings
        {
            SampleRate = sampleRate,
            BeatFrequency = 1000.0,
            RefFrequency = 90_000_000,
            FreqEstimator = FreqEstimator.FftPeak
        };

        var processor = new DmtdProcessor(settings);

        static (float[] A, float[] B) MakeBlock(double freqHz)
        {
            var a = new float[n];
            var b = new float[n];
            for (var i = 0; i < n; i++)
            {
                var phase = 2.0 * Math.PI * freqHz * i / sampleRate;
                a[i] = (float)(0.5 * Math.Sin(phase));
                b[i] = (float)(0.5 * Math.Sin(phase + 0.02));
            }

            return (a, b);
        }

        var (a1, b1) = MakeBlock(1000.0);
        var r1 = processor.ProcessBlock(a1, b1);
        Assert.InRange(r1.BeatFreq, 999.0, 1001.0);

        // Jump well outside ±20% guided window.
        var (a2, b2) = MakeBlock(2500.0);
        var r2 = processor.ProcessBlock(a2, b2);
        Assert.InRange(r2.BeatFreq, 2499.0, 2501.0);
    }

    [Fact]
    public void CircularPhaseStats_NearWrapBoundary_ComputesTrueMeanAndStd()
    {
        const double refHz = 90_000_000.0; // period = 11111.111 ps, half = ±5555.556 ps
        var values = new[] { 5550.0, -5550.0, 5552.0, -5551.0 };

        var mean = PhaseMath.ComputeCircularMeanPs(values, refHz);
        var stats = PhaseMath.ComputeCircularStatsPs(values, refHz);

        Assert.NotNull(mean);
        Assert.NotNull(stats);
        Assert.True(Math.Abs(mean.Value) > 5550.0, $"Expected circular mean near ±5555.5 ps, got {mean.Value}");
        Assert.InRange(stats.Value.Std, 4.0, 7.0);
    }

    [Fact]
    public void ProcessBlock_FftScratchBuffers_HandleVaryingBlockSizesCleanly()
    {
        const int sampleRate = 48_000;
        var settings = new DmtdSettings
        {
            SampleRate = sampleRate,
            BeatFrequency = 1000.0,
            RefFrequency = 90_000_000,
            FreqEstimator = FreqEstimator.FftPeak
        };

        var processor = new DmtdProcessor(settings);
        foreach (var n in new[] { 2400, 4800, 3000, 9600 })
        {
            var chA = new float[n];
            var chB = new float[n];
            for (var i = 0; i < n; i++)
            {
                var phase = 2.0 * Math.PI * 1000.0 * i / sampleRate;
                chA[i] = (float)(0.5 * Math.Sin(phase));
                chB[i] = (float)(0.5 * Math.Sin(phase + 0.02));
            }

            var result = processor.ProcessBlock(chA, chB);
            Assert.InRange(result.BeatFreq, 999.0, 1001.0);
            Assert.InRange(result.PhaseDiffRad, 0.018, 0.022);
        }
    }
}
