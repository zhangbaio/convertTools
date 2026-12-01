namespace LicenseTranslate.Core;

public sealed record BusinessLicenseCreditReview(string Full, string Detail, byte[]? Image)
{
    public bool Pending => Full != Detail || !BusinessLicenseCreditCode.IsValid(Full);

    public string Description(string code)
    {
        var status = BusinessLicenseCreditCode.IsValid(BusinessLicenseCreditCode.Normalize(code))
            ? "校验通过，请对照原图确认"
            : "待核对 · 请对照原图填写 18 位统一社会信用代码";
        return Pending ? $"{status}\n全图识别 {Display(Full)}\n局部识别 {Display(Detail)}" : status;
    }

    private static string Display(string code) => code.Length == 0 ? "未读出" : code;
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

    public static void EnsureExportable(BusinessLicenseDraft draft)
    {
        var code = Normalize(draft.CreditCode);
        if ((code.Length > 0 || draft.CreditReview is not null) && !IsValid(code))
            throw new InvalidOperationException("请对照原图填写并核对 18 位统一社会信用代码。");
    }
}
