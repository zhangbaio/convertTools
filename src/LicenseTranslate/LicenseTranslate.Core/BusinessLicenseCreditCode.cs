namespace LicenseTranslate.Core;

public sealed record BusinessLicenseCreditReview(string Full, string Detail)
{
    public string PreferredCode => Detail.Length > 0 ? Detail : BusinessLicenseCreditCode.IsValid(Full) ? Full : "";
}

public static class BusinessLicenseCreditCode
{
    private const string Alphabet = "0123456789ABCDEFGHJKLMNPQRTUWXY";

    public static string Normalize(string value) =>
        string.Concat(value.Where(character => !char.IsWhiteSpace(character))).ToUpperInvariant();

    public static bool IsValid(string code)
    {
        if (code.Length != 18) return false;
        var sum = 0;
        var weight = 1;
        for (var i = 0; i < 17; i++)
        {
            var value = Alphabet.IndexOf(code[i]);
            if (value < 0) return false;
            sum += value * weight;
            weight = weight * 3 % 31;
        }
        return code[17] == Alphabet[(31 - sum % 31) % 31];
    }
}
