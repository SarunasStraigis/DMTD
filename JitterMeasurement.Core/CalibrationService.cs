using JitterMeasurement.Core.Models;

namespace JitterMeasurement.Core;

public static class CalibrationService
{
    public static PhaseDetectorCal CalibrateFromVpp(float[] samples)
    {
        if (samples.Length < 64)
        {
            return PhaseDetectorCal.Invalid("Not enough samples for calibration.");
        }

        var isClipping = SignalProcessor.DetectClipping(samples);
        var vpp = SignalProcessor.ComputeRobustVpp(samples);
        if (vpp <= 1e-9)
        {
            return PhaseDetectorCal.Invalid("Signal amplitude is too small for calibration.");
        }

        var vpk = vpp / 2.0;

        return new PhaseDetectorCal
        {
            Vpp = vpp,
            Vpk = vpk,
            KpdVPerRad = vpk,
            KpdVPerDeg = vpk * (Math.PI / 180.0),
            BeatFrequencyHz = 0,
            IsClipping = isClipping,
            IsValid = !isClipping,
            Message = isClipping ? "Warning: input is clipping. Reduce gain before calibrating." : null
        };
    }
}
