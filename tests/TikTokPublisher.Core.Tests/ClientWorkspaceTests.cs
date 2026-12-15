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

    [Theory]
    [InlineData("A", "https://test.example/", true)]
    [InlineData("B", "https://test.example", false)]
    [InlineData("A", "https://other.example", false)]
    public async Task VerifiedLoginOnlyRefreshesTheRunningWorkspace(string account, string server, bool same)
    {
        var current = User("A");
        var verified = User(account);
        verified.ServerUrl = server;
        var stored = current;
        await LicenseAuthService.ApplyVerifiedLoginAsync(current, verified,
            candidate => ClientWorkspace.Key(candidate) == ClientWorkspace.Key(current),
            (_, _) => throw new InvalidOperationException("不得注销当前工作区"),
            state => stored = state, default);
        Assert.Same(same ? verified : current, stored);
    }

    [Fact]
    public async Task CancelledSwitchDoesNotChangeTheActiveSessionOrOpenAnotherWorkspace()
    {
        Assert.False(await ClientWorkspace.ReplaceAsync(() => Task.FromResult(false),
            () => throw new Exception(), () => throw new Exception(), () => throw new Exception()));
    }

    [Fact]
    public async Task SwitchDrainsOldWorkspaceBeforeOpeningNewOneAndCanReturn()
    {
        var a = _temp.CreateSubdirectory("first").FullName;
        var b = _temp.CreateSubdirectory("second").FullName;
        AppPaths.DataRootOverride = a;
        var original = new AccountStore().Add("first");
        var drained = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var switching = ClientWorkspace.ReplaceAsync(() => drained.Task,
            () => AppPaths.DataRootOverride = b, () => AppPaths.DataRootOverride = a, () =>
            {
                Assert.False(File.Exists(AppPaths.AccountsFile));
                new AccountStore().Add("second");
                return Task.CompletedTask;
            });
        Assert.Equal(a, AppPaths.DataRoot);
        drained.SetResult(true);
        Assert.True(await switching);
        Assert.Equal(b, AppPaths.DataRoot);
        Assert.True(await ClientWorkspace.ReplaceAsync(() => Task.FromResult(true),
            () => AppPaths.DataRootOverride = a, () => AppPaths.DataRootOverride = b, () => Task.CompletedTask));
        var store = new AccountStore();
        store.Load();
        Assert.Equal(original.Id, Assert.Single(store.Accounts).Id);
    }

    [Fact]
    public async Task FailedSwitchRestoresPreviousSessionBeforeReopening()
    {
        var active = "A";
        var opened = new List<string>();
        await Assert.ThrowsAsync<IOException>(() => ClientWorkspace.ReplaceAsync(() => Task.FromResult(true),
            () => active = "B", () => active = "A", () =>
            {
                opened.Add(active);
                if (active == "B") throw new IOException("fixture");
                return Task.CompletedTask;
            }));
        Assert.Equal(new[] { "B", "A" }, opened);
        Assert.Equal("A", active);
    }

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
    public async Task ClosingThePromptKeepsTheOriginalLoginDirectoryAvailable()
    {
        var legacy = _temp.CreateSubdirectory("legacy").FullName;
        var account = Directory.CreateDirectory(Path.Combine(legacy, "kuaishou-personal", "accounts", "studio")).FullName;
        File.WriteAllText(Path.Combine(account, "kuaishou_enterprise_kdj_auth_state.json"), """{"cookies":[]}""");
        var index = _temp.CreateSubdirectory("index").FullName;
        var user = User("A");
        ClientWorkspace.ReserveLegacyOwner(index, user);
        var asks = 0;
        Assert.Null(await ClientWorkspace.SelectRootAsync(index, [legacy], user, _ =>
        {
            asks++;
            return Task.FromResult<bool?>(null);
        }));
        Assert.False(File.Exists(Path.Combine(index, ClientWorkspace.Key(user), "local-mode")));
        Assert.Equal("", await ClientWorkspace.SelectRootAsync(index, [legacy], user, _ =>
        {
            asks++;
            return Task.FromResult<bool?>(true);
        }));
        Assert.Equal(2, asks);
    }

    [Fact]
    public async Task AnIsolatedOwnerCanReturnToTheOriginalLoginDirectory()
    {
        var legacy = _temp.CreateSubdirectory("legacy").FullName;
        File.WriteAllText(Path.Combine(legacy, "accounts.json"), "[]");
        var profile = Directory.CreateDirectory(Path.Combine(legacy, "profiles", "account")).FullName;
        File.WriteAllText(Path.Combine(profile, "tiktok_auth_state.json"), "{}");
        var index = _temp.CreateSubdirectory("index").FullName;
        var user = User("A");
        ClientWorkspace.ReserveLegacyOwner(index, user);
        var workspace = Path.Combine(index, ClientWorkspace.Key(user));
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Path.Combine(workspace, "local-mode"), "isolated");

        Assert.Equal("", await ClientWorkspace.SelectRootAsync(index, [legacy], user, _ => Task.FromResult<bool?>(true)));
        Assert.Equal("legacy", File.ReadAllText(Path.Combine(workspace, "local-mode")));
        Assert.Equal("", await ClientWorkspace.SelectRootAsync(index, [legacy], user, _ => throw new Exception()));
    }

    [Fact]
    public async Task AnotherAccountIsNotOfferedTheOriginalLoginDirectory()
    {
        var legacy = _temp.CreateSubdirectory("legacy").FullName;
        File.WriteAllText(Path.Combine(legacy, "accounts.json"), "[]");
        var index = _temp.CreateSubdirectory("index").FullName;
        ClientWorkspace.ReserveLegacyOwner(index, User("A"));
        var other = User("B");
        var workspace = Path.Combine(index, ClientWorkspace.Key(other));
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Path.Combine(workspace, "local-mode"), "isolated");

        Assert.Equal(workspace, await ClientWorkspace.SelectRootAsync(index, [legacy], other, _ => throw new Exception()));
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
