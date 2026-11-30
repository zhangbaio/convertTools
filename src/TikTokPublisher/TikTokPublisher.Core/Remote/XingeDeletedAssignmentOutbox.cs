using System.Net.Http.Json;
using System.Text.Json;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Remote;

public sealed record XingeDeletedAssignment(
    long AssignmentId, string AccountProfileId, string ConnectionScope, string SeriesIdentity,
    string Workspace, string LocalKey, bool Ready = false);

/// <summary>Persists release requests separately from the folders the user deletes.</summary>
public sealed class XingeDeletedAssignmentOutbox(string directory, string assignmentsPath)
{
    public static XingeDeletedAssignmentOutbox TikTok { get; } = new(
        Path.Combine(AppPaths.DataRoot, "xinge-deleted-assignments"), "/client-api/tiktok/auto-publish/assignments");

    private readonly object _sync = new();
    private readonly SemaphoreSlim _flush = new(1, 1);

    public void Prepare(XingeDeletedAssignment entry)
    {
        if (entry.AssignmentId <= 0 || entry.ConnectionScope.Length == 0 ||
            entry.AccountProfileId.Length == 0 || entry.SeriesIdentity.Length == 0)
            throw new InvalidOperationException("派单缺少归属信息，无法安全删除并释放。");
        lock (_sync)
        {
            if (Read(PathFor(entry))?.Ready == true)
                throw new InvalidOperationException("这条派单已删除，正在等待 XINGE 释放。");
            Write(entry with { Ready = false });
        }
    }

    public void ConfirmDeleted(XingeDeletedAssignment entry)
    {
        lock (_sync)
        {
            if (Read(PathFor(entry))?.Ready == false)
                Write(entry with { Ready = true });
        }
    }

    public void Cancel(XingeDeletedAssignment entry)
    {
        lock (_sync)
        {
            var path = PathFor(entry);
            if (Read(path)?.Ready == false)
                File.Delete(path);
        }
    }

    public bool Contains(string scope, long id)
    {
        lock (_sync)
            return File.Exists(PathFor(scope, id));
    }

    public async Task FlushAsync(HttpClient http, XingeConnectionCredentials connection,
        Func<XingeDeletedAssignment, CancellationToken, Task<bool>> wasDeleted, Action<string>? log, CancellationToken ct)
    {
        if (!await _flush.WaitAsync(0, ct).ConfigureAwait(false))
            return;
        try
        {
            XingeDeletedAssignment[] entries;
            lock (_sync)
            {
                if (!Directory.Exists(directory))
                    return;
                entries = Directory.EnumerateFiles(directory, "*.json")
                    .Select(Read).OfType<XingeDeletedAssignment>()
                    .Where(entry => entry.ConnectionScope == connection.Scope).ToArray();
            }

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (!entry.Ready)
                {
                    if (!await wasDeleted(entry, ct).ConfigureAwait(false))
                        continue;
                    lock (_sync)
                    {
                        if (!File.Exists(PathFor(entry)))
                            continue;
                        Write(entry with { Ready = true });
                    }
                }
                using var request = new HttpRequestMessage(HttpMethod.Post,
                    $"{connection.BaseUrl}{assignmentsPath}/{entry.AssignmentId}/release-deleted");
                request.Headers.TryAddWithoutValidation("X-Remote-Client-ID", connection.ClientId);
                request.Headers.TryAddWithoutValidation("X-Remote-Client-Token", connection.ClientToken);
                request.Content = JsonContent.Create(new
                {
                    account_profile_id = entry.AccountProfileId,
                    series_identity = entry.SeriesIdentity,
                });
                using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    continue;
                if (!response.IsSuccessStatusCode)
                    return;
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                if (!body.RootElement.TryGetProperty("result", out var result))
                    return;
                var status = result.GetString();
                var detail = status switch
                {
                    "released" or "already_released" => "已释放，可重新分发",
                    "already_uploaded" or "protected" => "已有处理记录，保留派单历史",
                    "not_found" => "原派单已不存在",
                    _ => null,
                };
                if (detail is null)
                    continue;
                lock (_sync)
                    File.Delete(PathFor(entry));
                log?.Invoke($"XINGE 派单 {entry.AssignmentId} {detail}。");
            }
        }
        finally
        {
            _flush.Release();
        }
    }

    private string PathFor(XingeDeletedAssignment entry) => PathFor(entry.ConnectionScope, entry.AssignmentId);

    private string PathFor(string scope, long id) =>
        Path.Combine(directory, XingeRuntimeConnection.HashIdentity(scope, id.ToString(System.Globalization.CultureInfo.InvariantCulture)) + ".json");

    private static XingeDeletedAssignment? Read(string path)
    {
        if (!File.Exists(path))
            return null;
        return JsonSerializer.Deserialize<XingeDeletedAssignment>(File.ReadAllText(path));
    }

    private void Write(XingeDeletedAssignment entry)
    {
        Directory.CreateDirectory(directory);
        var path = PathFor(entry);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, entry);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
