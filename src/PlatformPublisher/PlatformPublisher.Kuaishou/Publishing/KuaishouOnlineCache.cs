using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Persistence;

namespace PlatformPublisher.Kuaishou.Publishing;

internal readonly record struct KuaishouOnlineScope(string AccountId, PublishPlatform Platform, string UserId)
{
    internal string Key => $"native-v1/{Platform}/{UserId}";
}

internal sealed record KuaishouOnlineSnapshot(DateTimeOffset Synced, KuaishouOnlineSeries[] Rows)
{
    internal bool Fresh(DateTimeOffset now) => now >= Synced && now - Synced < TimeSpan.FromMinutes(10);
}

// Only completed listings are persisted. Thumbnails share the same account deletion boundary.
internal sealed class KuaishouOnlineCache(PlatformDatabase database)
{
    private const string Listing = "list";
    private static readonly JsonSerializerOptions Options = new() { IgnoreReadOnlyProperties = true };

    internal static string CoverKey(string url) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)));

    internal async Task<KuaishouOnlineSnapshot?> LoadAsync(KuaishouOnlineScope scope, CancellationToken ct)
    {
        var data = await ReadAsync(scope, Listing, ct);
        if (data == null) return null;
        return await Task.Run(() =>
        {
            var snapshot = JsonSerializer.Deserialize<KuaishouOnlineSnapshot>(data, Options);
            if (snapshot?.Rows == null || snapshot.Rows.Any(x => x is null || string.IsNullOrEmpty(x.Id)
                || x.Title == null || x.Cover == null || x.Reason == null || x.Created == null ||
                x.Audit == null || x.Sale == null || x.Category == null)) return null;
            // Older snapshots displayed native status 3 as waiting for manual listing.
            for (var i = 0; i < snapshot.Rows.Length; i++)
                if (snapshot.Rows[i] is { ShelfStatus: 0, Sale: "待上架" } old)
                    snapshot.Rows[i] = old with { ShelfStatus = KuaishouNativeShelfApiClient.GoingOnline,
                        Sale = "上架中", CanShelf = false, ShelfBlock = "上架中" };
            return snapshot;
        }, ct);
    }

    internal Task SaveAsync(KuaishouOnlineScope scope, KuaishouOnlineSnapshot snapshot, CancellationToken ct) =>
        WriteAsync(scope, Listing, () => JsonSerializer.SerializeToUtf8Bytes(snapshot, Options), ct);

    internal Task<byte[]?> ReadAsync(KuaishouOnlineScope scope, string item, CancellationToken ct) =>
        Task.Run(() =>
        {
            using var connection = database.Open(readOnly: true);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT payload FROM kuaishou_online_cache WHERE account_id=$id AND scope=$scope AND item=$item
                """;
            command.Parameters.AddWithValue("$id", scope.AccountId);
            command.Parameters.AddWithValue("$scope", scope.Key);
            command.Parameters.AddWithValue("$item", item);
            return command.ExecuteScalar() as byte[];
        }, ct);

    internal Task SaveCoverAsync(KuaishouOnlineScope scope, string item, byte[] bytes, CancellationToken ct) =>
        WriteAsync(scope, item, () => bytes, ct);

    internal Task RemoveAsync(string accountId) => WriteAsync(new(accountId, default, ""), "", null, default);

    private async Task WriteAsync(KuaishouOnlineScope scope, string item, Func<byte[]>? payload, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.AccountId);
        await database.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                var bytes = payload?.Invoke();
                using var connection = database.Open();
                using var transaction = connection.BeginTransaction();
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.Parameters.AddWithValue("$id", scope.AccountId);
                if (bytes == null)
                    command.CommandText = "DELETE FROM kuaishou_online_cache WHERE account_id=$id";
                else
                {
                    command.Parameters.AddWithValue("$scope", scope.Key);
                    command.Parameters.AddWithValue("$item", item);
                    command.Parameters.AddWithValue("$payload", bytes);
                    command.Parameters.AddWithValue("$at", DateTime.UtcNow.Ticks);
                    command.CommandText = """
                        INSERT OR REPLACE INTO kuaishou_online_cache(account_id,scope,item,payload,saved_at)
                        VALUES($id,$scope,$item,$payload,$at);
                        """;
                    if (item != Listing)
                        command.CommandText += """
                            DELETE FROM kuaishou_online_cache WHERE rowid IN (
                                SELECT rowid FROM kuaishou_online_cache
                                WHERE account_id=$id AND scope=$scope AND item!='list'
                                ORDER BY saved_at DESC LIMIT -1 OFFSET 300);
                            """;
                }
                ct.ThrowIfCancellationRequested();
                command.ExecuteNonQuery();
                transaction.Commit();
            }, ct).ConfigureAwait(false);
        }
        finally { database.WriteGate.Release(); }
    }
}
