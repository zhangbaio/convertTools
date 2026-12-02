using FluentAssertions;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.Services.TikTok;

namespace TikTokPublisher.Core.Tests;

[Collection(TikTokAccountInventorySyncCoordinatorTestCollection.Name)]
public sealed class LedgerAccountImportTests
{
    [Theory]
    [InlineData("""{"email":"OPERATOR@example.test"}""", true)]
    [InlineData("""{"email":"other@example.test","userId":"12345"}""", false)]
    [InlineData("""{"userId":12345}""", true)]
    [InlineData("""{"userId":"67890"}""", false)]
    [InlineData("""{"accountId":"12345","userId":"67890"}""", false)]
    [InlineData("""{}""", false)]
    public void Browser_checks_the_current_profile_before_enterprise_navigation(string profile, bool matches)
    {
        var body = """{"code":0,"data":{"profile":""" + profile + "}}";
        var account = new TikTokLedgerOpenAccount("operator@example.test", "", "12345");
        TikTokApiUploadService.MatchesLedgerProfile(body, account).Should().Be(matches);
    }

    [Fact]
    public void Import_uses_company_name_and_matches_existing_username_after_reload()
    {
        var root = Directory.CreateTempSubdirectory();
        var previous = AppPaths.DataRootOverride;
        AppPaths.DataRootOverride = root.FullName;
        try
        {
            var store = new AccountStore();
            store.Load();
            var data = new TikTokLedgerOpenAccount(" operator@example.test ", " 示例公司 ");
            var imported = store.ImportLedgerAccount(data);
            imported.TiktokLoginEmail.Should().Be("operator@example.test");
            imported.TiktokAccountNickname.Should().Be("示例公司");
            imported.ProfileDir.Should().NotBe(store.Accounts.First().ProfileDir);

            var reloaded = new AccountStore();
            reloaded.Load();
            var existing = reloaded.FindLedgerAccounts(" OPERATOR@example.test ").Should().ContainSingle().Subject;
            existing.Id.Should().Be(imported.Id);
            existing.TiktokAccountNickname.Should().Be("示例公司");
            var repeat = () => reloaded.ImportLedgerAccount(data with { CompanyNameZh = "新名称" });
            repeat.Should().Throw<InvalidOperationException>();
            reloaded.FindLedgerAccounts(data.Email).Should().ContainSingle();
        }
        finally
        {
            AppPaths.DataRootOverride = previous;
            root.Delete(recursive: true);
        }
    }
}
