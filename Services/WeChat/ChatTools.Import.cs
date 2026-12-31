using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WeChatTools.Services.WeChat;

public static partial class ChatTools
{
    private static readonly Regex KeyHexRegex = new(@"[0-9a-fA-F]{64}", RegexOptions.Compiled);

    private static async Task<ChatSnapshot> LoadSnapshotForSourceAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var dataSource = fields.GetValueOrDefault("dataSource", "live");
        if (dataSource == "offline")
        {
            var offlineName = fields.GetValueOrDefault("offlineName", "").Trim();
            job.Log("正在读取离线导入的聊天记录…");
            var offline = await Task.Run(() => ChatStore.LoadOfflineSnapshot(offlineName, job.Log), ct);
            job.Log($"已读取 {offline.Conversations.Count} 个会话、{offline.TotalMessages:N0} 条消息（离线数据）", "ok");
            return offline;
        }
        var account = RequireAccount();
        var snapshot = await Task.Run(() => ChatStore.LoadSnapshot(account, job.Log, job.SetProgress, ct), ct);
        job.Log($"已读取 {snapshot.Conversations.Count} 个会话、{snapshot.TotalMessages:N0} 条消息（{snapshot.LoadSeconds:F1} 秒）", "ok");
        return snapshot;
    }

    private static WeChatAccount? ResolveMediaAccount(ChatSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.AccountDir)) return null;
        return WeChatDataLocator.FindAccountByPath(snapshot.AccountDir);
    }

    private static string? SafeCombine(string root, string rel)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(rootFull, rel.Replace('/', Path.DirectorySeparatorChar)));
        return full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private static string? DetectBackupPrefix(IEnumerable<string> names)
    {
        var list = names.Select(n => n.Replace('\\', '/').TrimStart('/')).Where(n => n.Length > 0).ToList();
        bool HasAt(List<string> items, string prefix, string dir) => items.Any(n => n.StartsWith(prefix + dir + "/", StringComparison.OrdinalIgnoreCase));
        if (HasAt(list, "", "db_storage") || HasAt(list, "", "msg") || HasAt(list, "", "config")) return "";
        if (HasAt(list, "", "data")) return "data/";
        var first = list[0].Split('/')[0] + "/";
        if (list.All(n => n.StartsWith(first, StringComparison.OrdinalIgnoreCase)))
        {
            var rest = list.Select(n => n[first.Length..]).ToList();
            if (HasAt(rest, "", "db_storage") || HasAt(rest, "", "msg") || HasAt(rest, "", "config")) return first;
            if (HasAt(rest, "", "data")) return first + "data/";
        }
        return null;
    }

    private static string? LocateBackupDataDir(string dir)
    {
        if (Directory.Exists(Path.Combine(dir, "db_storage"))) return dir;
        var data = Path.Combine(dir, "data");
        if (Directory.Exists(Path.Combine(data, "db_storage"))) return data;
        try
        {
            var subs = Directory.GetDirectories(dir);
            if (subs.Length == 1)
            {
                var sub = subs[0];
                if (Directory.Exists(Path.Combine(sub, "db_storage"))) return sub;
                var subData = Path.Combine(sub, "data");
                if (Directory.Exists(Path.Combine(subData, "db_storage"))) return subData;
            }
        }
        catch
        {
            // Directory probing is best effort.
        }
        return null;
    }

    // ───────────────────────── 备份还原 ─────────────────────────

    private static async Task<ToolResult> RunRestoreAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var status = WeChatDetector.Detect();
        var backup = ToolCatalog.ResolveTokens(fields.GetValueOrDefault("backup", "").Trim(), status).Trim().Trim('"');
        if (backup.Length == 0) throw new InvalidOperationException("请选择要还原的备份（backup_*.zip 或备份目录）。");
        if (!File.Exists(backup) && !Directory.Exists(backup)) throw new InvalidOperationException($"备份不存在：{backup}");
        var target = ToolCatalog.ResolveTokens(fields.GetValueOrDefault("target", "").Trim(), status).Trim().Trim('"');
        if (target.Length == 0) target = RequireAccount().AccountDir;
        target = Path.GetFullPath(target.TrimEnd('\\', '/'));
        var mode = fields.GetValueOrDefault("mode", "overwrite") == "replace" ? "replace" : "overwrite";
        var scanOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        var dataRoot = WeChatDataLocator.FindDataRoot();
        var sep = Path.DirectorySeparatorChar;
        var isWeChatData = (dataRoot is not null && (string.Equals(target, dataRoot.TrimEnd(sep), StringComparison.OrdinalIgnoreCase) || target.StartsWith(dataRoot.TrimEnd(sep) + sep, StringComparison.OrdinalIgnoreCase)))
            || WeChatDataLocator.FindAccounts().Any(a => string.Equals(a.AccountDir, target, StringComparison.OrdinalIgnoreCase) || a.AccountDir.StartsWith(target + sep, StringComparison.OrdinalIgnoreCase) || target.StartsWith(a.AccountDir + sep, StringComparison.OrdinalIgnoreCase));
        if (isWeChatData)
        {
            var running = GetWeChatProcesses();
            if (running.Count > 0)
                throw new InvalidOperationException($"检测到 {running.Count} 个微信进程正在运行，请先完全退出微信后再还原。");
        }

        job.Log("正在检查备份…");
        var isZip = File.Exists(backup) && backup.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        string? sourceDir = null;
        ZipArchive? zip = null;
        var zipPrefix = "";
        var zipEntries = new List<(string Rel, long Size)>();
        var dirEntries = new List<(string Rel, string Source, long Size)>();
        try
        {
            if (isZip)
            {
                zip = ZipFile.OpenRead(backup);
                var names = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).Select(e => e.FullName.Replace('\\', '/')).ToList();
                zipPrefix = DetectBackupPrefix(names) ?? throw new InvalidOperationException("备份文件结构无法识别：压缩包中没有找到 db_storage、msg 或 config 目录。");
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    var full = entry.FullName.Replace('\\', '/');
                    if (!full.StartsWith(zipPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var rel = full[zipPrefix.Length..].TrimStart('/');
                    if (rel.Length == 0 || rel.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)) continue;
                    zipEntries.Add((rel, entry.Length));
                }
                job.Log($"已识别压缩备份：{Path.GetFileName(backup)}（{zipEntries.Count:N0} 个文件，{FormatSize(zipEntries.Sum(e => e.Size))}）");
            }
            else
            {
                if (File.Exists(backup)) throw new InvalidOperationException("请选择 .zip 备份文件或备份目录。");
                sourceDir = LocateBackupDataDir(backup) ?? throw new InvalidOperationException("备份目录结构无法识别：没有找到 data 或 db_storage 目录。");
                var all = Directory.EnumerateFiles(sourceDir, "*", scanOptions)
                    .Where(f => !f.EndsWith("-shm", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (var file in all)
                    dirEntries.Add((Path.GetRelativePath(sourceDir, file), file, new FileInfo(file).Length));
                job.Log($"已识别目录备份：{sourceDir}（{dirEntries.Count:N0} 个文件，{FormatSize(dirEntries.Sum(e => e.Size))}）");
            }
            if (zipEntries.Count == 0 && dirEntries.Count == 0)
                throw new InvalidOperationException("备份中没有可还原的文件。");

            if (sourceDir is not null)
            {
                var sourceFull = Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (target.StartsWith(sourceFull, StringComparison.OrdinalIgnoreCase) || sourceFull.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("还原目标目录不能与备份目录重叠，请换一个目标目录。");
            }

            Directory.CreateDirectory(target);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string? safetyPath = null;
            if (mode == "replace")
            {
                if (Directory.EnumerateFileSystemEntries(target).Any())
                {
                    safetyPath = target + ".pre-restore-" + stamp;
                    job.Log("正在保留原数据目录…");
                    if (Directory.Exists(safetyPath)) Directory.Delete(safetyPath, recursive: true);
                    Directory.Move(target, safetyPath);
                    Directory.CreateDirectory(target);
                    job.Log($"原目录已保留到：{safetyPath}");
                }
            }
            else
            {
                var dbDir = Path.Combine(target, "db_storage");
                if (Directory.Exists(dbDir) && Directory.EnumerateFiles(dbDir, "*", scanOptions).Any())
                {
                    var safetyDir = Path.Combine(ResolveOutputDir("", "backup"), "pre_restore_" + stamp, "db_storage");
                    job.Log("正在备份目标数据库…");
                    var copied = 0;
                    try
                    {
                        CopyDirectorySimple(dbDir, safetyDir, ref copied);
                        safetyPath = Path.GetDirectoryName(safetyDir);
                        job.Log($"目标数据库已备份到：{safetyPath}（{copied} 个文件）", "ok");
                    }
                    catch (Exception ex)
                    {
                        job.Log($"备份目标数据库失败：{ex.Message}", "warn");
                    }
                }
            }

            job.Log("正在还原文件…");
            long restoredFiles = 0;
            long restoredBytes = 0;
            var failed = 0;
            var restored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var totalFiles = isZip ? zipEntries.Count : dirEntries.Count;
            var totalBytes = isZip ? zipEntries.Sum(e => e.Size) : dirEntries.Sum(e => e.Size);
            var lastLog = DateTime.UtcNow;

            void Report()
            {
                var now = DateTime.UtcNow;
                if ((now - lastLog).TotalSeconds < 1.2 && restoredFiles < totalFiles) return;
                lastLog = now;
                job.SetProgress((int)Math.Min(99, restoredFiles * 100 / Math.Max(1, totalFiles)));
                job.Log($"已还原 {restoredFiles:N0} / {totalFiles:N0} 个文件（{FormatSize(restoredBytes)} / {FormatSize(totalBytes)}）");
            }

            if (zip is not null)
            {
                var map = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    var full = entry.FullName.Replace('\\', '/');
                    if (!full.StartsWith(zipPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var rel = full[zipPrefix.Length..].TrimStart('/');
                    if (rel.Length == 0 || rel.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)) continue;
                    map[rel] = entry;
                }
                foreach (var (rel, entry) in map)
                {
                    ct.ThrowIfCancellationRequested();
                    var dest = SafeCombine(target, rel);
                    if (dest is null) continue;
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        await Task.Run(() =>
                        {
                            using var input = entry.Open();
                            using var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
                            input.CopyTo(output, 1 << 20);
                        }, ct);
                        restoredFiles++;
                        restoredBytes += entry.Length;
                        restored.Add(rel.Replace('\\', '/'));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        failed++;
                        job.Log($"还原失败：{rel}（{ex.Message}）", "warn");
                    }
                    Report();
                }
            }
            else
            {
                foreach (var (rel, source, size) in dirEntries)
                {
                    ct.ThrowIfCancellationRequested();
                    var dest = SafeCombine(target, rel);
                    if (dest is null) continue;
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        File.Copy(source, dest, overwrite: true);
                        restoredFiles++;
                        restoredBytes += size;
                        restored.Add(rel.Replace('\\', '/'));
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        job.Log($"还原失败：{rel}（{ex.Message}）", "warn");
                    }
                    Report();
                }
            }

            var staleRemoved = 0;
            var targetDb = Path.Combine(target, "db_storage");
            if (Directory.Exists(targetDb))
            {
                foreach (var file in Directory.EnumerateFiles(targetDb, "*", scanOptions))
                {
                    var name = Path.GetFileName(file);
                    if (!name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) && !name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)) continue;
                    var rel = Path.GetRelativePath(target, file).Replace('\\', '/');
                    if (restored.Contains(rel)) continue;
                    try
                    {
                        File.Delete(file);
                        staleRemoved++;
                    }
                    catch
                    {
                        // Locked or read-only; leave it.
                    }
                }
            }
            if (staleRemoved > 0) job.Log($"已清理 {staleRemoved} 个旧的数据库日志文件（-wal / -shm）");

            job.SetProgress(100);
            var hasDb = Directory.Exists(targetDb);
            job.Log($"还原完成：{restoredFiles:N0} 个文件（{FormatSize(restoredBytes)}）" + (failed > 0 ? $"，{failed} 个失败" : ""), restoredFiles > 0 ? "ok" : "warn");
            if (!hasDb) job.Log("还原后的目标目录中没有 db_storage，请确认备份与目标账号目录是否匹配", "warn");
            sw.Stop();

            var lines = new List<string>
            {
                $"备份来源 · {backup}",
                $"还原方式 · {(mode == "replace" ? "清空目标目录后还原" : "覆盖同名文件")}",
                $"还原文件 · {restoredFiles:N0} 个（{FormatSize(restoredBytes)}）",
                $"还原目标 · {target}",
            };
            if (failed > 0) lines.Add($"失败 · {failed} 个");
            lines.Add($"还原前备份 · {(safetyPath is null ? "未创建" : safetyPath)}");
            lines.Add("提示 · 请重新打开微信确认聊天记录正常显示");
            lines.Add($"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒");

            var html = new StringBuilder();
            html.Append(BuildKeyValueTable(new[]
            {
                ("备份来源", backup),
                ("还原方式", mode == "replace" ? "清空目标目录后还原" : "覆盖同名文件"),
                ("还原文件", $"{restoredFiles:N0} 个（{FormatSize(restoredBytes)}）"),
                ("还原目标", target),
                ("还原前备份", safetyPath ?? "未创建"),
            }));
            html.Append($"<div class=\"report-actions\"><button class=\"btn btn-ghost btn-sm\" type=\"button\" data-open-path=\"{Escape(target)}\"><svg class=\"icon\"><use href=\"#i-folder\"></use></svg>打开还原目录</button></div>");
            return new ToolResult($"已还原 {restoredFiles:N0} 个文件", lines, html.ToString());
        }
        finally
        {
            zip?.Dispose();
        }
    }

    // ───────────────────────── 聊天记录导入 ─────────────────────────

    private static bool LooksLikeExportJson(string path)
    {
        try
        {
            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[4096];
            var read = reader.Read(buffer, 0, buffer.Length);
            var head = new string(buffer, 0, read);
            return head.Contains("\"conversations\"", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static string DetectImportKind(string source, out string? backupDataDir, out List<string> jsonFiles)
    {
        backupDataDir = null;
        jsonFiles = [];
        if (File.Exists(source))
        {
            if (source.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                jsonFiles.Add(source);
                return "export-json";
            }
            if (source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return "backup";
            throw new InvalidOperationException("无法识别的文件类型：请选择导出的 .json 文件或备份的 .zip 文件。");
        }
        var dataDir = LocateBackupDataDir(source);
        if (dataDir is not null)
        {
            backupDataDir = dataDir;
            return "backup";
        }
        var jsons = Directory.EnumerateFiles(source, "*.json", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        if (jsons.Count > 0 && jsons.Any(LooksLikeExportJson))
        {
            jsonFiles = jsons.Where(LooksLikeExportJson).ToList();
            return "export-json";
        }
        throw new InvalidOperationException("没有在所选位置找到导出的 JSON 文件或备份数据（data / db_storage 目录）。");
    }

    private static string JsonStr(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return "";
        return v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }

    private static string? JsonStrOrNull(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return null;
        var s = v.GetString();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    private static long? JsonLong(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number) return null;
        return v.TryGetInt64(out var l) ? l : null;
    }

    private static double? JsonDouble(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number) return null;
        return v.TryGetDouble(out var d) ? d : null;
    }

    private static bool JsonBool(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static ChatMessage ParseExportMessage(JsonElement m, string conversation, int index)
    {
        var timestamp = JsonLong(m, "timestamp") ?? 0;
        var sender = JsonStr(m, "sender");
        var senderUsername = JsonStr(m, "senderUsername");
        var typeCode = (int)(JsonLong(m, "typeCode") ?? 0);
        var typeLabel = JsonStr(m, "type");
        var text = JsonStr(m, "text");
        var isSystem = JsonBool(m, "isSystem");
        var isRecall = JsonBool(m, "isRecall");

        string? stickerMd5 = null;
        string? quoteSender = null, quoteText = null;
        string? cardKind = null, cardTitle = null, cardDesc = null, cardUrl = null;
        double? voiceSeconds = null;
        string? voiceTranscript = null;
        long? mediaSize = null, mediaThumbSize = null, mediaHdSize = null;
        double? mediaSeconds = null;
        string? mediaMd5 = null;

        if (m.TryGetProperty("quote", out var q) && q.ValueKind == JsonValueKind.Object)
        {
            quoteSender = JsonStrOrNull(q, "sender");
            quoteText = JsonStrOrNull(q, "text");
        }
        if (m.TryGetProperty("card", out var c) && c.ValueKind == JsonValueKind.Object)
        {
            cardKind = JsonStrOrNull(c, "kind");
            cardTitle = JsonStrOrNull(c, "title");
            cardDesc = JsonStrOrNull(c, "desc");
            cardUrl = JsonStrOrNull(c, "url");
        }
        if (m.TryGetProperty("voice", out var v) && v.ValueKind == JsonValueKind.Object)
        {
            voiceSeconds = JsonDouble(v, "seconds");
            voiceTranscript = JsonStrOrNull(v, "transcript");
        }
        if (m.TryGetProperty("sticker", out var st) && st.ValueKind == JsonValueKind.Object)
            stickerMd5 = JsonStrOrNull(st, "md5");
        if (m.TryGetProperty("video", out var vd) && vd.ValueKind == JsonValueKind.Object)
        {
            mediaSeconds = JsonDouble(vd, "seconds");
            mediaSize = JsonLong(vd, "size");
            mediaMd5 = JsonStrOrNull(vd, "md5");
        }
        if (m.TryGetProperty("image", out var im) && im.ValueKind == JsonValueKind.Object)
        {
            mediaSize ??= JsonLong(im, "size");
            mediaMd5 ??= JsonStrOrNull(im, "md5");
        }

        return new ChatMessage(
            Conversation: conversation,
            LocalId: index,
            ServerId: 0,
            SenderUsername: senderUsername,
            SenderName: sender,
            Timestamp: timestamp,
            TypeCode: typeCode,
            TypeLabel: typeLabel,
            Text: text,
            IsSystem: isSystem,
            IsRecall: isRecall,
            StickerMd5: stickerMd5,
            QuoteSender: quoteSender,
            QuoteText: quoteText,
            CardKind: cardKind,
            CardTitle: cardTitle,
            CardDesc: cardDesc,
            CardUrl: cardUrl,
            VoiceSeconds: voiceSeconds,
            VoiceTranscript: voiceTranscript,
            MediaSize: mediaSize,
            MediaMd5: mediaMd5,
            MediaSeconds: mediaSeconds,
            MediaThumbSize: mediaThumbSize,
            MediaHdSize: mediaHdSize);
    }

    private static async Task<ChatSnapshot> ImportExportJsonAsync(List<string> files, ToolJob job, CancellationToken ct)
    {
        var contacts = new Dictionary<string, string>(StringComparer.Ordinal);
        var messagesByConv = new Dictionary<string, List<ChatMessage>>(StringComparer.Ordinal);
        var convInfo = new Dictionary<string, (string DisplayName, bool IsGroup, string DbFile)>(StringComparer.Ordinal);
        var wxid = "";
        long totalMessages = 0;
        var done = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            job.Log($"正在读取 {Path.GetFileName(file)} …");
            var text = await File.ReadAllTextAsync(file, ct);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) continue;
            if (wxid.Length == 0) wxid = JsonStr(root, "account");
            if (!root.TryGetProperty("conversations", out var convsEl) || convsEl.ValueKind != JsonValueKind.Array) continue;
            foreach (var convEl in convsEl.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var username = JsonStr(convEl, "username");
                if (username.Length == 0) username = "unknown";
                var display = JsonStr(convEl, "name");
                if (display.Length == 0) display = username;
                var isGroup = JsonBool(convEl, "isGroup");
                if (!messagesByConv.TryGetValue(username, out var list))
                {
                    list = [];
                    messagesByConv[username] = list;
                    convInfo[username] = (display, isGroup, Path.GetFileName(file));
                }
                if (!contacts.ContainsKey(username)) contacts[username] = display;
                if (convEl.TryGetProperty("messages", out var msgsEl) && msgsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in msgsEl.EnumerateArray())
                    {
                        ct.ThrowIfCancellationRequested();
                        var msg = ParseExportMessage(m, username, list.Count + 1);
                        list.Add(msg);
                        totalMessages++;
                        if (msg.SenderUsername.Length > 0 && msg.SenderName.Length > 0 && msg.SenderName != "我" && !contacts.ContainsKey(msg.SenderUsername))
                            contacts[msg.SenderUsername] = msg.SenderName;
                    }
                }
            }
            job.SetProgress(10 + (int)(70.0 * done / files.Count));
        }
        if (totalMessages == 0) throw new InvalidOperationException("JSON 中没有找到可导入的消息，请确认是用「聊天记录导出」的 JSON 格式导出的文件。");
        if (wxid.Length > 0 && !contacts.ContainsKey(wxid)) contacts[wxid] = "我";

        var conversations = new List<ConversationInfo>();
        foreach (var (username, list) in messagesByConv)
        {
            if (list.Count == 0) continue;
            list.Sort((a, b) => a.Timestamp != b.Timestamp ? a.Timestamp.CompareTo(b.Timestamp) : a.LocalId.CompareTo(b.LocalId));
            for (var i = 0; i < list.Count; i++) list[i] = list[i] with { LocalId = i + 1 };
            var info = convInfo[username];
            conversations.Add(new ConversationInfo(username, info.DisplayName, info.IsGroup, list.Count, list[^1].Timestamp, "", info.DbFile));
        }
        conversations = conversations.OrderByDescending(c => c.LastTimestamp).ToList();
        job.Log($"已解析 {conversations.Count} 个会话、{totalMessages:N0} 条消息", "ok");
        return new ChatSnapshot
        {
            Wxid = wxid,
            AccountDir = "",
            Contacts = contacts,
            Conversations = conversations,
            MessagesByConversation = messagesByConv,
            TotalMessages = totalMessages,
            DecryptedDatabases = 0,
            LoadSeconds = 0,
        };
    }

    private static async Task<ChatSnapshot> ImportBackupAsync(string backupSource, string? backupDataDir, string keyText, string keyFile, ToolJob job, CancellationToken ct)
    {
        var tempDirs = new List<string>();
        try
        {
            string dbStorageDir;
            var accountDir = "";
            var zipPrefixName = "";
            if (backupDataDir is not null)
            {
                dbStorageDir = Path.Combine(backupDataDir, "db_storage");
                accountDir = backupDataDir;
                job.Log($"已识别目录备份：{backupDataDir}");
            }
            else
            {
                job.Log("正在读取压缩备份中的数据库…");
                using var zip = ZipFile.OpenRead(backupSource);
                var names = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).Select(e => e.FullName.Replace('\\', '/')).ToList();
                var prefix = DetectBackupPrefix(names) ?? throw new InvalidOperationException("备份压缩包结构无法识别：没有找到 db_storage 目录。");
                if (prefix.Length > 1) zipPrefixName = prefix.TrimEnd('/').Split('/')[^1];
                var tempRoot = Path.Combine(Path.GetTempPath(), "WeChatTools", "import_zip_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Environment.ProcessId);
                Directory.CreateDirectory(tempRoot);
                tempDirs.Add(tempRoot);
                var dbPrefix = prefix + "db_storage/";
                var totalZipBytes = Math.Max(1L, zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name) && e.FullName.Replace('\\', '/').StartsWith(dbPrefix, StringComparison.OrdinalIgnoreCase)).Sum(e => e.Length));
                long extractedBytes = 0;
                var extracted = 0;
                foreach (var entry in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    var full = entry.FullName.Replace('\\', '/');
                    if (!full.StartsWith(dbPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var rel = full[dbPrefix.Length..];
                    if (rel.Length == 0 || rel.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)) continue;
                    var dest = SafeCombine(tempRoot, "db_storage/" + rel);
                    if (dest is null) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    await Task.Run(() =>
                    {
                        using var input = entry.Open();
                        using var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
                        input.CopyTo(output, 1 << 20);
                    }, ct);
                    extracted++;
                    extractedBytes += entry.Length;
                    if (extracted % 20 == 0) job.SetProgress(5 + (int)(20.0 * Math.Min(1.0, extractedBytes / (double)totalZipBytes)));
                }
                job.Log($"已解压 {extracted} 个数据库文件（{FormatSize(extractedBytes)}）");
                dbStorageDir = Path.Combine(tempRoot, "db_storage");
            }

            var candidateKeys = new List<byte[]>();
            foreach (Match match in KeyHexRegex.Matches(keyText)) candidateKeys.Add(Convert.FromHexString(match.Value));
            if (!string.IsNullOrWhiteSpace(keyFile))
            {
                if (!File.Exists(keyFile)) throw new InvalidOperationException($"密钥文件不存在：{keyFile}");
                var content = await File.ReadAllTextAsync(keyFile, ct);
                foreach (Match match in KeyHexRegex.Matches(content)) candidateKeys.Add(Convert.FromHexString(match.Value));
            }
            candidateKeys = candidateKeys.GroupBy(Convert.ToHexString).Select(g => g.First()).ToList();
            if (candidateKeys.Count > 0) job.Log($"已读取 {candidateKeys.Count} 个候选密钥");

            var needed = new List<string>();
            foreach (var rel in new[] { "contact/contact.db", "session/session.db" })
                if (File.Exists(Path.Combine(dbStorageDir, rel.Replace('/', Path.DirectorySeparatorChar)))) needed.Add(rel);
            var msgDir = Path.Combine(dbStorageDir, "message");
            if (Directory.Exists(msgDir))
                needed.AddRange(Directory.GetFiles(msgDir, "message_*.db").Select(f => "message/" + Path.GetFileName(f)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
            if (needed.Count == 0) throw new InvalidOperationException("备份的 db_storage 中没有找到聊天数据库（contact / session / message_*.db）。");
            job.Log($"需要读取的数据库：{needed.Count} 个");

            var workDir = Path.Combine(Path.GetTempPath(), "WeChatTools", "import_db_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Environment.ProcessId);
            Directory.CreateDirectory(workDir);
            tempDirs.Add(workDir);

            Dictionary<string, DbKeyInfo>? liveMap = null;
            var ok = 0;
            var failed = 0;
            var done = 0;
            foreach (var rel in needed)
            {
                ct.ThrowIfCancellationRequested();
                done++;
                var src = Path.Combine(dbStorageDir, rel.Replace('/', Path.DirectorySeparatorChar));
                var dest = Path.Combine(workDir, rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (IsPlainSqlite(src))
                {
                    File.Copy(src, dest, overwrite: true);
                    ok++;
                    continue;
                }
                var page1 = new byte[WeChatKeyService.PageSize];
                var hasPage = false;
                try
                {
                    using var fs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    hasPage = fs.ReadAtLeast(page1, page1.Length, throwOnEndOfStream: false) == page1.Length;
                }
                catch
                {
                    hasPage = false;
                }
                byte[]? key = null;
                if (hasPage)
                {
                    foreach (var candidate in candidateKeys)
                    {
                        if (WeChatKeyService.VerifyKey(candidate, page1))
                        {
                            key = candidate;
                            break;
                        }
                    }
                    if (key is null)
                    {
                        if (liveMap is null)
                        {
                            try
                            {
                                job.Log("尝试从运行中的微信进程提取密钥…");
                                var scan = await Task.Run(() => WeChatKeyService.ExtractKeys(dbStorageDir, job.Log, force: true), ct);
                                liveMap = scan.Keys.ToDictionary(k => k.Key.Replace('\\', '/'), k => k.Value, StringComparer.OrdinalIgnoreCase);
                                job.Log(scan.Keys.Count > 0 ? $"从微信进程获取到 {scan.Keys.Count} 个数据库密钥" : "未能从微信进程获取到密钥", scan.Keys.Count > 0 ? "ok" : "warn");
                            }
                            catch (Exception ex)
                            {
                                liveMap = new Dictionary<string, DbKeyInfo>(StringComparer.OrdinalIgnoreCase);
                                job.Log($"从微信进程获取密钥失败：{ex.Message}", "warn");
                            }
                        }
                        if (liveMap.TryGetValue(rel, out var info))
                        {
                            var liveKey = Convert.FromHexString(info.EncKeyHex);
                            if (WeChatKeyService.VerifyKey(liveKey, page1)) key = liveKey;
                        }
                    }
                }
                if (key is null)
                {
                    failed++;
                    job.Log($"跳过 {rel}（没有匹配的密钥）", "warn");
                    continue;
                }
                try
                {
                    SqlCipherDecryptor.DecryptDatabase(src, dest, key, mergeWal: true);
                    if (IsPlainSqlite(dest)) ok++;
                    else
                    {
                        failed++;
                        job.Log($"解密失败：{rel}", "warn");
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    job.Log($"解密失败：{rel}（{ex.Message}）", "warn");
                }
                job.SetProgress(30 + (int)(40.0 * done / needed.Count));
            }
            if (ok == 0)
                throw new InvalidOperationException("备份数据库解密失败：请确认密钥文件（key.txt）与该备份对应，或登录同一微信账号后重试。");
            if (failed > 0) job.Log($"有 {failed} 个数据库未能解密，已跳过", "warn");

            var accountName = "";
            if (accountDir.Length > 0) accountName = Path.GetFileName(accountDir.TrimEnd('\\', '/'));
            else if (zipPrefixName.Length > 0) accountName = zipPrefixName;
            var wxid = accountName.Length > 0 ? Regex.Replace(accountName, "_[0-9a-fA-F]{4}$", "") : "";
            job.Log("正在解析聊天记录…");
            var snapshot = ChatStore.BuildSnapshotFromCache(workDir, wxid, accountDir, job.SetProgress, ct);
            job.Log($"已解析 {snapshot.Conversations.Count} 个会话、{snapshot.TotalMessages:N0} 条消息", "ok");
            return snapshot;
        }
        finally
        {
            foreach (var dir in tempDirs)
            {
                try
                {
                    if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                }
                catch
                {
                    // Temp cleanup is best effort.
                }
            }
        }
    }

    private static async Task<ToolResult> RunImportAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var status = WeChatDetector.Detect();
        var source = ToolCatalog.ResolveTokens(fields.GetValueOrDefault("source", "").Trim(), status).Trim().Trim('"');
        if (source.Length == 0) throw new InvalidOperationException("请选择导入来源（导出的 JSON 文件/目录，或备份的 zip / 数据目录）。");
        if (!File.Exists(source) && !Directory.Exists(source)) throw new InvalidOperationException($"导入来源不存在：{source}");
        var keyFile = ToolCatalog.ResolveTokens(fields.GetValueOrDefault("keyFile", "").Trim(), status).Trim().Trim('"');
        var keyText = fields.GetValueOrDefault("key", "").Trim();
        var name = fields.GetValueOrDefault("name", "").Trim();
        if (name.Length == 0) name = DateTime.Now.ToString("yyyyMMdd_HHmmss");

        job.Log("正在检查导入来源…");
        var kind = DetectImportKind(source, out var backupDataDir, out var jsonFiles);
        ChatSnapshot snapshot;
        string kindLabel;
        if (kind == "export-json")
        {
            kindLabel = "导出 JSON";
            job.Log(jsonFiles.Count == 1 ? $"识别为导出 JSON 文件：{Path.GetFileName(jsonFiles[0])}" : $"识别为导出 JSON 目录：{jsonFiles.Count} 个文件");
            snapshot = await ImportExportJsonAsync(jsonFiles, job, ct);
        }
        else
        {
            kindLabel = "备份数据";
            job.Log(source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? $"识别为压缩备份：{Path.GetFileName(source)}" : "识别为备份数据目录");
            snapshot = await ImportBackupAsync(source, backupDataDir, keyText, keyFile, job, ct);
        }

        var first = snapshot.Conversations.Count > 0 ? snapshot.Conversations.Min(c => snapshot.MessagesByConversation.TryGetValue(c.Username, out var l) && l.Count > 0 ? l[0].Timestamp : c.LastTimestamp) : 0;
        var last = snapshot.Conversations.Count > 0 ? snapshot.Conversations.Max(c => c.LastTimestamp) : 0;
        job.Log("正在保存离线数据…");
        var meta = new OfflineImportMeta(name, kind, source, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), snapshot.Wxid, snapshot.Conversations.Count, snapshot.TotalMessages, first, last);
        var dir = ChatStore.SaveOfflineSnapshot(name, snapshot, meta);
        var savedName = Path.GetFileName(dir);
        job.SetProgress(100);
        job.Log($"导入完成：{snapshot.Conversations.Count} 个会话、{snapshot.TotalMessages:N0} 条消息，离线数据名称：{savedName}", "ok");
        sw.Stop();

        var lines = new List<string>
        {
            $"来源类型 · {kindLabel}",
            $"导入来源 · {source}",
            $"会话数量 · {snapshot.Conversations.Count} 个",
            $"消息数量 · {snapshot.TotalMessages:N0} 条",
        };
        if (first > 0 && last > 0) lines.Add($"时间范围 · {FormatTimeFull(first)} ~ {FormatTimeFull(last)}");
        lines.Add($"离线数据名称 · {savedName}");
        lines.Add("使用方式 · 在「聊天记录搜索」「聊天记录分析」「聊天记录导出」的数据来源中选择「离线导入数据」");
        lines.Add($"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒");

        var html = new StringBuilder();
        html.Append(BuildKeyValueTable(new[]
        {
            ("来源类型", kindLabel),
            ("会话数量", $"{snapshot.Conversations.Count} 个"),
            ("消息数量", $"{snapshot.TotalMessages:N0} 条"),
            ("离线数据名称", savedName),
        }));
        if (snapshot.Conversations.Count > 0)
        {
            html.Append("<div class=\"report-table-wrap\"><table class=\"report-table\"><colgroup><col style=\"width:56px\"><col><col style=\"width:96px\"><col style=\"width:150px\"></colgroup><thead><tr><th>#</th><th>会话</th><th>消息数</th><th>最后消息</th></tr></thead><tbody>");
            var index = 0;
            foreach (var conv in snapshot.Conversations.Take(15))
            {
                index++;
                html.Append("<tr>");
                html.Append($"<td class=\"nowrap\">{index}</td>");
                html.Append($"<td class=\"report-text\">{Escape(conv.DisplayName)}</td>");
                html.Append($"<td class=\"nowrap\">{conv.MessageCount:N0}</td>");
                html.Append($"<td class=\"nowrap\">{FormatTimeFull(conv.LastTimestamp)}</td>");
                html.Append("</tr>");
            }
            html.Append("</tbody></table></div>");
            if (snapshot.Conversations.Count > 15) html.Append($"<p class=\"report-note\">共 {snapshot.Conversations.Count} 个会话，仅显示最近 15 个。</p>");
        }
        html.Append("<p class=\"report-note\">在「聊天记录搜索」「聊天记录分析」「聊天记录导出」中把「数据来源」选为「离线导入数据」即可使用，名称留空则使用最近一次导入。</p>");
        return new ToolResult($"已导入 {snapshot.Conversations.Count} 个会话", lines, html.ToString());
    }
}
