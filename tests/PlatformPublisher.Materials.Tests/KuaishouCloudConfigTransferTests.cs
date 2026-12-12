using System.Text;
using ChannelsPublisher.Core.Services;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Desktop.Services;
using PlatformPublisher.Kuaishou.Publishing;
using PlatformPublisher.Persistence;
using TikTokPublisher.Core.Services.VideoDedup;
using Xunit;
using PublishAccount = ChannelsPublisher.Core.Models.PublishAccount;

namespace PlatformPublisher.Materials.Tests;

public sealed class KuaishouCloudConfigTransferTests
{
    [Fact]
    public async Task ExistingLocalCommitmentIsRetainedUntilCloudReplacementIsSelected()
    {
        var root = Directory.CreateTempSubdirectory("ks-local-pdf-");
        try
        {
            var source = new Fixture(root.CreateSubdirectory("source").FullName);
            var target = new Fixture(root.CreateSubdirectory("target").FullName);
            var local = Path.Combine(root.FullName, "local.pdf");
            var cloud = Path.Combine(root.FullName, "cloud.pdf");
            var cloudBytes = "%PDF-1.7\ncloud\n%%EOF"u8.ToArray();
            File.WriteAllBytes(cloud, cloudBytes);
            File.WriteAllBytes(local, "%PDF-1.7\nlocal\n%%EOF"u8.ToArray());
            source.Add(new PublishAccount { Id = "acct", Name = "账号", KuaishouAccountEdition = "personal" },
                new KuaishouPersonalConfig { CommitmentPdfPath = cloud });
            target.Add(new PublishAccount { Id = "acct", Name = "账号", KuaishouAccountEdition = "personal" },
                new KuaishouPersonalConfig { CommitmentPdfPath = local });
            var downloads = 0;
            var data = source.Transfer.Export()!.Data;
            var plan = await target.Transfer.PrepareRestoreAsync(data, (_, _) =>
            {
                downloads++;
                return Task.FromResult(cloudBytes);
            }, CancellationToken.None);
            var choice = Assert.Single(plan.Commitments);
            Assert.False(choice.UseCloud);
            plan.Apply();
            Assert.Equal(0, downloads);
            string ReadPath() => KuaishouPersonalConfig.ReadEditionSettings(target.Settings, "acct", PublishPlatform.KuaishouPersonalRevenue)!.CommitmentPdfPath;
            Assert.Equal(local, ReadPath());
            choice.UseCloud = true;
            await plan.PrepareSelectedPDFs!(CancellationToken.None);
            plan.Apply();
            Assert.Equal(1, downloads);
            Assert.Equal(cloudBytes, File.ReadAllBytes(ReadPath()));
            Assert.True(File.Exists(local));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task SharedCommitmentIsDownloadedOnceAndRestoredForEachEdition()
    {
        var root = Directory.CreateTempSubdirectory("ks-cloud-pdf-");
        try
        {
            var source = new Fixture(root.CreateSubdirectory("source").FullName);
            var target = new Fixture(root.CreateSubdirectory("target").FullName);
            var bytes = "%PDF-1.7\n%%EOF\n"u8.ToArray();
            var path = Path.Combine(root.FullName, "承诺函.pdf");
            await File.WriteAllBytesAsync(path, bytes);
            foreach (var edition in new[] { "personal", "enterprise" })
                source.Add(new PublishAccount { Id = edition, Name = edition, KuaishouAccountEdition = edition },
                    new KuaishouPersonalConfig
                    {
                        CommitmentPdfPath = path,
                        VideoMetadataEnabled = edition == "enterprise",
                        UploadPortal = edition == "personal" ? KuaishouOperatorPortal.Native : KuaishouOperatorPortal.Legacy,
                    });
            var exported = source.Transfer.Export()!;
            var pdf = Assert.Single(exported.PDFs);
            Assert.DoesNotContain(root.FullName, Encoding.UTF8.GetString(exported.Data));
            Assert.DoesNotContain("ProductionYear", Encoding.UTF8.GetString(exported.Data), StringComparison.OrdinalIgnoreCase);
            var downloads = 0;
            Task<byte[]> Download(string hash, CancellationToken _)
            {
                Assert.Equal(pdf.Sha256, hash);
                downloads++;
                return Task.FromResult(bytes);
            }
            var first = await target.Transfer.PrepareRestoreAsync(exported.Data, Download, CancellationToken.None);
            Assert.Contains("下载 1 份", first.Summary);
            first.Apply();
            var repeat = await target.Transfer.PrepareRestoreAsync(exported.Data, Download, CancellationToken.None);
            Assert.Contains("下载 0 份，复用 1 份", repeat.Summary);
            repeat.Apply();
            Assert.Equal(1, downloads);
            var personal = KuaishouPersonalConfig.ReadEditionSettings(target.Settings, "personal", PublishPlatform.KuaishouPersonalRevenue)!;
            var enterprise = KuaishouPersonalConfig.ReadEditionSettings(target.Settings, "enterprise", PublishPlatform.KuaishouEnterpriseRevenue)!;
            Assert.NotEqual(path, personal.CommitmentPdfPath);
            Assert.Equal(personal.CommitmentPdfPath, enterprise.CommitmentPdfPath);
            Assert.Equal(KuaishouOperatorPortal.Native, personal.UploadPortal);
            Assert.Equal(KuaishouOperatorPortal.Legacy, enterprise.UploadPortal);
            Assert.False(personal.VideoMetadataEnabled);
            Assert.True(enterprise.VideoMetadataEnabled);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(personal.CommitmentPdfPath));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void RestoreOffersOnlyTheWorkspaceAndPreservesTheLocalArchive()
    {
        var root = Directory.CreateTempSubdirectory("ks-cloud-dirs-");
        try
        {
            var source = new Fixture(root.CreateSubdirectory("source").FullName);
            var target = new Fixture(root.CreateSubdirectory("target").FullName);
            var cloudWork = root.CreateSubdirectory("cloud-work").FullName;
            var cloudArchive = root.CreateSubdirectory("cloud-archive").FullName;
            var localWork = root.CreateSubdirectory("local-work").FullName;
            var localArchive = root.CreateSubdirectory("local-archive").FullName;
            source.Add(new PublishAccount { Id = "acct", Name = "账号", KuaishouAccountEdition = "enterprise",
                KuaishouEnterpriseWorkRootDirectory = cloudWork, KuaishouEnterpriseArchiveRootDirectory = cloudArchive }, new());
            target.Add(new PublishAccount { Id = "acct", Name = "账号", KuaishouAccountEdition = "enterprise",
                KuaishouEnterpriseWorkRootDirectory = localWork, KuaishouEnterpriseArchiveRootDirectory = localArchive }, new());
            var plan = target.Transfer.PrepareRestore(source.Transfer.Export()!.Data);
            var choice = Assert.Single(plan.Directories);
            Assert.Equal(localWork, choice.Selected);
            choice.Select(cloudWork);
            plan.Apply();
            var account = Assert.Single(target.ReadAccounts());
            Assert.Equal(cloudWork, account.KuaishouEnterpriseWorkRootDirectory);
            Assert.Equal(localArchive, account.KuaishouEnterpriseArchiveRootDirectory);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void UnifiedWorkRootAppliesToBothEditionsEvenWhenSourcePathsAreEmpty()
    {
        var root = Directory.CreateTempSubdirectory("ks-unified-");
        try
        {
            var source = new Fixture(root.CreateSubdirectory("source").FullName);
            var target = new Fixture(root.CreateSubdirectory("target").FullName);
            foreach (var edition in new[] { "personal", "enterprise" })
                source.Add(new PublishAccount { Id = edition, Name = edition, KuaishouAccountEdition = edition }, new());
            var plan = target.Transfer.PrepareRestore(source.Transfer.Export()!.Data);
            var shared = root.CreateSubdirectory("projects").FullName;
            var work = plan.Directories.ToDictionary(item => item.AccountId);
            Assert.Equal(2, work.Count);
            foreach (var item in work.Values) item.SelectSharedRoot(shared);
            Assert.Empty(Directory.EnumerateFileSystemEntries(shared));
            plan.Apply();
            var saved = target.ReadAccounts().ToDictionary(a => a.Id);
            Assert.Equal(work["personal"].Selected, saved["personal"].KuaishouPersonalWorkRootDirectory);
            Assert.Equal(work["enterprise"].Selected, saved["enterprise"].KuaishouEnterpriseWorkRootDirectory);
            Assert.NotEqual(work["personal"].Selected, work["enterprise"].Selected);
            Assert.All(work.Values, item => Assert.True(Directory.Exists(item.Selected)));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void RestoreMatchesPlatformIdentityAndPreservesLocalPathsAndKeys()
    {
        var root = Directory.CreateTempSubdirectory("ks-cloud-transfer-");
        try
        {
            var source = new Fixture(root.CreateSubdirectory("source").FullName);
            var target = new Fixture(root.CreateSubdirectory("target").FullName);
            source.Add(new PublishAccount
            {
                Id = "acct-source", Name = "同名快手账号", KuaishouAccountEdition = "personal",
                KuaishouPersonalWorkRootDirectory = "source-machine-workspace",
                KuaishouPersonalAuthStatePath = "source-machine-auth"
            }, new KuaishouPersonalConfig
            {
                KuaishouId = "112233", EpisodePrice = "0.33", ScheduledShelfEnabled = true,
                AuthStatePath = "source-machine-auth", AppId = "source-app", AppSecret = "fixture-source-value"
            });
            source.Add(new PublishAccount { Id = "acct-enterprise", Name = "同名快手账号", KuaishouAccountEdition = "enterprise" },
                new KuaishouPersonalConfig { KuaishouId = "445566", EpisodePrice = "0.55" });
            source.Ai.Save("acct-source", new KuaishouAccountAiOptions
            {
                TextPresetId = "test-text", TextPresets = [new("test-text", "文案", "https://test.example/v1", "test-model", 45)],
                TextKeys = { ["https://test.example/v1"] = "fixture-ai-source-value" }, PublishPrompt = "使用云端提示词"
            });
            var sourceBinding = VideoDedupTemplateAccount.ForKuaishou("acct-source");
            var preset = source.Templates.Load().DefaultFor(sourceBinding).Preset.Clone();
            preset.TrimStartSeconds += 1;
            source.Templates.SaveAccountConfiguration(sourceBinding, null, "快手云端模板", preset);
            source.Settings.Save("acct-source", "kuaishou.video-dedup.enabled", true);

            target.Add(new PublishAccount
            {
                Id = "acct-local", Name = "同名快手账号", KuaishouAccountEdition = "personal",
                KuaishouPersonalWorkRootDirectory = "target-machine-workspace",
                KuaishouPersonalArchiveRootDirectory = "target-machine-archive",
                KuaishouPersonalAuthStatePath = "target-machine-auth",
                IsWeixinWorkspaceAccount = true, WeixinAccountName = "本机视频号"
            }, new KuaishouPersonalConfig
            {
                KuaishouId = "112233", EpisodePrice = "0.11", AuthStatePath = "target-machine-auth", AppId = "target-app"
            });
            target.Ai.Save("acct-local", new KuaishouAccountAiOptions
            {
                TextKeys = { ["https://test.example/v1"] = "fixture-ai-target-value" }
            });
            var targetBinding = VideoDedupTemplateAccount.ForKuaishou("acct-local");
            target.Templates.Save(null, "快手云端模板", target.Templates.Load().DefaultFor(targetBinding).Preset);

            var payload = Assert.IsType<TikTokPublisher.Core.Services.KuaishouCloudConfigExport>(source.Transfer.Export());
            Assert.Equal(2, payload.AccountCount);
            var json = Encoding.UTF8.GetString(payload.Data);
            Assert.Contains("source-machine-workspace", json);
            Assert.DoesNotContain("source-machine-auth", json);
            Assert.DoesNotContain("source-app", json);
            Assert.DoesNotContain("fixture-source-value", json);
            Assert.DoesNotContain("fixture-ai-source-value", json);
            var plan = target.Transfer.PrepareRestore(payload.Data);
            Assert.Contains("新增 1 个，更新 1 个", plan.Summary);
            Assert.Contains("同名账号会另建独立档案", plan.Summary);
            Assert.Single(target.ReadAccounts());
            plan.Apply();

            var local = Assert.Single(target.ReadAccounts(), row => row.Id == "acct-local");
            Assert.Equal("target-machine-workspace", local.KuaishouPersonalWorkRootDirectory);
            Assert.Equal("target-machine-archive", local.KuaishouPersonalArchiveRootDirectory);
            Assert.Equal("target-machine-auth", local.KuaishouPersonalAuthStatePath);
            Assert.Equal("本机视频号", local.WeixinAccountName);
            Assert.DoesNotContain(target.ReadAccounts(), row => row.Id == "acct-source");
            var enterprise = Assert.Single(target.ReadAccounts(), row => row.Id == "acct-enterprise");
            Assert.Equal("enterprise", enterprise.KuaishouAccountEdition);
            Assert.True(string.IsNullOrEmpty(enterprise.KuaishouEnterpriseWorkRootDirectory));
            var config = KuaishouPersonalConfig.ReadEditionSettings(target.Settings, local.Id, PublishPlatform.KuaishouPersonalRevenue)!;
            Assert.Equal("0.33", config.EpisodePrice);
            Assert.True(config.ScheduledShelfEnabled);
            Assert.Equal("target-machine-auth", config.AuthStatePath);
            Assert.Equal("target-app", config.AppId);
            Assert.Equal("0.55", KuaishouPersonalConfig.ReadEditionSettings(target.Settings, enterprise.Id, PublishPlatform.KuaishouEnterpriseRevenue)!.EpisodePrice);
            Assert.Equal("使用云端提示词", target.Ai.Load(local.Id).PublishPrompt);
            Assert.Equal("fixture-ai-target-value", target.Ai.Load(local.Id).TextKeys["https://test.example/v1"]);
            Assert.True(target.Settings.TryLoad<bool>(local.Id, "kuaishou.video-dedup.enabled", out var enabled) && enabled);
            Assert.Equal(preset.Fingerprint(), target.Templates.Load().DefaultFor(targetBinding).Preset.Fingerprint());

            var templateCount = target.Templates.Load().Templates.Count;
            target.Transfer.PrepareRestore(payload.Data).Apply();
            Assert.Equal(2, target.ReadAccounts().Count);
            Assert.Equal(templateCount, target.Templates.Load().Templates.Count);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void EncryptedLoginStatesRestoreByAccountAndEditionAndPreserveExistingStateByDefault()
    {
        const string passphrase = "fixture-only-recovery-passphrase";
        var root = Directory.CreateTempSubdirectory("ks-cloud-login-");
        try
        {
            var source = new Fixture(root.CreateSubdirectory("source").FullName);
            var targetDirectory = root.CreateSubdirectory("target").FullName;
            var target = new Fixture(targetDirectory);
            var personalPath = Path.Combine(root.FullName, "personal.json");
            var enterprisePath = Path.Combine(root.FullName, "enterprise.json");
            var targetPath = Path.Combine(root.FullName, "existing.json");
            File.WriteAllText(personalPath, FixtureState("personal-cookie"));
            File.WriteAllText(enterprisePath, FixtureState("enterprise-cookie"));
            File.WriteAllText(targetPath, FixtureState("existing-cookie"));
            source.Add(new PublishAccount { Id = "source-personal", Name = "同名", KuaishouAccountEdition = "personal" },
                new KuaishouPersonalConfig { KuaishouId = "1001", AuthStatePath = personalPath });
            source.Add(new PublishAccount { Id = "source-enterprise", Name = "同名", KuaishouAccountEdition = "enterprise" },
                new KuaishouPersonalConfig { KuaishouId = "1002", AuthStatePath = enterprisePath });
            target.Add(new PublishAccount { Id = "target-personal", Name = "本机", KuaishouAccountEdition = "personal" },
                new KuaishouPersonalConfig { KuaishouId = "1001", AuthStatePath = targetPath });

            var export = Assert.IsType<TikTokPublisher.Core.Services.KuaishouCloudConfigExport>(source.Transfer.Export());
            Assert.Equal(2, export.LoginStateCount);
            var protectedPackage = export.ProtectLoginStates!(passphrase);
            var cloudJson = Encoding.UTF8.GetString(protectedPackage);
            Assert.DoesNotContain("personal-cookie", cloudJson);
            Assert.DoesNotContain("enterprise-cookie", cloudJson);
            Assert.DoesNotContain(passphrase, cloudJson);
            Assert.DoesNotContain(personalPath, cloudJson);

            var restore = target.Transfer.PrepareRestore(protectedPackage);
            Assert.Contains("2 份快手登录状态", restore.Summary);
            Assert.NotNull(restore.UnlockLoginStates!("wrong-passphrase", true));
            Assert.Throws<InvalidOperationException>(() => restore.Apply());
            Assert.Single(target.ReadAccounts());
            Assert.Null(restore.UnlockLoginStates(passphrase, false));
            var blockedDirectory = Path.Combine(targetDirectory, "cloud-login-states");
            File.WriteAllText(blockedDirectory, "blocking fixture");
            Assert.ThrowsAny<IOException>(() => restore.Apply());
            Assert.Single(target.ReadAccounts());
            File.Delete(blockedDirectory);
            Assert.Contains("恢复 1 份，沿用本机 1 份", restore.Apply());

            var personalJob = new PublishJob { AccountId = "target-personal", Platform = PublishPlatform.KuaishouPersonalRevenue };
            var enterpriseJob = new PublishJob { AccountId = "source-enterprise", Platform = PublishPlatform.KuaishouEnterpriseRevenue };
            Assert.Equal(targetPath, KuaishouPersonalConfig.ReadAuthStatePath(personalJob, target.Settings));
            var restoredEnterprise = KuaishouPersonalConfig.ReadAuthStatePath(enterpriseJob, target.Settings);
            Assert.Contains("enterprise-cookie", File.ReadAllText(restoredEnterprise));
            Assert.DoesNotContain("excluded-cookie", File.ReadAllText(restoredEnterprise));

            restore = target.Transfer.PrepareRestore(protectedPackage);
            Assert.Null(restore.UnlockLoginStates!(passphrase, true));
            Assert.Contains("恢复 1 份，沿用本机 1 份", restore.Apply());
            var restoredPersonal = KuaishouPersonalConfig.ReadAuthStatePath(personalJob, target.Settings);
            Assert.Contains("personal-cookie", File.ReadAllText(restoredPersonal));
            Assert.Contains("existing-cookie", File.ReadAllText(targetPath));
            Assert.Equal(targetPath, KuaishouPersonalConfig.ReadAuthStatePath(
                new PublishJob { AccountId = personalJob.AccountId, Platform = PublishPlatform.KuaishouEnterpriseRevenue },
                target.Settings));

            var legacy = target.Transfer.PrepareRestore(export.Data);
            Assert.Null(legacy.UnlockLoginStates);
            legacy.Apply();
            Assert.Equal(restoredPersonal, KuaishouPersonalConfig.ReadAuthStatePath(personalJob, target.Settings));
        }
        finally { root.Delete(recursive: true); }
    }

    private static string FixtureState(string value) => $$"""
        {"cookies":[
            {"name":"fixture","value":"{{value}}","domain":".kuaishou.com","path":"/","expires":-1},
            {"name":"fixture","value":"excluded-cookie","domain":"not-kuaishou.com","path":"/","expires":-1}],"origins":[]}
        """;

    [Fact]
    public void RestoreSkipsAProfileIdThatBelongsToAnotherPlatformIdentity()
    {
        var root = Directory.CreateTempSubdirectory("ks-cloud-conflict-");
        try
        {
            var target = new Fixture(root.FullName);
            target.Add(new PublishAccount { Id = "acct-a", Name = "本机", KuaishouAccountEdition = "personal" },
                new KuaishouPersonalConfig { KuaishouId = "111", EpisodePrice = "0.11" });
            var data = Encoding.UTF8.GetBytes("""
                {"version":1,"accounts":[{"id":"acct-a","name":"云端","edition":"personal",
                    "config":{"KuaishouId":"222","EpisodePrice":"0.55"}}]}
                """);
            var plan = target.Transfer.PrepareRestore(data);
            Assert.Contains("身份冲突，跳过", plan.Summary);
            plan.Apply();
            var account = Assert.Single(target.ReadAccounts());
            Assert.Equal("本机", account.Name);
            Assert.Equal("0.11", KuaishouPersonalConfig.ReadEditionSettings(target.Settings, account.Id, PublishPlatform.KuaishouPersonalRevenue)!.EpisodePrice);
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class Fixture
    {
        private readonly PlatformDatabase _db;
        public AccountJsonSettingStore Settings { get; }
        public KuaishouAccountAiStore Ai { get; }
        public VideoDedupTemplateCatalog Templates { get; }
        public KuaishouCloudConfigTransfer Transfer { get; }

        public Fixture(string root)
        {
            _db = new PlatformDatabase(Path.Combine(root, "test.db"));
            PlatformDatabaseInitializer.EnsureMainDatabase(_db);
            Settings = new AccountJsonSettingStore(_db);
            Ai = new KuaishouAccountAiStore(new SecureBlobStore(_db), new FixtureProtector());
            Templates = new VideoDedupTemplateCatalog(root);
            Transfer = new KuaishouCloudConfigTransfer(_db, Ai, Templates);
        }

        public IReadOnlyList<PublishAccount> ReadAccounts()
        {
            var accounts = new AccountStore(_db, "");
            accounts.Load();
            return accounts.Accounts;
        }

        public void Add(PublishAccount account, KuaishouPersonalConfig config)
        {
            using var connection = _db.Open();
            using var tx = connection.BeginTransaction();
            AccountStore.SaveInTransaction(tx, account);
            KuaishouPersonalConfig.SaveSyncedConfig(tx, account.Id, config, config);
            tx.Commit();
        }
    }

    private sealed class FixtureProtector : IDataProtector
    {
        public byte[] Protect(byte[] value) => value;
        public byte[] Unprotect(byte[] value) => value;
    }
}
