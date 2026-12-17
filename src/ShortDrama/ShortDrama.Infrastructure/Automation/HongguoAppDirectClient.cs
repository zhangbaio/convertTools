using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ShortDrama.Core.Models;

namespace ShortDrama.Infrastructure.Automation;

/// <summary>
/// 红果 APP 下载的搜索、剧集、榜单和播放地址。
/// 榜单走 reading 的 bookmall/cell/change，漫剧和 AI 剧的榜单键跟已安装红果的排行榜一致。
/// 剧集列表优先使用设置中保存的本机身份请求详情接口。没有已保存的身份时，沿用本机模拟器或原有回退链路。
/// 方案1的播放优先使用已保存的本机身份，也可使用当前模拟器的身份。
/// 只有本机模拟器里读到的设备号才走 preload。设置里保存或自动注册的号不走这条链路。
/// 查询保持已安装的 7.4.3.32 精简参数；机型、品牌和系统版本读模拟器自身。
/// 没有模拟器设备时，播放用单集接口。连续空包就更换本机 audit 设备号并马上重试，仍失败再按勾选走链路 1 和链路 2。
/// 模拟器设备在时，播放空包只在 preload 上退避重试，仍失败再试一次单集接口，不再注册新设备。
/// 取流链路和 SDPwh 一致：至少一条，多选时先链路 1 再链路 2。
/// 链路 1 是播放接口。链路 2 是已安装 SDPwh 的 GET /reading/bookapi/video_tab/multi_video_model/v1/，版本 7.4.5.32，x-medusa 用 v5 前缀，模型在 data.video_model_data 下。
/// </summary>
internal sealed class HongguoAppDirectClient
{
    internal const string PlaybackHost = "https://api5-normal-sinfonlineb.fqnovel.com";
    internal const string ReadingHost = "https://reading.snssdk.com";
    private const string SearchPath = "/reading/bookapi/search/tab/v";
    private const string EpisodePath = "/novel/player/multi_video_detail/preload/v1";
    internal const string SeriesDetailPath = "/novel/player/multi_video_detail/v1/";
    private const string PlaybackPath = "/novel/player/multi_video_model/preload/v1/";
    private const string EmulatorBuildId = "TE1A.220922.034";

    private static readonly (string Key, string Value)[] EmulatorQuery =
    [
        ("device_platform", "android"),
        ("channel", "update_64"),
        ("aid", "8662"),
        ("app_name", "novelread"),
        ("version_code", "74332"),
        ("version_name", "7.4.3.32"),
        ("manifest_version_code", "74332"),
        ("update_version_code", "74332"),
        ("resolution", "1080*2337"),
        ("dpi", "420"),
        ("device_type", "sdk_gphone64_arm64"),
        ("device_brand", "google"),
        ("os_api", "33"),
        ("os_version", "13"),
        ("ac", "wifi"),
        ("pv_player", "74332"),
    ];

    private const string DesktopUserAgent =
        "com.phoenix.read/74232 (Linux; U; Android 16; zh_CN; 25053RT47C; Build/BP2A.250605.031.A3)";

    private const string DesktopModelUserAgent =
        "com.phoenix.read/74532 (Linux; U; Android 16; zh_CN; 25053RT47C; Build/BP2A.250605.031.A3)";

    private const string SdpwhUserAgent =
        "com.phoenix.read/74732 (Linux; U; Android 16; zh_CN; 25053RT47C; Build/BP2A.250605.031.A3)";

    private static readonly (string Key, string Value)[] SdpwhDetailQuery =
    [
        ("device_platform", "android"),
        ("channel", "update_64"),
        ("aid", "8662"),
        ("app_name", "novelread"),
        ("os", "android"),
        ("ssmix", "a"),
        ("language", "zh"),
        ("version_code", "74732"),
        ("version_name", "7.4.7.32"),
        ("manifest_version_code", "74732"),
        ("update_version_code", "74732"),
        ("resolution", "1280*2772"),
        ("dpi", "520"),
        ("device_type", "25053RT47C"),
        ("device_brand", "Redmi"),
        ("os_api", "36"),
        ("os_version", "16"),
        ("ac", "wifi"),
        ("pv_player", "74732"),
        ("host_abi", "arm64-v8a"),
        ("dragon_device_type", "phone"),
        ("compliance_status", "0"),
        ("need_personal_recommend", "1"),
        ("player_so_load", "1"),
        ("is_android_pad_screen", "0"),
    ];

    private static readonly (string Key, string Value)[] DesktopQuery =
    [
        ("device_platform", "android"),
        ("channel", "update_64"),
        ("aid", "8662"),
        ("app_name", "novelread"),
        ("os", "android"),
        ("ssmix", "a"),
        ("language", "zh"),
        ("version_code", "74232"),
        ("version_name", "7.4.2.32"),
        ("manifest_version_code", "74232"),
        ("update_version_code", "74232"),
        ("resolution", "1280*2772"),
        ("dpi", "520"),
        ("device_type", "25053RT47C"),
        ("device_brand", "Redmi"),
        ("os_api", "36"),
        ("os_version", "16"),
        ("ac", "wifi"),
        ("pv_player", "74232"),
        ("host_abi", "arm64-v8a"),
        ("dragon_device_type", "phone"),
        ("compliance_status", "0"),
        ("need_personal_recommend", "1"),
        ("player_so_load", "1"),
        ("is_android_pad_screen", "0"),
    ];

    internal static bool IsDesktopPlan(string? plan) =>
        string.Equals(plan?.Trim(), "2", StringComparison.Ordinal);

    internal static int EmulatorChainUses;

    internal delegate bool EmulatorDeviceReader(out string deviceId, out string installId);

    /// <summary>测试注入。为空时读本机模拟器的 applog。</summary>
    internal static EmulatorDeviceReader? ReadEmulatorDevice;

    /// <summary>测试注入。为空时用本机保存的 audit 设备号。</summary>
    internal static string? AuditDevicePathOverride;

    /// <summary>测试注入。为空时用播放空包的退避间隔。</summary>
    internal static Func<int, TimeSpan>? AuditRetryDelayOverride;

    private readonly HttpClient _httpClient;
    private readonly HongguoGuestPlayback _playback;
    private readonly HongguoSignedPlayback _signed;

    internal HongguoAppDirectClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
        _playback = new HongguoGuestPlayback(httpClient);
        _signed = new HongguoSignedPlayback(_playback);
    }

    internal async Task<IReadOnlyList<DramaSearchItem>> SearchAsync(
        string keyword,
        int page,
        CancellationToken cancellationToken,
        string? searchCategory = null,
        string? deviceId = null,
        string? installId = null,
        Action<string, string>? persist = null,
        string? plan = null)
    {
        var trimmed = (keyword ?? "").Trim();
        if (trimmed.Length == 0)
            return [];
        if (IsBookIdQuery(trimmed, searchCategory))
        {
            return page > 1
                ? []
                : [new DramaSearchItem(trimmed, trimmed, "", 0, "", "")];
        }

        var offset = Math.Max(0, (Math.Max(1, page) - 1) * 10);
        var extra = new KeyValuePair<string, string>[]
        {
            new("query", trimmed),
            new("tab_name", "feed"),
            new("search_source", "1"),
            new("offset", offset.ToString()),
            new("count", "10"),
            new("use_correct", "true"),
        };
        JsonNode? root = null;
        Exception? emulatorError = null;
        var desktop = IsDesktopPlan(plan);
        if (desktop && HongguoGuestPlayback.IsSavedIdentity(deviceId, installId))
        {
            try
            {
                root = await SendEmulatorAsync(
                    HttpMethod.Get, PlaybackHost, SearchPath, null, extra, deviceId!.Trim(), installId!.Trim(), cancellationToken, desktop: true);
                EmulatorChainUses++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                emulatorError = ex;
            }
        }
        else if (!desktop && TryReadEmulator(out var did, out var iid))
        {
            try
            {
                root = await SendEmulatorAsync(
                    HttpMethod.Get, PlaybackHost, SearchPath, null, extra, did, iid, cancellationToken);
                EmulatorChainUses++;
                Remember(deviceId, installId, did, iid, persist);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                emulatorError = ex;
            }
        }

        if (root is null)
        {
            try
            {
                root = await SendAsync(HttpMethod.Get, SearchPath, null, extra, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var detail = emulatorError is null ? "红果搜索失败" : $"红果搜索失败：{emulatorError.Message}";
                throw new HongguoHighException(detail, 0, ex);
            }
        }

        var results = new List<DramaSearchItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cell in SearchCells(root))
        {
            foreach (var item in MapCell(cell))
            {
                if (item.BookId.Length > 0 && seen.Add(item.BookId))
                    results.Add(item);
            }
        }
        return results;
    }

    internal async Task<IReadOnlyList<HongguoNewApiService.HongguoEpisodeInfo>> GetEpisodesAsync(
        string bookId,
        CancellationToken cancellationToken,
        string? deviceId = null,
        string? installId = null,
        Action<string, string>? persist = null,
        string? plan = null)
    {
        var seriesId = RawSeriesId(bookId);
        if (seriesId.Length == 0)
            return [];

        var body = HongguoPureSign.EpisodesBody(seriesId);
        var desktop = IsDesktopPlan(plan);
        if (desktop && HongguoGuestPlayback.IsSavedIdentity(deviceId, installId))
        {
            var episodes = await ReadEpisodesAttempts(
                () => SendEmulatorAsync(HttpMethod.Post, ReadingHost, EpisodePath, body, null, deviceId!.Trim(), installId!.Trim(), cancellationToken, attempts: 1, desktop: true),
                seriesId,
                cancellationToken);
            if (episodes.Count > 0)
            {
                EmulatorChainUses++;
                return episodes;
            }
        }

        if (!desktop && HongguoGuestPlayback.IsSavedIdentity(deviceId, installId))
        {
            var episodes = await ReadEpisodesAttempts(
                () => SendEmulatorAsync(HttpMethod.Post, ReadingHost, SeriesDetailPath, SeriesDetailBody(seriesId), null,
                    deviceId!.Trim(), installId!.Trim(), cancellationToken, attempts: 1, sdpwh: true),
                seriesId,
                cancellationToken);
            if (episodes.Count > 0)
                return episodes;
        }

        if (!desktop && TryReadEmulator(out var did, out var iid))
        {
            var episodes = await ReadEpisodesAttempts(
                () => SendEmulatorAsync(HttpMethod.Post, ReadingHost, EpisodePath, body, null, did, iid, cancellationToken, attempts: 1),
                seriesId,
                cancellationToken);
            if (episodes.Count > 0)
            {
                EmulatorChainUses++;
                Remember(deviceId, installId, did, iid, persist);
                return episodes;
            }
        }

        var audit = await ReadEpisodesAttempts(
            () => SendAsync(HttpMethod.Post, EpisodePath, body, null, cancellationToken, attempts: 1),
            seriesId,
            cancellationToken);
        if (audit.Count > 0)
            return audit;
        throw new HongguoHighException("剧集列表获取失败");
    }

    internal const string RankPath = "/reading/bookapi/bookmall/cell/change/v";

    internal async Task<HongguoRankPage> GetRankPageAsync(
        string category,
        string board,
        int offset,
        CancellationToken cancellationToken,
        string? deviceId = null,
        string? installId = null,
        Action<string, string>? persist = null,
        string? plan = null)
    {
        if (!HongguoRankCatalog.TryResolve(category, board, out var query))
            throw new HongguoHighException(HongguoRankCatalog.UnavailableReason(category, board) ?? "未知榜单");

        var extra = RankQuery(query, Math.Max(0, offset));
        JsonNode? root = null;
        Exception? primary = null;
        var desktop = IsDesktopPlan(plan);
        if (desktop && HongguoGuestPlayback.IsSavedIdentity(deviceId, installId))
        {
            try
            {
                root = await SendEmulatorAsync(
                    HttpMethod.Get, ReadingHost, RankPath, null, extra, deviceId!.Trim(), installId!.Trim(), cancellationToken, desktop: true);
                EmulatorChainUses++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                primary = ex;
            }
        }
        else if (!desktop && TryReadEmulator(out var did, out var iid))
        {
            try
            {
                root = await SendEmulatorAsync(
                    HttpMethod.Get, ReadingHost, RankPath, null, extra, did, iid, cancellationToken);
                EmulatorChainUses++;
                Remember(deviceId, installId, did, iid, persist);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                primary = ex;
            }
        }

        if (root is null)
        {
            try
            {
                root = await SendAsync(HttpMethod.Get, RankPath, null, extra, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var detail = primary is null ? "红果榜单失败" : $"红果榜单失败：{primary.Message}";
                throw new HongguoHighException(detail, 0, ex);
            }
        }

        return HongguoHighCalendarMapper.ReadRankPage(root);
    }

    private static KeyValuePair<string, string>[] RankQuery(HongguoRankQuery query, int offset)
    {
        var items = new List<KeyValuePair<string, string>>
        {
            new("cell_id", HongguoRankCatalog.CellId),
            new("tab_type", HongguoRankCatalog.TabType),
            new("client_req_type", "2"),
            new("client_template", "2"),
            new("screen_width_px", "1080"),
            new("selected_items", query.SelectedItems),
            new("sub_selected_items", query.SubSelectedItems),
            new("session_uuid", Guid.NewGuid().ToString()),
        };
        if (offset > 0)
            items.Add(new("offset", offset.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return items.ToArray();
    }

    internal async Task<HongguoHighVideoPlayback> GetVideoPlaybackAsync(
        string videoId,
        string quality,
        CancellationToken cancellationToken,
        string? deviceId = null,
        string? installId = null,
        Action<string, string>? persist = null,
        bool streamLink1 = true,
        bool streamLink2 = true,
        string? plan = null)
    {
        var model = await GetPlaybackModelAsync(
            videoId,
            cancellationToken,
            deviceId,
            installId,
            persist,
            streamLink1,
            streamLink2,
            plan);
        return HongguoGuestPlayback.Pick(model, quality);
    }

    internal async Task<JsonObject> GetPlaybackModelAsync(
        string videoId,
        CancellationToken cancellationToken,
        string? deviceId = null,
        string? installId = null,
        Action<string, string>? persist = null,
        bool streamLink1 = true,
        bool streamLink2 = true,
        string? plan = null)
    {
        if (!HongguoHighCrypto.TryDecodeEpisodeId(videoId, out var seriesId, out _, out var rawVideoId))
            throw new HongguoHighException("剧集标识无效");
        if (!streamLink1 && !streamLink2)
        {
            streamLink1 = true;
            streamLink2 = true;
        }

        var desktop = IsDesktopPlan(plan);
        if (desktop || string.Equals(plan?.Trim(), "1", StringComparison.Ordinal))
        {
            if (!desktop && !HongguoGuestPlayback.IsSavedIdentity(deviceId, installId) &&
                TryReadEmulator(out var emulatorDevice, out var emulatorInstall))
                return await PlayCheckedLinksAsync(rawVideoId, cancellationToken, emulatorDevice, emulatorInstall,
                    persist, streamLink1, streamLink2);
            return await PlayCheckedLinksAsync(rawVideoId, cancellationToken, deviceId, installId, persist, streamLink1, streamLink2);
        }

        if (TryReadEmulator(out var did, out var iid))
        {
            try
            {
                var model = await FetchEmulatorModelAsync(rawVideoId, did, iid, cancellationToken);
                EmulatorChainUses++;
                Remember(deviceId, installId, did, iid, persist);
                return model;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (HongguoGuestPlayback.IsUnsupportedCodec(ex))
            {
                throw;
            }
            catch (Exception ex)
            {
                try
                {
                    return await GetAuditVideoModelAsync(seriesId, rawVideoId, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception auditEx) when (HongguoGuestPlayback.IsUnsupportedCodec(auditEx))
                {
                    throw;
                }
                catch (Exception)
                {
                    throw new HongguoHighException("模拟器链路失败：" + ex.Message, 0, ex);
                }
            }
        }

        try
        {
            return await GetAuditVideoModelAsync(seriesId, rawVideoId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (HongguoGuestPlayback.IsUnsupportedCodec(ex))
        {
            throw;
        }
        catch (Exception) when (streamLink1 || streamLink2)
        {
            // 单集接口失败时再试原来的两条播放链路。
        }

        Exception? first = null;
        if (streamLink1)
        {
            try
            {
                return await _playback.LoadModelAsync(rawVideoId, cancellationToken, deviceId, installId, persist);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (HongguoGuestPlayback.IsUnsupportedCodec(ex) || HongguoGuestPlayback.IsPlaybackRestricted(ex))
            {
                throw;
            }
            catch (Exception ex) when (streamLink2)
            {
                first = ex;
            }
        }

        try
        {
            return await _signed.LoadModelAsync(rawVideoId, cancellationToken, deviceId, installId, persist);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (HongguoGuestPlayback.IsUnsupportedCodec(ex))
        {
            throw;
        }
        catch (Exception ex) when (first is not null)
        {
            throw new HongguoHighException($"链路 1 失败：{first.Message}；链路 2 失败：{ex.Message}", 0, ex);
        }
    }

    internal const string LandpagePath = "/reading/distribution/category/landpage/v1/";
    internal const int NewReleasePageSize = 18;
    private const string LandpageUserAgent =
        "com.phoenix.read/74532 (Linux; U; Android 16; zh_CN; 25053RT47C; Build/BP2A.250605.031.A3)";

    internal async Task<HongguoAppReleasePage> GetNewReleasePageAsync(
        string genre,
        int offset,
        string? sessionId,
        CancellationToken cancellationToken,
        string? deviceId = null,
        string? installId = null)
    {
        var safeOffset = Math.Max(0, offset);
        var body = LandpageBody(genre, safeOffset, sessionId);
        JsonNode root;
        if (TryLandpageIdentity(deviceId, installId, out var device, out var install))
        {
            try
            {
                root = await SendLandpageAsync(body, device, install, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                root = await SendAsync(HttpMethod.Post, LandpagePath, body, null, cancellationToken, attempts: 3);
            }
        }
        else
        {
            root = await SendAsync(HttpMethod.Post, LandpagePath, body, null, cancellationToken, attempts: 3);
        }

        var items = ReadLandpageItems(root);
        var paging = ReadLandpagePaging(root, safeOffset, items.Count);
        return new HongguoAppReleasePage(items, paging.HasMore, paging.NextOffset, paging.SessionId);
    }

    internal static byte[] LandpageBody(string genre, int offset, string? sessionId = null)
    {
        if (genre is not ("comic_series" or "ai_series"))
            throw new ArgumentOutOfRangeException(nameof(genre));
        var safeOffset = Math.Max(0, offset);
        var session = new string((sessionId ?? "").Where(char.IsLetterOrDigit).ToArray());
        var json = "{\"req_scene\":\"" + genre + "\",\"offset\":" + safeOffset
                   + ",\"limit\":18,\"req_type\":\"only_content\",\"need_selector_panel\":false,"
                   + "\"client_req_type\":3,\"session_id\":\"" + session + "\",\"filter_ids\":\"\","
                   + "\"select_items\":{\"genre\":[\"" + genre + "\"],\"online_time\":[\"days_7\"],\"sort\":[\"online_time\"]}}";
        return Encoding.UTF8.GetBytes(json);
    }

    internal static string BuildLandpageUrl(string deviceId, string installId, long rticket, int ts)
    {
        var query = string.Join("&", new[]
        {
            "_rticket=" + rticket,
            "ac=wifi",
            "aid=8662",
            "app_name=novelread",
            "cdid=" + Uri.EscapeDataString(DesktopCdid(deviceId)),
            "channel=update_64",
            "device_brand=Redmi",
            "device_id=" + Uri.EscapeDataString(deviceId),
            "device_platform=android",
            "device_type=25053RT47C",
            "dpi=520",
            "iid=" + Uri.EscapeDataString(installId),
            "language=zh",
            "manifest_version_code=74532",
            "os=android",
            "os_api=36",
            "os_version=16",
            "resolution=" + Uri.EscapeDataString("1280*2772"),
            "ssmix=a",
            "ts=" + ts,
            "update_version_code=74532",
            "version_code=74532",
            "version_name=7.4.5.32",
        });
        return PlaybackHost + LandpagePath + "?" + query;
    }

    private async Task<JsonNode> SendLandpageAsync(
        byte[] body,
        string deviceId,
        string installId,
        CancellationToken cancellationToken)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var rticket = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var khronos = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var url = BuildLandpageUrl(deviceId, installId, rticket, khronos);
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.TryAddWithoutValidation("User-Agent", LandpageUserAgent);
            request.Headers.TryAddWithoutValidation("X-XS-From-Web", "0");
            request.Headers.TryAddWithoutValidation("Sdk-Version", "2");
            request.Headers.TryAddWithoutValidation("Accept", "application/json; charset=utf-8,application/x-protobuf");
            request.Headers.TryAddWithoutValidation("X-SS-Req-Ticket", rticket.ToString());
            request.Headers.TryAddWithoutValidation("X-TT-Request-Tag", "t=0;n=0");
            request.Headers.TryAddWithoutValidation("Passport-Sdk-Version", "50561");
            request.Headers.TryAddWithoutValidation("X-VC-Bdturing-Sdk-Version", "3.7.2.cn");
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            request.Headers.TryAddWithoutValidation("x-ss-stub", Convert.ToHexString(MD5.HashData(body)));
            foreach (var header in HongguoPureSign.Sign(url, body, khronos))
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            try
            {
                using var response = await _httpClient.SendAsync(request, cancellationToken);
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                if (bytes.Length == 0)
                    throw new InvalidOperationException("empty body");
                var node = JsonNode.Parse(bytes) ?? throw new InvalidOperationException("empty body");
                if (node is JsonObject obj && CodeOf(obj) is not (0 or null))
                    throw new InvalidOperationException("rejected");
                return node;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
                await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken);
            }
        }

        throw last ?? new InvalidOperationException("红果漫剧上新失败");
    }

    private static bool TryLandpageIdentity(string? deviceId, string? installId, out string device, out string install)
    {
        device = (deviceId ?? "").Trim();
        install = (installId ?? "").Trim();
        if (HongguoGuestPlayback.IsSavedIdentity(device, install))
            return true;
        device = HongguoPureSign.LoadDeviceId(AuditDevicePathOverride ?? HongguoPureSign.DefaultDevicePath());
        if (long.TryParse(device, out var numeric))
        {
            install = (numeric + 4096).ToString();
            return true;
        }

        device = "";
        install = "";
        return false;
    }

    internal static IReadOnlyList<DramaSearchItem> ReadLandpageItems(JsonNode root)
    {
        var mapped = HongguoHighCalendarMapper.MapPayload(root);
        if (mapped.Count == 0)
        {
            mapped = HongguoHighCalendarMapper.ExtractLandpageItems(root)
                .Select(HongguoHighCalendarMapper.TryMapItem)
                .OfType<DramaSearchItem>()
                .ToArray();
        }

        return mapped.Select(item => item with { BookId = AppBookId(item.BookId) }).ToArray();
    }

    private static string AppBookId(string? bookId)
    {
        var text = (bookId ?? "").Trim();
        var colon = text.IndexOf(':');
        var raw = colon >= 0 ? text[(colon + 1)..] : text;
        return raw.Length == 0 ? "" : "hongguoapp:" + raw;
    }

    internal static bool LandpageHasMore(JsonNode? root, int itemCount) =>
        ReadLandpagePaging(root, 0, itemCount).HasMore;

    internal readonly record struct LandpageCursor(bool HasMore, int NextOffset, string SessionId);

    internal static LandpageCursor ReadLandpagePaging(JsonNode? root, int offset, int itemCount)
    {
        var data = root?["data"] as JsonObject;
        var hasMore = itemCount > 0 && (data is not null && data.ContainsKey("has_more")
            ? ReadBool(data["has_more"])
            : itemCount >= NewReleasePageSize);
        var next = Positive(data, "next_offset");
        if (next <= offset)
            next = offset + Math.Max(itemCount, 0);
        var session = Text(data, "session_id") ?? "";
        return new LandpageCursor(hasMore, next, session);
    }

    private static bool ReadBool(JsonNode? node)
    {
        if (node is not JsonValue value)
            return false;
        return value.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => value.TryGetValue<int>(out var number) && number != 0,
            JsonValueKind.String => bool.TryParse(value.GetValue<string>(), out var flag) && flag
                || string.Equals(value.GetValue<string>(), "1", StringComparison.Ordinal),
            _ => false
        };
    }

    private async Task<JsonObject> GetAuditVideoModelAsync(
        string seriesId,
        string videoId,
        CancellationToken cancellationToken)
    {
        Exception? last = null;
        var empties = 0;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                var root = await SendAsync(
                    HttpMethod.Post,
                    "/novel/player/video_model/v1/",
                    VideoModelBody(seriesId, videoId),
                    null,
                    cancellationToken,
                    attempts: 1);
                var model = HongguoGuestPlayback.ModelOf(root["data"]?["video_model"]);
                if (model is null)
                    throw new HongguoHighException("播放地址为空");
                return model;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
                if (attempt == 7 || !IsTransientPlaybackFailure(ex))
                    break;
                empties++;
                if (empties == 2)
                    HongguoPureSign.ReplaceDeviceId(AuditDevicePathOverride ?? HongguoPureSign.DefaultDevicePath());
                var delay = AuditRetryDelayOverride?.Invoke(attempt) ?? TimeSpan.FromMilliseconds(200);
                await Task.Delay(delay, cancellationToken);
            }
        }

        throw last ?? new HongguoHighException("播放地址为空");
    }

    private static byte[] VideoModelBody(string seriesId, string videoId)
    {
        var body = new JsonObject
        {
            ["biz_param"] = new JsonObject
            {
                ["detail_page_version"] = 0,
                ["device_level"] = 2,
                ["need_all_video_definition"] = true,
                ["need_mp4_align"] = false,
                ["use_os_player"] = false,
                ["video_platform"] = 1024,
                ["video_id"] = videoId,
            },
            ["series_id"] = seriesId,
            ["video_id"] = videoId,
        };
        return Encoding.UTF8.GetBytes(body.ToJsonString(HongguoGuestPlayback.CompactJson));
    }

    internal async Task<HongguoGuestPlayback.TrackProbe> ProbePlaybackAsync(
        string videoId,
        CancellationToken cancellationToken,
        string? deviceId = null,
        string? installId = null,
        Action<string, string>? persist = null)
    {
        if (TryReadEmulator(out var did, out var iid))
        {
            try
            {
                var model = await FetchEmulatorModelAsync(videoId, did, iid, cancellationToken);
                EmulatorChainUses++;
                Remember(deviceId, installId, did, iid, persist);
                return HongguoGuestPlayback.DescribeTracks(model);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new HongguoHighException("模拟器播放探测失败", 0, ex);
            }
        }

        return await _playback.ProbeAsync(videoId, cancellationToken, deviceId, installId, persist);
    }

    private async Task<List<HongguoNewApiService.HongguoEpisodeInfo>> ReadEpisodesAttempts(
        Func<Task<JsonNode>> send,
        string seriesId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                var episodes = ReadEpisodes(await send(), seriesId);
                if (episodes.Count > 0)
                    return episodes;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 空包或签名软失败时换票据再试。
            }

            if (attempt < 7)
            {
                var delay = AuditRetryDelayOverride?.Invoke(attempt) ?? EmulatorPlaybackRetryDelay(attempt);
                await Task.Delay(delay, cancellationToken);
            }
        }

        return [];
    }

    private async Task<JsonObject> FetchEmulatorModelAsync(
        string videoId,
        string deviceId,
        string installId,
        CancellationToken cancellationToken,
        bool desktop = false)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                var root = await SendEmulatorAsync(
                    HttpMethod.Post,
                    desktop ? ReadingHost : PlaybackHost,
                    PlaybackPath,
                    EmulatorPlaybackBody(videoId),
                    null,
                    deviceId,
                    installId,
                    cancellationToken,
                    attempts: 1,
                    desktop: desktop);
                return EmulatorModel(root, videoId) ?? throw new HongguoHighException("播放地址为空");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
                if (attempt == 7 || !IsTransientPlaybackFailure(ex))
                    break;
                await Task.Delay(EmulatorPlaybackRetryDelay(attempt), cancellationToken);
            }
        }

        throw last ?? new HongguoHighException("播放地址为空");
    }

    internal static bool IsTransientPlaybackFailure(Exception exception)
    {
        var message = exception.Message ?? "";
        return message.Contains("empty body", StringComparison.OrdinalIgnoreCase)
               || message.Contains("播放地址为空", StringComparison.Ordinal);
    }

    internal static TimeSpan EmulatorPlaybackRetryDelay(int attempt)
    {
        var shift = Math.Clamp(attempt, 0, 4);
        return TimeSpan.FromMilliseconds(400 * (1 << shift));
    }

    internal static byte[] EmulatorPlaybackBody(string videoId)
    {
        var body = new JsonObject
        {
            ["biz_param"] = new JsonObject
            {
                ["detail_page_version"] = 0,
                ["device_level"] = 2,
                ["disable_video_relate_book"] = false,
                ["need_all_video_definition"] = true,
                ["video_platform"] = 1024,
            },
            ["dr_scene"] = "preload",
            ["mixed_video_id_map"] = new JsonObject
            {
                ["1004"] = new JsonArray(JsonValue.Create(videoId)),
            },
        };
        return Encoding.UTF8.GetBytes(body.ToJsonString(HongguoGuestPlayback.CompactJson));
    }

    internal static string BuildEmulatorUrl(
        string host,
        string path,
        IReadOnlyList<KeyValuePair<string, string>>? extra,
        string deviceId,
        string installId,
        long rticket,
        HongguoAppEmulatorIdentity.DeviceProfile? profile = null)
    {
        var device = profile ?? HongguoAppEmulatorIdentity.DeviceProfile.Installed;
        var parts = new List<string>();
        foreach (var (key, value) in EmulatorQuery)
        {
            var text = key switch
            {
                "device_type" => device.Model,
                "device_brand" => device.Brand,
                "os_api" => device.OsApi,
                "os_version" => device.OsVersion,
                _ => value,
            };
            parts.Add(key + "=" + Uri.EscapeDataString(text));
        }
        if (extra is not null)
        {
            foreach (var pair in extra)
                parts.Add(pair.Key + "=" + Uri.EscapeDataString(pair.Value));
        }

        parts.Add("device_id=" + Uri.EscapeDataString(deviceId));
        parts.Add("iid=" + Uri.EscapeDataString(installId));
        parts.Add("_rticket=" + rticket);
        return host + path + "?" + string.Join("&", parts);
    }

    internal const string DesktopModelPath = "/reading/bookapi/video_tab/multi_video_model/v1/";

    internal static string BuildDesktopModelUrl(string videoId, string deviceId, string installId, long rticket, int ts, string? cdid = null)
    {
        var query = string.Join("&", new[]
        {
            "_rticket=" + rticket,
            "ac=wifi",
            "aid=8662",
            "app_name=novelread",
            "cdid=" + Uri.EscapeDataString(string.IsNullOrWhiteSpace(cdid) ? DesktopCdid(deviceId) : cdid),
            "channel=update_64",
            "compliance_status=0",
            "device_brand=Redmi",
            "device_id=" + Uri.EscapeDataString(deviceId),
            "device_level=1",
            "device_platform=android",
            "device_type=25053RT47C",
            "dpi=520",
            "dragon_device_type=phone",
            "from_video_id=",
            "host_abi=arm64-v8a",
            "iid=" + Uri.EscapeDataString(installId),
            "is_android_pad_screen=0",
            "language=zh",
            "manifest_version_code=74532",
            "need_all_video_definition=1",
            "need_mp4_align=0",
            "need_personal_recommend=1",
            "os=android",
            "os_api=36",
            "os_version=16",
            "player_so_load=1",
            "pv_player=74532",
            "resolution=" + Uri.EscapeDataString("1280*2772"),
            "source=0",
            "ssmix=a",
            "ts=" + ts,
            "update_version_code=74532",
            "use_os_player=0",
            "version_code=74532",
            "version_name=7.4.5.32",
            "video_id=" + Uri.EscapeDataString(videoId),
            "video_id_type=0",
            "video_platform=1024",
        });
        return PlaybackHost + DesktopModelPath + "?" + query;
    }

    private static string DesktopCdid(string deviceId)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes("hg-desktop-cdid:" + deviceId));
        return new Guid(hash).ToString();
    }

    private async Task<JsonObject> PlayCheckedLinksAsync(
        string rawVideoId,
        CancellationToken cancellationToken,
        string? deviceId,
        string? installId,
        Action<string, string>? persist,
        bool streamLink1,
        bool streamLink2)
    {
        if (!HongguoGuestPlayback.IsSavedIdentity(deviceId, installId))
            throw new HongguoHighException("缺少播放设备号和安装号");
        var device = deviceId!.Trim();
        var install = installId!.Trim();
        Exception? first = null;
        if (streamLink1)
        {
            try
            {
                return await _playback.LoadModelAsync(rawVideoId, cancellationToken, device, install,
                    (refreshedDevice, refreshedInstall) =>
                    {
                        device = refreshedDevice;
                        install = refreshedInstall;
                        persist?.Invoke(refreshedDevice, refreshedInstall);
                    });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (HongguoGuestPlayback.IsUnsupportedCodec(ex))
            {
                throw;
            }
            catch (HongguoHighException ex) when (HongguoGuestPlayback.IsPlaybackRestricted(ex))
            {
                throw new HongguoHighException($"链路 1 失败：{ex.Message}", ex.Code, ex);
            }
            catch (Exception ex)
            {
                first = ex;
                if (!streamLink2)
                    throw new HongguoHighException("链路 1 失败：" + ex.Message,
                        ex is HongguoHighException error ? error.Code : 0, ex);
            }
        }

        try
        {
            return await GetDesktopModelAsync(rawVideoId, device, install, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (HongguoGuestPlayback.IsUnsupportedCodec(ex))
        {
            throw;
        }
        catch (Exception ex)
        {
            var code = ex is HongguoHighException playbackError ? playbackError.Code : 0;
            if (first is not null)
                throw new HongguoHighException($"链路 1 失败：{first.Message}；链路 2 失败：{ex.Message}", code, ex);
            throw new HongguoHighException("链路 2 失败：" + ex.Message, code, ex);
        }
    }

    private async Task<JsonObject> GetDesktopModelAsync(
        string videoId,
        string deviceId,
        string installId,
        CancellationToken cancellationToken)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var rticket = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var khronos = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var url = BuildDesktopModelUrl(videoId, deviceId, installId, rticket, khronos);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("user-agent", DesktopModelUserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "application/json; charset=utf-8,application/x-protobuf");
            request.Headers.TryAddWithoutValidation("sdk-version", "2");
            request.Headers.TryAddWithoutValidation("x-xs-from-web", "0");
            request.Headers.TryAddWithoutValidation("passport-sdk-version", "50561");
            request.Headers.TryAddWithoutValidation("x-ss-dp", "8662");
            request.Headers.TryAddWithoutValidation("x-tt-store-region", "cn");
            request.Headers.TryAddWithoutValidation("x-tt-store-region-src", "did");
            request.Headers.TryAddWithoutValidation("x-tt-request-tag", "t=0;n=0");
            request.Headers.TryAddWithoutValidation("x-ss-req-ticket", rticket.ToString());
            foreach (var header in HongguoPureSign.Sign(url, null, khronos, medusaVersion: HongguoPureSign.MedusaVersionV5))
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            try
            {
                using var response = await _httpClient.SendAsync(request, cancellationToken);
                var root = await HongguoGuestPlayback.ReadPlaybackResponseAsync(response, cancellationToken);
                return DesktopModel(root, videoId)
                    ?? throw new HongguoHighException(HongguoGuestPlayback.MissingPlaybackModelMessage);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
                if (attempt == 2 || !IsTransientPlaybackFailure(ex))
                    break;
                await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken);
            }
        }

        throw last ?? new HongguoHighException("播放地址为空");
    }

    internal static JsonObject? DesktopModel(JsonObject root, string videoId)
    {
        if (root["data"] is not JsonObject data)
            return null;
        if (data["video_model_data"] is JsonObject models)
        {
            var model = HongguoGuestPlayback.ModelOf(models[videoId]?["video_model"]);
            if (model is not null)
                return model;
            foreach (var pair in models)
            {
                model = HongguoGuestPlayback.ModelOf(pair.Value?["video_model"]);
                if (model is not null)
                    return model;
            }
        }

        return HongguoGuestPlayback.ModelOf(data["video_model"]);
    }

    internal static string BuildDesktopUrl(
        string host,
        string path,
        IReadOnlyList<KeyValuePair<string, string>>? extra,
        string deviceId,
        string installId,
        long rticket)
    {
        var parts = new List<string>();
        foreach (var (key, value) in DesktopQuery)
            parts.Add(key + "=" + Uri.EscapeDataString(value));
        if (extra is not null)
        {
            foreach (var pair in extra)
                parts.Add(pair.Key + "=" + Uri.EscapeDataString(pair.Value));
        }

        parts.Add("device_id=" + Uri.EscapeDataString(deviceId));
        parts.Add("iid=" + Uri.EscapeDataString(installId));
        parts.Add("_rticket=" + rticket);
        return host + path + "?" + string.Join("&", parts);
    }

    internal static string BuildSdpwhUrl(
        string host,
        string path,
        IReadOnlyList<KeyValuePair<string, string>>? extra,
        string deviceId,
        string installId,
        long rticket)
    {
        var parts = new List<string>();
        foreach (var (key, value) in SdpwhDetailQuery)
            parts.Add(key + "=" + Uri.EscapeDataString(value));
        if (extra is not null)
        {
            foreach (var pair in extra)
                parts.Add(pair.Key + "=" + Uri.EscapeDataString(pair.Value));
        }

        parts.Add("device_id=" + Uri.EscapeDataString(deviceId));
        parts.Add("iid=" + Uri.EscapeDataString(installId));
        parts.Add("_rticket=" + rticket);
        return host + path + "?" + string.Join("&", parts);
    }

    internal static string UserAgent(HongguoAppEmulatorIdentity.DeviceProfile profile) =>
        "com.phoenix.read/74332 (Linux; U; Android " + profile.OsVersion
        + "; zh_CN; " + profile.Model + "; Build/" + EmulatorBuildId + ")";

    private static byte[] SeriesDetailBody(string seriesId)
    {
        var json = "{\"biz_param\":{\"caller_scene\":\"three_col\",\"detail_page_version\":0,"
                   + "\"need_all_video_definition\":false,\"need_mp4_align\":false,"
                   + "\"screen_width_px\":\"1280\",\"source\":7,\"use_os_player\":false},"
                   + "\"series_id\":\"" + seriesId + "\"}";
        return Encoding.UTF8.GetBytes(json);
    }

    private static bool TryReadEmulator(out string deviceId, out string installId)
    {
        EmulatorDeviceReader read = ReadEmulatorDevice ?? HongguoAppEmulatorIdentity.TryRead;
        return read(out deviceId, out installId) && HongguoGuestPlayback.IsSavedIdentity(deviceId, installId);
    }

    private static void Remember(
        string? givenDevice,
        string? givenInstall,
        string deviceId,
        string installId,
        Action<string, string>? persist)
    {
        if (persist is null)
            return;
        if (string.Equals(givenDevice?.Trim(), deviceId, StringComparison.Ordinal) &&
            string.Equals(givenInstall?.Trim(), installId, StringComparison.Ordinal))
            return;
        persist(deviceId, installId);
    }

    private static JsonObject? EmulatorModel(JsonNode root, string videoId)
    {
        if (root["data"] is not JsonObject data)
            return null;
        if (data[videoId] is JsonObject entry)
        {
            var direct = HongguoGuestPlayback.ModelOf(entry["video_model"]);
            if (direct is not null)
                return direct;
        }

        foreach (var pair in data)
        {
            if (pair.Value is not JsonObject any)
                continue;
            var model = HongguoGuestPlayback.ModelOf(any["video_model"]);
            if (model is not null)
                return model;
        }

        return HongguoGuestPlayback.ModelOf(data["video_model"]);
    }

    private async Task<JsonNode> SendEmulatorAsync(
        HttpMethod method,
        string host,
        string path,
        byte[]? body,
        IReadOnlyList<KeyValuePair<string, string>>? extra,
        string deviceId,
        string installId,
        CancellationToken cancellationToken,
        int attempts = 3,
        bool desktop = false,
        bool sdpwh = false)
    {
        Exception? last = null;
        var rticket = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var maxAttempts = Math.Clamp(attempts, 1, 8);
        var profile = desktop || sdpwh ? default : HongguoAppEmulatorIdentity.CurrentProfile();
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var khronos = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var url = RequestUrl(sdpwh, desktop, host, path, extra, deviceId, installId, rticket, profile);
            for (var guard = 0; HongguoPureSign.BranchOf(url, body, khronos) == 1 && guard < 32; guard++)
            {
                rticket++;
                url = RequestUrl(sdpwh, desktop, host, path, extra, deviceId, installId, rticket, profile);
            }

            using var request = new HttpRequestMessage(method, url);
            request.Headers.TryAddWithoutValidation("user-agent", sdpwh ? SdpwhUserAgent : desktop ? DesktopUserAgent : UserAgent(profile));
            request.Headers.TryAddWithoutValidation("passport-sdk-version", desktop || sdpwh ? "50561" : "5051452");
            request.Headers.TryAddWithoutValidation("sdk-version", "2");
            if (body is { Length: > 0 })
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                request.Headers.TryAddWithoutValidation("x-ss-stub", Convert.ToHexString(MD5.HashData(body)));
            }

            foreach (var header in HongguoPureSign.Sign(url, body, khronos))
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);

            try
            {
                using var response = await _httpClient.SendAsync(request, cancellationToken);
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                if (bytes.Length == 0 || bytes.All(b => b is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t'))
                    throw new InvalidOperationException("empty body");
                var node = JsonNode.Parse(bytes) ?? throw new InvalidOperationException("empty body");
                if (node is JsonObject obj && CodeOf(obj) is not (0 or null))
                    throw new InvalidOperationException("rejected");
                return node;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
                rticket++;
                if (attempt < maxAttempts - 1)
                    await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken);
            }
        }

        throw last ?? new InvalidOperationException("红果请求失败");
    }

    private async Task<JsonNode> SendAsync(
        HttpMethod method,
        string path,
        byte[]? body,
        IReadOnlyList<KeyValuePair<string, string>>? extra,
        CancellationToken cancellationToken,
        int attempts = 3)
    {
        var deviceId = HongguoPureSign.LoadDeviceId(AuditDevicePathOverride ?? HongguoPureSign.DefaultDevicePath());
        Exception? last = null;
        var rticket = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var maxAttempts = Math.Clamp(attempts, 1, 8);
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var khronos = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var built = HongguoPureSign.BuildUrl(path, extra, deviceId, rticket);
            var url = built.Url;
            rticket = built.Rticket;
            for (var guard = 0; HongguoPureSign.BranchOf(url, body, khronos) == 1 && guard < 32; guard++)
            {
                rticket++;
                built = HongguoPureSign.BuildUrl(path, extra, deviceId, rticket);
                url = built.Url;
                rticket = built.Rticket;
            }

            using var request = new HttpRequestMessage(method, url);
            foreach (var header in HongguoPureSign.SessionHeaders())
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            if (body is { Length: > 0 })
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                request.Headers.TryAddWithoutValidation("x-ss-stub", Convert.ToHexString(MD5.HashData(body)));
            }
            else
            {
                request.Headers.TryAddWithoutValidation("content-type", "application/json; charset=utf-8");
            }

            foreach (var header in HongguoPureSign.Sign(url, body, khronos))
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);

            try
            {
                using var response = await _httpClient.SendAsync(request, cancellationToken);
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                if (bytes.Length == 0 || bytes.All(b => b is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t'))
                    throw new InvalidOperationException("empty body");
                var node = JsonNode.Parse(bytes) ?? throw new InvalidOperationException("empty body");
                if (node is JsonObject obj && CodeOf(obj) is not (0 or null))
                    throw new InvalidOperationException("rejected");
                return node;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
                rticket++;
                if (attempt < maxAttempts - 1)
                    await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken);
            }
        }

        throw last ?? new InvalidOperationException("红果请求失败");
    }

    private static IEnumerable<DramaSearchItem> MapCell(JsonObject cell)
    {
        var mapped = HongguoHighCalendarMapper.ExtractSearchTabItems(cell)
            .Select(HongguoHighCalendarMapper.TryMapItem)
            .OfType<DramaSearchItem>()
            .ToArray();
        if (mapped.Length > 0)
        {
            foreach (var item in mapped)
                yield return item with { BookId = AppBookId(item.BookId) };
            yield break;
        }

        var bookId = Text(cell, "book_id") ?? Text(cell, "search_result_id");
        if (string.IsNullOrWhiteSpace(bookId))
            yield break;
        var video = FirstVideo(cell);
        var detail = cell["video_detail"] as JsonObject ?? video?["video_detail"] as JsonObject;
        var title = Text(cell["search_high_light"]?["title"] as JsonObject, "text")
                    ?? Text(detail, "series_title")
                    ?? Text(video, "title")
                    ?? bookId;
        title = StripTags(title);
        yield return new DramaSearchItem(
            AppBookId(bookId),
            title.Length == 0 ? bookId : title,
            "",
            Positive(detail, "episode_cnt") is var fromDetail and > 0
                ? fromDetail
                : Positive(video, "episode_cnt"),
            Text(detail, "series_intro") ?? "",
            Text(video, "cover") ?? Text(detail, "series_cover") ?? "");
    }

    private static IEnumerable<JsonObject> SearchCells(JsonNode root)
    {
        // An invalid response must not be classified as a missing dispatch title.
        if (root["search_tabs"] is not JsonArray tabs || tabs.FirstOrDefault() is not JsonObject tab ||
            tab["data"] is not JsonArray data)
            throw new HongguoHighException("红果综合搜索未返回有效的结果列表");
        foreach (var cell in data.OfType<JsonObject>())
            yield return cell;
    }

    private static string RequestUrl(
        bool sdpwh,
        bool desktop,
        string host,
        string path,
        IReadOnlyList<KeyValuePair<string, string>>? extra,
        string deviceId,
        string installId,
        long rticket,
        HongguoAppEmulatorIdentity.DeviceProfile profile) =>
        sdpwh
            ? BuildSdpwhUrl(host, path, extra, deviceId, installId, rticket)
            : desktop
                ? BuildDesktopUrl(host, path, extra, deviceId, installId, rticket)
                : BuildEmulatorUrl(host, path, extra, deviceId, installId, rticket, profile);

    private static List<HongguoNewApiService.HongguoEpisodeInfo> ReadEpisodes(JsonNode root, string seriesId)
    {
        var rows = EpisodeRows(root, seriesId);
        if (rows.Count == 0)
            return [];

        var episodes = new List<HongguoNewApiService.HongguoEpisodeInfo>();
        var fallback = 0;
        foreach (var row in rows.OrderBy(IndexOf))
        {
            var videoId = EpisodeVideoId(row);
            if (string.IsNullOrWhiteSpace(videoId))
                continue;
            fallback++;
            var number = IndexOf(row);
            if (number <= 0)
                number = fallback;
            var title = Text(row, "title");
            if (string.IsNullOrWhiteSpace(title))
                title = $"第{number}集";
            episodes.Add(new HongguoNewApiService.HongguoEpisodeInfo(
                number,
                title,
                HongguoHighCrypto.EncodeEpisodeId(seriesId, number, videoId),
                Text(row, "episode_cover") ?? Text(row, "cover") ?? ""));
        }
        return episodes;
    }

    private static List<JsonObject> EpisodeRows(JsonNode root, string seriesId)
    {
        var rows = new List<JsonObject>();
        if (root is not JsonObject response || response["data"] is not JsonObject data)
            return rows;
        var seriesVideoData = (data[seriesId] as JsonObject)?["video_data"];
        var directVideoData = data["video_data"];
        AddCandidates(seriesVideoData);
        if (rows.Count == 0)
            AddCandidates(directVideoData);
        return rows;

        void AddCandidates(JsonNode? videoData)
        {
            if (videoData is JsonObject wrapper)
                AddEpisodeRows(rows, wrapper["video_list"]);
            if (rows.Count == 0)
                AddEpisodeRows(rows, videoData);
        }
    }

    private static void AddEpisodeRows(List<JsonObject> rows, JsonNode? list)
    {
        if (list is JsonArray array)
        {
            rows.AddRange(array.OfType<JsonObject>().Where(row => EpisodeVideoId(row) is not null));
            return;
        }

        if (list is not JsonObject obj)
            return;
        if (EpisodeVideoId(obj) is not null)
        {
            rows.Add(obj);
            return;
        }

        rows.AddRange(obj.Select(pair => pair.Value).OfType<JsonObject>().Where(row => EpisodeVideoId(row) is not null));
    }

    private static string? EpisodeVideoId(JsonObject row) => Text(row, "vid") ?? Text(row, "video_id") ?? Text(row, "id");

    private static int IndexOf(JsonObject row)
    {
        foreach (var key in new[] { "vid_index", "number", "index" })
        {
            if (row[key] is not JsonValue value)
                continue;
            if (value.TryGetValue<int>(out var number))
                return number;
            if (int.TryParse(value.ToString(), out var parsed))
                return parsed;
        }

        return 0;
    }

    private static JsonObject? FirstVideo(JsonObject cell)
    {
        var video = cell["video_data"];
        if (video is JsonArray array)
            return array.OfType<JsonObject>().FirstOrDefault();
        return video as JsonObject;
    }

    private static bool IsBookIdQuery(string keyword, string? searchCategory)
    {
        var digits = keyword.All(char.IsDigit);
        if (string.Equals(searchCategory?.Trim(), DramaSearchCategory.BookId, StringComparison.Ordinal))
            return digits && keyword.Length > 0;
        return digits && keyword.Length is >= 10 and <= 20;
    }

    private static string RawSeriesId(string bookId)
    {
        var text = (bookId ?? "").Trim();
        var colon = text.IndexOf(':');
        if (colon >= 0)
            text = text[(colon + 1)..];
        return HongguoHighCrypto.StripBookPrefix(text);
    }

    private static int? CodeOf(JsonObject obj)
    {
        var node = obj["code"] ?? obj["Code"];
        if (node is null)
            return null;
        if (node is JsonValue value && value.TryGetValue<int>(out var number))
            return number;
        return int.TryParse(node.ToString(), out var parsed) ? parsed : -1;
    }

    private static int Positive(JsonObject? obj, string name)
    {
        if (obj?[name] is not JsonValue value)
            return 0;
        if (value.TryGetValue<int>(out var number))
            return Math.Max(0, number);
        return int.TryParse(value.ToString(), out var parsed) ? Math.Max(0, parsed) : 0;
    }

    private static string? Text(JsonObject? obj, string name)
    {
        if (obj is null || obj[name] is not JsonValue value)
            return null;
        if (value.TryGetValue<string>(out var text))
            return string.IsNullOrWhiteSpace(text) ? null : text;
        var raw = value.ToString();
        return string.IsNullOrWhiteSpace(raw) ? null : raw;
    }

    private static string StripTags(string value) =>
        System.Text.RegularExpressions.Regex.Replace(value, "<[^>]+>", "");
}
