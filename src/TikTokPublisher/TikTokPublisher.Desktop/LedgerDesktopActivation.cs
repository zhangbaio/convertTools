using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32;
using Velopack;

namespace TikTokPublisher.Desktop;

[SupportedOSPlatform("windows")]
internal sealed class LedgerDesktopActivation : IDisposable
{
    private const string Scheme = "xinge-tiktok-client";
    private const string OpenPrefix = Scheme + "://open/";
    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<Guid> _requests = Channel.CreateBounded<Guid>(32);
    private readonly Task? _server;

    public LedgerDesktopActivation(Guid ticket)
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        _pipeName = $"Xinge.TikTokLedger.{identity.User!.Value}.{process.SessionId}";
        _mutex = new Mutex(false, @"Local\" + _pipeName, out var primary);
        IsPrimary = primary;
        if (!primary)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                pipe.Connect(5000);
                pipe.Write(Encoding.ASCII.GetBytes(ticket.ToString("D")));
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
            {
                DeliveryFailed = true;
            }
            return;
        }

        if (ticket != Guid.Empty)
            _requests.Writer.TryWrite(ticket);
        _server = ListenAsync(_stop.Token);
    }

    public bool IsPrimary { get; }
    public bool DeliveryFailed { get; }
    public ChannelReader<Guid> Requests => _requests.Reader;

    internal static bool TryParse(string[] args, out Guid ticket)
    {
        ticket = Guid.Empty;
        if (args.Length == 0 || !args[0].StartsWith(Scheme + ":", StringComparison.OrdinalIgnoreCase))
            return true;
        return args.Length == 1 && args[0].StartsWith(OpenPrefix, StringComparison.OrdinalIgnoreCase) &&
               Guid.TryParseExact(args[0][OpenPrefix.Length..], "D", out ticket) && ticket != Guid.Empty;
    }

    public static void RegisterForVelopack()
    {
        try
        {
            if (new UpdateManager("https://xinge.dramaflow.vip").IsInstalled)
                RegisterProtocol();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
                                   System.Security.SecurityException)
        {
            // The browser still offers the existing independent-window launcher.
        }
    }

    internal static void RegisterProtocol()
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定 TikTok 客户端程序路径。");
        using var scheme = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + Scheme);
        scheme.SetValue("", "URL:XINGE TikTok 客户端");
        scheme.SetValue("URL Protocol", "");
        using var command = scheme.CreateSubKey(@"shell\open\command");
        command.SetValue("", $"\"{executable}\" \"%1\"");
    }

    private async Task ListenAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                var data = new byte[36];
                await pipe.ReadExactlyAsync(data, timeout.Token).ConfigureAwait(false);
                if (Guid.TryParseExact(Encoding.ASCII.GetString(data), "D", out var ticket))
                    await _requests.Writer.WriteAsync(ticket, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                if (stop.IsCancellationRequested)
                    break;
            }
        }
        _requests.Writer.TryComplete();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _server?.GetAwaiter().GetResult();
        _stop.Dispose();
        _mutex.Dispose();
    }
}
