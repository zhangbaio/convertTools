using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PlatformPublisher.Desktop.Services;

internal static class KuaishouCloudLoginState
{
    private const int MaxSnapshotBytes = 256 * 1024;
    private const int MaxBackupBytes = 4 * 1024 * 1024;
    private const int Iterations = 600_000;
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    internal sealed record Snapshot(string AccountId, string Edition, string? PlatformId, byte[] State,
        string? Phone = null, string? Password = null)
    {
        public Dictionary<string, string>? TextKeys { get; init; }
        public Dictionary<string, string>? ImageKeys { get; init; }
        public string[]? Missing { get; init; }
        public byte[]? Template { get; init; }
        public byte[]? Seal { get; init; }
        public KuaishouDownloadBackup? Download { get; init; }
        public Dictionary<string, byte[]>? ImageTemplate { get; init; }
        public override string ToString() => $"快手账号 {AccountId}（{Edition}）";
    }
    internal sealed record ProtectedBackup(int Count, byte[] Salt, byte[] Nonce, byte[] Tag, byte[] Ciphertext,
        int? SessionCount = null, int CredentialCount = 0);

    public static byte[]? Read(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is 0 or > MaxSnapshotBytes)
                return null;
            var data = new byte[(int)file.Length];
            file.ReadExactly(data);
            return Filter(data);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static byte[]? Filter(byte[] data)
    {
        if (data.Length is 0 or > MaxSnapshotBytes)
            return null;
        try
        {
            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("cookies", out var cookies) ||
                cookies.ValueKind != JsonValueKind.Array)
                return null;

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var filtered = cookies.EnumerateArray().Where(cookie =>
                IsKuaishouHost(Text(cookie, "domain").TrimStart('.')) &&
                Text(cookie, "name").Length > 0 && Text(cookie, "value").Length > 0 &&
                (!cookie.TryGetProperty("expires", out var expiry) ||
                    expiry.ValueKind == JsonValueKind.Number && expiry.TryGetDouble(out var timestamp) &&
                    (timestamp == -1 || timestamp > now))).ToArray();
            if (filtered.Length == 0)
                return null;

            var origins = root.TryGetProperty("origins", out var localStorage) && localStorage.ValueKind == JsonValueKind.Array
                ? localStorage.EnumerateArray().Where(origin =>
                    Uri.TryCreate(Text(origin, "origin"), UriKind.Absolute, out var uri) &&
                    uri.Scheme == Uri.UriSchemeHttps && IsKuaishouHost(uri.IdnHost)).ToArray()
                : [];
            return JsonSerializer.SerializeToUtf8Bytes(new { cookies = filtered, origins });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static ProtectedBackup Protect(IReadOnlyList<Snapshot> snapshots, string passphrase)
    {
        if (string.IsNullOrWhiteSpace(passphrase) || passphrase.Length < 12)
            throw new InvalidOperationException("备份口令至少需要 12 个字符。");

        var salt = RandomNumberGenerator.GetBytes(16);
        return Protect(snapshots, DeriveKey(passphrase, salt), salt, Context(snapshots.Count));
    }

    public static ProtectedBackup Protect(IReadOnlyList<Snapshot> snapshots, byte[] key, byte[] salt, byte[] context)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(snapshots, WireJson);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        try
        {
            if (plaintext.Length > MaxBackupBytes)
                throw new InvalidDataException("快手加密资料超过 4 MB，请检查登录状态、承诺函模板和印章大小。");
            var ciphertext = new byte[plaintext.Length];
            using var cipher = new AesGcm(key, tag.Length);
            cipher.Encrypt(nonce, plaintext, ciphertext, tag, context);
            return new ProtectedBackup(snapshots.Count, salt, nonce, tag, ciphertext,
                snapshots.Count(item => item.State.Length > 0), snapshots.Count(item => item.Phone is not null));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static void Validate(ProtectedBackup backup, int accountCount)
    {
        if (backup.Count < 1 || backup.Count > accountCount ||
            backup.SessionCount is < 0 || backup.SessionCount > backup.Count ||
            backup.CredentialCount < 0 || backup.CredentialCount > backup.Count ||
            backup.Salt is not { Length: 16 } || backup.Nonce is not { Length: 12 } ||
            backup.Tag is not { Length: 16 } || backup.Ciphertext is not { Length: > 0 and <= MaxBackupBytes })
            throw new InvalidDataException("快手登录状态备份格式不正确。");
    }

    public static Snapshot[] Unlock(ProtectedBackup backup, string passphrase) =>
        Unlock(backup, DeriveKey(passphrase, backup.Salt), Context(backup.Count));

    public static Snapshot[] Unlock(ProtectedBackup backup, byte[] key, byte[] context)
    {
        var plaintext = new byte[backup.Ciphertext.Length];
        try
        {
            using var cipher = new AesGcm(key, backup.Tag.Length);
            cipher.Decrypt(backup.Nonce, backup.Ciphertext, backup.Tag, plaintext, context);
            var snapshots = JsonSerializer.Deserialize<Snapshot[]>(plaintext, WireJson);
            if (snapshots?.Length != backup.Count)
                throw new InvalidDataException("快手登录状态备份的账号清单不完整。");
            return snapshots;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static string Stage(string databasePath, string accountId, string edition, byte[] state)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(accountId))).ToLowerInvariant();
        var folder = Path.Combine(Path.GetDirectoryName(databasePath)!, "cloud-login-states", key, edition);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".json");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var created = false;
        try
        {
            using var file = new FileStream(path, options);
            created = true;
            file.Write(state);
            file.Flush(flushToDisk: true);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (created)
                DeleteStaged(path);
            throw new IOException("无法保存快手登录状态。", ex);
        }
    }

    public static void DeleteStaged(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static byte[] DeriveKey(string passphrase, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, Iterations, HashAlgorithmName.SHA256, 32);

    private static byte[] Context(int count) =>
        Encoding.UTF8.GetBytes(FormattableString.Invariant($"Kuaishou cloud login state v1/{count}"));

    private static bool IsKuaishouHost(string host) =>
        host.Equals("kuaishou.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".kuaishou.com", StringComparison.OrdinalIgnoreCase);

    private static string Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
