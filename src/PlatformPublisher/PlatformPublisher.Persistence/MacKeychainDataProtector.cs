using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace PlatformPublisher.Persistence;

[SupportedOSPlatform("macos")]
public sealed class MacKeychainDataProtector : IDataProtector
{
    private static ReadOnlySpan<byte> Header => "KS-GCM1"u8;
    private const int NonceLength = 12, TagLength = 16, KeyLength = 32;
    private const int NotFound = -25300, Duplicate = -25299;
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private static readonly byte[] Service = Encoding.UTF8.GetBytes("ConvertTools.PlatformPublisher");
    private static readonly byte[] Account = Encoding.UTF8.GetBytes("local-encryption-key-v1");
    private readonly Func<bool, byte[]> _readKey;
    public string EncryptionKind => "mac-keychain-aes-gcm-v1";

    public MacKeychainDataProtector() : this(GetKey) { }
    internal MacKeychainDataProtector(Func<bool, byte[]> readKey) => _readKey = readKey;

    public byte[] Protect(byte[] value)
    {
        var key = _readKey(true);
        try
        {
            var result = new byte[Header.Length + NonceLength + TagLength + value.Length];
            Header.CopyTo(result);
            var nonce = result.AsSpan(Header.Length, NonceLength);
            RandomNumberGenerator.Fill(nonce);
            using var cipher = new AesGcm(key, TagLength);
            cipher.Encrypt(nonce, value, result.AsSpan(Header.Length + NonceLength + TagLength),
                result.AsSpan(Header.Length + NonceLength, TagLength), Header);
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public byte[] Unprotect(byte[] value)
    {
        var offset = Header.Length + NonceLength + TagLength;
        if (value.Length < offset || !value.AsSpan().StartsWith(Header))
            throw new CryptographicException("此凭据不是当前 Mac 支持的密文，请重新授权。");
        var key = _readKey(false);
        try
        {
            using var cipher = new AesGcm(key, TagLength);
            var result = new byte[value.Length - offset];
            cipher.Decrypt(value.AsSpan(Header.Length, NonceLength), value.AsSpan(offset),
                value.AsSpan(Header.Length + NonceLength, TagLength), result, Header);
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static byte[] GetKey(bool create)
    {
        var status = SecKeychainFindGenericPassword(0, Service.Length, Service, Account.Length, Account,
            out var size, out var data, 0);
        if (status == 0)
        {
            try
            {
                if (size != KeyLength) throw new CryptographicException("钥匙串中的密钥长度无效。");
                var key = new byte[size];
                Marshal.Copy(data, key, 0, size);
                return key;
            }
            finally { SecKeychainItemFreeContent(0, data); }
        }
        if (status == NotFound && create)
        {
            var key = RandomNumberGenerator.GetBytes(KeyLength);
            status = SecKeychainAddGenericPassword(0, Service.Length, Service, Account.Length, Account,
                key.Length, key, 0);
            if (status == 0) return key;
            CryptographicOperations.ZeroMemory(key);
            // Another instance may have created the key after our lookup.
            if (status == Duplicate) return GetKey(create: false);
        }
        throw new CryptographicException($"无法访问 Mac 钥匙串（OSStatus {status}）。请检查登录钥匙串及访问权限。");
    }

    [DllImport(Security)] private static extern int SecKeychainFindGenericPassword(nint keychain, int serviceLength,
        byte[] service, int accountLength, byte[] account, out int size, out nint data, nint item);
    [DllImport(Security)] private static extern int SecKeychainAddGenericPassword(nint keychain, int serviceLength,
        byte[] service, int accountLength, byte[] account, int size, byte[] data, nint item);
    [DllImport(Security)] private static extern int SecKeychainItemFreeContent(nint attributes, nint data);
}
