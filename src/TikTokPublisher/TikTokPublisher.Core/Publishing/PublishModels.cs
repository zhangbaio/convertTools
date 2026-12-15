namespace TikTokPublisher.Core.Publishing;

/// <summary>发表结束动作。默认 None=只填不发（安全）。</summary>
public enum FinalAction
{
    None,
    Draft,
    Publish,
}

/// <summary>一条待发布素材（TikTok 短剧中心剧集上传）。</summary>
public sealed class PublishItem
{
    public string VideoPath { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string ShortTitle { get; set; } = "";
    public string? CoverPath { get; set; }
    public string? DramaName { get; set; }
    public string? ProjectKey { get; set; }
    public string? ProjectDir { get; set; }
    public string OriginalTitle { get; set; } = "";
    public string GenreCategory { get; set; } = "";
    public int EpisodeIndex { get; set; }
    public int EpisodeCount { get; set; } = 1;
    public bool ForceEditUpload { get; set; }
    public string ReplaceDraftTarget { get; set; } = "";
    public bool CopyrightProofOnly { get; set; }
    public bool VerifyPreviousUpload { get; set; }
    public Func<bool>? IsSeriesCreationQuotaFull { get; set; }
    public Action? NotifyPlatformDailyLimit { get; set; }
    public bool RequiresPlatformReview => VerifyPreviousUpload || IsSeriesCreationQuotaFull is not null;
    public IReadOnlyList<string>? EnabledQueueSteps { get; set; }

    public string DisplayName => string.IsNullOrEmpty(VideoPath) ? "(空)" : Path.GetFileName(VideoPath);
}

public sealed class PublishResult
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public bool StopQueue { get; init; }
    public bool CreationQuotaBlocked { get; init; }
    public bool PlatformDailyLimitReached { get; init; }
    public bool AlreadySubmitted { get; init; }
    public bool SkipManualIntervention { get; init; }
    public bool UploadConfirmationPending { get; init; }

    public static PublishResult Success(string message = "完成") => new() { Ok = true, Message = message };
    public static PublishResult Fail(string message) => new() { Ok = false, Message = message };
    public static PublishResult FailAndStopQueue(string message, bool uploadConfirmationPending = false) =>
        new() { Message = message, StopQueue = true, UploadConfirmationPending = uploadConfirmationPending };
    public static PublishResult PlatformDailyLimit(string message, bool uploadConfirmationPending = false) =>
        new() { Message = message, StopQueue = true, PlatformDailyLimitReached = true, UploadConfirmationPending = uploadConfirmationPending };
    public static PublishResult BlockedByCreationQuota() =>
        new() { Message = "账号已达日上限，暂缓新建剧集。", CreationQuotaBlocked = true };
    public static PublishResult ConfirmedAlreadySubmitted() =>
        new() { Ok = true, Message = "平台确认已提交，跳过重复上传。", AlreadySubmitted = true };
    public static PublishResult FailAndSkipManualIntervention(string message) => new() { Ok = false, Message = message, SkipManualIntervention = true };
    public static PublishResult AwaitingUploadConfirmation(string message) =>
        new() { Message = message, SkipManualIntervention = true, UploadConfirmationPending = true };
}

public sealed record PublishProgress(
    string AccountId,
    string AccountName,
    string ItemName,
    string Message,
    bool Done,
    bool Ok);
