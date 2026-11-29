using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using PublisherShared.Scheduling;
using ShortDrama.Infrastructure.Automation;
using TikTokPublisher.Core.Drama;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Remote;
using TikTokPublisher.Core.Services.VideoDedup;

namespace TikTokPublisher.Core.Services;

public static class ClientSettingsStore
{
    public const string SettingsKey = ClientSettingsPolicy.SettingsKey;

    private static readonly AsyncLocal<Func<ClientSettings>?> TestSettingsOverride = new();

    /// <summary>测试专用：在当前异步调用链内用给定设置替代主数据库，不读写用户真实的 app.db。</summary>
    internal static IDisposable UseSettingsForTests(Func<ClientSettings> loader)
    {
        var previous = TestSettingsOverride.Value;
        TestSettingsOverride.Value = loader;
        return new SettingsOverrideScope(previous);
    }

    private sealed class SettingsOverrideScope(Func<ClientSettings>? previous) : IDisposable
    {
        public void Dispose() => TestSettingsOverride.Value = previous;
    }

    public static ClientSettings Load(string? databasePath = null)
    {
        if (databasePath is null && TestSettingsOverride.Value is { } overrideLoader)
            return overrideLoader();

        var path = ResolvePath(databasePath);
        AppDatabaseInitializer.EnsureInitialized(path);
        TikTokExecutionHistoryService.EnsureStorageOptimized(path);
        TikTokExecutionHistoryService.PruneOldEventsIfDue(path);
        var raw = LoadRawObject(path);
        return ClientSettingsPolicy.Decode(raw);
    }

    public static void Save(ClientSettings settings, string? databasePath = null)
    {
        var path = ResolvePath(databasePath);
        AppDatabaseInitializer.EnsureInitialized(path);
        var existing = LoadRawObject(path) ?? new JsonObject();
        ClientSettingsPolicy.Merge(existing, settings);
        SaveRawObject(path, existing);
        ApplyRuntimeLimits(path, settings);
    }

    public static void Update(Action<ClientSettings> update, string? databasePath = null)
    {
        var path = ResolvePath(databasePath);
        AppDatabaseInitializer.EnsureInitialized(path);
        using var conn = new SqliteConnection($"Data Source={path}");
        conn.Open();
        using var transaction = conn.BeginTransaction();
        var raw = LoadRawObject(conn, transaction) ?? new JsonObject();
        var settings = ClientSettingsPolicy.Decode(raw);
        update(settings);
        ClientSettingsPolicy.Merge(raw, settings);
        SaveRawObject(conn, raw, transaction);
        transaction.Commit();
        ApplyRuntimeLimits(path, settings);
    }

    private static void ApplyRuntimeLimits(string path, ClientSettings settings)
    {
        if (string.Equals(path, MainDatabasePath, StringComparison.OrdinalIgnoreCase))
            QueueWorkloadResourceScheduler.Configure(settings);
    }

    public static void ResetInstallerDataSecrets(string? databasePath = null)
    {
        var path = ResolvePath(databasePath);
        AppDatabaseInitializer.EnsureInitialized(path);

        var existing = LoadRawObject(path) ?? new JsonObject();
        existing["hgnew_account"] = "";
        existing["hgnew_password"] = "";
        existing["hghigh_account"] = "";
        existing["hghigh_password"] = "";
        existing["downloader_api_key"] = "";
        existing["ai_text_api_key"] = "";
        existing["image_model_api_key"] = "";
        existing["ofox_image2_api_key"] = "";
        SaveRawObject(path, existing);
    }

    public static void ResetHgnewCredentials(string? databasePath = null) =>
        ResetInstallerDataSecrets(databasePath);

    internal static void ResetTikTokPublishPromptToDefault(string databasePath)
    {
        AppDatabaseInitializer.EnsureInitialized(databasePath);
        using var connection = AppDatabaseInitializer.OpenConnection(databasePath);
        using var transaction = connection.BeginTransaction();
        var existing = LoadRawObject(connection, transaction) ?? new JsonObject();
        existing["ai_publish_info_prompt"] = ClientSettingsDefaults.TikTokUnifiedPublishInfoPrompt;
        SaveRawObject(connection, existing, transaction);
        transaction.Commit();
    }

    public static string MainDatabasePath => AppPaths.AppDatabaseFile;

    public static string WorkspaceDatabasePath(string? workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            return "";
        }

        return WorkspaceDatabaseLocation.Resolve(workspacePath).Path;
    }

    private static JsonObject? LoadRawObject(string? databasePath = null)
    {
        var path = ResolvePath(databasePath);
        if (!File.Exists(path))
        {
            return null;
        }

        using var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly");
        conn.Open();
        return LoadRawObject(conn);
    }

    private static JsonObject? LoadRawObject(SqliteConnection conn, SqliteTransaction? transaction = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT value_json FROM app_settings WHERE key = $key LIMIT 1";
        cmd.Parameters.AddWithValue("$key", SettingsKey);
        var json = cmd.ExecuteScalar()?.ToString();
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        return JsonNode.Parse(json)?.AsObject();
    }

    private static void SaveRawObject(string path, JsonObject settings)
    {
        using var conn = new SqliteConnection($"Data Source={path}");
        conn.Open();
        SaveRawObject(conn, settings);
    }

    private static void SaveRawObject(SqliteConnection conn, JsonObject settings, SqliteTransaction? transaction = null)
    {
        var now = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss");
        var payload = settings.ToJsonString(new JsonSerializerOptions { WriteIndented = false });

        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO app_settings (key, value_json, updated_at)
            VALUES ($key, $json, $now)
            ON CONFLICT(key) DO UPDATE SET
                value_json = excluded.value_json,
                updated_at = excluded.updated_at
            """;
        cmd.Parameters.AddWithValue("$key", SettingsKey);
        cmd.Parameters.AddWithValue("$json", payload);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();
    }

    public static void PatchPikachuRuntimeFields(string? fanqieCookie = null, string? deviceId = null, string? databasePath = null)
    {
        if (string.IsNullOrWhiteSpace(fanqieCookie) && string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        var settings = Load(databasePath);
        if (!string.IsNullOrWhiteSpace(fanqieCookie))
        {
            settings.PikachuFanqieCookie = ClientSettingsPolicy.NormalizePikachuFanqieCookie(fanqieCookie);
        }

        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            settings.PikachuDeviceId = deviceId.Trim().ToUpperInvariant();
        }

        Save(settings, databasePath);
    }

    public static void RememberServerDispatchMode(string? mode, string? databasePath = null)
    {
        var canonical = QueueProjectSlotCoordinator.NormalizeServerDispatchMode(mode);
        if (canonical.Length == 0)
            return;
        var settings = Load(databasePath);
        if (string.Equals(settings.ServerDispatchMode, canonical, StringComparison.Ordinal))
            return;
        Update(current => current.ServerDispatchMode = canonical, databasePath);
    }

    public static void PatchHongguoAppPlaybackIdentity(string deviceId, string installId, string? databasePath = null)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(installId))
            return;

        var settings = Load(databasePath);
        settings.HongguoAppDeviceId = deviceId.Trim();
        settings.HongguoAppInstallId = installId.Trim();
        Save(settings, databasePath);
    }

    public static string NormalizeDramaDownloadQuality(string? quality) => ClientSettingsPolicy.NormalizeDramaDownloadQuality(quality);
    public static string ResolvePublishInfoPrompt(ClientSettings settings) => ClientSettingsPolicy.ResolvePublishInfoPrompt(settings);
    public static string ResolveKuaishouPublishInfoPrompt(ClientSettings settings) => ClientSettingsPolicy.ResolveKuaishouPublishInfoPrompt(settings);
    public static string ResolvePosterAgentPrompt(ClientSettings settings, string? mode) => ClientSettingsPolicy.ResolvePosterAgentPrompt(settings, mode);
    public static string ResolveKuaishouPosterPrompt(ClientSettings settings, bool horizontal, string? mode) => ClientSettingsPolicy.ResolveKuaishouPosterPrompt(settings, horizontal, mode);
    public static string StoredPosterAgentPrompt(string? value, string? mode) => ClientSettingsPolicy.StoredPosterAgentPrompt(value, mode);
    public static string StoredKuaishouPosterPrompt(string? value, bool horizontal, string? mode) => ClientSettingsPolicy.StoredKuaishouPosterPrompt(value, horizontal, mode);
    public static string WithPosterTitlePlaceholder(string prompt) => ClientSettingsPolicy.WithPosterTitlePlaceholder(prompt);
    public static string NormalizeUdid(string? value) => ClientSettingsPolicy.NormalizeUdid(value);
    internal static string NormalizePosterMode(string? value) => ClientSettingsPolicy.NormalizePosterMode(value);
    internal static string NormalizeRoleReferenceSelectionMode(string? value) => ClientSettingsPolicy.NormalizeRoleReferenceSelectionMode(value);
    internal static string NormalizeRoleVectorViewMode(string? value) => ClientSettingsPolicy.NormalizeRoleVectorViewMode(value);
    internal static void RemoveRetiredCommandSettings(JsonObject settings) => ClientSettingsPolicy.RemoveRetiredCommandSettings(settings);

    private static string ResolvePath(string? databasePath) =>
        string.IsNullOrWhiteSpace(databasePath) ? AppPaths.AppDatabaseFile : Path.GetFullPath(databasePath);
}
