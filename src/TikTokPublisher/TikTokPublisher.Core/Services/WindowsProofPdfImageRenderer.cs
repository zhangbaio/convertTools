using System.Diagnostics;
using System.Text;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Metadata;
using SixLabors.ImageSharp.Processing;

namespace TikTokPublisher.Core.Services;

internal static class WindowsProofPdfImageRenderer
{
    internal static async Task<IReadOnlyList<string>> RenderAsync(string pdfPath, string directory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("证明材料 PNG 导出需要 Windows PDF 渲染组件。");

        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes(RenderScript)) })
            start.ArgumentList.Add(arg);
        start.Environment["CT_PROOF_PDF"] = Path.GetFullPath(pdfPath);
        start.Environment["CT_PROOF_PNG_DIR"] = Path.GetFullPath(directory);
        start.Environment["CT_PROOF_PNG_NAME"] = "证明材料";

        var result = await ProofMaterialProcessRunner.RunAsync(start, TimeSpan.FromMinutes(3), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var detail = result.StandardOutput.Trim();
            throw new InvalidOperationException($"Windows PDF 转 PNG 失败。{detail}");
        }

        var response = result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (response.Length == 0 || !int.TryParse(response[^1], out var count) || count <= 0 || count != response.Length - 1)
            throw new InvalidOperationException("Windows PDF 转 PNG 的输出页不完整。");

        var pages = new List<string>(count);
        for (var index = 0; index < count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var size = response[index].Split(',');
            if (size.Length != 2 || !int.TryParse(size[0], out var width) || !int.TryParse(size[1], out var height) ||
                width <= 0 || height <= 0)
                throw new InvalidOperationException("Windows PDF 转 PNG 未返回有效的页面尺寸。");

            var name = $"证明材料-{index + 1:D3}.png";
            var path = Path.Combine(directory, name);
            using var image = await Image.LoadAsync(path, ct).ConfigureAwait(false);
            // Windows 的 PDF 渲染结果可能随显示缩放变化，固定输出像素尺寸与 PNG 分辨率。
            if (image.Width != width || image.Height != height)
                image.Mutate(context => context.Resize(width, height));
            image.Metadata.ResolutionUnits = PixelResolutionUnit.PixelsPerInch;
            image.Metadata.HorizontalResolution = 300;
            image.Metadata.VerticalResolution = 300;
            await image.SaveAsPngAsync(path, ct).ConfigureAwait(false);
            pages.Add(name);
        }
        return pages;
    }

    private const string RenderScript = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
        try {
            Add-Type -AssemblyName System.Runtime.WindowsRuntime
            $null = [Windows.Storage.StorageFile, Windows.Storage, ContentType=WindowsRuntime]
            $null = [Windows.Data.Pdf.PdfDocument, Windows.Data.Pdf, ContentType=WindowsRuntime]
            $null = [Windows.Data.Pdf.PdfPageRenderOptions, Windows.Data.Pdf, ContentType=WindowsRuntime]
            $null = [Windows.Storage.Streams.InMemoryRandomAccessStream, Windows.Storage.Streams, ContentType=WindowsRuntime]
            $null = [Windows.Graphics.Imaging.BitmapEncoder, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
            $methods = [System.WindowsRuntimeSystemExtensions].GetMethods()
            $asOperation = $methods | Where-Object {
                $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
                $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
            } | Select-Object -First 1
            $asAction = $methods | Where-Object {
                $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
                $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction'
            } | Select-Object -First 1
            function AwaitResult([object]$operation, [type]$type) {
                $task = $asOperation.MakeGenericMethod($type).Invoke($null, @($operation))
                $task.GetAwaiter().GetResult()
            }
            $file = AwaitResult ([Windows.Storage.StorageFile]::GetFileFromPathAsync($env:CT_PROOF_PDF)) ([Windows.Storage.StorageFile])
            $doc = AwaitResult ([Windows.Data.Pdf.PdfDocument]::LoadFromFileAsync($file)) ([Windows.Data.Pdf.PdfDocument])
            for ($index = 0; $index -lt $doc.PageCount; $index++) {
                $page = $doc.GetPage([uint32]$index)
                $stream = $null
                try {
                    $stream = [Windows.Storage.Streams.InMemoryRandomAccessStream]::new()
                    $options = [Windows.Data.Pdf.PdfPageRenderOptions]::new()
                    $width = [uint32][Math]::Round($page.Size.Width * 300 / 96)
                    $height = [uint32][Math]::Round($page.Size.Height * 300 / 96)
                    $options.DestinationWidth = $width
                    $options.DestinationHeight = $height
                    $options.BitmapEncoderId = [Windows.Graphics.Imaging.BitmapEncoder]::PngEncoderId
                    $options.IsIgnoringHighContrast = $true
                    $task = $asAction.Invoke($null, @($page.RenderToStreamAsync($stream, $options)))
                    $null = $task.GetAwaiter().GetResult()
                    $stream.Seek(0)
                    $target = Join-Path $env:CT_PROOF_PNG_DIR ('{0}-{1:D3}.png' -f $env:CT_PROOF_PNG_NAME, ($index + 1))
                    $input = [System.IO.WindowsRuntimeStreamExtensions]::AsStreamForRead($stream)
                    $output = [System.IO.File]::Open($target, [System.IO.FileMode]::CreateNew)
                    try { $input.CopyTo($output) }
                    finally { $output.Dispose() }
                    [Console]::WriteLine(('{0},{1}' -f $width, $height))
                }
                finally {
                    if ($null -ne $stream) { $stream.Dispose() }
                    $page.Dispose()
                }
            }
            [Console]::WriteLine($doc.PageCount)
        }
        catch {
            [Console]::WriteLine($_.Exception.Message)
            exit 1
        }
        """;
}
