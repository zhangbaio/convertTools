using Microsoft.Data.Sqlite;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using Xunit;
using PublishAccount = ChannelsPublisher.Core.Models.PublishAccount;

namespace PlatformPublisher.Materials.Tests;

public sealed class KuaishouAccountConfigTests
{
    [Fact]
    public void Sidebar_uses_each_accounts_saved_nickname_and_reflects_changes()
    {
        var root = Directory.CreateTempSubdirectory("kuaishou-sidebar-");
        try
        {
            var store = new AccountJsonSettingStore(new PlatformDatabase(Path.Combine(root.FullName, "app.db")));
            var personal = new PublishAccount { Id = Guid.NewGuid().ToString(), Name = "个人档案", Nickname = "旧昵称" };
            var enterprise = new PublishAccount { Id = Guid.NewGuid().ToString(), Name = "企业档案" };
            store.Save(personal.Id, "kuaishou.personal.config", new KuaishouPersonalConfig { KuaishouNickname = "  个人昵称  " });
            store.Save(enterprise.Id, "kuaishou.enterprise.config", new KuaishouPersonalConfig { KuaishouNickname = "企业昵称" });

            Assert.Equal("个人昵称", KuaishouAccountConfig.SidebarName(personal, store));
            Assert.Equal("企业昵称", KuaishouAccountConfig.SidebarName(enterprise, store));

            store.Save(personal.Id, "kuaishou.personal.config", new KuaishouPersonalConfig { KuaishouNickname = "新昵称" });
            Assert.Equal("新昵称", KuaishouAccountConfig.SidebarName(personal, store));
            Assert.Equal("企业昵称", KuaishouAccountConfig.SidebarName(enterprise, store));

            store.Save(personal.Id, "kuaishou.personal.config", new KuaishouPersonalConfig { KuaishouNickname = "  " });
            Assert.Equal("个人档案", KuaishouAccountConfig.SidebarName(personal, store));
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
            Assert.Equal("旧配置昵称", KuaishouAccountConfig.SidebarName(account, store));

            File.WriteAllText(path, "{");
            Assert.Equal("旧档案", KuaishouAccountConfig.SidebarName(account, store));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }
}
