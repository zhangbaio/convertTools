using System.Text;
using ShortDrama.Core.Models;

namespace ShortDrama.Infrastructure.AI;

public sealed partial class ProjectInfoRewriter
{
    private async Task<ProjectInfoRewriteResult> RewriteWeixinCopyAsync(ProjectInfoRewriteRequest request, ProjectInfo project,
        string originalTitle, string endpoint, string apiKey, string model, int timeoutSeconds, string? prompt, CancellationToken ct)
    {
        var outputPath = Path.GetFullPath(request.OutputFilePath);
        if (File.Exists(outputPath) && !request.Overwrite)
            throw new InvalidOperationException($"输出文件已存在: {outputPath}");
        var fields = new Dictionary<string, string>(ReadPreservedFields(project.SourceFilePath), StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in ReadPreservedFields(outputPath)) fields[key] = value;
        var originalSynopsis = request.OriginalSynopsis ?? fields.GetValueOrDefault("原简介") ?? project.Synopsis ?? "";
        var copy = await new WeixinPublishCopyGenerator(_httpClient).GenerateAsync(endpoint, apiKey, model, timeoutSeconds,
            originalTitle, originalSynopsis, prompt, request.Log, ct);

        var retained = fields.Keys.Except(["原剧名", "新剧名", "剧名", "推荐语", "原简介", "简介", "集数", "制作公司",
            "短标题", "标签", "时长", "成本"], StringComparer.OrdinalIgnoreCase).ToArray();
        var text = BuildOutputText(project with { OriginalTitle = originalTitle }, copy.Title, copy.Recommendation,
            copy.Description, fields, retained, originalSynopsis);
        if (string.IsNullOrWhiteSpace(originalSynopsis))
            text = text.Replace($"\n简介: {copy.Description}\n", $"\n原简介: \n简介: {copy.Description}\n", StringComparison.Ordinal);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var staged = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(staged, text, Encoding.UTF8, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(staged, outputPath, request.Overwrite);
        }
        finally
        {
            if (File.Exists(staged)) File.Delete(staged);
        }
        return new ProjectInfoRewriteResult(outputPath, copy.Title, copy.Recommendation, copy.Description, "", "");
    }
}
