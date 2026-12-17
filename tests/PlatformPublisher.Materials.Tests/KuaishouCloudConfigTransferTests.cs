using System.Text;
using System.Security.Cryptography;
using CloudDirectoryConflict = TikTokPublisher.Core.Services.CloudDirectoryConflict;
using KuaishouCloudConfigRestore = TikTokPublisher.Core.Services.KuaishouCloudConfigRestore;
using KuaishouRestoreChoice = TikTokPublisher.Core.Services.KuaishouRestoreChoice;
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
    public void RestoringOldKeysSkipsExistingSharedAndDedicatedKeys()
    {
        const string shared = "https://shared.example/api/v3";
        const string own = "https://own.example/v1";
        const string missing = "https://other.example/v1";
        var platform = new TikTokPublisher.Core.Services.PlatformAiKeyConfiguration
        {
            SharedServiceKeys = [new("https://shared.example", "new-key")]
        };
        var overrides = new Dictionary<string, string> { [own] = "user-key" };
        var backup = KuaishouCloudConfigTransfer.RestoreBackupKeys(overrides, null,
            new() { [shared] = "old", [own] = "old", [missing] = "fallback" }, [shared, own, missing], platform);
        Assert.Equal(missing, Assert.Single(backup!).Key);
        Assert.Equal("user-key", overrides[own]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalTransferImportsOnlySelectedProfilesIntoIndependentRoot(bool secrets)
    {
        var root = Directory.CreateTempSubdirectory("ks-workspace-");
        try
        {
            var source = new Fixture(root.CreateSubdirectory("A").FullName);
            var target = new Fixture(root.CreateSubdirectory("B").FullName);
            var platform = PublishPlatform.KuaishouPersonalRevenue;
            foreach (var id in new[] { "acct", "other" })
                source.Add(new PublishAccount { Id = id, Name = id, KuaishouAccountEdition = "personal" },
                    new KuaishouPersonalConfig { KuaishouId = id == "acct" ? "42" : "43", KuaishouNickname = "示例剧场" });
            source.Ai.Save("acct", new KuaishouAccountAiOptions { PublishPrompt = "示例提示词" });
            source.Credentials.Save("acct", platform, new KuaishouCredentials("", "", "", "")
                { LoginPhone = "13200000000", LoginPassword = "test-only-password" });
            var ids = new HashSet<string> { "acct" };
            var package = source.Transfer.ExportSelected(ids, secrets);
            Assert.Equal(secrets, Encoding.UTF8.GetString(Assert.Single(package.Accounts).Data).Contains("test-only-password"));
            Assert.False(Assert.Single(target.Transfer.Preview(package)).Exists);
            await target.Transfer.ImportAsync(package, ids, root.FullName, false, secrets, default);
            var saved = Assert.Single(target.ReadAccounts());
            Assert.True(Directory.Exists(Path.Combine(saved.KuaishouPersonalWorkRootDirectory, "archive")));
            Assert.Equal("示例提示词", target.Ai.Load(saved.Id).PublishPrompt);
            Assert.Equal(secrets, target.Credentials.Load(saved.Id, platform).LoginPassword == "test-only-password");
            Assert.True(Assert.Single(target.Transfer.Preview(package)).Exists);
            await target.Transfer.ImportAsync(package, ids, root.FullName, false, secrets, default);
            Assert.Single(target.ReadAccounts());
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("enterprise", PublishPlatform.KuaishouEnterpriseRevenue, false)]
    [InlineData("personal", PublishPlatform.KuaishouPersonalRevenue, false)]
    [InlineData("enterprise", PublishPlatform.KuaishouEnterpriseRevenue, true)]
    [InlineData("personal", PublishPlatform.KuaishouPersonalRevenue, true)]
    public async Task NewComputerRestoresAccountProtectedPackageAndUsesNicknameWorkspace(string edition, PublishPlatform platform, bool local)
    {
        var root = Directory.CreateTempSubdirectory("ks-switch-");
        try
        {
            var source = new Fixture(root.CreateSubdirectory("source").FullName);
            var target = new Fixture(root.CreateSubdirectory("target").FullName);
            var pdf = Path.Combine(root.FullName, "source", "agreement.pdf");
            var state = Path.Combine(root.FullName, "source", "session.json");
            await File.WriteAllBytesAsync(pdf, "%PDF-1.7\nexample\n%%EOF"u8.ToArray());
            await File.WriteAllTextAsync(state, FixtureState("fixture-cookie"));
            source.Add(new PublishAccount { Id = "acct", Name = "旧档案", KuaishouAccountEdition = edition },
                new KuaishouPersonalConfig
                {
                    KuaishouId = "101", KuaishouNickname = "幻影剧场", NativeProducerName = "测试制片",
                    NativeProducerGender = "女", CommitmentPdfPath = pdf, AuthStatePath = state,
                    RevenueShareHeadless = true, KeepBrowserOpenOnFailure = true, SubmitPreCheckWaitSeconds = 5
                });
            source.Credentials.Save("acct", platform, new KuaishouCredentials("", "", "", "")
                { LoginPhone = "13200000000", LoginPassword = "fixture-password" });
            source.Ai.Save("acct", new KuaishouAccountAiOptions
            {
                TextPresetId = "t", TextPresets = [new("t", "文本", "https://test.example/v1", "test", 45)],
                TextKeys = { ["https://test.example/v1"] = "fixture-ai-key" },
                ImagePresetId = "i", ImagePresets = [new("i", "图片", "https://test.example/img", "test", "doubao", "3:4", "2K")],
                ImageKeys = { ["https://test.example/img"] = "fixture-image-key" }
            });
            var binding = VideoDedupTemplateAccount.ForKuaishou("acct");
            var preset = source.Templates.Load().DefaultFor(binding).Preset.Clone();
            preset.TrimStartSeconds += 1;
            source.Templates.SaveAccountConfiguration(binding, null, "换机模板", preset);
            var workspace = root.CreateSubdirectory("workspace").FullName;
            var ids = new HashSet<string> { "acct" };
            var key = RandomNumberGenerator.GetBytes(32);
            byte[] bytes = [];
            if (local)
            {
                var package = source.Transfer.ExportSelected(ids, true);
                var path = Path.Combine(root.FullName, "transfer.yfconfig");
                package.Save(path, "fixture-passphrase");
                File.Delete(pdf);
                File.Delete(state);
                package = TikTokPublisher.Core.Services.WorkspacePackage.Load(path, "快手", "fixture-passphrase");
                await target.Transfer.ImportAsync(package, ids, workspace, false, true, default);
            }
            else
            {
                var export = source.Transfer.Export()!;
                var envelope = RandomNumberGenerator.GetBytes(60);
                bytes = export.ProtectForAccount!(key.ToArray(), envelope);
                var wire = Encoding.UTF8.GetString(bytes);
                foreach (var secret in new[] { "fixture-password", "fixture-ai-key", "fixture-image-key", "fixture-cookie", "13200000000", Convert.ToBase64String(key) })
                    Assert.DoesNotContain(secret, wire);
                var plan = await target.Transfer.PrepareRestoreAsync(bytes, (_, ct) => File.ReadAllBytesAsync(pdf, ct), default);
                Assert.Null(plan.UnlockLoginStates);
                Assert.Equal(envelope, plan.WrappedKey);
                Assert.Throws<InvalidDataException>(() => plan.UnlockForAccount!(new byte[32]));
                Assert.Throws<InvalidOperationException>(() => plan.Apply());
                Assert.Empty(target.ReadAccounts());
                plan.UnlockForAccount!(key.ToArray());
                plan.Options.RestoreDirectories = true;
                CloudDirectoryConflict.SelectKuaishouRoot(plan.Directories, workspace);
                Assert.Empty(Directory.EnumerateFileSystemEntries(workspace));
                plan.Apply();
            }
            var expected = Path.Combine(workspace, "幻影剧场");
            var item = Assert.Single(target.ReadAccounts());
            Assert.Equal(expected, KuaishouAccountDirectories.WorkRoot(item, platform));
            Assert.Equal(Path.Combine(expected, "archive"), KuaishouAccountDirectories.SavedPaths(item, platform).Archive);
            Assert.True(Directory.Exists(Path.Combine(expected, "archive")));
            var job = new PublishJob { AccountId = item.Id, Platform = platform };
            var restored = KuaishouPersonalConfig.ReadPortableConfigSource(job, target.Settings);
            Assert.True(File.Exists(restored.CommitmentPdfPath));
            Assert.NotEqual(pdf, restored.CommitmentPdfPath);
            Assert.Equal(Path.Combine(workspace, "云帆资料", "local", "承诺函", "幻影剧场_101.pdf"), restored.CommitmentPdfPath);
            Assert.Equal(("测试制片", "女"), restored.NativeProducerCredit);
            Assert.True(restored.RevenueShareHeadless && restored.KeepBrowserOpenOnFailure);
            Assert.Equal(5, restored.SubmitPreCheckWaitSeconds);
            var imported = target.Ai.Load(item.Id);
            Assert.Empty(imported.TextKeys);
            Assert.Empty(imported.ImageKeys);
            var fallback = KuaishouAccountAiSettings.Apply(new(), imported, null);
            Assert.Equal("fixture-ai-key", fallback.AiTextApiKey);
            Assert.Equal("fixture-image-key", fallback.ImageModelApiKey);
            var platformKeys = new TikTokPublisher.Core.Services.PlatformAiKeyConfiguration
            {
                SharedServiceKeys = [new("https://test.example", "new-shared-key")]
            };
            var shared = KuaishouAccountAiSettings.Apply(new(), imported, platformKeys);
            Assert.Equal("new-shared-key", shared.AiTextApiKey);
            Assert.Equal("new-shared-key", shared.ImageModelApiKey);
            var reexport = target.Transfer.ExportSelected(ids, false);
            var plain = Encoding.UTF8.GetString(Assert.Single(reexport.Accounts).Data);
            Assert.DoesNotContain("fixture-ai-key", plain);
            Assert.DoesNotContain("fixture-image-key", plain);
            Assert.Equal(preset.Fingerprint(), target.Templates.Load().DefaultFor(binding).Preset.Fingerprint());
            Assert.Equal("fixture-password", target.Credentials.Load(item.Id, platform).LoginPassword);
            Assert.Contains("fixture-cookie", await File.ReadAllTextAsync(KuaishouPersonalConfig.ReadAuthStatePath(job, target.Settings)));
            if (local) return;
            var again = await target.Transfer.PrepareRestoreAsync(bytes, (_, _) => throw new Exception("重复下载 PDF"), default);
            again.UnlockForAccount!(key.ToArray());
            again.Options.RestoreDirectories = true;
            CloudDirectoryConflict.SelectKuaishouRoot(again.Directories, workspace);
            again.Apply();
            Assert.Equal(2, Directory.GetDirectories(workspace).Length);
            Assert.Single(Directory.GetFiles(Path.Combine(workspace, "云帆资料"), "*.pdf", SearchOption.AllDirectories));
            Assert.Equal(restored.CommitmentPdfPath, KuaishouPersonalConfig.ReadPortableConfigSource(job, target.Settings).CommitmentPdfPath);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalExpiredSessionDoesNotBlockImportOrOverrideOptOut(bool restoreSecrets)
    {
        var root = Directory.CreateTempSubdirectory("ks-expired-");
        try
        {
            var from = new LocalSettings();
            from.Settings.DramaSourceChain = "hghigh";
            from.Settings.HghighAccount = "fixture-downloader";
            var to = new LocalSettings();
            to.Settings.HghighAccount = "local";
            var source = new Fixture(root.CreateSubdirectory("source").FullName, from);
            var target = new Fixture(root.CreateSubdirectory("target").FullName, to);
            var state = Path.Combine(root.FullName, "session.json");
            await File.WriteAllTextAsync(state, FixtureState("expired"));
            source.Add(new PublishAccount { Id = "acct", Name = "账号", KuaishouAccountEdition = "personal" },
                new KuaishouPersonalConfig { AuthStatePath = state });
            var platform = PublishPlatform.KuaishouPersonalRevenue;
            source.Credentials.Save("acct", platform, new KuaishouCredentials("", "", "", "")
                { LoginPhone = "13200000000", LoginPassword = "fixture-password" });
            var ids = new HashSet<string> { "acct" };
            var package = source.Transfer.ExportSelected(ids, true);
            var entry = Assert.Single(package.Accounts);
            var payload = System.Text.Json.Nodes.JsonNode.Parse(entry.Data)!;
            payload["files"]!["assets"]!["state"] = Convert.ToBase64String(
                Encoding.UTF8.GetBytes(FixtureState("expired").Replace("-1", "1")));
            package.Accounts[0] = entry with { Data = Encoding.UTF8.GetBytes(payload.ToJsonString()) };
            var result = await target.Transfer.ImportAsync(package, ids, root.FullName, false, restoreSecrets, default);
            Assert.Single(target.ReadAccounts());
            Assert.Contains("缺少承诺函", result);
            if (restoreSecrets) Assert.Contains("已失效或无法读取 1 份", result);
            Assert.Equal(restoreSecrets, target.Credentials.Load("acct", platform).LoginPassword == "fixture-password");
            Assert.Equal(restoreSecrets ? "fixture-downloader" : "local", to.Settings.HghighAccount);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoresDownloadAndTemplateAssetsUsingNewMachinePaths(bool local)
    {
        var root = Directory.CreateTempSubdirectory("ks-switch-assets-");
        try
        {
            var from = new LocalSettings();
            var to = new LocalSettings();
            from.Settings.DramaSourceChain = "hghigh";
            from.Settings.HghighAccount = "fixture-downloader";
            from.Settings.HghighPassword = "fixture-downloader-secret";
            from.Settings.HghighDeviceId = "source-device";
            to.Settings.HghighDeviceId = "target-device";
            var source = new Fixture(root.CreateSubdirectory("source").FullName, from);
            var target = new Fixture(root.CreateSubdirectory("target").FullName, to);
            var seal = Path.Combine(root.FullName, "stamp.png");
            File.WriteAllBytes(seal, [137, 80, 78, 71, 13, 10, 26, 10]);
            var doc = Path.Combine(root.FullName, "example.docx");
            using (var zip = System.IO.Compression.ZipFile.Open(doc, System.IO.Compression.ZipArchiveMode.Create))
                zip.CreateEntry("word/document.xml");
            var imageTemplate = root.CreateSubdirectory("template");
            File.Copy(seal, Path.Combine(imageTemplate.FullName, "page.png"));
            File.WriteAllText(Path.Combine(imageTemplate.FullName, "template.json"),
                """{"id":"image-template-project-image-10","name":"模板","count":1,"templates":[{"file":"page.png","regions":{}}]}""");
            source.Add(new PublishAccount { Id = "acct", Name = "账号", KuaishouAccountEdition = "enterprise" },
                new KuaishouPersonalConfig { CommitmentTemplateDocxPath = doc, CommitmentSealPath = seal,
                    RestoredProjectImageRoot = imageTemplate.FullName });
            if (local)
            {
                source.Add(new PublishAccount { Id = "another", Name = "另外", KuaishouAccountEdition = "personal" }, new());
                var ids = new HashSet<string> { "acct", "another" };
                var plain = source.Transfer.ExportSelected(ids, false);
                Assert.All(plain.Accounts, a => Assert.DoesNotContain("fixture-downloader-secret", Encoding.UTF8.GetString(a.Data)));
                var package = source.Transfer.ExportSelected(ids, true);
                await target.Transfer.ImportAsync(package, new HashSet<string> { "acct" }, root.FullName, false, true, default);
                Assert.Single(target.ReadAccounts());
            }
            else
            {
                var key = RandomNumberGenerator.GetBytes(32);
                var data = source.Transfer.Export()!.ProtectForAccount!(key.ToArray(), RandomNumberGenerator.GetBytes(60));
                Assert.DoesNotContain("fixture-downloader-secret", Encoding.UTF8.GetString(data));
                var plan = target.Transfer.PrepareRestore(data);
                plan.UnlockForAccount!(key);
                plan.Apply();
            }
            var config = KuaishouPersonalConfig.ReadPortableConfigSource(new PublishJob
                { AccountId = "acct", Platform = PublishPlatform.KuaishouEnterpriseRevenue }, target.Settings);
            Assert.Equal(File.ReadAllBytes(doc), File.ReadAllBytes(config.CommitmentTemplateDocxPath));
            Assert.Equal(File.ReadAllBytes(seal), File.ReadAllBytes(config.CommitmentSealPath));
            Assert.True(File.Exists(Path.Combine(config.RestoredProjectImageRoot, "page.png")));
            Assert.Equal("fixture-downloader-secret", to.Settings.HghighPassword);
            Assert.Equal("target-device", to.Settings.HghighDeviceId);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void NewFoldersAreDistinctSafeAndLeaveExistingProjectsAlone()
    {
        var root = Directory.CreateTempSubdirectory("ks-folder-");
        try
        {
            root.CreateSubdirectory("已有项目");
            CloudDirectoryConflict[] choices =
            [
                new("1", "旧名", "", "", true) { Nickname = "同名" },
                new("2", "同名", "", "", true) { Nickname = "同名", KuaishouId = "12345678" },
                new("3", "已有项目", "", "", true),
                new("4", "备用", "", "", true) { Nickname = "../A:B*?" },
                new("5", "备用", "", "", true) { Nickname = "CON" },
            ];
            CloudDirectoryConflict.SelectKuaishouRoot(choices, root.FullName);
            Assert.Equal("同名", Path.GetFileName(choices[0].Selected));
            Assert.Equal("同名-345678", Path.GetFileName(choices[1].Selected));
            Assert.Equal(5, choices.Select(item => item.Selected).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            foreach (var choice in choices)
            {
                Assert.Equal(root.FullName, Path.GetDirectoryName(choice.Selected));
                choice.PrepareSelectedDirectory();
                Assert.True(Directory.Exists(Path.Combine(choice.Selected, "archive")));
            }
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(root.FullName, "已有项目")));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task LegacyPdfCacheIsReusableWithoutRedownloadingOrMovingOriginal()
    {
        using var root = new TemporaryRestoreDirectory();
        var source = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "source")).FullName);
        var target = new Fixture(root.Path);
        var content = "%PDF-1.7\nlegacy"u8.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        var old = Path.Combine(Directory.CreateDirectory(Path.Combine(root.Path, "cloud-commitment-pdfs")).FullName, hash + ".pdf");
        await File.WriteAllBytesAsync(old, content);
        source.Add(new PublishAccount { Id = "acct", Name = "示例", KuaishouAccountEdition = "personal" },
            new KuaishouPersonalConfig { CommitmentPdfPath = old, KuaishouId = "12345" });
        var plan = await target.Transfer.PrepareRestoreAsync(source.Transfer.Export()!.Data,
            (_, _) => throw new Exception("不应重新下载"), default);
        plan.Options.RestoreDirectories = true;
        CloudDirectoryConflict.SelectKuaishouRoot(plan.Directories, root.Path);
        plan.Apply();
        var restored = KuaishouPersonalConfig.ReadEditionSettings(target.Settings, "acct", PublishPlatform.KuaishouPersonalRevenue)!;
        Assert.Equal("示例_2345.pdf", Path.GetFileName(restored.CommitmentPdfPath));
        Assert.Equal(content, File.ReadAllBytes(restored.CommitmentPdfPath));
        Assert.Equal(content, File.ReadAllBytes(old));
    }

    [Fact]
    public void ShortPdfNamesReuseOnlyIdenticalContentAndNeverOverwriteNamesakes()
    {
        using var root = new TemporaryRestoreDirectory();
        var source = Path.Combine(root.Path, "source.pdf");
        string Copy(string body)
        {
            File.WriteAllText(source, "%PDF-1.7\n" + body);
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source))).ToLowerInvariant();
            return KuaishouCloudConfigTransfer.CopyCommitmentPdf(root.Path, "开心/剧场", "12347245", "acct", source, hash);
        }
        var first = Copy("first");
        Assert.Equal("开心_剧场_7245.pdf", Path.GetFileName(first));
        var second = Copy("updated");
        Assert.Equal("开心_剧场_7245_2.pdf", Path.GetFileName(second));
        Assert.Equal(second, Copy("updated"));
        Assert.Equal("%PDF-1.7\nfirst", File.ReadAllText(first));
        Assert.Equal("%PDF-1.7\nupdated", File.ReadAllText(second));
    }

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
    public void RestoreOffersSeparateWorkspaceAndArchiveChoices()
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
            var choice = Assert.Single(plan.Directories, item => !item.IsArchive);
            var archive = Assert.Single(plan.Directories, item => item.IsArchive);
            Assert.Equal(localArchive, archive.Selected);
            Assert.Equal(localWork, choice.Selected);
            choice.Select(cloudWork);
            plan.Options.RestoreDirectories = true;
            plan.Apply();
            var account = Assert.Single(target.ReadAccounts());
            Assert.Equal(cloudWork, account.KuaishouEnterpriseWorkRootDirectory);
            Assert.Equal(localArchive, account.KuaishouEnterpriseArchiveRootDirectory);
            var next = target.Transfer.PrepareRestore(source.Transfer.Export()!.Data);
            next.Options.RestoreDirectories = true;
            next.Directories.Single(item => item.IsArchive).Select(cloudArchive);
            next.Apply();
            Assert.Equal(cloudArchive, Assert.Single(target.ReadAccounts()).KuaishouEnterpriseArchiveRootDirectory);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void CloudSyncSkipsLocalDirectoriesByDefaultEvenWhenAccountsAreShared()
    {
        using var root = new TemporaryRestoreDirectory();
        var machineA = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "machine-a")).FullName);
        var machineB = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "machine-b")).FullName);
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(root.Path, name)).FullName;
        var workA = Folder("work-a");
        var workB = Folder("work-b");
        var archiveA = Folder("archive-a");
        var archiveB = Folder("archive-b");
        void Add(Fixture fixture, string work, string archive, string price) =>
            fixture.Add(new PublishAccount { Id = "same-account", Name = "快手账号", KuaishouAccountEdition = "personal",
                KuaishouPersonalWorkRootDirectory = work, KuaishouPersonalArchiveRootDirectory = archive },
                new KuaishouPersonalConfig { KuaishouId = "123456", EpisodePrice = price });
        Add(machineA, workA, archiveA, "0.11");
        Add(machineB, workB, archiveB, "0.22");
        var key = new byte[32];
        var envelope = new byte[60];
        var initial = machineA.Transfer.ExportCloudSelected(null, includeDirectories: true)!.ProtectForAccount!(key, envelope);
        var upload = machineB.Transfer.Export()!;
        var raw = Encoding.UTF8.GetString(upload.Data);
        Assert.DoesNotContain("work-b", raw);
        Assert.DoesNotContain("archive-b", raw);
        var merged = upload.MergeBackup!(initial, key, new HashSet<string>(), key, envelope);

        var downloadA = machineA.Transfer.PrepareRestore(merged);
        var downloadB = machineB.Transfer.PrepareRestore(merged);
        Assert.False(downloadA.Options.RestoreDirectories);
        Assert.False(downloadB.Options.RestoreDirectories);
        Assert.Equal(workA, downloadB.Directories.Single(item => !item.IsArchive).Cloud);
        Assert.Equal(archiveA, downloadB.Directories.Single(item => item.IsArchive).Cloud);
        foreach (var choice in downloadB.Directories) choice.Select(choice.Cloud);
        downloadA.UnlockForAccount!(key);
        downloadB.UnlockForAccount!(key);
        downloadA.Apply();
        downloadB.Apply();
        Assert.Equal(workA, Assert.Single(machineA.ReadAccounts()).KuaishouPersonalWorkRootDirectory);
        Assert.Equal(archiveA, Assert.Single(machineA.ReadAccounts()).KuaishouPersonalArchiveRootDirectory);
        Assert.Equal(workB, Assert.Single(machineB.ReadAccounts()).KuaishouPersonalWorkRootDirectory);
        Assert.Equal(archiveB, Assert.Single(machineB.ReadAccounts()).KuaishouPersonalArchiveRootDirectory);
        Assert.Equal("0.22", KuaishouPersonalConfig.ReadEditionSettings(machineA.Settings, "same-account",
            PublishPlatform.KuaishouPersonalRevenue)!.EpisodePrice);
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
            var work = plan.Directories.Where(item => !item.IsArchive).ToDictionary(item => item.AccountId);
            Assert.Equal(2, work.Count);
            plan.Options.RestoreDirectories = true;
            TikTokPublisher.Core.Services.CloudDirectoryConflict.SelectKuaishouRoot(plan.Directories, shared);
            Assert.Empty(Directory.EnumerateFileSystemEntries(shared));
            plan.Apply();
            var saved = target.ReadAccounts().ToDictionary(a => a.Id);
            Assert.Equal(work["personal"].Selected, saved["personal"].KuaishouPersonalWorkRootDirectory);
            Assert.Equal(work["enterprise"].Selected, saved["enterprise"].KuaishouEnterpriseWorkRootDirectory);
            Assert.NotEqual(work["personal"].Selected, work["enterprise"].Selected);
            Assert.All(work.Values, item => Assert.True(Directory.Exists(item.Selected)));
            Assert.Equal(Path.Combine(shared, "personal", "archive"), saved["personal"].KuaishouPersonalArchiveRootDirectory);
            Assert.True(Directory.Exists(saved["enterprise"].KuaishouEnterpriseArchiveRootDirectory));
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

            var payload = Assert.IsType<TikTokPublisher.Core.Services.KuaishouCloudConfigExport>(
                source.Transfer.ExportCloudSelected(null, includeDirectories: true));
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
                new KuaishouPersonalConfig { KuaishouId = "1001", KuaishouNickname = "个人剧场", AuthStatePath = personalPath });
            source.Add(new PublishAccount { Id = "source-enterprise", Name = "同名", KuaishouAccountEdition = "enterprise" },
                new KuaishouPersonalConfig { KuaishouId = "1002", AuthStatePath = enterprisePath });
            target.Add(new PublishAccount { Id = "target-personal", Name = "本机", KuaishouAccountEdition = "personal" },
                new KuaishouPersonalConfig { KuaishouId = "1001", KuaishouNickname = "个人剧场", AuthStatePath = targetPath });

            var export = Assert.IsType<TikTokPublisher.Core.Services.KuaishouCloudConfigExport>(source.Transfer.Export());
            Assert.Equal(2, export.LoginStateCount);
            var protectedPackage = export.ProtectLoginStates!(passphrase);
            var cloudJson = Encoding.UTF8.GetString(protectedPackage);
            // Older backups carried only the total snapshot count.
            var legacyPackage = System.Text.Json.Nodes.JsonNode.Parse(cloudJson)!.AsObject();
            var legacyMetadata = legacyPackage["loginStates"]!.AsObject();
            legacyMetadata.Remove("sessionCount");
            legacyMetadata.Remove("credentialCount");
            protectedPackage = Encoding.UTF8.GetBytes(legacyPackage.ToJsonString());
            target.Credentials.Save("target-personal", PublishPlatform.KuaishouPersonalRevenue,
                new KuaishouCredentials("", "", "", "") { LoginPhone = "13200000001", LoginPassword = "keep-local" });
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
            Assert.Equal("keep-local", target.Credentials.Load("target-personal", PublishPlatform.KuaishouPersonalRevenue).LoginPassword);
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

    [Theory]
    [InlineData("personal", PublishPlatform.KuaishouPersonalRevenue)]
    [InlineData("enterprise", PublishPlatform.KuaishouEnterpriseRevenue)]
    public void CredentialsTravelOnlyInEncryptedBackupAndRestoreByPlatformId(string edition, PublishPlatform platform)
    {
        const string phrase = "fixture-only-backup";
        const string phone = "13200000000";
        const string password = "fixture-login-secret";
        var root = Directory.CreateTempSubdirectory("ks-cloud-credentials-");
        try
        {
            var source = new Fixture(root.CreateSubdirectory("source").FullName);
            var target = new Fixture(root.CreateSubdirectory("target").FullName);
            source.Add(new PublishAccount { Id = "origin", Name = "原账号", KuaishouAccountEdition = edition },
                new KuaishouPersonalConfig { KuaishouId = "101", KuaishouNickname = "快手剧场", LoginPhone = phone, EpisodePrice = "0.35" });
            source.Credentials.Save("origin", platform, new KuaishouCredentials("private-key", "", "", "")
                { LoginPhone = phone, LoginPassword = password });
            target.Add(new PublishAccount { Id = "local", Name = "本机", KuaishouAccountEdition = edition },
                new KuaishouPersonalConfig { KuaishouId = "101", KuaishouNickname = "快手剧场", LoginPhone = "13200000001", EpisodePrice = "0.12" });
            target.Credentials.Save("local", platform, new KuaishouCredentials("local-key", "", "local-token", "")
                { LoginPhone = "13200000001", LoginPassword = "previous" });

            var export = source.Transfer.Export()!;
            Assert.Equal(1, export.CredentialCount);
            Assert.Equal(0, export.LoginStateCount);
            var data = export.ProtectLoginStates!(phrase);
            foreach (var bytes in new[] { export.Data, data })
            {
                var json = Encoding.UTF8.GetString(bytes);
                Assert.DoesNotContain(phone, json);
                Assert.DoesNotContain(password, json);
                Assert.DoesNotContain("private-key", json);
                Assert.DoesNotContain(phrase, json);
            }

            var restore = target.Transfer.PrepareRestore(data);
            Assert.False(restore.Options.Sessions);
            Assert.True(restore.Options.Credentials);
            Assert.NotNull(restore.UnlockLoginStates!("wrong", true));
            Assert.Throws<InvalidOperationException>(() => restore.Apply());
            Assert.Equal("previous", target.Credentials.Load("local", platform).LoginPassword);
            restore.Options.PublishSettings = false;
            Assert.Null(restore.UnlockLoginStates(phrase, false));
            restore.Apply();
            Assert.Equal("local", Assert.Single(target.ReadAccounts()).Id);
            var config = KuaishouPersonalConfig.ReadEditionSettings(target.Settings, "local", platform)!;
            Assert.Equal("0.12", config.EpisodePrice);
            Assert.Empty(config.LoginPhone);
            var saved = target.Credentials.Load("local", platform);
            Assert.Equal(phone, saved.LoginPhone);
            Assert.Equal(password, saved.LoginPassword);
            Assert.Equal("local-key", saved.AppSecret);
            Assert.Equal("local-token", saved.AccessToken);
            Assert.Equal(1, target.Transfer.Export()!.CredentialCount);

            var skip = target.Transfer.PrepareRestore(data);
            skip.Options.Credentials = false;
            target.Credentials.Save("local", platform, saved with { LoginPassword = "changed" });
            skip.Apply();
            Assert.Equal("changed", target.Credentials.Load("local", platform).LoginPassword);
            Assert.Equal("0.35", KuaishouPersonalConfig.ReadEditionSettings(target.Settings, "local", platform)!.EpisodePrice);
            target.Transfer.PrepareRestore(export.Data).Apply();
            Assert.Equal("changed", target.Credentials.Load("local", platform).LoginPassword);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void MixedBackupRestoresSessionsIndependentlyAndRollsBackCredentialsOnFailure()
    {
        const string phrase = "fixture-mixed-passphrase";
        var root = Directory.CreateTempSubdirectory("ks-mixed-");
        try
        {
            var source = new Fixture(root.CreateSubdirectory("source").FullName);
            var destination = root.CreateSubdirectory("target").FullName;
            var target = new Fixture(destination);
            var state = Path.Combine(root.FullName, "source-state.json");
            File.WriteAllText(state, FixtureState("new-session"));
            var edition = PublishPlatform.KuaishouPersonalRevenue;
            source.Add(new PublishAccount { Id = "source", Name = "源", KuaishouAccountEdition = "personal" },
                new KuaishouPersonalConfig { KuaishouId = "321", KuaishouNickname = "快手剧场", AuthStatePath = state });
            target.Add(new PublishAccount { Id = "local", Name = "本机", KuaishouAccountEdition = "personal" },
                new KuaishouPersonalConfig { KuaishouId = "321", KuaishouNickname = "快手剧场" });
            source.Credentials.Save("source", edition, new KuaishouCredentials("", "", "", "")
                { LoginPhone = "13200000002", LoginPassword = "new-password" });
            target.Credentials.Save("local", edition, new KuaishouCredentials("", "", "", "")
                { LoginPhone = "13200000001", LoginPassword = "previous-password" });
            var export = source.Transfer.Export()!;
            Assert.Equal(1, export.LoginStateCount);
            Assert.Equal(1, export.CredentialCount);
            var plan = target.Transfer.PrepareRestore(export.ProtectLoginStates!(phrase));
            Assert.Null(plan.UnlockLoginStates!(phrase, true));
            var blocker = Path.Combine(destination, "cloud-login-states");
            File.WriteAllText(blocker, "blocked");
            Assert.ThrowsAny<IOException>(() => plan.Apply());
            Assert.Equal("previous-password", target.Credentials.Load("local", edition).LoginPassword);
            File.Delete(blocker);
            plan.Options.Credentials = false;
            plan.Options.PublishSettings = false;
            Assert.Contains("登录状态恢复 1 份", plan.Apply());
            Assert.Equal("previous-password", target.Credentials.Load("local", edition).LoginPassword);
            var job = new PublishJob { AccountId = "local", Platform = edition };
            var restored = KuaishouPersonalConfig.ReadAuthStatePath(job, target.Settings);
            Assert.Contains("new-session", File.ReadAllText(restored));
        }
        finally { root.Delete(recursive: true); }
    }

    private static string FixtureState(string value) => $$"""
        {"cookies":[
            {"name":"fixture","value":"{{value}}","domain":".kuaishou.com","path":"/","expires":-1},
            {"name":"fixture","value":"excluded-cookie","domain":"not-kuaishou.com","path":"/","expires":-1}],"origins":[]}
        """;

    [Fact]
    public async Task RestoreCanCreateAnIndependentProfileWhenTheCloudProfileIdCollides()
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
            var conflict = Assert.Single(plan.Conflicts);
            Assert.Contains("快手 ID 不同", conflict.Reason);
            Assert.True(conflict.CanCreate);
            Assert.Empty(conflict.Targets);
            plan.Apply();
            var account = Assert.Single(target.ReadAccounts());
            Assert.Equal("本机", account.Name);
            Assert.Equal("0.11", KuaishouPersonalConfig.ReadEditionSettings(target.Settings, account.Id, PublishPlatform.KuaishouPersonalRevenue)!.EpisodePrice);
            var reviewed = await plan.ReviewAccounts!(new Dictionary<string, KuaishouRestoreChoice> { ["acct-a"] = new(true) }, true, default);
            Assert.Contains("新增 1 个", reviewed.Summary);
            var workRoot = root.CreateSubdirectory("work").FullName;
            reviewed.Options.RestoreDirectories = true;
            CloudDirectoryConflict.SelectKuaishouRoot(reviewed.Directories, workRoot);
            var reservedPath = reviewed.Directories.Single(item => !item.IsArchive).Selected;
            Directory.CreateDirectory(reservedPath);
            Assert.Throws<InvalidOperationException>(() => reviewed.Apply());
            Assert.Single(target.ReadAccounts());
            Directory.Delete(reservedPath);
            Assert.Contains("新增 1 个", reviewed.Apply());
            var created = Assert.Single(target.ReadAccounts(), item => item.Id != account.Id);
            Assert.Equal("222", KuaishouPersonalConfig.ReadEditionSettings(target.Settings, created.Id, PublishPlatform.KuaishouPersonalRevenue)!.KuaishouId);
            Assert.Equal("111", KuaishouPersonalConfig.ReadEditionSettings(target.Settings, account.Id, PublishPlatform.KuaishouPersonalRevenue)!.KuaishouId);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task EnterpriseBindingUpdatesTheConfigurationUsedByThePublisher()
    {
        using var root = new TemporaryRestoreDirectory();
        var fixture = new Fixture(root.Path);
        fixture.Add(new PublishAccount { Id = "first", Name = "编号冲突", KuaishouAccountEdition = "enterprise" },
            new KuaishouPersonalConfig { KuaishouId = "111" });
        fixture.Add(new PublishAccount { Id = "target", Name = "目标", KuaishouAccountEdition = "enterprise" },
            new KuaishouPersonalConfig { KuaishouId = "222", EpisodePrice = "0.33" });
        var plan = fixture.Transfer.PrepareRestore(Encoding.UTF8.GetBytes("""
            {"version":1,"accounts":[{"id":"first","name":"云端","edition":"enterprise",
                "config":{"KuaishouId":"222","EpisodePrice":"0.55"}}]}
            """));
        var reviewed = await plan.ReviewAccounts!(
            new Dictionary<string, KuaishouRestoreChoice> { ["first"] = new(false, "target") }, true, default);
        reviewed.Apply();
        var job = new PublishJob { AccountId = "target", Platform = PublishPlatform.KuaishouEnterpriseRevenue };
        Assert.Equal("0.55", KuaishouPersonalConfig.ReadPortableConfigSource(job, fixture.Settings).EpisodePrice);
    }

    [Fact]
    public async Task RestoreRequiresExactIdentityBindingAndRechecksTargetIdentityAndDirectory()
    {
        using var root = new TemporaryRestoreDirectory();
        var fixture = new Fixture(root.Path);
        var account = new PublishAccount { Id = "acct-b", Name = "正确档案", KuaishouAccountEdition = "personal" };
        fixture.Add(new PublishAccount { Id = "acct-a", Name = "编号冲突", KuaishouAccountEdition = "personal" },
            new KuaishouPersonalConfig { KuaishouId = "111" });
        fixture.Add(account, new KuaishouPersonalConfig { KuaishouId = "222" });
        var data = Encoding.UTF8.GetBytes("""
            {"version":1,"accounts":[{"id":"acct-a","name":"云端","edition":"personal",
                "config":{"KuaishouId":"222","KuaishouNickname":"正确档案","EpisodePrice":"0.55"}}]}
            """);
        var preview = fixture.Transfer.PrepareRestore(data);
        var conflict = Assert.Single(preview.Conflicts);
        Assert.Contains("快手身份匹配另一个档案", conflict.Reason);
        Assert.False(conflict.CanCreate);
        Assert.Equal(account.Id, Assert.Single(conflict.Targets).Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => preview.ReviewAccounts!(
            new Dictionary<string, KuaishouRestoreChoice> { ["acct-a"] = new(false, "acct-a") }, true, default));
        Task<KuaishouCloudConfigRestore> Review() => preview.ReviewAccounts!(
            new Dictionary<string, KuaishouRestoreChoice> { ["acct-a"] = new(false, account.Id) }, true, default);
        var reviewed = await Review();
        reviewed.Options.RestoreDirectories = true;
        account.KuaishouPersonalWorkRootDirectory = Directory.CreateDirectory(Path.Combine(root.Path, "moved")).FullName;
        fixture.Add(account, new KuaishouPersonalConfig { KuaishouId = "222" });
        Assert.Contains("目录已变更", Assert.Throws<InvalidOperationException>(() => reviewed.Apply()).Message);
        reviewed = await Review();
        fixture.Add(account, new KuaishouPersonalConfig { KuaishouId = "333" });
        Assert.Throws<InvalidOperationException>(() => reviewed.Apply());
        fixture.Add(account, new KuaishouPersonalConfig { KuaishouId = "222" });
        Assert.Contains("更新 1 个", (await Review()).Apply());
        Assert.Equal("0.55", KuaishouPersonalConfig.ReadEditionSettings(fixture.Settings, account.Id, PublishPlatform.KuaishouPersonalRevenue)!.EpisodePrice);
        Assert.Equal("111", KuaishouPersonalConfig.ReadEditionSettings(fixture.Settings, "acct-a", PublishPlatform.KuaishouPersonalRevenue)!.KuaishouId);
    }

    private sealed class TemporaryRestoreDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ks-cloud-bind-");
        public string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }

    [Fact]
    public void SameKuaishouIdentityRestoresIndependentlyInTwoSoftwareWorkspaces()
    {
        using var root = new TemporaryRestoreDirectory();
        var first = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "first-user")).FullName);
        var second = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "second-user")).FullName);
        const PublishPlatform platform = PublishPlatform.KuaishouPersonalRevenue;
        byte[] Backup(string name, string price) => Encoding.UTF8.GetBytes($$"""
            {"version":1,"accounts":[{"id":"same-profile","name":"{{name}}","edition":"personal",
                "config":{"KuaishouId":"2101563318","EpisodePrice":"{{price}}"} }]}
            """);
        var firstPreview = first.Transfer.PrepareRestore(Backup("张三的配置", "0.11"));
        var secondPreview = second.Transfer.PrepareRestore(Backup("李四的配置", "0.22"));
        Assert.Empty(firstPreview.Conflicts);
        Assert.Empty(secondPreview.Conflicts);
        Assert.Contains("新增 1 个", firstPreview.Apply());
        Assert.Contains("新增 1 个", secondPreview.Apply());
        Assert.Equal("张三的配置", Assert.Single(first.ReadAccounts()).Name);
        Assert.Equal("李四的配置", Assert.Single(second.ReadAccounts()).Name);
        Assert.Equal("0.11", KuaishouPersonalConfig.ReadEditionSettings(first.Settings, "same-profile", platform)!.EpisodePrice);
        Assert.Equal("0.22", KuaishouPersonalConfig.ReadEditionSettings(second.Settings, "same-profile", platform)!.EpisodePrice);
    }

    [Fact]
    public async Task RestoreRejectsSelectingMultipleCloudRowsForTheSameIdentity()
    {
        using var root = new TemporaryRestoreDirectory();
        var target = new Fixture(root.Path);
        target.Add(new PublishAccount { Id = "local", Name = "本机账号", KuaishouAccountEdition = "personal" },
            new KuaishouPersonalConfig { KuaishouId = "4321" });
        target.Add(new PublishAccount { Id = "other", Name = "正常匹配的账号", KuaishouAccountEdition = "personal" },
            new KuaishouPersonalConfig { KuaishouId = "5555", EpisodePrice = "0.33" });
        var data = Encoding.UTF8.GetBytes("""
            {"version":1,"accounts":[
                {"id":"first","name":"云端一","edition":"personal","config":{"KuaishouId":"4321","KuaishouNickname":"本机账号","EpisodePrice":"0.11"}},
                {"id":"second","name":"云端二","edition":"personal","config":{"KuaishouId":"4321","KuaishouNickname":"本机账号","EpisodePrice":"0.22"}},
                {"id":"other","name":"正常匹配的账号","edition":"personal","config":{"KuaishouId":"5555","EpisodePrice":"0.99"}}
            ]}
            """);
        var preview = target.Transfer.PrepareRestore(data);
        Assert.Equal(2, preview.Conflicts.Count);
        Assert.All(preview.Conflicts, item => Assert.Contains("当前 XINGE 用户的备份内有多条配置", item.Reason));
        var choices = new Dictionary<string, KuaishouRestoreChoice> { ["first"] = new(false, "local"), ["second"] = new(false, "local") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => preview.ReviewAccounts!(choices, false, default));
        choices.Remove("first");
        var approved = await preview.ReviewAccounts!(choices, false, default);
        Assert.Contains("更新 1 个，跳过 2 个", approved.Apply());
        Assert.Equal("0.22", KuaishouPersonalConfig.ReadEditionSettings(target.Settings, "local", PublishPlatform.KuaishouPersonalRevenue)!.EpisodePrice);
        Assert.Equal("0.33", KuaishouPersonalConfig.ReadEditionSettings(target.Settings, "other", PublishPlatform.KuaishouPersonalRevenue)!.EpisodePrice);
    }

    [Fact]
    public void DifferentNicknamesWithSameKuaishouIdStaySeparateDuringCloudUploadAndRestore()
    {
        using var root = new TemporaryRestoreDirectory();
        var old = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "old")).FullName);
        var source = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "source")).FullName);
        var target = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "target")).FullName);
        const string uid = "5720698539";
        const PublishPlatform platform = PublishPlatform.KuaishouPersonalRevenue;
        var key = new byte[32];
        var envelope = new byte[60];
        old.Add(new PublishAccount { Id = "account-a", Name = "快手账号3", KuaishouAccountEdition = "personal" },
            new KuaishouPersonalConfig { KuaishouId = uid, KuaishouNickname = "天天短剧￥", EpisodePrice = "0.11" });
        source.Add(new PublishAccount { Id = "account-b", Name = "时光剧场", KuaishouAccountEdition = "personal" },
            new KuaishouPersonalConfig { KuaishouId = uid, KuaishouNickname = uid, EpisodePrice = "0.22" });
        source.Add(new PublishAccount { Id = "account-c", Name = "小太阳剧场", KuaishouAccountEdition = "personal" },
            new KuaishouPersonalConfig { KuaishouId = uid, KuaishouNickname = uid, EpisodePrice = "0.33" });
        old.Credentials.Save("account-a", platform, new KuaishouCredentials("", "", "", "")
            { LoginPhone = "13200000001", LoginPassword = "fixture-profile-a" });
        source.Credentials.Save("account-b", platform, new KuaishouCredentials("", "", "", "")
            { LoginPhone = "13200000002", LoginPassword = "fixture-profile-b" });

        var initial = old.Transfer.Export()!.ProtectForAccount!(key, envelope);
        var merged = source.Transfer.Export()!.MergeBackup!(initial, key, new HashSet<string>(), key, envelope);
        var preview = target.Transfer.PrepareRestore(merged);
        Assert.Empty(preview.Conflicts);
        preview.UnlockForAccount!(key);
        Assert.Contains("新增 3 个", preview.Apply());
        Assert.Equal(new[] { "account-a", "account-b", "account-c" }, target.ReadAccounts().Select(account => account.Id).Order());
        string ReadPrice(string id) => KuaishouPersonalConfig.ReadEditionSettings(target.Settings, id, platform)!.EpisodePrice;
        Assert.Equal("0.11", ReadPrice("account-a"));
        Assert.Equal("0.22", ReadPrice("account-b"));
        Assert.Equal("0.33", ReadPrice("account-c"));
        Assert.Equal("fixture-profile-a", target.Credentials.Load("account-a", platform).LoginPassword);
        Assert.Equal("fixture-profile-b", target.Credentials.Load("account-b", platform).LoginPassword);
        Assert.Empty(target.Credentials.Load("account-c", platform).LoginPassword);

        var repeated = target.Transfer.PrepareRestore(merged);
        Assert.Empty(repeated.Conflicts);
        repeated.UnlockForAccount!(key);
        Assert.Contains("更新 3 个", repeated.Apply());
        Assert.Equal(3, target.ReadAccounts().Count);
    }

    [Fact]
    public void UploadPreviewMergesTwoComputersAndRequiresReviewForConcurrentEdits()
    {
        using var root = new TemporaryRestoreDirectory();
        var local = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "pc1")).FullName);
        var remote = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "pc2")).FullName);
        var key = new byte[32];
        void Set(Fixture f, string price, string series) =>
            f.Add(new PublishAccount { Id = "a", Name = "甲", KuaishouAccountEdition = "personal" },
                new KuaishouPersonalConfig { KuaishouId = "101", EpisodePrice = price, SeriesPrice = series });
        Set(local, "1", "2");
        var initial = local.Transfer.ExportCloudSelected(null, true)!.ReviewUpload!(null, null);
        var added = Assert.Single(initial.Options.Preview!().Accounts);
        Assert.True(added.Added);
        initial.Options.Selection = new Dictionary<string, HashSet<string>> { ["a"] = added.Fields.Select(f => f.Key).ToHashSet() };
        var first = initial.Build(key, new byte[60]);
        initial.SaveBaseline();
        Assert.Empty(local.Transfer.ExportCloudSelected(null, true)!.ReviewUpload!(first, key).Options.Preview!().Accounts);
        Set(remote, "1", "4");
        remote.Add(new PublishAccount { Id = "b", Name = "乙", KuaishouAccountEdition = "personal" },
            new KuaishouPersonalConfig { KuaishouId = "102", SeriesPrice = "8" });
        byte[] Cloud() => remote.Transfer.ExportCloudSelected(null, true)!.ProtectForAccount!(key, new byte[60]);
        Assert.Empty(local.Transfer.ExportCloudSelected(null, true)!.ReviewUpload!(Cloud(), key).Options.Preview!().Accounts);
        Set(local, "3", "2");
        var review = local.Transfer.ExportCloudSelected(null, true)!.ReviewUpload!(Cloud(), key);
        var field = Assert.Single(Assert.Single(review.Options.Preview!().Accounts).Fields);
        Assert.Equal("EpisodePrice", field.Key);
        Assert.Null(field.Warning);
        review.Options.Selection = new Dictionary<string, HashSet<string>> { ["a"] = ["EpisodePrice"] };
        var bytes = review.Build(key, new byte[60]);
        using var result = System.Text.Json.JsonDocument.Parse(bytes);
        var rows = result.RootElement.GetProperty("accounts").EnumerateArray().ToDictionary(x => x.GetProperty("id").GetString()!);
        Assert.Equal("3", rows["a"].GetProperty("config").GetProperty("EpisodePrice").GetString());
        Assert.Equal("4", rows["a"].GetProperty("config").GetProperty("SeriesPrice").GetString());
        Assert.Equal("8", rows["b"].GetProperty("config").GetProperty("SeriesPrice").GetString());
        Set(remote, "5", "4");
        var conflict = local.Transfer.ExportCloudSelected(null, true)!.ReviewUpload!(Cloud(), key);
        Assert.Equal("双方已修改", Assert.Single(Assert.Single(conflict.Options.Preview!().Accounts).Fields).Warning);
    }

    [Fact]
    public async Task UploadIdentityChangeOnlyReplacesVerifiedOriginalAndDropsOldCredentials()
    {
        using var root = new TemporaryRestoreDirectory();
        var cloud = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "cloud")).FullName);
        var verifiedId = "999";
        var local = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "pc")).FullName,
            verify: (state, platform, ct) =>
            {
                Assert.Equal(PublishPlatform.KuaishouPersonalRevenue, platform);
                Assert.Contains("verified-session", state);
                return Task.FromResult<string?>(verifiedId);
            });
        var path = Path.Combine(root.Path, "local.json");
        File.WriteAllText(path, FixtureState("verified-session"));
        var profile = new PublishAccount { Id = "a", Name = "小太阳剧场", KuaishouAccountEdition = "personal" };
        cloud.Add(profile, new KuaishouPersonalConfig { KuaishouId = "1238539", EpisodePrice = "2" });
        cloud.Credentials.Save("a", PublishPlatform.KuaishouPersonalRevenue, new KuaishouCredentials("", "", "", "")
            { LoginPhone = "13200000000", LoginPassword = "old-fixture" });
        local.Add(profile, new KuaishouPersonalConfig { KuaishouId = "1238493", KuaishouNickname = "小太阳剧场",
            EpisodePrice = "3", AuthStatePath = path });
        var key = new byte[32];
        var bytes = cloud.Transfer.ExportCloudSelected(null, true)!.ProtectForAccount!(key, new byte[60]);
        var review = local.Transfer.ExportCloudSelected(null, true)!.ReviewUpload!(bytes, key);
        var row = Assert.Single(review.Options.Preview!().Accounts);
        Assert.False(row.Added);
        var field = Assert.Single(row.Fields);
        Assert.Equal("identity", field.Key);
        Assert.NotNull(field.Warning);
        Assert.Contains("8539", field.Incoming);
        Assert.Contains("8493", field.Local);
        review.Options.Selection = new Dictionary<string, HashSet<string>> { ["a"] = ["identity"] };
        Assert.Throws<InvalidDataException>(() => review.Build(key, new byte[60]));
        await Assert.ThrowsAsync<InvalidDataException>(() => review.VerifyIdentityChanges!(CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => review.Build(key, new byte[60]));
        verifiedId = "1238493";
        // A different account and an unselected setting changed while the dialog was open.
        local.Add(new PublishAccount { Id = "b", Name = "其他剧场", KuaishouAccountEdition = "personal" },
            new KuaishouPersonalConfig { KuaishouId = "222" });
        local.Add(profile, new KuaishouPersonalConfig { KuaishouId = "1238493", KuaishouNickname = "小太阳剧场",
            EpisodePrice = "4", AuthStatePath = path });
        File.WriteAllText(path, FixtureState("verified-session-refreshed"));
        var fresh = local.Transfer.ExportCloudSelected(null, true)!.ReviewUpload!(bytes, key);
        Assert.Null(review.ValidateSelection(fresh));
        fresh.Options.Selection = review.Options.Selection;
        await fresh.VerifyIdentityChanges!(CancellationToken.None);
        var merged = fresh.Build(key, new byte[60]);
        using var doc = System.Text.Json.JsonDocument.Parse(merged);
        var account = Assert.Single(doc.RootElement.GetProperty("accounts").EnumerateArray());
        Assert.Equal("a", account.GetProperty("id").GetString());
        Assert.Equal("1238493", account.GetProperty("config").GetProperty("KuaishouId").GetString());
        Assert.Equal("2", account.GetProperty("config").GetProperty("EpisodePrice").GetString());
        var clean = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "clean")).FullName);
        var restored = clean.Transfer.PrepareRestore(merged);
        restored.UnlockForAccount!(key);
        var changes = Assert.Single(restored.Options.Preview!().Accounts).Fields;
        Assert.DoesNotContain(changes, f => f.Key == "credentials");
        Assert.Contains(changes, f => f.Key == "session");
        var next = local.Transfer.ExportCloudSelected(null, true)!.ReviewUpload!(merged, key);
        Assert.DoesNotContain(next.Options.Preview!().Accounts.SelectMany(r => r.Fields), f => f.Key == "identity");
    }

    [Fact]
    public void RecheckOnlyComparesSelectedFieldsAndAlwaysChecksTheTarget()
    {
        using var root = new TemporaryRestoreDirectory();
        var local = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "pc")).FullName);
        var remote = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "remote")).FullName);
        var account = new PublishAccount { Id = "a", Name = "甲剧场", KuaishouAccountEdition = "personal" };
        remote.Add(account, new KuaishouPersonalConfig { KuaishouId = "101", EpisodePrice = "1" });
        var key = new byte[32];
        var cloud = remote.Transfer.ExportCloudSelected(null, true)!.ProtectForAccount!(key, new byte[60]);
        TikTokPublisher.Core.Services.KuaishouUploadReview Preview(string price, string series, string uid = "101")
        {
            local.Add(account, new KuaishouPersonalConfig { KuaishouId = uid, EpisodePrice = price, SeriesPrice = series });
            return local.Transfer.ExportCloudSelected(null, true)!.ReviewUpload!(cloud, key);
        }
        var confirmed = Preview("2", "3");
        confirmed.Options.Selection = new Dictionary<string, HashSet<string>> { ["a"] = ["EpisodePrice"], ["unused"] = [] };
        Assert.Null(confirmed.ValidateSelection(Preview("2", "4")));
        Assert.Contains("单集价格", confirmed.ValidateSelection(Preview("4", "3")));
        Assert.Contains("单集价格", confirmed.ValidateSelection(Preview("1", "3")));
        Assert.Contains("甲剧场", confirmed.ValidateSelection(Preview("2", "3", "999")));
    }

    [Fact]
    public void UploadPreviewProtectsUnselectedFieldsAndDetectsIdentityChanges()
    {
        using var root = new TemporaryRestoreDirectory();
        var local = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "local")).FullName);
        var remote = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "remote")).FullName);
        void Set(Fixture f, string uid, string price, string folder) =>
            f.Add(new PublishAccount { Id = "a", Name = "甲", KuaishouAccountEdition = "personal",
                KuaishouPersonalWorkRootDirectory = folder },
                new KuaishouPersonalConfig { KuaishouId = uid, EpisodePrice = price, SeriesPrice = price });
        Set(local, "101", "1", Path.Combine(root.Path, "left"));
        Set(remote, "101", "2", Path.Combine(root.Path, "right"));
        var key = new byte[32];
        var cloud = remote.Transfer.ExportCloudSelected(null, true)!.ProtectForAccount!(key, new byte[60]);
        var review = local.Transfer.ExportCloudSelected(null, true)!.ReviewUpload!(cloud, key);
        var row = Assert.Single(review.Options.Preview!().Accounts);
        Assert.Equal(2, row.Fields.Count);
        Assert.All(row.Fields, field => Assert.Equal("首次比较", field.Warning));
        review.Options.RestoreDirectories = true;
        Assert.Contains(Assert.Single(review.Options.Preview!().Accounts).Fields, field => field.Key == "work");
        review.Options.RestoreDirectories = false;
        review.Options.Selection = new Dictionary<string, HashSet<string>> { ["a"] = ["work"] };
        Assert.Throws<InvalidOperationException>(() => review.Build(key, new byte[60]));
        review.Options.Selection = new Dictionary<string, HashSet<string>> { ["a"] = ["EpisodePrice"] };
        var merged = review.Build(key, new byte[60]);
        var next = local.Transfer.ExportCloudSelected(null, true)!.ReviewUpload!(merged, key);
        Assert.Equal("SeriesPrice", Assert.Single(Assert.Single(next.Options.Preview!().Accounts).Fields).Key);
        Set(local, "999", "1", "");
        var blocked = local.Transfer.ExportCloudSelected(null, true)!.ReviewUpload!(merged, key);
        Assert.Single(blocked.Blocked);
        Assert.Empty(blocked.Options.Preview!().Accounts);
    }

    [Fact]
    public void UploadKeepsCloudCredentialsWhenLocalHasNoneAndRecordsDownloadedPrice()
    {
        using var root = new TemporaryRestoreDirectory();
        var pc = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "pc")).FullName);
        var other = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "other")).FullName);
        var platform = PublishPlatform.KuaishouPersonalRevenue;
        var account = new PublishAccount { Id = "a", Name = "A", KuaishouAccountEdition = "personal" };
        void Set(Fixture machine, string price) =>
            machine.Add(account, new KuaishouPersonalConfig { KuaishouId = "105", EpisodePrice = price });
        Set(pc, "1");
        Set(other, "2");
        other.Credentials.Save("a", platform, new KuaishouCredentials("", "", "", "")
            { LoginPhone = "13200000000", LoginPassword = "test-only-value" });
        var key = new byte[32];
        var cloud = other.Transfer.ExportCloudSelected(null, true)!.ProtectForAccount!(key, new byte[60]);
        var restore = pc.Transfer.PrepareRestore(cloud);
        restore.UnlockForAccount!(key);
        restore.Options.Selection = new Dictionary<string, HashSet<string>> { ["a"] = ["EpisodePrice"] };
        restore.Apply();
        Assert.Empty(restore.Options.Failures);
        Set(pc, "3");
        var refresh = pc.Transfer.PrepareRestore(cloud);
        refresh.UnlockForAccount!(key);
        var price = Assert.Single(Assert.Single(refresh.Options.Preview!().Accounts).Fields.Where(f => f.Key == "EpisodePrice"));
        Assert.Equal("仅本机修改", price.Warning);
        var review = pc.Transfer.ExportCloudSelected(null, true)!.ReviewUpload!(cloud, key);
        var change = Assert.Single(Assert.Single(review.Options.Preview!().Accounts).Fields);
        Assert.Equal("EpisodePrice", change.Key);
        Assert.Null(change.Warning);
        review.Options.Selection = new Dictionary<string, HashSet<string>> { ["a"] = ["EpisodePrice"] };
        var merged = review.Build(key, new byte[60]);
        var read = pc.Transfer.PrepareRestore(merged);
        read.UnlockForAccount!(key);
        var credential = Assert.Single(Assert.Single(read.Options.Preview!().Accounts).Fields);
        Assert.Equal("credentials", credential.Key);
        Assert.DoesNotContain("test-only-value", credential.ToString());
        Assert.DoesNotContain("13200000000", credential.ToString());
    }

    [Fact]
    public void PreviewShowsEffectiveChangesAndOnlyWritesSelectedFields()
    {
        using var root = new TemporaryRestoreDirectory();
        var target = new Fixture(root.Path);
        var account = new PublishAccount { Id = "a", Name = "甲", KuaishouAccountEdition = "personal" };
        target.Add(account, new KuaishouPersonalConfig { KuaishouId = "101", EpisodePrice = "0.11", SeriesPrice = "2" });
        target.Add(new PublishAccount { Id = "b", Name = "乙", KuaishouAccountEdition = "personal" },
            new KuaishouPersonalConfig { KuaishouId = "102", EpisodePrice = "0.44" });
        var data = Encoding.UTF8.GetBytes("""
            {"version":1,"accounts":[
              {"id":"a","name":"甲","edition":"personal","config":{"KuaishouId":"101","EpisodePrice":"0.22","SeriesPrice":"3"}},
              {"id":"b","name":"乙","edition":"personal","config":{"KuaishouId":"102","EpisodePrice":"0.44","SeriesPrice":""}}
            ]}
            """);
        var plan = target.Transfer.PrepareRestore(data);
        var row = Assert.Single(plan.Options.Preview!().Accounts);
        Assert.Equal("a", row.Id);
        Assert.Equal(2, row.Fields.Count);
        Assert.Contains(row.Fields, field => field.Label == "单集价格" && field.Local == "0.11" && field.Incoming == "0.22");
        plan.Options.Selection = new Dictionary<string, HashSet<string>> { ["a"] = ["EpisodePrice"] };
        Assert.Contains("更新 1 个", plan.Apply());
        var settings = KuaishouPersonalConfig.ReadEditionSettings(target.Settings, "a", PublishPlatform.KuaishouPersonalRevenue)!;
        Assert.Equal("0.22", settings.EpisodePrice);
        Assert.Equal("2", settings.SeriesPrice);
        var next = target.Transfer.PrepareRestore(data);
        Assert.Equal("SeriesPrice", Assert.Single(Assert.Single(next.Options.Preview!().Accounts).Fields).Key);
        next.Options.Selection = new Dictionary<string, HashSet<string>> { ["a"] = ["SeriesPrice"] };
        next.Apply();
        Assert.Empty(target.Transfer.PrepareRestore(data).Options.Preview!().Accounts);
    }

    [Fact]
    public void CloudPreviewKeepsSuccessfulAccountsWhenAnotherDirectoryIsOccupied()
    {
        using var root = new TemporaryRestoreDirectory();
        var target = new Fixture(root.Path);
        var folder = Directory.CreateDirectory(Path.Combine(root.Path, "owned")).FullName;
        target.Add(new PublishAccount { Id = "owner", Name = "Owner", KuaishouAccountEdition = "personal",
            KuaishouPersonalWorkRootDirectory = folder }, new KuaishouPersonalConfig { KuaishouId = "100" });
        var data = Encoding.UTF8.GetBytes("""
            {"version":1,"accounts":[
              {"id":"a","name":"A","edition":"personal","config":{"KuaishouId":"101"}},
              {"id":"b","name":"B","edition":"personal","config":{"KuaishouId":"102"}}
            ]}
            """);
        var plan = target.Transfer.PrepareRestore(data);
        plan.Options.RestoreDirectories = true;
        plan.Directories.Single(d => d.AccountId == "a" && !d.IsArchive).Select(folder);
        plan.Options.Selection = plan.Options.Preview!().Accounts.ToDictionary(row => row.Id, row => row.Fields.Select(f => f.Key).ToHashSet());
        plan.Apply();
        Assert.Equal("a", Assert.Single(plan.Options.Failures).Key);
        Assert.Contains(target.ReadAccounts(), account => account.Id == "b");
        Assert.DoesNotContain(target.ReadAccounts(), account => account.Id == "a");
        var retry = target.Transfer.PrepareRestore(data);
        var remaining = Assert.Single(retry.Options.Preview!().Accounts);
        Assert.Equal("a", remaining.Id);
        retry.Options.Selection = new Dictionary<string, HashSet<string>> { ["a"] = remaining.Fields.Select(f => f.Key).ToHashSet() };
        retry.Apply();
        Assert.Empty(retry.Options.Failures);
        Assert.Empty(target.Transfer.PrepareRestore(data).Options.Preview!().Accounts);
    }

    [Fact]
    public void CloudPreviewHidesUnselectedDirectoriesAndMasksLoginInformation()
    {
        using var root = new TemporaryRestoreDirectory();
        var source = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "from")).FullName);
        var target = new Fixture(Directory.CreateDirectory(Path.Combine(root.Path, "to")).FullName);
        var folder = Directory.CreateDirectory(Path.Combine(root.Path, "cloud-work")).FullName;
        var profile = new PublishAccount { Id = "a", Name = "示例", KuaishouAccountEdition = "personal",
            KuaishouPersonalWorkRootDirectory = folder };
        source.Add(profile, new KuaishouPersonalConfig { KuaishouId = "500" });
        source.Credentials.Save("a", PublishPlatform.KuaishouPersonalRevenue,
            new KuaishouCredentials("", "", "", "") { LoginPhone = "13200000000", LoginPassword = "fixture-hidden" });
        var key = new byte[32];
        var data = source.Transfer.ExportCloudSelected(null, true)!.ProtectForAccount!(key, new byte[60]);
        var plan = target.Transfer.PrepareRestore(data);
        plan.UnlockForAccount!(key);
        var work = plan.Directories.Single(d => !d.IsArchive);
        work.Select(folder);
        var row = Assert.Single(plan.Options.Preview!().Accounts);
        Assert.True(row.Added);
        Assert.DoesNotContain(row.Fields, f => f.Key == "work");
        Assert.Contains(row.Fields, f => f.Key == "credentials");
        var display = System.Text.Json.JsonSerializer.Serialize(row);
        Assert.DoesNotContain("13200000000", display);
        Assert.DoesNotContain("fixture-hidden", display);
        plan.Options.RestoreDirectories = true;
        Assert.Contains(Assert.Single(plan.Options.Preview!().Accounts).Fields, f => f.Key == "work");
        plan.Options.RestoreDirectories = false;
        plan.Options.Selection = new Dictionary<string, HashSet<string>> { ["a"] = row.Fields.Select(f => f.Key).ToHashSet() };
        plan.Apply();
        Assert.Empty(Assert.Single(target.ReadAccounts()).KuaishouPersonalWorkRootDirectory);
        var next = target.Transfer.PrepareRestore(data);
        next.UnlockForAccount!(key);
        Assert.Empty(next.Options.Preview!().Accounts);
    }

    private sealed class LocalSettings : TikTokPublisher.Core.Services.IClientSettingsRepository
    {
        public TikTokPublisher.Core.Models.ClientSettings Settings { get; private set; } = new();
        public string DatabasePath => "";
        public string WorkspaceDatabasePath(string? path) => "";
        public TikTokPublisher.Core.Models.ClientSettings Load() => Settings;
        public void Save(TikTokPublisher.Core.Models.ClientSettings settings) => Settings = settings;
        public void Update(Action<TikTokPublisher.Core.Models.ClientSettings> update) => update(Settings);
    }

    [Fact]
    public void InvalidPdfStillUploadsAccountAndPreservesCloudAttachmentAndCredentials()
    {
        var root = Directory.CreateTempSubdirectory("ks-merge-");
        try
        {
            var old = new Fixture(root.CreateSubdirectory("old").FullName);
            var current = new Fixture(root.CreateSubdirectory("current").FullName);
            var path = Path.Combine(root.FullName, "bad.pdf");
            var oldPdf = Path.Combine(root.FullName, "old.pdf");
            File.WriteAllText(oldPdf, "%PDF-1.4");
            foreach (var id in new[] { "good", "bad", "remote" })
            {
                var account = new PublishAccount { Id = id, Name = id, KuaishouAccountEdition = "personal" };
                old.Add(account, new KuaishouPersonalConfig { KuaishouNickname = "old-" + id,
                    CommitmentPdfPath = id == "bad" ? oldPdf : "" });
                if (id != "remote")
                    current.Add(account, new KuaishouPersonalConfig { KuaishouNickname = "new-" + id,
                        CommitmentPdfPath = id == "bad" ? path : "" });
            }
            old.Credentials.Save("bad", PublishPlatform.KuaishouPersonalRevenue,
                new KuaishouCredentials("", "", "", "") { LoginPhone = "13800000000", LoginPassword = "fixture-secret" });
            var original = old.Transfer.Export()!.ProtectForAccount!(new byte[32], new byte[60]);
            var export = current.Transfer.Export()!;
            Assert.Equal(2, export.AccountCount);
            Assert.Empty(export.PDFs);
            Assert.All(export.Rows, r => Assert.Null(r.Problem));
            var merged = export.MergeBackup!(original, new byte[32], new HashSet<string>(), new byte[32], new byte[60]);
            var text = Encoding.UTF8.GetString(merged);
            Assert.Contains("new-good", text);
            Assert.Contains("old-remote", text);
            Assert.DoesNotContain("old-bad", text);
            Assert.Contains("new-bad", text);
            Assert.Contains("old.pdf", text);
            Assert.Contains("\"credentialCount\":1", text);
            Assert.DoesNotContain("fixture-secret", text);
            File.WriteAllText(path, "invalid");
            var selected = new HashSet<string> { "bad" };
            Assert.Equal(1, current.Transfer.ExportSelected(selected)!.AccountCount);
            using (var file = File.Create(path)) file.SetLength((8 << 20) + 1);
            var large = current.Transfer.ExportSelected(selected)!;
            Assert.Equal(1, large.AccountCount);
            Assert.Empty(large.PDFs);
            var largeBytes = large.ProtectForAccount!(new byte[32], new byte[60]);
            var plan = old.Transfer.PrepareRestore(largeBytes);
            plan.UnlockForAccount!(new byte[32]);
            Assert.DoesNotContain("8 MB", plan.MissingSummary!());
            var fresh = new Fixture(root.CreateSubdirectory("fresh").FullName);
            var newPlan = fresh.Transfer.PrepareRestore(largeBytes);
            newPlan.UnlockForAccount!(new byte[32]);
            Assert.Contains("8 MB", newPlan.MissingSummary!());
            newPlan.Apply();
            Assert.Equal("bad", Assert.Single(fresh.ReadAccounts()).Id);
            File.WriteAllText(path, "%PDF-1.4");
            var retry = current.Transfer.ExportSelected(selected)!;
            Assert.Equal("bad", Assert.Single(retry.Rows).Id);
            var restored = retry.MergeBackup!(merged, new byte[32], new HashSet<string>(), new byte[32], new byte[60]);
            var final = Encoding.UTF8.GetString(restored);
            Assert.Contains("new-good", final);
            Assert.Contains("old-remote", final);
            Assert.Contains("new-bad", final);
            Assert.DoesNotContain("old-bad", final);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task UnavailableCloudPdfAndEmptyFieldsKeepLocalSettingsAndStillAddOtherAccounts()
    {
        var root = Directory.CreateTempSubdirectory("ks-fields-");
        try
        {
            var source = new Fixture(root.CreateSubdirectory("source").FullName);
            var target = new Fixture(root.CreateSubdirectory("target").FullName);
            var path = Path.Combine(root.FullName, "cloud.pdf");
            File.WriteAllText(path, "%PDF-1.7");
            var local = Path.Combine(root.FullName, "local.pdf");
            File.WriteAllText(local, "%PDF-1.5");
            foreach (var id in new[] { "existing", "new" })
                source.Add(new PublishAccount { Id = id, Name = id, KuaishouAccountEdition = "personal" },
                    new KuaishouPersonalConfig { CommitmentPdfPath = path, EpisodePrice = "0.56" });
            target.Add(new PublishAccount { Id = "existing", Name = "existing", KuaishouAccountEdition = "personal" },
                new KuaishouPersonalConfig { KuaishouNickname = "本地昵称", CommitmentPdfPath = local });
            target.Ai.Save("existing", new KuaishouAccountAiOptions { PublishPrompt = "本地提示词" });
            source.Ai.Save("existing", new KuaishouAccountAiOptions { VerticalDirectPrompt = "新海报" });
            var export = source.Transfer.Export()!;
            var data = export.ProtectForAccount!(new byte[32], new byte[60]);
            var plan = await target.Transfer.PrepareRestoreAsync(data, (_, _) => throw new IOException("missing"), default);
            plan.UnlockForAccount!(new byte[32]);
            Assert.Contains("下载失败", plan.MissingSummary!());
            Assert.Single(plan.Commitments).UseCloud = true;
            await plan.PrepareSelectedPDFs!(default);
            plan.Apply();
            Assert.Equal(2, target.ReadAccounts().Count);
            var stored = KuaishouPersonalConfig.ReadEditionSettings(target.Settings, "existing", PublishPlatform.KuaishouPersonalRevenue)!;
            Assert.Equal("本地昵称", stored.KuaishouNickname);
            Assert.Equal(local, stored.CommitmentPdfPath);
            Assert.Equal("0.56", stored.EpisodePrice);
            Assert.Equal("本地提示词", target.Ai.Load("existing").PublishPrompt);
            Assert.Equal("新海报", target.Ai.Load("existing").VerticalDirectPrompt);
            var afterRace = export.MergeBackup!(null, null, new HashSet<string>(), new byte[32], new byte[60],
                new HashSet<string> { export.PDFs.Single().Sha256 });
            var another = new Fixture(root.CreateSubdirectory("another").FullName);
            var restored = another.Transfer.PrepareRestore(afterRace);
            restored.UnlockForAccount!(new byte[32]);
            Assert.Contains("未能上传", restored.MissingSummary!());
            restored.Apply();
            Assert.Equal(2, another.ReadAccounts().Count);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void UnconfiguredKuaishouProfileSurvivesSyncWithoutBorrowingAnEdition()
    {
        var root = Directory.CreateTempSubdirectory("ks-unset-");
        try
        {
            var source = new Fixture(root.CreateSubdirectory("source").FullName);
            var target = new Fixture(root.CreateSubdirectory("target").FullName);
            source.Add(new PublishAccount { Id = "new-profile", Name = "快手账号4" }, new());
            source.Add(new PublishAccount { Id = "removed", Name = "已移除", KuaishouRemovedFromWorkspace = true }, new());
            source.Add(new PublishAccount { Id = "wechat", Name = "视频号", IsWeixinWorkspaceAccount = true }, new());
            var export = source.Transfer.Export()!;
            Assert.Equal(1, export.UnconfiguredCount);
            var plan = target.Transfer.PrepareRestore(export.ProtectForAccount!(new byte[32], new byte[60]));
            plan.UnlockForAccount!(new byte[32]);
            Assert.Contains("账号类型", plan.MissingSummary!());
            plan.Apply();
            Assert.Equal("", Assert.Single(target.ReadAccounts()).KuaishouAccountEdition);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("手填机构", "手填机构")]
    [InlineData("", "阳光剧场+5960897588")]
    public void PersonalOrganizationCloudMergeDistinguishesBlankFromMissing(string setting, string expected)
    {
        var root = Directory.CreateTempSubdirectory("ks-organization-");
        try
        {
            var old = new Fixture(root.CreateSubdirectory("old").FullName);
            var current = new Fixture(root.CreateSubdirectory("current").FullName);
            var target = new Fixture(root.CreateSubdirectory("target").FullName);
            void Add(Fixture fixture, string value) =>
                fixture.Add(new PublishAccount { Id = "acct", Name = "个人档案", KuaishouAccountEdition = "personal" },
                    new KuaishouPersonalConfig
                    {
                        KuaishouNickname = "阳光剧场", KuaishouId = "5960897588", PersonalProductionOrganization = value,
                        CommitmentRecipientCompanyName = "原接收方", ProductionOrganization = "企业机构"
                    });
            Add(old, "云端旧值");
            Add(current, setting);
            Add(target, "本机旧值");
            var previous = old.Transfer.Export()!.ProtectForAccount!(new byte[32], new byte[60]);
            var merged = current.Transfer.Export()!.MergeBackup!(previous, new byte[32], new HashSet<string>(), new byte[32], new byte[60]);
            var plan = target.Transfer.PrepareRestore(merged);
            plan.UnlockForAccount!(new byte[32]);
            plan.Apply();
            var config = KuaishouPersonalConfig.ReadEditionSettings(target.Settings, "acct", PublishPlatform.KuaishouPersonalRevenue)!;
            Assert.Equal(setting, config.PersonalProductionOrganization);
            Assert.Equal(expected, KuaishouPersonalFormResolver.Resolve(config).ProductionOrg);
            Assert.Equal("原接收方", config.CommitmentRecipientCompanyName);
            Assert.Equal("企业机构", config.ProductionOrganization);
        }
        finally { root.Delete(true); }
    }

    private sealed class Fixture
    {
        private readonly PlatformDatabase _db;
        public AccountJsonSettingStore Settings { get; }
        public KuaishouAccountAiStore Ai { get; }
        public VideoDedupTemplateCatalog Templates { get; }
        public KuaishouCredentialStore Credentials { get; }
        public KuaishouCloudConfigTransfer Transfer { get; }

        public Fixture(string root, LocalSettings? download = null,
            Func<string, PublishPlatform, CancellationToken, Task<string?>>? verify = null)
        {
            _db = new PlatformDatabase(Path.Combine(root, "test.db"));
            PlatformDatabaseInitializer.EnsureMainDatabase(_db);
            Settings = new AccountJsonSettingStore(_db);
            Ai = new KuaishouAccountAiStore(new SecureBlobStore(_db), new FixtureProtector());
            Templates = new VideoDedupTemplateCatalog(root);
            Credentials = new KuaishouCredentialStore(new SecureBlobStore(_db), new FixtureProtector());
            Transfer = new KuaishouCloudConfigTransfer(_db, Ai, Templates, Credentials, download, verifyUploadUid: verify);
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
