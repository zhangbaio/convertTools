using System.Text.Json;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Core.Queue;

/// <summary>将 <see cref="ClientSettings"/> 写入临时 JSON，供 ShortDrama AI/海报步骤读取。</summary>
public static class ClientSettingsWorkflowConfigWriter
{
    public static string WriteTempConfig(
        ClientSettings settings, TikTokAccountProfile? account = null, string? projectImageTemplateId = null)
    {
        var dir = Path.Combine(AppPaths.DataRoot, "queue-workflow");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"workflow-config-{Guid.NewGuid():N}.json");

        var payload = ShortDramaWorkflowConfig.CreatePayload(settings, account, projectImageTemplateId);
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
        };
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            JsonSerializer.Serialize(stream, payload, options);
        }

        return path;
    }

}
