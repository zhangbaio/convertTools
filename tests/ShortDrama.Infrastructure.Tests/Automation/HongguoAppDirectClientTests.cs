using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ShortDrama.Core.Models;
using ShortDrama.Infrastructure.Automation;
using Xunit;

namespace ShortDrama.Infrastructure.Tests.Automation;

public sealed class HongguoAppDirectClientTests
{
    [Fact]
    public async Task LiveSearchEpisodesAndPlayback()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("HONGUO_LIVE"), "1", StringComparison.Ordinal))
            return;

        Assert.True(HongguoAppEmulatorIdentity.TryRead(out var deviceId, out var installId));
        Assert.InRange(deviceId.Length, 10, 24);
        Assert.InRange(installId.Length, 10, 24);
        using var http = new HttpClient();
        var client = new HongguoAppDirectClient(http);
        var used = HongguoAppDirectClient.EmulatorChainUses;
        var items = await client.SearchAsync("长公主", 1, CancellationToken.None);
        Assert.True(items.Count > 0);
        var item = items.FirstOrDefault(candidate => candidate.Title.Contains("长公主", StringComparison.Ordinal)) ?? items[0];
        var episodes = await client.GetEpisodesAsync(item.BookId, CancellationToken.None);
        Assert.True(episodes.Count > 0);
        Assert.True(HongguoHighCrypto.TryDecodeEpisodeId(episodes[0].VideoId, out _, out _, out var videoId));
        var probe = await client.ProbePlaybackAsync(videoId, CancellationToken.None);
        Assert.True(probe.Count >= 5);
        Assert.True(probe.AllHaveUrl);
        Assert.True(probe.AllHaveSpade);
        var playback = await client.GetVideoPlaybackAsync(episodes[0].VideoId, "1080", CancellationToken.None);
        Assert.True(playback.Encrypted);
        Assert.True(playback.SpadeA.Length > 0);
#pragma warning disable xUnit2009
        Assert.True(playback.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
#pragma warning restore xUnit2009
        Assert.True(playback.EncryptedUrls.Count > 0);
        Assert.True(HongguoAppDirectClient.EmulatorChainUses >= used + 4);
    }

    [Fact]
    public async Task LiveFreshComputerPlaybackWithoutEmulator()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("HONGUO_LIVE"), "1", StringComparison.Ordinal))
            return;

        var devicePath = Path.Combine(Path.GetTempPath(), "hongguo-fresh-" + Guid.NewGuid().ToString("N") + ".json");
        HongguoAppDirectClient.ReadEmulatorDevice = (out string deviceId, out string installId) =>
        {
            deviceId = "";
            installId = "";
            return false;
        };
        HongguoAppDirectClient.AuditDevicePathOverride = devicePath;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };
            var client = new HongguoAppDirectClient(http);
            var before = HongguoAppDirectClient.EmulatorChainUses;
            var items = await client.SearchAsync("无价先生", 1, CancellationToken.None);
            Assert.True(items.Count > 0);
            var episodes = await client.GetEpisodesAsync(items[0].BookId, CancellationToken.None);
            Assert.True(episodes.Count >= 3);
            for (var index = 0; index < 3; index++)
            {
                var playback = await client.GetVideoPlaybackAsync(episodes[index].VideoId, "1080", CancellationToken.None);
                Assert.StartsWith("https://", playback.Url, StringComparison.OrdinalIgnoreCase);
            }

            Assert.Equal(before, HongguoAppDirectClient.EmulatorChainUses);
        }
        finally
        {
            HongguoAppDirectClient.ReadEmulatorDevice = null;
            HongguoAppDirectClient.AuditDevicePathOverride = null;
            try { File.Delete(devicePath); } catch { /* 临时身份用完即删。 */ }
        }
    }

    [Fact]
    public void SignedMediaUrlRejectsBadCiphertext()
    {
        var shortCipher = Assert.Throws<HongguoHighException>(() =>
            HongguoSignedPlayback.DecryptMediaUrl("YQ==", [1, 2, 3]));
        Assert.Equal("链路 2 地址密文格式无效", shortCipher.Message);
        var badHeader = Convert.ToBase64String(new byte[20]);
        var header = Assert.Throws<HongguoHighException>(() =>
            HongguoSignedPlayback.DecryptMediaUrl(badHeader, [1, 2, 3]));
        Assert.Equal("链路 2 地址密文格式无效", header.Message);
        Assert.Equal(
            "链路 2 地址不受支持",
            Assert.Throws<HongguoHighException>(() =>
                HongguoSignedPlayback.RequireHttpsHost("http://v.fqnovelvod.com/a", HongguoSignedPlayback.VodDomains)).Message);
        var allowed = HongguoSignedPlayback.RequireHttpsHost("https://v.fqnovelvod.com/a", HongguoSignedPlayback.VodDomains);
        Assert.Contains("fqnovelvod.com", allowed, StringComparison.Ordinal);
    }

    [Fact]
    public void SavedPlaybackIdentityRequiresBothNumbers()
    {
        Assert.True(HongguoGuestPlayback.IsSavedIdentity("1234567890123456", "1234567890123457"));
        Assert.False(HongguoGuestPlayback.IsSavedIdentity("", "1234567890123457"));
        Assert.False(HongguoGuestPlayback.IsSavedIdentity("12345", "1234567890123457"));
    }

    [Theory]
    [InlineData("hit")]
    [InlineData("empty")]
    [InlineData("invalid")]
    public async Task PlayletUsesOnlyCombinedSearchAndPreservesDownloadSource(string scenario)
    {
        var dir = Directory.CreateTempSubdirectory("playlet-search-");
        HongguoAppDirectClient.ReadEmulatorDevice = NoEmulator;
        HongguoAppDirectClient.AuditDevicePathOverride = Path.Combine(dir.FullName, "identity.json");
        try
        {
            var urls = new List<string>();
            using var http = new HttpClient(Script(urls, _ => Json(scenario switch
            {
                "hit" => """{"code":0,"search_tabs":[{"data":[{"book_id":"7714701329779674174","video_detail":{"series_title":"我靠打猎护全家","episode_cnt":77}}]}]}""",
                "empty" => """{"code":0,"search_tabs":[{"data":[]}]}""",
                _ => """{"code":0,"unexpected":true}"""
            })));
            var router = new DramaSourceRouter(http, new PlayletSettings(), new HongguoNewApiService(http),
                new HongguoDramaSearchService(http), new HongguoDramaDownloader(http), new HongguoMemoryReaderService());
            var task = router.SearchAsync("我靠打猎护全家", 2, CancellationToken.None, DramaSearchCategory.Comic);
            if (scenario == "invalid") await Assert.ThrowsAsync<HongguoHighException>(() => task);
            else if (scenario == "empty") Assert.Empty(await task);
            else
            {
                var item = Assert.Single(await task);
                Assert.Equal("playlet:7714701329779674174", item.BookId);
                Assert.Equal("我靠打猎护全家", item.Title);
                Assert.Equal(77, item.EpisodeTotal);
            }
            var url = new Uri(Assert.Single(urls));
            Assert.Equal("/reading/bookapi/search/tab/v", url.AbsolutePath);
            Assert.Contains("tab_name=feed", url.Query);
            Assert.Contains("offset=10", url.Query);
        }
        finally
        {
            HongguoAppDirectClient.ReadEmulatorDevice = null;
            HongguoAppDirectClient.AuditDevicePathOverride = null;
            dir.Delete(true);
        }
    }

    private sealed class PlayletSettings : ShortDrama.Core.Interfaces.IDramaSettingsProvider
    {
        public DramaSourceSettings Get() => new() { DramaSourceChain = "playlet", PikachuDramaType = "manga" };
        public void SavePikachuDeviceId(string deviceId) => throw new NotSupportedException();
    }

    [Fact]
    public async Task BookIdQuerySkipsNetwork()
    {
        using var http = new HttpClient();
        var client = new HongguoAppDirectClient(http);
        var items = await client.SearchAsync("1234567890123456", 1, CancellationToken.None, DramaSearchCategory.BookId);
        Assert.Single(items);
        Assert.Equal("1234567890123456", items[0].BookId);
    }

    [Fact]
    public void NewReleaseBodyUsesLatestShelfWithinSevenDays()
    {
        var comic = Encoding.UTF8.GetString(HongguoAppDirectClient.LandpageBody("comic_series", 20));
        Assert.Contains("\"genre\":[\"comic_series\"]", comic, StringComparison.Ordinal);
        Assert.Contains("\"sort\":[\"online_time\"]", comic, StringComparison.Ordinal);
        Assert.Contains("\"online_time\":[\"days_7\"]", comic, StringComparison.Ordinal);
        Assert.Contains("\"offset\":20", comic, StringComparison.Ordinal);
        Assert.Contains("\"session_id\":\"\"", comic, StringComparison.Ordinal);
        var continued = Encoding.UTF8.GetString(
            HongguoAppDirectClient.LandpageBody("ai_series", 20, "20261101161659E2CC17C340F09FAB0FB3"));
        Assert.Contains("\"session_id\":\"20261101161659E2CC17C340F09FAB0FB3\"", continued, StringComparison.Ordinal);
        Assert.Contains("\"offset\":20", continued, StringComparison.Ordinal);

        var ai = Encoding.UTF8.GetString(HongguoAppDirectClient.LandpageBody("ai_series", 0));
        Assert.Contains("\"req_scene\":\"ai_series\"", ai, StringComparison.Ordinal);
        Assert.Contains("\"genre\":[\"ai_series\"]", ai, StringComparison.Ordinal);
        Assert.Contains("\"sort\":[\"online_time\"]", ai, StringComparison.Ordinal);
        Assert.Contains("\"online_time\":[\"days_7\"]", ai, StringComparison.Ordinal);
        Assert.Throws<ArgumentOutOfRangeException>(() => HongguoAppDirectClient.LandpageBody("short_play", 0));
    }

    [Fact]
    public void NewReleasePageReadsSeriesAndStopsWhenServerHasNoMore()
    {
        var root = JsonNode.Parse("""
            {
              "code": 0,
              "data": {
                "has_more": false,
                "cell_list": [
                  {
                    "video_data": {
                      "series_id": "1234567890123456789",
                      "series_title": "测试漫剧",
                      "episode_cnt": 12
                    }
                  }
                ]
              }
            }
            """)!;
        var items = HongguoAppDirectClient.ReadLandpageItems(root);
        Assert.Single(items);
        Assert.Equal("1234567890123456789", items[0].BookId.Split(':')[^1]);
        Assert.Equal("测试漫剧", items[0].Title);
        Assert.Equal(12, items[0].EpisodeTotal);
        Assert.False(HongguoAppDirectClient.LandpageHasMore(root, items.Count));
        var cursor = HongguoAppDirectClient.ReadLandpagePaging(root, 0, items.Count);
        Assert.False(cursor.HasMore);
        Assert.Equal(items.Count, cursor.NextOffset);
    }

    [Fact]
    public void EmulatorChainUsesInstalledVersionAndEncodedResolution()
    {
        var url = HongguoAppDirectClient.BuildEmulatorUrl(
            HongguoAppDirectClient.PlaybackHost,
            "/novel/player/multi_video_model/preload/v1/",
            null,
            "1234567890123456",
            "1234567890123457",
            1700000000000);
        Assert.StartsWith(
            "https://api5-normal-sinfonlineb.fqnovel.com/novel/player/multi_video_model/preload/v1/?",
            url,
            StringComparison.Ordinal);
        Assert.Contains("version_code=74332", url, StringComparison.Ordinal);
        Assert.Contains("version_name=7.4.3.32", url, StringComparison.Ordinal);
        Assert.Contains("device_type=sdk_gphone64_arm64", url, StringComparison.Ordinal);
        Assert.Contains("os_version=13", url, StringComparison.Ordinal);
        Assert.DoesNotContain("25053RT47C", url, StringComparison.Ordinal);
        Assert.DoesNotContain("os_version=16", url, StringComparison.Ordinal);
        var emulator = HongguoAppDirectClient.BuildEmulatorUrl(
            HongguoAppDirectClient.PlaybackHost,
            "/novel/player/multi_video_model/preload/v1/",
            null,
            "1234567890123456",
            "1234567890123457",
            1700000000000,
            new HongguoAppEmulatorIdentity.DeviceProfile("sdk_gphone64_arm64", "google", "33", "13"));
        Assert.Contains("device_type=sdk_gphone64_arm64", emulator, StringComparison.Ordinal);
        Assert.Contains("device_brand=google", emulator, StringComparison.Ordinal);
        Assert.Contains("os_api=33", emulator, StringComparison.Ordinal);
        Assert.Contains("os_version=13", emulator, StringComparison.Ordinal);
        Assert.Contains(
            "Android 13; zh_CN; sdk_gphone64_arm64",
            HongguoAppDirectClient.UserAgent(HongguoAppEmulatorIdentity.DeviceProfile.Installed),
            StringComparison.Ordinal);

        var desktop = HongguoAppDirectClient.BuildDesktopUrl(
            HongguoAppDirectClient.PlaybackHost,
            "/novel/player/multi_video_model/preload/v1/",
            null,
            "1234567890123456",
            "1234567890123457",
            1700000000000);
        Assert.Contains("version_code=74232", desktop, StringComparison.Ordinal);
        Assert.Contains("version_name=7.4.2.32", desktop, StringComparison.Ordinal);
        Assert.Contains("device_type=25053RT47C", desktop, StringComparison.Ordinal);
        Assert.Contains("device_brand=Redmi", desktop, StringComparison.Ordinal);
        Assert.Contains("os_version=16", desktop, StringComparison.Ordinal);
        Assert.Contains("os_api=36", desktop, StringComparison.Ordinal);
        Assert.Contains("resolution=1280%2A2772", desktop, StringComparison.Ordinal);
        Assert.Contains("dpi=520", desktop, StringComparison.Ordinal);
        Assert.Contains("ssmix=a", desktop, StringComparison.Ordinal);
        Assert.Contains("dragon_device_type=phone", desktop, StringComparison.Ordinal);
        Assert.DoesNotContain("74332", desktop, StringComparison.Ordinal);
        Assert.False(HongguoAppDirectClient.IsDesktopPlan(null));
        Assert.False(HongguoAppDirectClient.IsDesktopPlan("1"));
        Assert.True(HongguoAppDirectClient.IsDesktopPlan("2"));
        Assert.Contains("resolution=1080%2A2337", url, StringComparison.Ordinal);
        Assert.Contains("device_id=1234567890123456", url, StringComparison.Ordinal);
        Assert.Contains("iid=1234567890123457", url, StringComparison.Ordinal);
        Assert.EndsWith("_rticket=1700000000000", url, StringComparison.Ordinal);
        Assert.DoesNotContain('*', url);

        var episodes = HongguoAppDirectClient.BuildEmulatorUrl(
            HongguoAppDirectClient.ReadingHost,
            "/novel/player/multi_video_detail/preload/v1",
            null,
            "1234567890123456",
            "1234567890123457",
            1700000000000);
        Assert.StartsWith("https://reading.snssdk.com/novel/player/multi_video_detail/preload/v1?", episodes, StringComparison.Ordinal);

        var body = Encoding.UTF8.GetString(HongguoAppDirectClient.EmulatorPlaybackBody("7600111222333444555"));
        Assert.Contains("\"dr_scene\":\"preload\"", body, StringComparison.Ordinal);
        Assert.Contains("\"1004\":[\"7600111222333444555\"]", body, StringComparison.Ordinal);
    }

    [Fact]
    public void EmulatorPrefsKeepACompleteIdentity()
    {
        const string xml = """
            <map>
              <string name="device_id">1234567890123456</string>
              <string name="install_id">1234567890123457</string>
              <string name="klink_egdi">hidden</string>
            </map>
            """;
        Assert.True(HongguoAppEmulatorIdentity.TryParse(xml, out var deviceId, out var installId));
        Assert.Equal("1234567890123456", deviceId);
        Assert.Equal("1234567890123457", installId);
        Assert.False(HongguoAppEmulatorIdentity.TryParse(
            "<map><string name=\"device_id\">0</string><string name=\"install_id\">1234567890123457</string></map>",
            out _,
            out _));
        const string props = """
            [ro.product.model]: [sdk_gphone64_arm64]
            [ro.product.brand]: [google]
            [ro.build.version.release]: [13]
            [ro.build.version.sdk]: [33]
            """;
        Assert.True(HongguoAppEmulatorIdentity.TryParseProfile(props, out var profile));
        Assert.Equal("sdk_gphone64_arm64", profile.Model);
        Assert.Equal("google", profile.Brand);
        Assert.Equal("33", profile.OsApi);
        Assert.Equal("13", profile.OsVersion);
        Assert.False(HongguoAppEmulatorIdentity.TryParseProfile("[ro.product.model]: [25053RT47C]", out _));
    }

    [Fact]
    public void NewReleasePagingKeepsSessionAndNextOffset()
    {
        var root = JsonNode.Parse("""
            {
              "code": 0,
              "data": {
                "has_more": true,
                "next_offset": 20,
                "session_id": "20261101161659E2CC17C340F09FAB0FB3",
                "video_data": []
              }
            }
            """)!;
        var cursor = HongguoAppDirectClient.ReadLandpagePaging(root, 0, 20);
        Assert.True(cursor.HasMore);
        Assert.Equal(20, cursor.NextOffset);
        Assert.Equal("20261101161659E2CC17C340F09FAB0FB3", cursor.SessionId);
    }

    [Fact]
    public async Task DesktopPlanPlaybackUsesVideoTabModel()
    {
        var urls = new List<string>();
        var headers = new List<string>();
        const string videoId = "7600111222333444555";
        var model = """
            {"code":0,"message":"success","data":{"video_model":"{\"video_list\":[{\"main_url\":\"https://v.fqnovelvod.com/a\",\"codec_type\":\"bytevc1\",\"video_meta\":{\"definition\":\"1080p\",\"size\":12}}]}"}}
            """;
        using var http = new HttpClient(Script(urls, _ => Json(model), headers));
        var client = new HongguoAppDirectClient(http);
        var playback = await client.GetVideoPlaybackAsync(
            HongguoHighCrypto.EncodeEpisodeId("1234567890123456", 1, videoId),
            "1080",
            CancellationToken.None,
            "2855907370751180",
            "2855907370755276",
            streamLink1: false,
            streamLink2: true,
            plan: "2");

        Assert.StartsWith("https://v.fqnovelvod.com/a", playback.Url, StringComparison.Ordinal);
        Assert.Contains(urls, url => url.Contains("https://api5-normal-sinfonlineb.fqnovel.com/reading/bookapi/video_tab/multi_video_model/v1/?", StringComparison.Ordinal));
        Assert.Contains(urls, url => url.Contains("version_name=7.4.5.32", StringComparison.Ordinal));
        Assert.Contains(urls, url => url.Contains("version_code=74532", StringComparison.Ordinal));
        Assert.Contains(urls, url => url.Contains("device_level=1", StringComparison.Ordinal));
        Assert.Contains(urls, url => url.Contains("video_id_type=0", StringComparison.Ordinal));
        Assert.Contains(urls, url => url.Contains("video_id=" + videoId, StringComparison.Ordinal));
        Assert.Contains(headers, name => name == "x-khronos");
        Assert.Contains(headers, name => name == "x-ladon");
        Assert.Contains(headers, name => name == "x-argus");
        Assert.Contains(headers, name => name == "x-gorgon");
        Assert.Contains(headers, name => name == "x-helios");
        Assert.Contains(headers, name => name == "x-medusa");
    }

    [Fact]
    public async Task DesktopPlanPlaybackReadsVideoModelDataKeyedByVideoId()
    {
        const string videoId = "7600111222333444555";
        var model = """
            {"code":0,"message":"SUCCESS","data":{"video_model_data":{"VID":{"video_model":"{\"video_list\":[{\"main_url\":\"https://v.fqnovelvod.com/a\",\"codec_type\":\"bytevc1\",\"video_meta\":{\"definition\":\"1080p\",\"size\":12}}]}","expire_time":1}}}}
            """.Replace("VID", videoId, StringComparison.Ordinal);
        using var http = new HttpClient(Script([], _ => Json(model)));
        var client = new HongguoAppDirectClient(http);

        var playback = await client.GetVideoPlaybackAsync(
            HongguoHighCrypto.EncodeEpisodeId("1234567890123456", 1, videoId),
            "1080",
            CancellationToken.None,
            "2855907370751180",
            "2855907370755276",
            streamLink1: false,
            streamLink2: true,
            plan: "1");

        Assert.Equal("https://v.fqnovelvod.com/a", playback.Url);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("2", false)]
    public async Task SecondPlaybackLinkReusesIdentityRefreshedByFirstLink(string plan, bool saveIdentity)
    {
        const string initialDevice = "1234567890123456";
        const string initialInstall = "1234567890123457";
        const string refreshedDevice = "1234567890123458";
        const string refreshedInstall = "1234567890123459";
        var urls = new List<string>();
        var saves = new List<(string Device, string Install)>();
        using var http = new HttpClient(Script(urls, request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.Contains("device_register", StringComparison.Ordinal))
                return Json($$"""{"code":0,"device_id_str":"{{refreshedDevice}}","install_id_str":"{{refreshedInstall}}"}""");
            if (request.Method == HttpMethod.Post)
                return Json("""{"code":0,"data":{}}""");
            return Json(AuditModel);
        }));
        var client = new HongguoAppDirectClient(http);

        var model = await client.GetPlaybackModelAsync(
            HongguoHighCrypto.EncodeEpisodeId("1234567890123000", 1, "7600111222333444555"),
            CancellationToken.None, initialDevice, initialInstall,
            persist: saveIdentity ? (device, install) => saves.Add((device, install)) : null,
            plan: plan);

        Assert.NotNull(model["video_list"]);
        var fallback = Assert.Single(urls, url => url.Contains("/reading/bookapi/video_tab/", StringComparison.Ordinal));
        Assert.Contains($"device_id={refreshedDevice}", fallback, StringComparison.Ordinal);
        Assert.Contains($"iid={refreshedInstall}", fallback, StringComparison.Ordinal);
        Assert.Single(urls, url => url.Contains("device_register", StringComparison.Ordinal));
        if (saveIdentity)
            Assert.Equal((refreshedDevice, refreshedInstall), Assert.Single(saves));
        else
            Assert.Empty(saves);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task ExplicitPlaybackRestrictionStopsBeforeIdentityRefreshOrFallback(HttpStatusCode status)
    {
        var urls = new List<string>();
        using var http = new HttpClient(Script(urls, _ => new HttpResponseMessage(status)
        {
            Content = new StringContent("fixture-response-body"),
        }));
        var client = new HongguoAppDirectClient(http);

        var error = await Assert.ThrowsAsync<HongguoHighException>(() => client.GetPlaybackModelAsync(
            HongguoHighCrypto.EncodeEpisodeId("1234567890123000", 1, "7600111222333444555"),
            CancellationToken.None, "1234567890123456", "1234567890123457", plan: "1"));

        Assert.Single(urls);
        Assert.Equal((int)status, error.Code);
        Assert.Contains($"链路 1 失败：播放请求失败（HTTP {(int)status}）", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-response-body", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(401, true)]
    [InlineData(403, true)]
    [InlineData(429, true)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(429, false)]
    public async Task PlaybackRestrictionInSuccessfulHttpResponsePreservesCodeWithoutRetrying(int code, bool firstLink)
    {
        var urls = new List<string>();
        using var http = new HttpClient(Script(urls, _ =>
            Json($$"""{"code":{{code}},"message":"fixture-response-body"}""")));
        var client = new HongguoAppDirectClient(http);

        var error = await Assert.ThrowsAsync<HongguoHighException>(() => client.GetPlaybackModelAsync(
            HongguoHighCrypto.EncodeEpisodeId("1234567890123000", 1, "7600111222333444555"),
            CancellationToken.None, "1234567890123456", "1234567890123457", streamLink1: firstLink, plan: "1"));

        Assert.Single(urls);
        Assert.Equal(code, error.Code);
        Assert.Contains(firstLink ? "链路 1 失败" : "链路 2 失败", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-response-body", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "空响应（HTTP 200，empty body）")]
    [InlineData("fixture-response-body", "响应格式无效（HTTP 200）")]
    [InlineData("{\"code\":0,\"data\":{}}", "响应缺少可用的播放模型")]
    public async Task SecondPlaybackLinkDistinguishesInvalidResponsesWithoutLoggingTheBody(string response, string diagnostic)
    {
        using var http = new HttpClient(Script([], _ => Json(response)));
        var client = new HongguoAppDirectClient(http);

        var error = await Assert.ThrowsAsync<HongguoHighException>(() => client.GetPlaybackModelAsync(
            HongguoHighCrypto.EncodeEpisodeId("1234567890123000", 1, "7600111222333444555"),
            CancellationToken.None, "1234567890123456", "1234567890123457", streamLink1: false, plan: "1"));

        Assert.Contains("链路 2 失败", error.Message, StringComparison.Ordinal);
        Assert.Contains(diagnostic, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-response-body", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DesktopPlanLowersToHevcWhenRequestedQualityIsByteVc2()
    {
        var urls = new List<string>();
        var model = """
            {"code":0,"message":"success","data":{"video_model":"{\"video_list\":[{\"main_url\":\"https://v.fqnovelvod.com/1080\",\"codec_type\":\"bytevc2\",\"video_meta\":{\"definition\":\"1080p\",\"size\":20}},{\"main_url\":\"https://v.fqnovelvod.com/720\",\"codec_type\":\"bytevc1\",\"video_meta\":{\"definition\":\"720p\",\"size\":8}}]}"}}
            """;
        using var http = new HttpClient(Script(urls, _ => Json(model)));
        var client = new HongguoAppDirectClient(http);
        var playback = await client.GetVideoPlaybackAsync(
            HongguoHighCrypto.EncodeEpisodeId("1234567890123456", 6, "7600111222333444555"),
            "1080P",
            CancellationToken.None,
            "2855907370751180",
            "2855907370755276",
            streamLink1: false,
            streamLink2: true,
            plan: "2");

        Assert.Equal("https://v.fqnovelvod.com/720", playback.Url);
        Assert.Equal(720, playback.Definition);
    }

    [Fact]
    public async Task DesktopPlanSkipsWhenNoHevcRemains()
    {
        var urls = new List<string>();
        var model = """
            {"code":0,"message":"success","data":{"video_model":"{\"video_list\":[{\"main_url\":\"https://v.fqnovelvod.com/1080\",\"codec_type\":\"bytevc2\",\"video_meta\":{\"definition\":\"1080p\",\"size\":20}},{\"main_url\":\"https://v.fqnovelvod.com/720\",\"codec_type\":\"bytevc2\",\"video_meta\":{\"definition\":\"720p\",\"size\":8}}]}"}}
            """;
        using var http = new HttpClient(Script(urls, _ => Json(model)));
        var client = new HongguoAppDirectClient(http);
        var error = await Assert.ThrowsAsync<HongguoHighException>(() => client.GetVideoPlaybackAsync(
            HongguoHighCrypto.EncodeEpisodeId("1234567890123456", 14, "7600111222333444555"),
            "1080P",
            CancellationToken.None,
            "2855907370751180",
            "2855907370755276",
            streamLink1: false,
            streamLink2: true,
            plan: "2"));

        Assert.Contains("没有 FFmpeg 可播放的下载地址", error.Message, StringComparison.Ordinal);
        Assert.Contains("更换剧集", error.Message, StringComparison.Ordinal);
        Assert.Contains("更换下载链路", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("桌面链路失败", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SavedIdentityDoesNotUseEmulatorPlayback()
    {
        var urls = new List<string>();
        using var http = new HttpClient(Script(urls, _ => Json(AuditModel)));
        var client = new HongguoAppDirectClient(http);
        HongguoAppDirectClient.ReadEmulatorDevice = NoEmulator;
        try
        {
            var playback = await client.GetVideoPlaybackAsync(
                HongguoHighCrypto.EncodeEpisodeId("1234567890123456", 1, "7600111222333444555"),
                "1080",
                CancellationToken.None,
                "1234567890123456",
                "1234567890123457");
            Assert.Equal("https://example.test/a", playback.Url);
            Assert.Contains(urls, url => url.Contains("/novel/player/video_model/v1/", StringComparison.Ordinal));
            Assert.DoesNotContain(urls, url => url.Contains("/multi_video_model/preload/", StringComparison.Ordinal));
        }
        finally
        {
            HongguoAppDirectClient.ReadEmulatorDevice = null;
        }
    }

    [Fact]
    public async Task EmulatorEmptyFallsBackToAuditWithoutRegistering()
    {
        var urls = new List<string>();
        using var http = new HttpClient(Script(urls, request =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";
            if (url.Contains("/multi_video_model/preload/", StringComparison.Ordinal))
                return Json("""{"code":1}""");
            if (url.Contains("/novel/player/video_model/v1/", StringComparison.Ordinal))
                return Json(AuditModel);
            return Json("""{"code":0,"data":{}}""");
        }));
        var client = new HongguoAppDirectClient(http);
        HongguoAppDirectClient.ReadEmulatorDevice = EmulatorPair;
        try
        {
            var playback = await client.GetVideoPlaybackAsync(
                HongguoHighCrypto.EncodeEpisodeId("1234567890123456", 1, "7600111222333444555"),
                "1080",
                CancellationToken.None,
                "9999999999999999",
                "8888888888888888");
            Assert.Equal("https://example.test/a", playback.Url);
            Assert.Contains(urls, url => url.Contains("/multi_video_model/preload/", StringComparison.Ordinal));
            Assert.Contains(urls, url => url.Contains("/novel/player/video_model/v1/", StringComparison.Ordinal));
            Assert.DoesNotContain(urls, url => url.Contains("/service/2/device_register/", StringComparison.Ordinal));
        }
        finally
        {
            HongguoAppDirectClient.ReadEmulatorDevice = null;
        }
    }

    [Fact]
    public async Task EmulatorAndAuditFailureDoesNotRegister()
    {
        var urls = new List<string>();
        using var http = new HttpClient(Script(urls, request =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";
            if (url.Contains("/novel/player/video_model/v1/", StringComparison.Ordinal))
                return Json("""{"code":0,"data":{}}""");
            return Json("""{"code":1}""");
        }));
        var client = new HongguoAppDirectClient(http);
        var devicePath = Path.Combine(Path.GetTempPath(), "hongguo-audit-" + Guid.NewGuid().ToString("N") + ".json");
        HongguoAppDirectClient.ReadEmulatorDevice = EmulatorPair;
        HongguoAppDirectClient.AuditRetryDelayOverride = _ => TimeSpan.Zero;
        HongguoAppDirectClient.AuditDevicePathOverride = devicePath;
        try
        {
            var error = await Assert.ThrowsAsync<HongguoHighException>(() => client.GetVideoPlaybackAsync(
                HongguoHighCrypto.EncodeEpisodeId("1234567890123456", 1, "7600111222333444555"),
                "1080",
                CancellationToken.None));
            Assert.Contains("模拟器链路失败", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(urls, url => url.Contains("/service/2/device_register/", StringComparison.Ordinal));
            Assert.DoesNotContain(urls, url => url.Contains("/multi_video_model/v1/", StringComparison.Ordinal)
                && !url.Contains("/preload/", StringComparison.Ordinal));
        }
        finally
        {
            HongguoAppDirectClient.ReadEmulatorDevice = null;
            HongguoAppDirectClient.AuditRetryDelayOverride = null;
            HongguoAppDirectClient.AuditDevicePathOverride = null;
            try { File.Delete(devicePath); } catch { /* 测试身份用完即删。 */ }
        }
    }

    [Fact]
    public async Task FreshComputerRetriesEmptyAuditUntilPlayback()
    {
        var urls = new List<string>();
        var videoCalls = 0;
        using var http = new HttpClient(Script(urls, request =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";
            if (!url.Contains("/novel/player/video_model/v1/", StringComparison.Ordinal))
                return Json("""{"code":1}""");
            videoCalls++;
            return videoCalls < 3
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) }
                : Json(AuditModel);
        }));
        var client = new HongguoAppDirectClient(http);
        var devicePath = Path.Combine(Path.GetTempPath(), "hongguo-audit-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(devicePath, "{\"device_id\":\"1000000000000001\"}");
        HongguoAppDirectClient.ReadEmulatorDevice = NoEmulator;
        HongguoAppDirectClient.AuditRetryDelayOverride = _ => TimeSpan.Zero;
        HongguoAppDirectClient.AuditDevicePathOverride = devicePath;
        try
        {
            var playback = await client.GetVideoPlaybackAsync(
                HongguoHighCrypto.EncodeEpisodeId("1234567890123456", 1, "7600111222333444555"),
                "1080",
                CancellationToken.None,
                "1234567890123456",
                "1234567890123457");
            Assert.Equal("https://example.test/a", playback.Url);
            Assert.Equal(3, videoCalls);
            Assert.DoesNotContain("1000000000000001", File.ReadAllText(devicePath), StringComparison.Ordinal);
            Assert.DoesNotContain(urls, url => url.Contains("/service/2/device_register/", StringComparison.Ordinal));
            Assert.DoesNotContain(urls, url => url.Contains("/multi_video_model/", StringComparison.Ordinal));
        }
        finally
        {
            HongguoAppDirectClient.ReadEmulatorDevice = null;
            HongguoAppDirectClient.AuditRetryDelayOverride = null;
            HongguoAppDirectClient.AuditDevicePathOverride = null;
            try { File.Delete(devicePath); } catch { /* 测试身份用完即删。 */ }
        }
    }

    [Fact]
    public async Task EmulatorRankUsesInstalledBoardKeys()
    {
        var urls = new List<string>();
        using var http = new HttpClient(Script(urls, _ => Json(RankPayload)));
        var client = new HongguoAppDirectClient(http);
        HongguoAppDirectClient.ReadEmulatorDevice = EmulatorPair;
        try
        {
            var page = await client.GetRankPageAsync("AI剧", "预约榜", 10, CancellationToken.None);
            Assert.Equal("归墟第一季", page.Items[0].Title);
            Assert.True(page.HasMore);
            Assert.Equal(10, page.NextOffset);
            Assert.Contains(urls, url => url.Contains("https://reading.snssdk.com/reading/bookapi/bookmall/cell/change/v?", StringComparison.Ordinal));
            Assert.Contains(urls, url => url.Contains("selected_items=ai_playlet", StringComparison.Ordinal));
            Assert.Contains(urls, url => url.Contains("sub_selected_items=ai_playlet_subscribe", StringComparison.Ordinal));
            Assert.Contains(urls, url => url.Contains("version_name=7.4.3.32", StringComparison.Ordinal));
            Assert.Contains(urls, url => url.Contains("offset=10", StringComparison.Ordinal));
            Assert.Contains(urls, url => url.Contains("device_id=1234567890123456", StringComparison.Ordinal));
        }
        finally
        {
            HongguoAppDirectClient.ReadEmulatorDevice = null;
        }
    }

    [Fact]
    public async Task RankWithoutEmulatorUsesAuditHost()
    {
        var urls = new List<string>();
        using var http = new HttpClient(Script(urls, _ => Json(RankPayload)));
        var client = new HongguoAppDirectClient(http);
        var devicePath = Path.Combine(Path.GetTempPath(), "hongguo-audit-" + Guid.NewGuid().ToString("N") + ".json");
        HongguoAppDirectClient.ReadEmulatorDevice = NoEmulator;
        HongguoAppDirectClient.AuditDevicePathOverride = devicePath;
        try
        {
            var page = await client.GetRankPageAsync("漫剧", "推荐榜", 0, CancellationToken.None);
            Assert.Equal("归墟第一季", page.Items[0].Title);
            Assert.Contains(urls, url => url.Contains("https://api5-normal-sinfonlinea.fqnovel.com/reading/bookapi/bookmall/cell/change/v?", StringComparison.Ordinal));
            Assert.Contains(urls, url => url.Contains("selected_items=comic_series_rank", StringComparison.Ordinal));
            Assert.Contains(urls, url => url.Contains("sub_selected_items=comic_series_hot_rank", StringComparison.Ordinal));
            Assert.DoesNotContain(urls, url => url.Contains("offset=", StringComparison.Ordinal));
        }
        finally
        {
            HongguoAppDirectClient.ReadEmulatorDevice = null;
            HongguoAppDirectClient.AuditDevicePathOverride = null;
            try { File.Delete(devicePath); } catch { /* 测试身份用完即删。 */ }
        }
    }

    [Fact]
    public async Task EpisodeListUsesProvidedLocalIdentityForSeriesDetail()
    {
        var urls = new List<string>();
        var headers = new List<string>();
        const string payload = """
            {"code":0,"data":{"7716875636026903577":{"video_data":{"video_list":[{"vid":"7600111222333444","vid_index":1,"title":"第1集"},{"vid":"7600111222333555","vid_index":2}]}}}}
            """;
        using var http = new HttpClient(Script(urls, _ => Json(payload), headers));
        var client = new HongguoAppDirectClient(http);
        string? savedDevice = null;
        string? savedInstall = null;
        HongguoAppDirectClient.ReadEmulatorDevice = NoEmulator;
        try
        {
            var episodes = await client.GetEpisodesAsync(
                "7716875636026903577",
                CancellationToken.None,
                "1234567890123456",
                "1234567890123457",
                (device, install) =>
                {
                    savedDevice = device;
                    savedInstall = install;
                });
            Assert.Equal(2, episodes.Count);
            Assert.Equal(1, episodes[0].EpisodeNumber);
            Assert.Equal("第1集", episodes[0].Title);
            Assert.Equal(2, episodes[1].EpisodeNumber);
            Assert.True(HongguoHighCrypto.TryDecodeEpisodeId(episodes[0].VideoId, out _, out _, out var videoId));
            Assert.Equal("7600111222333444", videoId);
            Assert.Null(savedDevice);
            Assert.Null(savedInstall);
            Assert.Contains(urls, url => url.Contains("https://reading.snssdk.com/novel/player/multi_video_detail/v1/?", StringComparison.Ordinal));
            Assert.Contains(urls, url => url.Contains("version_code=74732", StringComparison.Ordinal));
            Assert.Contains(urls, url => url.Contains("version_name=7.4.7.32", StringComparison.Ordinal));
            Assert.Contains(urls, url => url.Contains("device_id=1234567890123456", StringComparison.Ordinal));
            Assert.Contains(headers, header => header.Equals("User-Agent", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(urls, url => url.Contains("multi_video_detail/preload", StringComparison.Ordinal));
        }
        finally
        {
            HongguoAppDirectClient.ReadEmulatorDevice = null;
        }
    }

    [Fact]
    public async Task EpisodeListWithoutLocalIdentityUsesTheExistingFallbackWithoutWritingSettings()
    {
        var urls = new List<string>();
        const string payload = """
            {"code":0,"data":{"7716875636026903577":{"video_data":{"video_list":[{"vid":"7600111222333444","vid_index":1,"title":"第1集"}]}}}}
            """;
        using var http = new HttpClient(Script(urls, _ => Json(payload)));
        var client = new HongguoAppDirectClient(http);
        var settingsWritten = false;
        var auditPath = Path.Combine(Path.GetTempPath(), $"hongguo-review-{Guid.NewGuid():N}.json");
        HongguoAppDirectClient.AuditDevicePathOverride = auditPath;
        HongguoAppDirectClient.ReadEmulatorDevice = NoEmulator;
        try
        {
            var episodes = await client.GetEpisodesAsync(
                "7716875636026903577",
                CancellationToken.None,
                persist: (_, _) => settingsWritten = true);
            Assert.Single(episodes);
            Assert.False(settingsWritten);
            Assert.Contains("/multi_video_detail/preload/", Assert.Single(urls), StringComparison.Ordinal);
        }
        finally
        {
            HongguoAppDirectClient.ReadEmulatorDevice = null;
            HongguoAppDirectClient.AuditDevicePathOverride = null;
            File.Delete(auditPath);
        }
    }

    [Fact]
    public async Task CheckedPlaybackWithoutLocalIdentityStopsBeforeAnyRequestOrWrite()
    {
        var urls = new List<string>();
        using var http = new HttpClient(Script(urls, _ => throw new InvalidOperationException("unexpected request")));
        HongguoAppDirectClient.ReadEmulatorDevice = NoEmulator;
        var saved = false;
        try
        {
            var client = new HongguoAppDirectClient(http);
            var episodeId = HongguoHighCrypto.EncodeEpisodeId("7707221895057247257", 1, "7600111222333444");
            var ex = await Assert.ThrowsAsync<HongguoHighException>(() => client.GetPlaybackModelAsync(episodeId,
                CancellationToken.None, persist: (_, _) => saved = true, plan: "1"));
            Assert.Contains("缺少播放设备号和安装号", ex.Message);
            Assert.Empty(urls);
            Assert.False(saved);
        }
        finally
        {
            HongguoAppDirectClient.ReadEmulatorDevice = null;
        }
    }

    [Theory]
    [InlineData("""{"video_list":{"1":{"vid":"7600111222333444","vid_index":1}}}""")]
    [InlineData("""{"video_list":[{"vid":"7600111222333444","vid_index":1}]}""")]
    [InlineData("""[{"video_id":"7600111222333444","number":1}]""")]
    [InlineData("""{"metadata":{"label":"ignore"},"one":{"id":"7600111222333444","index":1}}""")]
    public async Task EpisodeDetailReadsNestedMapsAndArraysWithoutRetrying(string videoData)
    {
        const string seriesId = "7716875636026903577";
        var urls = new List<string>();
        using var http = new HttpClient(Script(urls, _ => Json("{\"data\":{\"video_data\":" + videoData + "}}")));
        var client = new HongguoAppDirectClient(http);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var episodes = await client.GetEpisodesAsync(seriesId, timeout.Token, "1234567890123456", "1234567890123457");
        var episode = Assert.Single(episodes);
        Assert.Equal(1, episode.EpisodeNumber);
        Assert.True(HongguoHighCrypto.TryDecodeEpisodeId(episode.VideoId, out _, out _, out var videoId));
        Assert.Equal("7600111222333444", videoId);
        Assert.Contains(HongguoAppDirectClient.SeriesDetailPath, Assert.Single(urls), StringComparison.Ordinal);
    }

    private const string RankPayload = """
        {"code":0,"data":{"has_more":true,"next_offset":10,"cell_view":{"cell_data":[{"video_data":[{"series_id":"7123456789","title":"归墟第一季","episode_cnt":64}]}]}}}
        """;

    private const string AuditModel = """
        {"code":0,"data":{"video_model":{"video_list":[{"main_url":"https://example.test/a","codec_type":"bytevc1","video_meta":{"definition":"1080p","size":12},"encrypt_info":{"spade_a":"abc"}}]}}}
        """;

    private static bool NoEmulator(out string deviceId, out string installId)
    {
        deviceId = "";
        installId = "";
        return false;
    }

    private static bool EmulatorPair(out string deviceId, out string installId)
    {
        deviceId = "1234567890123456";
        installId = "1234567890123457";
        return true;
    }

    private static HttpMessageHandler Script(List<string> urls, Func<HttpRequestMessage, HttpResponseMessage> respond, List<string>? headers = null) =>
        new RecordingHandler(urls, respond, headers);

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly List<string> _urls;
        private readonly List<string>? _headers;
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        internal RecordingHandler(List<string> urls, Func<HttpRequestMessage, HttpResponseMessage> respond, List<string>? headers = null)
        {
            _urls = urls;
            _headers = headers;
            _respond = respond;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _urls.Add(request.RequestUri?.AbsoluteUri ?? "");
            if (_headers is not null)
            {
                foreach (var header in request.Headers)
                    _headers.Add(header.Key);
            }

            return Task.FromResult(_respond(request));
        }
    }

}
