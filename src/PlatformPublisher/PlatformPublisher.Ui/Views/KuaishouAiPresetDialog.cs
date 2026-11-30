using Avalonia.Controls;
using PlatformPublisher.Kuaishou.Publishing;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Views;

namespace PlatformPublisher.Desktop.Views;

internal static class KuaishouAiPresetDialog
{
    internal sealed record EditedPreset<T>(T Preset, string ApiKey);

    internal static async Task<EditedPreset<KuaishouTextPreset>?> EditTextAsync(
        Window owner, KuaishouTextPreset selected, bool create, bool readOnly, string accountKey)
    {
        var seed = new PlatformAiModelPreset(selected.Id, selected.Name, selected.Endpoint, selected.Model, selected.Timeout);
        var edited = await EditAsync(owner, seed, image: false, create, readOnly, accountKey);
        if (edited is not { } result)
            return null;
        var (preset, key) = result;
        return new(readOnly ? selected : new(preset.Id, preset.Name, preset.Endpoint, preset.Model, preset.Timeout), key);
    }

    internal static async Task<EditedPreset<KuaishouImagePreset>?> EditImageAsync(
        Window owner, KuaishouImagePreset selected, bool create, bool readOnly, string accountKey)
    {
        var seed = new PlatformAiModelPreset(selected.Id, selected.Name, selected.Endpoint, selected.Model,
            Provider: selected.Provider, Size: selected.Size, Quality: selected.Quality);
        var edited = await EditAsync(owner, seed, image: true, create, readOnly, accountKey);
        if (edited is not { } result)
            return null;
        var (preset, key) = result;
        return new(readOnly ? selected : new(preset.Id, preset.Name, preset.Endpoint, preset.Model,
            preset.Provider, preset.Size, preset.Quality), key);
    }

    private static async Task<(PlatformAiModelPreset Preset, string Key)?> EditAsync(
        Window owner, PlatformAiModelPreset preset, bool image, bool create, bool readOnly, string originalKey)
    {
        var isNew = !readOnly && (create || preset.Id.Length == 0);
        var form = new AiModelPresetForm(preset, image, readOnly, isNew);
        var key = new TextBox
        {
            Text = originalKey, PasswordChar = '●', Watermark = "留空使用匹配服务地址的快手平台 Key",
            Classes = { "configurationInput" },
        };
        var dialog = new AccountAiEditor.DetailWindow(owner, image ? "AI 图片详细配置" : "AI 文本详细配置", isNew,
            readOnly ? "共享模型参数可在系统设置的「平台配置」中修改。" : null);
        form.AddTo(dialog);
        dialog.Fields.Children.Add(AccountAiEditor.KeyRow("账号专用 API Key", key));
        dialog.Validate = () => (readOnly ? null : form.Validate()) ?? ValidateKey(key, originalKey, form.Endpoint, preset.Endpoint);
        if (!await dialog.ShowDialog<bool>(owner))
            return null;
        return (form.Build(preset, isNew ? Guid.NewGuid().ToString("N") : preset.Id), Read(key));
    }

    private static string? ValidateKey(TextBox key, string originalKey, TextBox endpoint, string originalEndpoint)
    {
        if (Read(key).Length == 0)
            return null;
        var address = KuaishouAccountAiOptions.EndpointKey(Read(endpoint));
        if (address.Length == 0)
            return "请先填写有效的 HTTP(S) 接口地址。";
        return Read(key) == originalKey && address != KuaishouAccountAiOptions.EndpointKey(originalEndpoint)
            ? "接口地址已变更，请清除旧 Key 或填写新地址的 Key。"
            : null;
    }

    private static string Read(TextBox value) => value.Text?.Trim() ?? "";
}