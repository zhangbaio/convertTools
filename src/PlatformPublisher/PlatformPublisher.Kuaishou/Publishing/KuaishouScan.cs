using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Persistence;

namespace PlatformPublisher.Kuaishou.Publishing;

internal sealed record ScanReceipt(string AccountId, string Path, DateTime Stamp);

internal sealed class KuaishouScan(KuaishouOperatorIdentity identity, PublishPlatform platform,
    string state, Func<bool> valid) : IDisposable
{
    private readonly ProtectedSnapshot _snapshot = new(state);
    public void Dispose() => _snapshot.Dispose();
    public KuaishouOperatorIdentity Identity => identity;
    public PublishPlatform Platform => platform;

    public async Task<ScanReceipt> SaveAsync(PublishJob job, string path, DateTime stamp,
        string originalUid, string originalName, bool replace, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var state = _snapshot.Read();
        if (job.Platform != platform || !valid() || !HasPlatformCookies(state))
            throw new InvalidOperationException("扫码会话已变化或类型不符，请重新扫码。");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var saved = await KuaishouApiSession.SaveBrowserStateAsync(path, state, stamp, ct, token =>
        {
            if (!valid() || KuaishouPersonalConfig.ReadAuthStatePath(job) != path)
                throw new InvalidOperationException("登录期间档案或会话已改变，请重新扫码。");
            return KuaishouPersonalConfig.BindIdentityAsync(job, identity, token, originalName,
                identity.Nickname, refreshNickname: true, replaceUid: replace ? originalUid : null, expectedUid: originalUid);
        }, protectPrevious: true);
        return new(job.AccountId, path, saved ?? throw new InvalidOperationException("其他窗口已更新登录态，已保留新文件。"));
    }

    internal sealed class ProtectedSnapshot : IDisposable
    {
        private readonly AesGcm _cipher = new(RandomNumberGenerator.GetBytes(32), 16);
        private readonly byte[] _nonce = RandomNumberGenerator.GetBytes(12);
        private readonly byte[] _tag = new byte[16];
        private readonly byte[] _data;

        internal ProtectedSnapshot(string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            _data = new byte[bytes.Length];
            try { _cipher.Encrypt(_nonce, bytes, _data, _tag); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        internal string Read()
        {
            var bytes = new byte[_data.Length];
            try
            {
                _cipher.Decrypt(_nonce, _data, _tag, bytes);
                return Encoding.UTF8.GetString(bytes);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        public void Dispose() => _cipher.Dispose();
    }

    internal static bool HasPlatformCookies(string state)
    {
        try { return KuaishouLoginDiagnostics.Inspect(state, DateTimeOffset.UtcNow.ToUnixTimeSeconds()).CanProbe; }
        catch (JsonException) { return false; }
    }

    internal static async Task CommitAsync(string path, string pending, string state,
        Func<CancellationToken, Task>? bind, CancellationToken ct)
    {
        if (!HasPlatformCookies(state)) throw new InvalidOperationException("快手登录凭据为空或已过期。");
        var previous = File.Exists(path) ? await File.ReadAllBytesAsync(path, ct) : null;
        if (previous is not null && HasPlatformCookies(Encoding.UTF8.GetString(previous)))
        {
            IDataProtector protector = OperatingSystem.IsMacOS() ? new MacKeychainDataProtector() : new WindowsDataProtector();
            var backup = pending + ".enc";
            try
            {
                await File.WriteAllBytesAsync(backup, protector.Protect(previous), ct);
                File.Move(backup, path + ".previous.enc", true);
            }
            finally { File.Delete(backup); }
        }
        ct.ThrowIfCancellationRequested();
        File.Move(pending, path, true);
        try
        {
            if (await File.ReadAllTextAsync(path, ct) != state)
                throw new IOException("登录态回读失败。");
            if (bind != null) await bind(ct);
        }
        catch
        {
            if (previous is null) File.Delete(path);
            else
            {
                await File.WriteAllBytesAsync(pending, previous, CancellationToken.None);
                File.Move(pending, path, true);
            }
            throw;
        }
        finally { if (previous != null) CryptographicOperations.ZeroMemory(previous); }
    }
}
