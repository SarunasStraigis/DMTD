using JitterMeasurement.Core;
using JitterMeasurement.Core.Models;

namespace JitterMeasurement.Module.Services;

public sealed class SavedSettings
{
    public AppSettings Measurement { get; set; } = new();
    public PhaseDetectorCal? Calibration { get; set; }
    public bool TimeContinuousAutoscale { get; set; }
    public bool FftContinuousAutoscale { get; set; }
    public bool FftLogXAxis { get; set; }
    public FftDisplayMode FftDisplayMode { get; set; } = FftDisplayMode.MagnitudeDbfs;
    public int AverageCount { get; set; } = 1;
    public bool MaxHoldEnabled { get; set; }
    public bool SubtractNoiseFloor { get; set; }
    public MainsMarkersMode MainsMarkers { get; set; } = MainsMarkersMode.Off;
}
