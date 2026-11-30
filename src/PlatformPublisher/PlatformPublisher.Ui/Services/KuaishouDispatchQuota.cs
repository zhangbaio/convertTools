using System.Globalization;
using System.Text.Json.Serialization;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.Services;

internal sealed class KuaishouDispatchQuota
{
    private readonly object _gate = new();
    private Dictionary<(string AccountId, string Edition), DateTimeOffset> _limits = [];

    internal sealed record Account(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("edition")] string? Edition,
        [property: JsonPropertyName("until")] string? Until);

    public bool Replace(IReadOnlyList<Account>? accounts)
    {
        // The registration endpoint may omit this field. An empty list explicitly clears it.
        if (accounts is null)
            return false;

        var next = new Dictionary<(string AccountId, string Edition), DateTimeOffset>();
        foreach (var account in accounts)
        {
            var id = Normalize(account.Id);
            if (id.Length == 0 ||
                !DateTimeOffset.TryParse(account.Until, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var until))
                continue;
            var key = (id, Normalize(account.Edition));
            if (!next.TryGetValue(key, out var previous) || until > previous)
                next[key] = until;
        }

        lock (_gate)
        {
            if (_limits.Count == next.Count && next.All(pair =>
                    _limits.TryGetValue(pair.Key, out var previous) && previous == pair.Value))
                return false;
            _limits = next;
            return true;
        }
    }

    public bool IsFull(string? accountId, DateTimeOffset now, PublishPlatform? platform = null)
    {
        var id = Normalize(accountId);
        if (id.Length == 0)
            return false;

        lock (_gate)
        {
            // Existing dispatch checks are account-wide. The sidebar can ask for a specific edition.
            if (platform is null)
                return _limits.Any(pair => pair.Key.AccountId == id && now < pair.Value);

            var edition = platform == PublishPlatform.KuaishouEnterpriseRevenue
                ? KuaishouAccountEdition.Enterprise : KuaishouAccountEdition.Personal;
            return (_limits.TryGetValue((id, Normalize(edition)), out var until) && now < until) ||
                   (_limits.TryGetValue((id, ""), out until) && now < until);
        }
    }

    private static string Normalize(string? value) => (value ?? "").Trim().ToUpperInvariant();
}
