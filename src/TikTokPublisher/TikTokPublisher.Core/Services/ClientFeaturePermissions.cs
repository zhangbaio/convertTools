using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using PublisherShared.Licensing;

namespace TikTokPublisher.Core.Services;

public static class ClientFeaturePermissions
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(8),
    };
    private static readonly SemaphoreSlim RefreshGate = new(1, 1);
    private static readonly Snapshot Unknown = new("", new HashSet<string>(), Confirmed: false);
    private static Snapshot _current = Unknown;
    private sealed record Snapshot(string Scope, HashSet<string> Disabled, bool Confirmed);
    private sealed record FeatureResponse([property: JsonPropertyName("disabled_modules"), JsonRequired] string[]? DisabledModules);

    public static bool Allows(string module) => !Volatile.Read(ref _current).Disabled.Contains(module);

    public static bool AllowsFromManagement(string module) =>
        AllowsFromManagement(module, XingeRuntimeConnection.ReadPermissionSession);

    internal static bool AllowsFromManagement(string module, Func<XingeSoftwareSession?> readSession)
    {
        var current = Volatile.Read(ref _current);
        return current.Confirmed && !current.Disabled.Contains(module) &&
               readSession() is { } session && current.Scope == PermissionScope(session);
    }

    public static Task RefreshAsync(CancellationToken ct) =>
        RefreshAsync(XingeRuntimeConnection.ReadPermissionSession, Http, AppPaths.DataRoot, ct, ReverifyAuthorizationAsync);

    internal static async Task RefreshAsync(
        Func<XingeSoftwareSession?> readSession, HttpClient http, string dataRoot, CancellationToken ct, Func<CancellationToken, Task>? reverify = null)
    {
        if (!await RefreshGate.WaitAsync(0, ct).ConfigureAwait(false))
            return;
        try
        {
            var session = readSession();
            if (session is null)
            {
                Volatile.Write(ref _current, Unknown);
                return;
            }

            var scope = PermissionScope(session);
            var directory = Path.Combine(dataRoot, "feature-permissions");
            var path = Path.Combine(directory, scope + ".json");
            if (Volatile.Read(ref _current).Scope != scope)
            {
                var cached = ReadCachedPermissions(path);
                Volatile.Write(ref _current, new Snapshot(scope,
                    new HashSet<string>(cached ?? [], StringComparer.Ordinal), Confirmed: cached is not null));
            }

            string[]? disabled = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, session.BaseUrl.TrimEnd('/') + "/client-api/account/features");
                request.Headers.TryAddWithoutValidation("X-Xinge-Account", session.Account);
                request.Headers.TryAddWithoutValidation("X-Xinge-Machine-ID", session.MachineId);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
                using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
                var latest = readSession();
                if (latest is null || PermissionScope(latest) != scope)
                    return;

                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0 && reverify is not null)
                {
                    if (latest.SessionKey == session.SessionKey)
                        await reverify(ct).ConfigureAwait(false);
                    var verified = readSession();
                    if (verified is null || PermissionScope(verified) != scope)
                        return;
                    session = verified;
                    continue;
                }

                if (!response.IsSuccessStatusCode || latest.SessionKey != session.SessionKey)
                    return;
                var raw = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var value = JsonSerializer.Deserialize<FeatureResponse>(raw);
                if (value is null || readSession()?.SessionKey != session.SessionKey)
                    return;
                disabled = value.DisabledModules ?? [];
                break;
            }

            if (disabled is null)
                return;
            Volatile.Write(ref _current, new Snapshot(scope, new HashSet<string>(disabled, StringComparer.Ordinal), Confirmed: true));
            Directory.CreateDirectory(directory);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(disabled));
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or JsonException or OperationCanceledException or LicenseServiceException)
        {
            // Reuse the last permissions for this account on temporary connection or storage errors.
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    private static async Task ReverifyAuthorizationAsync(CancellationToken ct)
    {
        await LicenseQueueAccess.VerifyOnlineAsync(force: true, ct).ConfigureAwait(false);
    }

    private static string PermissionScope(XingeSoftwareSession session) =>
        XingeRuntimeConnection.HashIdentity(session.BaseUrl, session.Account.ToLowerInvariant());

    private static string[]? ReadCachedPermissions(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<string[]>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
