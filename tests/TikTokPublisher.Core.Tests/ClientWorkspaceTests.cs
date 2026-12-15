using PublisherShared.Licensing;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Tests;

[Collection(TikTokAccountInventorySyncCoordinatorTestCollection.Name)]
public sealed class ClientWorkspaceTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("workspace-");
    private readonly string? _previous = AppPaths.DataRootOverride;
    private static LicenseState User(string name) => new()
        { AccountUsername = name, ServerUrl = "https://test.example", MachineId = "test", Token = "fake" };

    [Fact]
    public async Task LoggedOutUpgradeUsesPreviousIdentityAndBacksUpDatabaseBeforeAdoption()
    {
        var legacy = _temp.CreateSubdirectory("legacy").FullName;
        var database = Path.Combine(legacy, "app.db");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database};Pooling=false"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE app_settings(key TEXT PRIMARY KEY, value_json TEXT);
                INSERT INTO app_settings VALUES('client_settings','{"auth_last_username":"A","auth_server_url":"https://xinge.dramaflow.vip"}');
                """;
            command.ExecuteNonQuery();
        }
        var index = _temp.CreateSubdirectory("index").FullName;
        ClientWorkspace.ReserveLegacyOwner(index, new(), database);
        var a = User("A");
        a.ServerUrl = LicenseServerTrust.ProductionOrigin;
        Assert.Equal("", await ClientWorkspace.SelectRootAsync(index, [legacy], a, _ => Task.FromResult<bool?>(true)));
        Assert.Single(Directory.GetFiles(index, "app.db", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task EmptyChoiceStaysIsolatedAndUnidentifiedLegacyIsNeverAutomaticallyClaimed()
    {
        var legacy = _temp.CreateSubdirectory("legacy").FullName;
        File.WriteAllText(Path.Combine(legacy, "accounts.json"), "[]");
        foreach (var previous in new[] { User("A"), new LicenseState() })
        {
            var index = _temp.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName;
            ClientWorkspace.ReserveLegacyOwner(index, previous);
            var user = User("A");
            var path = await ClientWorkspace.SelectRootAsync(index, [legacy], user, _ =>
            {
                Assert.True(previous.IsActivated());
                return Task.FromResult<bool?>(false);
            });
            Assert.Equal(Path.Combine(index, ClientWorkspace.Key(user)), path);
            Assert.Equal(path, await ClientWorkspace.SelectRootAsync(index, [legacy], user, _ => throw new Exception()));
        }
    }

    [Fact]
    public async Task OnlyPreviousOwnerCanAdoptLegacyEvenWhenAnotherUserLogsInFirst()
    {
        var legacy = _temp.CreateSubdirectory("old").FullName;
        var index = _temp.CreateSubdirectory("index").FullName;
        File.WriteAllText(Path.Combine(legacy, "accounts.json"), "[]");
        var a = User("A");
        var b = User("B");
        ClientWorkspace.ReserveLegacyOwner(index, a);
        ClientWorkspace.ReserveLegacyOwner(index, b);
        var second = await ClientWorkspace.SelectRootAsync(index, [legacy], b, _ => throw new Exception());
        Assert.Equal(Path.Combine(index, ClientWorkspace.Key(b)), second);
        Assert.Null(await ClientWorkspace.SelectRootAsync(index, [legacy], a, _ => Task.FromResult<bool?>(null)));
        Assert.Equal("", await ClientWorkspace.SelectRootAsync(index, [legacy], a, _ => Task.FromResult<bool?>(true)));
        Assert.Single(Directory.GetFiles(index, "accounts.json", SearchOption.AllDirectories));
        a.Token = "renewed";
        a.MachineId = "another";
        Assert.Equal("", await ClientWorkspace.SelectRootAsync(index, [legacy], a, _ => throw new Exception()));
        b.ServerUrl = "https://another.example";
        Assert.NotEqual(second, await ClientWorkspace.SelectRootAsync(index, [legacy], b, _ => throw new Exception()));
    }

    [Fact]
    public async Task TikTokSelectionSurvivesFileRoundTripAndExistingAccountsArePreserved()
    {
        AppPaths.DataRootOverride = _temp.CreateSubdirectory("A").FullName;
        var store = new AccountStore();
        var profile = store.Add("剧场");
        profile.TiktokLoginEmail = "fixture@example.test";
        profile.TiktokLoginPassword = "test-only-secret";
        profile.TiktokProxyPassword = "test-only-proxy";
        profile.TiktokUploadProfilePath = _temp.CreateSubdirectory("private-work").FullName;
        profile.TiktokContractId = "test-config";
        store.Update(profile);
        store.Add("其他");
        var transfer = new TikTokWorkspaceTransfer();
        var ids = new HashSet<string> { profile.Id };
        var plain = transfer.ExportSelected(ids, false);
        var text = System.Text.Encoding.UTF8.GetString(Assert.Single(plain.Accounts).Data);
        Assert.DoesNotContain("test-only", text);
        Assert.DoesNotContain("private-work", text);
        var path = Path.Combine(_temp.FullName,"sample.yfconfig");
        Assert.Throws<InvalidOperationException>(() => transfer.ExportSelected(ids, true).Save(path, null));
        plain.Save(path, null);
        Assert.False(WorkspacePackage.IsEncrypted(path));
        Assert.Throws<InvalidDataException>(() => WorkspacePackage.Load(path, "快手", null));
        var package = WorkspacePackage.Load(path, "TikTok", null);
        AppPaths.DataRootOverride = _temp.CreateSubdirectory("B").FullName;
        var original = new AccountStore().Add("已有账号");
        await transfer.ImportAsync(package, ids, _temp.FullName, false, false, default);
        Assert.True(Assert.Single(transfer.Preview(package)).Exists);
        await transfer.ImportAsync(package, ids, _temp.FullName, false, false, default);
        var target = new AccountStore();
        target.Load();
        Assert.Equal(2, target.Accounts.Count);
        var restored = Assert.Single(target.Accounts, x => x.Id != original.Id);
        Assert.NotEqual(profile.Id, restored.Id);
        Assert.Equal("test-config", restored.TiktokContractId);
        Assert.True(Directory.Exists(restored.TiktokArchiveRootDir));
        Assert.StartsWith(AppPaths.DataRoot, restored.ProfileDir);
    }

    [Fact]
    public void EncryptedPackageRequiresTheCorrectFilePassword()
    {
        var path = Path.Combine(_temp.FullName, "test.yfconfig");
        new WorkspacePackage("快手", [new("1", "测试", [1,2,3])]).Save(path, "password-fixture");
        Assert.True(WorkspacePackage.IsEncrypted(path));
        Assert.True(WorkspacePackage.RequiresPassword(path));
        Assert.Throws<InvalidDataException>(() => WorkspacePackage.Load(path, "快手", "wrong-key"));
        Assert.Equal("1", WorkspacePackage.Load(path, "快手", "password-fixture").Accounts.Single().Id);
    }

    public void Dispose()
    {
        AppPaths.DataRootOverride = _previous;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Delete(true);
    }
}
