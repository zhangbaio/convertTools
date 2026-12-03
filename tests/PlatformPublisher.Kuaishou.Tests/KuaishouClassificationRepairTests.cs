using System.Text.Json;
using System.Text.Json.Nodes;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouClassificationRepairTests
{
    private static readonly KuaishouSeriesCatalog Catalog = KuaishouSeriesCatalog.Parse("""
        {"data":{"miniSeriesTagIdList":[{"tagId":15,"tagName":"都市"},{"tagId":9,"tagName":"年代"},
        {"tagId":7,"tagName":"乡村"},{"tagId":6,"tagName":"家庭"}],
        "plotList":[{"plotId":37,"plotDesc":"穿越"},{"plotId":31,"plotDesc":"浪漫爱情"}]}}
        """);

    [Theory]
    [InlineData("都市", "甜宠", "浪漫爱情", 15, 31)]
    [InlineData("年代", "穿越", "穿越", 9, 37)]
    public async Task Retry_repairs_only_the_invalid_category_and_persists_live_ids(
        string retained, string invalid, string plot, int retainedId, int plotId)
    {
        var root = Directory.CreateTempSubdirectory("kuaishou-classification-");
        try
        {
            var path = Path.Combine(root.FullName, "kuaishou-enterprise-auto-fill.json");
            await File.WriteAllTextAsync(path, $$"""
                {"tag_label_list":["{{retained}}","{{invalid}}","乡村"],"tag_list":[99,2,7],
                "plot_label_list":["{{plot}}"],"plot_list":[{{plotId}}],
                "description":"保留简介","cover":"保留海报"}
                """);
            using var response = JsonDocument.Parse("""{"categories":["家庭"]}""");
            var result = await KuaishouClassificationRepair.ResolveAsync(path, "测试标题", "保留简介", Catalog, (prompt, _) =>
            {
                Assert.False(prompt.ContainsKey("plots"));
                var field = Assert.IsType<JsonObject>(prompt["categories"]);
                Assert.Equal(1, field["count"]!.GetValue<int>());
                Assert.DoesNotContain(invalid, field["options"]!.ToJsonString());
                Assert.DoesNotContain(retained, field["options"]!.ToJsonString());
                return Task.FromResult(response.RootElement);
            }, null, CancellationToken.None);

            Assert.Equal(new[] { retainedId, 6, 7 }, result.Tags);
            Assert.Equal(new[] { plotId }, result.Plots);
            var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            Assert.Equal("保留简介", saved["description"]!.GetValue<string>());
            Assert.Equal("保留海报", saved["cover"]!.GetValue<string>());
            var retry = await KuaishouClassificationRepair.ResolveAsync(path, "", "", Catalog, null, null, CancellationToken.None);
            Assert.Equal(result.Tags, retry.Tags);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Invalid_replacement_does_not_overwrite_draft_and_reports_live_choices()
    {
        var root = Directory.CreateTempSubdirectory("kuaishou-invalid-classification-");
        try
        {
            var path = Path.Combine(root.FullName, "kuaishou-auto-fill.json");
            const string original = """{"tag_label_list":["甜宠"],"description":"保留简介"}""";
            await File.WriteAllTextAsync(path, original);
            using var response = JsonDocument.Parse("""{"categories":["甜宠"]}""");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => KuaishouClassificationRepair.ResolveAsync(
                path, "", "", Catalog, (_, _) => Task.FromResult(response.RootElement), null, CancellationToken.None));
            Assert.Contains("甜宠", error.Message);
            Assert.Contains("家庭", error.Message);
            Assert.Equal(original, await File.ReadAllTextAsync(path));
        }
        finally { root.Delete(recursive: true); }
    }
}
