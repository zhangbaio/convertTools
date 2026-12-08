using System.Buffers.Binary;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Metadata;
using SixLabors.ImageSharp.PixelFormats;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Tests;

[Collection(TikTokAccountInventorySyncCoordinatorTestCollection.Name)]
public sealed class DelistedProofExportTests
{
    [Fact]
    public async Task Delisted_catalog_reads_all_pages_and_keeps_full_titles_and_long_ids()
    {
        var requested = new List<int>();
        var catalog = await TikTokSeriesCatalogSyncService.ListDelistedAsync((page, _) =>
        {
            requested.Add(page);
            return Task.FromResult(page == 1
                ? """
                    {"code":0,"data":{"list":[
                      {"info":{"contractId":7668564750984533088,"title":"同名剧：完整名"},"presentationStatus":{"status":12}},
                      {"info":{"contractId":"deleted"},"presentationStatus":{"status":11}}
                    ],"total":4,"pageIndex":1,"hasMore":true}}
                    """
                : """
                    {"code":0,"data":{"list":[
                      {"info":{"contractId":"another","title":"同名剧：完整名"},"presentationStatus":{"status":"21"}},
                      {"info":{"contractId":"published"},"presentationStatus":{"status":72}}
                    ],"total":4,"pageIndex":2,"hasMore":false}}
                    """);
        }, CancellationToken.None);

        Assert.Equal(new[] { 1, 2 }, requested);
        Assert.Equal(
            new[] { new TikTokDelistedSeries("7668564750984533088", "同名剧：完整名"), new("another", "同名剧：完整名") },
            catalog);
    }

    [Fact]
    public async Task Delisted_catalog_never_returns_a_partial_list_on_pagination_failure()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => TikTokSeriesCatalogSyncService.ListDelistedAsync((page, _) =>
            page == 1
                ? Task.FromResult("""
                    {"code":0,"data":{"list":[{"info":{"contractId":"one","title":"First"},"presentationStatus":{"status":12}}],
                    "total":2,"pageIndex":1,"hasMore":true}}
                    """)
                : throw new HttpRequestException("page 2 unavailable"), CancellationToken.None));
    }

    [Fact]
    public void Pasted_names_preserve_punctuation_and_export_directory_is_a_safe_leaf()
    {
        Assert.Equal(new[] { "你好，世界", "Drama: A, B", "CON" },
            DelistedProofExportService.ParsePastedTitles(" 你好，世界\r\n\nDrama: A, B\r你好，世界\n CON "));
        Assert.Equal("Drama_ A, B_123", DelistedProofExportService.DirectoryName(new("Drama: A, B", "123")));
        Assert.Equal("_CON", DelistedProofExportService.DirectoryName(new("CON")));
        Assert.Equal(".._.._测试", DelistedProofExportService.DirectoryName(new("../../测试")));
        Assert.Equal("剧集", DelistedProofExportService.DirectoryName(new("..")));
    }

    [Fact]
    public async Task Built_in_exports_skip_existing_results_keep_accounts_separate_and_render_png()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var root = Directory.CreateTempSubdirectory("delisted-proof-test-");
        var previousRoot = AppPaths.DataRootOverride;
        AppPaths.DataRootOverride = root.CreateSubdirectory("profile").FullName;
        try
        {
            var settings = new ClientSettings { TiktokProofAgreementRenderer = "builtin", TiktokProofTemplateLanguage = "zh" };
            var sealPath = Path.Combine(AppPaths.DataRoot, "sample-seal.png");
            using (var seal = new Image<Rgba32>(30, 30, Color.Transparent))
            {
                for (var y = 5; y < 25; y++)
                    for (var x = 5; x < 25; x++)
                        seal[x, y] = new Rgba32(150, 0, 0);
                seal.SaveAsPng(sealPath);
            }
            DelistedProofExportService MakeService(string id, string recipient = "测试授权方") => new(new TikTokAccountProfile
            {
                Id = id, TiktokProofAccountConfigMigrated = true,
                TiktokProofDeclarantCompanyName = "测试出品公司", TiktokProofCopyrightCompanyName = recipient,
                TiktokProofSealPath = sealPath,
            }, settings);
            var service = MakeService("first");
            var item = new DelistedProofTitle("测试剧名：证明材料", "123");
            var first = await service.ExportAsync(item, root.FullName, DelistedProofExportFormat.Pdf, CancellationToken.None);
            using (var pdf = PdfReader.Open(Path.Combine(first.Directory, "证明材料.pdf"), PdfDocumentOpenMode.Import))
                Assert.Single(pdf.Pages);
            var repeat = await service.ExportAsync(item, root.FullName, DelistedProofExportFormat.Pdf, CancellationToken.None);
            Assert.Equal(first.Directory, repeat.Directory);
            Assert.True(repeat.Skipped);

            var updated = await MakeService("first", "新测试授权方").ExportAsync(
                item, root.FullName, DelistedProofExportFormat.Pdf, CancellationToken.None);
            Assert.False(updated.Skipped);
            Assert.NotEqual(first.Directory, updated.Directory);
            Assert.True(File.Exists(Path.Combine(updated.Directory, "证明材料.pdf")));

            var other = await MakeService("second").ExportAsync(item, root.FullName, DelistedProofExportFormat.Pdf, CancellationToken.None);
            Assert.NotEqual(first.Directory, other.Directory);
            Assert.False(other.Skipped);

            var image = await service.ExportAsync(item, root.FullName, DelistedProofExportFormat.Png, CancellationToken.None);
            Assert.False(image.Skipped);
            Assert.NotEqual(first.Directory, image.Directory);
            Assert.Empty(Directory.GetFiles(image.Directory, "*.pdf"));
            var bytes = File.ReadAllBytes(Path.Combine(image.Directory, "证明材料-001.png"));
            Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, bytes[..8]);
            Assert.InRange(BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)), 2400, 2600);
            Assert.Empty(Directory.GetDirectories(root.FullName, ".proof-export-*"));

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.ExportAsync(new("取消测试"), root.FullName, DelistedProofExportFormat.Pdf, cancelled.Token));
            Assert.False(Directory.Exists(Path.Combine(root.FullName, "取消测试")));
        }
        finally
        {
            AppPaths.DataRootOverride = previousRoot;
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Image_export_renders_every_page_in_order()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var root = Directory.CreateTempSubdirectory("delisted-proof-pages-");
        try
        {
            var source = Path.Combine(root.FullName, "样张.pdf");
            using (var pdf = new PdfDocument())
            {
                pdf.AddPage().Width = 288;
                pdf.AddPage().Width = 144;
                pdf.Save(source);
            }
            var pages = await WindowsProofPdfImageRenderer.RenderAsync(source, root.FullName, CancellationToken.None);
            Assert.Equal(new[] { "证明材料-001.png", "证明材料-002.png" }, pages);
            var widths = pages.Select(page => Image.Identify(Path.Combine(root.FullName, page)).Width).ToArray();
            Assert.Equal(new[] { 1200, 600 }, widths);
            var metadata = Image.Identify(Path.Combine(root.FullName, pages[0])).Metadata;
            Assert.Equal(PixelResolutionUnit.PixelsPerMeter, metadata.ResolutionUnits);
            Assert.InRange(metadata.HorizontalResolution * 0.0254, 299.9, 300.1);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Configuration_validation_reports_both_required_account_fields()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new DelistedProofExportService(new TikTokAccountProfile { TiktokProofAccountConfigMigrated = true }, new ClientSettings()));
        Assert.Contains("声明人", error.Message);
        Assert.Contains("致贵方", error.Message);
    }
}
