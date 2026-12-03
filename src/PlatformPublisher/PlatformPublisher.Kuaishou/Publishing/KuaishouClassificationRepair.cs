using System.Text.Json;
using System.Text.Json.Nodes;

namespace PlatformPublisher.Kuaishou.Publishing;

internal static class KuaishouClassificationRepair
{
    private const string RepairPrompt = "你只补选短剧分类或情节。严格依据原剧名和简介，从各字段的 options 选取 count 个最符合内容的选项。"
        + "仅返回 JSON 对象，字段名与输入的待修复字段一致，值为选项名称字符串数组。";

    internal static async Task<(int[] Tags, int[] Plots)> ResolveAsync(
        string path, string title, string description, KuaishouSeriesCatalog catalog,
        Func<JsonObject, CancellationToken, Task<JsonElement>>? request, IProgress<string>? progress,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(path))
            throw new InvalidOperationException("项目没有可用的短剧分类，请先执行补齐字段。");
        var snapshot = await File.ReadAllTextAsync(path, ct);
        var payload = JsonNode.Parse(snapshot) as JsonObject
            ?? throw new InvalidDataException("快手自动填表配置无效，请重新补齐字段。");

        var tags = new Selection("categories", "短剧分类", "tag_label_list", "tag_list", catalog.Tags, payload);
        var plots = new Selection("plots", "情节", "plot_label_list", "plot_list", catalog.Plots, payload);
        if (tags.Original.Length == 0)
            throw new InvalidOperationException("项目没有可用的短剧分类，请先执行补齐字段。");
        var pending = new[] { tags, plots }.Where(field => field.Missing > 0).ToArray();
        if (pending.Length > 0)
        {
            var details = string.Join("；", pending.Select(field => field.Describe()));
            if (request is null || pending.Any(field => field.Options.Length < field.Missing))
                throw new InvalidOperationException(details + "。请按当前目录重新选择后重试。");
            var input = new JsonObject { ["title"] = title, ["description"] = description };
            foreach (var field in pending)
                input[field.Key] = new JsonObject
                {
                    ["count"] = field.Missing,
                    ["options"] = new JsonArray(field.Options.Select(option => JsonValue.Create(option.Label)).ToArray()),
                };
            progress?.Report("快手目录有变化，正在补选失效的分类或情节。");
            try
            {
                var result = await request(input, ct);
                foreach (var field in pending)
                    field.Apply(result);
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or JsonException)
            {
                throw new InvalidOperationException($"快手选项补选失败：{ex.Message}。{details}", ex);
            }
        }

        var tagsChanged = tags.Update(payload);
        var plotsChanged = plots.Update(payload);
        if (tagsChanged || plotsChanged)
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary, payload.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);
                if ((await File.ReadAllTextAsync(path, ct)) != snapshot)
                    throw new InvalidOperationException("快手填表配置已变化，请重新执行上传预检。");
                ct.ThrowIfCancellationRequested();
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        return (tags.Ids(), plots.Ids());
    }

    internal static Func<JsonObject, CancellationToken, Task<JsonElement>>? ForAccount(
        Func<string, KuaishouPublishInfoAiSettings>? settings, string accountId) =>
        settings is null || string.IsNullOrWhiteSpace(accountId) ? null : (input, ct) =>
        {
            var ai = settings(accountId);
            if (string.IsNullOrWhiteSpace(ai.Endpoint) || string.IsNullOrWhiteSpace(ai.Model) || string.IsNullOrWhiteSpace(ai.ApiKey))
                throw new InvalidOperationException("请先补全当前账号的 AI 文本配置。");
            return KuaishouPublishInfoService.RequestAsync(ai with { Prompt = RepairPrompt }, input.ToJsonString(), ct);
        };

    private sealed class Selection
    {
        private readonly string _title;
        private readonly string _labelsKey;
        private readonly string _idsKey;
        private readonly IReadOnlyList<KuaishouFormOption> _catalog;
        private readonly List<KuaishouFormOption> _selected;

        internal Selection(string key, string title, string labelsKey, string idsKey,
            IReadOnlyList<KuaishouFormOption> catalog, JsonObject payload)
        {
            Key = key;
            _title = title;
            _labelsKey = labelsKey;
            _idsKey = idsKey;
            _catalog = catalog;
            Original = ReadLabels(payload[labelsKey]);
            _selected = catalog.Where(option => Original.Contains(option.Label))
                .OrderBy(option => Array.IndexOf(Original, option.Label)).ToList();
        }

        internal string Key { get; }
        internal string[] Original { get; }
        internal int Missing => Original.Length - _selected.Count;
        internal KuaishouFormOption[] Options => _catalog.Where(option => !_selected.Contains(option)).ToArray();

        internal string Describe() =>
            $"{_title}存在失效项（{string.Join('、', Original.Where(label => !_catalog.Any(option => option.Label == label)))}），可选：{string.Join('、', _catalog.Select(option => option.Label))}";

        internal void Apply(JsonElement result)
        {
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty(Key, out var values) ||
                values.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException($"AI 未返回有效的{_title}列表。");
            var labels = values.EnumerateArray()
                .Select(value => value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null).ToArray();
            var allowed = Options;
            if (labels.Length != Missing || labels.Distinct(StringComparer.Ordinal).Count() != labels.Length ||
                labels.Any(label => !allowed.Any(option => option.Label == label)))
                throw new InvalidOperationException($"AI 返回的{_title}超出当前目录、数量不符或有重复。");
            var replacements = new Queue<KuaishouFormOption>(labels.Select(label => allowed.First(option => option.Label == label)));
            var retained = _selected.ToDictionary(option => option.Label, StringComparer.Ordinal);
            _selected.Clear();
            foreach (var label in Original)
                _selected.Add(retained.TryGetValue(label, out var valid) ? valid : replacements.Dequeue());
        }

        internal int[] Ids() => _selected.Select(option => option.Value).ToArray();

        internal bool Update(JsonObject target)
        {
            var labels = new JsonArray(_selected.Select(option => JsonValue.Create(option.Label)).ToArray());
            var ids = new JsonArray(_selected.Select(option => JsonValue.Create(option.Value)).ToArray());
            if (Original.Length == 0 || JsonNode.DeepEquals(target[_labelsKey], labels) && JsonNode.DeepEquals(target[_idsKey], ids))
                return false;
            target[_labelsKey] = labels;
            target[_idsKey] = ids;
            return true;
        }

        private static string[] ReadLabels(JsonNode? node) => node is not JsonArray array ? [] :
            array.OfType<JsonValue>().Select(value => value.TryGetValue<string>(out var label) ? label.Trim() : "")
                .Where(label => label.Length > 0).Distinct(StringComparer.Ordinal).Take(3).ToArray();
    }
}
