using System.Text.Json;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Publishing;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Ui.Services.TikTok;

public static partial class TikTokApiUploadService
{
    internal const string LedgerProfilePath = "/api/content-partner/account/profile";

    internal static async Task<bool> VerifyLedgerBrowserAccountAsync(TikTokAccountProfile account,
        TikTokLedgerOpenAccount expected, IReadOnlyList<EmbeddedBrowserCookie> cookies, CancellationToken cancellationToken)
    {
        if (cookies.Count == 0)
            return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var header = string.Join("; ", cookies.Select(cookie => $"{cookie.Name}={cookie.Value}"));
            using var session = PartnerSession.OpenForLedgerVerification(header, TikTokPublishOptions.FromAccount(account));
            var reply = await session.SendAsync("POST", LedgerProfilePath, null, timeout.Token);
            return reply.Status == 200 && MatchesLedgerProfile(reply.Text, expected);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or
                                   InvalidOperationException or ArgumentException or UriFormatException)
        {
            return false;
        }
    }

    internal static bool MatchesLedgerProfile(string json, TikTokLedgerOpenAccount expected)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || ReadId(root, "code") != "0" ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("profile", out var profile) || profile.ValueKind != JsonValueKind.Object)
            return false;

        var email = ReadId(profile, "email");
        if (!string.IsNullOrWhiteSpace(email))
            return string.Equals(email.Trim(), expected.Email.Trim(), StringComparison.OrdinalIgnoreCase);

        var id = new[] { "userId", "userIdStr", "user_id_str", "user_id", "uid", "accountId" }
            .Select(key => ReadId(profile, key)).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        return !string.IsNullOrWhiteSpace(expected.PlatformAccountId) &&
               string.Equals(id, expected.PlatformAccountId, StringComparison.Ordinal);
    }
}
