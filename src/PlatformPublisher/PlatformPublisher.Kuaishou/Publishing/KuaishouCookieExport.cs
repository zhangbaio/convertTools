using System.Net;
using PlatformPublisher.Common.Models;

namespace PlatformPublisher.Kuaishou.Publishing;

public static class KuaishouCookieExport
{
    /// <param name="Cookie">单行 Cookie。</param>
    /// <param name="PassToken">登录态里是否有 passToken；为 true 且要求包含时，Cookie 末尾已附上 passToken。</param>
    /// <param name="UserAgent">本机请求快手时使用的浏览器 User-Agent，导入时一并填写可保持同一浏览器身份。</param>
    public sealed record Result(string Cookie, bool PassToken, string UserAgent = "");

    public static async Task<Result> ReadAsync(PublishJob job, KuaishouOperatorPortal portal, bool includePassToken,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(job.AccountId) ||
            job.Platform is not (PublishPlatform.KuaishouPersonalRevenue or PublishPlatform.KuaishouEnterpriseRevenue))
            throw new InvalidOperationException("请先选择一个快手账号。");

        var config = KuaishouPersonalConfig.Load(job);
        if (string.IsNullOrWhiteSpace(config.KuaishouNickname))
            config.KuaishouNickname = job.AccountName;

        var native = portal == KuaishouOperatorPortal.Native;
        using var session = KuaishouApiSession.Open(config.SessionAuthStatePath, native ? KuaishouNativeDraftClient.EntryUrl : null);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            await VerifyAsync(session, config, job.Platform, portal, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return Compose(session.GetOperatorCookieHeader(portal), session.GetPassToken(), includePassToken) with
            {
                UserAgent = KuaishouBrowserIdentity.ForStateFile(config.SessionAuthStatePath).UserAgent,
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("快手登录态核验超时，请稍后重试。");
        }
    }

    internal static Result Compose(string header, string? passToken, bool includePassToken)
    {
        if (string.IsNullOrEmpty(passToken) || passToken.Any(char.IsControl) || passToken.Contains(';'))
            return new(header, false);
        return new(includePassToken ? $"{header}; passToken={passToken}" : header, true);
    }

    internal static async Task VerifyAsync(IKuaishouKdjGateway session, KuaishouPersonalConfig config,
        PublishPlatform platform, KuaishouOperatorPortal portal, CancellationToken ct)
    {
        if (portal == KuaishouOperatorPortal.Native)
        {
            await new KuaishouNativeDraftClient(session).CheckAccountAsync(config, platform, ct);
            return;
        }

        var expected = KuaishouOperatorIdentity.FromConfiguration(config.KuaishouId, config.KuaishouNickname);
        var identity = KuaishouOperatorIdentity.Parse(await session.GetAsync(KuaishouApiSession.OperatorIdentityUrl, ct));
        if (identity is null || !identity.Matches(expected))
            throw new InvalidOperationException("无法核对旧平台的账号，请检查发布配置或扫码登录当前账号。");
        await new KuaishouShelfApiClient().ListOfflinePageAsync(session, 1, 1, ct);
    }

    internal static string GetHeader(CookieContainer cookies, KuaishouOperatorPortal portal)
    {
        var target = portal switch
        {
            KuaishouOperatorPortal.Legacy => KuaishouShelfApi.ListUrl,
            KuaishouOperatorPortal.Native => KuaishouApiSession.Origin + KuaishouNativeDraftClient.ListPath,
            _ => throw new ArgumentOutOfRangeException(nameof(portal)),
        };
        var header = cookies.GetCookieHeader(new Uri(target));
        if (string.IsNullOrWhiteSpace(header) || header.Any(char.IsControl))
            throw new InvalidOperationException("当前平台没有可用的登录 Cookie，请扫码登录。");
        return header;
    }
}
