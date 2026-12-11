namespace Dmtd.Core;

public readonly record struct CircularPhaseStats(double Mean, double Std, int Count, double Min, double Max);

public static class PhaseMath
{
    public static double WrapPrincipal(double phiRad) =>
        Math.Atan2(Math.Sin(phiRad), Math.Cos(phiRad));

    public static double PsPerRad(double refFrequencyHz) =>
        refFrequencyHz > 0 ? 1e12 / (2.0 * Math.PI * refFrequencyHz) : 0;

    public static double? ComputeCircularMeanPs(
        IReadOnlyList<double> valuesPs,
        double refFrequencyHz,
        int startIndex = 0,
        int? count = null)
    {
        var n = count ?? (valuesPs.Count - startIndex);
        if (n <= 0 || startIndex < 0 || startIndex + n > valuesPs.Count)
        {
            return null;
        }

        var psPerRad = PsPerRad(refFrequencyHz);
        if (psPerRad <= 0)
        {
            double linearSum = 0;
            for (var i = startIndex; i < startIndex + n; i++)
            {
                linearSum += valuesPs[i];
            }

            return linearSum / n;
        }

        var radPerPs = 1.0 / psPerRad;
        double sinSum = 0;
        double cosSum = 0;
        for (var i = startIndex; i < startIndex + n; i++)
        {
            var angle = valuesPs[i] * radPerPs;
            sinSum += Math.Sin(angle);
            cosSum += Math.Cos(angle);
        }

        if (double.Hypot(cosSum, sinSum) < 1e-12)
        {
            return valuesPs[startIndex + n - 1];
        }

        return Math.Atan2(sinSum, cosSum) * psPerRad;
    }

    public static CircularPhaseStats? ComputeCircularStatsPs(
        IReadOnlyList<double> valuesPs,
        double refFrequencyHz)
    {
        var count = valuesPs.Count;
        if (count == 0)
        {
            return null;
        }

        var psPerRad = PsPerRad(refFrequencyHz);
        if (psPerRad <= 0)
        {
            double sum = 0;
            var min = valuesPs[0];
            var max = valuesPs[0];
            for (var i = 0; i < count; i++)
            {
                var v = valuesPs[i];
                sum += v;
                if (v < min) min = v;
                if (v > max) max = v;
            }

            var mean = sum / count;
            double sq = 0;
            for (var i = 0; i < count; i++)
            {
                var d = valuesPs[i] - mean;
                sq += d * d;
            }

            return new CircularPhaseStats(mean, Math.Sqrt(sq / count), count, min, max);
        }

        var radPerPs = 1.0 / psPerRad;
        double sinSum = 0;
        double cosSum = 0;
        for (var i = 0; i < count; i++)
        {
            var angle = valuesPs[i] * radPerPs;
            sinSum += Math.Sin(angle);
            cosSum += Math.Cos(angle);
        }

        var meanRad = double.Hypot(cosSum, sinSum) < 1e-12
            ? valuesPs[^1] * radPerPs
            : Math.Atan2(sinSum, cosSum);
        var meanPs = meanRad * psPerRad;

        double sqSum = 0;
        var minDelta = double.PositiveInfinity;
        var maxDelta = double.NegativeInfinity;
        for (var i = 0; i < count; i++)
        {
            var deltaPs = WrapPrincipal(valuesPs[i] * radPerPs - meanRad) * psPerRad;
            sqSum += deltaPs * deltaPs;
            if (deltaPs < minDelta) minDelta = deltaPs;
            if (deltaPs > maxDelta) maxDelta = deltaPs;
        }

        return new CircularPhaseStats(
            meanPs,
            Math.Sqrt(sqSum / count),
            count,
            meanPs + minDelta,
            meanPs + maxDelta);
    }
}
