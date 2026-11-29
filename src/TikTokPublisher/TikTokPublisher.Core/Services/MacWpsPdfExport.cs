using System.Diagnostics;
using System.Runtime.Versioning;

namespace TikTokPublisher.Core.Services;

[SupportedOSPlatform("macos")]
internal static class MacWpsPdfExport
{
    public static async Task RunAsync(string source, string output, TikTokProofMaterialPdfRenderOptions options,
        CancellationToken cancellationToken)
    {
        var cli = ResolveCli(options.WpsExecutablePath, Environment.GetEnvironmentVariable("SHORTDRAMA_WPS_PATH"),
            ["/Applications", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications")]);
        cancellationToken.ThrowIfCancellationRequested();
        // Sandboxed WPS cannot read the builder's macOS temp directory or write arbitrary output paths.
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var work = Path.Combine(documents, $".tiktok-wps-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var input = Path.Combine(work, "source.docx");
            var pdf = Path.Combine(work, "result.pdf");
            File.Copy(source, input);
            await ConvertAsync(cli, input, pdf, options.Timeout, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            TikTokProofMaterialPdfRenderService.ValidatePdf(pdf);
            File.Copy(pdf, output, overwrite: true);
        }
        finally
        {
            TikTokProofMaterialDocumentBuilder.TryDeleteDirectory(work);
        }
    }

    private static async Task ConvertAsync(string cli, string source, string output, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(cli)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "word2pdf", Path.GetFullPath(source), "--output", Path.GetFullPath(output) })
            info.ArgumentList.Add(arg);
        var result = await ProofMaterialProcessRunner.RunAsync(info, timeout, cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode == 100)
            throw new InvalidOperationException("WPS CLI 未登录。请完成本机 WPS 登录后重试。");
        if (result.ExitCode == 101)
            throw new InvalidOperationException("当前 WPS 账号没有 Word 转 PDF 所需的权限。");
        if (result.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
            throw new InvalidOperationException($"WPS CLI 无窗口导出失败（退出码 {result.ExitCode}）：{detail.Trim()}");
        }
    }

    internal static string ResolveCli(string? configuredPath, string? environmentPath, IEnumerable<string> applicationRoots)
    {
        // Settings can be synced from Windows. Only an absolute local path overrides discovery.
        foreach (var candidate in new[] { configuredPath, environmentPath })
        {
            var path = candidate?.Trim().Trim('"').TrimEnd('/');
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) continue;
            var cli = path.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(path, "Contents", "MacOS", "wpscli")
                : Path.Combine(Path.GetDirectoryName(path)!, "wpscli");
            if (File.Exists(cli)) return cli;
            throw MissingCli(cli);
        }

        foreach (var root in applicationRoots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (var bundle in Directory.EnumerateDirectories(root, "*.app"))
            {
                var cli = Path.Combine(bundle, "Contents", "MacOS", "wpscli");
                if (File.Exists(cli)) return cli;
            }
        }
        throw MissingCli("Contents/MacOS/wpscli");
    }

    private static FileNotFoundException MissingCli(string path) => new(
        $"未找到 WPS 本地无窗口转换组件（{path}）。请安装带 wpscli 的 Mac 版 WPS Office，或在设置中指定该版本的 .app 路径。");
}
