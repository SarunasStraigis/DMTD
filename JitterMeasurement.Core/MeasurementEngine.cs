using JitterMeasurement.Core.Models;

namespace JitterMeasurement.Core;

public static class MeasurementEngine
{
    private const int MaxDisplayPoints = 4000;

    public static AnalysisSnapshot AnalyzeWindow(
        float[] samples,
        AppSettings settings,
        PhaseDetectorCal? existingCalibration) =>
        AnalyzeWindow(
            samples,
            settings,
            existingCalibration,
            averager: null,
            maxHoldEnabled: false,
            subtractNoiseFloor: false,
            advanceAverager: true);

    public static AnalysisSnapshot AnalyzeWindow(
        float[] samples,
        AppSettings settings,
        PhaseDetectorCal? existingCalibration,
        SpectralAverager? averager,
        bool maxHoldEnabled = false,
        bool subtractNoiseFloor = false,
        bool advanceAverager = true)
    {
        var sampleRate = settings.SampleRate;
        var windowType = settings.WindowType;
        var (timeAxis, displaySamples) = SignalProcessor.DecimateForDisplayWithTime(
            samples,
            MaxDisplayPoints,
            sampleRate);
        var displayVolts = displaySamples.Select(s => (double)s).ToArray();

        var (fftFrequencies, rawFftMagnitudesDb) = SignalProcessor.ComputeMagnitudeSpectrum(
            samples,
            sampleRate,
            removeDc: true,
            windowType);

        var psdFrequencies = Array.Empty<double>();
        var rawPsd = Array.Empty<double>();
        var welchFftSize = 0;

        if (samples.Length >= 64)
        {
            var acSamples = SignalProcessor.RemoveDc(samples);
            var segmentLength = JitterAnalyzer.ChooseWelchSegmentLength(acSamples.Length);
            if (segmentLength >= 16)
            {
                welchFftSize = JitterAnalyzer.ChooseWelchFftSize(acSamples.Length);
                rawPsd = SignalProcessor.ComputeWelchPsd(
                    acSamples,
                    sampleRate,
                    segmentLength,
                    segmentLength / 2,
                    windowType);
                psdFrequencies = SignalProcessor.BuildFrequencyAxis(rawPsd.Length, sampleRate, welchFftSize);
            }
        }

        double[] fftMagnitudesDb = rawFftMagnitudesDb;
        double[] effectivePsd = rawPsd;
        double[] maxHoldMagnitudeDb = Array.Empty<double>();
        double[] maxHoldPsd = Array.Empty<double>();
        double[] refMagFreqs = Array.Empty<double>();
        double[] refMagDb = Array.Empty<double>();
        double[] refPsdFreqs = Array.Empty<double>();
        double[] refPsd = Array.Empty<double>();
        var currentAverages = 1;
        var targetAverages = 1;
        var noiseFloorSubtracted = false;

        if (averager is not null)
        {
            var avgResult = advanceAverager
                ? averager.Update(
                    fftFrequencies,
                    rawFftMagnitudesDb,
                    psdFrequencies,
                    rawPsd,
                    sampleRate,
                    windowType,
                    maxHoldEnabled,
                    subtractNoiseFloor)
                : averager.GetSnapshot(
                    fftFrequencies,
                    rawFftMagnitudesDb,
                    psdFrequencies,
                    rawPsd,
                    sampleRate,
                    windowType,
                    maxHoldEnabled,
                    subtractNoiseFloor);

            fftMagnitudesDb = avgResult.MagnitudeDb;
            effectivePsd = avgResult.Psd;
            maxHoldMagnitudeDb = avgResult.MaxHoldMagnitudeDb;
            maxHoldPsd = avgResult.MaxHoldPsd;
            refMagFreqs = avgResult.ReferenceMagFrequenciesHz;
            refMagDb = avgResult.ReferenceMagnitudeDb;
            refPsdFreqs = avgResult.ReferencePsdFrequenciesHz;
            refPsd = avgResult.ReferencePsd;
            currentAverages = avgResult.CurrentAverages;
            targetAverages = avgResult.TargetAverages;
            noiseFloorSubtracted = avgResult.NoiseFloorSubtracted;
        }

        var (integrationLowHz, integrationHighHz) = IntegrationBand.Clamp(
            settings.IntegrationBandLowHz,
            settings.IntegrationBandHighHz,
            sampleRate);

        JitterResult? jitter = null;
        double[] phaseNoiseDbcPerHz = Array.Empty<double>();
        double[] maxHoldPhaseNoiseDbcPerHz = Array.Empty<double>();
        double[] refPhaseNoiseDbcPerHz = Array.Empty<double>();
        IReadOnlyList<DecadeJitterEntry> decadeBudget = Array.Empty<DecadeJitterEntry>();
        IReadOnlyList<SpurEntry> topSpurs = Array.Empty<SpurEntry>();

        if (existingCalibration is { KpdVPerRad: > 0 })
        {
            jitter = JitterAnalyzer.AnalyzeFromPsd(
                samples,
                effectivePsd,
                welchFftSize,
                sampleRate,
                existingCalibration,
                settings.FundamentalHz,
                settings.HarmonicNumber,
                settings.IntegrationBandLowHz,
                settings.IntegrationBandHighHz);

            if (effectivePsd.Length > 0)
            {
                phaseNoiseDbcPerHz = SignalProcessor.ComputePhaseNoiseDbcPerHz(
                    effectivePsd,
                    existingCalibration.KpdVPerRad);
            }

            if (maxHoldPsd.Length > 0)
            {
                maxHoldPhaseNoiseDbcPerHz = SignalProcessor.ComputePhaseNoiseDbcPerHz(
                    maxHoldPsd,
                    existingCalibration.KpdVPerRad);
            }

            if (refPsd.Length > 0)
            {
                refPhaseNoiseDbcPerHz = SignalProcessor.ComputePhaseNoiseDbcPerHz(
                    refPsd,
                    existingCalibration.KpdVPerRad);
            }

            var harmonicHz = settings.FundamentalHz * settings.HarmonicNumber;
            if (effectivePsd.Length > 0 && welchFftSize > 0 && harmonicHz > 0)
            {
                decadeBudget = NoiseAnalysis.ComputeDecadeBudget(
                    effectivePsd,
                    sampleRate,
                    welchFftSize,
                    integrationLowHz,
                    integrationHighHz,
                    existingCalibration.KpdVPerRad,
                    harmonicHz);

                topSpurs = NoiseAnalysis.FindTopSpurs(
                    effectivePsd,
                    sampleRate,
                    welchFftSize,
                    integrationLowHz,
                    integrationHighHz,
                    existingCalibration.KpdVPerRad,
                    harmonicHz,
                    windowType);
            }
        }

        return new AnalysisSnapshot
        {
            TimeSeconds = timeAxis,
            TimeVolts = displayVolts,
            FftFrequenciesHz = fftFrequencies,
            FftMagnitudeDb = fftMagnitudesDb,
            PsdFrequenciesHz = psdFrequencies,
            WelchPsd = effectivePsd,
            PhaseNoiseDbcPerHz = phaseNoiseDbcPerHz,
            MaxHoldMagnitudeDb = maxHoldMagnitudeDb,
            MaxHoldPhaseNoiseDbcPerHz = maxHoldPhaseNoiseDbcPerHz,
            ReferenceMagFrequenciesHz = refMagFreqs,
            ReferenceMagnitudeDb = refMagDb,
            ReferencePsdFrequenciesHz = refPsdFreqs,
            ReferencePhaseNoiseDbcPerHz = refPhaseNoiseDbcPerHz,
            CumulativeJitterFreqHz = jitter?.CumulativeJitterFreqHz ?? Array.Empty<double>(),
            CumulativeJitterFs = jitter?.CumulativeJitterFs ?? Array.Empty<double>(),
            DecadeBudget = decadeBudget,
            TopSpurs = topSpurs,
            Calibration = existingCalibration,
            Jitter = jitter,
            SampleRate = sampleRate,
            IntegrationBandLowHz = integrationLowHz,
            IntegrationBandHighHz = integrationHighHz,
            FftViewMaxHz = FftViewRange.ComputeMaxHz(
                integrationHighHz,
                sampleRate,
                settings.FftViewMaxHz),
            CurrentAverages = currentAverages,
            TargetAverages = targetAverages,
            WindowType = windowType,
            NoiseFloorSubtracted = noiseFloorSubtracted
        };
    }
}
