namespace TikTokPublisher.Core.Services;

/// <summary>识别外来路径仅用于队列匹配和文件名显示，不改写本机实际读写路径。</summary>
public static class ImportedPath
{
    public static bool IsForeignWindowsPath(string path) =>
        !OperatingSystem.IsWindows() && (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');

    public static string FileName(string path) =>
        Path.GetFileName(IsForeignWindowsPath(path) ? path.Replace('\\', '/') : path);
}
