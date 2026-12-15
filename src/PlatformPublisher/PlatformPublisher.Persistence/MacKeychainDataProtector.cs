using System.Runtime.Versioning;
using PublisherShared.Security;

namespace PlatformPublisher.Persistence;

[SupportedOSPlatform("macos")]
public sealed class MacKeychainDataProtector : IDataProtector
{
    private readonly MacKeychainCipher _cipher;
    public string EncryptionKind => "mac-keychain-aes-gcm-v1";

    public MacKeychainDataProtector() : this(null) { }
    internal MacKeychainDataProtector(Func<bool, byte[]>? readKey) =>
        _cipher = new("ConvertTools.PlatformPublisher", readKey);

    public byte[] Protect(byte[] value) => _cipher.Protect(value);
    public byte[] Unprotect(byte[] value) => _cipher.Unprotect(value);
}
