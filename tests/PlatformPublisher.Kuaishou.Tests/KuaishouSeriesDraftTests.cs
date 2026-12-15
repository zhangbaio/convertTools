using System.Text.Json;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouSeriesDraftTests
{
    [Fact]
    public void ProductionYearFollowsThePublishDateAcrossYearsForAnExistingAccount()
    {
        var config = JsonSerializer.Deserialize<KuaishouPersonalConfig>(
            """{"ProductionYear":"2020","BroadcastTimeMode":"2022-05-06"}""")!;
        var december = KuaishouPersonalFormResolver.Resolve(config, today: new DateTime(2026, 12, 31));
        var january = KuaishouPersonalFormResolver.Resolve(config, today: new DateTime(2027, 1, 1));

        Assert.Equal(2026, december.ProductionYear);
        Assert.Equal(2027, january.ProductionYear);
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds(),
            january.ProductionDate);
        Assert.Equal("2022-05-06", january.BroadcastDate);
        Assert.DoesNotContain("ProductionYear", JsonSerializer.Serialize(config));
    }

    [Fact]
    public void ProductionYearChangesAtBeijingMidnight()
    {
        var midnight = new DateTimeOffset(2026, 12, 31, 16, 0, 0, TimeSpan.Zero);
        Assert.Equal(2026, KuaishouPersonalFormResolver.ProductionYearAt(midnight.AddTicks(-1)));
        Assert.Equal(2027, KuaishouPersonalFormResolver.ProductionYearAt(midnight));
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"RevenueShareFullSceneDisplay\":false}", false)]
    [InlineData("{\"RevenueShareFullSceneDisplay\":true}", true)]
    public void Scene_display_defaults_to_no_and_honors_saved_settings(string json, bool expected)
    {
        var config = JsonSerializer.Deserialize<KuaishouPersonalConfig>(json)!;
        var form = KuaishouPersonalFormResolver.Resolve(config);
        Assert.Equal(expected, form.FullSceneDisplay);

        using var payload = JsonDocument.Parse(KuaishouSeriesDraft.Build(
            Sample(creating: true) with { SyncProfile = form.FullSceneDisplay }));
        Assert.Equal(expected, payload.RootElement.GetProperty("syncProfile").GetBoolean());
    }

    [Theory]
    [InlineData("{}", "10")]
    [InlineData("{\"ProductionCost\":\" \"}", "10")]
    [InlineData("{\"ProductionCost\":\"5\"}", "5")]
    public void Production_cost_uses_system_default_and_honors_saved_settings(string json, string expected)
    {
        var config = JsonSerializer.Deserialize<KuaishouPersonalConfig>(json)!;
        Assert.Equal(expected, KuaishouPersonalFormResolver.Resolve(config).ProductionCost);
    }

    [Fact]
    public void Broadcast_date_uses_china_midnight()
    {
        var timestamp = KuaishouSeriesDraft.ChinaMidnightUnixMilliseconds(new DateTime(2026, 1, 1));
        Assert.Equal(1767196800000, timestamp);
    }

    [Fact]
    public void Catalog_maps_tags_and_plots_from_the_operator_payload()
    {
        var catalog = KuaishouSeriesCatalog.Parse("""
            {"result":1,"data":{"miniSeriesTagIdList":[{"tagId":6,"tagName":"家庭"}],"plotList":[{"plotId":1,"plotDesc":"豪门赘婿"}]}}
            """);
        Assert.Equal(6, catalog.RequireTag("家庭"));
        Assert.Equal(1, catalog.RequirePlot("豪门赘婿"));
        Assert.Equal(2, KuaishouSeriesDraft.AudienceGenderCode("女"));
        Assert.Equal(1, KuaishouSeriesDraft.AudienceGenderCode("男频"));
    }

    [Fact]
    public void Create_payload_writes_actors_date_and_shared_episode_covers_without_ids()
    {
        using var document = JsonDocument.Parse(KuaishouSeriesDraft.Build(Sample(creating: true)));
        var root = document.RootElement;
        Assert.False(root.TryGetProperty("miniSeriesId", out _));
        Assert.Equal("女", root.GetProperty("mainActorList")[1].GetProperty("gender").GetString());
        Assert.Equal("沈清禾", root.GetProperty("mainActorList")[1].GetProperty("actorName").GetString());
        Assert.Equal(1767196800000, root.GetProperty("productionDate").GetInt64());
        Assert.Equal("快手", root.GetProperty("displayInfoList")[0].GetProperty("displayPlatform").GetString());
        Assert.Equal(2, root.GetProperty("seriesContentType").GetInt32());
        Assert.Equal(3, root.GetProperty("productMethod").GetInt32());
        Assert.Equal(4, root.GetProperty("copyrightProofMaterialInfoList")[0].GetProperty("materialType").GetInt32());
        Assert.Equal(4, root.GetProperty("copyrightProofMaterialInfoList")[0].GetProperty("fileKeyList").GetArrayLength());
        Assert.Equal("pdf", root.GetProperty("copyrightProofMaterialInfoList")[0].GetProperty("commitmentLetterKeyList")[0].GetString());
        var episode = root.GetProperty("episodes")[0];
        Assert.False(episode.TryGetProperty("episodeId", out _));
        Assert.Equal("episode-cover", episode.GetProperty("coverImgKey").GetString());
        Assert.True(episode.GetProperty("free").GetBoolean());
        Assert.False(root.GetProperty("episodes")[1].GetProperty("free").GetBoolean());
        Assert.Equal(2, root.GetProperty("audienceGender").GetInt32());
    }

    [Fact]
    public void Field_lines_print_each_submitted_form_value()
    {
        var lines = KuaishouSeriesDraft.FieldLines(Sample(creating: true), new KuaishouSeriesFieldLog(
            "漫剧",
            "AIGC剧",
            "含AI生成内容",
            "自有版权",
            "观看广告解锁",
            "1",
            "0.11",
            "2026-11-14",
            2026,
            ["年代", "都市"],
            ["豪门赘婿"],
            @"E:\covers\横屏封面.jpg",
            @"E:\covers\竖屏海报.jpg",
            [@"E:\img\工程图_1.png", @"E:\img\工程图_2.png", @"E:\img\工程图_3.png", @"E:\img\工程图_4.png"],
            @"E:\pdf\承诺函.pdf",
            2));

        Assert.Contains("短剧名称：双生江湖行", lines);
        Assert.Contains("内容类型：漫剧", lines);
        Assert.Contains("漫剧制作方式：AIGC剧", lines);
        Assert.Contains("短剧分类：年代、都市", lines);
        Assert.Contains("情节：豪门赘婿", lines);
        Assert.Contains("男女频道：女频", lines);
        Assert.Contains("制作形式：横屏", lines);
        Assert.Contains("播出时间：2026-11-14", lines);
        Assert.Contains("售卖类型：观看广告解锁", lines);
        Assert.Contains("广告解锁集数：1", lines);
        Assert.Contains("单集价格：0.11 元", lines);
        Assert.Contains("整剧价格：1 元", lines);
        Assert.Contains("演员2：沈清禾 / 女 / 女主", lines);
        Assert.Contains("短剧封面：横屏封面.jpg", lines);
        Assert.Contains("承诺函：承诺函.pdf", lines);

        var personal = KuaishouSeriesDraft.FieldLines(Sample(creating: true) with
        {
            Enterprise = false,
            CreditName = "星燃",
            CreditGender = "男",
            DirectorName = "",
            ScreenwriterName = "",
            AudienceGender = null,
            PlotIds = [],
        }, new KuaishouSeriesFieldLog(
            "漫剧", "AIGC剧", "含AI生成内容", "自有版权", "观看广告解锁",
            "1", "0.11", "2026-11-14", 2026, ["都市"], [],
            "cover.jpg", "episode.jpg", ["1.png", "2.png", "3.png", "4.png"], "承诺函.pdf", 2));
        Assert.Contains("导演：星燃 / 男", personal);
        Assert.Contains("男女频道：未选择", personal);
        Assert.Contains("情节：未选择", personal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Personal_crew_uses_each_configured_credit_and_falls_back_to_producer(bool hasDirector, bool hasScreenwriter)
    {
        var config = new KuaishouPersonalConfig
        {
            Username = "个人制片人",
            Gender = "女",
            DirectorInfoJson = hasDirector ? """[{"name":"个人导演","gender":"男"}]""" : "[]",
            ScreenwriterInfoJson = hasScreenwriter ? """[{"name":"个人编剧","gender":"女"}]""" : "[]",
        };
        var form = KuaishouPersonalFormResolver.Resolve(config);
        var (director, screenwriter) = KuaishouPersonalFormResolver.ResolveCrew(config, form, enterprise: false);
        Assert.Equal(hasDirector ? ("个人导演", "男") : ("个人制片人", "女"), director);
        Assert.Equal(hasScreenwriter ? ("个人编剧", "女") : ("个人制片人", "女"), screenwriter);

        using var payload = JsonDocument.Parse(KuaishouSeriesDraft.Build(Sample(creating: true) with
        {
            Enterprise = false,
            CreditName = form.CreditName,
            CreditGender = form.Gender,
            DirectorName = hasDirector ? director.Name : "",
            DirectorGender = director.Gender,
            ScreenwriterName = hasScreenwriter ? screenwriter.Name : "",
            ScreenwriterGender = screenwriter.Gender,
        }));
        var root = payload.RootElement;
        var submittedDirector = root.GetProperty("directorInfoList")[0];
        var submittedScreenwriter = root.GetProperty("screenwriterInfoList")[0];
        var submittedProducer = root.GetProperty("producerInfo");
        Assert.Equal(director.Name, submittedDirector.GetProperty("name").GetString());
        Assert.Equal(director.Gender, submittedDirector.GetProperty("gender").GetString());
        Assert.Equal(screenwriter.Name, submittedScreenwriter.GetProperty("name").GetString());
        Assert.Equal(screenwriter.Gender, submittedScreenwriter.GetProperty("gender").GetString());
        Assert.Equal("个人制片人", submittedProducer.GetProperty("name").GetString());
        Assert.Equal("女", submittedProducer.GetProperty("gender").GetString());
    }

    [Theory]
    [InlineData(false, false, "导演姓名、编剧姓名")]
    [InlineData(false, true, "导演姓名")]
    [InlineData(true, false, "编剧姓名")]
    [InlineData(true, true, "")]
    public void Enterprise_crew_requires_each_role_in_account_configuration(
        bool hasDirector, bool hasScreenwriter, string missing)
    {
        var config = new KuaishouPersonalConfig
        {
            DirectorInfoJson = hasDirector ? """[{"name":""},{"姓名":"独立导演","性别":"female"}]""" : "[]",
            ScreenwriterInfoJson = hasScreenwriter ? """[{"name":"顾承宇"}]""" : "坏格式",
        };
        var form = KuaishouPersonalFormResolver.Resolve(config);
        if (missing.Length > 0)
        {
            var error = Assert.Throws<InvalidOperationException>(
                () => KuaishouPersonalFormResolver.ResolveCrew(config, form, enterprise: true));
            Assert.Contains(missing, error.Message);
            return;
        }

        var crew = KuaishouPersonalFormResolver.ResolveCrew(config, form, enterprise: true);
        Assert.Equal(("独立导演", "女"), crew.Director);
        Assert.Equal(("顾承宇", "女"), crew.Screenwriter);
    }

    [Fact]
    public void Enterprise_crew_uses_current_config_over_an_old_projects_cached_role_names()
    {
        var directory = Directory.CreateTempSubdirectory("kuaishou-crew-");
        try
        {
            File.WriteAllText(Path.Combine(directory.FullName, "kuaishou-enterprise-auto-fill.json"), """
                {"director_info_list":[{"name":"旧制片人","gender":"男"}],
                 "screenwriter_info_list":[{"name":"旧制片人","gender":"男"}],
                 "producer_info":{"name":"项目制片人","gender":"female"}}
                """);
            var config = new KuaishouPersonalConfig
            {
                NativeProducerName = "账号制片人",
                NativeProducerGender = "男",
                DirectorInfoJson = """[{"name":"当前导演","gender":"女"}]""",
                ScreenwriterInfoJson = """[{"name":"当前编剧","gender":"男"}]""",
            };
            var form = KuaishouPersonalFormResolver.Resolve(config);
            var producer = KuaishouPersonalFormResolver.ResolveEnterpriseProducer(directory.FullName, config);
            var (director, screenwriter) = KuaishouPersonalFormResolver.ResolveCrew(config, form, enterprise: true);
            Assert.Equal(("账号制片人", "男"), producer);
            Assert.Equal(("当前导演", "女"), director);
            Assert.Equal(("当前编剧", "男"), screenwriter);

            config.DirectorInfoJson = """[{"name":"新导演","gender":"男"}]""";
            Assert.Equal(("新导演", "男"),
                KuaishouPersonalFormResolver.ResolveCrew(config, form, enterprise: true).Director);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Personal_plot_list_includes_the_saved_audience_channel()
    {
        using var document = JsonDocument.Parse(KuaishouSeriesDraft.Build(Sample(creating: true) with
        {
            Enterprise = false,
            PlotIds = [8, 22, 28],
            AudienceGender = 1,
        }));
        Assert.Equal(1, document.RootElement.GetProperty("audienceGender").GetInt32());

        var missing = Sample(creating: true) with { Enterprise = false, PlotIds = [8], AudienceGender = null };
        var error = Assert.Throws<InvalidOperationException>(() => KuaishouSeriesDraft.Build(missing));
        Assert.Contains("剧集受众", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Update_payload_keeps_the_existing_episode_ids()
    {
        using var document = JsonDocument.Parse(KuaishouSeriesDraft.Build(Sample(creating: false)));
        var episode = document.RootElement.GetProperty("episodes")[1];
        Assert.Equal(55987933, document.RootElement.GetProperty("miniSeriesId").GetInt64());
        Assert.Equal(102, episode.GetProperty("episodeId").GetInt64());
    }

    [Fact]
    public void Existing_series_is_matched_by_exact_title_and_episode_order()
    {
        using var listed = JsonDocument.Parse("""
            {"result":1,"data":{"data":[{"courseName":"别的剧","miniSeriesId":1,"auditStatus":1},{"courseName":"双生江湖行","miniSeriesId":55987933,"auditStatus":1}]}}
            """);
        var matches = KuaishouSeriesDraft.ReadMatchingSeries(listed.RootElement, "双生江湖行");
        Assert.Equal("55987933", Assert.Single(matches).Id);
        Assert.Equal(1, matches[0].AuditStatus);

        using var detail = JsonDocument.Parse("""
            {"result":1,"data":{"episodeList":[{"orderNo":1,"episodeId":102},{"orderNo":0,"episodeId":101}]}}
            """);
        Assert.Equal(["101", "102"], KuaishouSeriesDraft.ReadEpisodeIds(detail.RootElement));
    }

    [Fact]
    public void Daily_cap_and_short_intro_stop_before_another_create()
    {
        using var denied = JsonDocument.Parse("""{"result":0,"error_msg":"您今日的短剧上传已达上限"}""");
        Assert.Throws<KuaishouDailyUploadLimitException>(() => KuaishouSeriesDraft.EnsureSuccess(denied.RootElement));

        var input = Sample(creating: true);
        input = input with { Description = "太短" };
        var error = Assert.Throws<InvalidOperationException>(() => KuaishouSeriesDraft.Build(input));
        Assert.Contains("100", error.Message, StringComparison.Ordinal);

        input = Sample(creating: true);
        input = input with { Actors = [new("顾承宇", "男", "陆沉"), new("沈清禾", "", "女主")] };
        error = Assert.Throws<InvalidOperationException>(() => KuaishouSeriesDraft.Build(input));
        Assert.Contains("第 2 位演员", error.Message, StringComparison.Ordinal);
    }

    private static KuaishouSeriesDraftInput Sample(bool creating) => new()
    {
        Title = "双生江湖行",
        Description = new string('剧', 120),
        Enterprise = true,
        Creating = creating,
        MiniSeriesId = creating ? "" : "55987933",
        SeriesContentType = 2,
        ProductMethod = 3,
        AuthorDeclaration = 1,
        CopyrightProofType = 1,
        SaleType = 3,
        PriceCents = 11,
        EpisodePriceCents = 100,
        UpdateEnd = true,
        SmallAmountUnlock = false,
        UnlockCount = 1,
        FreeEpisodeCount = 1,
        TagIds = [11, 12],
        PlotIds = [1],
        AudienceGender = 2,
        CoverImgKey = "cover",
        EpisodeCoverImgKey = "episode-cover",
        EpisodeTitles = ["双生江湖行", "双生江湖行"],
        EpisodeIds = creating ? [] : ["101", "102"],
        ProductionForm = "横屏",
        ProductionCost = 5,
        EpisodeAvgTime = 1,
        ProductionDate = KuaishouSeriesDraft.ChinaMidnightUnixMilliseconds(new DateTime(2026, 1, 1)),
        DisplayDate = KuaishouSeriesDraft.ChinaMidnightUnixMilliseconds(new DateTime(2026, 11, 14)),
        BroadcastPlatform = "快手",
        BroadcastChannel = "小屏APP",
        ProductionOrg = "武汉映正科技有限公司",
        CreditName = "张彪",
        CreditGender = "男",
        DirectorName = "张彪",
        DirectorGender = "男",
        ScreenwriterName = "张彪",
        ScreenwriterGender = "男",
        ProducerName = "张彪",
        ProducerGender = "男",
        Actors = [new("顾承宇", "男", "陆沉"), new("沈清禾", "女", "女主")],
        ProjectImageKeys = ["a", "b", "c", "d"],
        CommitmentKey = "pdf",
    };
}
