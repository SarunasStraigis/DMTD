using JitterMeasurement.Core.Models;
using System.Globalization;
using System.Text;

namespace JitterMeasurement.Core;

public readonly record struct DecadeJitterEntry(
    double LowHz,
    double HighHz,
    double JitterFs,
    double VariancePercent);

public readonly record struct SpurEntry(
    double FrequencyHz,
    double PhaseNoiseDbcPerHz,
    double SpurPowerDbc,
    double JitterFs);

public static class NoiseAnalysis
{
    private static readonly double[] DecadeEdgesHz =
    [
        0.0,
        0.1,
        1.0,
        10.0,
        100.0,
        1_000.0,
        10_000.0,
        100_000.0,
        1_000_000.0,
        10_000_000.0
    ];

    /// <summary>
    /// Breaks down integrated jitter variance across standard frequency decades clipped to [lowHz, highHz].
    /// Bins are partitioned across disjoint half-open segments (with the last segment closed) so
    /// the sum of decade variances equals 100% of the band-integrated variance.
    /// </summary>
    public static IReadOnlyList<DecadeJitterEntry> ComputeDecadeBudget(
        double[] psd,
        double sampleRate,
        int fftSize,
        double lowHz,
        double highHz,
        double kpdVPerRad,
        double harmonicHz)
    {
        if (psd.Length == 0 || fftSize <= 0 || sampleRate <= 0 || kpdVPerRad <= 0 || harmonicHz <= 0 || highHz <= lowHz)
        {
            return Array.Empty<DecadeJitterEntry>();
        }

        var binWidth = sampleRate / fftSize;

        // Determine active clipped decade intervals.
        var segments = new List<(double Low, double High)>();
        for (var k = 0; k < DecadeEdgesHz.Length - 1; k++)
        {
            var segLow = Math.Max(DecadeEdgesHz[k], lowHz);
            var segHigh = Math.Min(DecadeEdgesHz[k + 1], highHz);
            if (segHigh > segLow)
            {
                segments.Add((segLow, segHigh));
            }
        }

        if (segments.Count == 0)
        {
            return Array.Empty<DecadeJitterEntry>();
        }

        var segmentVariances = new double[segments.Count];
        var segmentBinCounts = new int[segments.Count];
        double totalVariance = 0;

        for (var i = 0; i < psd.Length; i++)
        {
            var freq = i * binWidth;
            if (freq < lowHz || freq > highHz)
            {
                continue;
            }

            var binVar = Math.Max(0.0, psd[i]) * binWidth;
            totalVariance += binVar;

            for (var s = 0; s < segments.Count; s++)
            {
                var (segLow, segHigh) = segments[s];
                var isLast = s == segments.Count - 1;
                var inSegment = isLast
                    ? freq >= segLow && freq <= segHigh
                    : freq >= segLow && freq < segHigh;

                if (inSegment)
                {
                    segmentVariances[s] += binVar;
                    segmentBinCounts[s]++;
                    break;
                }
            }
        }

        var results = new List<DecadeJitterEntry>(segments.Count);
        for (var s = 0; s < segments.Count; s++)
        {
            if (segmentBinCounts[s] == 0)
            {
                continue;
            }

            var vRms = Math.Sqrt(Math.Max(0.0, segmentVariances[s]));
            var jitterFs = SignalProcessor.VoltageJitterToFemtoseconds(vRms, kpdVPerRad, harmonicHz);
            var pct = totalVariance > 0 ? 100.0 * segmentVariances[s] / totalVariance : 0.0;
            results.Add(new DecadeJitterEntry(segments[s].Low, segments[s].High, jitterFs, pct));
        }

        return results;
    }

    /// <summary>
    /// Detects top discrete spurs inside [lowHz, highHz] that protrude at least <paramref name="prominenceDb"/>
    /// above the local median PSD floor, and estimates each spur's excess jitter contribution (fs) and SSB power (dBc).
    /// </summary>
    public static IReadOnlyList<SpurEntry> FindTopSpurs(
        double[] psd,
        double sampleRate,
        int fftSize,
        double lowHz,
        double highHz,
        double kpdVPerRad,
        double harmonicHz,
        FftWindowType windowType = FftWindowType.Hann,
        int maxSpurs = 5,
        double prominenceDb = 6.0)
    {
        if (psd.Length < 8 || fftSize <= 0 || sampleRate <= 0 || kpdVPerRad <= 0 || harmonicHz <= 0 || maxSpurs <= 0)
        {
            return Array.Empty<SpurEntry>();
        }

        var binWidth = sampleRate / fftSize;
        var lobeHalfWidth = windowType switch
        {
            FftWindowType.FlatTop => 3,
            FftWindowType.BlackmanHarris => 2,
            _ => 2
        };
        var medianOuterHalfWidth = lobeHalfWidth + 8;
        var minSeparationBins = lobeHalfWidth + 2;
        var invTwoKpdSq = 1.0 / (2.0 * kpdVPerRad * kpdVPerRad);
        var prominenceRatio = Math.Pow(10.0, prominenceDb / 10.0);

        var neighborBuffer = new List<double>(medianOuterHalfWidth * 2);
        var candidates = new List<(int Bin, SpurEntry Entry)>();

        for (var i = 1; i < psd.Length - 1; i++)
        {
            var freq = i * binWidth;
            if (freq < lowHz || freq > highHz)
            {
                continue;
            }

            var peak = psd[i];
            if (peak <= 1e-24 || peak < psd[i - 1] || peak <= psd[i + 1])
            {
                continue;
            }

            // Compute local median floor excluding the spur main lobe [i - lobeHalfWidth, i + lobeHalfWidth].
            neighborBuffer.Clear();
            var start = Math.Max(1, i - medianOuterHalfWidth);
            var end = Math.Min(psd.Length - 1, i + medianOuterHalfWidth);
            for (var j = start; j <= end; j++)
            {
                if (Math.Abs(j - i) <= lobeHalfWidth)
                {
                    continue;
                }

                neighborBuffer.Add(Math.Max(0.0, psd[j]));
            }

            if (neighborBuffer.Count < 3)
            {
                continue;
            }

            neighborBuffer.Sort();
            var floorPsd = neighborBuffer[neighborBuffer.Count / 2];

            if (floorPsd > 0 && peak < floorPsd * prominenceRatio)
            {
                continue;
            }

            // Integrate excess power over the spur main lobe above local median floor.
            double excessVarV2 = 0;
            var lobeStart = Math.Max(1, i - lobeHalfWidth);
            var lobeEnd = Math.Min(psd.Length - 1, i + lobeHalfWidth);
            for (var j = lobeStart; j <= lobeEnd; j++)
            {
                var f = j * binWidth;
                if (f < lowHz || f > highHz)
                {
                    continue;
                }

                var excess = psd[j] - floorPsd;
                if (excess > 0)
                {
                    excessVarV2 += excess * binWidth;
                }
            }

            if (excessVarV2 <= 0)
            {
                continue;
            }

            var excessVRms = Math.Sqrt(excessVarV2);
            var jitterFs = SignalProcessor.VoltageJitterToFemtoseconds(excessVRms, kpdVPerRad, harmonicHz);
            var peakSsb = peak * invTwoKpdSq;
            var phaseNoiseDbcPerHz = peakSsb > 1e-25 ? 10.0 * Math.Log10(peakSsb) : -250.0;
            var spurSsbPower = excessVarV2 * invTwoKpdSq;
            var spurPowerDbc = spurSsbPower > 1e-25 ? 10.0 * Math.Log10(spurSsbPower) : -250.0;

            candidates.Add((i, new SpurEntry(freq, phaseNoiseDbcPerHz, spurPowerDbc, jitterFs)));
        }

        candidates.Sort((a, b) => b.Entry.JitterFs.CompareTo(a.Entry.JitterFs));

        var selected = new List<SpurEntry>(Math.Min(maxSpurs, candidates.Count));
        var selectedBins = new List<int>(Math.Min(maxSpurs, candidates.Count));

        foreach (var (bin, entry) in candidates)
        {
            if (selectedBins.Any(existing => Math.Abs(existing - bin) < minSeparationBins))
            {
                continue;
            }

            selectedBins.Add(bin);
            selected.Add(entry);
            if (selected.Count >= maxSpurs)
            {
                break;
            }
        }

        return selected;
    }

    /// <summary>
    /// Formats an AnalysisSnapshot as an invariant-culture CSV with a metadata comment header.
    /// </summary>
    public static string ExportSnapshotCsv(
        AnalysisSnapshot snapshot,
        AppSettings settings,
        DateTimeOffset? timestampUtc = null)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(16 * 1024);
        var ts = (timestampUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var cal = snapshot.Calibration;
        var calSource = cal is null ? "None" : cal.IsManual ? "Manual" : "Measured";

        sb.AppendLine("# PhaseLab Jitter Spectrum Export");
        sb.AppendLine($"# TimestampUtc: {ts.ToString("O", inv)}");
        sb.AppendLine($"# SampleRateHz: {snapshot.SampleRate.ToString("G17", inv)}");
        sb.AppendLine($"# Window: {snapshot.WindowType}");
        sb.AppendLine($"# Averages: {Math.Max(1, snapshot.CurrentAverages).ToString(inv)}");
        sb.AppendLine($"# NoiseFloorSubtracted: {snapshot.NoiseFloorSubtracted}");
        sb.AppendLine($"# FundamentalHz: {settings.FundamentalHz.ToString("G17", inv)}");
        sb.AppendLine($"# HarmonicNumber: {settings.HarmonicNumber.ToString(inv)}");
        sb.AppendLine(
            $"# IntegrationBandHz: {snapshot.IntegrationBandLowHz.ToString("G17", inv)} - {snapshot.IntegrationBandHighHz.ToString("G17", inv)}");
        sb.AppendLine($"# CalibrationSource: {calSource}");
        sb.AppendLine($"# CalibrationVppFS: {(cal is not null ? cal.Vpp.ToString("G17", inv) : string.Empty)}");
        sb.AppendLine($"# CalibrationKpdFSPerRad: {(cal is not null ? cal.KpdVPerRad.ToString("G17", inv) : string.Empty)}");
        sb.AppendLine(
            $"# IntegratedJitterFs: {(snapshot.Jitter is { IsValid: true } j1 ? j1.IntegratedTFs.ToString("G17", inv) : string.Empty)}");
        sb.AppendLine(
            $"# FullBandwidthJitterFs: {(snapshot.Jitter is { IsValid: true } j2 ? j2.SigmaTFs.ToString("G17", inv) : string.Empty)}");
        sb.AppendLine("freq_hz,psd_fs2_per_hz,phase_noise_dbc_per_hz,cumulative_jitter_fs");

        var freqs = snapshot.PsdFrequenciesHz;
        var psd = snapshot.WelchPsd;
        var phaseNoise = snapshot.PhaseNoiseDbcPerHz;
        var cumFreqs = snapshot.CumulativeJitterFreqHz;
        var cumFs = snapshot.CumulativeJitterFs;

        var count = Math.Min(freqs.Length, psd.Length);
        var hasPhaseNoise = phaseNoise.Length == count;
        var hasCumulative = cumFreqs.Length == count && cumFs.Length == count;

        for (var i = 0; i < count; i++)
        {
            sb.Append(freqs[i].ToString("G17", inv));
            sb.Append(',');
            sb.Append(psd[i].ToString("G17", inv));
            sb.Append(',');
            if (hasPhaseNoise)
            {
                sb.Append(phaseNoise[i].ToString("G17", inv));
            }

            sb.Append(',');
            if (hasCumulative && cumFs[i] > 0)
            {
                sb.Append(cumFs[i].ToString("G17", inv));
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static string FormatFrequencyShort(double hz)
    {
        if (hz >= 1_000_000.0)
        {
            return $"{hz / 1_000_000.0:0.##} MHz";
        }

        if (hz >= 1_000.0)
        {
            return $"{hz / 1_000.0:0.##} kHz";
        }

        return hz >= 10.0 ? $"{hz:0.#} Hz" : $"{hz:0.##} Hz";
    }
}
