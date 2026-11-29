using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Common.Services;
using ShortDrama.Core.Interfaces;
using ShortDrama.Infrastructure;
using static PlatformPublisher.Weixin.Publishing.WeixinSeriesFields;

namespace PlatformPublisher.Weixin.Publishing;

public enum WeixinSeriesFieldStatus { Available, Unused, Required }

public sealed record WeixinSeriesFormValue(string Key, string Label, string Value, string Source,
    WeixinSeriesFieldStatus Status = WeixinSeriesFieldStatus.Available);
public sealed record WeixinSeriesFormEpisode(int Number, string Path, double? Seconds, bool Selected);
public sealed record WeixinSeriesFormPreview(
    IReadOnlyList<WeixinSeriesFormValue> Fields, IReadOnlyList<WeixinSeriesFormEpisode> Episodes,
    IReadOnlyList<string> Errors, string TrialSummary);

public sealed class WeixinSeriesFormService(
    WeixinSeriesPresetStore store,
    IExternalProcessRunner processRunner,
    IProjectInfoParser projectInfoParser,
    IAiRuntimeSettingsProvider aiSettings,
    string? dataRoot = null)
{
    internal const string ResolvedFormKey = "_resolved_series_form";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerOptions.Default)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public async Task<WeixinSeriesFormPreview> PreviewAsync(PublishJob job, WeixinSeriesProjectForm? form,
        CancellationToken cancellationToken) =>
        (await BuildAsync(job, store.LoadAccountForm(job.AccountId), form, preview: true, cancellationToken)).Preview;

    internal async Task<string?> PrepareUploadAsync(PublishJob job, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(job.AccountId))
            return null;

        var form = store.LoadProject(job.AccountId, job.ProjectDirectory);
        if (!string.IsNullOrEmpty(form?.PresetId))
            throw new InvalidOperationException("旧项目配置缺少关联数据，请打开项目表单检查并重新保存。");
        var accountValues = store.LoadAccountForm(job.AccountId);
        var hasFormSettings = accountValues.Count > 0 || form is not null;
        if (!hasFormSettings &&
            (WeixinPublishOptions.FromJob(job).SeriesUploadMode == WeixinSeriesUploadMode.ApiUpload ||
             WeixinSeriesConfigOverrideService.ResolveSourceConfigPath(job) is null))
            return null;

        var (root, preview, reportInputs) = await BuildAsync(job, accountValues, form, preview: false, cancellationToken);
        if (!hasFormSettings && reportInputs is null &&
            !preview.Fields.Any(field => field.Key == Report && field.Source == "项目文件"))
            return null;

        progress?.Report("正在准备剧集上传表单");
        if (preview.Errors.Count != 0)
            throw new InvalidOperationException("剧集上传表单校验失败：" + string.Join("；", preview.Errors.Take(6)));

        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{job.AccountId}\n{job.Id}")));
        var folder = Path.Combine(dataRoot ?? PlatformPublisherPaths.DataRoot, "weixin", "series-forms", identity);
        Directory.CreateDirectory(folder);
        if (reportInputs is not null)
        {
            var reportPath = await WeixinSeriesFormReport.RenderAsync(projectInfoParser, reportInputs, folder, cancellationToken);
            PutAction((JsonArray)root["first_page"]!["actions"]!, "upload", Qualification, [reportPath]);
        }
        var path = Path.Combine(folder, "series-form.json");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, root.ToJsonString(JsonOptions), cancellationToken);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
        return path;
    }

    private async Task<(JsonObject Root, WeixinSeriesFormPreview Preview, WeixinSeriesFormReportInputs? Report)>
        BuildAsync(PublishJob job, IReadOnlyDictionary<string, string> accountValues, WeixinSeriesProjectForm? projectForm,
            bool preview, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(job.ProjectDirectory))
            throw new DirectoryNotFoundException("请选择剧集项目目录。");
        var explicitConfigPath = string.IsNullOrWhiteSpace(projectForm?.ConfigPath) ? job.ConfigPath : projectForm.ConfigPath;
        if (!string.IsNullOrWhiteSpace(explicitConfigPath) && !File.Exists(explicitConfigPath))
            throw new FileNotFoundException("找不到所选剧集配置文件。", explicitConfigPath);
        var path = (string.IsNullOrWhiteSpace(explicitConfigPath)
            ? WeixinSeriesConfigOverrideService.ResolveSourceConfigPath(job) : Path.GetFullPath(explicitConfigPath)) ??
            throw new InvalidOperationException("找不到剧集配置。请选择项目 JSON，或先在任务队列执行「素材校验」。");
        await using var stream = File.OpenRead(path);
        var root = await JsonNode.ParseAsync(stream, cancellationToken: cancellationToken) as JsonObject ??
            throw new InvalidOperationException("剧集配置不是有效的 JSON 对象。");
        if (Text(root["task_type"]) is { Length: > 0 } taskType &&
            !taskType.Equals("series_submission", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请选择视频号剧集上传配置。");
        var sourceDirectory = Path.GetDirectoryName(path)!;
        WeixinSeriesConfigOverrideService.AbsolutizeKnownPaths(root, sourceDirectory);
        var first = root["first_page"] as JsonObject ??
            throw new InvalidOperationException("剧集配置缺少第一页表单。");
        var actions = first["actions"] as JsonArray ??
            throw new InvalidOperationException("剧集配置缺少第一页字段。");
        var second = root["second_page"] as JsonObject ??
            throw new InvalidOperationException("剧集配置缺少分集上传表单。");
        var errors = new List<string>();
        var uploadOptions = WeixinPublishOptions.FromJob(job);
        var uploadOnly = uploadOptions.SeriesUploadMode == WeixinSeriesUploadMode.ApiUpload;
        var browser = uploadOptions.SeriesUploadMode == WeixinSeriesUploadMode.Browser;
        var fields = All.ToDictionary(field => field.Key, field => ReadValue(field.Key, actions, first));
        foreach (var (key, value) in accountValues)
            Set(key, value, IsAccountDefault(key) ? "账号配置" : "旧账号配置");
        foreach (var (key, value) in projectForm?.Values ?? [])
            Set(key, value, "本项目覆盖");
        var pairedActors = ReadActorRows(projectForm);
        if (pairedActors is not null)
        {
            fields[Actors] = fields[Actors] with
            {
                Value = string.Join(Environment.NewLine, pairedActors.Select(row => $"{row.Name} | {row.Role} | {row.Profile}")),
                Source = "本项目覆盖",
            };
            fields[ActorPhotos] = fields[ActorPhotos] with
            {
                Value = string.Join(Environment.NewLine, pairedActors.Select(row => row.Photo)),
                Source = "本项目覆盖",
            };
        }

        string Value(string key) => fields[key].Value;
        void Set(string key, string? value, string source)
        {
            if (fields.TryGetValue(key, out var field) && !string.IsNullOrWhiteSpace(value))
                fields[key] = field with { Value = value.Trim(), Source = source };
        }

        void Unused(params string[] keys)
        {
            foreach (var key in keys)
                fields[key] = fields[key] with { Status = WeixinSeriesFieldStatus.Unused };
        }

        void Require(string key, string? message = null)
        {
            fields[key] = fields[key] with { Status = WeixinSeriesFieldStatus.Required };
            errors.Add(message ?? $"缺少「{fields[key].Label}」。");
        }

        var classify = Value(DramaType) == "自动";
        if (classify)
        {
            var detected = await ReadProjectDramaTypeAsync(sourceDirectory, job.ProjectDirectory, cancellationToken);
            if (detected is not null)
            {
                Set(DramaType, detected, "项目类型标记");
                classify = false;
            }
        }

        var omitRecommendation = Value(RecommendationMode) == "不填写";
        var generateIntro = Value(GenerateText) == "启用" && fields[Intro].Source == "项目";
        var generateRecommendation = !omitRecommendation && Value(GenerateText) == "启用" && fields[Recommendation].Source == "项目";
        if (!uploadOnly && (classify || generateIntro || generateRecommendation))
        {
            try
            {
                var generated = await WeixinSeriesFormAgent.GenerateAsync(aiSettings.Load(), Value(Title),
                    Value(Intro), classify, generateIntro, generateRecommendation, cancellationToken);
                if (classify) Set(DramaType, generated.DramaType, "剧集类型 Agent");
                if (generateIntro) Set(Intro, generated.Intro, "发布信息 Agent");
                if (generateRecommendation) Set(Recommendation, generated.Recommendation, "发布信息 Agent");
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or TimeoutException)
            {
                errors.Add(ex is JsonException ? "AI Agent 返回的结果无法解析。" : ex.Message);
            }
        }
        if (!uploadOnly && Value(DramaType) == "自动")
            Require(DramaType, "未能确定剧集类型，请为本项目指定类型。");

        var episodes = WeixinSeriesFormEpisodes.Read(second, sourceDirectory, errors);
        var selected = WeixinSeriesFormEpisodes.Select(episodes, Value(EpisodeMode), Value(EpisodeStart),
            Value(EpisodeEnd), Value(EpisodeIndexes), uploadOptions, job.PublishCount, errors);
        var total = int.TryParse(Value(Total), out var count) ? count : 0;
        if (!uploadOnly && total <= 0)
            Require(Total, "请填写有效的总集数。");
        if (!uploadOnly && Value(EpisodeMode) == "全部" && !uploadOptions.OverrideSeriesEpisodeSelection && total > 0 &&
            (selected.Count != total || !selected.Select(item => item.Number).SequenceEqual(Enumerable.Range(1, selected.Count))))
            errors.Add("「全部」模式要求分集从第 1 集连续至总集数，请检查缺集或多余分集。");
        var seconds = 0d;
        if (!uploadOnly && Value(TrialSeconds).Length != 0 &&
            (!double.TryParse(Value(TrialSeconds), NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) ||
             !double.IsFinite(seconds) || seconds < 0))
        {
            Require(TrialSeconds, "试看秒数须为大于或等于 0 的数字。");
            seconds = 0;
        }
        var measures = await ProbeEpisodesAsync(episodes, preview ? episodes.Count : seconds > 0 ? Math.Min(10, total) : 0,
            cancellationToken);
        var trialSummary = string.Empty;
        if (seconds > 0)
        {
            if (!WeixinSeriesFormEpisodes.TryCalculateFreeCount(seconds, total, episodes, measures, out var free, out var cumulative))
                Require(TrialSeconds, "按秒换算需要至少 3 集，并且从第 1 集起有连续、可读取的分集时长。");
            else
            {
                Set(FreeEpisodes, free.ToString(CultureInfo.InvariantCulture), "按试看秒数换算");
                trialSummary = $"设定 {seconds:0.##} 秒 · 免费 {free} 集 · 实际累计 {cumulative:0.##} 秒";
            }
        }
        if (!uploadOnly && (!int.TryParse(Value(FreeEpisodes), out var actualFree) || actualFree is < 3 or > 10 || actualFree > total))
            Require(FreeEpisodes, "免费集数须为 3–10 集且不超过总集数。");

        if (!uploadOnly)
            foreach (var key in new[] { Title, Intro, Producer })
                if (Value(key).Length == 0) Require(key);
        if (uploadOptions.SeriesUploadMode == WeixinSeriesUploadMode.ApiSubmit)
        {
            if (second["enter_submit_page"]?["enabled"] is JsonValue submitEnabled &&
                submitEnabled.TryGetValue<bool>(out var canSubmit) && !canSubmit)
                errors.Add("项目配置要求在提审前停止，请选择「接口仅上传」。");
            if (Value(Intro).Length > 100) Require(Intro, "接口提审的简介最多 100 字。");
            if (!omitRecommendation && Value(Recommendation).Length > 15) Require(Recommendation, "接口提审的推荐语最多 15 字。");
            if (total > 1_000) Require(Total, "接口提审的总集数最多为 1000 集。");
            if (total > 0 && (selected.Count != total || !selected.Select(item => item.Number).SequenceEqual(Enumerable.Range(1, selected.Count))))
                errors.Add("接口提审须上传从第 1 集起连续且与总集数一致的视频。");
        }

        var qualified = Value(Qualification) is "重点/普通微短剧" or "重点微短剧" or "普通微短剧";
        var localQualification = !qualified && (!uploadOnly || Value(Qualification) == "其他微短剧");
        var isDistributor = Value(Identity) is "剧目发行方" or "版权方/授权播出方";
        var isLiveAction = Value(DramaType) == "真人";
        var useActorPhotos = isLiveAction || (uploadOnly && Value(DramaType) is ("" or "自动"));
        WeixinSeriesFormReportInputs? report = null;
        if (!uploadOnly && !qualified)
        {
            var needsReport = Value(Report).Length == 0 ||
                (fields[Report].Source == "项目" &&
                 ReadPaths(Value(Report), sourceDirectory, fields[Report].Label, []).Length == 0);
            if (needsReport)
            {
                var existing = new[] { sourceDirectory, job.ProjectDirectory }
                    .Select(directory => new FileInfo(Path.Combine(directory, "成本报表.png")))
                    .FirstOrDefault(file => file.Exists && file.Length > 0);
                if (existing is not null)
                    Set(Report, existing.FullName, "项目文件");
                else
                    report = WeixinSeriesFormReport.Resolve(Value, job.ProjectDirectory, sourceDirectory, errors);
            }
        }
        if (report is null) Unused(Ratio, Seal, Signature, Representative);
        else
        {
            if (report.Seal.Length == 0) Require(Seal, "生成成本报表需要可读取的公章图片。");
            if (report.Signature.Length == 0) Require(Signature, "生成成本报表需要可读取的法定代表人签名图片。");
        }
        if (qualified) Unused(Cost, Report);
        if (localQualification) Unused(Permit, QualificationFile);
        if (!isDistributor && Value(Identity).Length > 0) Unused(Authorization);
        var useAiProduction = Value(AiDeclared) == "是" || (uploadOnly && Value(AiDeclared) != "否");
        if (!useAiProduction) Unused(AiProduction);
        if (!useActorPhotos) Unused(ActorPhotos);
        if (!isLiveAction) Unused(Actors);
        if (browser) Unused(AiOwnershipMode, AiOwnership);
        else if (Value(AiOwnershipMode) == "关闭") Unused(AiOwnership);
        if (omitRecommendation) Unused(Recommendation);
        if (uploadOnly)
            Unused(Title, Intro, Recommendation, Total, FreeEpisodes, TrialSeconds, Producer, Cost, Permit,
                Monetization, RecommendationMode, GenerateText, Actors);
        if (Value(EpisodeMode) != "连续区间") Unused(EpisodeStart, EpisodeEnd);
        if (Value(EpisodeMode) != "指定集数") Unused(EpisodeIndexes);

        var paths = new Dictionary<string, string[]>();
        foreach (var field in All.Where(field => field.Kind is WeixinSeriesFieldKind.Attachment or WeixinSeriesFieldKind.Attachments))
        {
            if (fields[field.Key].Status == WeixinSeriesFieldStatus.Unused ||
                field.Key is Seal or Signature || (field.Key == Report && report is not null))
                continue;
            var before = errors.Count;
            paths[field.Key] = ReadPaths(Value(field.Key), sourceDirectory, field.Label, errors);
            if (errors.Count != before)
                fields[field.Key] = fields[field.Key] with { Status = WeixinSeriesFieldStatus.Required };
        }

        void RequireFiles(string key)
        {
            if (!paths.TryGetValue(key, out var pathsForField) || pathsForField.Length == 0)
                Require(key);
        }
        if (!uploadOnly)
        {
            RequireFiles(Poster);
            RequireFiles(Production);
            if (qualified)
            {
                if (Value(Permit).Length == 0) Require(Permit, "缺少备案号或发行许可证号。");
                RequireFiles(QualificationFile);
            }
            else
            {
                var validCost = uploadOptions.SeriesUploadMode == WeixinSeriesUploadMode.ApiSubmit
                    ? int.TryParse(Value(Cost), NumberStyles.None, CultureInfo.InvariantCulture, out var costWan) && costWan is >= 1 and <= 99
                    : decimal.TryParse(Value(Cost), NumberStyles.Number, CultureInfo.InvariantCulture, out var cost) && cost > 0;
                if (!validCost) Require(Cost, uploadOptions.SeriesUploadMode == WeixinSeriesUploadMode.ApiSubmit
                    ? "接口提审的制作成本须为 1–99 万元的整数。" : "请填写有效的制作成本（万元）。");
                if (report is null) RequireFiles(Report);
            }
            if (isDistributor) RequireFiles(Authorization);
            if (Value(AiDeclared) == "是") RequireFiles(AiProduction);
            if (!browser && Value(AiOwnershipMode) == "启用") RequireFiles(AiOwnership);
        }
        if (paths.GetValueOrDefault(AiOwnership)?.Length > 3)
            Require(AiOwnership, "最多可选 3 个 AI 软件权属证明文件。");
        if (!browser && paths.GetValueOrDefault(AiProduction)?.Length > 3)
            Require(AiProduction, "接口最多可上传 3 个 AI 制作证明文件。");
        if (!browser && Value(AiOwnershipMode) is ("启用" or "关闭"))
            first["include_ai_software_ownership_proof"] = Value(AiOwnershipMode) == "启用";
        else if (!browser && (paths.GetValueOrDefault(AiOwnership)?.Length ?? 0) > 0)
        {
            first["include_ai_software_ownership_proof"] = true;
            Set(AiOwnershipMode, "启用", "根据项目附件");
        }

        if (isLiveAction && !uploadOnly)
        {
            var actors = pairedActors is null ? ParseActors(Value(Actors), errors) : new JsonArray(pairedActors
                .Select(row => (JsonNode)new JsonObject
                {
                    ["name"] = row.Name, ["role"] = row.Role, ["profile"] = row.Profile,
                }).ToArray());
            var photos = paths.GetValueOrDefault(ActorPhotos) ?? [];
            var legacyBrowserActions = browser && actors.Count == 0 && fields[Actors].Source == "项目" &&
                fields[ActorPhotos].Source == "项目" && actions.OfType<JsonObject>().Any(IsLegacyActorFill);
            if (legacyBrowserActions)
            {
                Set(Actors, "使用项目已有的演员表单动作", "项目");
            }
            else if (actors.Count < 2 || photos.Length != actors.Count || (pairedActors is not null &&
                     pairedActors.Any(row => string.IsNullOrWhiteSpace(row.Name) || string.IsNullOrWhiteSpace(row.Role) ||
                         string.IsNullOrWhiteSpace(row.Profile) || string.IsNullOrWhiteSpace(row.Photo))))
            {
                Require(Actors, "真人剧需要至少两位演员的姓名、角色、简介，照片数量须与演员人数一致。");
            }
            else
            {
                first["actors"] = actors;
                if (browser)
                    PutBrowserActorAction(actions, actors, photos);
            }
        }

        foreach (var key in new[] { Title, Intro, Recommendation, Total, FreeEpisodes, Producer, Cost, Permit })
            if (fields[key].Status != WeixinSeriesFieldStatus.Unused && fields[key].Source != "项目")
                PutAction(actions, "fill", key, [Value(key)]);
        foreach (var key in new[] { DramaType, Monetization, Qualification, Identity })
            if (fields[key].Source != "项目")
                PutAction(actions, "choose", key, [Value(key)]);
        if (fields[AiDeclared].Source != "项目")
            PutAction(actions, "set_checked", AiDeclared, [Value(AiDeclared)]);
        foreach (var (key, filePaths) in paths)
        {
            if (filePaths.Length > 0 && (fields[key].Source != "项目" || key == Report || !browser))
                PutAction(actions, "upload", key == Report ? Qualification : key, filePaths);
        }
        RemoveUploads(actions, Seal);
        RemoveUploads(actions, Signature);
        if (browser || Value(AiOwnershipMode) == "关闭")
            RemoveUploads(actions, AiOwnership);
        if (!useAiProduction)
            RemoveUploads(actions, AiProduction);
        if (!useActorPhotos || actions.OfType<JsonObject>().Any(action => Text(action["type"]) == "fill_actors"))
            RemoveUploads(actions, ActorPhotos);
        if (!isLiveAction && !uploadOnly)
            foreach (var action in actions.OfType<JsonObject>().Where(IsLegacyActorFill).ToArray())
                actions.Remove(action);
        if (!isDistributor && Value(Identity).Length > 0)
            RemoveUploads(actions, Authorization);
        if (qualified)
            RemoveUploads(actions, Qualification);
        if (localQualification)
            RemoveUploads(actions, QualificationFile);
        var unusedLabels = (qualified ? LabelsFor(Cost) : localQualification ? LabelsFor(Permit) : [])
            .Concat(omitRecommendation ? LabelsFor(Recommendation) : []).ToHashSet(StringComparer.Ordinal);
        foreach (var action in actions.OfType<JsonObject>()
                     .Where(action => Text(action["type"]) == "fill" && unusedLabels.Contains(Label(action))).ToArray())
            actions.Remove(action);
        if (report is not null)
            fields[Report] = fields[Report] with { Value = "执行时生成成本报表.png", Source = "自动生成" };
        if (browser)
            OrderBrowserActions(actions, paths.GetValueOrDefault(AiProduction)?.Length > 0);
        WeixinSeriesFormEpisodes.Apply(second, selected);
        root[ResolvedFormKey] = true;
        var selectedNumbers = selected.Select(item => item.Number).ToHashSet();
        return (root, new WeixinSeriesFormPreview(fields.Values.ToArray(),
            episodes.Select((item, index) => new WeixinSeriesFormEpisode(item.Number, item.Path,
                measures[index], selectedNumbers.Contains(item.Number))).ToArray(), errors.Distinct().ToArray(), trialSummary), report);
    }

    private static WeixinSeriesActorRow[]? ReadActorRows(WeixinSeriesProjectForm? form)
    {
        if (form?.Values.GetValueOrDefault(ActorRows) is not { Length: > 0 } json)
            return null;
        try
        {
            return JsonSerializer.Deserialize<WeixinSeriesActorRow[]>(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("项目中的演员与照片配对数据无法读取。", ex);
        }
    }

    private async Task<double?[]> ProbeEpisodesAsync(IReadOnlyList<WeixinEpisodeFile> episodes, int count, CancellationToken ct)
    {
        var measures = new double?[episodes.Count];
        if (count == 0) return measures;
        var ffprobe = BundledToolResolver.TryResolveBinary("ffprobe") ?? "ffprobe";
        await Parallel.ForEachAsync(Enumerable.Range(0, Math.Min(count, episodes.Count)),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (index, token) =>
            {
                try
                {
                    var result = await processRunner.RunAsync(ffprobe,
                        ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", episodes[index].Path], null, token);
                    if (result.ExitCode == 0 && double.TryParse(result.StandardOutput.Trim(), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && value > 0)
                        measures[index] = value;
                }
                catch (System.ComponentModel.Win32Exception) { }
            });
        return measures;
    }

    private static async Task<string?> ReadProjectDramaTypeAsync(string sourceDirectory, string projectDirectory, CancellationToken ct)
    {
        var detected = new HashSet<string>();
        foreach (var directory in new[] { sourceDirectory, projectDirectory }.Distinct(StringComparer.OrdinalIgnoreCase))
        foreach (var name in new[] { "简介.txt", "短剧信息.txt" })
        {
            var path = Path.Combine(directory, name);
            if (!File.Exists(path)) continue;
            var text = await File.ReadAllTextAsync(path, ct);
            foreach (Match match in Regex.Matches(text, @"(?m)^\s*(?:剧集类型|剧目类型|短剧类型|类型)\s*[：:]\s*(数字真人|真人剧?|动漫|漫剧)(?=\s|[，,。；;、]|$)"))
                detected.Add(match.Groups[1].Value switch { "真人剧" => "真人", "动漫" => "漫剧", var value => value });
        }
        return detected.Count == 1 ? detected.Single() : null;
    }

    private static WeixinSeriesFormValue ReadValue(string key, JsonArray actions, JsonObject first)
    {
        var labels = LabelsFor(key);
        var field = All.First(item => item.Key == key);
        var actionRecords = actions.OfType<JsonObject>().Where(action => labels.Contains(Label(action))).ToArray();
        string value;
        if (field.Kind is WeixinSeriesFieldKind.Attachment or WeixinSeriesFieldKind.Attachments)
            value = string.Join(Environment.NewLine, actionRecords.Where(action => Text(action["type"]) == "upload")
                .SelectMany(action => (action["paths"] as JsonArray ?? []).Select(Text)).Where(value => value.Length != 0));
        else if (key == AiOwnershipMode && first["include_ai_software_ownership_proof"] is JsonValue mode &&
                 mode.TryGetValue<bool>(out var includeOwnership))
            value = includeOwnership ? "启用" : "关闭";
        else if (key == Actors)
            value = string.Join(Environment.NewLine, (first["actors"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(actor => $"{Text(actor["name"])} | {Text(actor["role"])} | {Text(actor["profile"])}"));
        else
        {
            var action = actionRecords.LastOrDefault(item => Text(item["type"]) is "choose" or "fill" or "set_checked");
            value = Text(action?["type"]) switch
            {
                "choose" => Text(action?["option_text"]),
                "set_checked" => action?["enabled"]?.GetValue<bool>() == false ? "否" : "是",
                _ => Text(action?["value"]),
            };
        }
        return new WeixinSeriesFormValue(key, field.Label, value, "项目");
    }

    private static string[] LabelsFor(string field) => field switch
    {
        Report => [Qualification, Report, "成本配置比例情况报告"],
        Permit => [Permit, "发行许可证号", "网络剧片发行许可证号"],
        Authorization => [Authorization, "版权采买与播出授权证明", "版权采买与播出授权证明材料"],
        AiDeclared => [AiDeclared, "AI 内容声明"],
        AiProduction => [AiProduction, "AI 制作证明"],
        AiOwnership => [AiOwnership, "AI 软件权属证明"],
        _ => [field],
    };

    private static string Label(JsonObject action)
    {
        var label = new[] { Text(action["label"]), Text(action["field_label"]), Text(action["text"]) }
            .FirstOrDefault(value => value.Length != 0);
        if (label is not null) return label;
        var selector = Text(action["selector"]);
        if (Text(action["type"]) == "upload" && selector.Contains("成本配置比例情况报告", StringComparison.Ordinal)) return Report;
        if (selector.Contains("制作成本", StringComparison.Ordinal) || selector.Contains("成本", StringComparison.Ordinal)) return Cost;
        if (selector.Contains("备案号", StringComparison.Ordinal) || selector.Contains("发行许可证号", StringComparison.Ordinal)) return Permit;
        return string.Empty;
    }

    private static void PutAction(JsonArray actions, string type, string key, string[] values)
    {
        var labels = LabelsFor(key == Qualification && type == "upload" ? Report : key);
        var existing = actions.OfType<JsonObject>().Where(item => Text(item["type"]) == type && labels.Contains(Label(item))).ToArray();
        var action = existing.FirstOrDefault();
        if (action is null)
        {
            action = new JsonObject { ["type"] = type, [type == "choose" ? "field_label" : "label"] = key };
            if (type == "upload") action["text"] = key is Poster or Promotion ? "选择图片" : "选择文件";
            if (key == Intro) action["control"] = "textarea";
            var agreement = actions.OfType<JsonObject>().FirstOrDefault(item => Label(item) == "我已知悉并同意");
            if (agreement is null) actions.Add(action);
            else actions.Insert(actions.IndexOf(agreement), action);
        }
        foreach (var duplicates in existing.Skip(1)) actions.Remove(duplicates);
        switch (type)
        {
            case "upload":
                if (key == Qualification) action["label"] = Qualification;
                action["paths"] = new JsonArray(values.Select(path => (JsonNode?)JsonValue.Create(path)).ToArray());
                break;
            case "choose": action["option_text"] = values[0]; break;
            case "set_checked": action["enabled"] = values[0] == "是"; break;
            default: action["value"] = values[0]; break;
        }
    }

    private static bool IsLegacyActorFill(JsonObject action) =>
        Text(action["type"]) == "fill" && Label(action).Contains("演员", StringComparison.Ordinal);

    private static void PutBrowserActorAction(JsonArray actions, JsonArray actors, string[] photos)
    {
        foreach (var action in actions.OfType<JsonObject>().Where(action =>
                     Text(action["type"]) == "fill_actors" || IsLegacyActorFill(action)).ToArray())
            actions.Remove(action);

        var rows = new JsonArray();
        for (var index = 0; index < actors.Count; index++)
        {
            var actor = (JsonObject)actors[index]!.DeepClone();
            actor["photo_path"] = photos[index];
            rows.Add(actor);
        }
        var fill = new JsonObject { ["type"] = "fill_actors", ["label"] = Actors, ["actors"] = rows };
        var agreement = actions.OfType<JsonObject>().FirstOrDefault(action => Label(action) == "我已知悉并同意");
        actions.Insert(agreement is null ? actions.Count : actions.IndexOf(agreement), fill);
    }

    private static void OrderBrowserActions(JsonArray actions, bool waitForAiProof)
    {
        // These choices reveal or rebuild dependent form groups.
        var index = 0;
        foreach (var key in new[] { DramaType, Identity, Qualification, AiDeclared })
        {
            var labels = LabelsFor(key);
            var type = key == AiDeclared ? "set_checked" : "choose";
            var matches = actions.OfType<JsonObject>().Where(action =>
                Text(action["type"]) == type && labels.Contains(Label(action))).ToArray();
            if (matches.LastOrDefault() is not { } selected)
                continue;
            foreach (var match in matches) actions.Remove(match);
            if (key == AiDeclared)
            {
                selected["label"] = AiDeclared;
                if (waitForAiProof)
                {
                    selected["reveal_label"] = AiProduction;
                    selected["reveal_timeout_ms"] ??= 15_000;
                }
                else
                    selected.Remove("reveal_label");
            }
            actions.Insert(index++, selected);
        }
    }

    private static void RemoveUploads(JsonArray actions, string key)
    {
        var labels = LabelsFor(key == Qualification ? Report : key);
        foreach (var action in actions.OfType<JsonObject>().Where(a => Text(a["type"]) == "upload" && labels.Contains(Label(a))).ToArray())
            actions.Remove(action);
    }

    internal static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text)
        ? text.Trim() : node is JsonValue ? node.ToJsonString() : string.Empty;

    internal static string[] ReadPaths(string value, string directory, string label, List<string> errors)
    {
        var paths = new List<string>();
        foreach (var entry in value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(entry.Trim('"')), directory);
                if (File.Exists(path) && new FileInfo(path).Length > 0) paths.Add(path);
                else errors.Add($"「{label}」文件缺失或为空：{Path.GetFileName(path)}。");
            }
            catch (ArgumentException) { errors.Add($"「{label}」文件路径无效。"); }
        }
        return paths.ToArray();
    }

    private static JsonArray ParseActors(string text, List<string> errors)
    {
        var actors = new JsonArray();
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split('|', 3, StringSplitOptions.TrimEntries);
            if (fields.Length != 3 || fields.Any(string.IsNullOrWhiteSpace))
                errors.Add("演员资料每行须填写「姓名 | 角色 | 简介」。");
            else actors.Add(new JsonObject { ["name"] = fields[0], ["role"] = fields[1], ["profile"] = fields[2] });
        }
        return actors;
    }
}
