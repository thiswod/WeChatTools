using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace WeChatTools.Services.WeChat;

public static partial class ChatTools
{
    // ───────────────────────── 缓存清理 ─────────────────────────

    private static (long Bytes, int Files, int Errors) CleanDirectoryContents(string dir, CancellationToken ct)
    {
        long bytes = 0;
        var files = 0;
        var errors = 0;
        if (!Directory.Exists(dir)) return (0, 0, 0);
        var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var list = new List<string>();
        try { list.AddRange(Directory.EnumerateFiles(dir, "*", options)); }
        catch { }
        foreach (var file in list)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var len = new FileInfo(file).Length;
                File.Delete(file);
                bytes += len;
                files++;
            }
            catch
            {
                errors++;
            }
        }
        try
        {
            var dirOptions = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var sub in Directory.EnumerateDirectories(dir, "*", dirOptions).OrderByDescending(d => d.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(sub).Any()) Directory.Delete(sub);
                }
                catch
                {
                    // Leave directories that are in use.
                }
            }
        }
        catch
        {
            // Ignore directory cleanup errors.
        }
        return (bytes, files, errors);
    }

    private static (long Bytes, int Files) MeasureDirectory(string dir, CancellationToken ct)
    {
        long bytes = 0;
        var files = 0;
        if (!Directory.Exists(dir)) return (0, 0);
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in Directory.EnumerateFiles(dir, "*", options))
            {
                if ((++_sizeProbe % 2000) == 0) ct.ThrowIfCancellationRequested();
                try { bytes += new FileInfo(file).Length; files++; } catch { }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return (bytes, files);
    }

    private static Task<ToolResult> RunCacheCleanAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var scope = fields.GetValueOrDefault("scope", "all");
        var scanFirst = fields.GetValueOrDefault("scan", "true") != "false";
        var sw = Stopwatch.StartNew();
        var accounts = WeChatDataLocator.FindAccounts().ToList();
        var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Tencent", "xwechat");
        var localAppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tencent", "xwechat");

        var cacheTargets = new List<string>();
        var logTargets = new List<string>();
        var updateTargets = new List<string>();
        foreach (var account in accounts)
        {
            cacheTargets.Add(Path.Combine(account.AccountDir, "cache"));
            cacheTargets.Add(Path.Combine(account.AccountDir, "temp"));
            cacheTargets.Add(Path.Combine(account.AccountDir, "business", "InputTemp"));
            cacheTargets.Add(Path.Combine(account.AccountDir, "business", "emoticon", "Temp"));
            cacheTargets.Add(Path.Combine(account.AccountDir, "business", "favorite", "temp"));
            logTargets.Add(Path.Combine(account.AccountDir, "apm_record"));
        }
        if (Directory.Exists(appData))
        {
            logTargets.Add(Path.Combine(appData, "log"));
            logTargets.Add(Path.Combine(appData, "crashinfo"));
            logTargets.Add(Path.Combine(appData, "radium", "crashpad"));
            updateTargets.Add(Path.Combine(appData, "update"));
        }
        if (Directory.Exists(localAppData))
        {
            updateTargets.Add(Path.Combine(localAppData, "update"));
        }

        var wantCache = scope is "all" or "cache";
        var wantLogs = scope is "all" or "logs";
        var wantUpdates = scope is "all" or "updates";
        if (accounts.Count == 0 && !Directory.Exists(appData))
            throw new InvalidOperationException("未找到微信数据目录，无法清理缓存。");

        job.Log("正在扫描缓存文件…");
        var categories = new List<(string Name, List<string> Dirs, bool Enabled)>
        {
            ("缓存", cacheTargets, wantCache),
            ("日志", logTargets, wantLogs),
            ("更新安装包", updateTargets, wantUpdates),
        };
        var measured = new List<(string Name, long Bytes, int Files)>();
        foreach (var (name, dirs, enabled) in categories)
        {
            if (!enabled) continue;
            long bytes = 0;
            var files = 0;
            foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                var (b, f) = MeasureDirectory(dir, ct);
                bytes += b;
                files += f;
            }
            measured.Add((name, bytes, files));
        }
        if (scanFirst)
            job.Log(string.Join(" / ", measured.Select(m => $"{m.Name} {FormatSize(m.Bytes)}（{m.Files:N0} 个文件）")));

        long totalBytes = 0;
        var totalFiles = 0;
        var totalErrors = 0;
        var details = new List<(string Name, long Bytes, int Files, int Errors)>();
        foreach (var (name, dirs, enabled) in categories)
        {
            if (!enabled) continue;
            job.Log($"正在清理{name}…");
            long bytes = 0;
            var files = 0;
            var errors = 0;
            foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                var (b, f, e) = CleanDirectoryContents(dir, ct);
                bytes += b;
                files += f;
                errors += e;
            }
            details.Add((name, bytes, files, errors));
            totalBytes += bytes;
            totalFiles += files;
            totalErrors += errors;
        }
        job.Log($"清理完成，共释放 {FormatSize(totalBytes)} 空间" + (totalErrors > 0 ? $"（{totalErrors} 个文件被占用或无法删除，已跳过）" : ""), "ok");

        var lines = new List<string>();
        foreach (var d in details)
            lines.Add($"{d.Name} · {FormatSize(d.Bytes)}（{d.Files:N0} 个文件）");
        lines.Add($"释放空间 · {FormatSize(totalBytes)}");
        if (totalErrors > 0) lines.Add($"跳过 · {totalErrors} 个文件（可能被占用）");
        lines.Add($"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒");
        var html = new StringBuilder();
        html.Append("<div class=\"report-table-wrap\"><table class=\"report-table\"><colgroup><col style=\"width:140px\"><col style=\"width:120px\"><col style=\"width:110px\"></colgroup><thead><tr><th>类型</th><th>释放空间</th><th>文件数</th></tr></thead><tbody>");
        foreach (var d in details)
            html.Append($"<tr><td class=\"nowrap\">{Escape(d.Name)}</td><td class=\"nowrap\">{FormatSize(d.Bytes)}</td><td class=\"nowrap\">{d.Files:N0}</td></tr>");
        html.Append("</tbody></table></div>");
        html.Append("<p class=\"report-note\">清理只涉及缓存、日志与更新安装包目录，不会删除聊天记录、聊天文件与数据库。</p>");
        return Task.FromResult(new ToolResult($"已释放 {FormatSize(totalBytes)} 空间", lines, html.ToString()));
    }

    // ───────────────────────── 大文件查找 ─────────────────────────

    private static Task<ToolResult> RunBigFileAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var status = WeChatDetector.Detect();
        var source = ToolCatalog.ResolveTokens(fields.GetValueOrDefault("source", ""), status);
        if (string.IsNullOrWhiteSpace(source)) source = RequireAccount().AccountDir;
        if (!Directory.Exists(source)) throw new InvalidOperationException($"扫描目录不存在：{source}");
        var thresholdMb = int.TryParse(fields.GetValueOrDefault("threshold", "50"), out var t) ? t : 50;
        var limit = int.TryParse(fields.GetValueOrDefault("limit", "20"), out var l) ? l : 20;

        job.Log("正在扫描数据目录…");
        var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var all = new List<(string Path, long Size, DateTime Modified)>();
        var totalFiles = 0;
        long totalBytes = 0;
        foreach (var file in Directory.EnumerateFiles(source, "*", options))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(file);
                totalFiles++;
                totalBytes += info.Length;
                if (info.Length >= thresholdMb * 1024L * 1024L)
                    all.Add((file, info.Length, info.LastWriteTime));
            }
            catch
            {
                // Skip files that disappear while scanning.
            }
            if (totalFiles % 2000 == 0) job.SetProgress((int)Math.Min(60, totalFiles / 500));
        }
        job.Log($"已扫描 {totalFiles:N0} 个文件（{FormatSize(totalBytes)}）");
        job.Log("正在按大小排序…");
        var top = all.OrderByDescending(f => f.Size).Take(limit).ToList();
        job.Log(all.Count > 0 ? $"发现 {all.Count:N0} 个大于 {thresholdMb} MB 的文件" : $"没有发现大于 {thresholdMb} MB 的文件", all.Count > 0 ? "ok" : "warn");
        job.Log("扫描完成", "ok");

        var lines = new List<string>
        {
            $"扫描目录 · {source}",
            $"大于 {thresholdMb} MB · {all.Count:N0} 个（合计 {FormatSize(all.Sum(f => f.Size))}）",
        };
        if (top.Count > 0)
        {
            lines.Add($"最大文件 · {Path.GetFileName(top[0].Path)}（{FormatSize(top[0].Size)}）");
            lines.Add($"前 {top.Count} 个合计 · {FormatSize(top.Sum(f => f.Size))}");
        }
        lines.Add($"扫描耗时 · {sw.Elapsed.TotalSeconds:F1} 秒");

        var html = new StringBuilder();
        if (top.Count == 0)
        {
            html.Append($"<div class=\"report-empty\">没有找到大于 {thresholdMb} MB 的文件。</div>");
        }
        else
        {
            html.Append("<div class=\"report-table-wrap\"><table class=\"report-table\" data-paginate=\"10\"><colgroup><col style=\"width:56px\"><col><col style=\"width:100px\"><col style=\"width:150px\"></colgroup><thead><tr><th>#</th><th>文件</th><th>大小</th><th>修改时间</th></tr></thead><tbody>");
            var index = 0;
            foreach (var item in top)
            {
                index++;
                var rel = Path.GetRelativePath(source, item.Path);
                html.Append("<tr>");
                html.Append($"<td class=\"nowrap\">{index}</td>");
                html.Append($"<td class=\"report-text\" title=\"{Escape(item.Path)}\">{Escape(rel)}</td>");
                html.Append($"<td class=\"nowrap\">{FormatSize(item.Size)}</td>");
                html.Append($"<td class=\"nowrap\">{item.Modified:yyyy-MM-dd HH:mm}</td>");
                html.Append("</tr>");
            }
            html.Append("</tbody></table></div>");
        }
        var title = all.Count > 0 ? $"发现 {all.Count:N0} 个大文件" : "没有发现大文件";
        return Task.FromResult(new ToolResult(title, lines, html.ToString()));
    }

    // ───────────────────────── 重复文件清理 ─────────────────────────

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

    private static bool RecycleFile(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var op = new SHFILEOPSTRUCTW
            {
                wFunc = 3,
                pFrom = path + "\0\0",
                fFlags = 0x40 | 0x10 | 0x4 | 0x400,
            };
            return SHFileOperationW(ref op) == 0 && !op.fAnyOperationsAborted && !File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static string FileHashSha256(string path)
    {
        using var sha = SHA256.Create();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    private static bool IsCacheLikePath(string path)
    {
        var sep = Path.DirectorySeparatorChar;
        var normalized = path.Replace(Path.AltDirectorySeparatorChar, sep);
        return normalized.Contains($"{sep}cache{sep}", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains($"{sep}temp{sep}", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains($"{sep}tmp{sep}", StringComparison.OrdinalIgnoreCase);
    }

    private static Task<ToolResult> RunDupFileAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var status = WeChatDetector.Detect();
        var source = ToolCatalog.ResolveTokens(fields.GetValueOrDefault("source", ""), status);
        if (string.IsNullOrWhiteSpace(source)) source = RequireAccount().AccountDir;
        source = Path.GetFullPath(source.Trim());
        if (!Directory.Exists(source)) throw new InvalidOperationException($"扫描目录不存在：{source}");
        var method = fields.GetValueOrDefault("method", "hash") == "name" ? "name" : "hash";
        var action = fields.GetValueOrDefault("action", "list") == "recycle" ? "recycle" : "list";

        job.Log("正在扫描目录…");
        var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var files = new List<(string Path, long Size, DateTime WriteTime)>();
        foreach (var file in Directory.EnumerateFiles(source, "*", options))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(file);
                if (info.Length > 0) files.Add((info.FullName, info.Length, info.LastWriteTimeUtc));
            }
            catch
            {
                // Skip files that disappear while scanning.
            }
        }
        files = files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
        job.Log($"已扫描 {files.Count:N0} 个文件");
        if (method == "name")
            job.Log(action == "recycle"
                ? "文件名 + 大小模式在移入回收站前会自动校验文件内容，避免误删同名但内容不同的文件"
                : "文件名 + 大小仅按名称和大小匹配，内容可能不同；移入回收站时会自动校验内容哈希", "info");

        var groups = new List<(string Key, List<string> Files, long Size)>();
        if (method == "name")
        {
            foreach (var group in files.GroupBy(f => Path.GetFileName(f.Path).ToLowerInvariant() + "|" + f.Size))
            {
                var list = group.Select(f => f.Path).ToList();
                if (list.Count > 1) groups.Add((group.Key, list, group.First().Size));
            }
            if (action == "recycle" && groups.Count > 0)
            {
                job.Log("正在校验重复文件内容…");
                var verified = new List<(string Key, List<string> Files, long Size)>();
                foreach (var g in groups)
                {
                    ct.ThrowIfCancellationRequested();
                    var hashed = new List<(string Hash, string Path)>();
                    foreach (var file in g.Files)
                    {
                        try { hashed.Add((FileHashSha256(file), file)); }
                        catch { }
                    }
                    foreach (var hashGroup in hashed.GroupBy(h => h.Hash))
                    {
                        var list = hashGroup.Select(h => h.Path).ToList();
                        if (list.Count > 1) verified.Add((hashGroup.Key, list, g.Size));
                    }
                }
                groups = verified;
            }
        }
        else
        {
            job.Log("正在计算文件哈希…");
            var bySize = files.GroupBy(f => f.Size).Where(g => g.Count() > 1).ToList();
            var totalToHash = Math.Max(1, bySize.Sum(g => g.Count()));
            var done = 0;
            foreach (var sizeGroup in bySize)
            {
                ct.ThrowIfCancellationRequested();
                var hashed = new List<(string Hash, string Path)>();
                foreach (var f in sizeGroup)
                {
                    try { hashed.Add((FileHashSha256(f.Path), f.Path)); }
                    catch { }
                    done++;
                    if (done % 50 == 0) job.SetProgress(10 + (int)(70.0 * done / totalToHash));
                }
                foreach (var hashGroup in hashed.GroupBy(h => h.Hash))
                {
                    var list = hashGroup.Select(h => h.Path).ToList();
                    if (list.Count > 1) groups.Add((hashGroup.Key, list, sizeGroup.Key));
                }
            }
        }

        var writeTimes = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files) writeTimes[f.Path] = f.WriteTime;
        var ordered = new List<(string Key, List<string> Files, long Size)>();
        foreach (var g in groups)
        {
            var list = g.Files
                .OrderBy(f => IsCacheLikePath(f) ? 1 : 0)
                .ThenBy(f => writeTimes.TryGetValue(f, out var t) ? t : DateTime.MaxValue)
                .ThenBy(f => f.Length)
                .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
            ordered.Add((g.Key, list, g.Size));
        }
        groups = ordered.OrderByDescending(g => g.Size * (g.Files.Count - 1)).ToList();
        var duplicates = groups.SelectMany(g => g.Files.Skip(1)).ToList();
        var reclaimable = groups.Sum(g => g.Size * (g.Files.Count - 1));
        job.Log(groups.Count > 0 ? $"发现 {groups.Count:N0} 组重复文件" : "没有发现重复文件", groups.Count > 0 ? "ok" : "warn");
        if (groups.Count > 0) job.Log($"可释放空间约 {FormatSize(reclaimable)}");

        var recycled = 0;
        var recycleFailed = 0;
        if (action == "recycle" && duplicates.Count > 0)
        {
            job.Log("正在移入回收站…");
            var done = 0;
            foreach (var file in duplicates)
            {
                ct.ThrowIfCancellationRequested();
                done++;
                if (RecycleFile(file)) recycled++;
                else recycleFailed++;
                if (done % 10 == 0 || done == duplicates.Count) job.SetProgress(80 + (int)(18.0 * done / duplicates.Count));
            }
            job.Log($"已移入回收站 {recycled} 个文件" + (recycleFailed > 0 ? $"（{recycleFailed} 个失败）" : ""), recycled > 0 ? "ok" : "warn");
        }
        job.Log("查重完成", "ok");
        job.SetProgress(100);

        var lines = new List<string>
        {
            $"扫描目录 · {source}",
            $"重复文件组 · {groups.Count:N0} 组",
            $"重复文件 · {duplicates.Count:N0} 个",
            $"可释放空间 · {FormatSize(reclaimable)}",
            $"比对方式 · {(method == "name" ? "文件名 + 大小" : "内容哈希")}",
            $"处理方式 · {(action == "recycle" ? $"移入回收站（成功 {recycled} 个" + (recycleFailed > 0 ? $"，失败 {recycleFailed} 个" : "") + "）" : "仅列出结果")}",
            $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒",
        };
        var html = new StringBuilder();
        if (groups.Count == 0)
        {
            html.Append("<div class=\"report-empty\">没有发现重复文件。</div>");
        }
        else
        {
            html.Append("<div class=\"report-table-wrap\"><table class=\"report-table\" data-paginate=\"10\"><colgroup><col style=\"width:36%\"><col><col style=\"width:100px\"></colgroup><thead><tr><th>保留</th><th>重复文件</th><th>大小</th></tr></thead><tbody>");
            var shownGroups = 0;
            var shownRows = 0;
            foreach (var g in groups)
            {
                if (shownGroups >= 200 || shownRows >= 1000) break;
                shownGroups++;
                var keep = Path.GetRelativePath(source, g.Files[0]);
                foreach (var dup in g.Files.Skip(1))
                {
                    if (shownRows >= 1000) break;
                    html.Append("<tr>");
                    html.Append($"<td class=\"report-text\" title=\"{Escape(g.Files[0])}\">{Escape(keep)}</td>");
                    html.Append($"<td class=\"report-text\" title=\"{Escape(dup)}\">{Escape(Path.GetRelativePath(source, dup))}</td>");
                    html.Append($"<td class=\"nowrap\">{FormatSize(g.Size)}</td>");
                    html.Append("</tr>");
                    shownRows++;
                }
            }
            html.Append("</tbody></table></div>");
            if (shownGroups < groups.Count) html.Append($"<p class=\"report-note\">共 {groups.Count} 组重复文件，仅显示前 {shownGroups} 组（{shownRows} 条）。</p>");
            html.Append($"<div class=\"report-actions\"><button class=\"btn btn-ghost btn-sm\" type=\"button\" data-open-path=\"{Escape(source)}\"><svg class=\"icon\"><use href=\"#i-folder\"></use></svg>打开扫描目录</button></div>");
        }
        var title = groups.Count > 0 ? $"发现 {groups.Count} 组重复文件" : "没有发现重复文件";
        return Task.FromResult(new ToolResult(title, lines, html.ToString()));
    }

    // ───────────────────────── 数据迁移 ─────────────────────────

    private static long GetDirectorySizeSafe(string dir, CancellationToken ct)
    {
        long total = 0;
        var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", options))
            {
                if ((++_sizeProbe % 2000) == 0) ct.ThrowIfCancellationRequested();
                try { total += new FileInfo(file).Length; } catch { }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return total;
    }

    private static int CopyDirectoryWithProgress(string source, string target, long totalBytes, Action<int, long>? progress, CancellationToken ct)
    {
        var copied = 0;
        long copiedBytes = 0;
        Directory.CreateDirectory(target);
        var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(source, "*", options))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(source, file);
            var dest = Path.Combine(target, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
            try { copiedBytes += new FileInfo(dest).Length; } catch { }
            copied++;
            if (copied % 200 == 0) progress?.Invoke(copied, copiedBytes);
        }
        return copied;
    }

    private static async Task<ToolResult> RunDataMigrateAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var status = WeChatDetector.Detect();
        var source = ToolCatalog.ResolveTokens(fields.GetValueOrDefault("source", ""), status);
        var target = ToolCatalog.ResolveTokens(fields.GetValueOrDefault("target", ""), status);
        var keep = fields.GetValueOrDefault("keep", "false") == "true";
        if (string.IsNullOrWhiteSpace(source)) source = RequireAccount().AccountDir;
        source = Path.GetFullPath(source.TrimEnd('\\', '/'));
        if (string.IsNullOrWhiteSpace(target)) throw new InvalidOperationException("请填写目标目录。");
        target = Path.GetFullPath(target.TrimEnd('\\', '/'));
        if (!Directory.Exists(source)) throw new InvalidOperationException($"原数据目录不存在：{source}");
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("目标目录不能与原目录相同。");
        if (target.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("目标目录不能位于原目录内部。");
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            throw new InvalidOperationException("目标目录已存在且不为空，请换一个空目录。");

        var dataRoot = WeChatDataLocator.FindDataRoot();
        var sep = Path.DirectorySeparatorChar;
        var isWeChatData = (dataRoot is not null && (string.Equals(source, dataRoot, StringComparison.OrdinalIgnoreCase) || source.StartsWith(dataRoot.TrimEnd(sep) + sep, StringComparison.OrdinalIgnoreCase)))
            || WeChatDataLocator.FindAccounts().Any(a => string.Equals(a.AccountDir, source, StringComparison.OrdinalIgnoreCase) || a.AccountDir.StartsWith(source + sep, StringComparison.OrdinalIgnoreCase));
        if (isWeChatData)
        {
            var running = GetWeChatProcesses();
            if (running.Count > 0)
                throw new InvalidOperationException($"检测到 {running.Count} 个微信进程正在运行，请先完全退出微信后再迁移。");
        }

        job.Log("正在统计原数据目录…");
        var size = GetDirectorySizeSafe(source, ct);
        var driveRoot = Path.GetPathRoot(target);
        if (!string.IsNullOrEmpty(driveRoot))
        {
            try
            {
                var drive = new DriveInfo(driveRoot);
                job.Log($"正在检查目标磁盘空间…");
                job.Log($"目标磁盘可用空间 {FormatSize(drive.AvailableFreeSpace)}");
                if (drive.AvailableFreeSpace < size)
                    throw new InvalidOperationException($"目标磁盘可用空间不足（需要 {FormatSize(size)}，可用 {FormatSize(drive.AvailableFreeSpace)}）。");
            }
            catch (InvalidOperationException) { throw; }
            catch
            {
                // Drive info unavailable; continue.
            }
        }

        job.Log("正在复制数据文件…");
        var copied = 0;
        var lastLog = DateTime.UtcNow;
        copied = await Task.Run(() => CopyDirectoryWithProgress(source, target, size, (count, bytes) =>
        {
            job.SetProgress(10 + (int)(70.0 * Math.Min(1.0, size > 0 ? (double)bytes / size : 0)));
            if ((DateTime.UtcNow - lastLog).TotalSeconds >= 3)
            {
                lastLog = DateTime.UtcNow;
                job.Log($"已复制 {count:N0} 个文件（{FormatSize(bytes)}）");
            }
        }, ct), ct);
        job.Log($"已复制 {copied:N0} 个文件（{FormatSize(size)}）", "ok");

        var junctionCreated = false;
        string? leftoverBackup = null;
        if (keep)
        {
            job.Log("已保留原目录（未创建目录链接）");
        }
        else
        {
            job.Log("正在创建目录链接…");
            var backupName = source + ".wechattools-old";
            if (Directory.Exists(backupName)) Directory.Delete(backupName, recursive: true);
            Directory.Move(source, backupName);
            try
            {
                junctionCreated = CreateJunction(source, target);
                if (!junctionCreated) throw new InvalidOperationException("创建目录链接失败");
                try
                {
                    job.Log("正在删除原目录副本…");
                    Directory.Delete(backupName, recursive: true);
                }
                catch (Exception ex)
                {
                    leftoverBackup = backupName;
                    job.Log($"原目录副本未能删除，已保留在：{backupName}（{ex.Message}）", "warn");
                }
            }
            catch (Exception ex)
            {
                var restored = false;
                try
                {
                    if (Directory.Exists(source) && (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                        Directory.Delete(source, recursive: false);
                    if (!Directory.Exists(source))
                    {
                        Directory.Move(backupName, source);
                        restored = true;
                    }
                }
                catch
                {
                    // Fall through and report the leftover backup location.
                }
                if (restored)
                    throw new InvalidOperationException($"创建目录链接失败，已恢复原目录：{ex.Message}");
                throw new InvalidOperationException($"创建目录链接失败，且自动恢复原目录失败；原目录副本保留在：{backupName}，请手动恢复。错误：{ex.Message}");
            }
            job.Log("目录链接已创建，原路径已指向新位置", "ok");
        }

        job.Log("数据迁移完成", "ok");
        var lines = new List<string>
        {
            $"新数据目录 · {target}",
            $"已复制 · {FormatSize(size)}（{copied:N0} 个文件）",
            $"目录链接 · {(keep ? "未创建（保留原目录）" : junctionCreated ? "已创建" : "未创建")}",
            $"原目录 · {source}",
            $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒",
        };
        if (leftoverBackup is not null) lines.Add($"原目录副本 · 未能删除，保留在 {leftoverBackup}");
        if (!keep) lines.Add("提示 · 请重新打开微信，确认聊天记录正常显示");
        var htmlRows = new List<(string Key, string Value)>
        {
            ("新数据目录", target),
            ("已复制", $"{FormatSize(size)}（{copied:N0} 个文件）"),
            ("目录链接", keep ? "未创建（保留原目录）" : "已创建"),
            ("原目录", source),
        };
        if (leftoverBackup is not null) htmlRows.Add(("原目录副本", leftoverBackup));
        var html = BuildKeyValueTable(htmlRows);
        return new ToolResult("数据迁移完成", lines, html);
    }

    private static bool CreateJunction(string linkPath, string targetPath)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                },
            };
            process.Start();
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit(15000);
            return process.ExitCode == 0 && Directory.Exists(linkPath) && (File.GetAttributes(linkPath) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }
}
