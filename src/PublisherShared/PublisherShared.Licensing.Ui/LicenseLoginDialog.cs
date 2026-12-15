using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PublisherShared.Licensing;

namespace PublisherShared.Licensing.Ui;

public sealed record LicenseLoginDialogResult(
    string ServerUrl,
    string Account,
    string Password,
    LicenseState State,
    string LicenseCode = "");

public sealed class LicenseLoginDialog : Window
{
    private readonly TextBox? _serverUrlBox;
    private readonly TextBox _accountBox;
    private readonly TextBox _passwordBox;
    private readonly TextBox? _licenseCodeBox;
    private readonly TextBlock _statusText;
    private readonly Button _loginButton;
    private readonly Button _cancelButton;
    private readonly Button _revealPasswordButton;
    private readonly Dictionary<TextBox, TextBlock> _fieldErrors = new();
    private bool _busy;
    private Func<LicenseState, bool>? _saveImmediately;
    private LicenseLoginDialogResult? _result;

    private LicenseLoginDialog(
        string serverUrl,
        string account,
        string password,
        string message,
        bool requireLicenseCode = false,
        string licenseCode = "",
        bool showServerSettings = true)
    {
        Title = "软件授权登录";
        Width = 460;
        MaxHeight = 620;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#F1F5F9"));
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;

        var card = new StackPanel { Spacing = 14 };
        card.Children.Add(new TextBlock
        {
            Text = Title,
            FontSize = 25,
            FontWeight = FontWeight.SemiBold,
        });
        card.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(message) ? "登录后将在本机保存授权状态。" : message,
            Foreground = Brushes.SlateGray,
            TextWrapping = TextWrapping.Wrap,
        });

        _accountBox = new TextBox { Text = account, Watermark = "用户名 / 邮箱" };
        card.Children.Add(BuildField("账号", _accountBox));
        _passwordBox = new TextBox { Text = password, PasswordChar = '●', Watermark = "请输入密码" };
        _revealPasswordButton = new Button
        {
            Content = "显示",
            Background = new SolidColorBrush(Color.Parse("#EDF3F9")),
            Foreground = new SolidColorBrush(Color.Parse("#23415D")),
            VerticalAlignment = VerticalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(_revealPasswordButton, "显示密码");
        _revealPasswordButton.Click += (_, _) =>
        {
            _passwordBox.RevealPassword = !_passwordBox.RevealPassword;
            _revealPasswordButton.Content = _passwordBox.RevealPassword ? "隐藏" : "显示";
            AutomationProperties.SetName(_revealPasswordButton, _passwordBox.RevealPassword ? "隐藏密码" : "显示密码");
        };
        var passwordRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        passwordRow.Children.Add(_passwordBox);
        Grid.SetColumn(_revealPasswordButton, 1);
        passwordRow.Children.Add(_revealPasswordButton);
        card.Children.Add(BuildField("密码", _passwordBox, passwordRow));

        if (requireLicenseCode)
        {
            _licenseCodeBox = new TextBox { Text = licenseCode, Watermark = "请输入授权码" };
            card.Children.Add(BuildField("授权码", _licenseCodeBox));
        }
        if (showServerSettings)
        {
            var initialAddress = string.IsNullOrWhiteSpace(serverUrl) ? LicenseServerTrust.ProductionOrigin : serverUrl;
            _serverUrlBox = new TextBox { Text = initialAddress, Watermark = "https://服务器地址" };
            if (!LicenseServerTrust.IsTrustedOrigin(initialAddress))
                _passwordBox.Clear();
            _serverUrlBox.PropertyChanged += (_, args) =>
            {
                if (args.Property != TextBox.TextProperty) return;
                _passwordBox.Clear();
                _licenseCodeBox?.Clear();
            };
            card.Children.Add(BuildField("服务器地址", _serverUrlBox));
        }

        _statusText = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        card.Children.Add(_statusText);
        _loginButton = new Button
        {
            Content = "登录",
            Classes = { "primaryAction" },
            Background = new SolidColorBrush(Color.Parse("#0873C5")),
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            MinHeight = 42,
            IsDefault = true,
        };
        _cancelButton = new Button
        {
            Content = "取消",
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = Brushes.SlateGray,
        };
        _loginButton.Click += async (_, _) => await LoginAsync();
        _cancelButton.Click += (_, _) => CancelLogin();
        card.Children.Add(_loginButton);
        card.Children.Add(_cancelButton);

        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = new Border
            {
                Margin = new Thickness(24),
                MaxWidth = 400,
                VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(24),
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.Parse("#DDE5EF")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                Child = card,
            },
        };

        Closing += (_, args) => { if (_saveImmediately != null && _busy && _result is null) args.Cancel = true; };
        Opened += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_accountBox.Text))
                _accountBox.Focus();
            else if (string.IsNullOrEmpty(_passwordBox.Text))
                _passwordBox.Focus();
            else if (_licenseCodeBox is not null && string.IsNullOrWhiteSpace(_licenseCodeBox.Text))
                _licenseCodeBox.Focus();
            else
                _loginButton.Focus();
        };
    }

    public static Task<LicenseLoginDialogResult?> ShowAsync(
        Window? owner,
        string serverUrl,
        string account,
        string password,
        string message = "",
        bool showServerSettings = true,
        Func<LicenseState, bool>? saveImmediately = null)
    {
        if (owner is null && saveImmediately != null) throw new ArgumentNullException(nameof(owner));
        if (owner is null)
            return ShowStandaloneAsync(serverUrl, account, password, message, showServerSettings: showServerSettings);

        var dialog = new LicenseLoginDialog(serverUrl, account, password, message, showServerSettings: showServerSettings) { Icon = owner.Icon, _saveImmediately = saveImmediately };
        return dialog.ShowDialog<LicenseLoginDialogResult?>(owner);
    }

    public static Task<LicenseLoginDialogResult?> ShowStandaloneAsync(
        string serverUrl,
        string account,
        string password,
        string message = "",
        bool requireLicenseCode = false,
        string licenseCode = "",
        bool showServerSettings = true)
    {
        var dialog = new LicenseLoginDialog(serverUrl, account, password, message, requireLicenseCode, licenseCode, showServerSettings)
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
        };

        var tcs = new TaskCompletionSource<LicenseLoginDialogResult?>();
        dialog.Closed += (_, _) => tcs.TrySetResult(dialog._result);
        dialog.Show();
        return tcs.Task;
    }

    private async Task LoginAsync()
    {
        if (_busy)
            return;
        foreach (var error in _fieldErrors.Values)
            error.IsVisible = false;
        _statusText.IsVisible = false;
        var serverUrl = LicenseServerTrust.ProductionOrigin;
        var account = (_accountBox.Text ?? "").Trim();
        var password = _passwordBox.Text ?? "";
        var licenseCode = (_licenseCodeBox?.Text ?? "").Trim();

        if (_serverUrlBox is not null && !LicenseServerTrust.TryNormalizeServer(_serverUrlBox.Text, out serverUrl))
        {
            ShowFieldError(_serverUrlBox, "请填写 HTTPS 地址，可带端口，例如 https://example.com:8443");
            return;
        }
        if (_licenseCodeBox is not null && _serverUrlBox is not null && !LicenseServerTrust.IsTrustedOrigin(serverUrl))
        {
            ShowFieldError(_serverUrlBox, LicenseServerTrust.InvalidServerMessage);
            return;
        }
        if (account.Length == 0) { ShowFieldError(_accountBox, "请输入账号。"); return; }
        if (password.Length == 0) { ShowFieldError(_passwordBox, "请输入密码。"); return; }
        if (_licenseCodeBox is not null && licenseCode.Length == 0)
        {
            ShowFieldError(_licenseCodeBox, "请输入授权码。");
            return;
        }

        SetBusy(true);
        _statusText.Foreground = Brushes.SlateGray;
        _statusText.Text = "正在登录并校验授权…";
        _statusText.IsVisible = true;
        try
        {
            var state = _licenseCodeBox is null
                ? await LicenseAuthService.LoginAtSelectedServerAsync(serverUrl, account, password, saveImmediately: _saveImmediately)
                : await LicenseAuthService.LoginWithLicenseCodeAsync(serverUrl, account, password, licenseCode);
            _result = new LicenseLoginDialogResult(serverUrl, account, password, state, licenseCode);
            Close(_result);
        }
        catch (Exception ex)
        {
            _statusText.Foreground = Brushes.Firebrick;
            _statusText.Text = _serverUrlBox is not null ? ex.Message : ex switch
            {
                LicenseNetworkException => "联网失败，请检查网络后再试。",
                LicenseRejectedException when !ex.Message.Contains("://", StringComparison.Ordinal) &&
                    !ex.Message.Contains("服务器", StringComparison.Ordinal) => ex.Message,
                _ => "授权登录失败，请检查账号和密码后重试。",
            };
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _loginButton.Content = busy ? "正在登录…" : "登录";
        _loginButton.IsEnabled = !busy;
        _revealPasswordButton.IsEnabled = !busy;
        _cancelButton.IsEnabled = !busy;
        if (_serverUrlBox is not null)
            _serverUrlBox.IsEnabled = !busy;
        _accountBox.IsEnabled = !busy;
        _passwordBox.IsEnabled = !busy;
        if (_licenseCodeBox is not null)
            _licenseCodeBox.IsEnabled = !busy;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_busy)
        {
            e.Handled = true;
            CancelLogin();
            return;
        }
        base.OnKeyDown(e);
    }

    private void CancelLogin()
    {
        if (!_busy)
            Close(null);
    }

    private StackPanel BuildField(string title, TextBox box, Control? input = null)
    {
        AutomationProperties.SetName(box, title);
        box.MinHeight = 40;
        var error = new TextBlock
        {
            Foreground = Brushes.Firebrick,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
        };
        _fieldErrors.Add(box, error);
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
                error.IsVisible = false;
        };
        return new StackPanel
        {
            Spacing = 5,
            Children =
            {
                new TextBlock { Text = title, FontWeight = FontWeight.SemiBold },
                input ?? box,
                error,
            },
        };
    }

    private void ShowFieldError(TextBox box, string message)
    {
        var error = _fieldErrors[box];
        error.Text = message;
        error.IsVisible = true;
        if (!box.Focus())
            Dispatcher.UIThread.Post(() =>
            {
                if (error.IsEffectivelyVisible)
                    box.Focus();
            }, DispatcherPriority.Loaded);
    }
}
