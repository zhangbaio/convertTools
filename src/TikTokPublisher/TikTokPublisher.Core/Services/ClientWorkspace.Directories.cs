using System.Security.Cryptography;
using System.Text;

namespace TikTokPublisher.Core.Services;

public static partial class ClientWorkspace
{
    // Store only a digest of the directory. Do not reveal another user's paths in the UI.
    private static string DirectoryKey(string path)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) normalized = normalized.ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    public static void CheckDirectory(string? path)
    {
        if (!Active || string.IsNullOrWhiteSpace(path)) return;
        var directory = new DirectoryInfo(path);
        while (directory != null)
        {
            var name = directory.Name;
            if (directory.Parent != null && directory.Parent.FullName.Equals(BaseDirectory, StringComparison.OrdinalIgnoreCase)
                && name.Length == 64 && name.All(char.IsAsciiHexDigit) && !name.Equals(Id, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("不能选择其他账号的工作区数据目录。");
            if (name.Length == 26 && name.StartsWith("workspace-", StringComparison.OrdinalIgnoreCase)
                && name[10..].All(char.IsAsciiHexDigit) && !name[10..].Equals(Id![..16], StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("所选目录属于其他软件账号，请选择独立工作目录。");
            var marker = Path.Combine(BaseDirectory, "directories", DirectoryKey(directory.FullName));
            if (File.Exists(marker) && File.ReadAllText(marker) != Id)
                throw new ArgumentException("所选目录已被其他工作区使用，请选择独立目录。");
            directory = directory.Parent;
        }
    }

    public static void RegisterDirectories(params string?[] paths)
    {
        if (!Active) return;
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path) || !Path.IsPathFullyQualified(path)) continue;
            if (new DirectoryInfo(path).Parent == null) continue;
            var folder = Directory.CreateDirectory(Path.Combine(BaseDirectory, "directories"));
            var marker = Path.Combine(folder.FullName, DirectoryKey(path));
            if (File.Exists(marker)) continue;
            try { AtomicWrite(marker, Id!); }
            catch (IOException) when (File.Exists(marker)) { }
        }
    }
}
