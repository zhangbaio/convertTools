namespace PlatformPublisher.Iqiyi.Publishing;

public sealed record IqiyiAccount(
    Guid Id, string Name, string PlatformId = "", string ProjectRoot = "", string OutputRoot = "",
    Guid? DefaultPresetId = null, bool IsEnabled = true);
