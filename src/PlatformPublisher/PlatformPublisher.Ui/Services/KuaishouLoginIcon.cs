using Avalonia.Media;
using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.Services;

internal sealed class KuaishouLoginIcon
{
    internal static readonly KuaishouLoginIcon Online = new("#16A34A", "M3.7,7.7 L6.3,10.2 L11.4,4.9");
    internal static readonly KuaishouLoginIcon Expired = new("#DC2626", "M4.6,4.6 L10.4,10.4 M10.4,4.6 L4.6,10.4");
    internal static readonly KuaishouLoginIcon Unknown = new("#94A3B8", "M4.2,7.5 H10.8");
    internal static readonly KuaishouLoginIcon Checking = new("#2563EB", "M11,8.8 A3.8,3.8 0 1 1 10.9,5.8 M11.1,3.6 V6.1 H8.6");
    internal static readonly KuaishouLoginIcon Warning = new("#EA580C", "M7.5,3.7 V8 M7.5,11 V11.1");

    private readonly Lazy<Geometry> _symbol;
    public Geometry Symbol => _symbol.Value;
    public IBrush Fill { get; }

    private KuaishouLoginIcon(string color, string path)
    {
        Fill = Brush.Parse(color);
        _symbol = new(() => Geometry.Parse(path));
    }

    internal static (KuaishouLoginIcon Icon, string Text) Resolve(KuaishouDispatchLoginState? state,
        bool? fileExists, int failures, string? detail) => state switch
    {
        _ when detail == "验证中" => (Checking, "正在核验快手账号"),
        _ when detail == "待确认" => (Warning, "等待选择登录态保存位置"),
        _ when failures >= 3 => (Warning, "连续核验失败，登录状态待确认"),
        KuaishouDispatchLoginState.Verified => (Online, "快手登录态有效"),
        KuaishouDispatchLoginState.Expired when fileExists == false => (Unknown, "未保存快手登录态"),
        KuaishouDispatchLoginState.Expired => (Expired, "快手登录态已失效"),
        KuaishouDispatchLoginState.Unknown when fileExists == true && failures == 0 => (Checking, "快手登录态待核验"),
        _ when detail != null || failures > 0 => (Warning, detail ?? "暂时无法核验快手登录态"),
        _ => (Unknown, "快手登录态尚未核验"),
    };
}
