using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Microsoft.Playwright;
using Xilium.CefGlue;
using Xilium.CefGlue.Avalonia;
using Xilium.CefGlue.Common;

namespace MacEmbeddedBrowserSpike;

internal static class Program
{
    internal static int Port { get; private set; }
    internal static string Sample { get; private set; } = "";
    internal static string PageUrl { get; private set; } = "";
    internal static bool Passed { get; set; }

    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64 ||
            args.Length != 1 || !File.Exists(args[0]))
        {
            Console.Error.WriteLine("Run on macOS arm64 with one local H.264/AAC MP4 path.");
            return 2;
        }
        Sample = Path.GetFullPath(args[0]);
        var originalDirectory = Environment.CurrentDirectory;
        var root = Directory.CreateTempSubdirectory("tiktok-cef-probe-").FullName;
        var initialized = false;
        try
        {
            Environment.CurrentDirectory = root;
            using (var listener = new TcpListener(IPAddress.Loopback, 0))
            {
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            var file = Path.Combine(root, "index.html");
            File.WriteAllText(file, $$"""
                <!doctype html><meta charset="utf-8"><title>Mac embedded Chromium</title>
                <label>剧名 <input id="title"></label><input type="file" id="file" accept="video/mp4">
                <video controls muted width="360"></video>
                <script>
                const v = document.querySelector('video');
                v.onloadeddata = () => document.title = 'MEDIA: decoded ' + v.videoWidth + 'x' + v.videoHeight;
                v.onerror = () => document.title = 'MEDIA: error ' + v.error.code + ' ' + v.error.message;
                v.src = {{System.Text.Json.JsonSerializer.Serialize(new Uri(Sample).AbsoluteUri)}};
                document.querySelector('#file').onchange = e => {
                   document.querySelector('video').src = URL.createObjectURL(e.target.files[0]);
                };
                </script>
                """);
            PageUrl = new Uri(file).AbsoluteUri;
            AppBuilder.Configure<ProbeApp>().UsePlatformDetect().AfterSetup(_ =>
            {
                CefRuntimeLoader.Initialize(new CefSettings
                {
                    RootCachePath = Path.Combine(root, "cache"),
                    RemoteDebuggingPort = Port,
                });
                initialized = true;
            }).StartWithClassicDesktopLifetime([]);
            return Passed ? 0 : 1;
        }
        finally
        {
            if (initialized) CefRuntime.Shutdown();
            Environment.CurrentDirectory = originalDirectory;
            Directory.Delete(root, recursive: true);
        }
    }
}

internal sealed class ProbeApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var browser = new AvaloniaCefBrowser { Address = Program.PageUrl };
            var media = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.TitleChanged += (_, title) =>
            {
                if (title?.StartsWith("MEDIA:", StringComparison.Ordinal) == true) media.TrySetResult(title);
            };
            var window = new Window { Title = "Mac 内置浏览器验证", Width = 800, Height = 520, Content = browser };
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                try
                {
                    Console.WriteLine(await media.Task.WaitAsync(TimeSpan.FromSeconds(20)));
                    await VerifyAsync();
                    Program.Passed = true;
                }
                catch (Exception e) { Console.Error.WriteLine(e.Message); }
                finally { Dispatcher.UIThread.Post(window.Close); }
            };
            window.Closed += (_, _) => browser.Dispose();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static async Task VerifyAsync()
    {
        using var pw = await Playwright.CreateAsync();
        await using var connection = await pw.Chromium.ConnectOverCDPAsync($"http://127.0.0.1:{Program.Port}",
            new() { Timeout = 15000 });
        var context = connection.Contexts.Single();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        IPage? page;
        while ((page = context.Pages.FirstOrDefault(p => p.Url == Program.PageUrl)) is null)
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("CEF page not found through CDP.");
            await Task.Delay(100);
        }
        await page.Locator("#title").FillAsync("短剧测试");
        if (await page.Locator("#title").InputValueAsync() != "短剧测试") throw new IOException("Text mismatch.");
        Console.WriteLine("Embedded page, same-page CDP and Chinese text: OK");
        await page.Locator("#file").SetInputFilesAsync(Program.Sample);
        await page.WaitForFunctionAsync("() => { const v=document.querySelector('video'); return v.error || v.readyState >= 2 }",
            null, new() { Timeout = 15000 });
        var result = await page.EvaluateAsync<string>("""
            async () => {
                const v = document.querySelector('video');
                if (v.error) return 'MediaError ' + v.error.code + ': ' + v.error.message;
                if (!v.canPlayType('audio/mp4; codecs="mp4a.40.2"')) return 'AAC unavailable';
                await v.play();
                return v.videoWidth > 0 && v.videoHeight > 0 ? 'OK' : 'No decoded video frame';
            }
            """);
        Console.WriteLine("Local MP4 preview: " + result);
        if (result != "OK") throw new InvalidOperationException("Media compatibility gate failed.");
    }
}
