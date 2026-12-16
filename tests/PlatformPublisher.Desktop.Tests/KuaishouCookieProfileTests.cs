using System.Net;
using ChannelsPublisher.Core.Services;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using Xunit;
using GlobalAccount = ChannelsPublisher.Core.Models.PublishAccount;

namespace PlatformPublisher.Desktop.Tests;

[CollectionDefinition("Cookie import workspace", DisableParallelization = true)]
public sealed class CookieImportWorkspaceCollection { }

[Collection("Cookie import workspace")]
public sealed class KuaishouCookieProfileTests
{
    private const PublishPlatform Personal = PublishPlatform.KuaishouPersonalRevenue;
    private const PublishPlatform Enterprise = PublishPlatform.KuaishouEnterpriseRevenue;

    [Fact]
    public void ManualScanOffersAllSameUidProfilesInTheCorrectEditionOnly()
    {
        var current = new MainWindowViewModel.ScanTarget("a", "快手账号12", "备注", "5720698539",
            Personal, "first", DateTime.UtcNow);
        var duplicate = current with { Id = "b", Name = "真实昵称", Path = "second" };
        var accounts = new[]
        {
            current, duplicate, current with { Id = "c", Uid = "42" },
            current with { Id = "d", Platform = Enterprise }
        };
        Assert.Equal(new[] { current, duplicate }, MainWindowViewModel.ScanMatches(accounts, Personal, "5720698539"));
        Assert.Empty(MainWindowViewModel.ScanMatches(accounts, Personal, "100"));
    }

    [Theory]
    [InlineData(Personal)]
    [InlineData(Enterprise)]
    public Task ImportBindsTheSelectedProfileAndThenReplacesItsIdentity(PublishPlatform platform) => InWorkspace(async store =>
    {
        var account = await AddAccountAsync(store, "小太阳剧场", platform, new KuaishouPersonalConfig());
        var plan = Plan(store, account, Verified("101", "时光剧场", platform));
        Assert.False(plan.Warning);
        Assert.Contains("将绑定快手号 时光剧场（101）", plan.Message);
        await plan.Save(default);

        Assert.Single(store.Accounts);
        Assert.Equal("101", Config(account, platform).KuaishouId);
        Assert.Contains("101", File.ReadAllText(AuthPath(account, platform)));

        plan = Plan(store, account, Verified("101", "时光剧场", platform));
        Assert.False(plan.Warning);
        Assert.Contains("将更新此账号的登录态", plan.Message);

        var config = Config(account, platform);
        config.LoginPhone = "phone";
        await config.SaveAsync(account.KuaishouPersonalConfigPath, default);
        plan = Plan(store, account, Verified("202", "新昵称", platform));
        Assert.True(plan.Warning);
        Assert.Contains("改绑为 202", plan.Message);
        await plan.Save(default);

        config = Config(account, platform);
        Assert.Equal("202", config.KuaishouId);
        Assert.Equal("新昵称", config.KuaishouNickname);
        Assert.True(string.IsNullOrEmpty(config.LoginPhone));
        Assert.Contains("202", File.ReadAllText(AuthPath(account, platform)));
        Assert.Single(store.Accounts);
    });

    [Fact]
    public Task EditionMismatchSavesTheCookieEditionAndAsksToChangeTheAccountType() => InWorkspace(async store =>
    {
        var account = await AddAccountAsync(store, "企业号", Enterprise, new KuaishouPersonalConfig());
        var plan = Plan(store, account, Verified("101", "时光剧场", Personal));
        Assert.True(plan.Warning);
        Assert.Contains("请在「发布配置」中把账号类型改为个人版", plan.Message);
        await plan.Save(default);

        Assert.Contains("101", File.ReadAllText(AuthPath(account, Personal)));
        Assert.False(File.Exists(AuthPath(account, Enterprise)));
        Assert.Equal(KuaishouAccountEdition.Enterprise, account.KuaishouAccountEdition);
    });

    [Fact]
    public Task WarnsAboutOtherProfilesAndBlocksRunningAccounts() => InWorkspace(async store =>
    {
        var bound = new KuaishouPersonalConfig { KuaishouId = "101", KuaishouNickname = "时光剧场" };
        await AddAccountAsync(store, "旧档案", Personal, bound);
        var account = await AddAccountAsync(store, "新档案", Personal, new KuaishouPersonalConfig());
        var plan = Plan(store, account, Verified("101", "时光剧场", Personal));
        Assert.True(plan.Warning);
        Assert.Contains("也绑定在「时光剧场」", plan.Message);

        var running = false;
        plan = MainWindowViewModel.PlanCookieImport(account, store.Accounts, Verified("101", "时光剧场", Personal),
            (_, _) => running);
        running = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.Save(default));
        Assert.Throws<InvalidOperationException>(() => Plan(store, account, Verified("101", "时光剧场", Personal), true));
        Assert.True(string.IsNullOrEmpty(Config(account, Personal).KuaishouId));
    });

    [Theory]
    [InlineData(KuaishouCookieRenewal.Missing, "不含 passToken")]
    [InlineData(KuaishouCookieRenewal.Rejected, "passToken 已被快手拒绝")]
    [InlineData(KuaishouCookieRenewal.Unverified, "暂时无法验证 passToken")]
    public Task CookiesThatCannotRenewAreFlagged(KuaishouCookieRenewal renewal, string text) => InWorkspace(async store =>
    {
        var account = await AddAccountAsync(store, "新档案", Personal, new KuaishouPersonalConfig());
        var plan = Plan(store, account, Verified("101", "时光剧场", Personal).WithRenewal(renewal));
        Assert.True(plan.Warning);
        Assert.Contains(text, plan.Message);
    });

    private static MainWindowViewModel.CookieImportPlan Plan(AccountStore store, GlobalAccount account,
        KuaishouCookieImport.VerifiedAccount verified, bool running = false) =>
        MainWindowViewModel.PlanCookieImport(account, store.Accounts, verified, (_, _) => running);

    private static KuaishouCookieImport.VerifiedAccount Verified(string id, string nickname, PublishPlatform platform)
    {
        var cookies = new CookieContainer();
        cookies.Add(new Uri("https://kdj.kuaishou.com"), new Cookie("fixture", id));
        return new(id, nickname, platform, "", cookies) { Renewal = KuaishouCookieRenewal.Renewed };
    }

    private static PublishJob Job(GlobalAccount account, PublishPlatform platform) => new()
    {
        AccountId = account.Id,
        Platform = platform,
        ConfigPath = account.KuaishouPersonalConfigPath,
    };

    private static KuaishouPersonalConfig Config(GlobalAccount account, PublishPlatform platform) =>
        KuaishouPersonalConfig.ReadPortableConfigSource(Job(account, platform));

    private static string AuthPath(GlobalAccount account, PublishPlatform platform) =>
        KuaishouPersonalConfig.ReadAuthStatePath(Job(account, platform));

    private static async Task<GlobalAccount> AddAccountAsync(AccountStore store, string name, PublishPlatform platform,
        KuaishouPersonalConfig config)
    {
        var account = store.Add(name);
        var path = KuaishouPersonalConfig.DefaultConfigPath(account.Id, platform);
        await config.SaveAsync(path, default);
        account.KuaishouAccountEdition = platform == Enterprise ? KuaishouAccountEdition.Enterprise : KuaishouAccountEdition.Personal;
        account.KuaishouPersonalConfigPath = account.KuaishouEnterpriseConfigPath = path;
        store.Update(account);
        return account;
    }

    private static async Task InWorkspace(Func<AccountStore, Task> test)
    {
        const string key = "Yunfan.ClientWorkspace.Root";
        var previous = AppContext.GetData(key);
        var root = Directory.CreateTempSubdirectory("cookie-profiles-");
        try
        {
            AppContext.SetData(key, root.FullName);
            var store = new AccountStore(new PlatformDatabase(Path.Combine(root.FullName, "accounts.db")));
            store.Load();
            await test(store);
        }
        finally
        {
            AppContext.SetData(key, previous);
            root.Delete(true);
        }
    }
}
