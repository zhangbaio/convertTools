using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using ShortDrama.Core.Models;

namespace ShortDrama.Infrastructure.Automation.Weixin.Pages;

internal static class WeixinSeriesActorForm
{
    private const int FormTimeout = 15_000;
    private const int UploadTimeout = 60_000;
    private static readonly Regex NameLabel = new("^(演员姓名|演员名称|请输入演员姓名)$");
    private static readonly Regex RoleLabel = new("^(演员角色|角色名称|饰演角色|请输入角色名称|请输入饰演角色)$");
    private static readonly Regex ProfileLabel = new("^(演员简介|演员介绍|请输入演员简介|请输入演员介绍)$");
    private static readonly Regex AddLabel = new("^(添加演员|新增演员|添加演员信息|新增演员信息)$");

    public static async Task FillAsync(IPage page, IReadOnlyList<WeixinSeriesActorInput> actors, CancellationToken ct)
    {
        if (actors.Count < 2)
            throw new InvalidOperationException("真人剧至少需要两位演员的资料。");

        var names = page.GetByPlaceholder(NameLabel).Or(page.GetByRole(AriaRole.Textbox, new() { NameRegex = NameLabel }))
            .Filter(new() { Visible = true });
        var add = page.GetByRole(AriaRole.Button, new() { NameRegex = AddLabel }).Filter(new() { Visible = true }).First;
        for (var index = 0; index < actors.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var actor = actors[index];
            var number = index + 1;
            try
            {
                if (await names.CountAsync().WaitAsync(ct) <= index && await add.CountAsync().WaitAsync(ct) > 0)
                    await add.ClickAsync(new() { Timeout = FormTimeout }).WaitAsync(ct);
                var name = names.Nth(index);
                await name.WaitForAsync(new() { Timeout = FormTimeout }).WaitAsync(ct);
                var row = name.Locator("xpath=ancestor::*[.//input[@type='file']][1]");
                if (await row.CountAsync().WaitAsync(ct) != 1 ||
                    await ActorField(row, NameLabel).CountAsync().WaitAsync(ct) != 1 ||
                    await row.Locator("input[type=file]").CountAsync().WaitAsync(ct) != 1)
                    throw new InvalidOperationException("无法确定演员行及其照片上传区。");

                await name.FillAsync(actor.Name, new() { Timeout = FormTimeout }).WaitAsync(ct);
                await ActorField(row, RoleLabel).FillAsync(actor.Role, new() { Timeout = FormTimeout }).WaitAsync(ct);
                await ActorField(row, ProfileLabel).FillAsync(actor.Profile, new() { Timeout = FormTimeout }).WaitAsync(ct);
                if (!File.Exists(actor.PhotoPath))
                    throw new InvalidOperationException("演员照片文件不存在。");

                var before = await ReadPhotoReceiptAsync(row).WaitAsync(ct);
                await row.Locator("input[type=file]").SetInputFilesAsync(actor.PhotoPath, new() { Timeout = FormTimeout }).WaitAsync(ct);
                await WaitForPhotoReceiptAsync(row, before, ct);
            }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException or InvalidOperationException)
            {
                throw new InvalidOperationException($"第 {number} 位演员填写或照片上传失败：{ex.Message}", ex);
            }
        }
    }

    private static ILocator ActorField(ILocator row, Regex label) =>
        row.GetByPlaceholder(label).Or(row.GetByRole(AriaRole.Textbox, new() { NameRegex = label }))
            .Filter(new() { Visible = true });

    private static Task<string> ReadPhotoReceiptAsync(ILocator row) => row.EvaluateAsync<string>("""
        row => {
            const images = [...row.querySelectorAll('img[src], [data-actor-photo-uploaded]')]
                .filter(node => node.getClientRects().length)
                .map(node => node.getAttribute('data-actor-photo-uploaded') || node.getAttribute('src') || '')
                .filter(source => source && !/^(blob:|data:)/.test(source));
            const success = row.innerText.split(/\r?\n/).some(line => /^(上传成功|已上传|更换照片)$/.test(line.trim()));
            return JSON.stringify([images, success]);
        }
        """);

    private static async Task WaitForPhotoReceiptAsync(ILocator row, string before, CancellationToken ct)
    {
        var timeout = Stopwatch.StartNew();
        var failed = row.GetByText(new Regex("上传失败|格式不支持|超出限制")).Filter(new() { Visible = true }).First;
        var pending = row.GetByText(new Regex("上传中|正在上传|处理中")).Filter(new() { Visible = true }).First;
        while (timeout.ElapsedMilliseconds < UploadTimeout)
        {
            ct.ThrowIfCancellationRequested();
            if (await failed.IsVisibleAsync().WaitAsync(ct))
                throw new InvalidOperationException("网页反馈照片上传失败。");
            var current = await ReadPhotoReceiptAsync(row).WaitAsync(ct);
            if (current != "[[],false]" && current != before && !await pending.IsVisibleAsync().WaitAsync(ct))
                return;
            await Task.Delay(200, ct);
        }
        throw new TimeoutException("未收到该演员照片的上传回执。");
    }
}
