using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TikTokPublisher.Core.Updating;
using TikTokPublisher.Ui.ViewModels;
using Xunit;

namespace TikTokPublisher.Core.Tests;

public sealed class ClientUpdateViewModelTests : IDisposable
{
    private readonly Func<string, CancellationToken, Task<ClientUpdateCheckResult>>? _originalCheck = ClientUpdateRuntime.CheckAsync;
    private readonly bool _previousChannel = ClientUpdateRuntime.WindowsChannelAvailable;

    public ClientUpdateViewModelTests() => ClientUpdateRuntime.WindowsChannelAvailable = true;

    [Fact]
    public async Task MacSkipsStartupAndManualCheckExplainsSourceUpdateWithoutRequestingTheFeed()
    {
        ClientUpdateRuntime.WindowsChannelAvailable = false;
        using var server = new UpdateServer();
        var services = new SystemServicesViewModel { AuthServerUrl = server.Url };
        var dialogs = new List<ClientUpdateViewModel>();
        Task Present(ClientUpdateViewModel model) { dialogs.Add(model); return Task.CompletedTask; }
        await services.CheckClientUpdateOnStartupAsync(Present).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Empty(dialogs);
        await services.CheckClientUpdateManuallyAsync(Present).WaitAsync(TimeSpan.FromSeconds(3));
        var info = Assert.Single(dialogs);
        Assert.Equal(ClientUpdateStage.Information, info.Stage);
        Assert.Contains("macOS 源码版", info.Message);
        Assert.False(info.ShowPrimaryAction);
    }

    [Fact]
    public async Task CheckingOffersTheUpdateAndExplicitConfirmationDownloadsAndAppliesIt()
    {
        using var server = new UpdateServer();
        var model = new ClientUpdateViewModel(server.Url);
        var finishDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progressChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ClientUpdateViewModel.DownloadProgress) && model.DownloadProgress == 42)
                progressChanged.TrySetResult();
        };
        var downloads = 0;
        var applied = false;
        var plan = new ClientUpdatePlan("4.0.1", false, async (progress, token) =>
        {
            downloads++;
            progress(42);
            await finishDownload.Task.WaitAsync(token);
        }, () => applied = true);
        ClientUpdateRuntime.CheckAsync = (_, _) => Task.FromResult(new ClientUpdateCheckResult("4.0.0", false, plan));

        await server.RespondAsync(model.CheckAsync());
        Assert.Equal(ClientUpdateStage.UpdateAvailable, model.Stage);
        Assert.Equal("立即升级", model.PrimaryActionLabel);
        Assert.Equal("稍后升级", model.DismissLabel);
        Assert.Equal("当前版本 4.0.0 → 新版本 4.0.1", model.VersionSummary);
        Assert.Equal("更新说明", model.Notes);
        Assert.Equal(0, downloads);
        Assert.False(applied);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var update = model.ContinueAsync(timeout.Token);
        try
        {
            await progressChanged.Task.WaitAsync(timeout.Token);
            Assert.True(model.ShowDownloadProgress);
            Assert.Equal("42%", model.DownloadProgressText);
            await model.ContinueAsync(timeout.Token);
            Assert.Equal(1, downloads);
            Assert.False(applied);
        }
        finally
        {
            finishDownload.TrySetResult();
            await update.WaitAsync(timeout.Token);
        }
        Assert.True(applied);
        Assert.Equal(ClientUpdateStage.Applying, model.Stage);
    }

    [Fact]
    public async Task StartupShowsTheCheckedOfferOnceAndLaterDoesNotDownloadIt()
    {
        using var server = new UpdateServer();
        var services = new SystemServicesViewModel { AuthServerUrl = server.Url };
        var calls = 0;
        var downloads = 0;
        var installations = 0;
        var plan = new ClientUpdatePlan("4.0.1", false, (_, _) =>
        {
            downloads++;
            return Task.CompletedTask;
        }, () => { installations++; return true; });
        ClientUpdateRuntime.CheckAsync = (_, _) =>
        {
            calls++;
            return Task.FromResult(new ClientUpdateCheckResult("4.0.0", false, plan));
        };

        var shown = new List<ClientUpdateViewModel>();
        Task Present(ClientUpdateViewModel model)
        {
            shown.Add(model);
            return Task.CompletedTask;
        }

        await server.RespondAsync(services.CheckClientUpdateOnStartupAsync(Present));
        await services.CheckClientUpdateOnStartupAsync(Present).WaitAsync(TimeSpan.FromSeconds(5));
        var offer = Assert.Single(shown);
        Assert.Equal(ClientUpdateStage.UpdateAvailable, offer.Stage);
        Assert.Equal("稍后升级", offer.DismissLabel);
        Assert.Equal("更新说明", offer.Notes);
        Assert.Equal(1, calls);
        Assert.Equal(0, downloads);
        Assert.Equal(0, installations);

        await server.RespondAsync(services.CheckClientUpdateManuallyAsync(Present));
        Assert.Equal(2, calls);
        Assert.Equal(2, shown.Count);
        Assert.Equal(0, installations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AManualRequestSharesThePendingStartupCheckAndTheOpenDialog(bool updateAvailable)
    {
        using var server = new UpdateServer();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var services = new SystemServicesViewModel { AuthServerUrl = server.Url };
        var ready = new TaskCompletionSource<ClientUpdateStage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dismiss = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var automaticDialogs = 0;
        var manualDialogs = 0;
        var plan = new ClientUpdatePlan("4.0.1", false, (_, _) => Task.CompletedTask, () => true);
        ClientUpdateRuntime.CheckAsync = (_, _) => Task.FromResult(
            new ClientUpdateCheckResult("4.0.0", false, updateAvailable ? plan : null));

        var startup = services.CheckClientUpdateOnStartupAsync(_ =>
        {
            automaticDialogs++;
            return Task.CompletedTask;
        });
        Task Present(ClientUpdateViewModel viewModel)
        {
            manualDialogs++;
            ready.TrySetResult(viewModel.Stage);
            return dismiss.Task;
        }

        var manual = services.CheckClientUpdateManuallyAsync(Present);
        var response = server.RespondAsync(startup);
        try
        {
            Assert.Same(startup, manual);
            Assert.Equal(updateAvailable ? ClientUpdateStage.UpdateAvailable : ClientUpdateStage.Information,
                await ready.Task.WaitAsync(timeout.Token));
            Assert.Same(startup, services.CheckClientUpdateManuallyAsync(Present));
            Assert.Equal(0, automaticDialogs);
            Assert.Equal(1, manualDialogs);
        }
        finally
        {
            dismiss.TrySetResult();
            await response.WaitAsync(timeout.Token);
        }
    }

    [Theory]
    [InlineData("503 Service Unavailable", null, false)]
    [InlineData("200 OK", "{\"available\":false}", false)]
    [InlineData("200 OK", null, false)]
    [InlineData("200 OK", null, true)]
    public async Task StartupIsSilentWhenNoUpdateCanBeOffered(string status, string? response, bool needsInstaller)
    {
        using var server = new UpdateServer();
        var services = new SystemServicesViewModel { AuthServerUrl = server.Url };
        var shown = false;
        ClientUpdateRuntime.CheckAsync = (_, _) => Task.FromResult(new ClientUpdateCheckResult("4.0.1", needsInstaller, null));

        await server.RespondAsync(services.CheckClientUpdateOnStartupAsync(_ =>
        {
            shown = true;
            return Task.CompletedTask;
        }), response, status);

        Assert.False(shown);
    }

    [Fact]
    public async Task ClosingTheApplicationCancelsTheStartupCheckAndPreventsPresentation()
    {
        using var server = new UpdateServer();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var services = new SystemServicesViewModel { AuthServerUrl = server.Url };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shown = false;
        ClientUpdateRuntime.CheckAsync = async (_, token) =>
        {
            ready.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return new ClientUpdateCheckResult("4.0.1", false, null);
        };
        Task Present(ClientUpdateViewModel _)
        {
            shown = true;
            return Task.CompletedTask;
        }

        var response = server.RespondAsync(services.CheckClientUpdateOnStartupAsync(Present));
        try
        {
            await ready.Task.WaitAsync(timeout.Token);
        }
        finally
        {
            services.CancelClientUpdateChecks();
            await response.WaitAsync(timeout.Token);
        }

        await services.CheckClientUpdateManuallyAsync(Present);
        Assert.False(shown);
    }

    [Fact]
    public async Task ARunningQueueDefersInstallationAndReopeningReusesThePackage()
    {
        using var server = new UpdateServer();
        var downloaded = false;
        var queueRunning = true;
        var applied = false;
        var downloads = 0;
        ClientUpdateRuntime.CheckAsync = (_, _) => Task.FromResult(new ClientUpdateCheckResult("4.0.0", false,
            new ClientUpdatePlan("4.0.1", downloaded, (_, _) =>
            {
                downloads++;
                downloaded = true;
                return Task.CompletedTask;
            }, () => applied = !queueRunning)));

        var firstDialog = new ClientUpdateViewModel(server.Url);
        await server.RespondAsync(firstDialog.CheckAsync());
        await firstDialog.ContinueAsync();
        Assert.Equal(ClientUpdateStage.WaitingForTasks, firstDialog.Stage);
        Assert.True(firstDialog.CanDismiss);
        Assert.False(applied);

        queueRunning = false;
        var reopened = new ClientUpdateViewModel(server.Url);
        await server.RespondAsync(reopened.CheckAsync());
        Assert.Equal("立即升级", reopened.PrimaryActionLabel);
        Assert.Contains("更新已下载", reopened.Message);
        await reopened.ContinueAsync();
        Assert.True(applied);
        Assert.Equal(1, downloads);
    }

    [Fact]
    public async Task LatestVersionAndLegacyInstallationsShowOnlyAnInformationalResult()
    {
        using var server = new UpdateServer();
        var model = new ClientUpdateViewModel(server.Url);
        ClientUpdateRuntime.CheckAsync = (_, _) => Task.FromResult(new ClientUpdateCheckResult("4.0.1", false, null));
        await server.RespondAsync(model.CheckAsync());

        Assert.Equal("已是最新版本。", model.Message);
        Assert.Equal("当前版本 4.0.1", model.VersionSummary);
        Assert.False(model.ShowPrimaryAction);
        Assert.Equal("确定", model.DismissLabel);

        ClientUpdateRuntime.CheckAsync = (_, _) => Task.FromResult(new ClientUpdateCheckResult("", true, null));
        await server.RespondAsync(model.CheckAsync());
        Assert.Contains("从管理端获取首次安装包", model.Message);
        Assert.DoesNotContain("https://", model.Message);
        Assert.Empty(model.Notes);
        Assert.False(model.ShowPrimaryAction);

        await server.RespondAsync(model.CheckAsync(), """{"available":false}""");
        Assert.Contains("没有发布", model.Message);
        Assert.False(model.ShowPrimaryAction);
    }

    [Fact]
    public async Task CheckAndDownloadFailuresCanBeRetriedAndCancellationPreventsApply()
    {
        using var server = new UpdateServer();
        using var cancel = new CancellationTokenSource();
        var model = new ClientUpdateViewModel(server.Url);
        var downloads = 0;
        var applied = false;
        var plan = new ClientUpdatePlan("4.0.1", false, (_, _) =>
        {
            if (++downloads == 1)
                throw new IOException("Download failed.");
            cancel.Cancel();
            return Task.CompletedTask;
        }, () => applied = true);
        ClientUpdateRuntime.CheckAsync = (_, _) => Task.FromResult(new ClientUpdateCheckResult("4.0.0", false, plan));

        await server.RespondAsync(model.CheckAsync(), status: "503 Service Unavailable");
        Assert.Equal(ClientUpdateStage.CheckFailed, model.Stage);
        Assert.Equal("重试", model.PrimaryActionLabel);
        await server.RespondAsync(model.ContinueAsync());
        await model.ContinueAsync();
        Assert.Equal(ClientUpdateStage.DownloadFailed, model.Stage);
        Assert.Equal("重试", model.PrimaryActionLabel);
        Assert.False(applied);

        await model.ContinueAsync(cancel.Token);
        Assert.False(applied);
        Assert.Equal(2, downloads);
    }

    public void Dispose()
    {
        ClientUpdateRuntime.CheckAsync = _originalCheck;
        ClientUpdateRuntime.WindowsChannelAvailable = _previousChannel;
    }

    private sealed class UpdateServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public UpdateServer() => _listener.Start();

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public async Task RespondAsync(Task check, string? json = null, string status = "200 OK")
        {
            json ??= JsonSerializer.Serialize(new
            {
                available = true,
                version = "4.0.1",
                feedUrl = "https://updates.example.test/",
                setupUrl = "https://updates.example.test/TikTok.Setup.exe",
                notes = "更新说明",
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var client = await _listener.AcceptTcpClientAsync(timeout.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 })
            {
            }

            var body = Encoding.UTF8.GetBytes(json);
            var headers = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers, timeout.Token);
            await stream.WriteAsync(body, timeout.Token);
            await check.WaitAsync(timeout.Token);
        }

        public void Dispose() => _listener.Stop();
    }
}
