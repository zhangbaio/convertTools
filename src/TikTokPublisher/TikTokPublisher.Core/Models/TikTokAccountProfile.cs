using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using TikTokPublisher.Core.Models;

namespace TikTokPublisher.Core.Models;

/// <summary>
/// TikTok 发布账号档案。字段对齐 Python <c>account_profiles.py</c> 的核心子集；
/// 每个账号独立 WebView2 会话目录 + 可选 Playwright storage_state 文件。
/// </summary>
public sealed class TikTokAccountProfile
{
    public const int DefaultAiScriptOutlineEpisodeCount = 5;
    public const int DefaultEpisodeScriptEpisodeCount = 5;
    public const int DefaultRoleVectorCharacterCount = 3;
    public const int DefaultRoleVectorMinimumCharacterCount = 3;
    public const int DefaultMinimumEpisodeCount = 30;
    public const int MaxMinimumEpisodeCount = 9999;
    public const int DefaultMaximumEpisodeCount = 300;
    public const int MaxMaximumEpisodeCount = 9999;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";

    // 登录 / 会话
    public string TiktokAccountNickname { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TiktokImportedCompanyName { get; set; }
    public string TiktokLoginEmail { get; set; } = "";
    private string _legacyLoginPassword = "";

    [JsonIgnore]
    public string TiktokLoginPassword
    {
        get => TiktokProtectedLoginPassword is { Length: > 0 } encrypted
            ? ReadProtectedLoginPassword(encrypted) : _legacyLoginPassword;
        set
        {
            if (TiktokProtectedLoginPassword is not null)
                SetProtectedLoginPassword(value);
            else
                _legacyLoginPassword = value ?? "";
        }
    }

    [JsonPropertyName("tiktokLoginPassword")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyLoginPassword
    {
        get => TiktokProtectedLoginPassword is null ? _legacyLoginPassword : null;
        set => _legacyLoginPassword = value ?? "";
    }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TiktokProtectedLoginPassword { get; set; }

    internal void SetProtectedLoginPassword(string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            TiktokProtectedLoginPassword = "";
            _legacyLoginPassword = "";
            return;
        }
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("批量账号密码保护需要 Windows。");
        var bytes = Encoding.UTF8.GetBytes(password);
        try
        {
            TiktokProtectedLoginPassword = Convert.ToBase64String(
                ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            _legacyLoginPassword = "";
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string ReadProtectedLoginPassword(string encrypted)
    {
        if (!OperatingSystem.IsWindows()) return "";
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return ""; }
    }
    public string TiktokLastLoginEmail { get; set; } = "";
    public string TiktokLastLoginAt { get; set; } = "";
    public string TiktokStorageStatePath { get; set; } = "";
    public string TiktokLoginBrowserMode { get; set; } = "embedded"; // embedded | cdp
    public string TiktokExternalBrowserCdpEndpoint { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TiktokFingerprintBrowserCdpEndpoint
    {
        get => null;
        set => SetExternalBrowserCdpEndpointIfMissing(value);
    }

    [JsonPropertyName("tiktok_fingerprint_browser_cdp_endpoint")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TiktokLegacyExternalBrowserCdpEndpoint
    {
        get => null;
        set => SetExternalBrowserCdpEndpointIfMissing(value);
    }
    public string TiktokSeriesUrl { get; set; } = TikTokUrls.DefaultSeriesDraftUrl;

    // 工作目录（与 Python last_workspace / tiktok_upload_profile_path 对齐）
    public string LastWorkspace { get; set; } = "";
    public string LastDownloadWorkspace { get; set; } = "";
    public string TiktokUploadProfilePath { get; set; } = "";
    /// <summary>账号独立归档根目录；留空时默认使用上传工作目录下的 archive。</summary>
    public string TiktokArchiveRootDir { get; set; } = "";
    /// <summary>旧全局归档目录是否已迁移为账号级配置。</summary>
    public bool TiktokArchiveRootConfigMigrated { get; set; }

    // 代理
    public bool TiktokProxyEnabled { get; set; }
    public string TiktokProxyType { get; set; } = "http";
    public string TiktokProxyHost { get; set; } = "";
    public int TiktokProxyPort { get; set; }
    public string TiktokProxyUsername { get; set; } = "";
    public string TiktokProxyPassword { get; set; } = "";
    public string TiktokProxyLabel { get; set; } = "";
    public string TiktokStaticIpNote { get; set; } = "";

    // 兼容旧版账号配置。当前队列统一使用系统提交动作。
    public bool TiktokSubmitEnabled { get; set; } = true;
    public string TiktokSubmitAction { get; set; } = "submit"; // none | submit | save
    /// <summary>上传剧集使用的浏览器：embedded=内置 WebView2；playwright=程序自动启动的外部浏览器。</summary>
    public string TiktokUploadBrowserMode { get; set; } = "playwright"; // embedded | playwright
    /// <summary>playwright 模式：程序自动启动的外部浏览器是否无头运行（false=有头可见窗口）。</summary>
    public bool TiktokPlaywrightUploadHeadless { get; set; } = true;
    public string TiktokContractId { get; set; } = "";
    public string TiktokContractIdMode { get; set; } = "manual";
    public bool TiktokPaidEnabled { get; set; }
    public bool TiktokPaidRatioEnabled { get; set; }
    public double TiktokPaidRatioPercent { get; set; } = 20.0;
    public int TiktokProjectConcurrency { get; set; } = 4;
    // 发布表单扩展（对齐 Python account_profiles 字段）
    public bool TiktokAnchorPromotionEnabled { get; set; } = true;
    /// <summary>开启后只发布勾选的账号；关闭时仍默认全选。</summary>
    public bool TiktokCustomPublishAccountsEnabled { get; set; }
    /// <summary>从剧集表单拉取的已创建发布账号，按国家分组。</summary>
    public string TiktokPublishAccountCatalogJson { get; set; } = "";
    /// <summary>已选发布账号键，格式为「国家 + 分隔符 + 显示名」。</summary>
    public List<string> TiktokSelectedPublishAccountKeys { get; set; } = [];
    public string TiktokTargetAudienceMode { get; set; } = "ai_recommend";
    // 兼容旧版账号配置。当前发布题材数量取系统默认值。
    public int TiktokGenreCount { get; set; } = 3;
    public const string DramaMarketLocal = "local";
    public const string DramaMarketOverseas = "overseas";

    /// <summary>剧集类型：local=本土剧；overseas=海外剧。未保存过的账号按本土剧。</summary>
    public string TiktokDramaMarket { get; set; } = DramaMarketLocal;

    public bool TiktokLocalDramaEnglishPublishText { get; set; }

    public bool UsesEnglishPublishText() =>
        TiktokLocalDramaEnglishPublishText && NormalizeDramaMarket(TiktokDramaMarket) == DramaMarketLocal;

    /// <summary>API 站点固定为国内站，界面不再提供切换。</summary>
    public string TiktokApiSite
    {
        get => TikTokApiSites.Domestic;
        set { }
    }

    public static string NormalizeDramaMarket(string? value) =>
        string.Equals((value ?? "").Trim(), DramaMarketOverseas, StringComparison.OrdinalIgnoreCase)
            ? DramaMarketOverseas
            : DramaMarketLocal;

    /// <summary>海外剧的标题和简介跟随导入短剧的语言。</summary>
    public static bool RewriteFollowsImportedLanguage(string? dramaMarket) =>
        NormalizeDramaMarket(dramaMarket) == DramaMarketOverseas;

    /// <summary>「AI识别语言」保留为 auto，上传前再识别。没选过源语言时，海外剧为英语，本土剧为中文。</summary>
    public static string NormalizeStoredSourceLanguage(string? language, string? dramaMarket)
    {
        var text = (language ?? "").Trim();
        if (text.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return "auto";
        if (text.Length == 0)
            return RewriteFollowsImportedLanguage(dramaMarket) ? "en" : "zh";
        return text;
    }

    public string TiktokSourceLanguage { get; set; } = "zh";
    // 保留旧账号配置和备份的读取兼容，发布使用系统默认值。
    public bool TiktokIsAiDrama { get; set; } = true;
    public string TiktokContentCreationType { get; set; } = "original";
    public bool TiktokIsOriginalRightsHolder { get; set; } = true;
    public string TiktokContentOriginalityType { get; set; } = "original";
    public List<string> TiktokCopyrightMaterialTypes { get; set; } =
    [
        "production_agreement",
    ];
    /// <summary>选择 AI 生成截图材料时，是否同时上传项目的 AI 剧本大纲 PDF。</summary>
    public bool TiktokUploadAiScriptOutlineWithScreenshots { get; set; }
    /// <summary>选择原始文件信息材料时，是否同时上传生成的角色矢量图。</summary>
    public bool TiktokUploadSourceInfoRoleVector { get; set; }
    /// <summary>选择原始文件信息材料时，是否同时上传角色场景素材截图。</summary>
    public bool TiktokUploadSourceInfoRoleSceneScreenshot { get; set; }
    public string TiktokCopyrightMaterialFilePath { get; set; } = "";
    /// <summary>证明材料抬头中的版权公司名称（“致【...】”）。</summary>
    public string TiktokProofCopyrightCompanyName { get; set; } = "";
    /// <summary>证明材料正文及声明人位置使用的本公司名称。</summary>
    public string TiktokProofDeclarantCompanyName { get; set; } = "";
    /// <summary>可信时间戳认证证书中的申请人；留空时使用本公司/声明人。</summary>
    public string TiktokTimestampApplicantName { get; set; } = "";
    /// <summary>AI 剧本大纲生成集数；旧账号未配置时默认 15 集。</summary>
    public int TiktokAiScriptOutlineEpisodeCount { get; set; } = DefaultAiScriptOutlineEpisodeCount;
    /// <summary>分集剧本 PDF 生成集数；旧账号未配置时默认 5 集。</summary>
    public int TiktokEpisodeScriptEpisodeCount { get; set; } = DefaultEpisodeScriptEpisodeCount;
    /// <summary>角色矢量图目标人物数；支持 2–6。</summary>
    public int TiktokRoleVectorCharacterCount { get; set; } = DefaultRoleVectorCharacterCount;
    /// <summary>目标人数无法满足时允许成功生成的最低人物数；支持 2–目标人数。</summary>
    public int TiktokRoleVectorMinimumCharacterCount { get; set; } = DefaultRoleVectorMinimumCharacterCount;
    /// <summary>与本公司名称匹配的印章图片；留空时仅允许保留模板固定公司的印章。</summary>
    public string TiktokProofSealPath { get; set; } = "";
    /// <summary>兼容旧版账号数据。权利声明使用系统模板。</summary>
    public string TiktokProofTemplateDocxPath { get; set; } = "";
    /// <summary>证明材料内置模板语言。界面不再提供选择，固定为中文。</summary>
    public string TiktokProofTemplateLanguage { get; set; } = "zh";
    /// <summary>旧全局证明材料配置是否已迁移为账号级配置。</summary>
    public bool TiktokProofAccountConfigMigrated { get; set; }

    /// <summary>旧代码兼容别名；新代码请使用 <see cref="TiktokProofCopyrightCompanyName"/>。</summary>
    [JsonIgnore]
    public string TiktokProofSubjectCompanyName
    {
        get => TiktokProofCopyrightCompanyName;
        set => TiktokProofCopyrightCompanyName = value ?? "";
    }

    /// <summary>兼容旧 accounts.json 的 tiktokProofSubjectCompanyName，只读取、不再写出。</summary>
    [JsonPropertyName("tiktokProofSubjectCompanyName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TiktokProofLegacySubjectCompanyName
    {
        get => null;
        set
        {
            if (string.IsNullOrWhiteSpace(TiktokProofCopyrightCompanyName))
                TiktokProofCopyrightCompanyName = value ?? "";
        }
    }
    public bool TiktokAiRewriteSynopsis { get; set; } = true;
    /// <summary>开启后，标题和简介按导入短剧的语言生成，不再固定写成中文。</summary>
    public bool TiktokRewriteFollowsSourceLanguage { get; set; }
    public string TiktokAiNewTitleRandomness { get; set; } = ClientSettingsDefaults.AiNewTitleRandomness;
    public string TiktokAiSynopsisRandomness { get; set; } = ClientSettingsDefaults.AiNewTitleRandomness;
    public string TiktokPublishMode { get; set; } = "auto_after_review";
    public bool TiktokConsignmentEnabled { get; set; } = true;
    public bool TiktokZeroCostAdsEnabled { get; set; }
    public double TiktokDayZeroRoi { get; set; } = 1.05;
    public int TiktokProfilePreviewEpisodes { get; set; } = 3;
    public int TiktokFreePreviewEpisodes { get; set; } = 3;
    public string TiktokExpectedFullPriceMode { get; set; } = "manual";
    public int TiktokExpectedFullPriceOptionIndex { get; set; } = 1;
    public const string DefaultExpectedPriceUsd = "0.3";
    public string TiktokExpectedFullPriceValue { get; set; } = DefaultExpectedPriceUsd;
    public string TiktokExpectedFullPriceLabel { get; set; } = "";
    public string TiktokExpectedFullPriceOptionsJson { get; set; } = "";
    public int TiktokUploadStallSeconds { get; set; } = 180;
    public string TiktokUploadStrategy { get; set; } = "api";
    /// <summary>网页上传时的正片投递：classic 一次传完，batch 按批重传。接口上传不使用。</summary>
    public string TiktokPlaywrightVideoDelivery { get; set; } = "classic";
    public int TiktokUploadBatchSize { get; set; } = 3;
    public int TiktokUploadBatchStallSeconds { get; set; } = 75;
    public int TiktokUploadBatchMaxRetries { get; set; } = 3;
    public int TiktokUploadApiConcurrency { get; set; } = 3;
    /// <summary>已停用。旧账号里的值保留，发布时不再使用。</summary>
    public bool TiktokUploadApiFallbackToBatch { get; set; }
    public string TiktokExcelReportPath { get; set; } = "";
    public List<string>? TiktokQueueEnabledSteps { get; set; }
    public bool? TiktokQueueAutoArchiveAfterUpload { get; set; }
    public bool? TiktokQueueSyncManagementAfterUpload { get; set; }
    public int TiktokMinimumEpisodeCount { get; set; } = DefaultMinimumEpisodeCount;
    public int TiktokMaximumEpisodeCount { get; set; } = DefaultMaximumEpisodeCount;
    public bool ManagementDedupEnabled { get; set; }
    public string ManagementDedupScope { get; set; } = "tiktok_username";

    public TikTokAccountAiOptions? AiOptions { get; set; }

    public TikTokProjectImageOptions? ProjectImageOptions { get; set; }

    /// <summary>仅用于读取旧版模板绑定。</summary>
    public string VideoDedupTemplateId { get; set; } = "";

    /// <summary>此账号单独保存的视频去重配置。</summary>
    public VideoDedupPreset? VideoDedupPreset { get; set; }

    /// <summary>WebView2 UserDataFolder（每账号独立浏览器会话）。</summary>
    public string ProfileDir { get; set; } = "";

    /// <summary>运行期状态，不持久化。</summary>
    [JsonIgnore]
    public AccountStatus Status { get; set; } = AccountStatus.Offline;

    public string DisplayName =>
        FirstNonEmpty(TiktokAccountNickname, ResolveTikTokAccountName(), Name, Id);

    public string ResolveTikTokAccountName() =>
        FirstNonEmpty(TiktokLoginEmail, TiktokLastLoginEmail);

    public string ResolveWorkspacePath()
    {
        foreach (var candidate in new[] { TiktokUploadProfilePath, LastWorkspace })
        {
            var path = (candidate ?? "").Trim();
            if (string.IsNullOrEmpty(path)) continue;
            try
            {
                var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
                if (Directory.Exists(full)) return full;
            }
            catch
            {
                // 忽略非法路径
            }
        }
        return "";
    }

    public string ResolveArchiveRootPath(string? workspacePath = null)
    {
        var configured = (TiktokArchiveRootDir ?? "").Trim();
        if (configured.Length > 0)
        {
            try
            {
                return Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured));
            }
            catch
            {
                return "";
            }
        }

        var workspace = (workspacePath ?? "").Trim();
        if (workspace.Length == 0)
            workspace = ResolveWorkspacePath();
        if (workspace.Length == 0)
            return "";

        try
        {
            return Path.Combine(
                Path.GetFullPath(Environment.ExpandEnvironmentVariables(workspace)),
                "archive");
        }
        catch
        {
            return "";
        }
    }

    public static int NormalizeMinimumEpisodeCount(int value)
    {
        if (value <= 0)
            return DefaultMinimumEpisodeCount;
        return Math.Clamp(value, 1, MaxMinimumEpisodeCount);
    }

    public static int NormalizeMaximumEpisodeCount(int value)
    {
        if (value <= 0)
            return DefaultMaximumEpisodeCount;
        return Math.Clamp(value, 1, MaxMaximumEpisodeCount);
    }

    public static (int Minimum, int Maximum) NormalizeEpisodeCountBounds(int minimum, int maximum)
    {
        var normalizedMinimum = NormalizeMinimumEpisodeCount(minimum);
        var normalizedMaximum = NormalizeMaximumEpisodeCount(maximum);
        if (normalizedMaximum < normalizedMinimum)
            normalizedMaximum = normalizedMinimum;
        return (normalizedMinimum, normalizedMaximum);
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            var text = (value ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }

        return "";
    }

    private void SetExternalBrowserCdpEndpointIfMissing(string? value)
    {
        var text = (value ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(TiktokExternalBrowserCdpEndpoint))
            TiktokExternalBrowserCdpEndpoint = text;
    }
}

public static class TikTokUrls
{
    public const string DefaultLoginUrl = "https://www.tiktokdramacenter.com/login";
    public const string DefaultSeriesDraftUrl = "https://www.tiktokdramacenter.com/series/draft";
    public const string DefaultSeriesListUrl = "https://www.tiktokdramacenter.com/series/list";
    public const string ContentPerformanceUrl = "https://www.tiktokdramacenter.com/analytics/content-performance";
}

/// <summary>
/// 国内站走 tiktokdramacenter.com，点播和对象存储用同域 vod、tos。
/// 国际站走 drama.tiktok.com，视频申请走 vod-upload-sg，图片走 imagex-upload-sg。
/// </summary>
public static class TikTokApiSites
{
    public const string Domestic = "domestic";
    public const string International = "international";
    public const string DomesticOrigin = "https://www.tiktokdramacenter.com";
    public const string InternationalOrigin = "https://drama.tiktok.com";

    public static string Normalize(string? value) =>
        string.Equals((value ?? "").Trim(), International, StringComparison.OrdinalIgnoreCase)
            ? International
            : Domestic;

    public static bool IsInternational(string? value) => Normalize(value) == International;

    public static string Origin(string? site) =>
        IsInternational(site) ? InternationalOrigin : DomesticOrigin;

    public static string LoginUrl(string? site) => Origin(site) + "/login";

    public static string SeriesDraftUrl(string? site) => Origin(site) + "/series/draft";

    public static string SeriesListUrl(string? site) => Origin(site) + "/series/list";

    public static string ContentPerformanceUrl(string? site) => Origin(site) + "/analytics/content-performance";

    public static string SeriesDraftUrl(string? site, string seriesId) =>
        Origin(site) + "/series/draft/" + seriesId.Trim();

    public static string VideoApplyBase(string? site) =>
        IsInternational(site) ? "https://vod-upload-sg.tiktok.com" : "https://vod.tiktokdramacenter.com";

    public static string VideoObjectFallback(string? site) =>
        IsInternational(site) ? "https://vod-upload-sg.tiktok.com" : "https://tos.tiktokdramacenter.com";

    public static string ImageApplyBase(string? site) =>
        IsInternational(site) ? "https://imagex-upload-sg.tiktok.com" : "https://vod.tiktokdramacenter.com";

    public static string ImageObjectFallback(string? site) =>
        IsInternational(site) ? "https://imagex-upload-sg.tiktok.com" : "https://imagex.tiktokdramacenter.com";

    public static string Resolve(string? site, string? pageUrl) =>
        string.IsNullOrWhiteSpace(site)
            ? IsInternationalHost(pageUrl) ? International : Domestic
            : Normalize(site);

    public static string ServiceBase(string? site, string prefix) =>
        IsInternational(site)
            ? prefix.Equals("imagex", StringComparison.OrdinalIgnoreCase)
                ? ImageApplyBase(site)
                : VideoApplyBase(site)
            : $"https://{prefix}.tiktokdramacenter.com";

    public static bool IsInternationalHost(string? url) =>
        HostEndsWith(url, "drama.tiktok.com");

    public static bool IsDomesticHost(string? url) =>
        HostEndsWith(url, "tiktokdramacenter.com");

    public static bool IsConsoleHost(string? url) =>
        IsDomesticHost(url) || IsInternationalHost(url);

    public static bool IsLoginUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        return IsConsoleHost(url) &&
               uri.AbsolutePath.Contains("/login", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsLoggedInUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        return IsConsoleHost(url) &&
               !uri.AbsolutePath.Contains("/login", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>已知站点的地址换成所选站点，路径保留。其他地址原样返回。</summary>
    public static string AlignConsoleUrl(string? url, string? site)
    {
        var text = (url ?? "").Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || !IsConsoleHost(text))
            return string.IsNullOrWhiteSpace(text) ? SeriesDraftUrl(site) : text;
        return Origin(site) + uri.AbsolutePath + uri.Query;
    }

    private static bool HostEndsWith(string? url, string host)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        return uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase) ||
               uri.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase);
    }
}
