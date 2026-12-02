using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Layout;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.ViewModels;
using TikTokPublisher.Ui.Views;
using TikTokPublisher.Ui.Controls;

namespace TikTokPublisher.Desktop.Views;

public partial class MainWindow
{
    private Window? _ledgerEnterpriseReview;

    private void ShowLedgerEnterpriseReview(TikTokLedgerOpenAccount account)
    {
        if (_exitPending || _ledgerEnterpriseReview is not null || account.EnterpriseAccountId is not { } id ||
            string.IsNullOrWhiteSpace(account.EnterpriseOperatorId) || string.IsNullOrWhiteSpace(account.PlatformAccountId) ||
            !Uri.TryCreate(XingeRuntimeConnection.ReadSoftwareSession()?.BaseUrl, UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps)
            return;

        var reviewUri = new Uri(origin, $"/short/tiktok?desktopEnterprise={id:D}" +
            $"&operator={Uri.EscapeDataString(account.EnterpriseOperatorId)}" +
            $"&platformAccount={Uri.EscapeDataString(account.PlatformAccountId)}");
        var browser = new WebView2Host
        {
            UserDataFolder = Path.Combine(AppPaths.DataRoot, "xinge-enterprise-review"),
            RestrictedOrigin = origin,
        };
        browser.SetRenderedVisible(true);
        var status = new TextBlock { Margin = new Avalonia.Thickness(12, 6), TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var layout = new DockPanel { Children = { status, browser } };
        DockPanel.SetDock(status, Dock.Top);
        var dialog = new Window
        {
            Title = "TikTok 企业认证",
            Width = 1080,
            Height = 820,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = layout,
        };
        _ledgerEnterpriseReview = dialog;
        dialog.Opened += (_, _) => browser.Navigate(reviewUri.AbsoluteUri);
        dialog.Closed += (_, _) =>
        {
            browser.CloseBrowser();
            _ledgerEnterpriseReview = null;
        };
        browser.RuntimeMissing += () => status.Text = "请安装 Edge WebView2 Runtime 后重新打开认证。";
        browser.ProcessFailed += _ => status.Text = "认证窗口已中断，请关闭后从台账重新打开。";
        browser.PageMessage += (source, message) =>
        {
            if (source.Equals(reviewUri) && message == "open-official-enterprise")
                dialog.Close();
        };
        _ = dialog.ShowDialog(this);
    }

    internal async Task OpenFromLedgerAsync(Guid ticket, CancellationToken stop)
    {
        if (_exitPending)
            return;
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        if (ticket == Guid.Empty)
            return;

        try
        {
            _viewModel.StatusMessage = "正在读取台账账号";
            var source = await TikTokLedgerOpenClient.RedeemAsync(ticket, stop);
            stop.ThrowIfCancellationRequested();
            if (!IsModuleAllowed("queue"))
                throw new InvalidOperationException("当前用户无客户端 TikTok 功能权限。");

            var matches = _viewModel.FindLedgerAccounts(source.Email);
            var account = matches.Count > 1 ? await ChooseLedgerAccountAsync(matches) : matches.SingleOrDefault();
            if (matches.Count > 1 && account is null)
                return;

            var opened = false;
            await NavigateAsync("queue", "browser", () =>
            {
                stop.ThrowIfCancellationRequested();
                var latestMatches = _viewModel.FindLedgerAccounts(source.Email);
                if ((account is not null && !latestMatches.Contains(account)) ||
                    (account is null && latestMatches.Count > 1))
                    throw new InvalidOperationException("本地 TikTok 账号列表已变化，请从台账重新打开。");
                account ??= latestMatches.SingleOrDefault() ?? _viewModel.ImportLedgerAccount(source);
                _viewModel.FillLedgerLoginPassword(account, source);
                _viewModel.SelectedAccount = account;
                opened = true;
            });
            if (opened && account is not null)
            {
                _browserHost.OpenLedgerEnterprise(account, source with { Password = null }, stop);
                _viewModel.StatusMessage = $"已打开「{account.DisplayName}」的账号浏览器";
            }
            else
            {
                _viewModel.StatusMessage = "未切换 TikTok 账号，可从台账重新打开";
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (InvalidOperationException ex)
        {
            await ReportLedgerOpenErrorAsync(ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or
                                   ArgumentException or JsonException or OperationCanceledException)
        {
            await ReportLedgerOpenErrorAsync("读取或保存台账账号失败，请检查网络和本地账号存储后，从台账重新打开。");
        }
    }

    private Task ReportLedgerOpenErrorAsync(string message)
    {
        _viewModel.StatusMessage = message;
        return InfoDialog.ShowAsync(this, message, "打开 TikTok", width: 440, height: 180);
    }

    private Task<AccountItemViewModel?> ChooseLedgerAccountAsync(IReadOnlyList<AccountItemViewModel> accounts)
    {
        var choices = new ComboBox
        {
            ItemsSource = accounts.Select(account => $"{account.DisplayName}（{account.Id}）").ToArray(),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var confirm = new Button { Content = "打开选中账号", IsEnabled = false };
        var cancel = new Button { Content = "取消" };
        var dialog = new Window
        {
            Title = "选择已有 TikTok 账号",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(20),
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = "本地有多个账号使用此 TikTok 用户名，请选择要打开的账号。",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    },
                    choices,
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, confirm } },
                },
            },
        };
        choices.SelectionChanged += (_, _) => confirm.IsEnabled = choices.SelectedIndex >= 0;
        cancel.Click += (_, _) => dialog.Close();
        confirm.Click += (_, _) => dialog.Close(accounts[choices.SelectedIndex]);
        return dialog.ShowDialog<AccountItemViewModel?>(this);
    }
}
