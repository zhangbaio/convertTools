using System.Globalization;
using System.Text.Json;

namespace PlatformPublisher.Kuaishou.Publishing;

internal sealed record KuaishouOperatorIdentity(string UserId, string Nickname)
{
    public bool Matches(KuaishouOperatorIdentity expected) =>
        expected.UserId.Length > 0
            ? UserId == expected.UserId
            : expected.Nickname.Length > 0 && Nickname == expected.Nickname;

    public static KuaishouOperatorIdentity FromConfiguration(string? userId, string? nickname)
    {
        var id = long.TryParse(userId, out var number) && number > 0
            ? number.ToString(CultureInfo.InvariantCulture) : "";
        return new(id, nickname?.Trim() ?? "");
    }

    public static KuaishouOperatorIdentity? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("result", out _) ||
                !KuaishouSeriesDraft.IsSuccess(root) || !root.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Object)
                return null;

            var id = data.TryGetProperty("userId", out var userId) ? userId.ToString().Trim() : "";
            var name = data.TryGetProperty("name", out var nickname) && nickname.ValueKind == JsonValueKind.String
                ? nickname.GetString()?.Trim() ?? "" : "";
            return id.Length > 0 || name.Length > 0 ? new(id, name) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
