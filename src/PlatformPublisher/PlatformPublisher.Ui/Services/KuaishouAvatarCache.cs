using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using SkiaSharp;

namespace PlatformPublisher.Desktop.Services;

internal sealed class KuaishouAvatarCache(string workspaceRoot, HttpClient? client = null)
{
    private const int Limit = 2 * 1024 * 1024;
    private static readonly HttpClient Images = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
    private readonly string _directory = Path.Combine(workspaceRoot, "avatars", "kuaishou");
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private readonly SemaphoreSlim _downloads = new(3);

    internal static bool ValidUid(string? uid) =>
        uid is { Length: > 0 and <= 19 } && uid.All(char.IsAsciiDigit) && long.TryParse(uid, out var id) && id > 0;

    private static readonly string[] Hosts = ["kuaishou.com", "kwimgs.com", "kwaicdn.com", "yximgs.com", "gifshow.com", "ksapisrv.com"];

    internal static bool IsAvatarUri(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && Hosts.Any(h => uri.IdnHost == h ||
            uri.IdnHost.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));

    internal async Task<byte[]?> ReadAsync(string uid, CancellationToken ct)
    {
        if (!ValidUid(uid)) return null;
        var file = new FileInfo(Path.Combine(_directory, uid + ".png"));
        if (!file.Exists || file.Length is <= 0 or > Limit) return null;
        var bytes = await File.ReadAllBytesAsync(file.FullName, ct).ConfigureAwait(false);
        using var codec = SKCodec.Create(new MemoryStream(bytes));
        return codec is { EncodedFormat: SKEncodedImageFormat.Png, Info.Width: 96, Info.Height: 96 } ? bytes : null;
    }

    internal async Task<byte[]?> RefreshAsync(string uid, string url, CancellationToken ct)
    {
        if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
        if (!ValidUid(uid) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsAvatarUri(uri)) return null;
        var gate = _locks.GetOrAdd(uid, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var path = Path.Combine(_directory, uid + ".png");
            var marker = path + ".sha256";
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)));
            if (File.Exists(marker) && await File.ReadAllTextAsync(marker, ct).ConfigureAwait(false) == hash &&
                await ReadAsync(uid, ct).ConfigureAwait(false) != null) return null;
            await _downloads.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var token = timeout.Token;
                using var response = await (client ?? Images).GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > Limit) return null;
                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                var block = new byte[16384];
                int count;
                while ((count = await stream.ReadAsync(block, token).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + count > Limit) return null;
                    buffer.Write(block, 0, count);
                }
                buffer.Position = 0;
                using var codec = SKCodec.Create(buffer);
                if (codec == null || codec.Info.Width is <= 0 or > 2048 || codec.Info.Height is <= 0 or > 2048) return null;
                using var bitmap = SKBitmap.Decode(codec);
                if (bitmap == null) return null;
                using var surface = SKSurface.Create(new SKImageInfo(96, 96));
                surface.Canvas.Clear(SKColors.Transparent);
                var scale = 96f / Math.Min(bitmap.Width, bitmap.Height);
                var x = (96 - bitmap.Width * scale) / 2;
                var y = (96 - bitmap.Height * scale) / 2;
                using var paint = new SKPaint { FilterQuality = SKFilterQuality.High };
                surface.Canvas.DrawBitmap(bitmap, new SKRect(x, y, 96 - x, 96 - y), paint);
                using var image = surface.Snapshot();
                using var png = image.Encode(SKEncodedImageFormat.Png, 100);
                var data = png.ToArray();
                Directory.CreateDirectory(_directory);
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temp, data, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    File.Move(temp, path, true);
                    await File.WriteAllTextAsync(marker, hash, token).ConfigureAwait(false);
                }
                finally { File.Delete(temp); }
                return data;
            }
            finally { _downloads.Release(); }
        }
        finally { gate.Release(); }
    }
}
