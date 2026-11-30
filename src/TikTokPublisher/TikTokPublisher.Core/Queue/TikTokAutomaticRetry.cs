using TikTokPublisher.Core.Remote;

namespace TikTokPublisher.Core.Queue;

public static class TikTokAutomaticRetry
{
    public static bool IsEligible(QueueProjectItem item, string? accountId = null, IReadOnlyCollection<string>? enabledSteps = null)
    {
        if (!item.Enabled || item.Archived || string.IsNullOrWhiteSpace(item.ProjectDir) ||
            item.AutomaticRetryAttempts >= XingeAutoPublishRecovery.LocalRetryLimit || !Directory.Exists(item.ProjectDir) ||
            item.StatusText is QueueStepStatus.Stopped or QueueStepStatus.ManualIntervention ||
            QueueWorkerRunner.HasFinishedUpload(item) || !QueueWorkerRunner.HasRetryableFailure(item))
            return false;

        var marker = XingeAutoPublishMarkerStore.TryRead(item.ProjectDir);
        if (marker is { IsActive: false } ||
            marker?.LocalFailures >= XingeAutoPublishRecovery.LocalRetryLimit)
            return false;

        var assignedAccount = marker?.AccountProfileId;
        if (string.IsNullOrWhiteSpace(assignedAccount))
            assignedAccount = item.AccountProfileId;
        if (!string.IsNullOrWhiteSpace(accountId) && !string.IsNullOrWhiteSpace(assignedAccount) &&
            !string.Equals(accountId, assignedAccount, StringComparison.OrdinalIgnoreCase))
            return false;

        var failedStep = QueueStepRegistry.All
            .Select(step => step.Key)
            .FirstOrDefault(step => item.StepStates.GetValueOrDefault(step) == QueueStepStatus.Failed);
        if (enabledSteps is not null && (failedStep is null || !enabledSteps.Contains(failedStep)))
            return false;
        if (failedStep == QueueStepKeys.Download &&
            item.LastError.Contains("自动重试已耗尽", StringComparison.Ordinal))
            return false;
        var kind = XingeAutoPublishFailureClassifier.Classify(failedStep, item.LastError);
        return XingeAutoPublishRecovery.KeepsLocalRetry(kind);
    }
}

public readonly record struct TikTokRetryQueueState(int Pending, int Running);
