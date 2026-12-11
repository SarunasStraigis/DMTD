using Dmtd.Core;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dmtd.Core;

public static class DmtdSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static DmtdSettings Load()
    {
        try
        {
            if (!File.Exists(AppDataPaths.DmtdSettingsFile))
            {
                return TryMigrateFromRepoConfig() ?? new DmtdSettings();
            }

            return LoadFromFile(AppDataPaths.DmtdSettingsFile);
        }
        catch
        {
            return new DmtdSettings();
        }
    }

    public static DmtdSettings LoadFromFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return new DmtdSettings();
            }

            var json = File.ReadAllText(filePath);
            var settings = JsonSerializer.Deserialize<DmtdSettings>(json, JsonOptions) ?? new DmtdSettings();
            NormalizeBlockSettings(settings, json);
            return settings;
        }
        catch
        {
            return new DmtdSettings();
        }
    }

    public static void Save(DmtdSettings settings) => SaveToFile(settings, AppDataPaths.DmtdSettingsFile);

    public static void SaveToFile(DmtdSettings settings, string filePath)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(settings, JsonOptions);
        WriteAllTextAtomic(filePath, json);
    }

    private static void WriteAllTextAtomic(string filePath, string content)
    {
        var tempPath = $"{filePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, content);
            File.Move(tempPath, filePath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }

            throw;
        }
    }

    private static DmtdSettings? TryMigrateFromRepoConfig()
    {
        try
        {
            var repoConfig = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "config.json");
            if (!File.Exists(repoConfig))
            {
                repoConfig = Path.Combine(Directory.GetCurrentDirectory(), "config.json");
            }

            if (!File.Exists(repoConfig))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(repoConfig));
            var root = doc.RootElement;
            var settings = new DmtdSettings();
            if (root.TryGetProperty("sample_rate", out var sr))
            {
                settings.SampleRate = sr.GetInt32();
            }

            if (root.TryGetProperty("block_size", out var bs))
            {
                settings.BlockDurationMs = bs.GetInt32() * 1000.0 / Math.Max(1, settings.SampleRate);
            }

            if (root.TryGetProperty("beat_frequency", out var bf))
            {
                settings.BeatFrequency = bf.GetDouble();
            }

            if (root.TryGetProperty("ref_frequency", out var rf))
            {
                settings.RefFrequency = rf.GetDouble();
            }

            if (root.TryGetProperty("freq_estimator", out var fe))
            {
                settings.FreqEstimator = fe.GetString() switch
                {
                    "fixed" => FreqEstimator.Fixed,
                    _ => FreqEstimator.FftPeak
                };
            }

            if (root.TryGetProperty("freq_source", out var fs))
            {
                settings.FreqSource = fs.GetString() switch
                {
                    "avg_ab" => FreqSource.AvgAb,
                    _ => FreqSource.ChA
                };
            }

            if (root.TryGetProperty("iq_window", out var iw))
            {
                settings.IqWindow = iw.GetString() == "none" ? IqWindow.None : IqWindow.Hann;
            }

            if (root.TryGetProperty("iq_min_mag", out var imm))
            {
                settings.IqMinMag = imm.GetDouble();
            }

            Save(settings);
            return settings;
        }
        catch
        {
            return null;
        }
    }

    private static void NormalizeBlockSettings(DmtdSettings settings, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("block_duration_ms", out var blockDurationMs))
            {
                settings.BlockDurationMs = Math.Clamp(blockDurationMs.GetDouble(), 100, 60_000);
                return;
            }

            if (root.TryGetProperty("block_size", out var legacyBlockSize))
            {
                var sampleRate = settings.SampleRate > 0 ? settings.SampleRate : 192_000;
                settings.BlockDurationMs = Math.Clamp(
                    legacyBlockSize.GetInt32() * 1000.0 / sampleRate,
                    100,
                    60_000);
                return;
            }
        }
        catch
        {
            // Ignore malformed legacy fields.
        }

        if (settings.BlockDurationMs <= 0)
        {
            settings.BlockDurationMs = 1000.0;
        }
    }
}
