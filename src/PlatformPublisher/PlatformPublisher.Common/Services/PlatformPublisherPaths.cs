namespace PlatformPublisher.Common.Services;

public static class PlatformPublisherPaths
{
    public static string HistoricalDataRoot
    {
        get
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            // A fresh Mac profile may not have an Application Support folder yet.
            if (OperatingSystem.IsMacOS() && string.IsNullOrEmpty(root))
                root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support");
            return Path.Combine(root, "YunfanPlatformPublisher");
        }
    }

    public static string DataRoot =>
        AppContext.GetData("Yunfan.ClientWorkspace.Root") is string workspace
            ? Path.Combine(workspace, "platform")
            : HistoricalDataRoot;

    public static string JobStorePath => Path.Combine(DataRoot, "publish-jobs.json");
    public static string AccountStorePath => Path.Combine(DataRoot, "publish-accounts.json");
    public static string MainDatabasePath => Path.Combine(DataRoot, "app.db");
    public static string SettingsDatabasePath => MainDatabasePath;
    public static string AnalyticsDatabasePath => MainDatabasePath;
    public static string LegacySettingsDatabasePath => Path.Combine(DataRoot, "platform-settings.db");
    public static string LegacyAnalyticsDatabasePath => Path.Combine(DataRoot, "analytics.db");
    public static string BackupRoot => Path.Combine(DataRoot, "migration-backups");
}
