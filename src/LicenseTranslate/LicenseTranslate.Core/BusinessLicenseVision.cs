using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace LicenseTranslate.Core;

public static class BusinessLicenseVision
{
    public static async Task<BusinessLicenseDraft> ReadAsync(
        string imagePath,
        BusinessLicenseTranslationOptions options,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
            throw new InvalidOperationException(BusinessLicenseAiTranslator.MissingApiKeyMessage);

        if (new FileInfo(imagePath).Length > BusinessLicenseImage.MaxBytes)
            throw new InvalidOperationException("执照图片超过 10 MB。");
        var bytes = await File.ReadAllBytesAsync(imagePath, cancellationToken);
        if (bytes.Length > BusinessLicenseImage.MaxBytes)
            throw new InvalidOperationException("执照图片超过 10 MB。");
        using var original = BusinessLicenseImage.Decode(bytes, out var format, out var origin);
        using var oriented = origin == SKEncodedOrigin.TopLeft ? null : BusinessLicenseImage.Orient(original, origin);
        var image = oriented ?? original;
        if (oriented is not null || format is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png))
        {
            format = SKEncodedImageFormat.Jpeg;
            bytes = BusinessLicenseImage.Encode(image, format);
            if (bytes.Length > BusinessLicenseImage.MaxBytes)
                throw new InvalidOperationException("转正后的执照图片超过 10 MB。");
        }
        var mediaType = format == SKEncodedImageFormat.Png ? "image/png" : "image/jpeg";

        using var client = options.Handler is null ? new HttpClient() : new HttpClient(options.Handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(120);
        var data = await RequestAsync(client, options, Prompt, mediaType, bytes, cancellationToken);
        var draft = Parse(imagePath, data);
        draft.CreditReview = await ReviewCreditAsync(client, options, image, data, draft.CreditCode, cancellationToken);
        draft.CreditCode = draft.CreditReview.PreferredCode;
        return draft;
    }

    private static async Task<BusinessLicenseCreditReview> ReviewCreditAsync(
        HttpClient client, BusinessLicenseTranslationOptions options, SKBitmap image, JsonObject data, string full,
        CancellationToken cancellationToken)
    {
        var review = new BusinessLicenseCreditReview(full, "");
        if (data["creditBounds"] is not JsonArray bounds || bounds.Count != 4 ||
            data["creditRotation"] is not JsonValue angle || !angle.TryGetValue<int>(out var rotation) ||
            rotation is not (0 or 90 or 180 or 270)) return review;
        var values = new int[4];
        for (var i = 0; i < values.Length; i++)
        {
            if (bounds[i] is not JsonValue coordinate || !coordinate.TryGetValue(out values[i]) || values[i] is < 0 or > 1000)
                return review;
        }
        if (values[0] >= values[2] || values[1] >= values[3]) return review;
        var left = values[0] * image.Width / 1000;
        var top = values[1] * image.Height / 1000;
        var width = (values[2] * image.Width + 999) / 1000 - left;
        var height = (values[3] * image.Height + 999) / 1000 - top;
        if (width < 4 || height < 4 || (long)width * height > (long)image.Width * image.Height / 3) return review;
        cancellationToken.ThrowIfCancellationRequested();
        using var crop = BusinessLicenseImage.Crop(image, SKRect.Create(left, top, width, height), rotation);
        var local = BusinessLicenseImage.Encode(crop, SKEncodedImageFormat.Png);
        if (local.Length > BusinessLicenseImage.MaxBytes) return review;
        try
        {
            using var localTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            localTimeout.CancelAfter(TimeSpan.FromSeconds(20));
            var second = await RequestAsync(client, options, CreditPrompt, "image/png", local, localTimeout.Token,
                BusinessLicenseImage.ContrastPreview(crop));
            if (second["creditCode"] is JsonValue code && code.TryGetValue<string>(out var value) && value.Length <= 64)
                review = review with { Detail = BusinessLicenseCreditCode.Normalize(value) };
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            error is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            // Keep the other recognized fields and let the operator verify the identifier.
        }
        return review;
    }

    private static async Task<JsonObject> RequestAsync(HttpClient client, BusinessLicenseTranslationOptions options,
        string prompt, string mediaType, byte[] bytes, CancellationToken cancellationToken, byte[]? contrast = null)
    {
        var dataUri = $"data:{mediaType};base64," + Convert.ToBase64String(bytes);
        var content = new List<object>
        {
            new { type = "text", text = "请按定义读取图片。若有第二张图，它是同一区域提高对比度后的辅助图，仍以第一张原图为准。" },
            new { type = "image_url", image_url = new { url = dataUri, detail = "high" } }
        };
        if (contrast is not null)
            content.Add(new { type = "image_url", image_url = new { url = "data:image/png;base64," + Convert.ToBase64String(contrast), detail = "high" } });
        var payload = JsonSerializer.Serialize(new
        {
            model = string.IsNullOrWhiteSpace(options.Model) ? "doubao-seed-2-1-lite-260915" : options.Model,
            temperature = 0,
            thinking = new { type = "disabled" },
            max_tokens = 4096,
            messages = new object[]
            {
                new { role = "system", content = prompt },
                new
                {
                    role = "user",
                    content,
                },
            },
        });
        var baseUrl = string.IsNullOrWhiteSpace(options.BaseUrl)
            ? "https://ark.cn-beijing.volces.com/api/v3"
            : options.BaseUrl.TrimEnd('/');
        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"执照识别失败：{(int)response.StatusCode} {Trim(body)}");
        var result = JsonDocument.Parse(body).RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
        return JsonNode.Parse(BusinessLicenseAiTranslator.ExtractJson(result))?.AsObject()
            ?? throw new InvalidOperationException("执照识别没有返回 JSON。");
    }

    private static BusinessLicenseDraft Parse(string imagePath, JsonObject node)
    {
        string Read(string name) => node[name]?.GetValue<string>()?.Trim() ?? "";
        var type = Read("type");
        var individual = type.Contains("个体", StringComparison.Ordinal);
        var edition = Read("edition") switch
        {
            "original" => BusinessLicenseEdition.Original,
            "duplicate" => BusinessLicenseEdition.Duplicate,
            _ => BusinessLicenseEdition.Unknown,
        };
        return new BusinessLicenseDraft
        {
            SourcePath = imagePath,
            Kind = individual ? "个体工商户" : "公司",
            Edition = edition,
            DuplicateNo = edition == BusinessLicenseEdition.Duplicate
                ? BusinessLicenseDraft.NormalizeDuplicateNumber(Read("duplicateNo")) : "",
            CreditCode = BusinessLicenseCreditCode.Normalize(Read("creditCode")),
            Name = Read("name"),
            Type = type,
            PersonRole = individual ? "经营者" : "法定代表人",
            PersonName = Read("personName"),
            ExtraLabel = individual ? "组成形式" : "注册资本",
            ExtraValue = Read("capital"),
            DateLabel = individual ? "注册日期" : "成立日期",
            DateValue = Read("establishDate"),
            AddressLabel = individual ? "经营场所" : "住所",
            Address = Read("address"),
            Scope = Read("scope"),
            Authority = Read("authority"),
            IssueDate = Read("issueDate"),
        };
    }

    private static string Trim(string text) => text.Length <= 240 ? text : text[..240];

    private const string CreditPrompt = "只读取图片上统一社会信用代码标签下的号码。逐字符抄录，尤其区分 3/8、5/S、0/O。勿猜测、补齐、改写或翻译。任一字符无法确认就返回空字符串。只输出 JSON 对象，键名为 creditCode。";

    private const string Prompt = """
        你在读取一张中国营业执照照片。只输出一个 JSON 对象，不要 Markdown。
        按原件逐字抄录，不要翻译，不要编造看不清的字。看不清就留空字符串。
        键名为 creditCode、name、type、personName、capital、establishDate、address、scope、authority、issueDate、edition、duplicateNo、creditBounds、creditRotation。
        标题区域明确标有“副本”时 edition 填 duplicate；标题清晰且没有副本标记时填 original；模糊或裁切时填 unknown。
        仅在明确是副本、编号可读时填写 duplicateNo，例如标题附近编号末尾括号中的 1-1，其他情况留空。
        creditCode 是 18 位统一社会信用代码，连续书写，不要空格。
        creditBounds 是输入图上的 [左,上,右,下]，横纵坐标各按 0–1000 表示，只框选统一社会信用代码标签和完整号码，留少量空白。
        creditRotation 是把局部顺时针转正的角度，只允许 0、90、180、270。不能确定位置或方向则对应字段返回 null。
        capital 抄注册资本原文，例如壹拾万圆人民币。
        establishDate 和 issueDate 用原件日期，发照日期在登记机关红章旁边，不要和成立日期搞混。
        address 抄完整住所，包括小区、楼栋、楼层和房号。
        scope 抄完整经营范围，保留一般项目和许可项目。
        authority 抄登记机关名称。红章外圈文字就是登记机关，不要写成国家市场监督管理总局。
        """;
}
