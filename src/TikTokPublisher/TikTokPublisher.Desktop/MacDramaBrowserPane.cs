using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform;
using Avalonia.Threading;
using TikTokPublisher.Core.Models;
using TikTokPublisher.Core.Services;

namespace TikTokPublisher.Desktop;

internal sealed class MacDramaBrowserPane : ContentControl
{
    private sealed record Session(string AccountId, string Url, string AuthFile, DateTime AuthVersion,
        TikTokProxyHelper.ProxyConfig? Proxy);
    private Session? _session;

    public MacDramaBrowserPane()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
    }

    public void Reset()
    {
        _session = null;
        Content = null;
    }

    public void ShowAccount(TikTokAccountProfile? account)
    {
        if (account is null)
        {
            Reset();
            ShowMessage("请先在左侧选择账号。", null);
            return;
        }
        try
        {
            var path = EmbeddedBrowserLoginHelper.ResolveAuthPath(account);
            if (!File.Exists(path)) path = AppPaths.DefaultStorageStatePath(account.Id);
            var proxy = TikTokProxyHelper.BuildFromAccount(account);
            if (account.TiktokProxyEnabled && proxy is null)
                throw new InvalidOperationException("账号已启用代理，请补全代理地址。");
            var next = new Session(account.Id, EmbeddedBrowserLoginHelper.ResolveHomeUrl(account),
                path, File.GetLastWriteTimeUtc(path), proxy);
            if (_session == next) return;
            _session = next;
            Content = new Host(next, message =>
            {
                if (_session == next) Failed(account, message);
            });
        }
        catch (Exception ex) { Failed(account, ex.Message); }
    }

    private void Failed(TikTokAccountProfile account, string message)
    {
        Reset();
        ShowMessage(message, () => ShowAccount(account));
    }

    private void ShowMessage(string message, Action? retry)
    {
        var panel = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        if (retry is not null)
        {
            var button = new Button { Content = "重试" };
            button.Click += (_, _) => retry();
            panel.Children.Add(button);
        }
        Content = panel;
    }

    private sealed class Host(Session session, Action<string> failed) : NativeControlHost
    {
        private nint _view;

        protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
        {
            try
            {
                _view = tt_browser_create(session.Url, session.AuthFile, session.Proxy?.Server,
                    session.Proxy?.Username, session.Proxy?.Password);
                if (_view == 0) throw new InvalidOperationException("macOS 内置浏览器初始化失败。");
                return new PlatformHandle(_view, "NSView");
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() => failed(ex.Message));
                return base.CreateNativeControlCore(parent);
            }
        }

        protected override void DestroyNativeControlCore(IPlatformHandle control)
        {
            if (_view != 0 && control.Handle == _view)
            {
                tt_browser_release(_view);
                _view = 0;
            }
            else base.DestroyNativeControlCore(control);
        }

        [DllImport("libTikTokWebView.dylib", CharSet = CharSet.Ansi)]
        private static extern nint tt_browser_create(string url, string authFile, string? proxy,
            string? user, string? password);
        [DllImport("libTikTokWebView.dylib")]
        private static extern void tt_browser_release(nint view);
    }
}
