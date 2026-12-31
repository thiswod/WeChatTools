using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace WeChatTools.Services.WeChat;

public sealed record DbKeyInfo(string RelativePath, string EncKeyHex, string SaltHex, long Size);

public sealed record KeyScanResult(
    IReadOnlyDictionary<string, DbKeyInfo> Keys,
    int TotalDatabases,
    int OpenedProcesses,
    double ElapsedSeconds);

/// <summary>
/// 只读扫描 Weixin.exe 进程内存，提取 WCDB Config.Cipher 中缓存的数据库密钥，
/// 并用 SQLCipher 第 1 页 HMAC 逐一验真。不写入、不注入目标进程。
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class WeChatKeyService
{
    public const int PageSize = 4096;
    public const int KeySize = 32;
    public const int SaltSize = 16;
    public const int HmacSize = 64;
    public const int ReserveSize = 80;
    public const int UsableSize = PageSize - ReserveSize;

    private const int BlobMax = 1024;
    private const long MaxUserAddress = 0x0000_7FFF_FFFF_FFFF;
    private const int ChunkSize = 8 << 20;

    private static readonly byte[] Needle = Encoding.ASCII.GetBytes("com.Tencent.WCDB.Config.Cipher");
    private static readonly byte[] Mask = Convert.FromHexString("d2c7442458020000004889442450488b450048844c2448488944254048584c24");

    [GeneratedRegex(@"[xX]'([0-9a-fA-F]{64,192})'")]
    private static partial Regex LiteralRegex();

    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, (DateTime At, KeyScanResult Result)> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(45);

    public static KeyScanResult ExtractKeys(string dbStorageDir, Action<string>? log = null, bool force = false)
    {
        lock (CacheGate)
        {
            if (!force && Cache.TryGetValue(dbStorageDir, out var cached) && DateTime.UtcNow - cached.At < CacheTtl)
                return cached.Result;
        }

        var result = ExtractKeysCore(dbStorageDir, log);
        if (result.Keys.Count > 0)
        {
            lock (CacheGate)
            {
                Cache[dbStorageDir] = (DateTime.UtcNow, result);
            }
        }
        return result;
    }

    public static void InvalidateCache()
    {
        lock (CacheGate) { Cache.Clear(); }
    }

    public static bool VerifyKey(byte[] encKey, byte[] page1)
    {
        if (encKey.Length != KeySize || page1.Length < PageSize) return false;

        Span<byte> macSalt = stackalloc byte[SaltSize];
        for (var i = 0; i < SaltSize; i++) macSalt[i] = (byte)(page1[i] ^ 0x3A);

        var macKey = Rfc2898DeriveBytes.Pbkdf2(encKey, macSalt, 2, HashAlgorithmName.SHA512, KeySize);
        using var hmac = new HMACSHA512(macKey);
        hmac.TransformBlock(page1, SaltSize, UsableSize, null, 0);
        var pgno = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(pgno, 1);
        hmac.TransformFinalBlock(pgno, 0, 4);
        return hmac.Hash is not null && hmac.Hash.AsSpan().SequenceEqual(page1.AsSpan(PageSize - HmacSize, HmacSize));
    }

    public static List<(string Rel, string Path, long Size, byte[] Page1, string SaltHex)> CollectDatabases(string dbStorageDir)
    {
        var list = new List<(string, string, long, byte[], string)>();
        if (!Directory.Exists(dbStorageDir)) return list;

        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var path in Directory.EnumerateFiles(dbStorageDir, "*.db", options))
        {
            var name = Path.GetFileName(path);
            if (name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) || name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var info = new FileInfo(path);
                if (info.Length < PageSize) continue;
                var page1 = new byte[PageSize];
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.ReadAtLeast(page1, PageSize, throwOnEndOfStream: false) < PageSize) continue;
                var rel = Path.GetRelativePath(dbStorageDir, path);
                list.Add((rel, path, info.Length, page1, Convert.ToHexString(page1.AsSpan(0, SaltSize)).ToLowerInvariant()));
            }
            catch
            {
                // Skip files that cannot be read right now.
            }
        }
        return list;
    }

    private static KeyScanResult ExtractKeysCore(string dbStorageDir, Action<string>? log)
    {
        var sw = Stopwatch.StartNew();
        var databases = CollectDatabases(dbStorageDir);
        var salts = new Dictionary<string, List<(string Rel, string Path, long Size, byte[] Page1, string SaltHex)>>(StringComparer.Ordinal);
        foreach (var db in databases)
        {
            if (!salts.TryGetValue(db.SaltHex, out var group))
            {
                group = [];
                salts[db.SaltHex] = group;
            }
            group.Add(db);
        }

        var keyMap = new Dictionary<string, DbKeyInfo>(StringComparer.OrdinalIgnoreCase);
        if (databases.Count == 0)
            return new KeyScanResult(keyMap, 0, 0, sw.Elapsed.TotalSeconds);

        log?.Invoke($"发现 {databases.Count} 个加密数据库，准备扫描微信进程内存…");

        var processes = new List<(int Pid, long Memory)>();
        foreach (var process in Process.GetProcessesByName("Weixin"))
        {
            try { processes.Add((process.Id, process.WorkingSet64)); }
            catch { /* process exited */ }
            finally { process.Dispose(); }
        }
        processes.Sort((a, b) => b.Memory.CompareTo(a.Memory));

        var opened = 0;
        var remaining = new HashSet<string>(salts.Keys, StringComparer.Ordinal);

        foreach (var (pid, memory) in processes)
        {
            if (remaining.Count == 0) break;
            var handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, pid);
            if (handle == IntPtr.Zero)
            {
                log?.Invoke($"无法打开微信进程 PID={pid}（错误码 {Marshal.GetLastWin32Error()}），跳过");
                continue;
            }
            opened++;
            try
            {
                var regions = EnumerateRegions(handle);
                var needleAddresses = FindNeedleAddresses(handle, regions);
                if (needleAddresses.Count == 0) continue;

                log?.Invoke($"在 PID={pid} 中定位到 {needleAddresses.Count} 处 Config.Cipher 特征，正在解析密钥…");
                ScanConfigCipher(handle, regions, needleAddresses, salts, keyMap, remaining);
            }
            catch (Exception ex)
            {
                log?.Invoke($"扫描 PID={pid} 时出错：{ex.Message}");
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        if (keyMap.Count == 0)
        {
            log?.Invoke("未在 Config.Cipher 中找到密钥，尝试旧版内存特征扫描…");
            foreach (var (pid, _) in processes)
            {
                if (remaining.Count == 0) break;
                var handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, pid);
                if (handle == IntPtr.Zero) continue;
                try
                {
                    var regions = EnumerateRegions(handle);
                    ScanLegacyLiterals(handle, regions, salts, keyMap, remaining);
                }
                finally
                {
                    CloseHandle(handle);
                }
            }
        }

        sw.Stop();
        return new KeyScanResult(keyMap, databases.Count, opened, sw.Elapsed.TotalSeconds);
    }

    private static void ScanConfigCipher(
        IntPtr handle,
        List<(long Base, long Size)> regions,
        HashSet<long> needleAddresses,
        Dictionary<string, List<(string Rel, string Path, long Size, byte[] Page1, string SaltHex)>> salts,
        Dictionary<string, DbKeyInfo> keyMap,
        HashSet<string> remaining)
    {
        var pairs = new List<byte[]>(needleAddresses.Count);
        foreach (var address in needleAddresses)
        {
            var pattern = new byte[16];
            BinaryPrimitives.WriteInt64LittleEndian(pattern.AsSpan(0, 8), address);
            BinaryPrimitives.WriteInt64LittleEndian(pattern.AsSpan(8, 8), Needle.Length);
            pairs.Add(pattern);
        }

        var seenBlobs = new HashSet<(long, long)>();
        var seenCandidates = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (baseAddress, data) in ReadChunks(handle, regions, ChunkSize, 0x80))
        {
            if (remaining.Count == 0) break;
            var span = data.AsSpan();
            foreach (var pattern in pairs)
            {
                var pos = 0;
                while (pos < span.Length)
                {
                    var idx = span[pos..].IndexOf(pattern);
                    if (idx < 0) break;
                    var qaddr = baseAddress + pos + idx;
                    pos += idx + 1;

                    var node = ReadMemory(handle, qaddr - 0x10, 0x50);
                    if (node is null || node.Length < 0x40) continue;
                    if (!needleAddresses.Contains(BinaryPrimitives.ReadInt64LittleEndian(node.AsSpan(0x10, 8)))) continue;
                    if (BinaryPrimitives.ReadInt64LittleEndian(node.AsSpan(0x18, 8)) != Needle.Length) continue;

                    var configPtr = BinaryPrimitives.ReadInt64LittleEndian(node.AsSpan(0x28, 8));
                    if (configPtr < 0x10000 || configPtr >= MaxUserAddress) continue;

                    var obj = ReadMemory(handle, configPtr + 0x88, 0x28);
                    if (obj is null || obj.Length < 0x18) continue;

                    var dataPtr = BinaryPrimitives.ReadInt64LittleEndian(obj.AsSpan(0x8, 8));
                    var dataLen = BinaryPrimitives.ReadInt64LittleEndian(obj.AsSpan(0x10, 8));
                    if (dataLen <= 0 || dataLen > BlobMax || dataPtr < 0x10000 || dataPtr >= MaxUserAddress) continue;
                    if (!seenBlobs.Add((dataPtr, dataLen))) continue;

                    var blob = ReadMemory(handle, dataPtr, (int)dataLen);
                    if (blob is null || blob.Length != dataLen) continue;

                    var decoded = new byte[blob.Length];
                    for (var i = 0; i < blob.Length; i++) decoded[i] = (byte)(blob[i] ^ Mask[i % Mask.Length]);

                    var text = Encoding.ASCII.GetString(decoded);
                    foreach (Match match in LiteralRegex().Matches(text))
                    {
                        var run = match.Groups[1].Value.ToLowerInvariant();
                        if (run.Length < 96) continue;
                        if (!seenCandidates.Add(run)) continue;
                        TryCandidate(run, salts, keyMap, remaining);
                    }
                }
            }
        }
    }

    private static void ScanLegacyLiterals(
        IntPtr handle,
        List<(long Base, long Size)> regions,
        Dictionary<string, List<(string Rel, string Path, long Size, byte[] Page1, string SaltHex)>> salts,
        Dictionary<string, DbKeyInfo> keyMap,
        HashSet<string> remaining)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, data) in ReadChunks(handle, regions, ChunkSize, 256))
        {
            if (remaining.Count == 0) break;
            var text = Encoding.Latin1.GetString(data);
            foreach (Match match in LiteralRegex().Matches(text))
            {
                var run = match.Groups[1].Value.ToLowerInvariant();
                if (run.Length < 96) continue;
                if (!seen.Add(run)) continue;
                TryCandidate(run, salts, keyMap, remaining);
            }
        }
    }

    private static void TryCandidate(
        string run,
        Dictionary<string, List<(string Rel, string Path, long Size, byte[] Page1, string SaltHex)>> salts,
        Dictionary<string, DbKeyInfo> keyMap,
        HashSet<string> remaining)
    {
        var starts = new List<int> { 0 };
        if (run.Length > 96)
        {
            for (var start = 0; start + 64 <= run.Length; start += 32) starts.Add(start);
            starts.Add(run.Length - 64);
        }

        foreach (var start in starts.Distinct())
        {
            if (start < 0 || start + 64 > run.Length) continue;
            if (start + 96 > run.Length) continue;
            var keyHex = run.Substring(start, 64);
            var saltHex = run.Substring(start + 64, 32);
            if (!remaining.Contains(saltHex)) continue;
            if (!salts.TryGetValue(saltHex, out var group)) continue;

            byte[] key;
            try { key = Convert.FromHexString(keyHex); }
            catch { continue; }
            if (key.Length != KeySize) continue;

            var matched = false;
            foreach (var db in group)
            {
                if (keyMap.ContainsKey(db.Rel)) continue;
                if (!VerifyKey(key, db.Page1)) continue;
                keyMap[db.Rel] = new DbKeyInfo(db.Rel, keyHex, saltHex, db.Size);
                matched = true;
            }
            if (matched) remaining.Remove(saltHex);
        }
    }

    internal static List<(long Base, long Size)> EnumerateRegions(IntPtr handle)
    {
        var regions = new List<(long, long)>();
        long address = 0;
        var mbi = new MemoryBasicInformation();
        var size = Marshal.SizeOf<MemoryBasicInformation>();
        while (address < MaxUserAddress)
        {
            if (VirtualQueryEx(handle, new IntPtr(address), out mbi, size) == IntPtr.Zero) break;
            var baseAddress = mbi.BaseAddress.ToInt64();
            var regionSize = mbi.RegionSize.ToInt64();
            if (mbi.State == MemCommit && IsReadable(mbi.Protect) && regionSize > 0 && regionSize <= 1L << 30)
                regions.Add((baseAddress, regionSize));
            var next = baseAddress + regionSize;
            if (next <= address) break;
            address = next;
        }
        return regions;
    }

    private static bool IsReadable(uint protect) => protect is 0x02 or 0x04 or 0x08 or 0x10 or 0x20 or 0x40 or 0x80;

    private static HashSet<long> FindNeedleAddresses(IntPtr handle, List<(long Base, long Size)> regions)
    {
        var addresses = new HashSet<long>();
        foreach (var (baseAddress, data) in ReadChunks(handle, regions, ChunkSize, Needle.Length - 1))
        {
            var span = data.AsSpan();
            var pos = 0;
            while (pos < span.Length)
            {
                var idx = span[pos..].IndexOf(Needle);
                if (idx < 0) break;
                addresses.Add(baseAddress + pos + idx);
                pos += idx + 1;
            }
        }
        return addresses;
    }

    internal static IEnumerable<(long Base, byte[] Data)> ReadChunks(IntPtr handle, List<(long Base, long Size)> regions, int chunkSize, int overlap)
    {
        var buffer = new byte[chunkSize];
        foreach (var (baseAddress, size) in regions)
        {
            long offset = 0;
            while (offset < size)
            {
                var toRead = (int)Math.Min(chunkSize, size - offset);
                var ok = ReadProcessMemory(handle, new IntPtr(baseAddress + offset), buffer, toRead, out var read);
                var got = ok ? (int)read.ToInt64() : 0;
                if (got <= 0) break;
                var data = new byte[got];
                Buffer.BlockCopy(buffer, 0, data, 0, got);
                yield return (baseAddress + offset, data);
                if (got < toRead) break;
                offset += Math.Max(1, toRead - overlap);
            }
        }
    }

    private static byte[]? ReadMemory(IntPtr handle, long address, int size)
    {
        if (size <= 0 || address < 0x10000 || address >= MaxUserAddress) return null;
        var buffer = new byte[size];
        if (!ReadProcessMemory(handle, new IntPtr(address), buffer, size, out var read)) return null;
        return read.ToInt64() == size ? buffer : null;
    }

    internal static int ReadChunk(IntPtr handle, long address, byte[] buffer, int size)
    {
        if (size <= 0 || address < 0x10000 || address >= MaxUserAddress) return 0;
        return ReadProcessMemory(handle, new IntPtr(address), buffer, size, out var read) ? (int)read.ToInt64() : 0;
    }

    internal static IntPtr OpenProcessForRead(int pid) => OpenProcess(ProcessVmRead | ProcessQueryInformation, false, pid);

    internal static void CloseProcessHandle(IntPtr handle) => CloseHandle(handle);

    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint MemCommit = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public IntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr baseAddress, [Out] byte[] buffer, int size, out IntPtr bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualQueryEx(IntPtr process, IntPtr address, out MemoryBasicInformation info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
