using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using PhaseLab.UI;

namespace PhaseLab.Shell.Services;

public sealed class ShellSettings
{
    public string ActiveModeId { get; set; } = "dmtd";
    public bool ApiEnabled { get; set; } = true;
    public int ApiPort { get; set; } = 8787;
    public ThemePreference Theme { get; set; } = ThemePreference.System;
}

public static class ShellSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static ShellSettings Load() => LoadFromFile(PhaseLabPaths.ShellSettingsFile);

    public static ShellSettings LoadFromFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return new ShellSettings();
            }

            var json = File.ReadAllText(filePath);
            var settings = JsonSerializer.Deserialize<ShellSettings>(json, JsonOptions) ?? new ShellSettings();
            if (settings.ApiPort is < 1 or > 65535)
            {
                settings.ApiPort = 8787;
            }

            return settings;
        }
        catch
        {
            return new ShellSettings();
        }
    }

    public static void Save(ShellSettings settings) => SaveToFile(settings, PhaseLabPaths.ShellSettingsFile);

    public static void SaveToFile(ShellSettings settings, string filePath)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(settings, JsonOptions);
        var tempPath = $"{filePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json);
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
}
