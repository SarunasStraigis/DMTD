using JitterMeasurement.Core;
using Xunit;

namespace JitterMeasurement.Core.Tests;

public sealed class CalibrationServiceTests
{
    [Fact]
    public void CalibrateFromVpp_CleanSine_ComputesCorrectKpdVPerRadAndKpdVPerDeg()
    {
        const double sampleRate = 48_000;
        const double amplitude = 0.5;
        var samples = new float[4800];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2.0 * Math.PI * 100.0 * i / sampleRate));
        }

        var cal = CalibrationService.CalibrateFromVpp(samples);

        Assert.True(cal.IsValid);
        Assert.False(cal.IsClipping);
        Assert.InRange(cal.Vpp, 0.998, 1.002);
        Assert.InRange(cal.KpdVPerRad, 0.499, 0.501);
        Assert.InRange(cal.KpdVPerDeg, amplitude * (Math.PI / 180.0) * 0.995, amplitude * (Math.PI / 180.0) * 1.005);
    }

    [Fact]
    public void CalibrateFromVpp_IsolatedGlitchSpikes_RemainsAccurate()
    {
        const double sampleRate = 48_000;
        const double amplitude = 0.4;
        var samples = new float[4800];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2.0 * Math.PI * 50.0 * i / sampleRate));
        }

        // Inject isolated sub-clipping outlier spikes.
        samples[100] = 0.95f;
        samples[2000] = -0.95f;

        var cal = CalibrationService.CalibrateFromVpp(samples);

        Assert.True(cal.IsValid);
        Assert.InRange(cal.Vpp, 0.79, 0.81);
    }

    [Fact]
    public void CalibrateFromVpp_ClippingSignal_MarksInvalid()
    {
        var samples = new float[1000];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(0.995 * Math.Sin(2.0 * Math.PI * 10.0 * i / samples.Length));
        }

        var cal = CalibrationService.CalibrateFromVpp(samples);

        Assert.True(cal.IsClipping);
        Assert.False(cal.IsValid);
    }
}
