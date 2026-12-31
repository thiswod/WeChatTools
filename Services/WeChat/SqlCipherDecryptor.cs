using System.Buffers.Binary;
using System.Security.Cryptography;

namespace WeChatTools.Services.WeChat;

/// <summary>
/// SQLCipher 4 页面解密（AES-256-CBC，页尾 80 字节保留区 = IV 16 + HMAC-SHA512 64），
/// 并合并同一目录下有效的 WAL 帧，得到最新的明文 SQLite 数据库。
/// </summary>
public static class SqlCipherDecryptor
{
    public const int PageSize = 4096;
    public const int UsableSize = 4016;
    public const int ReserveSize = 80;
    public const int SaltSize = 16;

    public static byte[] DecryptPage(byte[] key, ReadOnlySpan<byte> page, int pgno)
    {
        var output = new byte[PageSize];
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = page.Slice(UsableSize, 16).ToArray();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        using var transform = aes.CreateDecryptor();

        if (pgno == 1)
        {
            var plain = transform.TransformFinalBlock(page[16..UsableSize].ToArray(), 0, UsableSize - 16);
            "SQLite format 3\0"u8.CopyTo(output);
            plain.CopyTo(output, 16);
        }
        else
        {
            var plain = transform.TransformFinalBlock(page[..UsableSize].ToArray(), 0, UsableSize);
            plain.CopyTo(output, 0);
        }
        return output;
    }

    public static byte[] DeriveMacKey(byte[] encKey, ReadOnlySpan<byte> salt)
    {
        Span<byte> macSalt = stackalloc byte[SaltSize];
        for (var i = 0; i < SaltSize; i++) macSalt[i] = (byte)(salt[i] ^ 0x3A);
        return Rfc2898DeriveBytes.Pbkdf2(encKey, macSalt, 2, HashAlgorithmName.SHA512, 32);
    }

    public static bool VerifyPage(byte[] macKey, ReadOnlySpan<byte> page, int pgno)
    {
        if (page.Length < PageSize) return false;
        using var hmac = new HMACSHA512(macKey);
        var start = pgno == 1 ? SaltSize : 0;
        hmac.TransformBlock(page[start..(UsableSize + 16)].ToArray(), 0, UsableSize + 16 - start, null, 0);
        var pg = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(pg, (uint)pgno);
        hmac.TransformFinalBlock(pg, 0, 4);
        return hmac.Hash is not null && hmac.Hash.AsSpan().SequenceEqual(page.Slice(PageSize - 64, 64));
    }

    public static int DecryptDatabase(string sourcePath, string destPath, byte[] key, bool mergeWal = true)
        => DecryptDatabase(sourcePath, destPath, key, mergeWal, out _, out _, out _, out _);

    public static int DecryptDatabase(string sourcePath, string destPath, byte[] key, bool mergeWal, out bool walMerged, out uint walSalt1, out uint walSalt2, out long walNextOffset)
    {
        walMerged = false;
        walSalt1 = 0;
        walSalt2 = 0;
        walNextOffset = 32;

        var data = ReadAllBytesShared(sourcePath);
        if (data.Length < PageSize) throw new InvalidDataException("数据库文件过小，无法解密");

        var totalPages = (data.Length + PageSize - 1) / PageSize;
        var pages = new Dictionary<int, byte[]>(totalPages);
        for (var i = 0; i < totalPages; i++)
        {
            var offset = i * PageSize;
            var len = Math.Min(PageSize, data.Length - offset);
            byte[] page;
            if (len == PageSize)
            {
                page = data.AsSpan(offset, PageSize).ToArray();
            }
            else
            {
                page = new byte[PageSize];
                Buffer.BlockCopy(data, offset, page, 0, len);
            }
            pages[i + 1] = DecryptPage(key, page, i + 1);
        }

        var maxPage = totalPages;
        if (mergeWal)
        {
            var walPath = sourcePath + "-wal";
            if (File.Exists(walPath))
            {
                try
                {
                    var wal = ReadAllBytesShared(walPath);
                    if (wal.Length >= 32)
                    {
                        var magic = BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(0, 4));
                        var pageSize = (int)BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(8, 4));
                        var salt1 = BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(16, 4));
                        var salt2 = BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(20, 4));
                        if ((magic == 0x377f0682 || magic == 0x377f0683) && pageSize == PageSize)
                        {
                            var macKey = DeriveMacKey(key, data.AsSpan(0, SaltSize));
                            var pending = new Dictionary<int, byte[]>();
                            var commitSize = 0;
                            var offset = 32;
                            var lastCommitOffset = 32;
                            while (offset + 24 + PageSize <= wal.Length)
                            {
                                var pgno = (int)BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(offset, 4));
                                var dbsize = (int)BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(offset + 4, 4));
                                var fs1 = BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(offset + 8, 4));
                                var fs2 = BinaryPrimitives.ReadUInt32BigEndian(wal.AsSpan(offset + 12, 4));
                                offset += 24;
                                if (fs1 != salt1 || fs2 != salt2) break;
                                var frame = wal.AsSpan(offset, PageSize);
                                offset += PageSize;
                                if (pgno <= 0) continue;
                                if (!VerifyPage(macKey, frame, pgno)) break;
                                pending[pgno] = DecryptPage(key, frame, pgno);
                                if (dbsize > 0)
                                {
                                    foreach (var (pageNo, pageData) in pending) pages[pageNo] = pageData;
                                    pending.Clear();
                                    commitSize = dbsize;
                                    lastCommitOffset = offset;
                                }
                            }
                            walMerged = true;
                            walSalt1 = salt1;
                            walSalt2 = salt2;
                            walNextOffset = lastCommitOffset;
                            if (commitSize > 0)
                            {
                                foreach (var pageNo in pages.Keys.Where(p => p > commitSize).ToList()) pages.Remove(pageNo);
                                maxPage = commitSize;
                            }
                        }
                    }
                }
                catch
                {
                    // WAL 读取失败时退回主库内容。
                }
            }
        }

        var dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        var empty = new byte[PageSize];
        for (var p = 1; p <= maxPage; p++)
        {
            if (pages.TryGetValue(p, out var page)) fs.Write(page, 0, PageSize);
            else fs.Write(empty, 0, PageSize);
        }
        return maxPage;
    }

    public sealed class WalCommit
    {
        public int DbSizeAfter { get; set; }
        public List<(int PageNo, byte[] Page)> Pages { get; } = new();
    }

    public sealed class WalDelta
    {
        public bool HeaderValid { get; set; }
        public uint Salt1 { get; set; }
        public uint Salt2 { get; set; }
        public long NextOffset { get; set; }
        public List<WalCommit> Commits { get; } = new();
    }

    public static (bool Valid, uint Salt1, uint Salt2, long Length) ReadWalHeader(string walPath)
    {
        try
        {
            if (!File.Exists(walPath)) return (false, 0, 0, 0);
            using var fs = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = fs.Length;
            if (length < 32) return (false, 0, 0, length);
            var header = new byte[32];
            if (fs.ReadAtLeast(header, 32, throwOnEndOfStream: false) < 32) return (false, 0, 0, length);
            var magic = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
            var pageSize = (int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4));
            if ((magic != 0x377f0682 && magic != 0x377f0683) || pageSize != PageSize) return (false, 0, 0, length);
            return (true,
                BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(16, 4)),
                BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20, 4)),
                length);
        }
        catch
        {
            return (false, 0, 0, 0);
        }
    }

    public static WalDelta ReadWalDelta(string walPath, byte[] key, ReadOnlySpan<byte> dbSalt, uint salt1, uint salt2, long startOffset)
    {
        var delta = new WalDelta { HeaderValid = false, Salt1 = salt1, Salt2 = salt2, NextOffset = startOffset };
        try
        {
            if (startOffset < 32 || !File.Exists(walPath)) return delta;
            using var fs = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = fs.Length;
            if (length < 32 || startOffset > length) return delta;
            var header = new byte[32];
            fs.ReadAtLeast(header, 32, throwOnEndOfStream: false);
            var magic = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
            var pageSize = (int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4));
            if ((magic != 0x377f0682 && magic != 0x377f0683) || pageSize != PageSize) return delta;
            var hs1 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(16, 4));
            var hs2 = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(20, 4));
            if (hs1 != salt1 || hs2 != salt2) return delta;
            delta.HeaderValid = true;

            var macKey = DeriveMacKey(key, dbSalt);
            var pending = new Dictionary<int, byte[]>();
            var frameHeader = new byte[24];
            var pageBuf = new byte[PageSize];
            var offset = startOffset;
            fs.Seek(offset, SeekOrigin.Begin);
            while (offset + 24 + PageSize <= length)
            {
                if (fs.ReadAtLeast(frameHeader, 24, throwOnEndOfStream: false) < 24) break;
                var pgno = (int)BinaryPrimitives.ReadUInt32BigEndian(frameHeader.AsSpan(0, 4));
                var dbsize = (int)BinaryPrimitives.ReadUInt32BigEndian(frameHeader.AsSpan(4, 4));
                var fs1 = BinaryPrimitives.ReadUInt32BigEndian(frameHeader.AsSpan(8, 4));
                var fs2 = BinaryPrimitives.ReadUInt32BigEndian(frameHeader.AsSpan(12, 4));
                if (fs1 != salt1 || fs2 != salt2) break;
                if (fs.ReadAtLeast(pageBuf, PageSize, throwOnEndOfStream: false) < PageSize) break;
                if (pgno <= 0 || !VerifyPage(macKey, pageBuf, pgno)) break;
                offset += 24 + PageSize;
                pending[pgno] = DecryptPage(key, pageBuf, pgno);
                if (dbsize > 0)
                {
                    var commit = new WalCommit { DbSizeAfter = dbsize };
                    foreach (var (pageNo, page) in pending) commit.Pages.Add((pageNo, page));
                    pending.Clear();
                    delta.Commits.Add(commit);
                    delta.NextOffset = offset;
                }
            }
        }
        catch
        {
            // 读取失败时按未变化处理。
        }
        return delta;
    }

    public static byte[] ReadSalt(string sourcePath)
    {
        var salt = new byte[SaltSize];
        try
        {
            using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.ReadAtLeast(salt, SaltSize, throwOnEndOfStream: false);
        }
        catch
        {
            // 保持零值。
        }
        return salt;
    }

    public static byte[]? ReadDatabasePage(string path, int pageNo)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var offset = (long)(pageNo - 1) * PageSize;
            if (offset < 0 || offset + PageSize > fs.Length) return null;
            fs.Seek(offset, SeekOrigin.Begin);
            var page = new byte[PageSize];
            return fs.ReadAtLeast(page, PageSize, throwOnEndOfStream: false) == PageSize ? page : null;
        }
        catch
        {
            return null;
        }
    }

    public static void PatchDatabaseFile(string path, IReadOnlyList<(int PageNo, byte[] Page)> pages, int pageCount)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        foreach (var (pageNo, page) in pages)
        {
            if (pageNo <= 0 || page.Length < PageSize) continue;
            fs.Seek((long)(pageNo - 1) * PageSize, SeekOrigin.Begin);
            fs.Write(page, 0, PageSize);
        }
        var target = (long)Math.Max(pageCount, 1) * PageSize;
        if (fs.Length != target) fs.SetLength(target);
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream(fs.CanSeek ? (int)Math.Min(fs.Length, int.MaxValue) : 0);
        fs.CopyTo(ms);
        return ms.ToArray();
    }
}
