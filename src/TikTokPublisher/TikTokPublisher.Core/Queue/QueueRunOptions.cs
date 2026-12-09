using System.Collections;
using System.Text.Json;

namespace TikTokPublisher.Core.Queue;

public static class QueueStepRegistry
{
    public const string UploadSeries = QueueStepKeys.UploadSeries;
    public const string MaterialValidate = QueueStepKeys.MaterialValidate;
    public const string Download = QueueStepKeys.Download;
    public const string VideoDedup = QueueStepKeys.VideoDedup;
    public const string RewriteInfo = QueueStepKeys.RewriteInfo;
    public const string GeneratePoster = QueueStepKeys.GeneratePoster;
    public const string GenerateEpisodeScript = QueueStepKeys.GenerateEpisodeScript;
    public const string GenerateAiScriptOutline = QueueStepKeys.GenerateAiScriptOutline;
    public const string GenerateAiDramaMaterials = QueueStepKeys.GenerateAiDramaMaterials;
    public const string GenerateRoleVector = QueueStepKeys.GenerateRoleVector;
    public const string GenerateProjectImages = QueueStepKeys.GenerateProjectImages;
    public const string GenerateProofMaterial = QueueStepKeys.GenerateProofMaterial;
    public const string GenerateTimestampCertificate = QueueStepKeys.GenerateTimestampCertificate;
    public const string SmallVideoRepair = QueueStepKeys.SmallVideoRepair;
    public const string VideoTranslate = QueueStepKeys.VideoTranslate;

    /// <summary>与 Python <c>STEP_ORDER</c> 一致。</summary>
    public static IReadOnlyList<QueueStepDefinition> All { get; } = new[]
    {
        new QueueStepDefinition(QueueStepKeys.Download, "下载", true),
        new QueueStepDefinition(VideoDedup, "视频去重", true),
        new QueueStepDefinition(QueueStepKeys.RewriteInfo, "改写", true),
        new QueueStepDefinition(QueueStepKeys.GeneratePoster, "海报", true),
        new QueueStepDefinition(QueueStepKeys.GenerateEpisodeScript, "剧本", true),
        new QueueStepDefinition(QueueStepKeys.GenerateAiDramaMaterials, "AI素材", true),
        new QueueStepDefinition(QueueStepKeys.GenerateAiScriptOutline, "AI大纲", true),
        new QueueStepDefinition(QueueStepKeys.GenerateRoleVector, "角色图", true),
        new QueueStepDefinition(QueueStepKeys.GenerateProjectImages, "工程图", true),
        new QueueStepDefinition(QueueStepKeys.GenerateProofMaterial, "证明材料", true),
        new QueueStepDefinition(VideoTranslate, "翻译", true),
        new QueueStepDefinition(MaterialValidate, "校验", true),
        new QueueStepDefinition(UploadSeries, "上传", true),
    };

    public static IReadOnlyList<QueueStepDefinition> UserSelectable { get; } =
        All.Where(step =>
                step.Key != GenerateProjectImages &&
                IsAvailable(step.Key))
            .ToArray();

    public static IReadOnlyList<string> DefaultEnabledSteps { get; } = Array.Empty<string>();

    public static string LabelOf(string stepKey) =>
        stepKey switch
        {
            SmallVideoRepair => "修复",
            GenerateTimestampCertificate => "时间戳",
            _ => All.FirstOrDefault(s => s.Key == stepKey).Label ?? stepKey,
        };

    public static bool IsImplemented(string stepKey) =>
        All.FirstOrDefault(s => s.Key == stepKey).Implemented;

    // These keys remain readable in historical state but are not standalone steps.
    public static bool IsAvailable(string stepKey) =>
        stepKey is not (VideoTranslate or SmallVideoRepair or GenerateTimestampCertificate);

    internal static string NormalizeEnabledStepKey(string stepKey) =>
        stepKey switch
        {
            SmallVideoRepair => MaterialValidate,
            GenerateTimestampCertificate => GenerateProofMaterial,
            _ => stepKey,
        };

    public static IEnumerable<string> OrderEnabledSteps(IEnumerable<string> enabledSteps)
    {
        var selected = enabledSteps.Select(NormalizeEnabledStepKey).ToHashSet(StringComparer.Ordinal);
        return All.Select(s => s.Key).Where(key => IsAvailable(key) && selected.Contains(key));
    }

    public static IEnumerable<string> OrderUserSelectableSteps(IEnumerable<string> enabledSteps) =>
        OrderEnabledSteps(enabledSteps).Where(key => key != GenerateProjectImages);
}

public readonly record struct QueueStepDefinition(string Key, string Label, bool Implemented);

public enum CopyrightProofExecutionMode
{
    GenerateMaterialOnly,
    GenerateAndEdit,
}

public sealed class QueueRunOptions
{
    public const string EditUploadEntryMode = "edit";
    public const string ReplaceDraftEntryMode = "replace_draft";
    public const string CopyrightProofOnlyEntryMode = "copyright_proof_only";
    public const string CopyrightProofMaterialOnlyEntryMode = "copyright_proof_material_only";
    public const string AiOutlineSupplementEntryMode = "ai_outline_supplement";

    public List<string> EnabledSteps { get; set; } = QueueStepRegistry.DefaultEnabledSteps.ToList();
    public bool AutoArchiveAfterUpload { get; set; }
    public bool ForceRerunCompletedSteps { get; set; }
    public bool IsXingeAutoPublish { get; set; }
    public bool PrioritizeFailedProjects { get; set; }
    public bool VerifyPreviousUpload { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ReviewPlatformBeforeUpload { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<bool>? IsSeriesCreationQuotaFull { get; internal set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Action? NotifyPlatformDailyLimit { get; internal set; }
    public bool SyncManagementAfterUpload { get; set; }
    public int ProjectConcurrency { get; set; } = 4;
    public string UploadEntryMode { get; set; } = "";
    public string ReplaceDraftTarget { get; set; } = "";
    public Dictionary<string, string> ReplaceDraftTargets { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public bool IsStepEnabled(string stepKey)
    {
        return QueueStepRegistry.IsAvailable(stepKey) &&
               EnabledSteps.Any(key => QueueStepRegistry.NormalizeEnabledStepKey(key) == stepKey);
    }

    public IReadOnlyList<string> OrderedEnabledSteps()
    {
        return QueueStepRegistry.OrderEnabledSteps(EnabledSteps).ToList();
    }

    public QueueRunOptions Clone() => new()
    {
        EnabledSteps = EnabledSteps.ToList(),
        AutoArchiveAfterUpload = AutoArchiveAfterUpload,
        ForceRerunCompletedSteps = ForceRerunCompletedSteps,
        IsXingeAutoPublish = IsXingeAutoPublish,
        PrioritizeFailedProjects = PrioritizeFailedProjects,
        VerifyPreviousUpload = VerifyPreviousUpload,
        ReviewPlatformBeforeUpload = ReviewPlatformBeforeUpload,
        IsSeriesCreationQuotaFull = IsSeriesCreationQuotaFull,
        NotifyPlatformDailyLimit = NotifyPlatformDailyLimit,
        SyncManagementAfterUpload = SyncManagementAfterUpload,
        ProjectConcurrency = ProjectConcurrency,
        UploadEntryMode = UploadEntryMode,
        ReplaceDraftTarget = ReplaceDraftTarget,
        ReplaceDraftTargets = new Dictionary<string, string>(ReplaceDraftTargets, StringComparer.OrdinalIgnoreCase),
    };

    public QueueRunOptions ClonePersistent()
    {
        var clone = Clone();
        clone.ClearTransientRunState();
        return clone;
    }

    public void ClearTransientRunState()
    {
        VerifyPreviousUpload = false;
        ReviewPlatformBeforeUpload = false;
        IsSeriesCreationQuotaFull = null;
        NotifyPlatformDailyLimit = null;
        ForceRerunCompletedSteps = false;
        IsXingeAutoPublish = false;
        PrioritizeFailedProjects = false;
        UploadEntryMode = "";
        ReplaceDraftTarget = "";
        ReplaceDraftTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public Dictionary<string, object?> ToDictionary() => new()
    {
        ["enabled_steps"] = QueueStepRegistry.OrderEnabledSteps(EnabledSteps).ToList(),
        ["auto_archive_after_upload"] = AutoArchiveAfterUpload,
        ["force_rerun_completed_steps"] = ForceRerunCompletedSteps,
        ["sync_management_after_upload"] = SyncManagementAfterUpload,
        ["project_concurrency"] = Math.Clamp(ProjectConcurrency, 1, 20),
        ["upload_entry_mode"] = NormalizeUploadEntryMode(UploadEntryMode),
        ["replace_draft_target"] = ReplaceDraftTarget ?? "",
        ["replace_draft_targets"] = new Dictionary<string, string>(ReplaceDraftTargets, StringComparer.OrdinalIgnoreCase),
    };

    public Dictionary<string, object?> ToPersistentDictionary() =>
        ClonePersistent().ToDictionary();

    public static QueueRunOptions FromDictionary(Dictionary<string, object?>? payload)
    {
        payload ??= new Dictionary<string, object?>();
        var enabled = new List<string>();
        var hasEnabledSteps = payload.TryGetValue("enabled_steps", out var raw);
        if (hasEnabledSteps && raw is IEnumerable<object?> list)
        {
            foreach (var item in list)
            {
                var key = QueueStepRegistry.NormalizeEnabledStepKey((item?.ToString() ?? "").Trim());
                if (!string.IsNullOrEmpty(key) &&
                    QueueStepRegistry.IsAvailable(key) &&
                    QueueStepRegistry.All.Any(s => s.Key == key))
                    enabled.Add(key);
            }
        }
        if (!hasEnabledSteps)
            enabled = QueueStepRegistry.DefaultEnabledSteps.ToList();

        return new QueueRunOptions
        {
            EnabledSteps = enabled.Distinct(StringComparer.Ordinal).ToList(),
            AutoArchiveAfterUpload = GetBool(payload, "auto_archive_after_upload"),
            ForceRerunCompletedSteps = GetBool(payload, "force_rerun_completed_steps"),
            SyncManagementAfterUpload =
                GetBool(payload, "sync_management_after_upload") ||
                GetBool(payload, "sync_management_on_upload_success"),
            ProjectConcurrency = Math.Clamp(GetInt(payload, "project_concurrency", 4), 1, 20),
            UploadEntryMode = NormalizeUploadEntryMode(GetString(payload, "upload_entry_mode")),
            ReplaceDraftTarget = GetString(payload, "replace_draft_target").Trim(),
            ReplaceDraftTargets = ReadReplaceDraftTargets(payload),
        };
    }

    public string ResolveReplaceDraftTarget(string? projectDir)
    {
        if (!IsReplaceDraftRun())
            return "";

        var key = NormalizeReplaceDraftProjectKey(projectDir);
        if (key.Length > 0)
        {
            foreach (var pair in ReplaceDraftTargets)
            {
                if (!string.Equals(NormalizeReplaceDraftProjectKey(pair.Key), key, StringComparison.OrdinalIgnoreCase))
                    continue;
                var mapped = (pair.Value ?? "").Trim();
                if (mapped.Length > 0)
                    return mapped;
            }
        }

        return ReplaceDraftTargets.Count == 0 ? (ReplaceDraftTarget ?? "").Trim() : "";
    }

    private static Dictionary<string, string> ReadReplaceDraftTargets(Dictionary<string, object?> payload)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!payload.TryGetValue("replace_draft_targets", out var raw) || raw is null)
            return result;

        if (raw is JsonElement element && element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                var text = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()
                    : property.Value.ToString();
                AddReplaceDraftTarget(result, property.Name, text);
            }
            return result;
        }

        if (raw is IDictionary dictionary)
        {
            foreach (DictionaryEntry entry in dictionary)
                AddReplaceDraftTarget(result, entry.Key?.ToString(), entry.Value?.ToString());
        }

        return result;
    }

    private static void AddReplaceDraftTarget(Dictionary<string, string> result, string? projectDir, string? target)
    {
        var key = NormalizeReplaceDraftProjectKey(projectDir);
        var value = (target ?? "").Trim();
        if (key.Length == 0 || value.Length == 0)
            return;
        result[key] = value;
    }

    private static string NormalizeReplaceDraftProjectKey(string? projectDir)
    {
        var text = (projectDir ?? "").Trim();
        if (text.Length == 0)
            return "";
        try
        {
            return Path.GetFullPath(text);
        }
        catch
        {
            return text;
        }
    }

    private static string NormalizeUploadEntryMode(string? value)
    {
        var normalized = (value ?? "").Trim().ToLowerInvariant();
        if (normalized is "edit" or "edit_existing" or "existing")
            return EditUploadEntryMode;
        if (normalized is "replace_draft" or "replace")
            return ReplaceDraftEntryMode;
        if (normalized is "copyright_proof_only" or "proof_only")
            return CopyrightProofOnlyEntryMode;
        if (normalized is "ai_outline_supplement" or "outline_supplement")
            return AiOutlineSupplementEntryMode;
        return normalized is "copyright_proof_material_only" or "proof_material_only"
            ? CopyrightProofMaterialOnlyEntryMode
            : string.Empty;
    }

    public bool IsReplaceDraftRun() =>
        string.Equals(UploadEntryMode, ReplaceDraftEntryMode, StringComparison.OrdinalIgnoreCase);

    public bool IsCopyrightProofOnlyRun() =>
        string.Equals(UploadEntryMode, CopyrightProofOnlyEntryMode, StringComparison.OrdinalIgnoreCase) ||
        IsAiOutlineSupplementRun();

    public bool IsAiOutlineSupplementRun() =>
        string.Equals(UploadEntryMode, AiOutlineSupplementEntryMode, StringComparison.OrdinalIgnoreCase);

    public bool IsCopyrightProofMaterialOnlyRun() =>
        string.Equals(
            UploadEntryMode,
            CopyrightProofMaterialOnlyEntryMode,
            StringComparison.OrdinalIgnoreCase);

    public bool IsCopyrightProofWorkflowRun() =>
        IsCopyrightProofOnlyRun() || IsCopyrightProofMaterialOnlyRun();

    /// <summary>
    /// 补全版权证明会按当前账号配置重新生成证明材料。AI 大纲补传不在此列。
    /// </summary>
    public bool RegeneratesCopyrightProofMaterials() =>
        string.Equals(UploadEntryMode, CopyrightProofOnlyEntryMode, StringComparison.OrdinalIgnoreCase) ||
        IsCopyrightProofMaterialOnlyRun();

    public void ConfigureForCopyrightProofCompletion()
    {
        ConfigureForCopyrightProof(CopyrightProofExecutionMode.GenerateAndEdit);
    }

    public void ConfigureForCopyrightProof(CopyrightProofExecutionMode executionMode)
    {
        ConfigureForCopyrightProof(
            executionMode,
            [QueueStepRegistry.GenerateProofMaterial]);
    }

    public void ConfigureForCopyrightProof(
        CopyrightProofExecutionMode executionMode,
        IEnumerable<string> requiredSteps)
    {
        ArgumentNullException.ThrowIfNull(requiredSteps);
        var steps = QueueStepRegistry.OrderEnabledSteps(requiredSteps)
            .ToHashSet(StringComparer.Ordinal);
        if (executionMode == CopyrightProofExecutionMode.GenerateAndEdit)
            steps.Add(QueueStepRegistry.UploadSeries);
        else
            steps.Remove(QueueStepRegistry.UploadSeries);
        EnabledSteps = QueueStepRegistry.OrderEnabledSteps(steps).ToList();
        ForceRerunCompletedSteps = false;
        AutoArchiveAfterUpload = false;
        SyncManagementAfterUpload = false;
        UploadEntryMode = executionMode == CopyrightProofExecutionMode.GenerateAndEdit
            ? CopyrightProofOnlyEntryMode
            : CopyrightProofMaterialOnlyEntryMode;
    }

    private static bool GetBool(Dictionary<string, object?> payload, string key) =>
        payload.TryGetValue(key, out var v) && v switch
        {
            bool b => b,
            string s => bool.TryParse(s, out var parsed) && parsed,
            _ => false,
        };

    private static int GetInt(Dictionary<string, object?> payload, string key, int fallback)
    {
        if (!payload.TryGetValue(key, out var v) || v is null) return fallback;
        return int.TryParse(v.ToString(), out var n) ? n : fallback;
    }

    private static string GetString(Dictionary<string, object?> payload, string key, string fallback = "")
        => payload.TryGetValue(key, out var value) ? (value?.ToString() ?? "").Trim() : fallback;
}
