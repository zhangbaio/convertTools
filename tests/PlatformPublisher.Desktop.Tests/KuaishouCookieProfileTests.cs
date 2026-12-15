using System.Net;
using ChannelsPublisher.Core.Services;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.ViewModels;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using Xunit;

namespace PlatformPublisher.Desktop.Tests;

[CollectionDefinition("Cookie import workspace", DisableParallelization = true)]
public sealed class CookieImportWorkspaceCollection { }

[Collection("Cookie import workspace")]
public sealed class KuaishouCookieProfileTests
{
    [Fact]
    public void ManualScanOffersAllSameUidProfilesInTheCorrectEditionOnly()
    {
        const PublishPlatform personal = PublishPlatform.KuaishouPersonalRevenue;
        var current = new MainWindowViewModel.ScanTarget("a", "快手账号12", "备注", "5720698539",
            personal, "first", DateTime.UtcNow);
        var duplicate = current with { Id = "b", Name = "真实昵称", Path = "second" };
        var accounts = new[]
        {
            current, duplicate, current with { Id = "c", Uid = "42" },
            current with { Id = "d", Platform = PublishPlatform.KuaishouEnterpriseRevenue }
        };
        Assert.Equal(new[] { current, duplicate }, MainWindowViewModel.ScanMatches(accounts, personal, "5720698539"));
        Assert.Empty(MainWindowViewModel.ScanMatches(accounts, personal, "100"));
    }

    [Theory]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue)]
    [InlineData(PublishPlatform.KuaishouEnterpriseRevenue)]
    public async Task NamesakesHaveIndependentProfilesAndKeepTheOriginalJob(PublishPlatform platform)
    {
        const string key = "Yunfan.ClientWorkspace.Root";
        var previous = AppContext.GetData(key);
        var root = Directory.CreateTempSubdirectory("cookie-profiles-");
        try
        {
            AppContext.SetData(key, root.FullName);
            var db = new PlatformDatabase(Path.Combine(root.FullName, "accounts.db"));
            var store = new AccountStore(db);
            store.Load();
            Task<ChannelsPublisher.Core.Models.PublishAccount> Import(string id)
            {
                var cookies = new CookieContainer();
                cookies.Add(new Uri("https://kdj.kuaishou.com"), new Cookie("fixture", id));
                return MainWindowViewModel.CreateCookieAccountAsync(store,
                    new KuaishouCookieImport.VerifiedAccount(id, "时光剧场", platform, "", cookies), default);
            }

            var first = await Import("101");
            var originalJob = new PublishJob { AccountId = first.Id, Platform = platform };
            var originalState = KuaishouPersonalConfig.ReadAuthStatePath(originalJob);
            var originalBytes = File.ReadAllBytes(originalState);
            var originalConfig = File.ReadAllBytes(first.KuaishouPersonalConfigPath);
            using var connection = db.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO publish_jobs(job_id, platform, job_kind, account_id, status, payload_json, created_at, updated_at)
                VALUES ('original', $platform, 0, $account, 0, '{}', '', '')
                """;
            command.Parameters.AddWithValue("$account", first.Id);
            command.Parameters.AddWithValue("$platform", (int)platform);
            command.ExecuteNonQuery();

            var second = await Import("202");
            store.Load();
            Assert.Equal(2, store.Accounts.Count);
            Assert.NotEqual(first.Id, second.Id);
            var secondJob = new PublishJob { AccountId = second.Id, Platform = platform };
            Assert.Equal("202", KuaishouPersonalConfig.ReadPortableConfigSource(secondJob).KuaishouId);
            var secondState = KuaishouPersonalConfig.ReadAuthStatePath(secondJob);
            Assert.NotEqual(originalState, secondState);
            Assert.Contains("202", File.ReadAllText(secondState));
            Assert.Equal(originalBytes, File.ReadAllBytes(originalState));
            Assert.Equal(originalConfig, File.ReadAllBytes(first.KuaishouPersonalConfigPath));
            command.CommandText = "SELECT account_id FROM publish_jobs WHERE job_id='original'";
            Assert.Equal(first.Id, command.ExecuteScalar());
        }
        finally
        {
            AppContext.SetData(key, previous);
            root.Delete(true);
        }
    }
}
