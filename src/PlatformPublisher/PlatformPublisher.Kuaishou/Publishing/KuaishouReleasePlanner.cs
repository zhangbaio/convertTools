namespace PlatformPublisher.Kuaishou.Publishing;

internal sealed record ReleaseCapacity(string Id, int Quota, int Uploaded, int Pending);
internal sealed record ReleaseAllocation(string AccountId, KuaishouRelease Release);

internal static class KuaishouReleasePlanner
{
    public static List<ReleaseAllocation> Plan(KuaishouReleaseOptions options,
        IEnumerable<ReleaseCapacity> accounts, IEnumerable<KuaishouRelease> candidates, int freeSlots)
    {
        var available = accounts.Select(account => (account.Id,
                Count: Math.Min(options.BatchSize, account.Quota - account.Uploaded - account.Pending)))
            .Where(account => account.Count > 0).ToArray();
        var order = new List<string>();
        var latest = KuaishouReleaseState.Latest(candidates)
            .DistinctBy(item => item.Key)
            .DistinctBy(item => item.Drama.Title.Trim(), StringComparer.OrdinalIgnoreCase).ToList();
        var limit = Math.Min(latest.Count, freeSlots);
        if (limit <= 0 || available.Length == 0) return [];
        for (var pass = 0; pass < options.BatchSize && order.Count < limit; pass++)
        {
            foreach (var account in available)
            {
                if (account.Count <= pass) continue;
                var take = options.RoundRobin ? 1 : account.Count;
                order.AddRange(Enumerable.Repeat(account.Id, Math.Min(limit - order.Count, take)));
                if (order.Count == limit) break;
            }
            if (!options.RoundRobin) break;
        }

        var spill = options.RoundRobin ? -1 : order.FindIndex(id => id != order[0]);
        var reserved = spill >= 0 ? latest[0] : null;
        if (reserved != null) latest.RemoveAt(0);
        IEnumerable<KuaishouRelease> sorted = options.Strategy switch
        {
            "play_count" => latest.OrderByDescending(item => item.Drama.PlayCount),
            "rating" => latest.OrderByDescending(item => item.Drama.Rating),
            "list_order" => latest.OrderBy(item => item.FeedOrder),
            _ => latest
        };
        var queue = new Queue<KuaishouRelease>(sorted);
        return order.Select((id, index) => new ReleaseAllocation(id, index == spill ? reserved! : queue.Dequeue())).ToList();
    }
}
