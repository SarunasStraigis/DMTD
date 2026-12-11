namespace JitterMeasurement.Core.Models;

public sealed class AnalysisSnapshot
{
    public required double[] TimeSeconds { get; init; }
    public required double[] TimeVolts { get; init; }
    public required double[] FftFrequenciesHz { get; init; }
    public required double[] FftMagnitudeDb { get; init; }
    public double[] PsdFrequenciesHz { get; init; } = Array.Empty<double>();
    public double[] WelchPsd { get; init; } = Array.Empty<double>();
    public double[] PhaseNoiseDbcPerHz { get; init; } = Array.Empty<double>();
    public double[] MaxHoldMagnitudeDb { get; init; } = Array.Empty<double>();
    public double[] MaxHoldPhaseNoiseDbcPerHz { get; init; } = Array.Empty<double>();
    public double[] ReferenceMagFrequenciesHz { get; init; } = Array.Empty<double>();
    public double[] ReferenceMagnitudeDb { get; init; } = Array.Empty<double>();
    public double[] ReferencePsdFrequenciesHz { get; init; } = Array.Empty<double>();
    public double[] ReferencePhaseNoiseDbcPerHz { get; init; } = Array.Empty<double>();
    public double[] CumulativeJitterFreqHz { get; init; } = Array.Empty<double>();
    public double[] CumulativeJitterFs { get; init; } = Array.Empty<double>();
    public IReadOnlyList<DecadeJitterEntry> DecadeBudget { get; init; } = Array.Empty<DecadeJitterEntry>();
    public IReadOnlyList<SpurEntry> TopSpurs { get; init; } = Array.Empty<SpurEntry>();
    public PhaseDetectorCal? Calibration { get; init; }
    public JitterResult? Jitter { get; init; }
    public double SampleRate { get; init; }
    public double IntegrationBandLowHz { get; init; }
    public double IntegrationBandHighHz { get; init; }
    public double FftViewMaxHz { get; init; }
    public int CurrentAverages { get; init; } = 1;
    public int TargetAverages { get; init; } = 1;
    public FftWindowType WindowType { get; init; } = FftWindowType.Hann;
    public bool NoiseFloorSubtracted { get; init; }
}
