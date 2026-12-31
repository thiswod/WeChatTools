using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace WeChatTools.Services.WeChat;

/// <summary>
/// 解密微信 4.x 本地缓存的自定义表情包：缓存文件使用 AES-128-CBC（key = IV =
/// MD5("{seed}{wxid}EMOTICON") 前 16 字节），seed 为账号级常量，从微信进程内存中扫描得到。
/// 解密结果多为 wxgf（HEVC 容器），借助本机 ffmpeg 转为 GIF / PNG。
/// </summary>
public static partial class StickerService
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, string?> SeedCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object FfmpegGate = new();
    private static string? _ffmpegPath;
    private static bool _ffmpegChecked;

    [GeneratedRegex(@"\d{5,20}")]
    private static partial Regex SeedCandidateRegex();

    public static string StickerCacheDir(string wxid) => Path.Combine(ChatStore.GetCacheDir(wxid), "stickers");

    public static string? FindSeed(WeChatAccount account, Action<string>? log = null)
    {
        lock (Gate)
        {
            if (SeedCache.TryGetValue(account.Wxid, out var cached)) return cached;
        }

        var sample = FindSampleSticker(account.AccountDir);
        if (sample is null) return null;
        var sampleHead = ReadHead(sample, 64);
        if (sampleHead.Length < 32) return null;

        string? seed = null;
        var seedFile = Path.Combine(ChatStore.GetCacheDir(account.Wxid), "emoticon_seed.txt");
        try
        {
            if (File.Exists(seedFile))
            {
                var saved = File.ReadAllText(seedFile).Trim();
                if (saved.Length is >= 5 and <= 20 && IsValidSeed(saved, account.Wxid, sampleHead)) seed = saved;
            }
        }
        catch
        {
            // Ignore unreadable seed cache and rescan memory.
        }

        if (seed is null)
        {
            log?.Invoke("正在从微信进程内存中查找表情包密钥…");
            seed = ScanSeedFromMemory(account.Wxid, sampleHead);
            if (seed is not null)
            {
                try { File.WriteAllText(seedFile, seed); } catch { /* cache is optional */ }
            }
        }

        lock (Gate) { SeedCache[account.Wxid] = seed; }
        return seed;
    }

    public static string? DecodeSticker(WeChatAccount account, string md5, Action<string>? log = null)
    {
        if (string.IsNullOrEmpty(md5) || md5.Length != 32 || !md5.All(Uri.IsHexDigit)) return null;
        md5 = md5.ToLowerInvariant();
        var cacheDir = StickerCacheDir(account.Wxid);
        Directory.CreateDirectory(cacheDir);
        foreach (var ext in new[] { ".gif", ".png", ".jpg", ".webp" })
        {
            var existing = Path.Combine(cacheDir, md5 + ext);
            if (File.Exists(existing) && new FileInfo(existing).Length > 0) return existing;
        }

        var seed = FindSeed(account, log);
        if (seed is null) return null;
        var key = DeriveKey(seed, account.Wxid);

        foreach (var candidate in FindStickerFiles(account.AccountDir, md5))
        {
            byte[] raw;
            try { raw = File.ReadAllBytes(candidate); }
            catch { continue; }
            if (raw.Length < 32 || raw.Length % 16 != 0) continue;
            var plain = Decrypt(raw, key);
            if (plain.Length < 8) continue;

            var ext = SniffExtension(plain);
            if (ext is not null)
            {
                var dest = Path.Combine(cacheDir, md5 + ext);
                File.WriteAllBytes(dest, plain);
                return dest;
            }

            if (IsWxgf(plain))
            {
                var decoded = DecodeWxgf(plain, cacheDir, md5);
                if (decoded is not null) return decoded;
            }
        }
        return null;
    }

    private static string? DecodeWxgf(byte[] plain, string cacheDir, string md5)
    {
        var ffmpeg = FindFfmpeg();
        if (ffmpeg is null) return null;
        if (plain.Length < 24) return null;
        var headerLength = plain[4];
        if (headerLength < 16 || headerLength >= plain.Length) return null;
        var extraFrames = (plain[11] << 8) | plain[12];
        var tempHevc = Path.Combine(cacheDir, md5 + ".hevc.tmp");
        try
        {
            File.WriteAllBytes(tempHevc, plain[headerLength..]);
            if (extraFrames > 0)
            {
                var gif = Path.Combine(cacheDir, md5 + ".gif");
                RunFfmpeg(ffmpeg, $"-y -loglevel error -f hevc -i \"{tempHevc}\" -vf \"fps=10,scale=240:-1:flags=lanczos,split[a][b];[a]palettegen[p];[b][p]paletteuse\" -loop 0 \"{gif}\"");
                if (File.Exists(gif) && new FileInfo(gif).Length > 0) return gif;
            }
            var png = Path.Combine(cacheDir, md5 + ".png");
            RunFfmpeg(ffmpeg, $"-y -loglevel error -f hevc -i \"{tempHevc}\" -frames:v 1 \"{png}\"");
            if (File.Exists(png) && new FileInfo(png).Length > 0) return png;
        }
        catch
        {
            // Fall through to placeholder when ffmpeg fails.
        }
        finally
        {
            try { if (File.Exists(tempHevc)) File.Delete(tempHevc); } catch { }
        }
        return null;
    }

    private static void RunFfmpeg(string ffmpeg, string arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            },
        };
        process.Start();
        if (!process.WaitForExit(30000))
        {
            try { process.Kill(true); } catch { }
        }
    }

    internal static string? FindFfmpeg()
    {
        lock (FfmpegGate)
        {
            if (_ffmpegChecked) return _ffmpegPath;
            _ffmpegChecked = true;
            var candidates = new List<string>();
            var env = Environment.GetEnvironmentVariable("FFMPEG_PATH");
            if (!string.IsNullOrWhiteSpace(env)) candidates.Add(env);
            var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try { candidates.Add(Path.Combine(dir.Trim(), "ffmpeg.exe")); } catch { }
            }
            candidates.Add(@"D:\ffmpeg\bin\ffmpeg.exe");
            candidates.Add(@"C:\ffmpeg\bin\ffmpeg.exe");
            candidates.Add(@"C:\Program Files\ffmpeg\bin\ffmpeg.exe");
            candidates.Add(@"C:\Program Files (x86)\ffmpeg\bin\ffmpeg.exe");
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", "ffmpeg.exe"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "shims", "ffmpeg.exe"));
            candidates.Add(@"C:\ProgramData\chocolatey\bin\ffmpeg.exe");
            foreach (var candidate in candidates)
            {
                try
                {
                    if (File.Exists(candidate)) { _ffmpegPath = candidate; break; }
                }
                catch { }
            }
            return _ffmpegPath;
        }
    }

    private static string? ScanSeedFromMemory(string wxid, byte[] sampleHead)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var processes = new List<(int Pid, long Memory)>();
        foreach (var process in Process.GetProcessesByName("Weixin"))
        {
            try { processes.Add((process.Id, process.WorkingSet64)); }
            catch { /* process exited */ }
            finally { process.Dispose(); }
        }
        processes.Sort((a, b) => b.Memory.CompareTo(a.Memory));

        foreach (var (pid, _) in processes)
        {
            var handle = WeChatKeyService.OpenProcessForRead(pid);
            if (handle == IntPtr.Zero) continue;
            try
            {
                var regions = WeChatKeyService.EnumerateRegions(handle);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (_, data) in WeChatKeyService.ReadChunks(handle, regions, 4 << 20, 32))
                {
                    var text = Encoding.Latin1.GetString(data);
                    foreach (Match match in SeedCandidateRegex().Matches(text))
                    {
                        var candidate = match.Value;
                        if (!seen.Add(candidate)) continue;
                        if (IsValidSeed(candidate, wxid, sampleHead)) return candidate;
                    }
                }
            }
            catch
            {
                // Try the next Weixin process.
            }
            finally
            {
                WeChatKeyService.CloseProcessHandle(handle);
            }
        }
        return null;
    }

    private static bool IsValidSeed(string seed, string wxid, byte[] sampleHead)
    {
        try
        {
            var plain = Decrypt(sampleHead, DeriveKey(seed, wxid));
            return SniffExtension(plain) is not null || IsWxgf(plain);
        }
        catch
        {
            return false;
        }
    }

    private static byte[] DeriveKey(string seed, string wxid) =>
        MD5.HashData(Encoding.UTF8.GetBytes($"{seed}{wxid}EMOTICON"));

    private static byte[] Decrypt(byte[] data, byte[] key)
    {
        var length = data.Length / 16 * 16;
        if (length < 16) return [];
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = key;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        using var decryptor = aes.CreateDecryptor();
        var plain = decryptor.TransformFinalBlock(data, 0, length);
        var pad = plain[^1];
        if (pad is >= 1 and <= 16 && plain.Length >= pad)
        {
            var valid = true;
            for (var i = plain.Length - pad; i < plain.Length; i++)
            {
                if (plain[i] != pad) { valid = false; break; }
            }
            if (valid) return plain[..^pad];
        }
        return plain;
    }

    private static string? SniffExtension(byte[] data)
    {
        if (data.Length < 4) return null;
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return ".png";
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return ".jpg";
        if (data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8') return ".gif";
        if (data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F') return ".webp";
        return null;
    }

    private static bool IsWxgf(byte[] data) =>
        data.Length >= 4 && data[0] == 'w' && data[1] == 'x' && data[2] == 'g' && data[3] == 'f';

    private static string? FindSampleSticker(string accountDir)
    {
        try
        {
            var cacheDir = Path.Combine(accountDir, "cache");
            if (Directory.Exists(cacheDir))
            {
                foreach (var month in Directory.EnumerateDirectories(cacheDir))
                {
                    var emo = Path.Combine(month, "Emoticon");
                    if (!Directory.Exists(emo)) continue;
                    foreach (var file in Directory.EnumerateFiles(emo, "*", SearchOption.AllDirectories))
                    {
                        var info = new FileInfo(file);
                        if (info.Length >= 32 && info.Length % 16 == 0) return file;
                    }
                }
            }
            var persist = Path.Combine(accountDir, "business", "emoticon", "Persist");
            if (Directory.Exists(persist))
            {
                foreach (var file in Directory.EnumerateFiles(persist, "*", SearchOption.AllDirectories))
                {
                    var info = new FileInfo(file);
                    if (info.Length >= 32 && info.Length % 16 == 0) return file;
                }
            }
        }
        catch
        {
            // Ignore enumeration errors.
        }
        return null;
    }

    private static IEnumerable<string> FindStickerFiles(string accountDir, string md5)
    {
        var bucket = md5[..2];
        var candidates = new List<string>();
        try
        {
            var cacheDir = Path.Combine(accountDir, "cache");
            if (Directory.Exists(cacheDir))
            {
                foreach (var month in Directory.EnumerateDirectories(cacheDir))
                {
                    var path = Path.Combine(month, "Emoticon", bucket, md5);
                    if (File.Exists(path)) candidates.Add(path);
                }
            }
            var persist = Path.Combine(accountDir, "business", "emoticon", "Persist", bucket, md5);
            if (File.Exists(persist)) candidates.Add(persist);
            var thumb = Path.Combine(accountDir, "business", "emoticon", "Thumb", bucket, md5 + ".thumb");
            if (File.Exists(thumb)) candidates.Add(thumb);
        }
        catch
        {
            // Ignore enumeration errors.
        }
        return candidates;
    }

    private static byte[] ReadHead(string path, int count)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[count];
            var read = fs.Read(buffer, 0, count);
            return read == count ? buffer : buffer[..read];
        }
        catch
        {
            return [];
        }
    }
}
