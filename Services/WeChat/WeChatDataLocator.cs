using System.Text.RegularExpressions;

namespace WeChatTools.Services.WeChat;

public sealed record WeChatAccount(
    string AccountDir,
    string Wxid,
    string DbStorageDir,
    DateTime LastWriteUtc);

public static partial class WeChatDataLocator
{
    [GeneratedRegex("_[0-9a-fA-F]{4}$")]
    private static partial Regex AccountSuffixRegex();

    public static string? FindDataRoot()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var configDir = Path.Combine(appData, "Tencent", "xwechat", "config");
        if (Directory.Exists(configDir))
        {
            foreach (var ini in Directory.EnumerateFiles(configDir, "*.ini"))
            {
                try
                {
                    var content = File.ReadAllText(ini).Trim();
                    if (content.Length == 0 || !Directory.Exists(content)) continue;
                    var candidate = Path.Combine(content, "xwechat_files");
                    if (Directory.Exists(candidate)) return candidate;
                    if (Path.GetFileName(content).Equals("xwechat_files", StringComparison.OrdinalIgnoreCase))
                        return content;
                }
                catch
                {
                    // Ignore unreadable config files and keep probing.
                }
            }
        }

        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var fallback = Path.Combine(docs, "xwechat_files");
        if (Directory.Exists(fallback)) return fallback;

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                var candidate = Path.Combine(drive.RootDirectory.FullName, "xwechat_files");
                if (Directory.Exists(candidate)) return candidate;
            }
        }
        catch
        {
            // Drive probing is best effort.
        }

        return null;
    }

    public static IReadOnlyList<WeChatAccount> FindAccounts(string? root = null)
    {
        root ??= FindDataRoot();
        if (root is null || !Directory.Exists(root)) return [];

        var accounts = new List<WeChatAccount>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var dbStorage = Path.Combine(dir, "db_storage");
                if (!Directory.Exists(dbStorage)) continue;
                var name = Path.GetFileName(dir);
                var wxid = AccountSuffixRegex().Replace(name, string.Empty);
                accounts.Add(new WeChatAccount(dir, wxid, dbStorage, GetLatestWriteUtc(dbStorage)));
            }
        }
        catch
        {
            // Directory enumeration failed; return what we have.
        }

        return accounts.OrderByDescending(a => a.LastWriteUtc).ToList();
    }

    public static WeChatAccount? FindActiveAccount(string? root = null) => FindAccounts(root).FirstOrDefault();

    public static WeChatAccount? FindAccountByPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim().TrimEnd('\\', '/');
        if (!Directory.Exists(trimmed)) return null;

        // Accept either the account dir or its db_storage subdirectory.
        var dir = trimmed;
        if (Path.GetFileName(dir).Equals("db_storage", StringComparison.OrdinalIgnoreCase))
            dir = Path.GetDirectoryName(dir) ?? dir;

        var dbStorage = Path.Combine(dir, "db_storage");
        if (!Directory.Exists(dbStorage)) return null;

        var name = Path.GetFileName(dir);
        return new WeChatAccount(dir, AccountSuffixRegex().Replace(name, string.Empty), dbStorage, GetLatestWriteUtc(dbStorage));
    }

    private static DateTime GetLatestWriteUtc(string dbStorage)
    {
        var latest = Directory.GetLastWriteTimeUtc(dbStorage);
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in Directory.EnumerateFiles(dbStorage, "*", options))
            {
                var written = File.GetLastWriteTimeUtc(file);
                if (written > latest) latest = written;
            }
        }
        catch
        {
            // Fall back to the directory timestamp when enumeration is interrupted.
        }
        return latest;
    }
}
