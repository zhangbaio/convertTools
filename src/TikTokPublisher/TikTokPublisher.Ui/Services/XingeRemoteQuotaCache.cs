using System.Globalization;
using System.Text.Json.Serialization;
using TikTokPublisher.Core.Remote;

namespace TikTokPublisher.Ui.Services;

internal sealed class XingeRemoteQuotaCache
{
    private readonly object _gate = new();
    private string? _identity;
    private CancellationToken _worker;
    private Dictionary<string, Quota> _limits = new(StringComparer.OrdinalIgnoreCase);

    internal sealed record Account(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("until")] string? Until,
        [property: JsonPropertyName("uploaded")] int? Uploaded,
        [property: JsonPropertyName("limit")] int? Limit);

    private readonly record struct Quota(DateTimeOffset Until, int? Uploaded, int? Limit);

    public void Reset(string? identity, CancellationToken worker = default)
    {
        lock (_gate)
        {
            _identity = identity;
            _worker = worker;
            _limits.Clear();
        }
    }

    public bool Replace(string identity, CancellationToken worker, IReadOnlyList<Account>? accounts)
    {
        if (accounts is null)
            return false;
        var next = new Dictionary<string, Quota>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in accounts)
        {
            var id = account.Id?.Trim() ?? "";
            if (id.Length > 0 && DateTimeOffset.TryParse(account.Until, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var until))
                next[id] = new Quota(until, account.Uploaded, account.Limit);
        }

        lock (_gate)
        {
            if (worker != _worker || !Matches(identity) ||
                (_limits.Count == next.Count && next.All(pair => _limits.TryGetValue(pair.Key, out var previous) && previous == pair.Value)))
                return false;
            _limits = next;
            return true;
        }
    }

    public bool IsFull(string accountId, string? identity, DateTimeOffset now) => TryGet(accountId, identity, now, out _);

    public string GetText(string accountId, string? identity, DateTimeOffset now)
    {
        if (!TryGet(accountId, identity, now, out var quota))
            return "";
        return quota.Uploaded is { } uploaded && quota.Limit is > 0
            ? $"XINGE 派单额度已满 {uploaded}/{quota.Limit}"
            : "XINGE 派单额度已满";
    }

    public HashSet<string> GetFullAccountIds(string? identity, DateTimeOffset now)
    {
        lock (_gate)
            return new HashSet<string>(Matches(identity)
                ? _limits.Where(pair => XingeQuotaFull.IsHeld(pair.Value.Until, now)).Select(pair => pair.Key)
                : [], StringComparer.OrdinalIgnoreCase);
    }

    private bool TryGet(string accountId, string? identity, DateTimeOffset now, out Quota quota)
    {
        lock (_gate)
        {
            quota = default;
            return Matches(identity) && _limits.TryGetValue(accountId, out quota) && XingeQuotaFull.IsHeld(quota.Until, now);
        }
    }

    private bool Matches(string? identity) =>
        identity is not null && identity == _identity && !_worker.IsCancellationRequested;
}
