using System.Security.Cryptography;
using System.Text;
using PublisherShared.Licensing;

namespace TikTokPublisher.Core.Services;

public sealed class XingeSoftwareSession(string baseUrl, string account, string machineId, string token)
{
    public string BaseUrl { get; } = baseUrl;
    public string Account { get; } = account;
    public string MachineId { get; } = machineId;
    public string Token { get; } = token;

    public string SessionKey { get; } = XingeRuntimeConnection.HashIdentity(baseUrl, account.ToLowerInvariant(), machineId.ToLowerInvariant(), token);
    public string DispatchIdentity { get; } = XingeRuntimeConnection.HashIdentity(baseUrl, account.ToLowerInvariant(), machineId.ToLowerInvariant());
}

public sealed class XingeConnectionCredentials(string baseUrl, string clientId, string clientToken, string scope)
{
    public string BaseUrl { get; } = baseUrl;
    public string ClientId { get; } = clientId;
    public string ClientToken { get; } = clientToken;
    public string Scope { get; } = scope;
}

/// <summary>Resolves the active connection for commands, material downloads and both reporters.</summary>
public static class XingeRuntimeConnection
{
    private static readonly object Sync = new();
    private static (string Identity, XingeConnectionCredentials Credentials)? _automatic;

    public static XingeSoftwareSession? ReadSoftwareSession() => FromLicense(LicenseStore.Load());

    internal static XingeSoftwareSession? ReadPermissionSession() => FromLicense(LicenseStore.Load(), allowExpired: true);

    public static XingeSoftwareSession? ReadDispatchSession() => FromDispatchLicense(LicenseStore.Load());

    public static XingeSoftwareSession? FromDispatchLicense(LicenseState state) =>
        string.Equals(state.ServerKind, "xinge", StringComparison.OrdinalIgnoreCase) && state.XingeRemoteDispatch
            ? FromLicense(state) : null;

    public static string ComputerName
    {
        get
        {
            var custom = ReadComputerAlias();
            if (!string.IsNullOrEmpty(custom)) return custom;
            var platform = OperatingSystem.IsMacOS() ? "Mac" : OperatingSystem.IsWindows() ? "Windows" : "电脑";
            return $"{platform} · {Environment.MachineName}";
        }
    }

    private static string ComputerAliasPath => Path.Combine(AppPaths.DataRoot, "computer-name.txt");

    public static string ReadComputerAlias()
    {
        try { return File.Exists(ComputerAliasPath) ? File.ReadAllText(ComputerAliasPath).Trim() : ""; }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    public static void SaveComputerAlias(string value)
    {
        var name = value.Trim();
        if (name.Length > 40 || name.Any(char.IsControl)) throw new InvalidOperationException("电脑名称最多 40 个字符，且不能包含控制字符。");
        var path = ComputerAliasPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, name);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public static string ResolveMachineId(XingeSoftwareSession? session)
    {
        var machineId = session?.MachineId ?? MachineFingerprintHelper.GetMachineFingerprint();
        return string.IsNullOrWhiteSpace(machineId) ? Environment.MachineName : machineId.Trim();
    }

    internal static XingeSoftwareSession? FromLicense(LicenseState state, bool allowExpired = false)
    {
        if (!state.IsActivated() || (!allowExpired && state.IsExpired()) || !LicenseServerTrust.MatchesSession(state.ServerUrl, state))
            return null;

        // The validated token and machine ID identify the account on XINGE even after a rename.
        return new XingeSoftwareSession(state.ServerUrl.Trim().TrimEnd('/'), FirstNonEmpty(state.AccountUsername, state.Email, state.LicenseKey),
            state.MachineId.Trim(), state.Token.Trim());
    }

    public static XingeConnectionCredentials? Resolve() => ForSession(ReadDispatchSession());

    public static XingeConnectionCredentials? ForSession(XingeSoftwareSession? session)
    {
        lock (Sync)
        {
            if (_automatic is not { } cached || cached.Identity != session?.DispatchIdentity)
            {
                _automatic = null;
                return null;
            }
            return cached.Credentials;
        }
    }

    public static XingeConnectionCredentials? Accept(XingeSoftwareSession session, XingeRemoteClientCredentials credentials)
    {
        lock (Sync)
        {
            if (ReadDispatchSession()?.DispatchIdentity != session.DispatchIdentity)
                return null;

            var active = new XingeConnectionCredentials(session.BaseUrl, credentials.ClientId, credentials.ClientToken, ScopeForClient(session.BaseUrl, credentials.ClientId));
            _automatic = (session.DispatchIdentity, active);
            return active;
        }
    }

    public static void ClearAutomatic()
    {
        lock (Sync)
            _automatic = null;
    }

    public static string ScopeForClient(string baseUrl, string clientId) => HashIdentity(baseUrl, clientId);

    public static string NormalizeBaseUrl(string? value)
    {
        var text = (value ?? "").Trim().TrimEnd('/');
        if (text.Length == 0)
            return "";
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "http://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Scheme is "https" or "http" &&
               string.IsNullOrEmpty(url.UserInfo) && string.IsNullOrEmpty(url.Query) && string.IsNullOrEmpty(url.Fragment)
            ? url.AbsoluteUri.TrimEnd('/')
            : "";
    }

    internal static string HashIdentity(params string[] values) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", values))));

    internal static string FirstNonEmpty(params string?[] values) =>
        values.Select(value => value?.Trim() ?? "").FirstOrDefault(value => value.Length > 0) ?? "";
}
