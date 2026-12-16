using TikTokPublisher.Core.Services;

namespace PlatformPublisher.Desktop.Services;

public sealed partial class KuaishouCloudConfigTransfer
{
    // A short name identifies a candidate only. Always compare the complete SHA-256 before reuse.
    private static string PdfDestination(string root, string[] folders, string stem, string hash)
    {
        var directory = root;
        foreach (var folder in folders)
        {
            directory = Path.Combine(directory, folder);
            var info = new DirectoryInfo(directory);
            if (info.LinkTarget != null || info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("承诺函目录包含链接，请重新选择根目录。");
        }
        ClientWorkspace.CheckDirectory(directory);
        Directory.CreateDirectory(directory);
        for (var i = 1; i <= 10000; i++)
        {
            var path = Path.Combine(directory, i == 1 ? $"{stem}.pdf" : $"{stem}_{i}.pdf");
            if (Directory.Exists(path) || new FileInfo(path).LinkTarget != null) continue;
            if (!File.Exists(path) || ReadPdfHash(path) == hash) return path;
        }
        throw new IOException("承诺函目录中同名文件过多，请更换目录。");
    }

    internal static string CopyCommitmentPdf(string root, string? nickname, string? uid, string accountId,
        string source, string hash)
    {
        if (!Directory.Exists(root)) throw new IOException("承诺函保存根目录已不可用，请重新选择。");
        var name = CloudDirectoryConflict.FolderName(nickname, "承诺函");
        if (name.Length > 24) name = name[..(char.IsHighSurrogate(name[23]) ? 23 : 24)];
        var suffix = IdTail(CloudDirectoryConflict.FolderName(uid, accountId));
        var workspace = ClientWorkspace.Id?[..8] ?? "local";
        var path = PdfDestination(root, ["云帆资料", workspace, "承诺函"], $"{name}_{suffix}", hash);
        var directory = Path.GetDirectoryName(path)!;
        ClientWorkspace.RegisterDirectories(directory);
        ClientWorkspace.CheckDirectory(directory);
        if (File.Exists(path) && ReadPdfHash(path) == hash) return path;
        var temp = Path.Combine(directory, Path.GetRandomFileName());
        try
        {
            File.Copy(source, temp);
            if (ReadPdfHash(temp) != hash) throw new InvalidDataException("承诺函 PDF 复制校验失败。");
            File.Move(temp, path);
            return path;
        }
        finally { File.Delete(temp); }
    }
}
