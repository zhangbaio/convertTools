using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using ShortDrama.Core.Models;
using ShortDrama.Infrastructure.Automation;
using Xunit;

namespace ShortDrama.Infrastructure.Tests.Automation;

[Collection("Hongguo device cache")]
public sealed class HongguoStandardEditionTests
{
    [Fact]
    public void Profile_Uses_Independent_Standard_Identity()
    {
        var profile = HongguoClientProfile.Standard;

        profile.AppId.Should().Be("hongguo_desktop");
        profile.ApiBase.Should().Be("https://m.iusc.cc/api/hongguo/client/v1");
        profile.ClientVersion.Should().Be("2.2.1");
        profile.RegistryKey.Should().Be(@"Software\HongguoDownloader");
        profile.UsesServerBatchPlayback.Should().BeFalse();
        HongguoClientProfile.NormalizeStandardPlaybackMode(null).Should().Be("single");
        HongguoClientProfile.NormalizeStandardPlaybackMode("batch").Should().Be("batch");
        HongguoClientProfile.NormalizeStandardPlaybackMode("unexpected").Should().Be("single");
        HongguoClientProfile.NormalizeEdition(null).Should().Be("high");
        HongguoClientProfile.NormalizeEdition("unexpected").Should().Be("high");
    }

    [Fact]
    public void Startup_Envelope_Uses_Selected_Profile()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var device = new HongguoHighDevice("device-standard", key);
        var inner = HongguoHighCrypto.BuildStartupInner(
            device,
            "/auth/login",
            new JsonObject { ["email"] = "a@example.test" },
            "proof",
            HongguoClientProfile.Standard);
        var envelope = HongguoHighCrypto.BuildStartupEnvelope(
            inner,
            "POST",
            "/auth/login",
            RandomNumberGenerator.GetBytes(32),
            RandomNumberGenerator.GetBytes(32),
            HongguoClientProfile.Standard);

        inner["app_id"]!.GetValue<string>().Should().Be("hongguo_desktop");
        inner["version"]!.GetValue<string>().Should().Be("2.2.1");
        envelope["app_id"]!.GetValue<string>().Should().Be("hongguo_desktop");
        envelope["version"]!.GetValue<string>().Should().Be("2.2.1");
    }

    [Fact]
    public void Configured_Client_Version_Overrides_The_Built_In_Default()
    {
        var unchanged = HongguoClientProfile.Standard.WithClientVersion("  2.2.1  ");
        unchanged.Should().BeSameAs(HongguoClientProfile.Standard);
        HongguoClientProfile.Standard.WithClientVersion(" ").ClientVersion.Should().Be("2.2.1");

        var overridden = HongguoClientProfile.Standard.WithClientVersion("2.3.0");
        overridden.ClientVersion.Should().Be("2.3.0");
        overridden.AppId.Should().Be("hongguo_desktop");
        HongguoClientProfile.Standard.ClientVersion.Should().Be("2.2.1");

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var device = new HongguoHighDevice("device-standard", key);
        var inner = HongguoHighCrypto.BuildStartupInner(
            device,
            "/auth/login",
            new JsonObject { ["email"] = "a@example.test" },
            "proof",
            overridden);

        inner["version"]!.GetValue<string>().Should().Be("2.3.0");
    }

    [Fact]
    public void Startup_Masters_Are_Shared_By_Edition()
    {
        var root = Path.Combine(Path.GetTempPath(), "hongguo-editions-" + Guid.NewGuid().ToString("N"));
        var previous = HongguoHighDeviceStore.CacheDirectoryOverride;
        HongguoHighDeviceStore.CacheDirectoryOverride = root;
        try
        {
            var standardMaster = HongguoHighCrypto.ToBase64Url(Enumerable.Repeat((byte)2, 48).ToArray());
            HongguoHighDeviceStore.CacheStartupMasters(standardMaster, standardMaster, "standard-device", HongguoClientProfile.Standard);

            HongguoHighDeviceStore.LoadStartupMastersRaw(HongguoClientProfile.Standard).Enc.Should().Be(standardMaster);
            HongguoHighDeviceStore.LoadStartupMastersRaw(HongguoClientProfile.High).Enc.Should().Be(standardMaster);
            HongguoHighDeviceStore.GetMastersCachePath(HongguoClientProfile.Standard)
                .Should().Be(HongguoHighDeviceStore.GetMastersCachePath(HongguoClientProfile.High));
        }
        finally
        {
            HongguoHighDeviceStore.CacheDirectoryOverride = previous;
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Standard_Playback_Uses_Detail_Api_And_Prefers_Plain_DirectUrl()
    {
        using var http = new HttpClient();
        var service = new HongguoHighApiService(http);
        var captured = new List<JsonObject>();
        service.AuthedRequestForTests = (_, path, data, _, _) =>
        {
            path.Should().Be("/redguo/sign");
            captured.Add(data.DeepClone().AsObject());
            return Task.FromResult<JsonNode?>(new JsonObject { ["descriptor"] = true });
        };
        service.ExecuteSignedRequestForTests = (_, _, _, _) => Task.FromResult<JsonNode?>(
            new JsonObject
            {
                ["data"] = new JsonObject
                {
                    ["video_list"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["video_id"] = "video-1",
                            ["main_url"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("https://cdn.example/video-360.mp4")),
                            ["url_info"] = new JsonObject
                            {
                                ["main_url_direct_url"] = "https://cdn.example/video-360-direct.mp4"
                            },
                            ["spade_a"] = "decrypt-material-low",
                            ["gear_des_key"] = "0:MP4|1:encrypt|4:360p|5:normal"
                        },
                        new JsonObject
                        {
                            ["video_id"] = "video-1",
                            ["main_url"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("https://cdn.example/video.mp4")),
                            ["url_info"] = new JsonObject
                            {
                                ["main_url_direct_url"] = "https://cdn.example/video-direct.mp4"
                            },
                            ["spade_a"] = "decrypt-material",
                            ["encrypt"] = false,
                            ["size"] = 123456L,
                            ["gear_des_key"] = "0:MP4|1:encrypt|4:1080p|5:normal"
                        }
                    }
                }
            });

        var playback = await service.GetVideoPlaybackAsync(
            new DramaSourceSettings { HghighEdition = "standard" },
            HongguoHighCrypto.EncodeEpisodeId("book-1", 1, "video-1"),
            "1080P",
            CancellationToken.None);

        var detailRequest = captured.Single(item => item["purpose"]!.GetValue<string>() == "multi_video_detail");
        var modelRequest = captured.Single(item => item["purpose"]!.GetValue<string>() == "video_model");
        detailRequest["path"]!.GetValue<string>().Should().Be("/novel/player/multi_video_detail/v1/");
        detailRequest["method"]!.GetValue<string>().Should().Be("POST");
        detailRequest["json"]!["series_id"]!.GetValue<string>().Should().Be("book-1");
        detailRequest["json"]!["biz_param"]!["caller_scene"]!.GetValue<string>().Should().Be("three_col");
        detailRequest["json"]!["biz_param"]!["source"]!.GetValue<int>().Should().Be(7);
        detailRequest["json"]!["biz_param"]!["need_all_video_definition"]!.GetValue<bool>().Should().BeFalse();
        modelRequest["path"]!.GetValue<string>().Should().Be("/novel/player/video_model/v1/");
        modelRequest["requestId"]!.GetValue<string>().Should().StartWith("redguo.video_model:video-1:");
        modelRequest["json"]!["video_id"]!.GetValue<string>().Should().Be("video-1");
        modelRequest["json"]!["series_id"]!.GetValue<string>().Should().Be("book-1");
        playback.Url.Should().Be("https://cdn.example/video-direct.mp4");
        playback.Size.Should().Be(123456L);
        playback.SpadeA.Should().BeEmpty();
        playback.EncryptedUrls.Should().BeEmpty();
        playback.Encrypted.Should().BeFalse();
    }

    [Fact]
    public async Task Standard_Playback_Uses_Batch_Plan_And_One_Series_Detail()
    {
        using var http = new HttpClient();
        var service = new HongguoHighApiService(http);
        var calls = 0;
        service.AuthedRequestForTests = (_, _, data, _, _) =>
        {
            Interlocked.Increment(ref calls);
            var purpose = data["purpose"]!.GetValue<string>();
            if (purpose == "multi_video_detail")
                data["json"]!["series_id"]!.GetValue<string>().Should().Be("book-1");
            else
                data["json"]!["video_id"]!.GetValue<string>().Should().StartWith("video-");
            return Task.FromResult<JsonNode?>(new JsonObject { ["descriptor"] = true });
        };
        service.ExecuteSignedRequestForTests = (_, _, _, _) => Task.FromResult<JsonNode?>(
            new JsonObject
            {
                ["video-1"] = new JsonObject
                {
                    ["video_id"] = "video-1",
                    ["main_url_direct_url"] = "https://cdn.example/video-1.mp4",
                    ["gear_des_key"] = "0:MP4|4:1080p",
                },
                ["video-2"] = new JsonObject
                {
                    ["video_id"] = "video-2",
                    ["main_url_direct_url"] = "https://cdn.example/video-2.mp4",
                    ["gear_des_key"] = "0:MP4|4:1080p",
                },
                ["video-3"] = new JsonObject
                {
                    ["video_id"] = "video-3",
                    ["main_url_direct_url"] = "https://cdn.example/video-3.mp4",
                    ["gear_des_key"] = "0:MP4|4:1080p",
                }
            });
        var settings = new DramaSourceSettings { HghighEdition = "standard" };
        var encoded = Enumerable.Range(1, 3)
            .Select(index => HongguoHighCrypto.EncodeEpisodeId("book-1", index, $"video-{index}"))
            .ToArray();

        using var plan = service.RegisterBatchParsePlan(settings, encoded, "1080P", 3);
        var playback = await Task.WhenAll(encoded.Select(id =>
            service.GetVideoPlaybackAsync(settings, id, "1080P", CancellationToken.None)));

        calls.Should().Be(4, "默认单集请求应代签一次系列详情，再按集请求 video_model");
        playback.Select(item => item.Url).Should().Equal(
            "https://cdn.example/video-1.mp4",
            "https://cdn.example/video-2.mp4",
            "https://cdn.example/video-3.mp4");
        playback.Should().OnlyContain(item => !item.Encrypted && item.EncryptedUrls.Count == 0);
    }

    [Fact]
    public async Task Standard_Playback_Reuses_Cached_Series_Detail_Across_Episodes()
    {
        using var http = new HttpClient();
        var service = new HongguoHighApiService(http);
        var purposes = new List<string>();
        service.AuthedRequestForTests = (_, _, data, _, _) =>
        {
            lock (purposes)
                purposes.Add(data["purpose"]!.GetValue<string>());
            return Task.FromResult<JsonNode?>(new JsonObject { ["descriptor"] = true });
        };
        service.ExecuteSignedRequestForTests = (_, _, _, _) => Task.FromResult<JsonNode?>(
            new JsonObject
            {
                ["video_list"] = new JsonArray(
                    Enumerable.Range(1, 2).Select(index => (JsonNode)new JsonObject
                    {
                        ["video_id"] = $"video-{index}",
                        ["main_url_direct_url"] = $"https://cdn.example/video-{index}.mp4",
                        ["gear_des_key"] = "0:MP4|4:1080p",
                    }).ToArray())
            });
        var settings = new DramaSourceSettings
        {
            HghighEdition = "standard",
            HghighAccount = "cache@example.com",
            HghighStandardDeviceId = "std-device"
        };

        var first = await service.GetVideoPlaybackAsync(
            settings,
            HongguoHighCrypto.EncodeEpisodeId("book-1", 1, "video-1"),
            "1080P",
            CancellationToken.None);
        var second = await service.GetVideoPlaybackAsync(
            settings,
            HongguoHighCrypto.EncodeEpisodeId("book-1", 2, "video-2"),
            "1080P",
            CancellationToken.None);

        purposes.Should().Equal("multi_video_detail", "video_model", "video_model");
        first.Url.Should().Be("https://cdn.example/video-1.mp4");
        second.Url.Should().Be("https://cdn.example/video-2.mp4");
    }

    [Fact]
    public async Task Standard_Batch_Playback_Uses_One_Multi_Video_Model_Request()
    {
        using var http = new HttpClient();
        var service = new HongguoHighApiService(http);
        var captured = new List<JsonObject>();
        service.AuthedRequestForTests = (_, _, data, _, _) =>
        {
            captured.Add(data.DeepClone().AsObject());
            return Task.FromResult<JsonNode?>(new JsonObject { ["descriptor"] = true });
        };
        service.ExecuteSignedRequestForTests = (_, _, _, _) => Task.FromResult<JsonNode?>(
            new JsonObject
            {
                ["video-1"] = new JsonObject
                {
                    ["video_id"] = "video-1",
                    ["main_url_direct_url"] = "https://cdn.example/video-1.mp4",
                    ["gear_des_key"] = "0:MP4|4:1080p",
                },
                ["video-2"] = new JsonObject
                {
                    ["video_id"] = "video-2",
                    ["main_url_direct_url"] = "https://cdn.example/video-2.mp4",
                    ["gear_des_key"] = "0:MP4|4:1080p",
                }
            });
        var settings = new DramaSourceSettings
        {
            HghighEdition = "standard",
            HghighStandardPlaybackMode = "batch"
        };
        var encoded = new[]
        {
            HongguoHighCrypto.EncodeEpisodeId("book-1", 1, "video-1"),
            HongguoHighCrypto.EncodeEpisodeId("book-1", 2, "video-2"),
        };

        using var plan = service.RegisterBatchParsePlan(settings, encoded, "1080P", 2);
        var playback = await Task.WhenAll(encoded.Select(id =>
            service.GetVideoPlaybackAsync(settings, id, "1080P", CancellationToken.None)));

        var modelRequest = captured.Single(item => item["purpose"]!.GetValue<string>() == "multi_video_model");
        modelRequest["path"]!.GetValue<string>().Should().Be("/novel/player/multi_video_model/v1/");
        modelRequest["json"]!["mixed_video_id_map"]!["1"]!.AsArray().Should().HaveCount(2);
        playback.Select(item => item.Url).Should().Equal(
            "https://cdn.example/video-1.mp4",
            "https://cdn.example/video-2.mp4");
    }

    [Fact]
    public async Task Standard_Playback_Reports_Status_Envelope_Without_A_Video_Url()
    {
        using var http = new HttpClient();
        var service = new HongguoHighApiService(http);
        service.AuthedRequestForTests = (_, _, data, _, _) =>
            Task.FromResult<JsonNode?>(new JsonObject { ["purpose"] = data["purpose"]!.GetValue<string>() });
        service.ExecuteSignedRequestForTests = (descriptor, _, _, _) =>
        {
            if (descriptor?["purpose"]?.GetValue<string>() == "multi_video_detail")
            {
                return Task.FromResult<JsonNode?>(new JsonObject { ["video_id"] = "video-1" });
            }

            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["Code"] = 0,
                ["Message"] = "success",
                ["BaseResp"] = new JsonObject(),
                ["StatusMessage"] = "signature rejected",
                ["StatusCode"] = 8,
            });
        };

        var act = () => service.GetVideoPlaybackAsync(
            new DramaSourceSettings { HghighEdition = "standard" },
            HongguoHighCrypto.EncodeEpisodeId("book-1", 1, "video-1"),
            "1080P",
            CancellationToken.None);

        var error = await act.Should().ThrowAsync<HongguoHighException>();
        error.Which.Message.Should().Contain("signature rejected");
        error.Which.Message.Should().Contain("StatusCode=8");
    }
}
