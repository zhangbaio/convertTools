using System.Net;
using PlatformPublisher.Common.Models;

namespace PlatformPublisher.Kuaishou.Publishing;

public static class KuaishouCookieExport
{
    public static async Task<string> ReadAsync(PublishJob job, KuaishouOperatorPortal portal, CancellationToken ct)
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
            return session.GetOperatorCookieHeader(portal);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("快手登录态核验超时，请稍后重试。");
        }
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
