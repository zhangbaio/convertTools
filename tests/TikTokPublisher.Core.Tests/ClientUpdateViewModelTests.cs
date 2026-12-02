using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TikTokPublisher.Core.Updating;
using TikTokPublisher.Ui.ViewModels;
using Xunit;

namespace TikTokPublisher.Core.Tests;

public sealed class ClientUpdateViewModelTests
{
    [Fact]
    public async Task UpdateDetailsShowNotesAndOfferTheInstallerOnlyWhenNeeded()
    {
        const string setupUrl = "https://updates.example.test/TikTok.Setup.exe";
        var model = new SystemServicesViewModel();
        var originalDownload = ClientUpdateRuntime.DownloadAsync;
        try
        {
            ClientUpdateRuntime.DownloadAsync = (_, _) => Task.FromResult(
                new ClientUpdateDownloadResult(false, false, true, "", ""));
            await CheckAsync(model, Offer(setupUrl, ""));
            Assert.Empty(model.ClientUpdateDetail);
            Assert.Equal(new Uri(setupUrl), model.ClientUpdateInstallerUri);

            ClientUpdateRuntime.DownloadAsync = (_, _) => Task.FromResult(
                new ClientUpdateDownloadResult(false, false, false, "4.0.0", "已是最新版本。"));
            await CheckAsync(model, Offer(setupUrl, "更新说明"));
            Assert.Equal("已是最新版本。", model.ClientUpdateStatus);
            Assert.Equal("更新说明", model.ClientUpdateDetail);
            Assert.Null(model.ClientUpdateInstallerUri);

            ClientUpdateRuntime.DownloadAsync = null;
            await CheckAsync(model, Offer("file:///C:/Setup.exe", ""));
            Assert.Empty(model.ClientUpdateDetail);
            Assert.Null(model.ClientUpdateInstallerUri);
        }
        finally
        {
            ClientUpdateRuntime.DownloadAsync = originalDownload;
        }
    }

    private static string Offer(string setupUrl, string notes) => JsonSerializer.Serialize(new
    {
        available = true,
        version = "4.0.0",
        feedUrl = "https://updates.example.test/",
        setupUrl,
        notes,
    });

    private static async Task CheckAsync(SystemServicesViewModel model, string json)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        model.AuthServerUrl = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var check = model.CheckClientUpdateOnStartupAsync();
        using var client = await listener.AcceptTcpClientAsync(timeout.Token);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 })
        {
        }
        var body = Encoding.UTF8.GetBytes(json);
        var headers = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(headers, timeout.Token);
        await stream.WriteAsync(body, timeout.Token);
        await check.WaitAsync(timeout.Token);
    }
}
