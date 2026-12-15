using System.Text.Json;
using PlatformPublisher.Persistence;

namespace PlatformPublisher.Kuaishou.Publishing;

internal sealed record ShelfObservation(string Id, string Title, string Version, bool Online, bool Resubmitted);
internal sealed record SavedShelfSkip(string Id, string Reason, string Version, string LastSeen);
internal sealed class ShelfBlockedException(string reason, SavedShelfSkip? saved = null) : InvalidOperationException(reason)
{
    internal SavedShelfSkip? Saved { get; } = saved;
}

internal sealed class KuaishouShelfSkipStore(PlatformDatabase database, KuaishouOnlineScope scope)
{
    internal static bool ExplicitRefusal(string message) =>
        message.Trim().TrimEnd('。', '！', '!') is "短剧状态不可上架" or "当前短剧状态不可上架"
            or "短剧状态不允许上架" or "该短剧禁止上架" or "禁止上架" or "平台禁止上架" or "平台不允许上架";

    internal async Task<SavedShelfSkip> RememberAsync(ShelfObservation row, JsonElement response, string reason)
    {
        var code = "";
        foreach (var field in new[] { "errorCode", "error_code", "code", "result" })
            if (response.TryGetProperty(field, out var value) && value.ValueKind is JsonValueKind.Number or JsonValueKind.String)
            {
                code = value.ToString();
                break;
            }
        // The server has already refused the write. Preserve that result even if the user stops the batch.
        var stamp = DateTimeOffset.UtcNow.ToString("O");
        await WriteAsync("""
            INSERT INTO kuaishou_shelf_skips(account_id,scope,series_id,title,version,error_code,reason,first_seen,last_seen)
            VALUES($account,$scope,$id,$title,$version,$code,$reason,$now,$now)
            ON CONFLICT(account_id,scope,series_id) DO UPDATE SET
              title=excluded.title,version=excluded.version,error_code=excluded.error_code,
              reason=excluded.reason,last_seen=excluded.last_seen
            """, row.Id, command =>
            {
                command.Parameters.AddWithValue("$title", row.Title);
                command.Parameters.AddWithValue("$version", row.Version);
                command.Parameters.AddWithValue("$code", code);
                command.Parameters.AddWithValue("$reason", reason);
                command.Parameters.AddWithValue("$now", stamp);
            }, default);
        return new(row.Id, reason, row.Version, stamp);
    }

    internal async Task<Dictionary<string, SavedShelfSkip>> MatchAsync(IEnumerable<ShelfObservation> observations,
        CancellationToken ct)
    {
        var rows = observations.ToDictionary(x => x.Id);
        if (rows.Count == 0) return [];
        var matches = await Task.Run(() =>
        {
            using var connection = database.Open(readOnly: true);
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT series_id,reason,version,last_seen FROM kuaishou_shelf_skips
                WHERE account_id=$account AND scope=$scope AND series_id IN (SELECT value FROM json_each($ids))
                """;
            command.Parameters.AddWithValue("$account", scope.AccountId);
            command.Parameters.AddWithValue("$scope", scope.Key);
            command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(rows.Keys));
            using var reader = command.ExecuteReader();
            var found = new Dictionary<string, SavedShelfSkip>();
            while (reader.Read())
            {
                var entry = new SavedShelfSkip(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3));
                found.Add(entry.Id, entry);
            }
            return found;
        }, ct);
        foreach (var entry in matches.Values.ToArray())
        {
            var row = rows[entry.Id];
            var changed = row.Version.Length > 0 && entry.Version.Length > 0 && row.Version != entry.Version;
            if (!row.Online && !row.Resubmitted && !changed) continue;
            if (long.TryParse(row.Version, out var current) && long.TryParse(entry.Version, out var saved) && current < saved)
                continue;
            await ReleaseAsync(entry, ct);
            matches.Remove(entry.Id);
        }
        return matches;
    }

    internal Task ReleaseAsync(SavedShelfSkip entry, CancellationToken ct) =>
        WriteAsync("""
            DELETE FROM kuaishou_shelf_skips
            WHERE account_id=$account AND scope=$scope AND series_id=$id AND last_seen=$seen
            """, entry.Id, command => command.Parameters.AddWithValue("$seen", entry.LastSeen), ct);

    private async Task WriteAsync(string sql, string id, Action<Microsoft.Data.Sqlite.SqliteCommand> bind, CancellationToken ct)
    {
        await database.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                using var connection = database.Open();
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                command.Parameters.AddWithValue("$account", scope.AccountId);
                command.Parameters.AddWithValue("$scope", scope.Key);
                command.Parameters.AddWithValue("$id", id);
                bind(command);
                command.ExecuteNonQuery();
            }, ct).ConfigureAwait(false);
        }
        finally { database.WriteGate.Release(); }
    }
}
