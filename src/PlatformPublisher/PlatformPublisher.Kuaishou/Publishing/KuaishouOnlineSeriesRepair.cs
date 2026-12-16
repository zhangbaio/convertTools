using System.Text.Json;
using System.Text.Json.Nodes;

namespace PlatformPublisher.Kuaishou.Publishing;

public sealed partial class KuaishouOnlineSeriesService
{
    private const string BaseUrl = KuaishouNativeDraftClient.ApiRoot + "/content/manage/info/baseInfo";

    public async Task RepairAsync(IEnumerable<KuaishouOnlineSeries> rows, Action<KuaishouOnlineSeries, string> report,
        CancellationToken ct)
    {
        using var gateway = await Shelf.OpenAsync(ct);
        await RepairAsync(gateway, rows, report, ct);
    }

    internal async Task RepairAsync(IKuaishouKdjGateway gateway, IEnumerable<KuaishouOnlineSeries> rows,
        Action<KuaishouOnlineSeries, string> report, CancellationToken ct)
    {
        var client = new KuaishouNativeDraftClient(gateway);
        foreach (var row in rows.DistinctBy(x => x.Id))
        {
            ct.ThrowIfCancellationRequested();
            if (!row.CanRepair) { report(row, "需人工处理 · " + row.Plan); continue; }
            var saving = false;
            try
            {
                var id = long.Parse(row.Id);
                string payload = JsonSerializer.Serialize(new { seriesId = id });
                var original = await PostAsync(gateway, BaseUrl, payload, ct);
                var fields = EditableFields(original, row);
                var title = row.Title;
                if (row.Organization)
                {
                    var personal = platform == PlatformPublisher.Common.Models.PublishPlatform.KuaishouPersonalRevenue;
                    var organization = personal ? KuaishouPersonalFormResolver.ResolvePersonalOrganization(config)
                        : config.ProductionOrganization?.Trim();
                    if (string.IsNullOrWhiteSpace(organization))
                        throw new InvalidOperationException(personal ? KuaishouPersonalFormResolver.MissingOrganization : "未配置制作机构。");
                    fields["productionOrg"] = organization;
                }
                if (row.Letter)
                {
                    if (fields["copyrightProofMaterialInfoList"] is not JsonArray materials ||
                        materials.OfType<JsonObject>().Where(x => x["commitmentLetterKeyList"] is JsonArray { Count: 1 }).ToArray()
                            is not [var material] || !File.Exists(config.CommitmentPdfPath) ||
                        !string.Equals(Path.GetExtension(config.CommitmentPdfPath), ".pdf", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("承诺函位置不明确或缺少账号 PDF。");
                    material["commitmentLetterKeyList"] = new JsonArray(await client.UploadImageAsync(
                        config.CommitmentPdfPath, "承诺函", 10 * 1024 * 1024, ct));
                }
                if (row.Artwork)
                {
                    var ai = aiSettings();
                    if (row.Rewrite)
                    {
                        var intro = Text(original, "description");
                        if (intro.Length == 0) throw new InvalidOperationException("缺少原简介。");
                        var rewritten = await KuaishouPublishInfoService.RequestAsync(ai.Text,
                            JsonSerializer.Serialize(new { row.Title, intro, row.Reason }), ct);
                        title = Text(rewritten, "title");
                        var description = Text(rewritten, "description");
                        if (title.Length is < 2 or > 12 || title == row.Title || title.Any(char.IsControl) ||
                            description.Length is < 100 or > 200)
                            throw new InvalidOperationException("生成的剧名或简介未通过长度及内容检查。");
                        fields["miniSeriesTitle"] = title;
                        fields["description"] = description;
                    }
                    var covers = await PrepareArtworkAsync(client, ai.Poster, title, row.Cover, ct);
                    fields["coverImgKey"] = covers.Cover;
                    fields["posterImgKey"] = covers.Poster;
                }

                var current = await PostAsync(gateway, KuaishouApiSession.Origin + KuaishouNativeDraftClient.ListPath,
                    JsonSerializer.Serialize(new { seriesIdList = new[] { id }, pageQueryParam = new { pageIndex = 1, pageSize = 5 } }), ct);
                var latest = Field(current, "data").EnumerateArray().Select(Parse).Single(x => x.Id == row.Id);
                latest = await ReadReasonAsync(gateway, latest, ct);
                if (!latest.CanRepair || latest.Title != row.Title || latest.Reason != row.Reason ||
                    !JsonNode.DeepEquals(EditableFields(await PostAsync(gateway, BaseUrl, payload, ct), latest), EditableFields(original, row)))
                    throw new InvalidOperationException("资料或审核权限已变化，请刷新。");
                saving = true;
                await client.UpdateBaseAsync(id, JsonSerializer.SerializeToElement(fields), ct);
                var saved = await PostAsync(gateway, BaseUrl, payload, ct);
                foreach (var key in new[] { "seriesId", "miniSeriesTitle", "description", "coverImgKey", "posterImgKey",
                    "productionOrg", "copyrightProofMaterialInfoList" })
                {
                    if (fields.ContainsKey(key) && !JsonNode.DeepEquals(fields[key], JsonSerializer.SerializeToNode(Field(saved, key))))
                        throw new InvalidOperationException($"平台尚未确认字段 {key}。");
                }
                report(row, $"资料已保存《{title}》，请在新平台核对并提审");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                report(row, (saving ? "保存结果待核对，勿重复提交 · " : "未保存 · ") + ex.Message);
                if (saving || ex is KuaishouDailyUploadLimitException) break;
            }
        }
    }

    internal static JsonObject EditableFields(JsonElement info, KuaishouOnlineSeries row)
    {
        if (!row.CanRepair || Text(info, "seriesId") != row.Id || Text(info, "miniSeriesTitle") != row.Title ||
            Text(info, "seriesContentType") != "2" || Text(info, "coverImgKey") == "")
            throw new InvalidOperationException("无法核实剧集资料或不属于可编辑漫剧。");
        var fields = new JsonObject();
        foreach (var key in ("seriesId seriesContentType miniSeriesTitle description coverImgKey posterImgKey miniSeriesTagIdList " +
            "plotList audienceGender productMethod authorDeclaration updateEnd allSceneShowFlag profileSceneShowFlag " +
            "searchSceneShowFlag rankSceneShowFlag hasSeriesCollection copyrightProofType copyrightProofMaterialInfoList " +
            "hasFilingNo productionForm productionDate productionCost episodeAvgTime productionOrg revolutionHistorySpecialTheme " +
            "actorList directorInfoList screenwriterInfoList producerInfo displayInfoList").Split(' '))
            if (info.TryGetProperty(key, out var value)) fields[key] = JsonNode.Parse(value.GetRawText());
        if (fields["copyrightProofMaterialInfoList"] is not JsonArray { Count: > 0 } ||
            Field(info, "hasFilingNo").ValueKind != JsonValueKind.False || fields["miniSeriesTagIdList"] is not JsonArray ||
            fields["directorInfoList"] is not JsonArray || fields["displayInfoList"] is not JsonArray)
            throw new InvalidOperationException("资料结构与新版漫剧发布表单不一致，已跳过以保留线上资料。");
        return fields;
    }

    private static async Task<(string Cover, string Poster)> PrepareArtworkAsync(KuaishouNativeDraftClient client,
        KuaishouPosterSettings settings, string title, string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.IsLoopback || uri.HostNameType != UriHostNameType.Dns)
            throw new InvalidOperationException("缺少可下载的原封面。");
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { MaxResponseContentBufferSize = 10000000 };
        var folder = Directory.CreateTempSubdirectory("ks-online-");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(folder.FullName, "project")).FullName;
            var (source, workflow) = KuaishouArtifactColumnStatusReader.ResolveDirectories(project);
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(workflow);
            await File.WriteAllBytesAsync(Path.Combine(source, "海报原图.jpg"), await http.GetByteArrayAsync(uri, ct), ct);
            await File.WriteAllTextAsync(Path.Combine(workflow, "短剧信息.txt"), $"新剧名：{title}", ct);
            await new KuaishouPosterService().PrepareAsync(project, settings, null, ct);
            var cover = Path.Combine(workflow, "cover.jpg");
            var poster = Path.Combine(workflow, "poster.jpg");
            await KuaishouPersonalPreparationService.EnsureCoverAsync(Path.Combine(workflow, KuaishouPosterService.HorizontalCoverFileName),
                cover, 672, 420, false, ct);
            await KuaishouNativeCovers.CreateSquarePosterAsync(Path.Combine(workflow, KuaishouPosterService.VerticalPosterFileName), poster, ct);
            return (await client.UploadImageAsync(cover, "整剧封面", 5242880, ct),
                await client.UploadImageAsync(poster, "宣传海报", 5242880, ct));
        }
        finally { folder.Delete(true); }
    }
}
