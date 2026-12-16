using System.Reflection;
using System.Text;
using System.Threading.Channels;
using Microsoft.Playwright;
using PlatformPublisher.Common.Models;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouPersonalSessionTests : IDisposable
{
    private const string EntryUrl = "https://kdj.kuaishou.com/home/content/content-management";
    private const string LogoutUrl = "https://kdj.kuaishou.com/rest/infra/n/logout?sid=kuaishou.cebp.skit&followUrl=https%3A%2F%2Fkdj.kuaishou.com%2F";
    private const string SuccessfulList = """{"result":1,"data":{"totalCount":0,"data":[]}}""";
    private const string OldState = """{"cookies":[],"origins":[]}""";
    private const string NewState = """{"cookies":[],"origins":[{"origin":"https://kdj.kuaishou.com","localStorage":[]}]}""";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("kuaishou-session-");
    private string StatePath => Path.Combine(_directory.FullName, "storage-state.json");

    [Theory]
    [InlineData(KuaishouShelfApi.ListUrl, 200, """{"result":109}""")]
    [InlineData(KuaishouShelfApi.ListUrl, 403, SuccessfulList)]
    [InlineData(KuaishouShelfApi.ListUrl, 200, "<html>登录</html>")]
    [InlineData(KuaishouShelfApi.ListUrl, 200, """{"miniSeriesId":42,"data":{"data":[]}}""")]
    [InlineData("https://kdj.kuaishou.com/rest/ad/miniSeries/pc/startup", 200, SuccessfulList)]
    [InlineData("https://example.invalid/rest/ad/miniSeries/product/pc/queryList", 200, SuccessfulList)]
    public async Task ClosingWithoutAConfirmedListKeepsTheOldState(string url, int status, string body)
    {
        await File.WriteAllTextAsync(StatePath, OldState);
        var browser = new LoginBrowser();
        browser.OnOpen = () => browser.Reply(url, status, body);
        browser.CloseAfterFirstPageCheck = true;

        Assert.False(await OpenAsync(browser));
        Assert.False(browser.SnapshotRequested.Task.IsCompleted);
        Assert.Equal(OldState, await File.ReadAllTextAsync(StatePath));
    }

    [Fact]
    public async Task SuccessfulEmptyListAfterLoginRejectionSavesTheNewState()
    {
        await File.WriteAllTextAsync(StatePath, OldState);
        var browser = new LoginBrowser();
        browser.OnOpen = () => browser.Reply(KuaishouShelfApi.ListUrl, 200, """{"result":109}""");

        var login = OpenAsync(browser);
        await browser.PageChecked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(browser.SnapshotRequested.Task.IsCompleted);
        Assert.Equal(OldState, await File.ReadAllTextAsync(StatePath));

        browser.Reply(KuaishouShelfApi.ListUrl + "?pageNum=1", 200, SuccessfulList);
        await browser.SnapshotRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        browser.Close();
        Assert.True(await login);
        Assert.Equal(NewState, await File.ReadAllTextAsync(StatePath));
    }

    [Fact]
    public async Task QueueResumesAsSoonAsVerifiedScanIsSaved()
    {
        var browser = new LoginBrowser();
        browser.OnOpen = () => browser.Reply(KuaishouShelfApi.ListUrl, 200, SuccessfulList);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.True(await KuaishouPersonalSessionService.OpenLoginInContextAsync(
            browser.Page, browser.Context, EntryUrl, StatePath, 5000, timeout.Token,
            (_, _) => Task.FromResult<KuaishouOperatorLoginStatus?>(null), stopAfterSave: true));
        Assert.Equal(NewState, await File.ReadAllTextAsync(StatePath));
    }

    [Fact]
    public async Task ClosingDuringNavigationDoesNotCreateAStateFile()
    {
        var browser = new LoginBrowser();
        browser.OnOpen = () =>
        {
            browser.Close();
            throw new PlaywrightException("页面已关闭");
        };

        Assert.False(await OpenAsync(browser));
        Assert.False(File.Exists(StatePath));
    }

    [Fact]
    public async Task FailureReplacingTheFileDoesNotReportSaved()
    {
        var browser = new LoginBrowser();
        browser.OnOpen = () => browser.Reply(KuaishouShelfApi.ListUrl, 200, SuccessfulList);
        Directory.CreateDirectory(StatePath);

        var failure = await Assert.ThrowsAsync<IOException>(() => OpenAsync(browser));
        Assert.Contains("登录态写入失败", failure.Message);
        Assert.True(Directory.Exists(StatePath));
        Assert.Empty(_directory.EnumerateFiles());
    }

    [Fact]
    public async Task ManualNativeWindowDuringUploadWaitsForCloseAndPreservesQueueSession()
    {
        await File.WriteAllTextAsync(StatePath, OldState);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var browser = new LoginBrowser();
        browser.OnOpen = () => browser.Reply(KuaishouApiSession.Origin + KuaishouNativeDraftClient.ListPath, 200, SuccessfulList);
        var window = KuaishouPersonalSessionService.OpenLoginInContextAsync(
            browser.Page, browser.Context, KuaishouNativeDraftClient.EntryUrl, StatePath, 5000, timeout.Token,
            persist: (_, _, _, _) => throw new InvalidOperationException("不能覆盖队列登录态"),
            browseOnly: () => true);
        await browser.PageChecked.Task.WaitAsync(timeout.Token);
        Assert.False(window.IsCompleted);
        Assert.False(browser.SnapshotRequested.Task.IsCompleted);
        browser.Close();
        Assert.False(await window.WaitAsync(timeout.Token));
        Assert.Equal(OldState, await File.ReadAllTextAsync(StatePath));
    }

    [Fact]
    public async Task CancellationWhileWaitingKeepsTheOldState()
    {
        await File.WriteAllTextAsync(StatePath, OldState);
        using var cancel = new CancellationTokenSource();
        var browser = new LoginBrowser();

        var login = KuaishouPersonalSessionService.OpenLoginInContextAsync(
            browser.Page, browser.Context, EntryUrl, StatePath, 5000, cancel.Token);
        await browser.PageChecked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login);
        Assert.Equal(OldState, await File.ReadAllTextAsync(StatePath));
    }

    [Fact]
    public async Task ValidationWaitsForListSuccessAfterAnInitialRejection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var browser = new LoginBrowser();
        browser.OnOpen = () => browser.Reply(KuaishouShelfApi.ListUrl, 200, """{"result":109}""");

        var validation = KuaishouPersonalSessionService.RequireLoginAsync(
            browser.Page, EntryUrl, 5000, "快手", timeout.Token);
        Assert.False(validation.IsCompleted);

        browser.Reply(KuaishouShelfApi.ListUrl, 200, SuccessfulList);
        await validation;
    }

    [Fact]
    public async Task ValidationReportsInvalidLoginWhenRedirectedToPassport()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var browser = new LoginBrowser();
        browser.OnOpen = () => browser.Navigate("https://passport.kuaishou.com/pc/account/login");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KuaishouPersonalSessionService.RequireLoginAsync(browser.Page, EntryUrl, 5000, "快手", timeout.Token));

        Assert.Contains("登录态无效", failure.Message);
    }

    [Fact]
    public async Task NativePortalSavesTheMatchingAccountBeforeCloseAndAfterAnotherScan()
    {
        const string passport = "https://passport.kuaishou.com/pc/account/login?sid=kdj";
        const string wrongState = """{"cookies":[],"origins":[{"origin":"https://id.kuaishou.com","localStorage":[]}]}""";
        const string renewedState = """{"cookies":[],"origins":[{"origin":"https://kdj.kuaishou.com","localStorage":[{"name":"test","value":"renewed"}]}]}""";
        var nativeList = KuaishouApiSession.Origin + KuaishouNativeDraftClient.ListPath;
        await File.WriteAllTextAsync(StatePath, OldState);
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var browser = new LoginBrowser { Snapshot = wrongState };
        browser.OnOpen = () => browser.Navigate(passport);
        var statuses = Channel.CreateUnbounded<KuaishouOperatorLoginStatus>();
        var login = KuaishouPersonalSessionService.OpenLoginInContextAsync(
            browser.Page, browser.Context, KuaishouNativeDraftClient.EntryUrl, StatePath, 5000, lifetime.Token,
            (state, _) => Task.FromResult<KuaishouOperatorLoginStatus?>(
                state == wrongState ? KuaishouOperatorLoginStatus.AccountMismatch : null),
            new InlineProgress<KuaishouOperatorLoginStatus>(status => statuses.Writer.TryWrite(status)));

        Assert.Equal(KuaishouOperatorLoginStatus.ScanRequired, await statuses.Reader.ReadAsync(lifetime.Token));
        Assert.Equal(KuaishouNativeDraftClient.EntryUrl, browser.OpenedUrl);
        browser.Navigate(KuaishouNativeDraftClient.EntryUrl);
        browser.Reply(KuaishouShelfApi.ListUrl, 200, SuccessfulList);
        Assert.Equal(KuaishouOperatorLoginStatus.OtherPortalOpened, await statuses.Reader.ReadAsync(lifetime.Token));
        Assert.False(browser.SnapshotRequested.Task.IsCompleted);

        browser.Reply(nativeList, 200, SuccessfulList);
        Assert.Equal(KuaishouOperatorLoginStatus.AccountMismatch, await statuses.Reader.ReadAsync(lifetime.Token));
        Assert.Equal(OldState, await File.ReadAllTextAsync(StatePath, lifetime.Token));

        await ScanAsync(NewState);
        await ScanAsync(renewedState);
        Assert.False(login.IsCompleted);
        browser.Close();
        Assert.True(await login);

        async Task ScanAsync(string snapshot)
        {
            browser.Navigate(passport);
            Assert.Equal(KuaishouOperatorLoginStatus.ScanRequired, await statuses.Reader.ReadAsync(lifetime.Token));
            browser.Snapshot = snapshot;
            browser.Navigate(KuaishouNativeDraftClient.EntryUrl);
            browser.Reply(nativeList, 200, SuccessfulList);
            Assert.Equal(KuaishouOperatorLoginStatus.Saved, await statuses.Reader.ReadAsync(lifetime.Token));
            Assert.Equal(snapshot, await File.ReadAllTextAsync(StatePath, lifetime.Token));
        }
    }

    [Fact]
    public async Task OlderBrowserSnapshotCannotReplaceNewerLogin()
    {
        await File.WriteAllTextAsync(StatePath, OldState);
        File.SetLastWriteTimeUtc(StatePath, DateTime.UtcNow.AddMinutes(-2));
        var opened = File.GetLastWriteTimeUtc(StatePath);
        Assert.NotNull(await KuaishouApiSession.SaveBrowserStateAsync(StatePath, NewState, opened, CancellationToken.None));
        Assert.Null(await KuaishouApiSession.SaveBrowserStateAsync(StatePath, OldState, opened, CancellationToken.None));
        Assert.Equal(NewState, await File.ReadAllTextAsync(StatePath));
    }

    [Theory]
    [InlineData(EntryUrl)]
    [InlineData(KuaishouNativeDraftClient.EntryUrl)]
    public async Task ConfirmedLogoutClearsOnlyThisAccountsSnapshotEvenWhenTheWindowCloses(string entryUrl)
    {
        var otherStatePath = Path.Combine(_directory.FullName, "other-account.json");
        await File.WriteAllTextAsync(StatePath, OldState);
        await File.WriteAllTextAsync(otherStatePath, NewState);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var browser = new LoginBrowser();
        var login = KuaishouPersonalSessionService.OpenLoginInContextAsync(
            browser.Page, browser.Context, entryUrl, StatePath, 5000, timeout.Token);
        await browser.PageChecked.Task.WaitAsync(timeout.Token);

        browser.Reply(LogoutUrl, 200, "");
        browser.Close();

        Assert.False(await login);
        Assert.False(File.Exists(StatePath));
        Assert.Equal(NewState, await File.ReadAllTextAsync(otherStatePath, timeout.Token));
    }

    [Fact]
    public async Task ConfirmedLogoutAllowsARescanInTheSameWindow()
    {
        await File.WriteAllTextAsync(StatePath, OldState);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var browser = new LoginBrowser();
        browser.OnOpen = () => browser.Reply(KuaishouShelfApi.ListUrl, 200, SuccessfulList);
        var statuses = Channel.CreateUnbounded<KuaishouOperatorLoginStatus>();
        var login = KuaishouPersonalSessionService.OpenLoginInContextAsync(
            browser.Page, browser.Context, EntryUrl, StatePath, 5000, timeout.Token,
            progress: new InlineProgress<KuaishouOperatorLoginStatus>(status => statuses.Writer.TryWrite(status)));
        Assert.Equal(KuaishouOperatorLoginStatus.Saved, await statuses.Reader.ReadAsync(timeout.Token));

        var oldResponse = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        browser.Reply(KuaishouShelfApi.ListUrl, 200, oldResponse.Task);
        browser.Reply(LogoutUrl, 200, "");

        Assert.Equal(KuaishouOperatorLoginStatus.LoggedOut, await statuses.Reader.ReadAsync(timeout.Token));
        Assert.True(browser.CookiesCleared);
        Assert.False(File.Exists(StatePath));
        oldResponse.SetResult(Encoding.UTF8.GetBytes(SuccessfulList));

        browser.Snapshot = OldState;
        browser.Reply(KuaishouShelfApi.ListUrl, 200, SuccessfulList);
        Assert.Equal(KuaishouOperatorLoginStatus.Saved, await statuses.Reader.ReadAsync(timeout.Token));
        browser.Close();

        Assert.True(await login);
        Assert.Equal(OldState, await File.ReadAllTextAsync(StatePath, timeout.Token));
    }

    [Theory]
    [InlineData(LogoutUrl, 500)]
    [InlineData("https://example.invalid/rest/infra/n/logout?sid=kuaishou.cebp.skit", 200)]
    [InlineData("https://kdj.kuaishou.com/rest/infra/n/logout?sid=other", 200)]
    public async Task FailedOrUnrelatedLogoutResponsesKeepTheSnapshot(string url, int status)
    {
        await File.WriteAllTextAsync(StatePath, OldState);
        var browser = new LoginBrowser
        {
            CloseAfterFirstPageCheck = true,
        };
        browser.OnOpen = () => browser.Reply(url, status, "");

        Assert.False(await OpenAsync(browser));
        Assert.Equal(OldState, await File.ReadAllTextAsync(StatePath));
        Assert.False(browser.CookiesCleared);
    }

    [Fact]
    public async Task LoggingOutOfAnOlderWindowKeepsTheNewerSnapshot()
    {
        await File.WriteAllTextAsync(StatePath, OldState);
        File.SetLastWriteTimeUtc(StatePath, DateTime.UtcNow.AddMinutes(-2));
        var opened = File.GetLastWriteTimeUtc(StatePath);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var browser = new LoginBrowser();
        var statuses = Channel.CreateUnbounded<KuaishouOperatorLoginStatus>();
        var login = KuaishouPersonalSessionService.OpenLoginInContextAsync(
            browser.Page, browser.Context, EntryUrl, StatePath, 5000, timeout.Token,
            progress: new InlineProgress<KuaishouOperatorLoginStatus>(status => statuses.Writer.TryWrite(status)));
        await browser.PageChecked.Task.WaitAsync(timeout.Token);
        Assert.NotNull(await KuaishouApiSession.SaveBrowserStateAsync(StatePath, NewState, opened, timeout.Token));

        browser.Reply(LogoutUrl, 200, "");

        Assert.Equal(KuaishouOperatorLoginStatus.LogoutNewerStateKept, await statuses.Reader.ReadAsync(timeout.Token));
        browser.Close();
        Assert.False(await login);
        Assert.Equal(NewState, await File.ReadAllTextAsync(StatePath, timeout.Token));
    }

    [Fact]
    public async Task LoginRedirectInAnOlderWindowCannotOverwriteAnImport()
    {
        await File.WriteAllTextAsync(StatePath, OldState);
        File.SetLastWriteTimeUtc(StatePath, DateTime.UtcNow.AddMinutes(-2));
        var opened = File.GetLastWriteTimeUtc(StatePath);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var browser = new LoginBrowser { Snapshot = OldState };
        var statuses = Channel.CreateUnbounded<KuaishouOperatorLoginStatus>();
        var login = KuaishouPersonalSessionService.OpenLoginInContextAsync(
            browser.Page, browser.Context, EntryUrl, StatePath, 5000, timeout.Token,
            progress: new InlineProgress<KuaishouOperatorLoginStatus>(status => statuses.Writer.TryWrite(status)));
        await browser.PageChecked.Task.WaitAsync(timeout.Token);
        Assert.NotNull(await KuaishouApiSession.SaveBrowserStateAsync(StatePath, NewState, opened, timeout.Token));

        browser.Navigate("https://passport.kuaishou.com/pc/account/login");
        Assert.Equal(KuaishouOperatorLoginStatus.ScanRequired, await statuses.Reader.ReadAsync(timeout.Token));
        browser.Navigate(EntryUrl);
        browser.Reply(KuaishouShelfApi.ListUrl, 200, SuccessfulList);

        Assert.Equal(KuaishouOperatorLoginStatus.NewerStateKept, await statuses.Reader.ReadAsync(timeout.Token));
        browser.Close();
        Assert.False(await login);
        Assert.Equal(NewState, await File.ReadAllTextAsync(StatePath, timeout.Token));
    }

    [Theory]
    [InlineData(PublishPlatform.KuaishouEnterpriseRevenue)]
    [InlineData(PublishPlatform.KuaishouPersonalRevenue)]
    public async Task ConfirmedBrowserLoginPersistsAccountIdentityBeforeWindowCloses(PublishPlatform platform)
    {
        var job = new PublishJob
        {
            AccountId = _directory.Name, Platform = platform, AccountName = "测试剧场",
            ConfigPath = Path.Combine(_directory.FullName, "config.json"),
        };
        var browser = new LoginBrowser();
        browser.OnOpen = () => browser.Reply(KuaishouShelfApi.ListUrl, 200, SuccessfulList);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var statuses = Channel.CreateUnbounded<KuaishouOperatorLoginStatus>();
        var login = KuaishouPersonalSessionService.OpenLoginInContextAsync(
            browser.Page, browser.Context, EntryUrl, StatePath, 5000, timeout.Token,
            progress: new InlineProgress<KuaishouOperatorLoginStatus>(status => statuses.Writer.TryWrite(status)),
            bindIdentity: ct => KuaishouPersonalConfig.BindIdentityAsync(job, new("42", "测试剧场"), ct));

        Assert.Equal(KuaishouOperatorLoginStatus.Saved, await statuses.Reader.ReadAsync(timeout.Token));
        var stored = KuaishouPersonalConfig.ReadPortableConfigSource(job);
        Assert.Equal("42", stored.KuaishouId);
        Assert.Equal("42", stored.AdvertiserId);
        Assert.Equal("测试剧场", stored.KuaishouNickname);
        browser.Close();
        Assert.True(await login);
    }

    [Fact]
    public void OperatorIdentityUsesConfiguredUserIdBeforeNickname()
    {
        var remote = KuaishouOperatorIdentity.Parse("""{"result":1,"data":{"userId":123,"name":"已改昵称"}}""");
        Assert.NotNull(remote);
        Assert.True(remote.Matches(new("123", "原昵称")));
        Assert.False(remote.Matches(new("456", "已改昵称")));
        Assert.True(remote.Matches(new("", "已改昵称")));
        Assert.False(remote.Matches(new("", "")));
    }

    private async Task<bool> OpenAsync(LoginBrowser browser)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await KuaishouPersonalSessionService.OpenLoginInContextAsync(
            browser.Page, browser.Context, EntryUrl, StatePath, 5000, timeout.Token);
    }

    [Fact]
    public async Task NativeLoginRetriesWithFreshSnapshotWithoutAnotherListResponse()
    {
        var browser = new LoginBrowser { Snapshot = OldState };
        browser.OnOpen = () => browser.Reply(KuaishouApiSession.Origin + KuaishouNativeDraftClient.ListPath, 200, SuccessfulList);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var attempts = 0;
        var statuses = new List<KuaishouOperatorLoginStatus>();
        var saved = await KuaishouPersonalSessionService.OpenLoginInContextAsync(
            browser.Page, browser.Context, KuaishouNativeDraftClient.EntryUrl, StatePath, 5000, timeout.Token,
            (state, _) =>
            {
                if (++attempts == 1)
                {
                    Assert.Equal(OldState, state);
                    browser.Snapshot = NewState;
                    throw new HttpRequestException();
                }
                Assert.Equal(NewState, state);
                return Task.FromResult<KuaishouOperatorLoginStatus?>(null);
            }, new InlineProgress<KuaishouOperatorLoginStatus>(status =>
            {
                statuses.Add(status);
                if (status == KuaishouOperatorLoginStatus.Saved) browser.Close();
            }));

        Assert.True(saved);
        Assert.Equal(2, attempts);
        Assert.Equal(new[] { KuaishouOperatorLoginStatus.RetryingVerification, KuaishouOperatorLoginStatus.Saved }, statuses);
        Assert.Equal(NewState, await File.ReadAllTextAsync(StatePath));
    }

    [Theory]
    [InlineData(false, "2", "42")]
    [InlineData(true, "2", null)]
    [InlineData(false, "1", null)]
    public async Task BrowserVerificationRequiresStableCookiesAndMatchingEdition(bool changed, string edition, string? expected)
    {
        const string state = """{"cookies":[{"name":"test","value":"abc","domain":".kuaishou.com"}],"origins":[]}""";
        var browser = new LoginBrowser { Snapshot = changed ? OldState : state };
        browser.Evaluate = url => url == KuaishouApiSession.OperatorIdentityUrl
            ? """{"result":1,"data":{"userId":42,"name":"剧场"}}"""
            : $$"""{"result":1,"data":{"settleType":"{{edition}}" } }""";
        var identity = await KuaishouPersonalSessionService.ReadLoginIdentityAsync(browser.Context, state,
            KuaishouNativeDraftClient.EntryUrl, CancellationToken.None, PublishPlatform.KuaishouPersonalRevenue);
        Assert.Equal(expected, identity?.UserId);
    }

    [Theory]
    [InlineData("", "", false, false, true)]
    [InlineData("手填备注", "", false, false, true)]
    [InlineData("旧昵称", "42", false, false, true)]
    [InlineData("真实昵称", "43", false, false, false)]
    [InlineData("手填备注", "", true, false, false)]
    [InlineData("手填备注", "", false, true, false)]
    public async Task OnlyManualFirstScanCanBindWithoutMatchingNickname(string nickname, string uid,
        bool queue, bool existingSession, bool shouldSave)
    {
        var job = new PublishJob
        {
            AccountId = _directory.Name, Platform = PublishPlatform.KuaishouPersonalRevenue,
            AccountName = "快手账号12", ConfigPath = Path.Combine(_directory.FullName, "config.json"),
        };
        var config = new KuaishouPersonalConfig { AuthStatePath = StatePath, KuaishouNickname = nickname, KuaishouId = uid };
        await File.WriteAllTextAsync(job.ConfigPath, System.Text.Json.JsonSerializer.Serialize(config));
        if (existingSession) await File.WriteAllTextAsync(StatePath, OldState);
        var browser = new LoginBrowser
        {
            Snapshot = """{"cookies":[{"name":"demo","value":"abc","domain":".kuaishou.com"}],"origins":[]}""",
            Evaluate = url => url == KuaishouApiSession.OperatorIdentityUrl
                ? """{"result":1,"data":{"userId":42,"name":"真实昵称"}}"""
                : """{"result":1,"data":{"settleType":2}}""",
        };
        browser.OnOpen = () => browser.Reply(KuaishouApiSession.Origin + KuaishouNativeDraftClient.ListPath, 200, SuccessfulList);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var statuses = new List<KuaishouOperatorLoginStatus>();
        var saved = await KuaishouPersonalSessionService.VerifyAndSaveLoginAsync(job, config, browser.Page,
            browser.Context, KuaishouNativeDraftClient.EntryUrl, 5000, File.GetLastWriteTimeUtc(StatePath), timeout.Token,
            new InlineProgress<KuaishouOperatorLoginStatus>(status => { statuses.Add(status); browser.Close(); }),
            stopAfterSave: queue);
        Assert.Equal(shouldSave, saved);
        Assert.Equal(shouldSave ? KuaishouOperatorLoginStatus.Saved : KuaishouOperatorLoginStatus.AccountMismatch,
            Assert.Single(statuses));
        var stored = KuaishouPersonalConfig.ReadPortableConfigSource(job);
        Assert.Equal(shouldSave ? "42" : uid, stored.KuaishouId);
        Assert.Equal(shouldSave && uid == "" ? "真实昵称" : nickname, stored.KuaishouNickname);
        if (shouldSave || existingSession)
            Assert.Equal(shouldSave ? browser.Snapshot : OldState, await File.ReadAllTextAsync(StatePath));
        else
            Assert.False(File.Exists(StatePath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InteractiveScanFinishesAfterWindowClosesWithoutWritingToSource(bool redirect)
    {
        await File.WriteAllTextAsync(StatePath, OldState);
        var browser = new LoginBrowser();
        browser.OnOpen = () => browser.Reply(KuaishouShelfApi.ListUrl, 200, SuccessfulList);
        var attempts = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var saved = await KuaishouPersonalSessionService.OpenLoginInContextAsync(
            browser.Page, browser.Context, EntryUrl, StatePath, 5000, timeout.Token,
            (state, _) =>
            {
                browser.Close();
                Assert.Equal(NewState, state);
                return Task.FromResult<KuaishouOperatorLoginStatus?>(++attempts == 1
                    ? KuaishouOperatorLoginStatus.AccountUnverified : null);
            }, persist: (state, stamp, valid, ct) =>
            {
                Assert.True(valid());
                Assert.Equal(NewState, state);
                return Task.FromResult<(DateTime?, bool)>((redirect ? DateTime.UtcNow : null, redirect));
            });
        Assert.Equal(redirect, saved);
        Assert.Equal(2, attempts);
        Assert.Equal(OldState, await File.ReadAllTextAsync(StatePath));
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class LoginBrowser
    {
        private EventHandler<IResponse>? _response;
        private EventHandler<IFrame>? _frameNavigated;
        private volatile string _url = EntryUrl;
        private volatile bool _closed;
        private int _pageChecks;

        public IPage Page { get; }
        public IBrowserContext Context { get; }
        public Func<string, string>? Evaluate { get; set; }
        public Action? OnOpen { get; set; }
        public string? OpenedUrl { get; private set; }
        public string Snapshot { get; set; } = NewState;
        public bool CloseAfterFirstPageCheck { get; set; }
        public TaskCompletionSource PageChecked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SnapshotRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CookiesCleared { get; private set; }

        public LoginBrowser()
        {
            Page = Create<IPage>(InvokePage);
            Context = Create<IBrowserContext>((method, args) => method switch
            {
                "add_Response" => _response += (EventHandler<IResponse>)args![0]!,
                "remove_Response" => _response -= (EventHandler<IResponse>)args![0]!,
                "get_Pages" => ReadPages(),
                nameof(IBrowserContext.ClearCookiesAsync) => ClearCookies(),
                nameof(IBrowserContext.StorageStateAsync) => CaptureSnapshot(),
                _ => throw new NotSupportedException(method)
            });
        }

        public void Close() => _closed = true;

        public void Reply(string url, int status, string body) =>
            Reply(url, status, Task.FromResult(Encoding.UTF8.GetBytes(body)));

        public void Reply(string url, int status, Task<byte[]> body) => _response?.Invoke(Page,
            Create<IResponse>((method, _) => method switch
            {
                "get_Ok" => status is >= 200 and < 300,
                "get_Status" => status,
                "get_Url" => url,
                nameof(IResponse.BodyAsync) => body,
                _ => throw new NotSupportedException(method)
            }));

        public void Navigate(string url)
        {
            _url = url;
            _frameNavigated?.Invoke(Page, Create<IFrame>((method, _) => method switch
            {
                "get_Url" => url,
                "get_ParentFrame" => null,
                _ => throw new NotSupportedException(method)
            }));
        }

        private object? InvokePage(string method, object?[] args)
        {
            switch (method)
            {
                case "add_Response":
                    _response += (EventHandler<IResponse>)args[0]!;
                    return null;
                case "remove_Response":
                    _response -= (EventHandler<IResponse>)args[0]!;
                    return null;
                case "add_FrameNavigated":
                    _frameNavigated += (EventHandler<IFrame>)args[0]!;
                    return null;
                case "remove_FrameNavigated":
                    _frameNavigated -= (EventHandler<IFrame>)args[0]!;
                    return null;
                case "get_Url":
                    return _url;
                case "get_IsClosed":
                    return _closed;
                case nameof(IPage.EvaluateAsync):
                    return Task.FromResult(Evaluate!((string)args[1]!));
                case nameof(IPage.GotoAsync):
                    OpenedUrl = (string?)args[0];
                    OnOpen?.Invoke();
                    return Task.FromResult<IResponse?>(null);
                case nameof(IPage.BringToFrontAsync):
                    return Task.CompletedTask;
                default:
                    throw new NotSupportedException(method);
            }
        }

        private IReadOnlyList<IPage> ReadPages()
        {
            var closed = _closed || (CloseAfterFirstPageCheck && ++_pageChecks > 1);
            PageChecked.TrySetResult();
            return closed ? [] : [Page];
        }

        private Task<string> CaptureSnapshot()
        {
            SnapshotRequested.TrySetResult();
            return Task.FromResult(Snapshot);
        }

        private Task ClearCookies()
        {
            CookiesCleared = true;
            return Task.CompletedTask;
        }

        private static T Create<T>(Func<string, object?[], object?> invoke) where T : class
        {
            var proxy = DispatchProxy.Create<T, PlaywrightProxy>();
            ((PlaywrightProxy)(object)proxy).Call = invoke;
            return proxy;
        }
    }

    public class PlaywrightProxy : DispatchProxy
    {
        public Func<string, object?[], object?> Call { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            Call(targetMethod!.Name, args ?? []);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
