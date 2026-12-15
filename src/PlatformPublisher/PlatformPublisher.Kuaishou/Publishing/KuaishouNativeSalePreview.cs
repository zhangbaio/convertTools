using System.Globalization;
using Microsoft.Playwright;

namespace PlatformPublisher.Kuaishou.Publishing;

internal static class KuaishouNativeSalePreview
{
    internal static async Task FillAsync(IPage page, long id, KuaishouNativeSaleDraft sale, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await page.GotoAsync($"{KuaishouNativeDraftClient.EntryUrl}/create/sale-info?seriesId={id}&scene=default",
            new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });

        var form = page.Locator("form").Filter(new() { Has = page.GetByPlaceholder("默认版本", new() { Exact = true }) });
        var name = form.GetByPlaceholder("默认版本", new() { Exact = true });
        await FillAndVerifyAsync(name, sale.VersionName);
        var iap = sale.SaleType != 3;
        await form.GetByText(iap ? "付费解锁（IAP）" : "看广告解锁（IAA）", new() { Exact = true }).ClickAsync();
        await FillAndVerifyAsync(Field(form, iap ? "起始付费剧集" : "起始看广剧集", "输入集数"),
            sale.UnlockStart.ToString(CultureInfo.InvariantCulture));
        if (iap)
        {
            await form.GetByText(sale.SaleType == 2 ? "单集+全剧解锁" : "全剧解锁", new() { Exact = true }).ClickAsync();
            await FillAndVerifyAsync(Field(form, "全剧价格", "请输入"), Yuan(sale.SeriesPriceCents), numeric: true);
            if (sale.SaleType == 2)
                await FillAndVerifyAsync(Field(form, "单集价格", "请输入"), Yuan(sale.EpisodePriceCents), numeric: true);
        }
        else
        {
            await FillAndVerifyAsync(Field(form, "观看1次广告解锁", "输入集数"),
                sale.AdUnlockCount.ToString(CultureInfo.InvariantCulture));
        }

        await form.GetByText("分账", new() { Exact = true }).ClickAsync();
        await form.GetByRole(AriaRole.Button, new() { Name = "提交审核", Exact = true }).WaitForAsync();
    }

    private static ILocator Field(ILocator form, string label, string placeholder) =>
        form.GetByText(label, new() { Exact = true }).Locator("..")
            .GetByPlaceholder(placeholder, new() { Exact = true });

    private static async Task FillAndVerifyAsync(ILocator field, string value, bool numeric = false)
    {
        await field.FillAsync(value);
        await field.PressAsync("Tab");
        var actual = await field.InputValueAsync();
        if (!string.Equals(actual, value, StringComparison.Ordinal) &&
            (!numeric || !decimal.TryParse(actual, CultureInfo.InvariantCulture, out var parsed) ||
                parsed != decimal.Parse(value, CultureInfo.InvariantCulture)))
            throw new InvalidOperationException("新版售卖页面未能保留预填值，请核对账户的售卖选项和剧集范围。");
    }

    private static string Yuan(int cents) => (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture);
}
