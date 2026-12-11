using JitterMeasurement.Core.Models;

namespace JitterMeasurement.Core;

public static class JitterAnalyzer
{
    private const int MinWelchSegmentLength = 16;
    private const int MaxWelchSegmentLength = 65_536;

    public static int ChooseWelchSegmentLength(int sampleCount)
    {
        if (sampleCount < MinWelchSegmentLength)
        {
            return 0;
        }

        var maxSegment = Math.Min(MaxWelchSegmentLength, sampleCount);
        var target = Math.Max(MinWelchSegmentLength, sampleCount / 2);
        var segment = PrevPowerOfTwo(Math.Min(target, maxSegment));
        return Math.Clamp(segment, MinWelchSegmentLength, sampleCount);
    }

    public static JitterResult Analyze(
        float[] samples,
        double sampleRate,
        PhaseDetectorCal calibration,
        double fundamentalHz,
        int harmonicNumber,
        double integrationLowHz,
        double integrationHighHz)
    {
        if (calibration.KpdVPerRad <= 0)
        {
            return JitterResult.Invalid("Calibrate the phase detector before measuring jitter.");
        }

        if (samples.Length < 64)
        {
            return JitterResult.Invalid("Not enough samples for jitter analysis.");
        }

        var isClipping = SignalProcessor.DetectClipping(samples);
        var acSamples = SignalProcessor.RemoveDc(samples);
        var sigmaV = SignalProcessor.ComputeRms(acSamples);
        var sigmaPhiRad = sigmaV / calibration.KpdVPerRad;
        var harmonicHz = fundamentalHz * harmonicNumber;

        if (harmonicHz <= 0)
        {
            return JitterResult.Invalid("Harmonic frequency must be positive.");
        }

        var (bandLowHz, bandHighHz) = IntegrationBand.Clamp(integrationLowHz, integrationHighHz, sampleRate);

        var sigmaTSec = sigmaPhiRad / (2 * Math.PI * harmonicHz);
        var sigmaTDeg = sigmaPhiRad * (180.0 / Math.PI);
        var sigmaTFs = sigmaTSec * 1e15;

        var segmentLength = ChooseWelchSegmentLength(acSamples.Length);
        var overlap = segmentLength / 2;
        var fftSize = NextPowerOfTwo(segmentLength);

        var psd = SignalProcessor.ComputeWelchPsd(acSamples, sampleRate, segmentLength, overlap);
        var integratedV = SignalProcessor.IntegrateBand(
            psd,
            sampleRate,
            fftSize,
            bandLowHz,
            bandHighHz);

        var integratedPhiRad = integratedV / calibration.KpdVPerRad;
        var integratedTSec = integratedPhiRad / (2 * Math.PI * harmonicHz);
        var integratedTFs = integratedTSec * 1e15;

        var (cumulativeFreqHz, cumulativeJitterFs) = SignalProcessor.ComputeCumulativeIntegratedJitter(
            psd,
            sampleRate,
            fftSize,
            bandLowHz,
            bandHighHz,
            calibration.KpdVPerRad,
            harmonicHz);

        var message = isClipping ? "Warning: input is clipping during measurement." : null;

        return new JitterResult
        {
            SigmaVRms = sigmaV,
            SigmaPhiRad = sigmaPhiRad,
            SigmaTDeg = sigmaTDeg,
            SigmaTFs = sigmaTFs,
            IntegratedPhiRad = integratedPhiRad,
            IntegratedTFs = integratedTFs,
            CumulativeJitterFreqHz = cumulativeFreqHz,
            CumulativeJitterFs = cumulativeJitterFs,
            HarmonicFrequencyHz = harmonicHz,
            IsClipping = isClipping,
            IsValid = true,
            Message = message
        };
    }

    private static int NextPowerOfTwo(int value)
    {
        var power = 1;
        while (power < value)
        {
            power <<= 1;
        }

        return power;
    }

    private static int PrevPowerOfTwo(int value)
    {
        var power = 1;
        while ((power << 1) <= value && (power << 1) > 0)
        {
            power <<= 1;
        }

        return power;
    }
}
