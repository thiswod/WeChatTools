using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace WeChatTools.Services.WeChat;

/// <summary>
/// 解密微信 4.x 本地图片：msg/attach/&lt;会话hash&gt;/&lt;年-月&gt;/Img/&lt;md5&gt;.dat 为 V2 格式
/// （[6B 魔数][4B AES 段长][4B XOR 段长][1B 填充] + AES-128-ECB 段 + 明文段 + XOR 段）。
/// AES 密钥是 16 位字母数字，只在微信解码图片时短暂出现在 Weixin.exe 内存里，
/// 因此需要一边在微信里点开图片、一边扫描内存抓取，抓到后缓存到账号缓存目录。
/// 消息与 .dat 的对应关系按明文长度（消息 XML 的 length / cdnthumblength）匹配。
/// </summary>
public static class ImageService
{
    private static readonly byte[] V2Magic = [0x07, 0x08, 0x56, 0x32, 0x08, 0x07];
    private static readonly byte[] V1Magic = [0x07, 0x08, 0x56, 0x31, 0x08, 0x07];
    private static readonly byte[] V1Key = Encoding.ASCII.GetBytes("cfcd208495d565ef");
    private static readonly byte[] JpegEnd = [0xFF, 0xD9];
    private static readonly byte[] PngEnd = [0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (DateTime At, Dictionary<long, List<(string Path, string Month)>> Index)> IndexCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan IndexTtl = TimeSpan.FromSeconds(60);
    private static readonly bool[] AlnumTable = BuildAlnumTable();

    private static bool[] BuildAlnumTable()
    {
        var table = new bool[256];
        for (var c = '0'; c <= '9'; c++) table[c] = true;
        for (var c = 'A'; c <= 'Z'; c++) table[c] = true;
        for (var c = 'a'; c <= 'z'; c++) table[c] = true;
        return table;
    }

    public static string KeyFile(string wxid) => Path.Combine(ChatStore.GetCacheDir(wxid), "imgkey.txt");

    public static string ImageCacheDir(string wxid) => Path.Combine(ChatStore.GetCacheDir(wxid), "images");

    public static string? FindImageKey(WeChatAccount account, Action<string>? log = null)
    {
        var cipher = FindSampleCipher(account.AccountDir);
        if (cipher is null) return null;

        var keyFile = KeyFile(account.Wxid);
        try
        {
            if (File.Exists(keyFile))
            {
                var saved = NormalizeKey(File.ReadAllText(keyFile).Trim(), cipher);
                if (saved is not null)
                {
                    SaveKey(keyFile, saved);
                    return saved;
                }
            }
        }
        catch
        {
            // Ignore unreadable key cache and rescan memory.
        }

        log?.Invoke("正在从微信进程内存中查找图片密钥…");
        var key = ScanMemory(cipher, CancellationToken.None, log);
        if (key is not null) SaveKey(keyFile, key);
        return key;
    }

    public static string? WatchImageKey(WeChatAccount account, TimeSpan timeout, Action<string>? log = null, CancellationToken ct = default)
    {
        var cipher = FindSampleCipher(account.AccountDir);
        if (cipher is null) return null;
        var keyFile = KeyFile(account.Wxid);
        try
        {
            if (File.Exists(keyFile))
            {
                var saved = NormalizeKey(File.ReadAllText(keyFile).Trim(), cipher);
                if (saved is not null)
                {
                    SaveKey(keyFile, saved);
                    return saved;
                }
            }
        }
        catch
        {
            // Ignore unreadable key cache and rescan memory.
        }

        var deadline = DateTime.UtcNow + timeout;
        var lastNotice = DateTime.UtcNow;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var key = ScanMemory(cipher, ct, log);
            if (key is not null)
            {
                SaveKey(keyFile, key);
                return key;
            }
            if (DateTime.UtcNow - lastNotice >= TimeSpan.FromSeconds(15))
            {
                lastNotice = DateTime.UtcNow;
                var left = Math.Max(0, (int)(deadline - DateTime.UtcNow).TotalSeconds);
                log?.Invoke($"仍在等待图片密钥（剩余 {left} 秒）：请在微信里点开任意一张聊天图片…");
            }
            ct.WaitHandle.WaitOne(200);
        }
        return null;
    }

    public static (string Src, long Bytes)? ExportImage(WeChatAccount account, string key, string targetDir, string chatUsername, long timestamp, long? length, long? hdLength, long? thumbLength, string? md5)
    {
        var decoded = DecodeImage(account, key, chatUsername, timestamp, length, hdLength, thumbLength, md5);
        if (decoded is null) return null;
        var outDir = Path.Combine(targetDir, "images");
        Directory.CreateDirectory(outDir);
        var name = Path.GetFileName(decoded);
        var dest = Path.Combine(outDir, name);
        if (!File.Exists(dest) || new FileInfo(dest).Length != new FileInfo(decoded).Length)
            File.Copy(decoded, dest, overwrite: true);
        return ("images/" + name, new FileInfo(dest).Length);
    }

    public static string? DecodeImage(WeChatAccount account, string key, string chatUsername, long timestamp, long? length, long? hdLength, long? thumbLength, string? md5)
    {
        var cacheDir = ImageCacheDir(account.Wxid);
        Directory.CreateDirectory(cacheDir);
        var stem = !string.IsNullOrEmpty(md5) && md5.Length == 32 && md5.All(Uri.IsHexDigit) ? md5.ToLowerInvariant() : null;
        if (stem is not null)
        {
            foreach (var ext in new[] { ".jpg", ".png", ".gif", ".webp" })
            {
                var existing = Path.Combine(cacheDir, stem + ext);
                if (File.Exists(existing) && new FileInfo(existing).Length > 0) return existing;
            }
        }

        var dat = FindDat(account.AccountDir, chatUsername, timestamp, length, hdLength, thumbLength);
        if (dat is null) return null;
        byte[] raw;
        try { raw = File.ReadAllBytes(dat); }
        catch { return null; }

        var plain = DecodeDat(raw, Encoding.ASCII.GetBytes(key));
        if (plain is null) return null;

        var ext2 = SniffExtension(plain);
        if (ext2 is null && IsWxgf(plain))
        {
            var converted = DecodeWxgf(plain, cacheDir, stem ?? ("img_" + (length ?? plain.Length)));
            if (converted is not null) return converted;
        }
        if (ext2 is null) return null;

        var name = (stem ?? ("img_" + (length ?? plain.Length))) + ext2;
        var dest = Path.Combine(cacheDir, name);
        File.WriteAllBytes(dest, plain);
        return dest;
    }

    private static void SaveKey(string keyFile, string key)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(keyFile)!);
            File.WriteAllText(keyFile, key);
        }
        catch
        {
            // Key cache is optional.
        }
    }

    private static string? NormalizeKey(string key, byte[] cipher)
    {
        if (key.Length == 16 && IsValidKey(key, cipher)) return key;
        if (key.Length == 32 && key.All(char.IsAsciiLetterOrDigit))
        {
            if (IsValidKey(key[..16], cipher)) return key[..16];
            if (IsValidKey(key, cipher)) return key;
        }
        return null;
    }

    private static bool IsValidKey(string key, byte[] cipher)
    {
        if (key.Length is not (16 or 32) || !key.All(char.IsAsciiLetterOrDigit)) return false;
        using var aes = Aes.Create();
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        return TryKey(Encoding.ASCII.GetBytes(key), key.Length, cipher, aes, out var matched) && matched == key.Length;
    }

    private static byte[]? FindSampleCipher(string accountDir)
    {
        try
        {
            var attach = Path.Combine(accountDir, "msg", "attach");
            if (!Directory.Exists(attach)) return null;
            string? best = null;
            var bestTime = DateTime.MinValue;
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var chatDir in Directory.EnumerateDirectories(attach, "*", options))
            {
                foreach (var monthDir in Directory.EnumerateDirectories(chatDir, "*", options))
                {
                    var imgDir = Path.Combine(monthDir, "Img");
                    if (!Directory.Exists(imgDir)) continue;
                    foreach (var file in Directory.EnumerateFiles(imgDir, "*.dat", options))
                    {
                        try
                        {
                            var info = new FileInfo(file);
                            if (info.Length < 32 || info.LastWriteTimeUtc <= bestTime) continue;
                            bestTime = info.LastWriteTimeUtc;
                            best = file;
                        }
                        catch
                        {
                            // Skip files that disappear while enumerating.
                        }
                    }
                }
            }
            if (best is null) return null;
            var head = new byte[31];
            using var fs = File.OpenRead(best);
            if (fs.Read(head, 0, 31) < 31) return null;
            if (!head.AsSpan(0, 6).SequenceEqual(V2Magic) && !head.AsSpan(0, 6).SequenceEqual(V1Magic)) return null;
            return head[15..31];
        }
        catch
        {
            return null;
        }
    }

    private static string? ScanMemory(byte[] cipher, CancellationToken ct, Action<string>? log = null)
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
        if (processes.Count == 0) return null;

        var sw = Stopwatch.StartNew();
        long totalBytes = 0;
        long totalCandidates = 0;
        string? found = null;
        var gate = new object();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            Parallel.ForEach(
                processes,
                new ParallelOptions { CancellationToken = cts.Token, MaxDegreeOfParallelism = Math.Min(processes.Count, Environment.ProcessorCount) },
                (proc, state) =>
                {
                    if (!OperatingSystem.IsWindows()) return;
                    var handle = WeChatKeyService.OpenProcessForRead(proc.Pid);
                    if (handle == IntPtr.Zero) return;
                    try
                    {
                        var regions = WeChatKeyService.EnumerateRegions(handle);
                        var buffer = new byte[8 << 20];
                        using var aes = Aes.Create();
                        aes.Mode = CipherMode.ECB;
                        aes.Padding = PaddingMode.None;
                        var key16 = new byte[16];
                        var key32 = new byte[32];
                        long bytes = 0;
                        long candidates = 0;
                        foreach (var (baseAddress, size) in regions)
                        {
                            long offset = 0;
                            while (offset < size)
                            {
                                if (cts.IsCancellationRequested) return;
                                var toRead = (int)Math.Min(buffer.Length, size - offset);
                                var got = WeChatKeyService.ReadChunk(handle, baseAddress + offset, buffer, toRead);
                                if (got <= 0) break;
                                bytes += got;
                                var key = ScanBuffer(buffer, got, cipher, aes, key16, key32, ref candidates);
                                if (key is not null)
                                {
                                    lock (gate) { found ??= key; }
                                    cts.Cancel();
                                    return;
                                }
                                if (got < toRead) break;
                                offset += Math.Max(1, toRead - 64);
                            }
                        }
                        Interlocked.Add(ref totalBytes, bytes);
                        Interlocked.Add(ref totalCandidates, candidates);
                    }
                    catch (OperationCanceledException)
                    {
                        // Another process found the key.
                    }
                    catch
                    {
                        // Try the next Weixin process.
                    }
                    finally
                    {
                        WeChatKeyService.CloseProcessHandle(handle);
                    }
                });
        }
        catch (OperationCanceledException)
        {
            // Parallel.ForEach was cancelled after a key was found.
        }
        ct.ThrowIfCancellationRequested();
        if (found is null && log is not null)
            log($"图片密钥扫描完成：{totalBytes / (1 << 20)} MB，{totalCandidates} 个候选，耗时 {sw.Elapsed.TotalSeconds:F1} 秒");
        return found;
    }

    private static string? ScanBuffer(byte[] data, int length, byte[] cipher, Aes aes, byte[] key16, byte[] key32, ref long candidates)
    {
        var table = AlnumTable;
        var i = 0;
        while (i < length)
        {
            while (i < length && !table[data[i]]) i++;
            var start = i;
            while (i < length && table[data[i]]) i++;
            var len = i - start;
            if (len == 16)
            {
                candidates++;
                Buffer.BlockCopy(data, start, key16, 0, 16);
                if (TryKey(key16, 16, cipher, aes, out _)) return Encoding.ASCII.GetString(data, start, 16);
            }
            else if (len == 32)
            {
                candidates++;
                Buffer.BlockCopy(data, start, key32, 0, 32);
                if (TryKey(key32, 32, cipher, aes, out var matched)) return Encoding.ASCII.GetString(data, start, matched);
            }
        }
        return null;
    }

    private static bool TryKey(byte[] key, int length, byte[] cipher, Aes aes, out int matchedLength)
    {
        matchedLength = 0;
        Span<byte> plain = stackalloc byte[16];
        if (length == 16)
        {
            aes.Key = key;
            if (aes.TryDecryptEcb(cipher, plain, PaddingMode.None, out var written) && written == 16 && HasImageMagic(plain))
            {
                matchedLength = 16;
                return true;
            }
            return false;
        }
        if (length == 32)
        {
            aes.Key = key.AsSpan(0, 16).ToArray();
            if (aes.TryDecryptEcb(cipher, plain, PaddingMode.None, out var w1) && w1 == 16 && HasImageMagic(plain))
            {
                matchedLength = 16;
                return true;
            }
            aes.Key = key;
            if (aes.TryDecryptEcb(cipher, plain, PaddingMode.None, out var w2) && w2 == 16 && HasImageMagic(plain))
            {
                matchedLength = 32;
                return true;
            }
            return false;
        }
        return false;
    }

    private static bool HasImageMagic(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) return false;
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return true;
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return true;
        if (data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F') return true;
        if (data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8') return true;
        if (data[0] == 'w' && data[1] == 'x' && data[2] == 'g' && data[3] == 'f') return true;
        return false;
    }

    private static byte[]? DecodeDat(byte[] raw, byte[] key)
    {
        if (raw.Length < 32) return null;
        var magic = raw.AsSpan(0, 6);
        var isV2 = magic.SequenceEqual(V2Magic);
        if (!isV2 && !magic.SequenceEqual(V1Magic)) return null;
        var aesSize = BitConverter.ToUInt32(raw, 6);
        var xorSize = BitConverter.ToUInt32(raw, 10);
        var off = 15;
        var padSize = 16 - (int)(aesSize % 16);
        var aligned = (int)aesSize + padSize;
        if (aligned <= 0 || off + aligned > raw.Length) return null;

        byte[] dec;
        using (var aes = Aes.Create())
        {
            aes.Key = isV2 ? key : V1Key;
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            dec = aes.DecryptEcb(raw.AsSpan(off, aligned), PaddingMode.None);
        }
        var pad = dec[^1];
        if (pad is >= 1 and <= 16 && dec.Length >= pad && dec.AsSpan(dec.Length - pad).IndexOfAnyExcept(pad) < 0)
            dec = dec[..^pad];

        off += aligned;
        var midLen = raw.Length - off - (int)xorSize;
        if (midLen < 0) return null;
        var mid = raw.AsSpan(off, midLen);
        var tail = raw.AsSpan(off + midLen, (int)xorSize);

        var candidates = new List<byte> { 0xA5, 0xF3 };
        if (tail.Length > 0)
        {
            candidates.Add((byte)(tail[^1] ^ 0xD9));
            candidates.Add((byte)(tail[^1] ^ 0x82));
            candidates.Add((byte)(tail[^1] ^ 0x3B));
        }
        foreach (var k in candidates.Distinct())
        {
            var outBuf = new byte[dec.Length + mid.Length + tail.Length];
            dec.CopyTo(outBuf, 0);
            mid.CopyTo(outBuf.AsSpan(dec.Length));
            for (var i = 0; i < tail.Length; i++) outBuf[dec.Length + mid.Length + i] = (byte)(tail[i] ^ k);
            if (IsCompleteImage(outBuf)) return outBuf;
        }
        return null;
    }

    private static bool IsCompleteImage(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12) return false;
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            var tailStart = Math.Max(0, data.Length - 32);
            return data[tailStart..].IndexOf(JpegEnd) >= 0;
        }
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            return data.EndsWith(PngEnd);
        if (data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8')
            return data[^1] == 0x3B;
        if (data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F')
            return data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P';
        if (data[0] == 'w' && data[1] == 'x' && data[2] == 'g' && data[3] == 'f')
            return true;
        return false;
    }

    private static string? FindDat(string accountDir, string chatUsername, long timestamp, long? length, long? hdLength, long? thumbLength)
    {
        var index = GetImageIndex(accountDir, chatUsername);
        var month = DateTimeOffset.FromUnixTimeSeconds(timestamp).ToLocalTime().ToString("yyyy-MM");
        var queries = new (long? Size, int Mode)[]
        {
            (length, 0),
            (hdLength, 1),
            (thumbLength, 2),
        };
        foreach (var (size, mode) in queries)
        {
            if (size is not > 0 || !index.TryGetValue(size.Value, out var list) || list.Count == 0) continue;
            var best = list
                .OrderBy(x => x.Month == month ? 0 : 1)
                .ThenBy(x => SuffixRank(x.Path, mode))
                .First();
            return best.Path;
        }
        return null;
    }

    private static int SuffixRank(string path, int mode)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var isThumb = name.EndsWith("_t", StringComparison.OrdinalIgnoreCase);
        var isHd = name.EndsWith("_h", StringComparison.OrdinalIgnoreCase);
        return mode switch
        {
            1 => isHd ? 0 : 1,
            2 => isThumb ? 0 : 1,
            _ => !isThumb && !isHd ? 0 : 1,
        };
    }

    private static Dictionary<long, List<(string Path, string Month)>> GetImageIndex(string accountDir, string chatUsername)
    {
        var key = accountDir + "|" + chatUsername;
        lock (Gate)
        {
            if (IndexCache.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.At < IndexTtl)
                return cached.Index;
        }

        var index = new Dictionary<long, List<(string, string)>>();
        var dir = Path.Combine(accountDir, "msg", "attach", ChatStore.Md5Hex(chatUsername));
        if (Directory.Exists(dir))
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            try
            {
                foreach (var monthDir in Directory.EnumerateDirectories(dir, "*", options))
                {
                    var imgDir = Path.Combine(monthDir, "Img");
                    if (!Directory.Exists(imgDir)) continue;
                    var month = Path.GetFileName(monthDir);
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(imgDir, "*.dat", options))
                        {
                            var size = PlainSize(file);
                            if (size is null) continue;
                            if (!index.TryGetValue(size.Value, out var list)) index[size.Value] = list = [];
                            list.Add((file, month));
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
        lock (Gate) { IndexCache[key] = (DateTime.UtcNow, index); }
        return index;
    }

    private static long? PlainSize(string path)
    {
        try
        {
            var info = new FileInfo(path);
            Span<byte> head = stackalloc byte[15];
            using var fs = File.OpenRead(path);
            if (fs.Read(head) < 15) return null;
            if (!head[..6].SequenceEqual(V2Magic) && !head[..6].SequenceEqual(V1Magic)) return null;
            var aesSize = BitConverter.ToUInt32(head[6..10]);
            var xorSize = BitConverter.ToUInt32(head[10..14]);
            var aligned = aesSize + (16 - aesSize % 16);
            var mid = info.Length - 15 - aligned - xorSize;
            return mid >= 0 ? aesSize + mid + xorSize : null;
        }
        catch
        {
            return null;
        }
    }

    public static byte[]? DecryptDat(byte[] raw, string key) => DecodeDat(raw, Encoding.ASCII.GetBytes(key));

    public static string? SniffExtension(byte[] data)
    {
        if (data.Length < 4) return null;
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return ".png";
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return ".jpg";
        if (data[0] == 'G' && data[1] == 'I' && data[2] == 'F' && data[3] == '8') return ".gif";
        if (data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F') return ".webp";
        return null;
    }

    public static bool IsWxgf(byte[] data) =>
        data.Length >= 4 && data[0] == 'w' && data[1] == 'x' && data[2] == 'g' && data[3] == 'f';

    public static (int Width, int Height)? GetImageSize(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var head = new byte[32];
            if (fs.Read(head, 0, head.Length) < 16) return null;
            if (head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47)
            {
                var w = (head[16] << 24) | (head[17] << 16) | (head[18] << 8) | head[19];
                var h = (head[20] << 24) | (head[21] << 16) | (head[22] << 8) | head[23];
                return w > 0 && h > 0 ? (w, h) : null;
            }
            if (head[0] == 'G' && head[1] == 'I' && head[2] == 'F')
            {
                var w = head[6] | (head[7] << 8);
                var h = head[8] | (head[9] << 8);
                return w > 0 && h > 0 ? (w, h) : null;
            }
            if (head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F'
                && head[8] == 'W' && head[9] == 'E' && head[10] == 'B' && head[11] == 'P')
            {
                var fourcc = Encoding.ASCII.GetString(head, 12, 4);
                if (fourcc == "VP8X" && head.Length >= 30)
                {
                    var w = 1 + (head[24] | (head[25] << 8) | (head[26] << 16));
                    var h = 1 + (head[27] | (head[28] << 8) | (head[29] << 16));
                    return (w, h);
                }
                if (fourcc == "VP8 " && head.Length >= 30)
                {
                    var w = (head[26] | (head[27] << 8)) & 0x3FFF;
                    var h = (head[28] | (head[29] << 8)) & 0x3FFF;
                    return w > 0 && h > 0 ? (w, h) : null;
                }
                if (fourcc == "VP8L" && head.Length >= 25)
                {
                    var bits = head[21] | (head[22] << 8) | (head[23] << 16) | (head[24] << 24);
                    var w = (bits & 0x3FFF) + 1;
                    var h = ((bits >> 14) & 0x3FFF) + 1;
                    return (w, h);
                }
                return null;
            }
            if (head[0] == 0xFF && head[1] == 0xD8)
            {
                fs.Position = 2;
                while (fs.Position < fs.Length - 4)
                {
                    if (fs.ReadByte() != 0xFF) continue;
                    var marker = fs.ReadByte();
                    while (marker == 0xFF) marker = fs.ReadByte();
                    if (marker is 0xD8 or 0xD9 or 0x01 or (>= 0xD0 and <= 0xD7)) continue;
                    if (marker == 0xDA) break;
                    var hi = fs.ReadByte();
                    var lo = fs.ReadByte();
                    if (hi < 0 || lo < 0) break;
                    var len = (hi << 8) | lo;
                    if (len < 2) break;
                    if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
                    {
                        fs.ReadByte();
                        var hHi = fs.ReadByte();
                        var hLo = fs.ReadByte();
                        var wHi = fs.ReadByte();
                        var wLo = fs.ReadByte();
                        if (hHi < 0 || hLo < 0 || wHi < 0 || wLo < 0) break;
                        var w = (wHi << 8) | wLo;
                        var h = (hHi << 8) | hLo;
                        return w > 0 && h > 0 ? (w, h) : null;
                    }
                    fs.Position += len - 2;
                }
            }
        }
        catch
        {
            // Fall through to null for unreadable or unsupported files.
        }
        return null;
    }

    public static byte[]? ConvertWxgf(byte[] plain)
    {
        var ffmpeg = StickerService.FindFfmpeg();
        if (ffmpeg is null || plain.Length < 24) return null;
        var headerLength = plain[4];
        if (headerLength < 16 || headerLength >= plain.Length) return null;
        var tempDir = Path.Combine(Path.GetTempPath(), "WeChatTools");
        Directory.CreateDirectory(tempDir);
        var id = Guid.NewGuid().ToString("N");
        var tempHevc = Path.Combine(tempDir, id + ".hevc");
        var png = Path.Combine(tempDir, id + ".png");
        try
        {
            File.WriteAllBytes(tempHevc, plain[headerLength..]);
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ffmpeg,
                    Arguments = $"-y -loglevel error -f hevc -i \"{tempHevc}\" -frames:v 1 \"{png}\"",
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
            return File.Exists(png) && new FileInfo(png).Length > 0 ? File.ReadAllBytes(png) : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { if (File.Exists(tempHevc)) File.Delete(tempHevc); } catch { }
            try { if (File.Exists(png)) File.Delete(png); } catch { }
        }
    }

    private static string? DecodeWxgf(byte[] plain, string cacheDir, string stem)
    {
        var ffmpeg = StickerService.FindFfmpeg();
        if (ffmpeg is null || plain.Length < 24) return null;
        var headerLength = plain[4];
        if (headerLength < 16 || headerLength >= plain.Length) return null;
        var tempHevc = Path.Combine(cacheDir, stem + ".hevc.tmp");
        try
        {
            File.WriteAllBytes(tempHevc, plain[headerLength..]);
            var png = Path.Combine(cacheDir, stem + ".png");
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ffmpeg,
                    Arguments = $"-y -loglevel error -f hevc -i \"{tempHevc}\" -frames:v 1 \"{png}\"",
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
}
