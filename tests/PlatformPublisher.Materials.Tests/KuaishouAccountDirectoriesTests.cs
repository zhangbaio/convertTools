using System.Text.Json;
using PublishAccount = ChannelsPublisher.Core.Models.PublishAccount;
using ChannelsPublisher.Core.Services;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Persistence;
using Xunit;

namespace PlatformPublisher.Materials.Tests;

public sealed class KuaishouAccountDirectoriesTests
{
    private const PublishPlatform Personal = PublishPlatform.KuaishouPersonalRevenue;
    private const PublishPlatform Enterprise = PublishPlatform.KuaishouEnterpriseRevenue;

    [Fact]
    public void Blank_archive_follows_the_current_edition_workspace_and_ignores_the_old_archive()
    {
        using var fixture = new DirectoryFixture();
        var personal = fixture.Create("personal");
        var updated = fixture.Create("personal-next");
        var enterprise = fixture.Create("enterprise");
        var enterpriseArchive = fixture.Create("enterprise-archive");
        var legacy = fixture.Create("old-archive");
        var account = new PublishAccount { ArchiveRootDirectory = legacy };

        KuaishouAccountDirectories.SetPaths(account, Personal, personal, "");
        KuaishouAccountDirectories.SetPaths(account, Enterprise, enterprise, enterpriseArchive);

        Assert.Equal(Path.Combine(personal, "archive"), Resolve(account, Personal));
        Assert.Equal(enterpriseArchive, Resolve(account, Enterprise));
        KuaishouAccountDirectories.SetPaths(account, Personal, updated, "");
        Assert.Equal(Path.Combine(updated, "archive"), Resolve(account, Personal));
        Assert.Equal(enterprise, KuaishouAccountDirectories.WorkRoot(account, Enterprise));
        Assert.Equal(enterpriseArchive, Resolve(account, Enterprise));
    }

    [Fact]
    public void Unsaved_edition_uses_legacy_paths_without_creating_directories()
    {
        using var fixture = new DirectoryFixture();
        var workspace = fixture.Create("legacy-workspace");
        var legacyArchive = Path.Combine(fixture.Root, "legacy-archive");
        var account = new PublishAccount { WorkRootDirectory = workspace };

        Assert.Equal(legacyArchive, Resolve(account, Personal, legacyArchive));
        Assert.False(Directory.Exists(legacyArchive));
        Assert.Equal(Path.Combine(workspace, "archive"), Resolve(account, Enterprise));
        Assert.False(Directory.Exists(Path.Combine(workspace, "archive")));
        Assert.Equal("", Resolve(new PublishAccount(), Personal));
    }

    [Fact]
    public void Explicit_empty_and_edition_specific_paths_survive_database_reload()
    {
        using var fixture = new DirectoryFixture();
        var personal = fixture.Create("personal");
        var enterprise = fixture.Create("enterprise");
        var archive = fixture.Create("old-archive");
        var legacyFile = Path.Combine(fixture.Root, "accounts.json");
        File.WriteAllText(legacyFile, JsonSerializer.Serialize(new[] { new PublishAccount { Id = "a", ArchiveRootDirectory = archive } }));
        var database = new PlatformDatabase(Path.Combine(fixture.Root, "app.db"));
        var store = new AccountStore(database, legacyFile);
        store.Load();
        var account = Assert.Single(store.Accounts);

        KuaishouAccountDirectories.SetPaths(account, Personal, personal, "");
        KuaishouAccountDirectories.SetPaths(account, Enterprise, enterprise, archive);
        store.Update(account);

        var reloaded = new AccountStore(database, legacyFile);
        reloaded.Load();
        var saved = Assert.Single(reloaded.Accounts);
        Assert.Equal((personal, ""), KuaishouAccountDirectories.SavedPaths(saved, Personal));
        Assert.Equal((enterprise, archive), KuaishouAccountDirectories.SavedPaths(saved, Enterprise));
        Assert.Equal(Path.Combine(personal, "archive"), Resolve(saved, Personal));
    }

    private static string Resolve(PublishAccount account, PublishPlatform platform, string? legacy = null) =>
        KuaishouAccountDirectories.ArchiveRoot(account, platform, KuaishouAccountDirectories.WorkRoot(account, platform), legacy);

    private sealed class DirectoryFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("kuaishou-directories-");

        internal string Root => _root.FullName;
        internal string Create(string name) => _root.CreateSubdirectory(name).FullName;

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            _root.Delete(recursive: true);
        }
    }
}
