using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;
using WeChatTools.Models;
using WeChatTools.Services.WeChat;

namespace WeChatTools.Services;

public static class WeChatDetector
{
    private static readonly object Gate = new();
    private static WeChatStatus? _cached;
    private static DateTime _cachedAt;

    public static WeChatStatus Detect(bool force = false)
    {
        lock (Gate)
        {
            if (!force && _cached is not null && (DateTime.UtcNow - _cachedAt).TotalSeconds < 8)
                return _cached;
            _cached = DetectCore();
            _cachedAt = DateTime.UtcNow;
            return _cached;
        }
    }

    private static WeChatStatus DetectCore()
    {
        var detectedAt = DateTime.Now.ToString("HH:mm:ss");
        if (!OperatingSystem.IsWindows())
            return new WeChatStatus(false, false, null, null, null, 0, null, detectedAt);

        string? installPath = null;
        string? version = null;
        var processCount = 0;

        foreach (var name in new[] { "Weixin", "WeChat" })
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(name); }
            catch { continue; }

            foreach (var process in processes)
            {
                processCount++;
                try
                {
                    var path = process.MainModule?.FileName;
                    if (installPath is null && !string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    {
                        installPath = path;
                        version = FileVersionInfo.GetVersionInfo(path).FileVersion;
                    }
                }
                catch
                {
                    // Access denied or process exited; fall back to registry / common paths.
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        if (installPath is null)
        {
            var candidate = FindFromRegistry() ?? FindFromCommonPaths();
            if (candidate is not null && File.Exists(candidate))
            {
                installPath = candidate;
                version = FileVersionInfo.GetVersionInfo(candidate).FileVersion;
            }
        }

        var edition = installPath is null
            ? null
            : Path.GetFileName(installPath).Equals("Weixin.exe", StringComparison.OrdinalIgnoreCase)
                ? "微信 4.x"
                : "微信 3.x";

        var dataPath = FindDataPath();
        return new WeChatStatus(
            Installed: installPath is not null,
            Running: processCount > 0,
            Edition: edition,
            Version: version,
            InstallPath: installPath,
            ProcessCount: processCount,
            DataPath: dataPath,
            DetectedAt: detectedAt);
    }

    [SupportedOSPlatform("windows")]
    private static string? FindFromRegistry()
    {
        foreach (var (subKey, exe) in new[]
                 {
                     (@"Software\Tencent\Weixin", "Weixin.exe"),
                     (@"Software\Tencent\WeChat", "WeChat.exe"),
                 })
        {
            try
            {
                if (Registry.GetValue($@"HKEY_CURRENT_USER\{subKey}", "InstallPath", null) is string dir &&
                    !string.IsNullOrWhiteSpace(dir))
                {
                    var candidate = Path.Combine(dir, exe);
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch
            {
                // Registry key missing or inaccessible.
            }
        }
        return null;
    }

    private static string? FindFromCommonPaths()
    {
        var roots = new List<string>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                    roots.Add(drive.RootDirectory.FullName);
            }
        }
        catch
        {
            // Drive enumeration failed; continue with an empty list.
        }

        var relatives = new[]
        {
            @"Program Files\Tencent\Weixin\Weixin.exe",
            @"Program Files (x86)\Tencent\Weixin\Weixin.exe",
            @"Program Files\Tencent\WeChat\WeChat.exe",
            @"Program Files (x86)\Tencent\WeChat\WeChat.exe",
            @"Tencent\Weixin\Weixin.exe",
            @"Tencent\WeChat\WeChat.exe",
        };

        foreach (var root in roots)
        {
            foreach (var relative in relatives)
            {
                var candidate = Path.Combine(root, relative);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static string? FindDataPath()
    {
        var account = WeChatDataLocator.FindActiveAccount();
        if (account is not null) return account.AccountDir;

        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        foreach (var (subKey, fallback) in new[]
                 {
                     (@"Software\Tencent\Weixin", "xwechat_files"),
                     (@"Software\Tencent\WeChat", "WeChat Files"),
                 })
        {
            try
            {
                if (Registry.GetValue($@"HKEY_CURRENT_USER\{subKey}", "FileSavePath", null) is string value &&
                    !string.IsNullOrWhiteSpace(value))
                {
                    if (value.StartsWith("MyDocument:", StringComparison.OrdinalIgnoreCase))
                        value = Path.Combine(docs, value["MyDocument:".Length..].TrimStart('\\', '/'));
                    if (Directory.Exists(value)) return value;
                }
            }
            catch
            {
                // Registry key missing or inaccessible.
            }
        }

        foreach (var name in new[] { "xwechat_files", "WeChat Files" })
        {
            var candidate = Path.Combine(docs, name);
            if (Directory.Exists(candidate)) return candidate;
        }
        return null;
    }
}
