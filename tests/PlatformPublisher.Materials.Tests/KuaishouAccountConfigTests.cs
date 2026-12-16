using Microsoft.Data.Sqlite;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Desktop.Views;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using Xunit;
using PublishAccount = ChannelsPublisher.Core.Models.PublishAccount;

namespace PlatformPublisher.Materials.Tests;

public sealed class KuaishouAccountConfigTests
{
    [Fact]
    public void SidebarAnalyticsAndDownloadUseTheSavedNicknameForTheSameAccount()
    {
        var root = Directory.CreateTempSubdirectory("kuaishou-sidebar-");
        try
        {
            var store = new AccountJsonSettingStore(new PlatformDatabase(Path.Combine(root.FullName, "app.db")));
            var personal = new PublishAccount
            {
                Id = Guid.NewGuid().ToString(), Name = "个人档案", Nickname = "旧昵称",
                KuaishouAccountEdition = KuaishouAccountEdition.Personal,
                KuaishouPersonalWorkRootDirectory = root.CreateSubdirectory("personal").FullName,
            };
            var enterprise = new PublishAccount
            {
                Id = Guid.NewGuid().ToString(), Name = "企业档案",
                KuaishouAccountEdition = KuaishouAccountEdition.Enterprise,
                KuaishouEnterpriseWorkRootDirectory = root.CreateSubdirectory("enterprise").FullName,
            };
            store.Save(personal.Id, "kuaishou.personal.config", new KuaishouPersonalConfig { KuaishouNickname = "  个人昵称  " });
            store.Save(enterprise.Id, "kuaishou.enterprise.config", new KuaishouPersonalConfig { KuaishouNickname = "企业昵称" });

            AssertAccountName(personal, "个人昵称", PublishPlatform.KuaishouPersonalRevenue, personal.KuaishouPersonalWorkRootDirectory);
            AssertAccountName(enterprise, "企业昵称", PublishPlatform.KuaishouEnterpriseRevenue, enterprise.KuaishouEnterpriseWorkRootDirectory);

            store.Save(personal.Id, "kuaishou.personal.config", new KuaishouPersonalConfig { KuaishouNickname = "新昵称" });
            AssertAccountName(personal, "新昵称", PublishPlatform.KuaishouPersonalRevenue, personal.KuaishouPersonalWorkRootDirectory);
            AssertAccountName(enterprise, "企业昵称", PublishPlatform.KuaishouEnterpriseRevenue, enterprise.KuaishouEnterpriseWorkRootDirectory);

            store.Save(personal.Id, "kuaishou.personal.config", new KuaishouPersonalConfig { KuaishouNickname = "  " });
            AssertAccountName(personal, "个人档案", PublishPlatform.KuaishouPersonalRevenue, personal.KuaishouPersonalWorkRootDirectory);

            void AssertAccountName(PublishAccount account, string name, PublishPlatform platform, string workspace)
            {
                Assert.Equal(name, KuaishouAccountConfig.DisplayName(account, store));
                var analytics = Assert.Single(MainWindowViewModel.ListAnalyticsAccounts([account], store));
                Assert.Equal(name, analytics.Name);
                Assert.Equal(account.Id, analytics.Id);
                Assert.Equal(platform, analytics.Platform);
                var target = KuaishouUploadWorkspace.CreateTarget(account, store);
                Assert.NotNull(target);
                Assert.Equal(name, target.AccountProfileName);
                Assert.Equal(account.Id, target.AccountProfileId);
                Assert.Equal(workspace, target.WorkspaceRoot);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Sidebar_reads_legacy_config_and_falls_back_if_the_file_is_unreadable()
    {
        var root = Directory.CreateTempSubdirectory("kuaishou-sidebar-");
        try
        {
            var store = new AccountJsonSettingStore(new PlatformDatabase(Path.Combine(root.FullName, "app.db")));
            var path = Path.Combine(root.FullName, "legacy.json");
            var account = new PublishAccount
            {
                Id = Guid.NewGuid().ToString(),
                Name = "旧档案",
                KuaishouPersonalConfigPath = Path.Combine(root.FullName, "missing.json"),
                KuaishouEnterpriseConfigPath = path,
            };
            File.WriteAllText(path, """{"kuaishouNickname":"旧配置昵称"}""");
            Assert.Equal("旧配置昵称", KuaishouAccountConfig.DisplayName(account, store));

            File.WriteAllText(path, "{");
            Assert.Equal("旧档案", KuaishouAccountConfig.DisplayName(account, store));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }
}
