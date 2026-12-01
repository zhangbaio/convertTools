using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LicenseTranslate.Core;

public enum BusinessLicenseEdition
{
    Unknown,
    Original,
    Duplicate,
}

public sealed class BusinessLicenseDraft
{
    private static readonly Regex DuplicateSequence = new(@"[(（](?<number>[0-9]{1,5}(?:\s*[-–－]\s*[0-9]{1,5})?)[)）]\s*$");
    private static readonly Regex DuplicateNumber = new(@"^[0-9]{1,5}(?:\s*[-–－]\s*[0-9]{1,5})?$");

    public string SourcePath { get; set; } = "";
    public string Kind { get; set; } = "公司";
    public string CreditCode { get; set; } = "";
    public BusinessLicenseCreditReview? CreditReview { get; set; }
    public bool CreditCodeEdited { get; set; }

    public void ApplyRecognizedCredit(BusinessLicenseDraft parsed)
    {
        CreditReview = parsed.CreditReview;
        if (!CreditCodeEdited) CreditCode = parsed.CreditCode;
    }
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string PersonRole { get; set; } = "法定代表人";
    public string PersonName { get; set; } = "";
    public string ExtraLabel { get; set; } = "注册资本";
    public string ExtraValue { get; set; } = "";
    public string DateLabel { get; set; } = "成立日期";
    public string DateValue { get; set; } = "";
    public string AddressLabel { get; set; } = "住所";
    public string Address { get; set; } = "";
    public string Scope { get; set; } = "";
    public string Authority { get; set; } = "";
    public string IssueDate { get; set; } = "";
    public string DuplicateNo { get; set; } = "";
    public BusinessLicenseEdition? Edition { get; set; }
    public bool EditionEdited { get; set; }

    public void ApplyRecognizedEdition(BusinessLicenseDraft parsed)
    {
        if (EditionEdited) return;
        Edition = parsed.Edition;
        DuplicateNo = parsed.DuplicateNo;
        EnglishDuplicateNo = "";
    }

    public string EnglishName { get; set; } = "";
    public string EnglishType { get; set; } = "";
    public string EnglishPersonRole { get; set; } = "Legal Representative";
    public string EnglishPersonName { get; set; } = "";
    public string EnglishExtraLabel { get; set; } = "Registered Capital";
    public string EnglishExtraValue { get; set; } = "";
    public string EnglishDateLabel { get; set; } = "Date of Establishment";
    public string EnglishDateValue { get; set; } = "";
    public string EnglishAddressLabel { get; set; } = "Domicile";
    public string EnglishAddress { get; set; } = "";
    public string EnglishScope { get; set; } = "";
    public string EnglishAuthority { get; set; } = "";
    public string EnglishIssueDate { get; set; } = "";
    public string EnglishDuplicateNo { get; set; } = "";

    [JsonIgnore]
    public string EffectiveDuplicateNumber
    {
        get
        {
            var translated = NormalizeDuplicateNumber(EnglishDuplicateNo);
            return translated.Length != 0 ? translated : NormalizeDuplicateNumber(DuplicateNo);
        }
    }

    [JsonIgnore]
    public BusinessLicenseEdition EffectiveEdition => Edition ??
        (EffectiveDuplicateNumber.Length != 0 ? BusinessLicenseEdition.Duplicate : BusinessLicenseEdition.Unknown);

    internal static string NormalizeDuplicateNumber(string? value)
    {
        var number = value?.Trim() ?? "";
        var match = DuplicateSequence.Match(number);
        if (match.Success)
            number = match.Groups["number"].Value;
        return DuplicateNumber.IsMatch(number)
            ? Regex.Replace(number, @"\s+", "").Replace('–', '-').Replace('－', '-')
            : "";
    }

    public string DisplayName => string.IsNullOrWhiteSpace(PersonName)
        ? Path.GetFileName(SourcePath)
        : $"{PersonName} · {Path.GetFileName(SourcePath)}";
}
