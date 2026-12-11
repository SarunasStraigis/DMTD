namespace JitterMeasurement.Core;

public enum FftWindowType
{
    Hann,
    BlackmanHarris,
    FlatTop
}

public enum FftDisplayMode
{
    MagnitudeDbfs,
    PhaseNoiseDbcPerHz
}

public enum MainsMarkersMode
{
    Off,
    Hz50,
    Hz60
}
