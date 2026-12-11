using JitterMeasurement.Core.Models;
using PhaseLab.UI;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JitterMeasurement.Module.Services;

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static string SettingsDirectory => PhaseLabPaths.JitterSettingsDirectory;

    private static string SettingsFilePath => PhaseLabPaths.JitterSettingsFile;

    private static string LegacySettingsFilePath => PhaseLabPaths.LegacyJitterSettingsFile;

    public static SavedSettings Load()
    {
        MigrateLegacySettingsIfNeeded();

        try
        {
            if (!File.Exists(SettingsFilePath))
            {
                return new SavedSettings();
            }

            var json = File.ReadAllText(SettingsFilePath);
            return JsonSerializer.Deserialize<SavedSettings>(json, JsonOptions) ?? new SavedSettings();
        }
        catch
        {
            return new SavedSettings();
        }
    }

    public static void Save(SavedSettings settings)
    {
        Directory.CreateDirectory(SettingsDirectory);
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        var tempPath = $"{SettingsFilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, SettingsFilePath, overwrite: true);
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

    private static void MigrateLegacySettingsIfNeeded()
    {
        if (File.Exists(SettingsFilePath) || !File.Exists(LegacySettingsFilePath))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            File.Copy(LegacySettingsFilePath, SettingsFilePath);
        }
        catch
        {
            // Best-effort migration.
        }
    }
}
