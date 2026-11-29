using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

const int ConnectSeconds = 8;
const int HttpSeconds = 12;

var hosts = new[]
{
    new ProbeHost("www.tiktokdramacenter.com", "剧集中心，建剧和提交走这里"),
    new ProbeHost("vod.tiktokdramacenter.com", "国内站申请图片上传地址"),
    new ProbeHost("tos.tiktokdramacenter.com", "国内站视频分片"),
    new ProbeHost("tos-my16-up.tiktokcdn.com", "图片节点 my16，当前这台电脑封面走这里"),
    new ProbeHost("tos-my216-up.tiktokcdn.com", "图片节点 my216，另一台电脑封面走这里并超时"),
};

var report = new StringBuilder();
void Line(string text = "")
{
    Console.WriteLine(text);
    report.AppendLine(text);
}

var started = DateTimeOffset.Now;
Line("图片上传排查");
Line("只检测网络，不登录，不上传文件。");
Line($"时间：{started:yyyy-MM-dd HH:mm:ss zzz}");
Line($"电脑：{Environment.MachineName}");
Line($"系统：{Environment.OSVersion}");
Line($"用户：{Environment.UserName}");
Line();

var interfaces = ReadInterfaces();
Line("一、本机网卡");
if (interfaces.Count == 0)
    Line("没有找到已连接的网卡。");
foreach (var item in interfaces)
    Line(item);
var ipv6Enabled = interfaces.Exists(item => item.Contains("IPv6", StringComparison.Ordinal));
Line();

var systemProxy = ReadSystemProxy();
Line("二、系统代理");
Line(systemProxy.Describe());
Line("账号没有填写代理时，封面和证明材料会走系统代理；建剧接口不走系统代理。");
Line();

var accounts = ReadAccounts();
Line("三、账号里的代理和 API 站点");
if (accounts.Count == 0)
    Line("没有读到 %USERPROFILE%\\.tiktok_publisher\\accounts.json。");
foreach (var account in accounts)
    Line(account.Describe());
Line();

Line("四、当前出口地址");
Line("直连 IPv4：" + await ReadPublicAddressAsync("https://api.ipify.org", false));
Line("直连 IPv6：" + await ReadPublicAddressAsync("https://api6.ipify.org", true));
if (systemProxy.Enabled && systemProxy.Proxy is not null)
    Line("系统代理出口：" + await ReadPublicAddressAsync("https://api.ipify.org", false, systemProxy.Proxy));
Line("TikTok 按申请上传时的出口地址分配 my16 或 my216。出口不同，分到的图片节点就不同。");
Line();

var snapshots = new List<HostSnapshot>();
Line("五、解析、443 端口和 HTTPS");
foreach (var host in hosts)
{
    Line();
    Line($"[{host.Name}] {host.Purpose}");
    var snapshot = await ProbeHostAsync(host.Name, Line);
    snapshots.Add(snapshot);
}

Line();
Line("六、走代理再访问两个图片节点");
var my16 = snapshots.First(item => item.Host == "tos-my16-up.tiktokcdn.com");
var my216 = snapshots.First(item => item.Host == "tos-my216-up.tiktokcdn.com");
if (systemProxy.Enabled && systemProxy.Proxy is not null)
{
    Line(await DescribeHttpAsync("系统代理", "tos-my16-up.tiktokcdn.com", systemProxy.Proxy));
    Line(await DescribeHttpAsync("系统代理", "tos-my216-up.tiktokcdn.com", systemProxy.Proxy));
}
else
{
    Line("系统代理未启用，跳过。");
}

var testedProxies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
foreach (var account in accounts.Where(item => item.CanHttpProbe))
{
    var key = account.ProxyServer!;
    if (!testedProxies.Add(key))
        continue;
    Line(await DescribeHttpAsync($"账号代理 {account.Name}", "tos-my16-up.tiktokcdn.com", account.Proxy));
    Line(await DescribeHttpAsync($"账号代理 {account.Name}", "tos-my216-up.tiktokcdn.com", account.Proxy));
}

foreach (var account in accounts.Where(item => item.Enabled && !item.CanHttpProbe && !string.IsNullOrWhiteSpace(item.Host)))
{
    if (!testedProxies.Add(account.ProxyServer))
        continue;
    Line(await DescribeProxyPortAsync(account));
}

Line();
Line("七、结论");
foreach (var line in BuildConclusions(snapshots, my16, my216, ipv6Enabled, systemProxy, accounts))
    Line(line);

var reportPath = Path.Combine(AppContext.BaseDirectory, "图片上传排查.txt");
await File.WriteAllTextAsync(reportPath, report.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
Line();
Line($"报告已写到：{reportPath}");
Line("把这个 txt 发回来即可。");
if (!Console.IsInputRedirected)
{
    Line("按回车关闭。");
    Console.ReadLine();
}

static List<string> ReadInterfaces()
{
    var lines = new List<string>();
    foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
    {
        if (nic.OperationalStatus != OperationalStatus.Up)
            continue;
        if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback)
            continue;
        var properties = nic.GetIPProperties();
        var addresses = properties.UnicastAddresses
            .Select(item => item.Address)
            .Where(address => address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
            .Where(address => !IPAddress.IsLoopback(address))
            .Select(address => address.AddressFamily == AddressFamily.InterNetworkV6
                ? $"{address} IPv6"
                : address.ToString())
            .ToArray();
        if (addresses.Length == 0)
            continue;
        lines.Add($"{nic.Name}：{string.Join("，", addresses)}");
    }

    return lines;
}

static SystemProxy ReadSystemProxy()
{
    try
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
        var enabled = key?.GetValue("ProxyEnable") is int value && value == 1;
        var server = key?.GetValue("ProxyServer") as string ?? "";
        var bypass = key?.GetValue("ProxyOverride") as string ?? "";
        var script = key?.GetValue("AutoConfigURL") as string ?? "";
        WebProxy? proxy = null;
        var endpoint = server;
        if (server.Contains('=', StringComparison.Ordinal))
        {
            endpoint = server.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(part => part.Split('=', 2, StringSplitOptions.TrimEntries))
                .Where(part => part.Length == 2 && part[0] is "https" or "http")
                .Select(part => part[1])
                .FirstOrDefault() ?? "";
        }

        if (enabled && !string.IsNullOrWhiteSpace(endpoint))
        {
            var address = endpoint.Contains("://", StringComparison.Ordinal) ? endpoint : "http://" + endpoint;
            if (Uri.TryCreate(address, UriKind.Absolute, out _))
                proxy = new WebProxy(address);
        }

        return new SystemProxy(enabled, server, bypass, script, proxy);
    }
    catch (Exception ex)
    {
        return new SystemProxy(false, "", "", "", null, ex.Message);
    }
}

static List<AccountProxy> ReadAccounts()
{
    var path = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".tiktok_publisher",
        "accounts.json");
    if (!File.Exists(path))
        return [];

    using var document = JsonDocument.Parse(File.ReadAllText(path));
    if (document.RootElement.ValueKind != JsonValueKind.Array)
        return [];

    var accounts = new List<AccountProxy>();
    foreach (var item in document.RootElement.EnumerateArray())
    {
        var name = FirstText(item, "name", "tiktokAccountNickname");
        var site = FirstText(item, "tiktokApiSite");
        var enabled = item.TryGetProperty("tiktokProxyEnabled", out var enabledNode) &&
                      enabledNode.ValueKind == JsonValueKind.True;
        var type = FirstText(item, "tiktokProxyType");
        var host = FirstText(item, "tiktokProxyHost");
        var port = item.TryGetProperty("tiktokProxyPort", out var portNode) && portNode.TryGetInt32(out var portValue)
            ? portValue
            : 0;
        var username = FirstText(item, "tiktokProxyUsername");
        var password = FirstText(item, "tiktokProxyPassword");
        accounts.Add(new AccountProxy(name, site, enabled, type, host, port, username, password));
    }

    return accounts;
}

static string FirstText(JsonElement item, params string[] names)
{
    foreach (var name in names)
    {
        if (item.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String)
        {
            var text = node.GetString()?.Trim() ?? "";
            if (text.Length > 0)
                return text;
        }
    }

    return "";
}

static async Task<string> ReadPublicAddressAsync(string url, bool ipv6, IWebProxy? proxy = null)
{
    try
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = proxy is not null,
            Proxy = proxy,
            ConnectTimeout = TimeSpan.FromSeconds(ConnectSeconds),
            AutomaticDecompression = DecompressionMethods.None,
        };
        if (ipv6)
        {
            handler.ConnectCallback = async (context, token) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token);
                var address = addresses.FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetworkV6)
                    ?? throw new SocketException((int)SocketError.AddressNotAvailable);
                var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }

        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(HttpSeconds) };
        var text = (await http.GetStringAsync(url)).Trim();
        return text.Length == 0 ? "没有返回地址" : text;
    }
    catch (Exception ex)
    {
        return "失败：" + Describe(ex);
    }
}

static async Task<HostSnapshot> ProbeHostAsync(string host, Action<string> line)
{
    IPAddress[] addresses;
    try
    {
        addresses = await Dns.GetHostAddressesAsync(host);
    }
    catch (Exception ex)
    {
        line("解析失败：" + Describe(ex));
        return new HostSnapshot(host, false, false, false, false, false, false);
    }

    var ipv4 = addresses.Where(item => item.AddressFamily == AddressFamily.InterNetwork).Distinct().Take(4).ToArray();
    var ipv6 = addresses.Where(item => item.AddressFamily == AddressFamily.InterNetworkV6).Distinct().Take(4).ToArray();
    line("IPv4：" + (ipv4.Length == 0 ? "无" : string.Join("，", ipv4.Select(item => item.ToString()))));
    line("IPv6：" + (ipv6.Length == 0 ? "无" : string.Join("，", ipv6.Select(item => item.ToString()))));

    var ipv4Tcp = false;
    var ipv6Tcp = false;
    var ipv4Http = false;
    var ipv6Http = false;
    foreach (var address in ipv4)
    {
        var tcp = await ProbeTcpAsync(address);
        ipv4Tcp |= tcp.Ok;
        line(tcp.Text);
        if (tcp.Ok)
        {
            var http = await ProbeHttpsAsync(host, address);
            ipv4Http |= http.Ok;
            line(http.Text);
        }
    }

    foreach (var address in ipv6)
    {
        var tcp = await ProbeTcpAsync(address);
        ipv6Tcp |= tcp.Ok;
        line(tcp.Text);
        if (tcp.Ok)
        {
            var http = await ProbeHttpsAsync(host, address);
            ipv6Http |= http.Ok;
            line(http.Text);
        }
    }

    if (ipv4.Length == 0 && ipv6.Length == 0)
        line("解析结果里没有可用地址。");
    return new HostSnapshot(host, ipv4.Length > 0, ipv6.Length > 0, ipv4Tcp, ipv6Tcp, ipv4Http, ipv6Http);
}

static async Task<CheckResult> ProbeTcpAsync(IPAddress address)
{
    var clock = Stopwatch.StartNew();
    try
    {
        using var client = new TcpClient(address.AddressFamily);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(ConnectSeconds));
        await client.ConnectAsync(address, 443, cts.Token);
        return new CheckResult(true, $"TCP 443 {address} 通，{clock.ElapsedMilliseconds} 毫秒");
    }
    catch (Exception ex)
    {
        return new CheckResult(false, $"TCP 443 {address} 失败，{clock.ElapsedMilliseconds} 毫秒：{Describe(ex)}");
    }
}

static async Task<CheckResult> ProbeHttpsAsync(string host, IPAddress address)
{
    var clock = Stopwatch.StartNew();
    try
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(ConnectSeconds),
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, 443), token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(HttpSeconds) };
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://" + host + "/");
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("ImageUploadProbe", "1"));
        using var response = await http.SendAsync(request);
        return new CheckResult(true, $"HTTPS {address} 通，HTTP {(int)response.StatusCode}，{clock.ElapsedMilliseconds} 毫秒");
    }
    catch (Exception ex)
    {
        return new CheckResult(false, $"HTTPS {address} 失败，{clock.ElapsedMilliseconds} 毫秒：{Describe(ex)}");
    }
}

static async Task<string> DescribeProxyPortAsync(AccountProxy account)
{
    if (!IPAddress.TryParse(account.Host, out var address))
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(account.Host);
            address = addresses.FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
        }
        catch (Exception ex)
        {
            return $"账号代理 {account.Name} 端口解析失败：{Describe(ex)}";
        }
    }

    if (address is null || account.Port is <= 0 or > 65535)
        return $"账号代理 {account.Name} 的 {account.ProxyServer} 没有可测的端口。";

    var result = await ProbeEndpointAsync(new IPEndPoint(address, account.Port));
    return $"账号代理 {account.Name} {account.ProxyServer}：{result.Text}";
}

static async Task<CheckResult> ProbeEndpointAsync(IPEndPoint endpoint)
{
    var clock = Stopwatch.StartNew();
    try
    {
        using var client = new TcpClient(endpoint.AddressFamily);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(ConnectSeconds));
        await client.ConnectAsync(endpoint, cts.Token);
        return new CheckResult(true, $"端口通，{clock.ElapsedMilliseconds} 毫秒");
    }
    catch (Exception ex)
    {
        return new CheckResult(false, $"端口失败，{clock.ElapsedMilliseconds} 毫秒：{Describe(ex)}");
    }
}

static async Task<string> DescribeHttpAsync(string label, string host, IWebProxy? proxy)
{
    var clock = Stopwatch.StartNew();
    try
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = proxy is not null,
            Proxy = proxy,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(ConnectSeconds),
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(HttpSeconds) };
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://" + host + "/");
        using var response = await http.SendAsync(request);
        return $"{label} → {host} 通，HTTP {(int)response.StatusCode}，{clock.ElapsedMilliseconds} 毫秒";
    }
    catch (Exception ex)
    {
        return $"{label} → {host} 失败，{clock.ElapsedMilliseconds} 毫秒：{Describe(ex)}";
    }
}

static List<string> BuildConclusions(
    List<HostSnapshot> snapshots,
    HostSnapshot my16,
    HostSnapshot my216,
    bool ipv6Enabled,
    SystemProxy systemProxy,
    List<AccountProxy> accounts)
{
    var lines = new List<string>();
    var center = snapshots.First(item => item.Host == "www.tiktokdramacenter.com");
    var video = snapshots.First(item => item.Host == "tos.tiktokdramacenter.com");
    if (center.AnyHttp && video.AnyHttp && my16.AnyHttp && !my216.AnyReachable)
    {
        lines.Add("剧集中心和视频节点是通的，my16 也通，my216 不通。");
        lines.Add("这台电脑被 TikTok 分到 my216 时，封面和证明材料会超时；分到 my16 就能传。正片仍可能上传成功。");
    }
    else if (center.AnyHttp && !my16.AnyReachable && !my216.AnyReachable)
    {
        lines.Add("剧集中心是通的，两个图片节点都不通。封面和证明材料会失败，正片仍可能成功。");
    }
    else if (my16.AnyHttp && my216.AnyHttp)
    {
        lines.Add("my16 和 my216 目前都通。以这次检测时的网络为准；若上传仍失败，把报告发回来。");
    }
    else if (!center.AnyReachable)
    {
        lines.Add("剧集中心也不通。这台电脑目前访问不了国内站。");
    }
    else
    {
        lines.Add("图片节点只有一部分地址可通，请看上面每一行的失败地址。");
    }

    if (snapshots.Any(item => item.HasIpv6 && item.Ipv4Http && !item.Ipv6Http) && ipv6Enabled)
        lines.Add("存在 IPv4 通、IPv6 不通的地址。系统若优先走 IPv6，会出现连接超时。");

    if (systemProxy.Enabled && string.IsNullOrWhiteSpace(systemProxy.Server))
        lines.Add("系统代理已勾选，但没有代理服务器地址。");
    else if (systemProxy.Enabled)
        lines.Add("系统代理已启用。请对照第六节：代理失败而直连通时，没填账号代理的封面上传会走这条失败的系统代理。");

    if (accounts.Any(item => item.Enabled))
        lines.Add("有账号启用了代理。请对照第六节里该代理访问 my16、my216 的结果。");
    else if (accounts.Count > 0)
        lines.Add("读到的账号都没有启用代理，封面上传使用上面的直连或系统代理。");

    lines.Add("国内站不会指定 my16 或 my216。申请图片上传的出口地址不同，TikTok 返回的节点就不同。");
    return lines;
}

static string Describe(Exception exception)
{
    var message = exception.InnerException?.Message ?? exception.Message;
    message = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
    return message.Length <= 180 ? message : message[..180];
}

sealed record ProbeHost(string Name, string Purpose);

sealed record HostSnapshot(string Host, bool HasIpv4, bool HasIpv6, bool Ipv4Tcp, bool Ipv6Tcp, bool Ipv4Http, bool Ipv6Http)
{
    public bool AnyReachable => Ipv4Tcp || Ipv6Tcp || Ipv4Http || Ipv6Http;
    public bool AnyHttp => Ipv4Http || Ipv6Http;
}

sealed record CheckResult(bool Ok, string Text);

sealed record SystemProxy(bool Enabled, string Server, string Bypass, string Script, WebProxy? Proxy, string? Error = null)
{
    public string Describe()
    {
        if (!string.IsNullOrWhiteSpace(Error))
            return "读取失败：" + Error;
        if (!Enabled && string.IsNullOrWhiteSpace(Script))
            return "未启用。";
        var parts = new List<string>();
        if (Enabled)
            parts.Add("已启用" + (string.IsNullOrWhiteSpace(Server) ? "" : "：" + Server));
        if (!string.IsNullOrWhiteSpace(Script))
            parts.Add("自动配置脚本：" + Script);
        if (!string.IsNullOrWhiteSpace(Bypass))
            parts.Add("例外：" + Bypass);
        return string.Join("；", parts);
    }
}

sealed record AccountProxy(
    string Name,
    string Site,
    bool Enabled,
    string Type,
    string Host,
    int Port,
    string Username,
    string Password)
{
    public string Kind => string.IsNullOrWhiteSpace(Type) ? "http" : Type.Trim().ToLowerInvariant();

    public string ProxyServer =>
        string.IsNullOrWhiteSpace(Host) ? "" : Port > 0 ? $"{Kind}://{Host}:{Port}" : $"{Kind}://{Host}";

    public bool CanHttpProbe =>
        Enabled &&
        !string.IsNullOrWhiteSpace(Host) &&
        Kind is "http" or "https";

    public WebProxy? Proxy
    {
        get
        {
            if (!CanHttpProbe || !Uri.TryCreate(ProxyServer.Replace("https://", "http://", StringComparison.Ordinal), UriKind.Absolute, out var uri))
                return null;
            var proxy = new WebProxy(uri);
            if (!string.IsNullOrWhiteSpace(Username))
                proxy.Credentials = new NetworkCredential(Username, Password);
            return proxy;
        }
    }

    public string Describe()
    {
        var site = string.IsNullOrWhiteSpace(Site) ? "国内站（未单独保存）" : Site switch
        {
            "international" => "国际站",
            "domestic" => "国内站",
            _ => Site,
        };
        var who = string.IsNullOrWhiteSpace(Name) ? "未命名账号" : Name;
        if (!Enabled)
            return $"{who}：{site}，代理未启用。";
        var auth = string.IsNullOrWhiteSpace(Username) ? "无用户名" : "有用户名";
        return $"{who}：{site}，代理 {ProxyServer}，{auth}。";
    }
}
