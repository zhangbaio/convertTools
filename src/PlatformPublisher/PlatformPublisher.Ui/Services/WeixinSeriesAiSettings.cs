using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using PlatformPublisher.Persistence;
using PlatformPublisher.Weixin.Publishing;
using ShortDrama.Core.Posters;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace PlatformPublisher.Desktop.Services;

public sealed record WeixinSeriesAiOptions
{
    public string TextPresetId { get; init; } = "";
    public string ImagePresetId { get; init; } = "";
    public Dictionary<string, string> TextKeys { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> ImageKeys { get; init; } = new(StringComparer.Ordinal);
    public string TextPrompt { get; init; } = "";
    public string DirectPosterPrompt { get; init; } = "";
    public string FixedPosterPrompt { get; init; } = "";
    public string PosterMode { get; init; } = PosterGenerationTemplates.EraseMode;
    public bool FixedTitle => PosterMode != PosterGenerationTemplates.DirectMode;

    public Dictionary<string, string> Keys(SharedAiPresetKind kind) =>
        kind == SharedAiPresetKind.Text ? TextKeys : ImageKeys;
}

public sealed class WeixinSeriesAiSettings(ISecureBlobStore blobs, IDataProtector protection, PlatformDatabase database,
    AccountJsonSettingStore accountSettings)
{
    public WeixinSeriesAiOptions Load(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return new();
        try
        {
            var value = blobs.Load(Key(accountId), accountId);
            return value is null ? new() : JsonSerializer.Deserialize<WeixinSeriesAiOptions>(protection.Unprotect(value)) ?? new();
        }
        catch (Exception ex) when (ex is Win32Exception or JsonException or CryptographicException)
        {
            throw new InvalidOperationException("视频号账号 AI 配置无法解密，请重新保存。", ex);
        }
    }

    public string? ReadProjectTitle(string accountId, string projectDirectory)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return null;
        var forms = new WeixinSeriesPresetStore(accountSettings);
        var title = forms.LoadProject(accountId, projectDirectory)?.Values.GetValueOrDefault(WeixinSeriesFields.Title);
        return !string.IsNullOrWhiteSpace(title) ? title.Trim() :
            forms.LoadAccountForm(accountId).GetValueOrDefault(WeixinSeriesFields.Title)?.Trim();
    }

    public void SaveAccountConfiguration(string accountId, WeixinSeriesAiOptions options, Dictionary<string, string> form)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var payload = protection.Protect(JsonSerializer.SerializeToUtf8Bytes(options));
        PlatformDatabaseInitializer.EnsureMainDatabase(database);
        database.WriteGate.Wait();
        try
        {
            using var connection = database.Open();
            using var transaction = connection.BeginTransaction();
            SecureBlobStore.SaveInTransaction(transaction, Key(accountId), accountId, payload);
            WeixinSeriesPresetStore.SaveAccountFormInTransaction(transaction, accountId, form);
            transaction.Commit();
        }
        finally
        {
            database.WriteGate.Release();
        }
    }

    public static ClientSettings ApplyText(ClientSettings defaults, WeixinSeriesAiOptions options)
    {
        var settings = defaults.Clone();
        SharedAiPresetStore.ApplyText(settings, options.TextPresetId);
        if (options.TextKeys.TryGetValue(EndpointKey(settings.AiTextEndpoint), out var key))
            settings.AiTextApiKey = key;
        return settings;
    }

    public static ClientSettings ApplyImage(ClientSettings defaults, WeixinSeriesAiOptions options)
    {
        var settings = defaults.Clone();
        SharedAiPresetStore.ApplyImage(settings, options.ImagePresetId);
        settings.PosterMode = options.FixedTitle ? PosterGenerationTemplates.EraseMode : PosterGenerationTemplates.DirectMode;
        settings.DoubaoImageRatio = "3:4";
        if (PosterImageConfigHelper.IsOpenAiImageProvider(settings.ImageProvider))
        {
            if (options.ImageKeys.TryGetValue(EndpointKey(ImageEndpoint(settings)), out var key))
                settings.OfoxImage2ApiKey = key;
        }
        else if (options.ImageKeys.TryGetValue(EndpointKey(settings.ImageModelEndpoint), out var key))
        {
            settings.ImageModelApiKey = key;
        }
        return settings;
    }

    public static string ImageEndpoint(ClientSettings settings) =>
        PosterImageConfigHelper.IsOpenAiImageProvider(settings.ImageProvider)
            ? (string.IsNullOrWhiteSpace(settings.OfoxImage2Endpoint) ? "https://api.ofox.ai/v1" : settings.OfoxImage2Endpoint)
            : settings.ImageModelEndpoint;

    public static string EndpointKey(string endpoint) =>
        Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && uri.Query.Length == 0
            ? uri.AbsoluteUri.TrimEnd('/') : "";

    private static string Key(string accountId) => $"weixin.series-ai.account.{accountId}";
}
