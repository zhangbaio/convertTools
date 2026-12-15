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

    public static bool IsEncrypted(string path)
    {
        using var file = File.OpenRead(path);
        var prefix = new byte[8];
        file.ReadExactly(prefix);
        if (prefix.SequenceEqual(Protected)) return true;
        if (!prefix.SequenceEqual(Plain)) throw new InvalidDataException("无法识别账号配置包。");
        return false;
    }

    public void Save(string path, string? password)
    {
        ClientWorkspace.CheckCurrent();
        Validate(Platform);
        if (ContainsSecrets && string.IsNullOrEmpty(password))
            throw new InvalidOperationException("含登录信息或密钥的配置包必须加密保存。");
        var data = JsonSerializer.SerializeToUtf8Bytes(this);
        if (data.Length > Limit - 52) throw new InvalidDataException("配置包超过 128 MB，请分批导出。");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (password == null)
                {
                    stream.Write(Plain);
                    stream.Write(data);
                }
                else
                {
                    if (password.Length < 8) throw new InvalidDataException("文件密码至少 8 位。");
                    var salt = RandomNumberGenerator.GetBytes(16);
                    var nonce = RandomNumberGenerator.GetBytes(12);
                    var tag = new byte[16];
                    var cipher = new byte[data.Length];
                    using var aes = CreateCipher(password, salt);
                    aes.Encrypt(nonce, data, cipher, tag, Protected);
                    stream.Write(Protected);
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
        using var file = File.OpenRead(path);
        if (file.Length is < 9 or > Limit) throw new InvalidDataException("账号配置包大小异常。");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        byte[] data;
        if (bytes.AsSpan().StartsWith(Protected) && bytes.Length > 52)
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
            return result with { ContainsSecrets = password != null };
        }
        finally { CryptographicOperations.ZeroMemory(data); }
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
