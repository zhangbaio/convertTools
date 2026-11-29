using System.Text.Json.Serialization;

namespace ChannelsPublisher.Core.Models;

/// <summary>一个视频号发布账号。每账号一个独立的浏览器会话目录（WebView2 UserDataFolder），
/// 扫码登录一次后长期保持在线。P1 已验证：Edge 内核 + 独立 profile 可复用登录态自动发布。</summary>
public sealed class PublishAccount
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>视频号昵称（登录后抓取，用于展示）。</summary>
    public string Nickname { get; set; } = "";
    /// <summary>每账号独立会话目录（WebView2 UserDataFolder / persistent profile）。</summary>
    public string ProfileDir { get; set; } = "";
    public DateTimeOffset? LastLoginAt { get; set; }
    public string CostReportCompanyName { get; set; } = "";
    public string CostReportTemplatePath { get; set; } = "";
    public string CostReportSignPath { get; set; } = "";
    public string CostReportSealPath { get; set; } = "";
    public string CostReportLegalRepresentative { get; set; } = "";
    public string CostReportActorPayRatio { get; set; } = "";
    public string KuaishouPersonalAccount { get; set; } = "";
    public string KuaishouPersonalConfigPath { get; set; } = "";
    public string KuaishouEnterpriseAccount { get; set; } = "";
    public string KuaishouEnterpriseConfigPath { get; set; } = "";
    public string WorkRootDirectory { get; set; } = "";
    /// <summary>快手分账个人版工作目录。为空时沿用 <see cref="WorkRootDirectory"/>。</summary>
    public string KuaishouPersonalWorkRootDirectory { get; set; } = "";
    /// <summary>快手分账企业版工作目录。为空时沿用 <see cref="WorkRootDirectory"/>。</summary>
    public string KuaishouEnterpriseWorkRootDirectory { get; set; } = "";
    /// <summary>未设置时沿用旧归档路径，空字符串表示跟随工作目录。</summary>
    public string? KuaishouPersonalArchiveRootDirectory { get; set; }
    public string? KuaishouEnterpriseArchiveRootDirectory { get; set; }
    public string DownloadDirectory { get; set; } = "";
    public string ArchiveRootDirectory { get; set; } = "";
    public string LegacyProfileId { get; set; } = "";
    public string LegacySessionSourceRoot { get; set; } = "";
    public string WeixinAuthStatePath { get; set; } = "";
    public bool IsWeixinWorkspaceAccount { get; set; }
    public string WeixinAccountName { get; set; } = "";
    public string? WeixinNickname { get; set; }
    public DateTimeOffset? WeixinLastLoginAt { get; set; }
    public string? WeixinWorkRootDirectory { get; set; }
    public string KuaishouPersonalAuthStatePath { get; set; } = "";
    public string KuaishouEnterpriseAuthStatePath { get; set; } = "";
    /// <summary>快手分账账号类型：personal、enterprise。空表示未设置，不能生成产物或上传。</summary>
    public string KuaishouAccountEdition { get; set; } = "";
    public bool KuaishouRemovedFromWorkspace { get; set; }
    public DateTimeOffset? LegacySessionImportedAt { get; set; }

    /// <summary>运行期状态，不持久化。</summary>
    [JsonIgnore]
    public AccountStatus Status { get; set; } = AccountStatus.Offline;
}
