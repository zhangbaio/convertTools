using System.Reflection;
using System.Text;
using Microsoft.Playwright;
using PlatformPublisher.Kuaishou.Publishing;
using Xunit;

namespace PlatformPublisher.Kuaishou.Tests;

public sealed class KuaishouPersonalSessionTests : IDisposable
{
    private const string EntryUrl = "https://kdj.kuaishou.com/home/content/content-management";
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

    private async Task<bool> OpenAsync(LoginBrowser browser)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await KuaishouPersonalSessionService.OpenLoginInContextAsync(
            browser.Page, browser.Context, EntryUrl, StatePath, 5000, timeout.Token);
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class LoginBrowser
    {
        private EventHandler<IResponse>? _response;
        private EventHandler<IFrame>? _frameNavigated;
        private string _url = EntryUrl;
        private volatile bool _closed;
        private int _pageChecks;

        public IPage Page { get; }
        public IBrowserContext Context { get; }
        public Action? OnOpen { get; set; }
        public bool CloseAfterFirstPageCheck { get; set; }
        public TaskCompletionSource PageChecked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SnapshotRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LoginBrowser()
        {
            Page = Create<IPage>(InvokePage);
            Context = Create<IBrowserContext>((method, args) => method switch
            {
                "add_Response" => _response += (EventHandler<IResponse>)args![0]!,
                "remove_Response" => _response -= (EventHandler<IResponse>)args![0]!,
                "get_Pages" => ReadPages(),
                nameof(IBrowserContext.StorageStateAsync) => CaptureSnapshot(),
                _ => throw new NotSupportedException(method)
            });
        }

        public void Close() => _closed = true;

        public void Reply(string url, int status, string body) => _response?.Invoke(Page,
            Create<IResponse>((method, _) => method switch
            {
                "get_Ok" => status is >= 200 and < 300,
                "get_Url" => url,
                nameof(IResponse.BodyAsync) => Task.FromResult(Encoding.UTF8.GetBytes(body)),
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
                case nameof(IPage.GotoAsync):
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
            return Task.FromResult(NewState);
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
}
