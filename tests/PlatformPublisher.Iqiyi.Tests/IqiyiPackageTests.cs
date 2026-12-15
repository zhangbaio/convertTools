using System.Text.Json;
using PlatformPublisher.Iqiyi.Publishing;
using PlatformPublisher.Persistence;
using ShortDrama.Core.Interfaces;
using ShortDrama.Core.Models;
using ShortDrama.Infrastructure.Parsing;
using Xunit;

namespace PlatformPublisher.Iqiyi.Tests;

public sealed class IqiyiPackageTests : IDisposable
{
    private static readonly IqiyiSeriesFields Fields = new("测试剧", "测试简介", "", IqiyiDramaType.ShortDrama, "",
        "", new("版权方", "声明人"));
    private readonly string _root = Directory.CreateTempSubdirectory("iqiyi-tests-").FullName;
    private readonly IqiyiProjectImporter _importer = new(new TxtProjectInfoParser(), new ProbeRunner());
    private readonly IqiyiPackageExporter _exporter = new();

    [Fact]
    public async Task ExportsSortedEpisodesAndRelativeMaterialPathsWithoutChangingSources()
    {
        var source = MakeProject(2, "测试剧-第02集.mp4", "EP01.MOV", "预告.mp4");
        var poster = Path.Combine(source, "海报图片.jpg");
        await File.WriteAllBytesAsync(poster, [5, 6]);
        var result = await _importer.ImportAsync(source, null, null, CancellationToken.None);
        Assert.Equal(new[] { 1, 2 }, result.Episodes.Select(episode => episode.Number));
        Assert.Equal("测试剧", result.Title);
        Assert.Equal(poster, result.PosterPath);
        Assert.Empty(result.Errors);
        var receipt = await _exporter.ExportAsync(result, Fields, new(PortraitPoster: poster),
            _root, null, CancellationToken.None);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(receipt.PackagePath, "爱奇艺发布表单.json")));
        var first = json.RootElement.GetProperty("episodes")[0].GetProperty("file").GetString();
        Assert.Equal("videos/第0001集.mov", first);
        Assert.Equal("materials/竖版海报.jpg", json.RootElement.GetProperty("materials").GetProperty("portraitPoster").GetString());
        Assert.Equal(await File.ReadAllBytesAsync(result.Episodes[0].Path), await File.ReadAllBytesAsync(Path.Combine(receipt.PackagePath, first!)));
        Assert.Contains("短剧", await File.ReadAllTextAsync(Path.Combine(receipt.PackagePath, "发布信息.txt")));
    }

    [Fact]
    public async Task DetectsDuplicateAndDeclaredMissingEpisodes()
    {
        var source = MakeProject(3, "EP01.mp4", "测试剧-第01集.mov", "第2集.mp4");
        var result = await _importer.ImportAsync(source, null, null, CancellationToken.None);
        Assert.Contains(result.Errors, error => error.Contains("第 1 集有重复"));
        Assert.Contains(result.Errors, error => error.Contains("缺少分集：3"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _exporter.ExportAsync(result, Fields, new(),
            _root, null, CancellationToken.None));
        Assert.Single(Directory.GetDirectories(_root));
    }

    [Fact]
    public async Task RejectsSourceChangesAfterPrecheck()
    {
        var source = MakeProject(1, "EP01.mp4");
        var result = await _importer.ImportAsync(source, null, null, CancellationToken.None);
        await File.AppendAllTextAsync(result.Episodes.Single().Path, "replacement");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _exporter.ExportAsync(result, Fields,
            new(), _root, null, CancellationToken.None));
        Assert.Contains("请重新导入", error.Message);
        Assert.Single(Directory.GetDirectories(_root));
    }

    [Fact]
    public async Task CancelledExportLeavesNoPartiallyPublishedDirectory()
    {
        var source = MakeProject(1, "01.mp4");
        var result = await _importer.ImportAsync(source, null, null, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _exporter.ExportAsync(result, Fields, new(),
            _root, new CancelOnProgress(cancellation), cancellation.Token));
        Assert.Equal(new[] { source }, Directory.GetDirectories(_root));
    }

    [Fact]
    public void PresetsAndPackageHistorySurviveReopeningTheDatabase()
    {
        var database = new PlatformDatabase(Path.Combine(_root, "app.db"));
        var store = new IqiyiWorkspaceStore(database);
        var id = Guid.NewGuid();
        store.SavePreset(new(id, "旧名", IqiyiDramaType.ShortDrama, new(), ""));
        store.SavePreset(new(id, "方案 A", IqiyiDramaType.ComicDrama, new("独立版权方"), ""));
        store.SavePreset(new(Guid.NewGuid(), "方案 B", IqiyiDramaType.ShortDrama, new(), ""));
        new JsonSettingStore(database).Save("iqiyi.series.package-history",
            new[] { new IqiyiPackageReceipt("测试剧", IqiyiDramaType.ComicDrama, 1, _root, DateTimeOffset.Now) });

        var reopened = new IqiyiWorkspaceStore(database);
        var presets = reopened.LoadPresets();
        Assert.Equal(2, presets.Count);
        Assert.Equal("独立版权方", Assert.Single(presets, preset => preset.Id == id).Rights.CopyrightOwner);
        Assert.Equal("", Assert.Single(presets, preset => preset.Id != id).Rights.CopyrightOwner);
        Assert.Equal("测试剧", Assert.Single(reopened.LoadHistory()).Title);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string MakeProject(int episodeCount, params string[] fileNames)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, "测试项目")).FullName;
        var videos = Directory.CreateDirectory(Path.Combine(directory, "videos")).FullName;
        File.WriteAllText(Path.Combine(directory, "短剧信息.txt"), $"原剧名：测试剧\n集数：{episodeCount}\n制作公司：测试公司\n简介：测试简介");
        foreach (var name in fileNames)
            File.WriteAllBytes(Path.Combine(videos, name), [1, 2, 3]);
        return directory;
    }

    private sealed class ProbeRunner : IExternalProcessRunner
    {
        public Task<ExternalProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            string? workingDirectory, CancellationToken cancellationToken) =>
            Task.FromResult(new ExternalProcessResult(0, "codec_type=video\nduration=90.50\n", ""));
    }

    private sealed class CancelOnProgress(CancellationTokenSource cancellation) : IProgress<string>
    {
        public void Report(string value) => cancellation.Cancel();
    }
}
