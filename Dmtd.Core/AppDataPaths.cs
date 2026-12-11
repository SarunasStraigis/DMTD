namespace Dmtd.Core;

public static class AppDataPaths
{
    public static string Root =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PhaseLab");

    public static string DmtdSettingsDirectory => Path.Combine(Root, "Dmtd");

    public static string DmtdSettingsFile => Path.Combine(DmtdSettingsDirectory, "settings.json");

    public static string DmtdHistoryFile => Path.Combine(DmtdSettingsDirectory, "history.db");
}
