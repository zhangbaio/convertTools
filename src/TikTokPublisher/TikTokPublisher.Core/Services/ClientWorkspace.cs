using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using PublisherShared.Licensing;

namespace TikTokPublisher.Core.Services;

/// <summary>One verified software user per process. Select before opening any business stores.</summary>
public static partial class ClientWorkspace
{
    public const string RootKey = "Yunfan.ClientWorkspace.Root";
    public static string? Root => AppContext.GetData(RootKey) as string;
    public static string? Id { get; private set; }
    public static string? User { get; private set; }
    public static bool Active => Id != null;
    public static string BaseDirectory => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "YunfanWorkspaces");
    private static string Account(LicenseState state) =>
        new[] { state.AccountUsername, state.Email, state.LicenseKey }.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim() ?? "";

    internal static string Key(LicenseState state)
    {
        var name = Account(state);
        if (name.Length == 0 || !state.IsActivated()) throw new InvalidOperationException("请先登录软件账号。");
        return KeyFor(state.ServerUrl, name);
    }

    private static string KeyFor(string serverUrl, string name)
    {
        var server = (serverUrl ?? "").Trim().TrimEnd('/');
        if (Uri.TryCreate(server, UriKind.Absolute, out var url))
            server = url.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server + "\n" + name))).ToLowerInvariant();
    }

    public static bool Matches(LicenseState state) => !Active || state.IsActivated() && Key(state) == Id;

    public static void CheckCurrent()
    {
        if (Active) CheckCurrent(LicenseStore.Load());
    }

    public static void CheckCurrent(LicenseState state)
    {
        if (!Matches(state))
            throw new InvalidOperationException("软件登录账号已变化，请重新启动客户端。");
    }

    public static string WorkRoot(string path)
    {
        if (!Active) return path;
        CheckDirectory(path);
        return Path.Combine(Path.GetFullPath(path), "workspace-" + Id![..16]);
    }

    // Capture the previous owner before a login can replace license_state.bin.
    public static void ReserveLegacyOwner(LicenseState previous)
    {
        if (File.Exists(Path.Combine(BaseDirectory, "legacy-owner"))) return;
        ReserveLegacyOwner(BaseDirectory, previous, Path.Combine(LicenseStore.StateDirectory, "app.db"));
    }

    internal static void ReserveLegacyOwner(string directory, LicenseState previous, string? previousDatabase = null)
    {
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "legacy-owner");
        if (File.Exists(file)) return;
        var owner = previous.IsActivated() ? Key(previous) : PreviousOwner(previousDatabase) ?? "unassigned";
        using var gate = new FileStream(Path.Combine(directory, "claim.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (!File.Exists(file)) AtomicWrite(file, owner);
    }

    private static string? PreviousOwner(string? database)
    {
        if (!File.Exists(database)) return null;
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='app_settings'";
        if (command.ExecuteScalar() == null) return null;
        command.CommandText = """
            SELECT json_extract(value_json,'$.auth_last_username'),json_extract(value_json,'$.auth_server_url')
            FROM app_settings WHERE key='client_settings' AND json_valid(value_json)
            """;
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.IsDBNull(0) || reader.IsDBNull(1)) return null;
        var name = reader.GetString(0).Trim();
        return name.Length > 0 && LicenseServerTrust.TryNormalizeServer(reader.GetString(1), out var origin)
            ? KeyFor(origin, name) : null;
    }

    private static void AtomicWrite(string file, string data)
    {
        var tmp = file + "." + Guid.NewGuid().ToString("N");
        try { File.WriteAllText(tmp, data); File.Move(tmp, file, overwrite: true); }
        finally { File.Delete(tmp); }
    }

    public static async Task<bool> SelectAsync(LicenseState state, Func<string, Task<bool?>> confirm)
    {
        var key = Key(state);
        if (Active) return Id == key;
        if (Key(LicenseStore.Load()) != key) throw new InvalidOperationException("登录身份发生变化，请重新启动。");
        var path = await ResolveRootAsync(state, confirm);
        if (Key(LicenseStore.Load()) != key) throw new InvalidOperationException("登录账号已变化，已终止工作区加载。");
        if (path == null) return false;
        Bind(state, path);
        return true;
    }

    private static Task<string?> ResolveRootAsync(LicenseState state, Func<string, Task<bool?>> confirm) =>
        SelectRootAsync(BaseDirectory, LegacyRoots(), state, confirm);

    private static string[] LegacyRoots()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return
        [
            AppPaths.DataRootOverride ?? AppPaths.DefaultDataRoot,
            Path.Combine(local, "YunfanPlatformPublisher"),
            Path.Combine(local, "ChannelsPublisher"),
            Path.Combine(profile, ".weixin_channel_tool"),
        ];
    }

    private static void Bind(LicenseState state, string path)
    {
        // Legacy accounts use the original directories, even after an isolated session.
        var key = Key(state);
        AppContext.SetData(RootKey, path.Length == 0 ? null : path);
        Id = key;
        User = string.IsNullOrWhiteSpace(state.AccountUsername) && string.IsNullOrWhiteSpace(state.Email)
            ? LicenseStore.MaskLicenseKey(state.LicenseKey) : Account(state);
    }

    public static async Task<bool> SwitchAsync(LicenseState next, Func<string, Task<bool?>> confirmMigration,
        Func<Task<bool>> stop, Func<Task> open)
    {
        if (!Active || ExitRequested || Matches(next)) return false;
        CheckCurrent();
        var path = await ResolveRootAsync(next, confirmMigration);
        if (path == null || ExitRequested) return false;
        var previousPath = Root ?? "";
        var previous = LicenseStore.Load();
        CheckCurrent(previous);
        async Task<bool> DrainAsync()
        {
            if (!await stop()) return false;
            // Never overwrite an external login change during shutdown.
            previous = LicenseStore.Load();
            CheckCurrent(previous);
            return true;
        }

        var switched = await ReplaceAsync(DrainAsync, () =>
        {
            Bind(next, path);
            LicenseStore.Save(next);
        }, () =>
        {
            Bind(previous, previousPath);
            LicenseStore.Save(previous);
        }, open);
        if (switched) _ = RevokeUnusedAsync(previous);
        return switched;
    }

    internal static async Task<bool> ReplaceAsync(Func<Task<bool>> stop, Action activate, Action restore, Func<Task> open)
    {
        if (!await stop()) return false;
        try
        {
            activate();
            await open();
            return true;
        }
        catch
        {
            restore();
            await open();
            throw;
        }
    }

    private const string LegacyMode = "legacy";
    private const string IsolatedMode = "isolated";
    private const string IsolatedChoice = "isolated-explicit";

    internal static async Task<string?> SelectRootAsync(string directory, string[] legacy, LicenseState state,
        Func<string, Task<bool?>> confirm)
    {
        var key = Key(state);
        var path = Path.Combine(directory, key);
        Directory.CreateDirectory(path);
        var marker = Path.Combine(path, "local-mode");
        using var gate = new FileStream(Path.Combine(directory, "claim.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var eligible = File.ReadAllText(Path.Combine(directory, "legacy-owner")) == key;
        var mode = File.Exists(marker) ? File.ReadAllText(marker) : null;
        var retained = eligible && HasLegacyData(legacy);
        // An older build wrote "isolated" both for an explicit blank workspace and for a silent switch.
        // Ask the original owner once more while the old login files are still present.
        if (mode is null || (mode == IsolatedMode && retained && !ContainsLoginSnapshot(path)))
        {
            if (retained)
            {
                var choice = await confirm(Account(state));
                if (choice == null) return null;
                if (choice.Value) await Task.Run(() => Backup(path, legacy));
                mode = choice.Value ? LegacyMode : IsolatedChoice;
                AtomicWrite(marker, mode);
            }
            else if (mode is null)
            {
                mode = IsolatedMode;
                AtomicWrite(marker, mode);
            }
        }

        return mode switch
        {
            LegacyMode when eligible => "",
            IsolatedMode or IsolatedChoice => path,
            _ => throw new InvalidOperationException("本地工作区归属校验失败，请检查工作区索引。")
        };
    }

    private static bool HasLegacyData(IEnumerable<string> roots) => roots.Any(root =>
        Directory.Exists(root) && (File.Exists(Path.Combine(root, "accounts.json")) ||
                                   File.Exists(Path.Combine(root, "app.db")) ||
                                   ContainsLoginSnapshot(root)));

    private static bool ContainsLoginSnapshot(string root)
    {
        if (!Directory.Exists(root)) return false;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(pending.Pop()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var entry in entries)
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(entry); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    if (!SkipDirectory(Path.GetFileName(entry))) pending.Push(entry);
                    continue;
                }
                if (IsLoginSnapshot(Path.GetFileName(entry))) return true;
            }
        }
        return false;
    }

    private static bool SkipDirectory(string name) =>
        name.Equals("browser-profile", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("chromium-profile", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("ms-playwright", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("before-migration-", StringComparison.OrdinalIgnoreCase);

    private static bool IsLoginSnapshot(string name) =>
        name.Contains("auth_state", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("auth-state", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("storage-state.json", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("weixin-auth.json", StringComparison.OrdinalIgnoreCase);

    private static void Backup(string path, string[] legacy)
    {
        var backup = Path.Combine(path, "before-migration-" + Guid.NewGuid().ToString("N"));
        for (int i = 0; i < legacy.Length; i++)
        {
            if (!Directory.Exists(legacy[i])) continue;
            var destination = Directory.CreateDirectory(Path.Combine(backup, i.ToString())).FullName;
            foreach (var file in Directory.EnumerateFiles(legacy[i]))
            {
                var target = Path.Combine(destination, Path.GetFileName(file));
                if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) File.Copy(file, target);
                if (!file.EndsWith(".db", StringComparison.OrdinalIgnoreCase)) continue;
                using var source = new SqliteConnection(new SqliteConnectionStringBuilder
                    { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                using var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Pooling = false }.ToString());
                source.Open();
                copy.Open();
                source.BackupDatabase(copy);
            }
        }
    }

    public static bool ExitRequested { get; private set; }
    private static bool _restart;
    public static void RequestExit(bool restart)
    {
        ExitRequested = true;
        _restart = restart;
    }

    public static void CancelExit() => ExitRequested = _restart = false;

    public static async Task RevokeUnusedAsync(LicenseState state)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try { await LicenseAuthService.RevokeInactiveSessionAsync(state, timeout.Token).ConfigureAwait(false); }
        catch (Exception ex) { Trace.TraceWarning("未能注销非当前会话：{0}", ex.GetType().Name); }
    }

    public static void CompleteExit()
    {
        if (!ExitRequested) return;
        var active = LicenseStore.Load();
        if (active.IsActivated() && !Matches(active)) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try { Task.Run(() => LicenseAuthService.LogoutAsync(timeout.Token)).GetAwaiter().GetResult(); }
        catch (Exception ex) { Trace.TraceWarning("工作区退出时未能联网注销：{0}", ex.GetType().Name); }
        LicenseStore.Clear();
        if (!_restart) return;
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("无法定位客户端，请手动启动。");
        var start = new ProcessStartInfo(exe) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        Process.Start(start)?.Dispose();
    }
}
