using System.Text.Json.Serialization;

namespace PlatformPublisher.Iqiyi.Publishing;

public enum IqiyiQueueStatus
{
    Pending,
    Checking,
    Exporting,
    NeedsAttention,
    Stopped,
    Ready,
    Preparing
}

[Flags]
public enum IqiyiStep
{
    None = 0,
    Precheck = 1,
    Form = 2,
    Package = 4,
    AiText = 8,
    AiPoster = 16,
    All = Precheck | Form | Package
}

public enum IqiyiStepStatus { Pending, Running, Done, Attention, Stopped }

public sealed record IqiyiStepResult(IqiyiStepStatus Status = IqiyiStepStatus.Pending, string Message = "");

public sealed record IqiyiTaskSteps(IqiyiStepResult Precheck, IqiyiStepResult Form, IqiyiStepResult Package,
    IqiyiStepResult? Text = null, IqiyiStepResult? Poster = null)
{
    public static IqiyiTaskSteps Empty { get; } = new(new(), new(), new());

    public IqiyiStepResult Get(IqiyiStep step) => step switch
    {
        IqiyiStep.Precheck => Precheck,
        IqiyiStep.Form => Form,
        IqiyiStep.Package => Package,
        IqiyiStep.AiText => Text ?? new(),
        IqiyiStep.AiPoster => Poster ?? new(),
        _ => throw new ArgumentOutOfRangeException(nameof(step))
    };

    public IqiyiTaskSteps Set(IqiyiStep step, IqiyiStepResult result) => step switch
    {
        IqiyiStep.Precheck => this with { Precheck = result },
        IqiyiStep.Form => this with { Form = result },
        IqiyiStep.Package => this with { Package = result },
        IqiyiStep.AiText => this with { Text = result },
        IqiyiStep.AiPoster => this with { Poster = result },
        _ => throw new ArgumentOutOfRangeException(nameof(step))
    };
}

public sealed record IqiyiPreparedForm(IqiyiSeriesFields Fields, IqiyiMaterials Materials);

public sealed record IqiyiQueueItem(
    Guid Id,
    string ProjectDirectory,
    string? VideoDirectory,
    string OriginalTitle,
    int EpisodeCount,
    IqiyiSeriesFields Fields,
    IqiyiMaterials Materials,
    IqiyiSeriesPreset? Preset,
    Guid PackageId,
    DateTimeOffset AddedAt,
    IqiyiQueueStatus Status = IqiyiQueueStatus.Pending,
    string Message = "",
    IqiyiSeriesProject? Report = null,
    string? OutputDirectory = null,
    IqiyiPackageReceipt? Receipt = null,
    Guid? AccountId = null,
    string? AccountOutputRoot = null,
    IqiyiTaskSteps? Steps = null,
    IqiyiPreparedForm? PreparedForm = null,
    IqiyiStep? RunningStep = null,
    IqiyiAiSnapshot? Ai = null,
    IqiyiAiTextDraft? AiText = null,
    IqiyiAiPosterDraft? AiPoster = null)
{
    [JsonIgnore]
    public bool IsRunning => Status is IqiyiQueueStatus.Checking or IqiyiQueueStatus.Preparing or IqiyiQueueStatus.Exporting;

    [JsonIgnore]
    public IqiyiTaskSteps StepResults => Steps ?? LegacySteps();

    [JsonIgnore]
    public string? ConfiguredOutputRoot => string.IsNullOrWhiteSpace(AccountOutputRoot) ? Preset?.OutputRoot : AccountOutputRoot;

    [JsonIgnore]
    public bool HasAiReview => AiText?.Review == IqiyiReviewStatus.Pending || AiPoster?.Review == IqiyiReviewStatus.Pending;

    private IqiyiTaskSteps LegacySteps()
    {
        if (Receipt is not null)
            return new(new(IqiyiStepStatus.Done), new(IqiyiStepStatus.Done), new(IqiyiStepStatus.Done));
        var precheck = Status == IqiyiQueueStatus.Checking ? new(IqiyiStepStatus.Running, Message)
            : Report is null ? new IqiyiStepResult()
            : Report.Errors.Count == 0 ? new(IqiyiStepStatus.Done) : new(IqiyiStepStatus.Attention, Message);
        var export = Status == IqiyiQueueStatus.Exporting ? new(IqiyiStepStatus.Running, Message) : new IqiyiStepResult();
        return new(precheck, new(), export);
    }
}

public sealed record IqiyiQueueImportResult(int Added, int Duplicates, IReadOnlyList<string> Errors);
