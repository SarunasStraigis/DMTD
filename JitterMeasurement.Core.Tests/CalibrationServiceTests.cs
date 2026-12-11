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

    [Fact]
    public void FromManualKpd_ValidValue_ComputesConsistentVppAndSetsIsManual()
    {
        var cal = CalibrationService.FromManualKpd(0.4);

        Assert.True(cal.IsValid);
        Assert.True(cal.IsManual);
        Assert.False(cal.IsClipping);
        Assert.Equal(0.8, cal.Vpp, 10);
        Assert.Equal(0.4, cal.Vpk, 10);
        Assert.Equal(0.4, cal.KpdVPerRad, 10);
        Assert.Equal(0.4 * (Math.PI / 180.0), cal.KpdVPerDeg, 10);
    }

    [Fact]
    public void FromManualVpp_ValidValue_ComputesHalfAsKpdAndSetsIsManual()
    {
        var cal = CalibrationService.FromManualVpp(1.2);

        Assert.True(cal.IsValid);
        Assert.True(cal.IsManual);
        Assert.Equal(1.2, cal.Vpp, 10);
        Assert.Equal(0.6, cal.KpdVPerRad, 10);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-0.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void FromManual_InvalidValues_ReturnInvalid(double invalid)
    {
        Assert.False(CalibrationService.FromManualKpd(invalid).IsValid);
        Assert.False(CalibrationService.FromManualVpp(invalid).IsValid);
    }
}
