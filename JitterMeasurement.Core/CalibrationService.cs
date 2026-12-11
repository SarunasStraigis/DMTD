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
            IsManual = false,
            Message = isClipping ? "Warning: input is clipping. Reduce gain before calibrating." : null
        };
    }

    public static PhaseDetectorCal FromManualKpd(double kpdVPerRad)
    {
        if (!double.IsFinite(kpdVPerRad) || kpdVPerRad <= 1e-9)
        {
            return PhaseDetectorCal.Invalid("Kpd must be a positive number.");
        }

        return new PhaseDetectorCal
        {
            Vpp = kpdVPerRad * 2.0,
            Vpk = kpdVPerRad,
            KpdVPerRad = kpdVPerRad,
            KpdVPerDeg = kpdVPerRad * (Math.PI / 180.0),
            BeatFrequencyHz = 0,
            IsClipping = false,
            IsValid = true,
            IsManual = true,
            Message = null
        };
    }

    public static PhaseDetectorCal FromManualVpp(double vpp) =>
        !double.IsFinite(vpp) || vpp <= 1e-9
            ? PhaseDetectorCal.Invalid("Vpp must be a positive number.")
            : FromManualKpd(vpp / 2.0);
}
