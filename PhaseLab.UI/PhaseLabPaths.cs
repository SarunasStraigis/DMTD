using System.IO;

namespace PhaseLab.UI;

public static class PhaseLabPaths
{
    public static string Root =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PhaseLab");

    public static string ShellSettingsFile => Path.Combine(Root, "settings.json");

    public static string JitterSettingsDirectory => Path.Combine(Root, "JitterMeasurement");

    public static string JitterSettingsFile => Path.Combine(JitterSettingsDirectory, "settings.json");

    public static string LegacyJitterSettingsFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "JitterMeasurement", "settings.json");
}
