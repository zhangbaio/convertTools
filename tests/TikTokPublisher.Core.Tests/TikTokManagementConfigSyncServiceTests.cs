using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using PublisherShared.Licensing;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Tests;

public sealed class TikTokManagementConfigSyncServiceTests
{
    [Fact]
    public void Account_config_drops_obsolete_per_account_project_concurrency_on_export_and_restore()
    {
        var source = CreateRoot();
        var package = Path.Combine(source, "config.zip");
        const string legacyAccounts = """[{"id":"a","name":"A","tiktokProjectConcurrency":1},{"id":"b","name":"B","tiktokProjectConcurrency":8}]""";
        using (var scope = new DataRootScope(source))
        {
            File.WriteAllText(AppPaths.AccountsFile, legacyAccounts);
            PublisherConfigTransfer.ExportTo(package, includeRunData: false);
        }
        using (var zip = ZipFile.Open(package, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("accounts.json")!;
            using (var reader = new StreamReader(entry.Open()))
                reader.ReadToEnd().Should().NotContain("tiktokProjectConcurrency");
            entry.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("accounts.json").Open());
            writer.Write(legacyAccounts);
        }
        using (var scope = new DataRootScope(CreateRoot()))
        {
            ClientSettingsStore.Save(new ClientSettings { TiktokGlobalProjectConcurrency = 4 });
            PublisherConfigTransfer.ImportFrom(package, includeRunData: false, cloudDirectories: []);
            File.ReadAllText(AppPaths.AccountsFile).Should().NotContain("tiktokProjectConcurrency");
            ReadAccounts(AppPaths.AccountsFile).Select(account => account.Id).Should().Equal("a", "b");
            ClientSettingsStore.Load().TiktokGlobalProjectConcurrency.Should().Be(4);
        }
    }

    [Fact]
    public void Cloud_config_omits_platform_limits_and_old_backups_cannot_overwrite_local_limits()
    {
        var cloudRoot = CreateRoot();
        var localRoot = CreateRoot();
        var package = Path.Combine(cloudRoot, "cloud.zip");
        const string settingsEntry = "app-settings.json";
        const string portableKey = "portable-test-setting";
        const string legacyLimitKey = "tiktok_platform_daily_limits";
        var cloudUntil = DateTimeOffset.Parse("2026-12-10T08:00:00+08:00");
        var localUntil = cloudUntil.AddHours(-1);
        var cloudLimits = new Dictionary<string, DateTimeOffset> { ["same-account"] = cloudUntil, ["cloud-only"] = cloudUntil };
        using (var scope = new DataRootScope(cloudRoot))
        {
            AppSettingStore.SaveJson(AppSettingStore.TikTokPlatformDailyLimitsKey, cloudLimits);
            AppSettingStore.SaveJson(portableKey, "cloud-value");
            PublisherConfigTransfer.ExportTo(package, includeRunData: false);
        }

        using (var zip = ZipFile.Open(package, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry(settingsEntry)!;
            System.Text.Json.Nodes.JsonArray settings;
            using (var reader = new StreamReader(entry.Open()))
                settings = System.Text.Json.Nodes.JsonNode.Parse(reader.ReadToEnd())!.AsArray();
            settings.Any(row => row?["key"]?.GetValue<string>() == legacyLimitKey).Should().BeFalse();

            // Recreate a backup built before runtime limits were excluded.
            settings.Add(JsonSerializer.SerializeToNode(new
            {
                key = legacyLimitKey,
                valueJson = JsonSerializer.Serialize(cloudLimits),
                updatedAt = cloudUntil.ToString("O"),
            }));
            entry.Delete();
            using var writer = new StreamWriter(zip.CreateEntry(settingsEntry).Open());
            writer.Write(settings.ToJsonString());
        }

        using (var scope = new DataRootScope(localRoot))
        {
            AppSettingStore.SaveJson(AppSettingStore.TikTokPlatformDailyLimitsKey,
                new Dictionary<string, DateTimeOffset> { ["same-account"] = localUntil });
            PublisherConfigTransfer.ImportFrom(package, includeRunData: false, cloudDirectories: []);
            PublisherConfigTransfer.ImportFrom(package, includeRunData: false, cloudDirectories: []);

            AppSettingStore.TryLoadJson<Dictionary<string, DateTimeOffset>>(legacyLimitKey, out var limits).Should().BeTrue();
            limits.Should().Equal(new Dictionary<string, DateTimeOffset> { ["same-account"] = localUntil });
            AppSettingStore.TryLoadJson<string>(portableKey, out var value).Should().BeTrue();
            value.Should().Be("cloud-value");
        }
    }

    [Fact]
    public async Task KuaishouUploadContainsOnlyItsOwnSection()
    {
        var config = new KuaishouCloudConfigExport("{}"u8.ToArray(), 1)
        {
            LoginStateCount = 1,
            ProtectForAccount = (key, wrapped) =>
            {
                key.Should().Equal(Enumerable.Repeat((byte)42, 32));
                wrapped.Should().Equal(Enumerable.Repeat((byte)7, 60));
                return """{"encrypted":"fixture"}"""u8.ToArray();
            }
        };
        using var http = new HttpClient(new StubHandler(async request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                request.RequestUri!.AbsolutePath.Should().Be("/client-api/config-backup/kuaishou-key");
                var key = new ByteArrayContent([.. Enumerable.Repeat((byte)42, 32), .. Enumerable.Repeat((byte)7, 60)]);
                key.Headers.ContentType = new("application/octet-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = key };
            }
            request.RequestUri!.AbsolutePath.Should().Be("/client-api/config-backup");
            using var archive = new ZipArchive(new MemoryStream(await request.Content!.ReadAsByteArrayAsync()), ZipArchiveMode.Read);
            archive.Entries.Select(entry => entry.FullName).Should().Equal("kuaishou.json");
            using var section = new StreamReader(archive.Entries.Single().Open());
            (await section.ReadToEndAsync()).Should().Be("""{"encrypted":"fixture"}""");
            return Json(HttpStatusCode.OK, """{"ok":true}""");
        }));
        var service = CreateService(http, kuaishou: new TestKuaishouSection { Exported = config });
        using var package = service.PrepareUpload(kuaishouOnly: true);
        package.Ok.Should().BeTrue(package.Message);
        var result = await service.UploadAsync(package);
        result.Ok.Should().BeTrue(result.Message);
    }

    [Fact]
    public void CloudDirectoryChoicesAndComputerNameStayLocalUntilExplicitlyApplied()
    {
        var cloudRoot = CreateRoot();
        var localRoot = CreateRoot();
        var zip = Path.Combine(cloudRoot, "cloud.zip");
        using (var scope = new DataRootScope(cloudRoot))
        {
            WriteAccount(Path.Combine(cloudRoot, "accounts.json"), "acct-a", "账号", "", append: false, archive: Path.Combine(cloudRoot, "archive"));
            Directory.CreateDirectory(Path.Combine(cloudRoot, "workspace"));
            XingeRuntimeConnection.SaveComputerAlias("来源电脑");
            PublisherConfigTransfer.ExportTo(zip, includeRunData: false);
        }
        using (var scope = new DataRootScope(localRoot))
        {
            var accounts = Path.Combine(localRoot, "accounts.json");
            var archive = Path.Combine(localRoot, "custom-archive");
            WriteAccount(accounts, "acct-a", "账号", "", append: false, archive: archive);
            XingeRuntimeConnection.SaveComputerAlias("本机");
            var choice = PublisherConfigTransfer.CompareCloudDirectories(File.ReadAllBytes(zip), "来源电脑").Single();
            choice.Selected.Should().Be(Path.Combine(localRoot, "workspace"));
            choice.CanUseCloud.Should().BeTrue();
            var edit = choice.CopyForEditing();
            edit.Select(edit.Cloud);
            PublisherConfigTransfer.ImportFrom(zip, includeRunData: false, cloudDirectories: [choice]);
            ReadAccounts(accounts).Single().TiktokUploadProfilePath.Should().Be(Path.Combine(localRoot, "workspace"));
            choice.ApplySelection(edit);
            PublisherConfigTransfer.ImportFrom(zip, includeRunData: false, cloudDirectories: [choice]);
            ReadAccounts(accounts).Single().TiktokUploadProfilePath.Should().Be(Path.Combine(cloudRoot, "workspace"));
            ReadAccounts(accounts).Single().TiktokArchiveRootDir.Should().Be(archive);
            XingeRuntimeConnection.ComputerName.Should().Be("本机");
        }
    }

    [Fact]
    public void SharedRootIsolatesAccountsAndPlatformsAndCreatesDirectoriesOnlyOnApply()
    {
        var root = Directory.CreateTempSubdirectory("cloud-directories-");
        try
        {
            var work = new CloudDirectoryConflict("old", "同名", "", "", localAccountId: "../acct");
            var other = new CloudDirectoryConflict("other", "同名", "", "");
            var ks = new CloudDirectoryConflict("old", "同名", "", "", true, "../acct");
            foreach (var item in new[] { work, other, ks }) item.SelectSharedRoot(root.FullName);
            Directory.EnumerateFileSystemEntries(root.FullName).Should().BeEmpty();
            work.Selected.Should().StartWith(Path.Combine(root.FullName, "TikTok") + Path.DirectorySeparatorChar);
            other.Selected.Should().NotBe(work.Selected);
            ks.Selected.Should().Be(Path.Combine(root.FullName, "同名"));
            work.PrepareSelectedDirectory();
            Directory.Exists(work.Selected).Should().BeTrue();
            var unused = other.Selected;
            other.RetainLocal();
            other.PrepareSelectedDirectory();
            Directory.Exists(unused).Should().BeFalse();
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task UploadSkipsKnownPDFAndSendsOnlyTheChangedAttachment()
    {
        var root = CreateRoot();
        var config = Path.Combine(root, "configuration.zip");
        var local = Path.Combine(root, "承诺函.pdf");
        File.WriteAllBytes(config, [1, 2, 3]);
        var known = new HashSet<string>();
        var transfers = 0;
        using var http = new HttpClient(new StubHandler(async request =>
        {
            var route = request.RequestUri!.AbsolutePath;
            if (!route.Contains("/kuaishou-pdf/", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, """{"ok":true}""");
            var hash = route.Split('/')[^1];
            if (request.Method == HttpMethod.Head)
                return new HttpResponseMessage(known.Contains(hash) ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            var bytes = await request.Content!.ReadAsByteArrayAsync();
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant().Should().Be(hash);
            known.Add(hash);
            transfers++;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }));
        var service = CreateService(http);
        try
        {
            foreach (var expected in new[] { 1, 0, 1 })
            {
                if (expected == 1)
                    File.WriteAllText(local, $"%PDF-1.7\nversion {transfers}\n%%EOF\n");
                var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(local))).ToLowerInvariant();
                var package = new TikTokConfigUploadPackage(true, "", "", config, "{}"u8.ToArray())
                {
                    KuaishouPDFs = [new KuaishouCloudConfigPdf(hash, Path.GetFileName(local), local)]
                };
                var result = await service.UploadAsync(package);
                result.Ok.Should().BeTrue(result.Message);
                result.Message.Should().Contain($"上传 {expected} 份");
            }
            transfers.Should().Be(2);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(true, false, false, 0)]
    [InlineData(false, false, false, 0)]
    [InlineData(true, true, false, 0)]
    [InlineData(false, true, false, 0)]
    [InlineData(true, true, true, 0)]
    [InlineData(true, true, false, 1)]
    [InlineData(true, true, false, 2)]
    [InlineData(true, true, false, 3)]
    public async Task CombinedDownloadChecksSectionHashAndOwnerBeforeRestoring(
        bool validHash, bool accountKey, bool changeAfterPreview, int ownerScenario)
    {
        var unlocked = false;
        var revision = 2;
        var metaOwner = "101";
        const string ownerHeader = "X-Xinge-Config-Owner-Id";
        var section = new TestKuaishouSection
        {
            WrappedKey = accountKey ? new byte[60] : null,
            UnlockForAccount = key => unlocked = key.SequenceEqual(Enumerable.Repeat((byte)17, 32)),
            UnlockLoginStates = accountKey ? null : (passphrase, replace) =>
                passphrase == "fixture-backup-passphrase" && replace ? null : "无法解密"
        };
        var bytes = Encoding.UTF8.GetBytes("kuaishou test configuration");
        var sha = validHash ? Convert.ToHexString(SHA256.HashData(bytes)) : new string('0', 64);
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry("kuaishou.json").Open())
            entry.Write(bytes);
        using var http = new HttpClient(new StubHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                accountKey.Should().BeTrue();
                request.RequestUri!.AbsolutePath.Should().Be("/client-api/config-backup/kuaishou-key");
                request.Content!.Headers.ContentLength.Should().Be(60);
                var key = new ByteArrayContent(Enumerable.Repeat((byte)17, 32).ToArray());
                key.Headers.ContentType = new("application/octet-stream");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = key });
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/meta", StringComparison.Ordinal))
            {
                var metadata = Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    ok = true,
                    data = new { kuaishou = new { revision, sha256 = sha, summary = new { account_count = 1 } } }
                }));
                if (ownerScenario != 0) metadata.Headers.Add(ownerHeader, metaOwner);
                return Task.FromResult(metadata);
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(buffer.ToArray()) };
            response.Headers.Add("X-KS-Config-Revision", "2");
            response.Headers.Add("X-KS-Config-Sha256", sha);
            if (ownerScenario != 0) response.Headers.Add(ownerHeader, ownerScenario == 1 ? "202" : "101");
            return Task.FromResult(response);
        }));
        var service = CreateService(http, kuaishou: section);
        var prepared = await service.PrepareRestoreAsync();
        section.Applied.Should().BeFalse();
        if (ownerScenario == 1)
        {
            prepared.Ok.Should().BeFalse();
            prepared.Message.Should().Contain("备份归属已变化");
            section.Read.Should().BeNull();
            return;
        }
        if (!validHash)
        {
            prepared.Ok.Should().BeFalse();
            prepared.Apply.Should().BeNull();
            section.Read.Should().BeNull();
            return;
        }
        prepared.Ok.Should().BeTrue(prepared.Message);
        prepared.Summary.Should().Contain("快手配置 · 云端版本 2");
        section.Read.Should().Equal(bytes);
        if (accountKey)
        {
            prepared.UnlockKuaishouLoginStates.Should().BeNull();
            unlocked.Should().BeTrue();
            if (ownerScenario == 2)
            {
                metaOwner = "202";
                var mismatch = await prepared.Apply!();
                mismatch.Ok.Should().BeFalse();
                mismatch.Message.Should().Contain("备份归属已变化");
                section.Applied.Should().BeFalse();
                return;
            }
            if (changeAfterPreview)
            {
                revision++;
                var obsolete = await prepared.Apply!();
                obsolete.Ok.Should().BeFalse();
                obsolete.Message.Should().Contain("云端备份已变更");
                section.Applied.Should().BeFalse();
                return;
            }
            (await prepared.Apply!()).Ok.Should().BeTrue();
            section.Applied.Should().BeTrue();
            return;
        }
        (await prepared.Apply!()).Ok.Should().BeFalse();
        prepared.UnlockKuaishouLoginStates!("wrong-passphrase", true).Should().Be("无法解密");
        (await prepared.Apply!()).Ok.Should().BeFalse();
        section.Applied.Should().BeFalse();
        prepared.UnlockKuaishouLoginStates("fixture-backup-passphrase", true).Should().BeNull();
        var result = await prepared.Apply!();
        result.Ok.Should().BeTrue(result.Message);
        section.Applied.Should().BeTrue();
    }

    [Theory]
    [InlineData("success", 1)]
    [InlineData("changed", 0)]
    [InlineData("previewChanged", 0)]
    [InlineData("reviewed", 1)]
    [InlineData("localChanged", 0)]
    [InlineData("nothingSelected", 0)]
    [InlineData("missing", 0)]
    [InlineData("cancel", 0)]
    [InlineData("allSkipped", 0)]
    public async Task PartialUploadChecksOldBackupAndNeverCommitsEmptyOrStaleData(string scenario, int expectedPuts)
    {
        var puts = 0;
        var checks = 0;
        var previews = 0;
        var saved = false;
        var previous = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { wrappedKey = new byte[60] }));
        var sha = Convert.ToHexString(SHA256.HashData(previous));
        var payload = new KuaishouCloudConfigExport([1], 1)
        {
            Rows = [new("ok", "A", "personal", null, "", scenario == "allSkipped" ? "bad" : null),
                    new("skip", "B", "personal", null, "", "invalid"),
                    new("gone", "C", "personal", "abc", "", scenario == "allSkipped" ? "bad" : null)],
            PDFs = [new("abc", "gone.pdf", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")))],
            ReviewUpload = (old, oldKey) =>
            {
                old.Should().Equal(previous);
                oldKey.Should().HaveCount(32);
                previews++;
                var options = new KuaishouRestoreOptions { Preview = () => new(1, 0, [], false) };
                return new(options, scenario == "localChanged" ? previews.ToString() : "same", (_, _) =>
                {
                    options.Selection!["ok"].Should().ContainSingle("EpisodePrice");
                    return "merged"u8.ToArray();
                }, () => saved = true, []);
            },
            MergeBackup = (old, oldKey, excluded, key, envelope, failedPdfs) =>
            {
                old.Should().Equal(previous);
                oldKey.Should().HaveCount(32);
                excluded.Should().BeEquivalentTo(new[] { "skip" });
                failedPdfs.Should().BeEquivalentTo(new[] { "abc" });
                return "merged"u8.ToArray();
            }
        };
        using var http = new HttpClient(new StubHandler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/meta"))
            {
                checks++;
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    ok = true, data = new { kuaishou = new { revision = scenario == "changed" ? checks : 1, sha256 = sha } }
                }));
            }
            if (request.Method == HttpMethod.Head) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Get)
            {
                if (scenario == "missing") return new HttpResponseMessage(HttpStatusCode.NotFound);
                using var buffer = new MemoryStream();
                using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, true))
                using (var stream = archive.CreateEntry("kuaishou.json").Open()) stream.Write(previous);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(buffer.ToArray()) };
                response.Headers.Add("X-KS-Config-Revision", "1");
                response.Headers.Add("X-KS-Config-Sha256", sha);
                return response;
            }
            if (request.Method == HttpMethod.Post)
            {
                var content = new ByteArrayContent(new byte[request.Content!.Headers.ContentLength == 60 ? 32 : 92]);
                content.Headers.ContentType = new("application/octet-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            request.Method.Should().Be(HttpMethod.Put);
            request.Headers.GetValues("X-KS-Config-Expected-Revision").Should().Equal("1");
            puts++;
            using var zip = new ZipArchive(new MemoryStream(await request.Content!.ReadAsByteArrayAsync()));
            using var reader = new StreamReader(zip.Entries.Single().Open());
            (await reader.ReadToEndAsync()).Should().Be("merged");
            return Json(HttpStatusCode.OK, """{"ok":true}""");
        }));
        var service = CreateService(http, kuaishou: new TestKuaishouSection { Exported = payload });
        using var package = service.PrepareUpload(true);
        if (scenario is "reviewed" or "localChanged" or "nothingSelected")
        {
            var meta = await service.FetchPlatformMetaAsync(true);
            var review = await service.ReviewKuaishouUploadAsync(package, meta.Meta);
            puts.Should().Be(0);
            saved.Should().BeFalse();
            review.Options.Selection = new Dictionary<string, HashSet<string>>
                { ["ok"] = scenario == "nothingSelected" ? [] : ["EpisodePrice"] };
        }
        if (scenario == "previewChanged") package.ExpectedKuaishouRevision = 0;
        if (scenario == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.UploadAsync(package, new CancellationToken(true)));
        else
        {
            var result = await service.UploadAsync(package);
            result.Ok.Should().Be(expectedPuts == 1, result.Message);
        }
        puts.Should().Be(expectedPuts);
        if (scenario == "allSkipped") checks.Should().Be(0);
        saved.Should().Be(scenario == "reviewed");
    }

    private sealed class TestKuaishouSection : IKuaishouCloudConfigSection
    {
        public byte[]? Read { get; private set; }
        public bool Applied { get; private set; }
        public KuaishouCloudConfigExport? Exported { get; init; }
        public Func<string, bool, string?>? UnlockLoginStates { get; init; }
        public byte[]? WrappedKey { get; init; }
        public Action<byte[]>? UnlockForAccount { get; init; }
        public KuaishouCloudConfigExport? Export() => Exported;
        public KuaishouCloudConfigRestore PrepareRestore(byte[] data)
        {
            Read = data;
            return new("快手恢复预览", () => { Applied = true; return "快手已恢复"; })
            {
                UnlockLoginStates = UnlockLoginStates,
                WrappedKey = WrappedKey,
                UnlockForAccount = UnlockForAccount
            };
        }
    }

    [Fact]
    public void PrepareUpload_StoresIdenticalSealsOnceAndRestoresBothAccounts()
    {
        var sourceRoot = CreateRoot();
        using var sourceScope = new DataRootScope(sourceRoot);
        var accountsPath = Path.Combine(sourceRoot, "accounts.json");
        WriteAccount(accountsPath, "acct-a", "账号 A", "", append: false);
        WriteAccount(accountsPath, "acct-b", "账号 B", "", append: true);
        var accounts = ReadAccounts(accountsPath);
        var sealFolder = Directory.CreateDirectory(Path.Combine(sourceRoot, "original-seals"));
        foreach (var account in accounts)
        {
            account.TiktokProofSealPath = Path.Combine(sealFolder.FullName, account.Id + ".png");
            File.WriteAllText(account.TiktokProofSealPath, "identical seal bytes");
        }
        File.WriteAllText(accountsPath, JsonSerializer.Serialize(accounts,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

        using var http = new HttpClient();
        using var package = CreateService(http).PrepareUpload();
        package.Ok.Should().BeTrue(package.Message);
        using (var zip = ZipFile.OpenRead(package.PackagePath!))
            zip.Entries.Count(entry => entry.FullName.StartsWith("seals/") && entry.Name.Length > 0).Should().Be(1);

        sealFolder.Delete(recursive: true);
        var targetRoot = CreateRoot();
        using var targetScope = new DataRootScope(targetRoot);
        PublisherConfigTransfer.ImportFrom(package.PackagePath!, includeRunData: false);
        var restored = ReadAccounts(Path.Combine(targetRoot, "accounts.json"));
        restored.Should().HaveCount(2);
        foreach (var account in restored)
        {
            Path.GetFileName(account.TiktokProofSealPath).Should().Be(account.Id + ".png");
            File.ReadAllText(account.TiktokProofSealPath).Should().Be("identical seal bytes");
        }
    }

    [Fact]
    public async Task UploadAsync_SendsConfigOnlyPackageWithTtHeaders()
    {
        var root = CreateRoot();
        using var scope = new DataRootScope(root);
        WriteMachine(
            root,
            "acct-a",
            "来自电脑A",
            "secret-a",
            "cli-from-a",
            "license-a",
            "queue-a");

        HttpRequestMessage? captured = null;
        byte[]? body = null;
        using var http = new HttpClient(new StubHandler(async request =>
        {
            captured = request;
            body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync();
            return Json(HttpStatusCode.OK, """{"ok":true,"data":{"revision":1}}""");
        }));
        var service = CreateService(http);
        var package = service.PrepareUpload();
        try
        {
            package.Ok.Should().BeTrue();
            package.Summary.Should().Contain("仅配置");
            using (var zip = ZipFile.OpenRead(package.PackagePath!))
            {
                zip.Entries.Select(entry => entry.FullName).Should().NotContain(entry =>
                    entry.Contains(".tiktok-task-queue", StringComparison.OrdinalIgnoreCase)
                    || entry.EndsWith("app.db", StringComparison.OrdinalIgnoreCase));
                using var manifestStream = zip.GetEntry("manifest.json")!.Open();
                using var reader = new StreamReader(manifestStream);
                var manifest = JsonDocument.Parse(reader.ReadToEnd()).RootElement;
                manifest.GetProperty("scope").GetString().Should().Be("config");
                manifest.GetProperty("hasAppDatabase").GetBoolean().Should().BeFalse();
            }

            var result = await service.UploadAsync(package);

            result.Ok.Should().BeTrue();
            captured!.Method.Should().Be(HttpMethod.Put);
            captured.RequestUri!.AbsolutePath.Should().Be("/client-api/tt/config");
            captured.Headers.GetValues("X-TT-Account").Single().Should().Be("software-user");
            captured.Headers.GetValues("X-TT-Machine-Id").Single().Should().Be("machine-a");
            captured.Headers.GetValues("X-TT-Token").Single().Should().Be("signed-token");
            captured.Headers.GetValues("X-TT-Device-Name").Single().Should().Be("Office PC");
            captured.Content!.Headers.ContentType!.MediaType.Should().Be("application/zip");
            body.Should().Equal(File.ReadAllBytes(package.PackagePath!));
        }
        finally
        {
            package.Dispose();
        }
    }

    [Fact]
    public async Task DownloadAndImportAsync_MergesAccountsWithoutTouchingLicenseOrQueue()
    {
        var sourceRoot = CreateRoot();
        string packagePath;
        using (var sourceScope = new DataRootScope(sourceRoot))
        {
            WriteMachine(
                sourceRoot,
                "acct-a",
                "来自电脑A",
                "secret-a",
                "cli-from-a",
                "license-a",
                "queue-a");
            var sourceSettings = ClientSettingsStore.Load();
            sourceSettings.KuaishouGlobalProjectConcurrency = 2;
            ClientSettingsStore.Save(sourceSettings);
            packagePath = Path.Combine(sourceRoot, "upload.zip");
            PublisherConfigTransfer.ExportTo(packagePath, includeRunData: false);
        }

        var packageBytes = File.ReadAllBytes(packagePath);
        var sha = Convert.ToHexString(SHA256.HashData(packageBytes)).ToLowerInvariant();
        var targetRoot = CreateRoot();
        using var targetScope = new DataRootScope(targetRoot);
        WriteMachine(
            targetRoot,
            "acct-a",
            "本机旧名",
            "secret-b",
            "cli-from-b",
            "license-b",
            "queue-b");
        var targetSettings = ClientSettingsStore.Load();
        targetSettings.KuaishouGlobalProjectConcurrency = 7;
        ClientSettingsStore.Save(targetSettings);
        WriteAccount(Path.Combine(targetRoot, "accounts.json"), "acct-local", "只在本机", "local-secret", append: true);
        var queuePath = QueuePath(targetRoot);
        var licensePath = Path.Combine(targetRoot, "license_state.bin");
        var queueBefore = File.ReadAllBytes(queuePath);
        var licenseBefore = File.ReadAllBytes(licensePath);
        InsertLocalOnlyRows(Path.Combine(targetRoot, "app.db"));

        using var http = new HttpClient(new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/meta", StringComparison.Ordinal))
            {
                var json = "{\"ok\":true,\"data\":{"
                    + "\"revision\":3,"
                    + "\"updated_at\":\"2026-10-18T16:00:00\","
                    + "\"source_machine_id\":\"machine-a\","
                    + "\"source_device_name\":\"电脑A\","
                    + "\"sha256\":\"" + sha + "\","
                    + "\"summary\":{\"account_count\":1,\"has_app_settings\":true,\"login_state_count\":1,\"seal_count\":0,\"scope\":\"config\"}"
                    + "}}";
                return Task.FromResult(Json(HttpStatusCode.OK, json));
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(packageBytes),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            response.Headers.TryAddWithoutValidation("X-TT-Config-Revision", "3");
            response.Headers.TryAddWithoutValidation("X-TT-Config-Sha256", sha);
            return Task.FromResult(response);
        }));
        var service = CreateService(http);

        var meta = await service.FetchMetaAsync();
        meta.Ok.Should().BeTrue();
        meta.Exists.Should().BeTrue();
        var imported = await service.DownloadAndImportAsync(meta.Meta!);

        imported.Ok.Should().BeTrue();
        imported.Message.Should().Contain("重新选择");
        var accounts = ReadAccounts(Path.Combine(targetRoot, "accounts.json"));
        accounts.Select(account => account.Id).Should().BeEquivalentTo("acct-a", "acct-local");
        accounts.Single(account => account.Id == "acct-a").Name.Should().Be("来自电脑A");
        accounts.Single(account => account.Id == "acct-a").TiktokLoginPassword.Should().Be("secret-a");
        accounts.Single(account => account.Id == "acct-local").Name.Should().Be("只在本机");
        ClientSettingsStore.Load().AiTextModel.Should().Be("cli-from-a");
        ClientSettingsStore.Load().KuaishouGlobalProjectConcurrency.Should().Be(7);
        ReadSetting(Path.Combine(targetRoot, "app.db"), "custom_marker").Should().Be("\"keep\"");
        CountEvents(Path.Combine(targetRoot, "app.db")).Should().Be(1);
        File.ReadAllBytes(queuePath).Should().Equal(queueBefore);
        File.ReadAllBytes(licensePath).Should().Equal(licenseBefore);
    }

    [Fact]
    public async Task Sync_WithoutLoginDoesNotCallServerOrImportStalePackage()
    {
        using var http = new HttpClient(new StubHandler(_ =>
            throw new InvalidOperationException("未登录不应访问管理系统")));
        var service = CreateService(http, loggedIn: false);

        var package = service.PrepareUpload();
        var uploaded = await service.UploadAsync(package);
        var meta = await service.FetchMetaAsync();

        package.Ok.Should().BeFalse();
        uploaded.Ok.Should().BeFalse();
        uploaded.Message.Should().Contain("未登录");
        meta.Ok.Should().BeFalse();
        package.Dispose();

        var root = CreateRoot();
        using var scope = new DataRootScope(root);
        WriteMachine(root, "acct-a", "保持不变", "secret-b", "cli-local", "license-b", "queue-b");
        var loggedIn = CreateService(new HttpClient(new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([0x50, 0x4B, 0x00]),
            };
            response.Headers.TryAddWithoutValidation("X-TT-Config-Revision", "9");
            response.Headers.TryAddWithoutValidation("X-TT-Config-Sha256", "ffff");
            return Task.FromResult(response);
        })));
        var rejected = await loggedIn.DownloadAndImportAsync(new TikTokConfigPackageMeta(
            3,
            "2026-10-18T16:00:00",
            "machine-a",
            "电脑A",
            "ffff",
            1,
            true,
            0,
            0));

        rejected.Ok.Should().BeFalse();
        rejected.Message.Should().Contain("重新确认");
        ReadAccounts(Path.Combine(root, "accounts.json")).Single().Name.Should().Be("保持不变");
    }

    [Theory]
    [InlineData("快手")]
    [InlineData("TikTok")]
    public async Task LocalPackageUsesAccountKeyWithoutSendingFileContents(string platform)
    {
        var root = CreateRoot();
        var path = Path.Combine(root, "sample.yfconfig");
        var key = RandomNumberGenerator.GetBytes(32);
        var envelope = RandomNumberGenerator.GetBytes(60);
        var calls = 0;
        using var http = new HttpClient(new StubHandler(async request =>
        {
            calls++;
            Assert.Equal("/client-api/config-backup/kuaishou-key", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadAsByteArrayAsync();
            if (calls == 1) Assert.Empty(body);
            else Assert.Equal(envelope, body);
            var response = new ByteArrayContent(body.Length == 0 ? [.. key, .. envelope] : key);
            response.Headers.ContentType = new("application/octet-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = response };
        }));
        try
        {
            var service = CreateService(http);
            var package = new WorkspacePackage(platform, [new("sample", "测试账号", "test-data"u8.ToArray())]);
            await package.SaveForAccountAsync(path, service, default);
            Assert.False(WorkspacePackage.IsEncrypted(path));
            Assert.False((await WorkspacePackage.LoadForAccountAsync(path, platform, service, default)).ContainsSecrets);
            Assert.Equal(0, calls);
            var sensitive = package with { ContainsSecrets = true };
            await sensitive.SaveForAccountAsync(path, service, default);
            Assert.True(WorkspacePackage.IsEncrypted(path));
            Assert.False(WorkspacePackage.RequiresPassword(path));
            var bytes = File.ReadAllBytes(path);
            Assert.Equal(-1, bytes.AsSpan().IndexOf(key));
            var restored = await WorkspacePackage.LoadForAccountAsync(path, platform, service, default);
            Assert.True(restored.ContainsSecrets);
            Assert.Equal(package.Accounts[0].Data, Assert.Single(restored.Accounts).Data);
            key = RandomNumberGenerator.GetBytes(32);
            await Assert.ThrowsAsync<InvalidDataException>(() => WorkspacePackage.LoadForAccountAsync(path, platform, service, default));
            Assert.Equal(3, calls);
        }
        finally { Directory.Delete(root, true); }
    }

    private static TikTokManagementConfigSyncService CreateService(HttpClient http, bool loggedIn = true,
        IKuaishouCloudConfigSection? kuaishou = null) =>
        new(
            http,
            () => new ClientSettings { AuthServerUrl = "https://manage.example" },
            () => loggedIn
                ? new LicenseState
                {
                    ServerUrl = "https://manage.example/",
                    AccountUsername = "software-user",
                    MachineId = "machine-a",
                    Token = "signed-token",
                }
                : new LicenseState(),
            () => "Office PC", kuaishou);

    private static void WriteMachine(
        string root,
        string accountId,
        string name,
        string password,
        string aiTextModel,
        string licenseText,
        string queueText)
    {
        Directory.CreateDirectory(root);
        ClientSettingsStore.Save(new ClientSettings { AiTextModel = aiTextModel });
        WriteAccount(Path.Combine(root, "accounts.json"), accountId, name, password, append: false);
        File.WriteAllText(
            Path.Combine(root, "active-account.json"),
            $$"""{"activeAccountId":"{{accountId}}"}""");
        var profileDir = AppPaths.ProfileDirFor(accountId);
        Directory.CreateDirectory(profileDir);
        File.WriteAllText(AppPaths.DefaultStorageStatePath(accountId), """{"cookies":[]}""");
        File.WriteAllBytes(Path.Combine(root, "license_state.bin"), Encoding.UTF8.GetBytes(licenseText));
        var queuePath = QueuePath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(queuePath)!);
        File.WriteAllBytes(queuePath, Encoding.UTF8.GetBytes(queueText));
    }

    private static void WriteAccount(string path, string accountId, string name, string password, bool append, string archive = "")
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
        };
        var accounts = append && File.Exists(path)
            ? JsonSerializer.Deserialize<List<TikTokAccountProfile>>(File.ReadAllText(path), options) ?? []
            : [];
        accounts.Add(new TikTokAccountProfile
        {
            Id = accountId,
            Name = name,
            TiktokLoginEmail = $"{accountId}@example.test",
            TiktokLoginPassword = password,
            TiktokUploadProfilePath = Path.Combine(Path.GetDirectoryName(path)!, "workspace"),
            TiktokArchiveRootDir = archive,
        });
        File.WriteAllText(path, JsonSerializer.Serialize(accounts, options));
    }

    private static List<TikTokAccountProfile> ReadAccounts(string path)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
        };
        return JsonSerializer.Deserialize<List<TikTokAccountProfile>>(File.ReadAllText(path), options) ?? [];
    }

    private static string QueuePath(string root) =>
        WorkspaceQueuePaths.QueueDatabasePath(Path.Combine(root, "workspace"));

    private static void InsertLocalOnlyRows(string databasePath)
    {
        using var connection = AppDatabaseInitializer.OpenConnection(databasePath);
        using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO app_settings (key, value_json, updated_at)
            VALUES ('custom_marker', '"keep"', '2026-10-18T00:00:00');
            INSERT INTO upload_task_events (event_id, payload_json, created_at)
            VALUES ('evt-local', '{}', $createdAt);
            """;
        command.Parameters.AddWithValue("$createdAt", DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"));
        command.ExecuteNonQuery();
    }

    private static string ReadSetting(string databasePath, string key)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value_json FROM app_settings WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        return (string)command.ExecuteScalar()!;
    }

    private static int CountEvents(string databasePath)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM upload_task_events";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static string CreateRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), "tiktok-config-sync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class DataRootScope : IDisposable
    {
        private readonly string? _previous;

        public DataRootScope(string path)
        {
            _previous = AppPaths.DataRootOverride;
            AppPaths.DataRootOverride = path;
        }

        public void Dispose() => AppPaths.DataRootOverride = _previous;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handler(request);
    }
}
