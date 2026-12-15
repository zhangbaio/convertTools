using System.Globalization;
using System.Text.Json;
using PlatformPublisher.Common.Models;

namespace PlatformPublisher.Kuaishou.Publishing;

internal sealed class KuaishouNativeDraftClient(IKuaishouKdjGateway gateway,
    Func<TimeSpan, CancellationToken, Task>? delayRetry = null)
{
    internal const string EntryUrl = KuaishouApiSession.Origin + "/page/content/content-management";
    internal const string ApiRoot = KuaishouApiSession.Origin + "/rest/ad/native/series";
    internal const string ListPath = "/rest/ad/native/series/content/query/list";
    private const int Comic = 2;
    private const int PendingSubmission = 1;
    private const int SaveDraft = 1;
    private const int LocalVideoResource = 1;
    private static readonly int[] RetryDelays = [2, 5, 10];

    public async Task<KuaishouOperatorIdentity> CheckAccountAsync(KuaishouPersonalConfig config, PublishPlatform platform, CancellationToken ct)
    {
        var expected = KuaishouOperatorIdentity.FromConfiguration(config.KuaishouId, config.KuaishouNickname);
        if (expected.UserId.Length == 0 && expected.Nickname.Length == 0)
            throw new InvalidOperationException("请在快手发布配置中填写快手昵称，再登录或导入 Cookie。");

        var profile = KuaishouOperatorIdentity.Parse(await gateway.GetAsync(KuaishouApiSession.OperatorIdentityUrl, ct));
        if (profile is null)
            throw new InvalidOperationException("快手新版账号核验未返回有效的账号身份。");
        if (!profile.Matches(expected))
            throw new InvalidOperationException("快手会话的账号与发布配置不符，请重新登录当前账号。");

        var identity = ParseData(await gateway.GetAsync(ApiRoot + "/account/identity", ct));
        var settleType = Number(identity, "settleType");
        var expectedSettleType = platform == PublishPlatform.KuaishouEnterpriseRevenue ? 1 : 2;
        if (settleType is not (1 or 2))
            throw new InvalidOperationException("快手新版账号核验未返回可识别的账号类型。");
        if (settleType != expectedSettleType)
        {
            var remote = settleType == 1 ? "企业版" : "个人版";
            var configured = expectedSettleType == 1 ? "企业版" : "个人版";
            throw new InvalidOperationException($"快手新版账号核验失败：平台识别为{remote}，发布配置为{configured}。");
        }
        if (gateway is KuaishouApiSession session && KuaishouPersonalConfig.ShelfDatabase is { } database &&
            config.StorageAccountId.Length > 0 && profile.UserId.Length > 0)
            session.ShelfSkips = new(database, new(config.StorageAccountId, platform, profile.UserId));
        return profile;
    }

    public async Task<IReadOnlyList<long>> FindByTitleAsync(string title, CancellationToken ct)
    {
        const string firstPage = "";
        var cursor = firstPage;
        var ids = new List<long>();
        for (var page = 0; page < 10; page++)
        {
            var data = await PostAsync("/content/query/suggest", new { keyword = title, cursor }, ct);
            foreach (var row in Rows(data, "items"))
                if (Text(row, "name") == title)
                    ids.Add(RequiredId(row, "id"));

            var nextCursor = Text(data, "nextCursor");
            if (nextCursor is "" or "-1")
                return ids.Distinct().ToArray();
            if (nextCursor == cursor)
                break;
            cursor = nextCursor;
        }

        throw new InvalidOperationException("快手未能确认同名短剧查询完整，已暂停创建草稿。");
    }

    public async Task CheckDraftAsync(long id, KuaishouNativeDraftState draft, CancellationToken ct)
    {
        var row = await ReadDraftRowAsync(id, ct);
        if (Number(row, "seriesAuditStatus") != PendingSubmission)
        {
            var status = Text(row, "seriesAuditStatusDesc");
            throw new InvalidOperationException(status.Length > 0
                ? $"快手短剧 {id} 当前为「{status}」，只有待提交草稿可以续传。"
                : $"快手短剧 {id} 当前无法确认是待提交草稿，请在新版短剧列表核对。");
        }
        await ValidateDraftIdentityAsync(id, draft, ct);
    }

    internal async Task<KuaishouNativeReplaceTarget> ReadReplaceTargetAsync(long id, CancellationToken ct)
    {
        var row = await ReadDraftRowAsync(id, ct);
        if (Number(row, "seriesAuditStatus") != PendingSubmission ||
            Property(row, "canEdit").ValueKind != JsonValueKind.True ||
            Text(row, "seriesStatusDesc") == "已上架" ||
            !long.TryParse(Property(row, "assetCount").ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var saleCount) ||
            saleCount != 0)
            throw new InvalidOperationException($"快手新版短剧 {id} 须为可编辑、待提交且没有售卖版本的草稿。");

        var info = await PostAsync("/content/manage/info/baseInfo", new { seriesId = id }, ct);
        var title = Text(info, "miniSeriesTitle");
        var cover = Text(info, "coverImgKey");
        if (Number(info, "seriesId") != id || Number(info, "seriesContentType") != Comic ||
            Number(info, "defaultAssetId") != 0 || title.Length == 0 || cover.Length == 0)
            throw new InvalidOperationException($"无法确认快手新版短剧 {id} 的草稿类型或基本信息。");
        return new(title, cover, Text(info, "posterImgKey"));
    }

    internal Task UpdateBaseAsync(long id, JsonElement fields, CancellationToken ct)
    {
        var input = fields.EnumerateObject().ToDictionary(item => item.Name, item => (object)item.Value);
        input["seriesId"] = id;
        return PostAsync("/content/manage/update/baseInfo", input, ct);
    }

    public async Task<bool> IsReviewSubmittedAsync(long id, KuaishouNativeDraftState draft, CancellationToken ct)
    {
        var row = await ReadDraftRowAsync(id, ct);
        if (Number(row, "seriesAuditStatus") == PendingSubmission ||
            Text(row, "seriesAuditStatusDesc").Trim() is not ("审核中" or "审核通过" or "发布成功" or "已上架"))
            return false;

        await ValidateDraftIdentityAsync(id, draft, ct);
        return true;
    }

    private async Task<JsonElement> ReadDraftRowAsync(long id, CancellationToken ct)
    {
        var filter = new
        {
            seriesIdList = new[] { id },
            pageQueryParam = new { pageIndex = 1, pageSize = 1 },
        };
        JsonElement row = default;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            var list = await PostAsync("/content/query/list", filter, ct);
            row = Rows(list, "data").SingleOrDefault(item => Number(item, "seriesId") == id);
            if (row.ValueKind != JsonValueKind.Undefined)
                break;
        }
        return row;
    }

    private async Task<JsonElement> ValidateDraftIdentityAsync(long id, KuaishouNativeDraftState draft, CancellationToken ct)
    {
        var info = await PostAsync("/content/manage/info/baseInfo", new { seriesId = id }, ct);
        if (Number(info, "seriesId") != id || Number(info, "seriesContentType") != Comic ||
            Text(info, "miniSeriesTitle") != draft.Title || Text(info, "coverImgKey") != draft.CoverKey ||
            (!string.IsNullOrEmpty(draft.PosterKey) && Text(info, "posterImgKey") != draft.PosterKey))
            throw new InvalidOperationException($"快手短剧 {id} 的内容类型、标题或封面与本地绑定不符。");
        return info;
    }

    public async Task CheckCanCreateSaleAsync(long id, KuaishouNativeDraftState draft, CancellationToken ct)
    {
        var row = await ReadDraftRowAsync(id, ct);
        if (Number(row, "seriesAuditStatus") != PendingSubmission)
            throw new InvalidOperationException($"快手短剧 {id} 已离开待提交状态，请先核对审核进度。");

        var info = await ValidateDraftIdentityAsync(id, draft, ct);
        if (!long.TryParse(Property(row, "assetCount").ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ||
            count != 0 || Number(info, "defaultAssetId") != 0)
            throw new InvalidOperationException($"快手短剧 {id} 已有售卖版本或版本状态未确认，请先核对原版本。");
    }

    public async Task<string?> SubmitSaleAsync(long id, KuaishouNativeSaleDraft sale, CancellationToken ct)
    {
        const string path = "/content/asset/manage/create";
        var payload = new
        {
            seriesId = id,
            relatedId = id,
            assetName = sale.VersionName,
            assetCreateScene = 0,
            saleInfo = new { revenueType = 2, adUnlockCount = sale.AdUnlockCount },
            unlockStart = sale.UnlockStart,
            transSaleTypeFlag = false,
            assetPromotionType = 2,
            onlineType = 1,
            seriesOnlineType = 1,
            submitType = 1,
        };

        try
        {
            var json = await gateway.PostJsonResponseAsync(ApiRoot + path, JsonSerializer.Serialize(payload), ct);
            using var response = JsonDocument.Parse(json);
            if (!int.TryParse(Property(response.RootElement, "result").ToString(), out var result))
                throw new InvalidOperationException("快手响应缺少售卖提审结果。");
            if (result == 1)
                return null;

            var message = KuaishouSeriesDraft.ReadMessage(response.RootElement);
            return message.Length == 0 ? $"平台拒绝请求（{result}）" : message[..Math.Min(message.Length, 300)];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not KuaishouDailyUploadLimitException)
        {
            throw new InvalidOperationException($"快手新版接口 {path} 提审结果待核对：{ex.Message}", ex);
        }
    }

    public async Task<long> CreateAsync(object fields, CancellationToken ct) =>
        RequiredId(await PostAsync("/content/manage/create/baseInfo", fields, ct), "seriesId");

    public async Task<string> UploadImageAsync(string path, string label, int byteLimit, CancellationToken ct)
    {
        try
        {
            var data = ParseData(await gateway.UploadFileAsync(ApiRoot + "/content/manage/uploadImg", path, label, byteLimit, ct));
            var key = Text(data, "imgKey");
            return key.Length > 0 ? key : throw new InvalidOperationException("快手未返回文件标识。");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not KuaishouDailyUploadLimitException)
        {
            throw new InvalidOperationException($"快手新版{label}上传失败：{ex.Message}", ex);
        }
    }

    public async Task<IReadOnlyList<KuaishouNativeEpisode>> ReadEpisodesAsync(long id, CancellationToken ct)
    {
        var data = await PostAsync("/content/manage/info/episodeInfo", new { seriesId = id }, ct);
        if (Number(data, "seriesId") != id)
            throw new InvalidOperationException($"快手未返回短剧 {id} 的分集信息。");
        return Rows(data, "episodeInfoList")
            .Select(row => new KuaishouNativeEpisode(
                checked((int)Number(row, "episodeSeqNo")), RequiredId(row, "episodeId"), Text(row, "episodeTitle"),
                Text(row, "coverImgKey"), Number(row, "videoResourceId"), Text(row, "videoPreviewUrl").Length > 0))
            .OrderBy(row => row.Number).ToArray();
    }

    public async Task SaveEpisodesAsync(long id, IReadOnlyList<KuaishouNativeEpisode> episodes, bool update, CancellationToken ct)
    {
        var items = episodes.Select(episode =>
        {
            var item = new Dictionary<string, object>
            {
                ["episodeSeqNo"] = episode.Number,
                ["episodeTitle"] = episode.Title,
                ["coverImgKey"] = episode.CoverKey,
            };
            if (episode.Id > 0)
                item["episodeId"] = episode.Id;
            if (episode.ResourceId > 0)
            {
                item["videoResourceType"] = LocalVideoResource;
                item["videoResourceId"] = episode.ResourceId;
            }
            return item;
        });
        await PostAsync(update ? "/content/manage/update/episodeInfo" : "/content/manage/create/episodeInfo",
            new { seriesId = id, episodeInfoList = items, submitType = SaveDraft }, ct);
    }

    public async Task<long> UploadEpisodeAsync(long seriesId, string path, int number, int count,
        KuaishouNativeVideoUpload? checkpoint, Func<KuaishouNativeVideoUpload, Task> saveCheckpoint,
        IProgress<string>? progress, CancellationToken ct)
    {
        var shouldReconcile = checkpoint?.TransferCompleted == true;
        for (var retries = 0; ; retries++)
        {
            ct.ThrowIfCancellationRequested();
            var stage = "初始化上传";
            try
            {
                var freshTicket = checkpoint is null;
                if (checkpoint is null)
                {
                    checkpoint = await StartVideoUploadAsync(ct);
                    await saveCheckpoint(checkpoint);
                }

                if (!checkpoint.TransferCompleted)
                {
                    stage = "上传分片";
                    await KuaishouApiVideoUploader.TransferTicketAsync(gateway, checkpoint.Ticket, path,
                        number - 1, count, progress, ct, requireResumeCheck: true, freshTicket: freshTicket);
                    checkpoint = checkpoint with { TransferCompleted = true };
                    await saveCheckpoint(checkpoint);
                }

                stage = "确认上传收尾";
                if (shouldReconcile)
                {
                    var matches = (await ReadEpisodesAsync(seriesId, ct)).Where(row => row.Number == number).ToArray();
                    if (matches.Length > 1 || matches.Any(row => row.ResourceId > 0 && row.ResourceId != checkpoint.ResourceId))
                        throw new InvalidOperationException($"快手草稿第 {number} 集的线上资源与上传断点冲突。");
                    if (matches.Any(row => row.ResourceId == checkpoint.ResourceId && row.HasPreview))
                    {
                        progress?.Report($"快手分账：第 {number}/{count} 集原视频资源已确认完成。");
                        return checkpoint.ResourceId;
                    }
                }

                // The same resource and token are used for each finish attempt; never allocate a new resource here.
                await PostAsync("/content/manage/create/videoUpload/finish",
                    new { videoResourceId = checkpoint.ResourceId, uploadToken = checkpoint.Ticket.UploadToken, success = true }, ct);
                if (retries > 0)
                    progress?.Report($"快手分账：第 {number}/{count} 集重试成功，继续上传下一集。");
                return checkpoint.ResourceId;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && TransientFailure(ex) is not null)
            {
                var failure = TransientFailure(ex);
                if (retries == RetryDelays.Length)
                    throw new InvalidOperationException(
                        $"快手分账：第 {number}/{count} 集{stage}失败（{failure}），已重试 {retries} 次，上传断点已保留。", ex);

                shouldReconcile = checkpoint?.TransferCompleted == true;
                var seconds = RetryDelays[retries];
                progress?.Report($"快手分账：第 {number}/{count} 集{stage}失败（{failure}），{seconds} 秒后进行第 {retries + 1}/{RetryDelays.Length} 次重试。");
                await (delayRetry ?? Task.Delay)(TimeSpan.FromSeconds(seconds), ct);
            }
        }
    }

    private static string? TransientFailure(Exception exception) => exception switch
    {
        HttpRequestException { StatusCode: { } code } when (int)code >= 500 || (int)code is 408 or 429 => $"HTTP {(int)code}",
        HttpRequestException { StatusCode: null } => "网络请求失败",
        TimeoutException or TaskCanceledException => "网络请求超时",
        InvalidOperationException { InnerException: { } cause } => TransientFailure(cause),
        _ => null,
    };

    private async Task<KuaishouNativeVideoUpload> StartVideoUploadAsync(CancellationToken ct)
    {
        var data = await PostAsync("/content/manage/create/videoUpload/start", new { }, ct);
        var id = RequiredId(data, "videoResourceId");
        var token = Text(data, "uploadToken");
        var endpoint = Property(data, "httpEndpointList");
        var host = endpoint.ValueKind == JsonValueKind.Array
            ? endpoint.EnumerateArray().Select(e => e.GetString()).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e))
            : null;
        if (token.Length == 0 || host is null ||
            !Uri.TryCreate(KuaishouApiVideoUploader.EndpointOrigin(host), UriKind.Absolute, out var uploadUri) ||
            uploadUri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("快手未返回有效的 HTTPS 视频上传地址。");

        var ticket = new KuaishouApiVideoUploader.UploadTicket(host, token, id.ToString(CultureInfo.InvariantCulture));
        return new(id, ticket, TransferCompleted: false);
    }

    private async Task<JsonElement> PostAsync(string path, object payload, CancellationToken ct)
    {
        try
        {
            return ParseData(await gateway.PostJsonAsync(ApiRoot + path, JsonSerializer.Serialize(payload), ct));
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or KuaishouDailyUploadLimitException))
        {
            throw new InvalidOperationException($"快手新版接口 {path} 失败：{ex.Message}", ex);
        }
    }

    private static JsonElement ParseData(string json)
    {
        using var body = JsonDocument.Parse(json);
        KuaishouSeriesDraft.EnsureSuccess(body.RootElement);
        var data = Property(body.RootElement, "data");
        return data.ValueKind == JsonValueKind.Undefined ? default : data.Clone();
    }

    private static IEnumerable<JsonElement> Rows(JsonElement data, string name)
    {
        var items = Property(data, name);
        if (items.ValueKind == JsonValueKind.Array)
            return items.EnumerateArray();
        if (items.ValueKind == JsonValueKind.Null)
            return [];
        throw new InvalidOperationException($"快手响应缺少 {name} 列表。");
    }

    private static JsonElement Property(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) ? item : default;

    private static string Text(JsonElement value, string key) =>
        Property(value, key) is { ValueKind: JsonValueKind.String } item ? item.GetString() ?? "" : "";

    private static long Number(JsonElement row, string key) =>
        long.TryParse(Property(row, key).ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static long RequiredId(JsonElement row, string key) =>
        Number(row, key) is > 0 and var value ? value : throw new InvalidOperationException($"快手未返回有效的 {key}。");
}

internal sealed record KuaishouNativeVideoUpload(long ResourceId, KuaishouApiVideoUploader.UploadTicket Ticket, bool TransferCompleted);

internal sealed record KuaishouNativeEpisode(int Number, long Id, string Title, string CoverKey, long ResourceId, bool HasPreview);
internal sealed record KuaishouNativeReplaceTarget(string Title, string CoverKey, string PosterKey);
