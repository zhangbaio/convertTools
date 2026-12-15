using System.Security.Cryptography;
using System.Text.Json;

namespace TikTokPublisher.Core.Services;

public sealed record WorkspaceAccountChoice(string Id, string Name, bool Exists = false);
public sealed record WorkspaceAccountData(string Id, string Name, byte[] Data);
public sealed record WorkspacePackage(string Platform, WorkspaceAccountData[] Accounts)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ContainsSecrets { get; init; }

    private const int Limit = 128 * 1024 * 1024;
    private static readonly byte[] Plain = "YFCFG01\n"u8.ToArray();
    private static readonly byte[] Protected = "YFCFG1E\n"u8.ToArray();

    private static readonly byte[] AccountProtected = "YFCFG2A\n"u8.ToArray();
    private const int EnvelopeSize = 60;

    public static bool IsEncrypted(string path) => !ReadPrefix(path).SequenceEqual(Plain);
    public static bool RequiresPassword(string path) => ReadPrefix(path).SequenceEqual(Protected);

    private static byte[] ReadPrefix(string path)
    {
        using var file = File.OpenRead(path);
        var prefix = new byte[8];
        file.ReadExactly(prefix);
        if (!prefix.SequenceEqual(Plain) && !prefix.SequenceEqual(Protected) && !prefix.SequenceEqual(AccountProtected))
            throw new InvalidDataException("无法识别账号配置包。");
        return prefix;
    }

    public void Save(string path, string? password) => SaveCore(path, password, null);

    public async Task SaveForAccountAsync(string path, TikTokManagementConfigSyncService service, CancellationToken ct)
    {
        if (!ContainsSecrets)
        {
            Save(path, null);
            return;
        }
        var issued = await service.WorkspaceKeyAsync(null, ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            SaveCore(path, null, issued);
        }
        finally { CryptographicOperations.ZeroMemory(issued); }
    }

    private void SaveCore(string path, string? password, byte[]? issued)
    {
        ClientWorkspace.CheckCurrent();
        Validate(Platform);
        if (ContainsSecrets && issued is null && string.IsNullOrEmpty(password))
            throw new InvalidOperationException("含登录信息或密钥的配置包必须加密保存。");
        var data = JsonSerializer.SerializeToUtf8Bytes(this);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (data.Length > Limit - (issued is null ? 52 : 36 + EnvelopeSize))
                throw new InvalidDataException("配置包超过 128 MB，请分批导出。");
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (password == null && issued is null)
                {
                    stream.Write(Plain);
                    stream.Write(data);
                }
                else
                {
                    if (password is { Length: < 8 }) throw new InvalidDataException("文件密码至少 8 位。");
                    var prefix = issued is null ? Protected : AccountProtected;
                    var salt = issued is null ? RandomNumberGenerator.GetBytes(16) : issued[32..];
                    var nonce = RandomNumberGenerator.GetBytes(12);
                    var tag = new byte[16];
                    var cipher = new byte[data.Length];
                    using var aes = issued is null ? CreateCipher(password!, salt) : AccountCipher(issued.AsSpan(0, 32), salt);
                    aes.Encrypt(nonce, data, cipher, tag, prefix);
                    stream.Write(prefix);
                    stream.Write(salt);
                    stream.Write(nonce);
                    stream.Write(tag);
                    stream.Write(cipher);
                }
            }
            File.Move(temporary, path, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            File.Delete(temporary);
        }
    }

    public static WorkspacePackage Load(string path, string platform, string? password)
    {
        return Decode(ReadPackage(path), platform, password, null);
    }

    public static async Task<WorkspacePackage> LoadForAccountAsync(string path, string platform,
        TikTokManagementConfigSyncService service, CancellationToken ct)
    {
        var bytes = ReadPackage(path);
        if (!bytes.AsSpan().StartsWith(AccountProtected))
            return Decode(bytes, platform, null, null);
        if (bytes.Length <= 36 + EnvelopeSize) throw new InvalidDataException("账号配置包不完整。");
        var key = await service.WorkspaceKeyAsync(bytes[8..(8 + EnvelopeSize)], ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            ClientWorkspace.CheckCurrent();
            return Decode(bytes, platform, null, key);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static byte[] ReadPackage(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length is < 9 or > Limit) throw new InvalidDataException("账号配置包大小异常。");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    private static WorkspacePackage Decode(byte[] bytes, string platform, string? password, byte[]? key)
    {
        byte[] data;
        if (key is not null && bytes.AsSpan().StartsWith(AccountProtected))
        {
            const int offset = 8 + EnvelopeSize;
            data = new byte[bytes.Length - offset - 28];
            using var aes = AccountCipher(key, bytes.AsSpan(8, EnvelopeSize));
            try { aes.Decrypt(bytes.AsSpan(offset, 12), bytes.AsSpan(offset + 28), bytes.AsSpan(offset + 12, 16), data, AccountProtected); }
            catch (CryptographicException) { throw new InvalidDataException("请使用导出时的软件账号，或检查配置包是否损坏。"); }
        }
        else if (bytes.AsSpan().StartsWith(Protected) && bytes.Length > 52)
        {
            if (password == null) throw new InvalidDataException("请输入文件密码。");
            data = new byte[bytes.Length - 52];
            using var aes = CreateCipher(password, bytes.AsSpan(8,16));
            try { aes.Decrypt(bytes.AsSpan(24,12), bytes.AsSpan(52), bytes.AsSpan(36,16), data, Protected); }
            catch (CryptographicException) { throw new InvalidDataException("文件密码不正确或配置包损坏。"); }
        }
        else if (bytes.AsSpan().StartsWith(Plain) && password == null) data = bytes[8..];
        else throw new InvalidDataException("无法识别账号配置包。");
        try
        {
            var result = JsonSerializer.Deserialize<WorkspacePackage>(data) ?? throw new InvalidDataException("配置包为空。");
            result.Validate(platform);
            return result with { ContainsSecrets = key is not null || password != null };
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private static AesGcm AccountCipher(ReadOnlySpan<byte> key, ReadOnlySpan<byte> envelope)
    {
        Span<byte> derived = stackalloc byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key, derived, envelope, AccountProtected);
        try { return new AesGcm(derived, 16); }
        finally { CryptographicOperations.ZeroMemory(derived); }
    }

    private static AesGcm CreateCipher(string password, ReadOnlySpan<byte> salt)
    {
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, 600000, HashAlgorithmName.SHA256, 32);
        try { return new AesGcm(key, 16); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private void Validate(string expected)
    {
        if (Platform != expected || Accounts is not { Length: > 0 and <= 1000 } ||
            Accounts.Any(x => x == null || x.Data == null || string.IsNullOrWhiteSpace(x.Name) || string.IsNullOrWhiteSpace(x.Id)) ||
            Accounts.Select(x => x.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Accounts.Length)
            throw new InvalidDataException("配置包平台不符、为空或存在重复账号。");
    }
}

public interface IWorkspaceAccountTransfer
{
    WorkspaceAccountChoice[] ListLocal();
    WorkspacePackage ExportSelected(IReadOnlySet<string> ids, bool secrets);
    WorkspaceAccountChoice[] Preview(WorkspacePackage package);
    Task<string> ImportAsync(WorkspacePackage package, IReadOnlySet<string> ids, string root, bool overwrite,
        bool secrets, CancellationToken ct);
}
