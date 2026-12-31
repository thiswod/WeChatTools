using System.Diagnostics;
using System.Text;

namespace WeChatTools.Services.WeChat;

public static partial class ChatTools
{
    private static string MaskKey(string hex)
    {
        if (hex.Length <= 16) return hex;
        return hex[..8] + "…" + hex[^8..];
    }

    // ───────────────────────── 密钥提取 ─────────────────────────

    private static async Task<ToolResult> RunKeyExtractAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var version = fields.GetValueOrDefault("version", "auto");
        var output = fields.GetValueOrDefault("output", "screen") == "file" ? "file" : "screen";
        var account = RequireAccount();

        job.Log("正在查找微信进程…");
        var processes = GetWeChatProcesses();
        if (processes.Count == 0)
            throw new InvalidOperationException("未找到运行中的微信进程，请先启动并登录微信。");
        var main = processes.OrderByDescending(p => p.Memory).First();
        job.Log($"已定位 {main.Name}.exe（PID {main.Pid}）");
        if (version == "3")
            job.Log("微信 3.x 的密钥提取暂未支持，将按微信 4.x（WCDB Config.Cipher）方式尝试", "warn");
        job.Log("正在读取进程内存…");
        var scan = await Task.Run(() => WeChatKeyService.ExtractKeys(account.DbStorageDir, job.Log, force: true), ct);
        if (scan.Keys.Count == 0)
            throw new InvalidOperationException("未能从微信进程内存中提取到数据库密钥。请确认微信正在运行并已登录，然后重试。");
        job.Log("正在匹配密钥特征…");
        var keys = scan.Keys.Values.GroupBy(k => k.EncKeyHex, StringComparer.OrdinalIgnoreCase).Select(g => (Key: g.Key, Count: g.Count())).OrderByDescending(k => k.Count).ToList();
        job.Log("密钥提取成功（已脱敏显示）", "ok");
        job.Log("提取完成", "ok");

        string? keyFile = null;
        if (output == "file")
        {
            var dir = ResolveOutputDir(fields.GetValueOrDefault("target", ""), "key");
            Directory.CreateDirectory(dir);
            keyFile = Path.Combine(dir, "key.txt");
            var sb = new StringBuilder();
            sb.AppendLine($"# 微信数据库密钥（提取时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}）");
            sb.AppendLine($"# 账号：{account.Wxid} · 数据库：{scan.Keys.Count}/{scan.TotalDatabases}");
            foreach (var k in keys) sb.AppendLine(k.Key);
            await File.WriteAllTextAsync(keyFile, sb.ToString(), new UTF8Encoding(false), ct);
        }

        var lines = new List<string>
        {
            $"进程 · {main.Name}.exe（PID {main.Pid}）",
            $"数据库 · {scan.Keys.Count}/{scan.TotalDatabases} 个（{keys.Count} 个密钥）",
            $"密钥 · {MaskKey(keys[0].Key)}（64 位十六进制，已脱敏）",
        };
        if (keys.Count > 1) lines.Add($"其余密钥 · 另有 {keys.Count - 1} 个不同密钥");
        if (keyFile is not null) lines.Add($"密钥文件 · {keyFile}");
        lines.Add($"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒");

        var rows = new List<(string Key, string Value)>
        {
            ("进程", $"{main.Name}.exe（PID {main.Pid}）"),
            ("数据库", $"{scan.Keys.Count}/{scan.TotalDatabases} 个"),
            ("密钥数量", $"{keys.Count} 个"),
        };
        foreach (var k in keys.Take(4))
            rows.Add(("密钥（脱敏）", $"{MaskKey(k.Key)}（{k.Count} 个数据库）"));
        if (keyFile is not null) rows.Add(("密钥文件", keyFile));
        var html = BuildKeyValueTable(rows);
        if (keyFile is not null)
            html += $"<div class=\"report-actions\"><button class=\"btn btn-ghost btn-sm\" type=\"button\" data-open-path=\"{Escape(Path.GetDirectoryName(keyFile)!)}\"><svg class=\"icon\"><use href=\"#i-folder\"></use></svg>打开输出目录</button></div>";
        return new ToolResult("密钥提取成功", lines, html);
    }

    // ───────────────────────── 数据库解密 ─────────────────────────

    private static async Task<ToolResult> RunDbDecryptAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var status = WeChatDetector.Detect();
        var source = ToolCatalog.ResolveTokens(fields.GetValueOrDefault("source", ""), status);
        if (string.IsNullOrWhiteSpace(source)) source = RequireAccount().DbStorageDir;
        if (!Directory.Exists(source)) throw new InvalidOperationException($"数据库目录不存在：{source}");
        var targetDir = ResolveOutputDir(fields.GetValueOrDefault("target", ""), "db");
        var keyHex = fields.GetValueOrDefault("key", "").Trim();
        Directory.CreateDirectory(targetDir);

        job.Log("正在扫描数据库文件…");
        var dbScanOptions = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var dbFiles = Directory.EnumerateFiles(source, "*.db", dbScanOptions)
            .Where(f => !f.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) && !f.EndsWith("-shm", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        job.Log($"发现 {dbFiles.Count} 个数据库文件");
        if (dbFiles.Count == 0) throw new InvalidOperationException("目录中没有找到 .db 数据库文件。");

        var keys = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        byte[]? explicitKey = null;
        if (keyHex.Length > 0)
        {
            if (keyHex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) keyHex = keyHex[2..];
            if (keyHex.Length != 64 || !keyHex.All(Uri.IsHexDigit))
                throw new InvalidOperationException("数据库密钥应为 64 位十六进制字符串（32 字节）。");
            explicitKey = Convert.FromHexString(keyHex);
            job.Log("正在校验数据库密钥…");
            var page1 = new byte[WeChatKeyService.PageSize];
            var verified = false;
            foreach (var file in dbFiles.Take(3))
            {
                try
                {
                    using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (fs.ReadAtLeast(page1, page1.Length, throwOnEndOfStream: false) < page1.Length) continue;
                    if (WeChatKeyService.VerifyKey(explicitKey, page1)) { verified = true; break; }
                }
                catch
                {
                    // Try the next database.
                }
            }
            if (!verified) throw new InvalidOperationException("数据库密钥校验失败，请确认密钥正确（64 位十六进制）。");
            job.Log("密钥校验通过", "ok");
        }
        else
        {
            job.Log("正在从微信进程获取密钥…");
            var scan = await Task.Run(() => WeChatKeyService.ExtractKeys(source, job.Log, force: true), ct);
            if (scan.Keys.Count == 0)
                throw new InvalidOperationException("未能从微信进程内存中提取到数据库密钥。请确认微信正在运行并已登录，或手动填写数据库密钥。");
            job.Log($"密钥获取成功：{scan.Keys.Count}/{scan.TotalDatabases} 个数据库（已脱敏显示）", "ok");
            foreach (var pair in scan.Keys)
                keys[pair.Key] = Convert.FromHexString(pair.Value.EncKeyHex);
        }

        var ok = 0;
        var failed = 0;
        var copied = 0;
        long totalBytes = 0;
        var exported = new List<(string Name, long Size)>();
        var done = 0;
        foreach (var file in dbFiles)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            var rel = Path.GetRelativePath(source, file);
            var dest = Path.Combine(targetDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            byte[]? key = explicitKey;
            if (key is null && !keys.TryGetValue(rel, out key))
            {
                if (IsPlainSqlite(file))
                {
                    try
                    {
                        File.Copy(file, dest, overwrite: true);
                        copied++;
                        var size0 = new FileInfo(dest).Length;
                        totalBytes += size0;
                        exported.Add((rel, size0));
                    }
                    catch { failed++; }
                }
                else
                {
                    job.Log($"跳过 {rel}（没有对应密钥）", "warn");
                    failed++;
                }
                continue;
            }
            try
            {
                job.Log($"正在解密 {rel} …");
                SqlCipherDecryptor.DecryptDatabase(file, dest, key!, mergeWal: true);
                if (!IsPlainSqlite(dest))
                {
                    failed++;
                    job.Log($"解密失败：{rel}（输出不是有效的 SQLite 数据库）", "warn");
                    continue;
                }
                ok++;
                var size = new FileInfo(dest).Length;
                totalBytes += size;
                exported.Add((rel, size));
            }
            catch (Exception ex)
            {
                failed++;
                job.Log($"解密失败：{rel}（{ex.Message}）", "warn");
            }
            job.SetProgress(10 + (int)(80.0 * done / dbFiles.Count));
        }

        job.Log($"已解密 {ok} 个数据库" + (copied > 0 ? $"，直接复制 {copied} 个明文库" : "") + (failed > 0 ? $"，跳过 {failed} 个" : ""), ok + copied > 0 ? "ok" : "warn");
        var lines = new List<string>
        {
            "输出格式 · SQLite 3",
            $"已解密 · {ok} 个" + (copied > 0 ? $"（另有 {copied} 个明文库直接复制）" : ""),
        };
        if (failed > 0) lines.Add($"跳过 · {failed} 个");
        lines.Add($"输出大小 · {FormatSize(totalBytes)}");
        lines.Add($"输出目录 · {targetDir}");
        lines.Add($"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒");
        var sb = new StringBuilder();
        if (exported.Count == 0)
        {
            sb.Append("<div class=\"report-empty\">没有成功解密的数据库文件。</div>");
        }
        else
        {
            sb.Append("<div class=\"report-table-wrap\"><table class=\"report-table\"><colgroup><col><col style=\"width:110px\"></colgroup><thead><tr><th>数据库</th><th>大小</th></tr></thead><tbody>");
            foreach (var item in exported)
                sb.Append($"<tr><td class=\"report-text\">{Escape(item.Name)}</td><td class=\"nowrap\">{FormatSize(item.Size)}</td></tr>");
            sb.Append("</tbody></table></div>");
            sb.Append($"<div class=\"report-actions\"><button class=\"btn btn-ghost btn-sm\" type=\"button\" data-open-path=\"{Escape(targetDir)}\"><svg class=\"icon\"><use href=\"#i-folder\"></use></svg>打开输出目录</button></div>");
        }
        return new ToolResult($"已解密 {ok + copied} 个数据库", lines, sb.ToString());
    }

    private static bool IsPlainSqlite(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> header = stackalloc byte[16];
            return fs.Read(header) == 16 && header.SequenceEqual("SQLite format 3\0"u8);
        }
        catch
        {
            return false;
        }
    }
}
