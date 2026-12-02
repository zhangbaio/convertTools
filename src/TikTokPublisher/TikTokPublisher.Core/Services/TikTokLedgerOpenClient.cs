using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TikTokPublisher.Core.Services;

public sealed record TikTokLedgerOpenAccount(
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("company_name_zh")] string CompanyNameZh,
    [property: JsonPropertyName("platform_account_id")] string? PlatformAccountId = null)
{
    [JsonPropertyName("password")]
    public string? Password { get; init; }

    [JsonPropertyName("enterprise_account_id")]
    public Guid? EnterpriseAccountId { get; init; }

    [JsonPropertyName("enterprise_operator_id")]
    public string? EnterpriseOperatorId { get; init; }

    public override string ToString() => nameof(TikTokLedgerOpenAccount);
}

public static class TikTokLedgerOpenClient
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(20),
    };

    public static async Task<TikTokLedgerOpenAccount> RedeemAsync(Guid ticket, CancellationToken cancellationToken)
    {
        var session = XingeRuntimeConnection.ReadSoftwareSession();
        if (session is null || !Uri.TryCreate(session.BaseUrl, UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("请先在客户端登录台账对应的 XINGE 账号，再从台账重新打开。");

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/client-api/tiktok/ledger-open"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        request.Headers.Add("X-Xinge-Account", session.Account);
        request.Headers.Add("X-Xinge-Machine-ID", session.MachineId);
        request.Content = JsonContent.Create(new { ticket = ticket.ToString("D"), with_password = true, enterprise_review = true });
        using var response = await Http.SendAsync(request, cancellationToken);
        if (XingeRuntimeConnection.ReadSoftwareSession()?.SessionKey != session.SessionKey)
            throw new InvalidOperationException("客户端的 XINGE 账号已切换，请从台账重新打开。");
        if (!response.IsSuccessStatusCode)
        {
            string? message = null;
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                using var body = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
                if (body?.RootElement.ValueKind == JsonValueKind.Object &&
                    body.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                    message = error.GetString();
            }
            throw new InvalidOperationException(message ?? "客户端无法领取账号，请从台账重新打开。");
        }

        var account = await response.Content.ReadFromJsonAsync<TikTokLedgerOpenAccount>(cancellationToken);
        if (account is null || string.IsNullOrWhiteSpace(account.Email))
            throw new InvalidOperationException("该档案缺少注册邮箱。");
        return account;
    }
}
