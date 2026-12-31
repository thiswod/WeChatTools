using System.Diagnostics;

namespace WeChatTools.Services.WeChat;

/// <summary>
/// 导出微信 4.x 本地已下载的视频：视频以明文 mp4 存放在 msg/video/&lt;yyyy-MM&gt;/ 下，
/// 文件名与消息里的 md5 不同，按消息 XML 里的 length（文件字节数）匹配。
/// 浏览器对 HEVC 支持有限，导出时把非 H.264 视频用 ffmpeg 转成 H.264/AAC，并缓存转码结果。
/// </summary>
public static class MediaService
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (DateTime At, Dictionary<long, List<string>> Index)> VideoIndexCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan IndexTtl = TimeSpan.FromSeconds(30);

    public static string VideoCacheDir(string wxid) => Path.Combine(ChatStore.GetCacheDir(wxid), "videos");

    public static (string Video, string? Cover)? FindVideo(WeChatAccount account, long size)
    {
        if (size <= 0) return null;
        var index = GetVideoIndex(account.AccountDir);
        if (!index.TryGetValue(size, out var list) || list.Count == 0) return null;
        var video = list[0];
        var stem = video[..^4];
        var cover = File.Exists(stem + ".jpg") ? stem + ".jpg"
            : File.Exists(stem + "_thumb.jpg") ? stem + "_thumb.jpg"
            : null;
        return (video, cover);
    }

    public static (string Src, string? Poster, long Bytes, bool Transcoded)? ExportVideo(WeChatAccount account, string targetDir, long size, Action<string>? log = null)
    {
        var found = FindVideo(account, size);
        if (found is null) return null;
        var (video, cover) = found.Value;
        var stem = Path.GetFileNameWithoutExtension(video);
        var outDir = Path.Combine(targetDir, "videos");
        Directory.CreateDirectory(outDir);
        var dest = Path.Combine(outDir, stem + ".mp4");
        var transcoded = false;
        if (!File.Exists(dest) || new FileInfo(dest).Length == 0)
        {
            if (IsBrowserPlayable(video))
            {
                File.Copy(video, dest, overwrite: true);
            }
            else
            {
                var cached = TranscodeToH264(account, video, stem, log);
                if (cached is null)
                {
                    File.Copy(video, dest, overwrite: true);
                }
                else
                {
                    File.Copy(cached, dest, overwrite: true);
                    transcoded = true;
                }
            }
        }
        string? posterRel = null;
        if (cover is not null)
        {
            var posterDest = Path.Combine(outDir, stem + ".jpg");
            if (!File.Exists(posterDest) || new FileInfo(posterDest).Length != new FileInfo(cover).Length)
                File.Copy(cover, posterDest, overwrite: true);
            posterRel = "videos/" + stem + ".jpg";
        }
        return ("videos/" + stem + ".mp4", posterRel, new FileInfo(dest).Length, transcoded);
    }

    private static Dictionary<long, List<string>> GetVideoIndex(string accountDir)
    {
        lock (Gate)
        {
            if (VideoIndexCache.TryGetValue(accountDir, out var cached) && DateTime.UtcNow - cached.At < IndexTtl)
                return cached.Index;
        }

        var index = new Dictionary<long, List<string>>();
        var dir = Path.Combine(accountDir, "msg", "video");
        if (Directory.Exists(dir))
        {
            var dirOptions = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            try
            {
                foreach (var month in Directory.EnumerateDirectories(dir, "*", dirOptions))
                {
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(month, "*.mp4", dirOptions))
                        {
                            try
                            {
                                var length = new FileInfo(file).Length;
                                if (!index.TryGetValue(length, out var list)) index[length] = list = [];
                                list.Add(file);
                            }
                            catch
                            {
                                // Skip files that disappear while indexing.
                            }
                        }
                    }
                    catch
                    {
                        // Skip unreadable month folders.
                    }
                }
            }
            catch
            {
                // Ignore enumeration errors and return the partial index.
            }
        }
        lock (Gate) { VideoIndexCache[accountDir] = (DateTime.UtcNow, index); }
        return index;
    }

    private static bool IsBrowserPlayable(string path)
    {
        var ffmpeg = StickerService.FindFfmpeg();
        if (ffmpeg is null) return true;
        var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        if (!File.Exists(ffprobe)) return true;
        try
        {
            var psi = new ProcessStartInfo(ffprobe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=codec_name", "-of", "csv=p=0", path })
                psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi);
            if (process is null) return true;
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit(5000);
            return output.StartsWith("h264", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    private static string? TranscodeToH264(WeChatAccount account, string source, string stem, Action<string>? log)
    {
        var ffmpeg = StickerService.FindFfmpeg();
        if (ffmpeg is null) return null;
        var cacheDir = VideoCacheDir(account.Wxid);
        Directory.CreateDirectory(cacheDir);
        var cached = Path.Combine(cacheDir, stem + ".mp4");
        if (File.Exists(cached) && new FileInfo(cached).Length > 0) return cached;

        var temp = Path.Combine(cacheDir, stem + ".tmp.mp4");
        try
        {
            log?.Invoke($"正在转码视频 {stem}.mp4（{FormatSize(new FileInfo(source).Length)}）…");
            var psi = new ProcessStartInfo(ffmpeg)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in new[]
            {
                "-y", "-hide_banner", "-loglevel", "error", "-i", source,
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "26",
                "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", temp,
            })
                psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi);
            if (process is null) return null;
            var errorTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(600_000))
            {
                try { process.Kill(true); } catch { }
                return null;
            }
            var error = errorTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0 || !File.Exists(temp) || new FileInfo(temp).Length == 0)
            {
                log?.Invoke($"视频转码失败：{stem}.mp4 {error.Trim()}");
                return null;
            }
            File.Move(temp, cached, overwrite: true);
            return cached;
        }
        catch (Exception ex)
        {
            log?.Invoke($"视频转码出错：{ex.Message}");
            return null;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1L << 30) return $"{bytes / (double)(1L << 30):F2} GB";
        if (bytes >= 1L << 20) return $"{bytes / (double)(1L << 20):F1} MB";
        if (bytes >= 1L << 10) return $"{bytes / (double)(1L << 10):F1} KB";
        return $"{bytes} B";
    }
}
