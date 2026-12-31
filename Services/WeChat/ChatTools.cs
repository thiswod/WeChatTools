using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WeChatTools.Models;

namespace WeChatTools.Services.WeChat;

public static partial class ChatTools
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions ExportJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    [GeneratedRegex(@"[\u4e00-\u9fff]{2,}")]
    private static partial Regex CjkRunRegex();

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9_']{1,}")]
    private static partial Regex AsciiWordRegex();

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "我们", "你们", "他们", "她们", "什么", "这个", "那个", "一个", "没有", "不是", "就是", "可以", "还是", "但是",
        "因为", "所以", "然后", "现在", "知道", "觉得", "时候", "自己", "这样", "那样", "怎么", "已经", "可能", "应该",
        "如果", "的话", "一下", "一点", "一样", "还有", "只是", "不过", "其实", "真的", "哈哈", "呵呵", "嗯嗯", "好的",
        "好吧", "是的", "对的", "没事", "谢谢", "你好", "在吗", "收到", "不会", "不要", "不能", "出来", "起来", "下来",
        "上去", "过来", "过去", "里面", "外面", "上面", "下面", "前面", "后面", "一起", "一直", "一定", "一般", "一些",
        "这些", "那些", "这里", "那里", "哪里", "为什么", "是不是", "有没有", "怎么样", "感觉", "东西", "时间", "今天",
        "明天", "昨天", "晚上", "早上", "下午", "上午", "时候", "应该", "需要", "比较", "非常", "有点", "好像", "估计",
        "the", "and", "to", "of", "is", "in", "it", "you", "that", "for", "on", "with", "this", "are", "be", "or", "as",
        "at", "an", "by", "not", "have", "was", "but", "from", "they", "will", "would", "can", "if", "do", "what", "so",
        "up", "out", "about", "get", "just", "like", "me", "my", "your", "we", "he", "she", "his", "her", "its", "our",
        "their", "i", "im", "ok", "okay", "yes", "no", "is", "are", "was", "were", "been", "has", "had", "did", "does",
    };

    public static async Task<ToolResult> RunAsync(string toolId, Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        return toolId switch
        {
            "chat-search" => await RunSearchAsync(fields, job, ct),
            "chat-export" => await RunExportAsync(fields, job, ct),
            "chat-analysis" => await RunAnalysisAsync(fields, job, ct),
            "chat-backup" => await RunBackupAsync(fields, job, ct),
            "chat-restore" => await RunRestoreAsync(fields, job, ct),
            "chat-import" => await RunImportAsync(fields, job, ct),
            "anti-recall" => await RunAntiRecallAsync(fields, job, ct),
            "dat-image" => await RunDatImageAsync(fields, job, ct),
            "multi-open" => await RunMultiOpenAsync(fields, job, ct),
            "account-switch" => await RunAccountSwitchAsync(fields, job, ct),
            "process-manager" => await RunProcessManagerAsync(fields, job, ct),
            "env-check" => await RunEnvCheckAsync(fields, job, ct),
            "silk-audio" => await RunSilkAudioAsync(fields, job, ct),
            "dat-video" => await RunDatVideoAsync(fields, job, ct),
            "emoji-extract" => await RunEmojiExtractAsync(fields, job, ct),
            "file-organizer" => await RunFileOrganizerAsync(fields, job, ct),
            "cache-clean" => await RunCacheCleanAsync(fields, job, ct),
            "big-file" => await RunBigFileAsync(fields, job, ct),
            "dup-file" => await RunDupFileAsync(fields, job, ct),
            "data-migrate" => await RunDataMigrateAsync(fields, job, ct),
            "db-decrypt" => await RunDbDecryptAsync(fields, job, ct),
            "key-extract" => await RunKeyExtractAsync(fields, job, ct),
            "qr-tool" => await RunQrToolAsync(fields, job, ct),
            "link-convert" => await RunLinkConvertAsync(fields, job, ct),
            "timestamp" => await RunTimestampAsync(fields, job, ct),
            _ => throw new NotSupportedException("该工具尚未接入真实功能。"),
        };
    }

    // ───────────────────────── 聊天记录搜索 ─────────────────────────

    private static async Task<ToolResult> RunSearchAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var keyword = fields.GetValueOrDefault("keyword", "").Trim();
        if (keyword.Length == 0) throw new InvalidOperationException("请输入要搜索的关键词。");
        var scope = fields.GetValueOrDefault("scope", "all");
        var conversation = fields.GetValueOrDefault("conversation", "");
        var match = fields.GetValueOrDefault("match", "contains");
        var sw = Stopwatch.StartNew();

        var snapshot = await LoadSnapshotForSourceAsync(fields, job, ct);
        job.Log($"正在搜索关键词「{keyword}」…");
        job.SetProgress(60);

        var hits = new List<(ConversationInfo Conv, ChatMessage Msg)>();
        foreach (var conv in snapshot.Conversations)
        {
            ct.ThrowIfCancellationRequested();
            if (scope == "group" && !conv.IsGroup) continue;
            if (scope == "private" && conv.IsGroup) continue;
            if (!string.IsNullOrEmpty(conversation) && !string.Equals(conv.Username, conversation, StringComparison.Ordinal)) continue;
            if (!snapshot.MessagesByConversation.TryGetValue(conv.Username, out var list)) continue;
            foreach (var msg in list)
            {
                if (msg.IsSystem) continue;
                var ok = match == "exact"
                    ? string.Equals(msg.Text.Trim(), keyword, StringComparison.OrdinalIgnoreCase)
                    : msg.Text.Contains(keyword, StringComparison.OrdinalIgnoreCase);
                if (ok) hits.Add((conv, msg));
            }
        }

        hits = hits.OrderByDescending(h => h.Msg.Timestamp).ToList();
        var total = hits.Count;
        var conversationCount = hits.Select(h => h.Conv.Username).Distinct().Count();
        var shown = hits.Take(300).ToList();
        job.SetProgress(92);
        job.Log(total > 0 ? $"找到 {total:N0} 条匹配消息，涉及 {conversationCount} 个会话" : "没有找到匹配的消息", total > 0 ? "ok" : "warn");
        sw.Stop();

        var html = BuildSearchHtml(shown, keyword, total);
        var lines = new List<string>
        {
            $"关键词 · 「{keyword}」",
            $"匹配消息 · {total:N0} 条",
            $"涉及会话 · {conversationCount} 个",
            $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒",
        };
        return new ToolResult(total > 0 ? $"找到 {total:N0} 条匹配消息" : "没有找到匹配的消息", lines, html);
    }

    private static string BuildSearchHtml(List<(ConversationInfo Conv, ChatMessage Msg)> hits, string keyword, int total)
    {
        if (hits.Count == 0)
            return $"<div class=\"report-empty\">没有找到包含「{Escape(keyword)}」的消息，换个关键词或放宽筛选条件试试。</div>";

        var sb = new StringBuilder();
        sb.Append("<div class=\"report-table-wrap\"><table class=\"report-table\" data-paginate=\"10\"><colgroup><col style=\"width:128px\"><col style=\"width:132px\"><col style=\"width:92px\"><col></colgroup><thead><tr><th>时间</th><th>会话</th><th>发送者</th><th>内容</th></tr></thead><tbody>");
        foreach (var (conv, msg) in hits)
        {
            sb.Append("<tr>");
            sb.Append($"<td class=\"nowrap\">{Escape(FormatTime(msg.Timestamp))}</td>");
            sb.Append($"<td class=\"nowrap\" title=\"{Escape(conv.DisplayName)}\"><span class=\"report-conv\">{Escape(conv.DisplayName)}</span></td>");
            sb.Append($"<td class=\"nowrap\" title=\"{Escape(msg.SenderName)}\">{Escape(msg.SenderName)}</td>");
            sb.Append($"<td class=\"report-text\">{Highlight(msg.Text, keyword)}</td>");
            sb.Append("</tr>");
        }
        sb.Append("</tbody></table></div>");
        if (total > hits.Count)
            sb.Append($"<p class=\"report-note\">共 {total:N0} 条匹配，仅显示最近 {hits.Count} 条。</p>");
        return sb.ToString();
    }

    // ───────────────────────── 聊天记录导出 ─────────────────────────

    private static async Task<ToolResult> RunExportAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var scope = fields.GetValueOrDefault("scope", "all");
        var conversation = fields.GetValueOrDefault("conversation", "");
        var format = fields.GetValueOrDefault("format", "html");
        var isMarkdown = format == "md";
        var exportVideo = fields.GetValueOrDefault("video", "true") != "false";
        var ocr = isMarkdown && fields.GetValueOrDefault("ocr", "false") == "true";
        var range = fields.GetValueOrDefault("range", "all");
        var targetDir = ResolveOutputDir(fields.GetValueOrDefault("target", ""), "export");
        var sw = Stopwatch.StartNew();

        var snapshot = await LoadSnapshotForSourceAsync(fields, job, ct);
        var account = ResolveMediaAccount(snapshot);

        var cutoff = range switch
        {
            "year" => DateTimeOffset.UtcNow.AddDays(-365).ToUnixTimeSeconds(),
            "quarter" => DateTimeOffset.UtcNow.AddDays(-90).ToUnixTimeSeconds(),
            _ => 0L,
        };

        var convs = snapshot.Conversations.Where(c => c.MessageCount > 0).ToList();
        if (scope == "single")
        {
            if (string.IsNullOrEmpty(conversation)) throw new InvalidOperationException("请选择要导出的会话。");
            convs = convs.Where(c => string.Equals(c.Username, conversation, StringComparison.Ordinal)).ToList();
            if (convs.Count == 0) throw new InvalidOperationException("未找到所选会话，请重新选择后再试。");
        }

        var data = convs
            .Select(c => (Conv: c, Messages: snapshot.MessagesByConversation[c.Username].Where(m => m.Timestamp >= cutoff).ToList()))
            .Where(x => x.Messages.Count > 0)
            .ToList();
        if (data.Count == 0) throw new InvalidOperationException("所选范围内没有可导出的消息。");

        Directory.CreateDirectory(targetDir);
        var formatLabel = isMarkdown ? "AI 阅读版（Markdown）" : format.ToUpperInvariant();
        job.Log($"正在写入 {formatLabel} 文件到 {targetDir} …");
        job.SetProgress(70);

        var files = new List<string>();
        long totalMessages = 0;
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allMessages = data.SelectMany(d => d.Messages).ToList();
        var voiceCount = allMessages.Count(m => m.TypeCode == 34);
        var stickerMd5s = allMessages.Where(m => !string.IsNullOrEmpty(m.StickerMd5)).Select(m => m.StickerMd5!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var stickerFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var stickerFailed = 0;

        if ((format == "html" || isMarkdown) && stickerMd5s.Count > 0)
        {
            job.Log($"正在导出表情包（{stickerMd5s.Count} 个）…");
            var stickerDir = Path.Combine(targetDir, "stickers");
            Directory.CreateDirectory(stickerDir);
            var done = 0;
            foreach (var md5 in stickerMd5s)
            {
                ct.ThrowIfCancellationRequested();
                done++;
                string? decoded = null;
                if (account is not null && OperatingSystem.IsWindows())
                {
                    var mediaAccount = account;
                    decoded = await Task.Run(() => StickerService.DecodeSticker(mediaAccount, md5, job.Log), ct);
                }
                if (decoded is null)
                {
                    stickerFailed++;
                    continue;
                }
                var destName = Path.GetFileName(decoded);
                var dest = Path.Combine(stickerDir, destName);
                if (!File.Exists(dest) || new FileInfo(dest).Length != new FileInfo(decoded).Length)
                    File.Copy(decoded, dest, overwrite: true);
                stickerFiles[md5] = "stickers/" + destName;
                if (done % 10 == 0) job.SetProgress(70 + (int)(20.0 * done / stickerMd5s.Count));
            }
            job.Log(stickerFiles.Count > 0
                ? $"表情包导出完成：{stickerFiles.Count}/{stickerMd5s.Count} 个" + (stickerFailed > 0 ? $"（{stickerFailed} 个无法解码，已保留占位）" : "")
                : $"表情包未能解码（{stickerFailed} 个），已保留占位文字", stickerFiles.Count > 0 ? "ok" : "warn");
        }

        var videoFilesByConv = new Dictionary<string, Dictionary<long, (string Src, string? Poster, long Bytes)>>(StringComparer.Ordinal);
        var videoTotal = allMessages.Count(m => m.TypeCode == 43);
        var videoExported = 0;
        var videoBytes = 0L;
        var videoTranscoded = 0;
        if ((format == "html" || isMarkdown) && exportVideo && videoTotal > 0 && account is null)
            job.Log($"离线数据未关联原始账号目录，跳过视频导出（{videoTotal} 个保留时长占位）", "warn");
        if ((format == "html" || isMarkdown) && exportVideo && videoTotal > 0 && account is not null)
        {
            job.Log($"正在导出视频（{videoTotal} 个）…");
            var done = 0;
            foreach (var (conv, messages) in data)
            {
                foreach (var msg in messages)
                {
                    if (msg.TypeCode != 43) continue;
                    ct.ThrowIfCancellationRequested();
                    done++;
                    if (msg.MediaSize is not > 0) continue;
                    var exported = MediaService.ExportVideo(account, targetDir, msg.MediaSize.Value, job.Log);
                    if (exported is null) continue;
                    if (!videoFilesByConv.TryGetValue(conv.Username, out var map))
                        videoFilesByConv[conv.Username] = map = new Dictionary<long, (string, string?, long)>();
                    map[msg.LocalId] = (exported.Value.Src, exported.Value.Poster, exported.Value.Bytes);
                    videoExported++;
                    videoBytes += exported.Value.Bytes;
                    if (exported.Value.Transcoded) videoTranscoded++;
                    if (done % 5 == 0) job.SetProgress(70 + (int)(20.0 * done / videoTotal));
                }
            }
            var summary = $"视频导出完成：{videoExported}/{videoTotal} 个（{FormatSize(videoBytes)}）";
            if (videoTranscoded > 0) summary += $"，其中 {videoTranscoded} 个已转为 H.264 以便浏览器播放";
            if (videoExported < videoTotal) summary += $"；{videoTotal - videoExported} 个本地未下载，保留时长占位";
            job.Log(videoExported > 0 ? summary : $"未找到本地视频文件（{videoTotal} 个），已保留时长占位", videoExported > 0 ? "ok" : "warn");
        }

        var imageFilesByConv = new Dictionary<string, Dictionary<long, string>>(StringComparer.Ordinal);
        var imageTotal = allMessages.Count(m => m.TypeCode == 3);
        var imageExported = 0;
        var imageBytes = 0L;
        if ((format == "html" || isMarkdown) && imageTotal > 0 && account is null)
            job.Log($"离线数据未关联原始账号目录，跳过图片导出（{imageTotal} 张保留占位）", "warn");
        if ((format == "html" || isMarkdown) && imageTotal > 0 && account is not null)
        {
            job.Log($"正在导出图片（{imageTotal} 张）…");
            var imageKey = ImageService.FindImageKey(account, job.Log);
            if (imageKey is null && fields.GetValueOrDefault("dataSource", "live") != "offline")
            {
                job.Log("未找到图片密钥：请在微信里点开任意一张聊天图片（看到大图后停留几秒），正在等待…", "warn");
                imageKey = ImageService.WatchImageKey(account, TimeSpan.FromSeconds(180), job.Log, ct);
                if (imageKey is not null) job.Log("已获取图片密钥，继续导出图片", "ok");
            }
            if (imageKey is null)
            {
                job.Log("未获取到图片密钥，图片保留 [图片] 占位；在微信里点开 2-3 张图片后重新导出即可", "warn");
            }
            else
            {
                var done = 0;
                foreach (var (conv, messages) in data)
                {
                    foreach (var msg in messages)
                    {
                        if (msg.TypeCode != 3) continue;
                        ct.ThrowIfCancellationRequested();
                        done++;
                        var exported = ImageService.ExportImage(account, imageKey, targetDir, conv.Username, msg.Timestamp, msg.MediaSize, msg.MediaHdSize, msg.MediaThumbSize, msg.MediaMd5);
                        if (exported is null) continue;
                        if (!imageFilesByConv.TryGetValue(conv.Username, out var map))
                            imageFilesByConv[conv.Username] = map = new Dictionary<long, string>();
                        map[msg.LocalId] = exported.Value.Src;
                        imageExported++;
                        imageBytes += exported.Value.Bytes;
                        if (done % 20 == 0) job.SetProgress(70 + (int)(20.0 * done / imageTotal));
                    }
                }
                var summary = $"图片导出完成：{imageExported}/{imageTotal} 张（{FormatSize(imageBytes)}）";
                if (imageExported < imageTotal) summary += $"；{imageTotal - imageExported} 张本地没有原图/缩略图，保留占位";
                job.Log(imageExported > 0 ? summary : $"图片未能解码（{imageTotal} 张），已保留占位", imageExported > 0 ? "ok" : "warn");
            }
        }

        if (format == "html")
        {
            foreach (var (conv, messages) in data)
            {
                ct.ThrowIfCancellationRequested();
                var fileName = UniqueFileName(conv, usedNames) + ".html";
                var path = Path.Combine(targetDir, fileName);
                var videoFiles = videoFilesByConv.GetValueOrDefault(conv.Username) ?? new Dictionary<long, (string Src, string? Poster, long Bytes)>();
                var imageFiles = imageFilesByConv.GetValueOrDefault(conv.Username) ?? new Dictionary<long, string>();
                await File.WriteAllTextAsync(path, BuildExportHtml(conv.DisplayName, messages, snapshot.Wxid, stickerFiles, videoFiles, imageFiles), new UTF8Encoding(false), ct);
                files.Add(fileName);
                totalMessages += messages.Count;
            }
            if (data.Count > 1)
            {
                var indexPath = Path.Combine(targetDir, "index.html");
                await File.WriteAllTextAsync(indexPath, BuildExportIndexHtml(data.Select((d, i) => (d.Conv, d.Messages.Count, files[i])).ToList()), new UTF8Encoding(false), ct);
                files.Insert(0, "index.html");
            }
        }
        else if (isMarkdown)
        {
            var ocrState = new MarkdownOcrState
            {
                Enabled = ocr && OcrService.IsAvailable,
                CacheDir = Path.Combine(ChatStore.GetCacheDir(snapshot.Wxid), "ocr"),
            };
            if (ocr && !ocrState.Enabled)
                job.Log("系统未安装中文 OCR 语言包，跳过图片/表情文字识别", "warn");
            else if (ocrState.Enabled)
                job.Log("正在识别图片与表情中的文字（OCR）…");
            var indexConvs = new List<(ConversationInfo Conv, List<ChatMessage> Messages, List<(string Month, int Count, long First, long Last, string File)> Months)>();
            foreach (var (conv, messages) in data)
            {
                ct.ThrowIfCancellationRequested();
                var baseName = UniqueFileName(conv, usedNames);
                var videoFiles = videoFilesByConv.GetValueOrDefault(conv.Username) ?? new Dictionary<long, (string Src, string? Poster, long Bytes)>();
                var imageFiles = imageFilesByConv.GetValueOrDefault(conv.Username) ?? new Dictionary<long, string>();
                var months = new List<(string Month, int Count, long First, long Last, string File)>();
                foreach (var group in messages.GroupBy(m => DateTimeOffset.FromUnixTimeSeconds(m.Timestamp).ToLocalTime().ToString("yyyy-MM")))
                {
                    ct.ThrowIfCancellationRequested();
                    var monthMessages = group.ToList();
                    var monthFile = $"{baseName}-{group.Key}.md";
                    var md = BuildExportMarkdownMonth(conv, group.Key, monthMessages, "index.md", targetDir, stickerFiles, videoFiles, imageFiles, ocrState);
                    await File.WriteAllTextAsync(Path.Combine(targetDir, monthFile), md, new UTF8Encoding(false), ct);
                    files.Add(monthFile);
                    months.Add((group.Key, monthMessages.Count, monthMessages[0].Timestamp, monthMessages[^1].Timestamp, monthFile));
                    totalMessages += monthMessages.Count;
                }
                indexConvs.Add((conv, messages, months));
            }
            var indexMd = BuildExportMarkdownIndex(indexConvs, ocrState.Enabled);
            await File.WriteAllTextAsync(Path.Combine(targetDir, "index.md"), indexMd, new UTF8Encoding(false), ct);
            files.Insert(0, "index.md");
            if (ocrState.Enabled)
                job.Log($"OCR 识别完成：{ocrState.Hit}/{ocrState.Total} 张图片/表情识别出文字", ocrState.Hit > 0 ? "ok" : "warn");
        }
        else if (format == "txt")
        {
            var fileName = data.Count == 1 ? UniqueFileName(data[0].Conv, usedNames) + ".txt" : "全部聊天记录.txt";
            var path = Path.Combine(targetDir, fileName);
            await File.WriteAllTextAsync(path, BuildExportTxt(data), new UTF8Encoding(false), ct);
            files.Add(fileName);
            totalMessages = data.Sum(x => (long)x.Messages.Count);
        }
        else
        {
            var fileName = data.Count == 1 ? UniqueFileName(data[0].Conv, usedNames) + ".json" : "全部聊天记录.json";
            var path = Path.Combine(targetDir, fileName);
            var payload = new
            {
                formatVersion = 1,
                exportedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                account = snapshot.Wxid,
                conversations = data.Select(x => new
                {
                    username = x.Conv.Username,
                    name = x.Conv.DisplayName,
                    isGroup = x.Conv.IsGroup,
                    messageCount = x.Messages.Count,
                    firstTime = FormatTimeFull(x.Messages[0].Timestamp),
                    lastTime = FormatTimeFull(x.Messages[^1].Timestamp),
                    participants = x.Messages.Where(m => !m.IsSystem).Select(m => m.SenderName).Distinct().ToList(),
                    messages = x.Messages.Select(m => new
                    {
                        time = FormatTimeFull(m.Timestamp),
                        timestamp = m.Timestamp,
                        sender = m.SenderName,
                        senderUsername = m.SenderUsername,
                        isMe = string.Equals(m.SenderUsername, snapshot.Wxid, StringComparison.OrdinalIgnoreCase),
                        type = m.TypeLabel,
                        typeCode = m.TypeCode,
                        text = m.Text,
                        isSystem = m.IsSystem,
                        isRecall = m.IsRecall,
                        quote = m.QuoteText is null ? null : new { sender = m.QuoteSender, text = m.QuoteText },
                        card = BuildJsonCard(m),
                        voice = m.TypeCode == 34 ? new { seconds = m.VoiceSeconds, transcript = m.VoiceTranscript } : null,
                        sticker = m.TypeCode == 47 || m.CardKind == "sticker" ? new { md5 = m.StickerMd5 } : null,
                        video = m.TypeCode == 43 ? new { seconds = m.MediaSeconds, size = m.MediaSize, md5 = m.MediaMd5 } : null,
                        image = m.TypeCode == 3 ? new { size = m.MediaSize, md5 = m.MediaMd5 } : null,
                    }),
                }),
            };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(payload, ExportJsonOptions), new UTF8Encoding(false), ct);
            files.Add(fileName);
            totalMessages = data.Sum(x => (long)x.Messages.Count);
        }

        job.SetProgress(95);
        job.Log($"导出完成：{data.Count} 个会话，{totalMessages:N0} 条消息，{files.Count} 个文件", "ok");
        sw.Stop();

        var html = new StringBuilder();
        html.Append("<div class=\"report-files\">");
        foreach (var file in files.Take(12))
        {
            var full = Path.Combine(targetDir, file);
            var size = File.Exists(full) ? new FileInfo(full).Length : 0;
            html.Append($"<div class=\"report-file\"><svg class=\"icon\"><use href=\"#i-file-down\"></use></svg><span>{Escape(file)}</span><em>{FormatSize(size)}</em></div>");
        }
        if (files.Count > 12) html.Append($"<div class=\"report-note\">另有 {files.Count - 12} 个文件…</div>");
        html.Append("</div>");
        html.Append($"<div class=\"report-actions\"><button class=\"btn btn-ghost btn-sm\" type=\"button\" data-open-path=\"{Escape(targetDir)}\"><svg class=\"icon\"><use href=\"#i-folder\"></use></svg>打开输出目录</button></div>");

        var lines = new List<string>
        {
            $"导出格式 · {formatLabel}",
            $"导出会话 · {data.Count} 个",
            $"消息数量 · {totalMessages:N0} 条",
        };
        if ((format == "html" || isMarkdown) && stickerMd5s.Count > 0)
            lines.Add($"表情包 · {stickerFiles.Count}/{stickerMd5s.Count} 个");
        if ((format == "html" || isMarkdown) && videoTotal > 0)
            lines.Add(exportVideo ? $"视频 · {videoExported}/{videoTotal} 个（{FormatSize(videoBytes)}）" : $"视频 · 未导出（{videoTotal} 个保留时长占位）");
        if ((format == "html" || isMarkdown) && imageTotal > 0)
            lines.Add(imageExported > 0 ? $"图片 · {imageExported}/{imageTotal} 张（{FormatSize(imageBytes)}）" : $"图片 · 未导出（{imageTotal} 张保留占位）");
        if (isMarkdown)
            lines.Add($"AI 阅读版 · index.md + {Math.Max(0, files.Count - 1)} 个月份文件");
        if (voiceCount > 0)
            lines.Add($"语音消息 · {voiceCount:N0} 条（已导出时长与转写）");
        lines.Add($"输出目录 · {targetDir}");
        lines.Add($"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒");
        return new ToolResult($"已导出 {data.Count} 个会话", lines, html.ToString());
    }

    private static string UniqueFileName(ConversationInfo conv, HashSet<string> used)
    {
        var baseName = SanitizeFileName(conv.DisplayName);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "会话";
        var candidate = baseName;
        if (!used.Add(candidate))
        {
            var suffix = conv.Username.Length > 8 ? conv.Username[^8..] : conv.Username;
            candidate = $"{baseName}_{suffix}";
            var i = 2;
            while (!used.Add(candidate)) candidate = $"{baseName}_{suffix}_{i++}";
        }
        return candidate;
    }

    private static string BuildExportHtml(string title, List<ChatMessage> messages, string myWxid, Dictionary<string, string> stickerFiles, Dictionary<long, (string Src, string? Poster, long Bytes)> videoFiles, Dictionary<long, string> imageFiles)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append($"<title>{Escape(title)} · 聊天记录</title><style>");
        sb.Append("body{margin:0;background:#f3f5f8;color:#0f172a;font-family:'Segoe UI','Microsoft YaHei',system-ui,sans-serif;font-size:14px;line-height:1.6}");
        sb.Append("header{position:sticky;top:0;z-index:2;background:rgba(255,255,255,.92);backdrop-filter:blur(10px);border-bottom:1px solid #e5e9f0;padding:14px 20px}");
        sb.Append("header h1{margin:0;font-size:17px}header p{margin:2px 0 0;color:#8a94a6;font-size:12px}");
        sb.Append("main{max-width:860px;margin:0 auto;padding:18px 16px 48px}");
        sb.Append(".day{text-align:center;margin:18px 0 10px;color:#8a94a6;font-size:12px}");
        sb.Append(".msg{display:flex;flex-direction:column;align-items:flex-start;margin:8px 0;max-width:78%}");
        sb.Append(".msg.me{align-self:flex-end;align-items:flex-end;margin-left:auto}");
        sb.Append(".meta{font-size:11.5px;color:#8a94a6;margin:0 4px 3px}.meta time{margin-left:6px}");
        sb.Append(".bubble{background:#fff;border:1px solid #e5e9f0;border-radius:12px;padding:8px 12px;white-space:pre-wrap;word-break:break-word;box-shadow:0 1px 2px rgba(15,23,42,.04);max-width:100%}");
        sb.Append(".msg.me .bubble{background:#07c160;border-color:#07c160;color:#fff}");
        sb.Append(".bubble.sticker-bubble{background:transparent;border:0;padding:0;box-shadow:none}");
        sb.Append(".msg.me .bubble.sticker-bubble,.msg.me .bubble.video-bubble,.msg.me .bubble.image-bubble{background:transparent;border-color:transparent;box-shadow:none}");
        sb.Append(".bubble.video-bubble,.bubble.image-bubble{background:transparent;border:0;padding:0;box-shadow:none}");
        sb.Append(".video{display:block;width:min(320px,100%);max-height:420px;border-radius:10px;background:#000}");
        sb.Append(".video-meta{font-size:11.5px;color:#8a94a6;margin-top:4px}");
        sb.Append(".photo-link{display:block}.photo{display:block;max-width:260px;max-height:320px;border-radius:10px}");
        sb.Append(".sticker{display:block;max-width:160px;max-height:160px;border-radius:8px}");
        sb.Append(".quote{background:rgba(15,23,42,.06);border-left:3px solid #07c160;border-radius:6px;padding:5px 8px;margin-bottom:6px;font-size:12.5px;color:#475467;white-space:pre-wrap;word-break:break-word}");
        sb.Append(".msg.me .quote{background:rgba(255,255,255,.22);border-left-color:#fff;color:#eafff3}");
        sb.Append(".quote-who{font-weight:600;margin-right:4px}");
        sb.Append(".card-head{font-size:12px;color:#8a94a6;margin-bottom:2px}");
        sb.Append(".msg.me .card-head{color:rgba(255,255,255,.82)}");
        sb.Append(".card-title{font-weight:600;white-space:pre-wrap;word-break:break-word}");
        sb.Append(".card-desc{font-size:12.5px;color:#667085;margin-top:2px;white-space:pre-wrap;word-break:break-word}");
        sb.Append(".msg.me .card-desc{color:rgba(255,255,255,.88)}");
        sb.Append(".card-url{font-size:12px;color:#2563eb;margin-top:4px;word-break:break-all}");
        sb.Append(".msg.me .card-url{color:#eafff3}");
        sb.Append(".voice{display:flex;align-items:center;gap:6px}");
        sb.Append(".voice-icon{font-size:15px}");
        sb.Append(".voice-transcript{margin-top:5px;padding-top:5px;border-top:1px dashed rgba(15,23,42,.14);font-size:12.5px;color:#475467;white-space:pre-wrap;word-break:break-word}");
        sb.Append(".msg.me .voice-transcript{border-top-color:rgba(255,255,255,.35);color:#eafff3}");
        sb.Append(".sys{text-align:center;margin:10px 0;color:#8a94a6;font-size:12px}.sys span{background:#e9edf3;border-radius:999px;padding:3px 10px}");
        sb.Append("</style></head><body>");
        sb.Append($"<header><h1>{Escape(title)}</h1><p>{messages.Count:N0} 条消息 · 导出于 {DateTime.Now:yyyy-MM-dd HH:mm}</p></header><main>");

        string? lastDay = null;
        foreach (var msg in messages)
        {
            var time = DateTimeOffset.FromUnixTimeSeconds(msg.Timestamp).ToLocalTime();
            var day = time.ToString("yyyy年M月d日 dddd", new System.Globalization.CultureInfo("zh-CN"));
            if (day != lastDay)
            {
                sb.Append($"<div class=\"day\">{Escape(day)}</div>");
                lastDay = day;
            }
            if (msg.IsSystem)
            {
                sb.Append($"<div class=\"sys\"><span>{Escape(WeChatEmoji.Replace(msg.Text))}</span></div>");
                continue;
            }
            var isMe = string.Equals(msg.SenderUsername, myWxid, StringComparison.OrdinalIgnoreCase);
            sb.Append($"<div class=\"msg{(isMe ? " me" : "")}\"><div class=\"meta\">{Escape(msg.SenderName)}<time>{time:HH:mm}</time></div>{RenderExportBubble(msg, stickerFiles, videoFiles, imageFiles)}</div>");
        }
        sb.Append("</main></body></html>");
        return sb.ToString();
    }

    private static string RenderExportBubble(ChatMessage msg, Dictionary<string, string> stickerFiles, Dictionary<long, (string Src, string? Poster, long Bytes)> videoFiles, Dictionary<long, string> imageFiles)
    {
        if (msg.CardKind == "sticker" || msg.TypeCode == 47)
        {
            if (!string.IsNullOrEmpty(msg.StickerMd5) && stickerFiles.TryGetValue(msg.StickerMd5, out var rel))
                return $"<div class=\"bubble sticker-bubble\"><img class=\"sticker\" src=\"{Escape(rel)}\" alt=\"表情\" loading=\"lazy\"></div>";
            return "<div class=\"bubble\">[表情]</div>";
        }
        if (msg.TypeCode == 3)
        {
            if (imageFiles.TryGetValue(msg.LocalId, out var image))
                return $"<div class=\"bubble image-bubble\"><a class=\"photo-link\" href=\"{Escape(image)}\" target=\"_blank\" rel=\"noopener\"><img class=\"photo\" src=\"{Escape(image)}\" alt=\"图片\" loading=\"lazy\"></a></div>";
            return $"<div class=\"bubble\">{Escape(WeChatEmoji.Replace(msg.Text))}</div>";
        }
        if (msg.TypeCode == 43)
        {
            if (videoFiles.TryGetValue(msg.LocalId, out var video))
            {
                var sb = new StringBuilder();
                sb.Append("<div class=\"bubble video-bubble\"><video class=\"video\" controls preload=\"metadata\" playsinline");
                if (!string.IsNullOrEmpty(video.Poster)) sb.Append($" poster=\"{Escape(video.Poster)}\"");
                sb.Append($" src=\"{Escape(video.Src)}\">您的浏览器不支持视频播放</video>");
                var meta = new List<string> { "视频" };
                if (msg.MediaSeconds is { } sec && sec > 0) meta.Add($"{sec:0.#}″");
                if (video.Bytes > 0) meta.Add(FormatSize(video.Bytes));
                sb.Append($"<div class=\"video-meta\">{Escape(string.Join(" · ", meta))}</div></div>");
                return sb.ToString();
            }
            return $"<div class=\"bubble\">{Escape(WeChatEmoji.Replace(msg.Text))}</div>";
        }
        if (msg.CardKind == "quote" && !string.IsNullOrWhiteSpace(msg.QuoteText))
        {
            var sb = new StringBuilder();
            sb.Append("<div class=\"bubble\">");
            sb.Append("<div class=\"quote\">");
            if (!string.IsNullOrWhiteSpace(msg.QuoteSender)) sb.Append($"<span class=\"quote-who\">{Escape(msg.QuoteSender)}</span>");
            sb.Append(Escape(WeChatEmoji.Replace(msg.QuoteText)));
            sb.Append("</div>");
            sb.Append($"<div class=\"quote-reply\">{Escape(WeChatEmoji.Replace(msg.CardTitle ?? msg.Text))}</div>");
            sb.Append("</div>");
            return sb.ToString();
        }
        if (msg.TypeCode == 34)
        {
            var sb = new StringBuilder();
            sb.Append("<div class=\"bubble\"><div class=\"voice\"><span class=\"voice-icon\">🎤</span><span>");
            sb.Append(msg.VoiceSeconds is { } sec ? $"{sec:0.#}″" : "语音");
            sb.Append("</span></div>");
            if (!string.IsNullOrWhiteSpace(msg.VoiceTranscript))
                sb.Append($"<div class=\"voice-transcript\">转文字：{Escape(msg.VoiceTranscript)}</div>");
            sb.Append("</div>");
            return sb.ToString();
        }
        if (msg.CardKind is "link" or "music" or "video" or "file" or "miniprogram" or "videochannel" or "transfer" or "redpacket" or "record" or "location" or "card" or "call" or "pat" or "live" or "gift" or "solitaire")
        {
            var cardTitle = msg.CardTitle;
            var cardDesc = msg.CardDesc;
            var cardUrl = msg.CardUrl;
            if (string.IsNullOrWhiteSpace(cardTitle) && string.IsNullOrWhiteSpace(cardDesc))
                return $"<div class=\"bubble\">{Escape(WeChatEmoji.Replace(msg.Text))}</div>";
            var sb = new StringBuilder();
            sb.Append("<div class=\"bubble\">");
            sb.Append($"<div class=\"card-head\">{Escape(msg.TypeLabel)}</div>");
            if (!string.IsNullOrWhiteSpace(cardTitle)) sb.Append($"<div class=\"card-title\">{Escape(WeChatEmoji.Replace(cardTitle))}</div>");
            if (!string.IsNullOrWhiteSpace(cardDesc)) sb.Append($"<div class=\"card-desc\">{Escape(WeChatEmoji.Replace(cardDesc))}</div>");
            if (!string.IsNullOrWhiteSpace(cardUrl) && cardUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                sb.Append($"<div class=\"card-url\">{Escape(cardUrl)}</div>");
            sb.Append("</div>");
            return sb.ToString();
        }
        return $"<div class=\"bubble\">{Escape(WeChatEmoji.Replace(msg.Text))}</div>";
    }

    private sealed class MarkdownOcrState
    {
        public bool Enabled;
        public string CacheDir = "";
        public Dictionary<string, string?> Memo = new(StringComparer.OrdinalIgnoreCase);
        public int Total;
        public int Hit;
    }

    private static string BuildExportMarkdownIndex(
        List<(ConversationInfo Conv, List<ChatMessage> Messages, List<(string Month, int Count, long First, long Last, string File)> Months)> convs,
        bool ocr)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# 聊天记录导出 · AI 阅读版");
        sb.AppendLine();
        var all = convs.SelectMany(c => c.Messages).ToList();
        sb.AppendLine($"> 导出时间：{DateTime.Now:yyyy-MM-dd HH:mm} · 会话：{convs.Count} 个 · 消息：{all.Count:N0} 条 · 时间范围：{FormatTime(all.Min(m => m.Timestamp))} ~ {FormatTime(all.Max(m => m.Timestamp))}");
        sb.AppendLine();
        sb.AppendLine("## 阅读说明");
        sb.AppendLine();
        sb.AppendLine("- 每个会话按月份拆分为 `会话名-YYYY-MM.md`，下方「会话」列出所有月份文件，直接打开对应月份文件即可阅读。");
        sb.AppendLine("- 消息格式：`[HH:mm] 发送者: 内容`，按时间正序排列，`## 日期` 为当天分隔。");
        sb.AppendLine("- 图片：`![图片 宽x高](images/xxx.png)`，相对路径指向同目录 `images/` 文件夹，可直接打开原图查看。");
        sb.AppendLine("- 表情：`![表情](stickers/xxx.gif)`，指向同目录 `stickers/` 文件夹。");
        sb.AppendLine("- 语音：`[语音 8.5″] 转写文字`（语音音频存放在数据库语音库中，导出只包含时长与微信自带转写；没有转写时只显示时长）。");
        sb.AppendLine("- 视频：`[视频 15.2″](videos/xxx.mp4)`，下一行 `![视频封面](videos/xxx.jpg)` 为封面图；未导出视频时只显示时长。");
        sb.AppendLine("- 引用：消息下一行以 `> 引用 某某：原消息` 表示。");
        sb.AppendLine("- 卡片：`[链接]`、`[红包]`、`[转账]`、`[通话]`、`[视频号]`、`[文件]` 等，格式为 `[类型] 标题 — 描述 (链接)`。");
        sb.AppendLine("- 系统消息：`[HH:mm] [系统] ...`。");
        if (ocr)
            sb.AppendLine("- 图片、表情与视频封面的 `![...]` 说明里带有 OCR 识别出的文字，便于了解画面内容。");
        sb.AppendLine();
        sb.AppendLine("## 会话");
        sb.AppendLine();
        foreach (var (conv, messages, months) in convs)
        {
            sb.AppendLine($"### {EscapeMarkdownInline(conv.DisplayName)}（{(conv.IsGroup ? "群聊" : "私聊")}）");
            sb.AppendLine();
            sb.AppendLine($"- 消息数：{messages.Count:N0} 条");
            sb.AppendLine($"- 时间范围：{FormatTimeFull(messages[0].Timestamp)} ~ {FormatTimeFull(messages[^1].Timestamp)}");
            var participants = messages.Where(m => !m.IsSystem).Select(m => m.SenderName).Distinct().ToList();
            sb.AppendLine($"- 参与者：{EscapeMarkdownInline(string.Join("、", participants))}");
            sb.AppendLine();
            sb.AppendLine("| 月份 | 消息数 | 时间范围 | 文件 |");
            sb.AppendLine("|---|---:|---|---|");
            foreach (var m in months)
                sb.AppendLine($"| {m.Month} | {m.Count:N0} | {FormatTime(m.First)} ~ {FormatTime(m.Last)} | [{EscapeMarkdownCell(m.File)}]({MarkdownLink(m.File)}) |");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string BuildExportMarkdownMonth(
        ConversationInfo conv,
        string month,
        List<ChatMessage> messages,
        string indexFile,
        string targetDir,
        Dictionary<string, string> stickerFiles,
        Dictionary<long, (string Src, string? Poster, long Bytes)> videoFiles,
        Dictionary<long, string> imageFiles,
        MarkdownOcrState ocr)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {EscapeMarkdownInline(conv.DisplayName)} · {month}");
        sb.AppendLine();
        var participants = messages.Where(m => !m.IsSystem).Select(m => m.SenderName).Distinct().ToList();
        sb.AppendLine($"> {(conv.IsGroup ? "群聊" : "私聊")} · {messages.Count:N0} 条消息 · {FormatTime(messages[0].Timestamp)} ~ {FormatTime(messages[^1].Timestamp)} · 参与者：{EscapeMarkdownInline(string.Join("、", participants))}");
        sb.AppendLine($"> 消息格式：`[HH:mm] 发送者: 内容`；`![图片 宽x高](images/...)` 为图片，`![表情](stickers/...)` 为表情，`[语音 8.5″] 转写` 为语音，`> 引用 某某：...` 为引用，`[类型]` 为卡片。完整说明见 [{EscapeMarkdownCell(indexFile)}]({MarkdownLink(indexFile)})。");
        sb.AppendLine();
        string? lastDay = null;
        foreach (var msg in messages)
        {
            var time = DateTimeOffset.FromUnixTimeSeconds(msg.Timestamp).ToLocalTime();
            var day = time.ToString("yyyy-MM-dd");
            if (day != lastDay)
            {
                sb.AppendLine($"## {day}");
                sb.AppendLine();
                lastDay = day;
            }
            AppendMarkdownMessage(sb, msg, time.ToString("HH:mm"), targetDir, stickerFiles, videoFiles, imageFiles, ocr);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static void AppendMarkdownMessage(
        StringBuilder sb,
        ChatMessage msg,
        string time,
        string targetDir,
        Dictionary<string, string> stickerFiles,
        Dictionary<long, (string Src, string? Poster, long Bytes)> videoFiles,
        Dictionary<long, string> imageFiles,
        MarkdownOcrState ocr)
    {
        if (msg.IsSystem)
        {
            sb.AppendLine($"[{time}] [系统] {WeChatEmoji.Replace(msg.Text)}");
            return;
        }
        var head = $"[{time}] {msg.SenderName}: ";
        if (msg.CardKind == "sticker" || msg.TypeCode == 47)
        {
            if (!string.IsNullOrEmpty(msg.StickerMd5) && stickerFiles.TryGetValue(msg.StickerMd5, out var sticker))
                sb.AppendLine(head + $"![{MarkdownAlt("表情", sticker, targetDir, ocr, false)}]({sticker})");
            else
                sb.AppendLine(head + "[表情]");
            return;
        }
        if (msg.TypeCode == 3)
        {
            if (imageFiles.TryGetValue(msg.LocalId, out var image))
                sb.AppendLine(head + $"![{MarkdownAlt("图片", image, targetDir, ocr, true)}]({image})");
            else
                sb.AppendLine(head + WeChatEmoji.Replace(msg.Text));
            return;
        }
        if (msg.TypeCode == 43)
        {
            var dur = msg.MediaSeconds is { } sec && sec > 0 ? $" {sec:0.#}″" : "";
            if (videoFiles.TryGetValue(msg.LocalId, out var video))
            {
                sb.AppendLine(head + $"[视频{dur}]({video.Src})");
                if (!string.IsNullOrEmpty(video.Poster))
                    sb.AppendLine($"![{MarkdownAlt("视频封面", video.Poster, targetDir, ocr, false)}]({video.Poster})");
            }
            else
            {
                sb.AppendLine(head + $"[视频{dur}]");
            }
            return;
        }
        if (msg.CardKind == "quote" && !string.IsNullOrWhiteSpace(msg.QuoteText))
        {
            var reply = string.IsNullOrWhiteSpace(msg.CardTitle) ? msg.Text : msg.CardTitle;
            sb.AppendLine(head + WeChatEmoji.Replace(reply));
            var who = string.IsNullOrWhiteSpace(msg.QuoteSender) ? "：" : " " + msg.QuoteSender + "：";
            sb.AppendLine($"> 引用{who}{WeChatEmoji.Replace(msg.QuoteText)}");
            return;
        }
        if (msg.TypeCode == 34)
        {
            var dur = msg.VoiceSeconds is { } sec ? $" {sec:0.#}″" : "";
            var line = head + $"[语音{dur}]";
            if (!string.IsNullOrWhiteSpace(msg.VoiceTranscript)) line += " " + WeChatEmoji.Replace(msg.VoiceTranscript);
            sb.AppendLine(line);
            return;
        }
        if (msg.CardKind is "link" or "music" or "video" or "file" or "miniprogram" or "videochannel" or "transfer" or "redpacket" or "record" or "location" or "card" or "call" or "pat" or "live" or "gift" or "solitaire")
        {
            if (string.IsNullOrWhiteSpace(msg.CardTitle) && string.IsNullOrWhiteSpace(msg.CardDesc))
            {
                sb.AppendLine(head + WeChatEmoji.Replace(msg.Text));
                return;
            }
            var title = string.IsNullOrWhiteSpace(msg.CardTitle) ? "" : WeChatEmoji.Replace(msg.CardTitle).Replace("\r", "").Replace("\n", " ");
            var desc = string.IsNullOrWhiteSpace(msg.CardDesc) ? "" : WeChatEmoji.Replace(msg.CardDesc).Replace("\r", "").Replace("\n", " / ");
            var url = !string.IsNullOrWhiteSpace(msg.CardUrl) && msg.CardUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? msg.CardUrl : "";
            var text = $"[{msg.TypeLabel}]";
            if (title.Length > 0) text += " " + title;
            if (desc.Length > 0) text += (title.Length > 0 ? " — " : " ") + desc;
            if (url.Length > 0) text += $" ({url})";
            sb.AppendLine(head + text);
            return;
        }
        sb.AppendLine(head + WeChatEmoji.Replace(msg.Text));
    }

    private static string MarkdownAlt(string kind, string rel, string targetDir, MarkdownOcrState ocr, bool includeSize)
    {
        var alt = kind;
        if (includeSize)
        {
            var full = Path.Combine(targetDir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (ImageService.GetImageSize(full) is { } size) alt += $" {size.Width}x{size.Height}";
        }
        if (ocr.Enabled)
        {
            var text = OcrText(rel, targetDir, ocr);
            if (!string.IsNullOrEmpty(text)) alt += "：" + text;
        }
        return EscapeMarkdownAlt(alt);
    }

    private static string? OcrText(string rel, string targetDir, MarkdownOcrState ocr)
    {
        if (ocr.Memo.TryGetValue(rel, out var cached)) return cached;
        var cacheFile = Path.Combine(ocr.CacheDir, rel.Replace('/', '_') + ".txt");
        string? text = null;
        if (File.Exists(cacheFile))
        {
            try { text = File.ReadAllText(cacheFile).Trim(); }
            catch { text = null; }
            if (text is not null)
            {
                if (text.Length < 2) text = "";
                ocr.Memo[rel] = text;
                ocr.Total++;
                if (text.Length > 0) ocr.Hit++;
                return text;
            }
        }
        var full = Path.Combine(targetDir, rel.Replace('/', Path.DirectorySeparatorChar));
        text = OcrService.Recognize(full) ?? "";
        try
        {
            Directory.CreateDirectory(ocr.CacheDir);
            File.WriteAllText(cacheFile, text);
        }
        catch
        {
            // OCR cache is optional.
        }
        ocr.Memo[rel] = text;
        ocr.Total++;
        if (text.Length > 0) ocr.Hit++;
        return text;
    }

    private static string EscapeMarkdownInline(string? value) =>
        (value ?? "").Replace("\r", " ").Replace("\n", " ");

    private static string EscapeMarkdownCell(string? value) =>
        (value ?? "").Replace("\r", " ").Replace("\n", " ").Replace("|", "\\|");

    private static string EscapeMarkdownAlt(string value) =>
        value.Replace("\\", "\\\\").Replace("[", "\\[").Replace("]", "\\]");

    private static string MarkdownLink(string file) =>
        file.Any(c => c is ' ' or '(' or ')' or '<' or '>') ? $"<{file}>" : file;

    private static string BuildExportIndexHtml(List<(ConversationInfo Conv, int Count, string File)> items)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append("<title>聊天记录导出</title><style>");
        sb.Append("body{margin:0;background:#f3f5f8;color:#0f172a;font-family:'Segoe UI','Microsoft YaHei',system-ui,sans-serif;font-size:14px}");
        sb.Append("main{max-width:760px;margin:0 auto;padding:28px 16px}h1{font-size:22px;margin:0 0 4px}p.sub{color:#8a94a6;margin:0 0 18px;font-size:13px}");
        sb.Append("a.item{display:flex;align-items:center;justify-content:space-between;gap:12px;background:#fff;border:1px solid #e5e9f0;border-radius:12px;padding:12px 14px;margin-bottom:8px;text-decoration:none;color:inherit}");
        sb.Append("a.item:hover{border-color:#07c160}a.item strong{font-size:14px}a.item span{color:#8a94a6;font-size:12px}");
        sb.Append("</style></head><body><main>");
        sb.Append($"<h1>聊天记录导出</h1><p class=\"sub\">共 {items.Count} 个会话 · 导出于 {DateTime.Now:yyyy-MM-dd HH:mm}</p>");
        foreach (var (conv, count, file) in items)
            sb.Append($"<a class=\"item\" href=\"{Escape(Uri.EscapeDataString(file))}\"><strong>{Escape(conv.DisplayName)}</strong><span>{count:N0} 条消息</span></a>");
        sb.Append("</main></body></html>");
        return sb.ToString();
    }

    private static string BuildExportTxt(List<(ConversationInfo Conv, List<ChatMessage> Messages)> data)
    {
        var sb = new StringBuilder();
        sb.AppendLine("微信聊天记录导出（纯文本）");
        sb.AppendLine($"导出时间：{DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"会话数量：{data.Count} 个 · 消息总数：{data.Sum(d => (long)d.Messages.Count):N0} 条");
        sb.AppendLine("说明：[语音] 为语音消息，转文字为微信自带转写；[引用] 下方为被引用的消息；[转账]、[红包]、[链接] 等为卡片消息。");
        sb.AppendLine();
        foreach (var (conv, messages) in data)
        {
            sb.AppendLine(new string('=', 64));
            sb.AppendLine($"会话：{conv.DisplayName}（{(conv.IsGroup ? "群聊" : "私聊")}）");
            sb.AppendLine($"消息数：{messages.Count:N0} 条 · 时间范围：{FormatTime(messages[0].Timestamp)} ~ {FormatTime(messages[^1].Timestamp)}");
            sb.AppendLine(new string('=', 64));
            sb.AppendLine();
            string? lastDay = null;
            foreach (var msg in messages)
            {
                var time = DateTimeOffset.FromUnixTimeSeconds(msg.Timestamp).ToLocalTime();
                var day = time.ToString("yyyy年M月d日 dddd", new System.Globalization.CultureInfo("zh-CN"));
                if (day != lastDay)
                {
                    sb.AppendLine($"── {day} ──");
                    sb.AppendLine();
                    lastDay = day;
                }
                AppendTxtMessage(sb, msg, time.ToString("HH:mm"));
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static void AppendTxtMessage(StringBuilder sb, ChatMessage msg, string stamp)
    {
        if (msg.IsSystem)
        {
            sb.AppendLine($"[{stamp}] [系统] {WeChatEmoji.Replace(msg.Text)}");
            return;
        }
        var head = $"[{stamp}] {msg.SenderName}: ";
        if (msg.CardKind == "sticker" || msg.TypeCode == 47)
        {
            sb.AppendLine(head + "[表情包]");
            return;
        }
        if (msg.TypeCode == 34)
        {
            sb.AppendLine(head + (msg.VoiceSeconds is { } sec ? $"[语音] {sec:0.#}″" : "[语音]"));
            if (!string.IsNullOrWhiteSpace(msg.VoiceTranscript))
                sb.AppendLine($"    ↳ 转文字：{msg.VoiceTranscript}");
            return;
        }
        if (msg.CardKind == "quote" && !string.IsNullOrWhiteSpace(msg.QuoteText))
        {
            var reply = string.IsNullOrWhiteSpace(msg.CardTitle) ? msg.Text : msg.CardTitle;
            sb.AppendLine(head + WeChatEmoji.Replace(reply));
            var who = string.IsNullOrWhiteSpace(msg.QuoteSender) ? "" : msg.QuoteSender + "：";
            sb.AppendLine($"    ↳ 引用 {who}{WeChatEmoji.Replace(msg.QuoteText)}");
            return;
        }
        if (msg.CardKind is "link" or "music" or "video" or "file" or "miniprogram" or "videochannel" or "transfer" or "redpacket" or "record" or "location" or "card" or "call" or "pat" or "live" or "gift" or "solitaire")
        {
            if (string.IsNullOrWhiteSpace(msg.CardTitle) && string.IsNullOrWhiteSpace(msg.CardDesc))
            {
                sb.AppendLine(head + WeChatEmoji.Replace(msg.Text));
                return;
            }
            var first = string.IsNullOrWhiteSpace(msg.CardTitle) ? $"[{msg.TypeLabel}]" : $"[{msg.TypeLabel}] {WeChatEmoji.Replace(msg.CardTitle)}";
            sb.AppendLine(head + first);
            if (!string.IsNullOrWhiteSpace(msg.CardDesc))
            {
                foreach (var line in WeChatEmoji.Replace(msg.CardDesc).Split('\n'))
                    sb.AppendLine("    " + line.TrimEnd());
            }
            if (!string.IsNullOrWhiteSpace(msg.CardUrl) && msg.CardUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                sb.AppendLine("    " + msg.CardUrl);
            return;
        }
        sb.AppendLine(head + WeChatEmoji.Replace(msg.Text));
    }

    private static object? BuildJsonCard(ChatMessage msg)
    {
        if (msg.CardKind is null or "quote" or "sticker" or "voice" or "image") return null;
        if (msg.TypeCode == 43) return null;
        if (string.IsNullOrWhiteSpace(msg.CardTitle) && string.IsNullOrWhiteSpace(msg.CardDesc) && string.IsNullOrWhiteSpace(msg.CardUrl)) return null;
        return new { kind = msg.CardKind, title = msg.CardTitle, desc = msg.CardDesc, url = msg.CardUrl };
    }

    // ───────────────────────── 图片解密 ─────────────────────────

    private static async Task<ToolResult> RunDatImageAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var source = fields.GetValueOrDefault("source", "");
        var format = fields.GetValueOrDefault("format", "keep");
        var targetDir = ResolveOutputDir(fields.GetValueOrDefault("target", ""), "images");
        var recursive = fields.GetValueOrDefault("recursive", "true") != "false";
        var waitSeconds = int.TryParse(fields.GetValueOrDefault("wait", "300"), out var w) ? Math.Clamp(w, 0, 600) : 300;
        var account = RequireAccount();
        var sw = Stopwatch.StartNew();

        var status = WeChatDetector.Detect();
        source = ToolCatalog.ResolveTokens(source, status);
        if (string.IsNullOrWhiteSpace(source)) source = Path.Combine(account.AccountDir, "msg", "attach");
        if (!Directory.Exists(source)) throw new InvalidOperationException($"图片目录不存在：{source}");

        job.Log("正在查找图片密钥…");
        var key = ImageService.FindImageKey(account, job.Log);
        if (key is null && waitSeconds > 0)
        {
            job.Log($"未找到图片密钥：请在微信里点开任意一张聊天图片（看到大图后停留几秒），正在等待（最多 {waitSeconds} 秒）…", "warn");
            key = ImageService.WatchImageKey(account, TimeSpan.FromSeconds(waitSeconds), job.Log, ct);
        }
        if (key is null) throw new InvalidOperationException("未获取到图片密钥：请在微信里点开任意一张聊天图片后重试。");
        job.Log("已获取图片密钥", "ok");

        var scanOptions = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        var files = Directory.EnumerateFiles(source, "*.dat", scanOptions).ToList();
        job.Log($"发现 {files.Count:N0} 个 .dat 文件");
        if (files.Count == 0) throw new InvalidOperationException("目录中没有 .dat 文件。");
        Directory.CreateDirectory(targetDir);
        job.SetProgress(10);

        var ffmpeg = format == "keep" ? null : StickerService.FindFfmpeg();
        if (format != "keep" && ffmpeg is null)
            job.Log($"未检测到 ffmpeg，无法转换为 {format.ToUpperInvariant()}，将保持原格式导出", "warn");
        var done = 0;
        var ok = 0;
        var failed = 0;
        var convertFailed = 0;
        long bytes = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            byte[] raw;
            try { raw = File.ReadAllBytes(file); }
            catch { failed++; continue; }
            var plain = ImageService.DecryptDat(raw, key);
            if (plain is null) { failed++; continue; }
            var ext = ImageService.SniffExtension(plain);
            if (ext is null && ImageService.IsWxgf(plain))
            {
                var png = ImageService.ConvertWxgf(plain);
                if (png is not null) { plain = png; ext = ".png"; }
            }
            if (ext is null) { failed++; continue; }

            var stem = Path.GetFileNameWithoutExtension(file);
            var destExt = ext;
            if (format != "keep" && ext != "." + format && ffmpeg is not null)
            {
                var converted = ConvertImageFormat(ffmpeg, plain, ext, format);
                if (converted is not null) { plain = converted; destExt = "." + format; }
                else convertFailed++;
            }
            var dest = Path.Combine(targetDir, stem + destExt);
            try { File.WriteAllBytes(dest, plain); }
            catch { failed++; continue; }
            ok++;
            bytes += plain.Length;
            if (done % 50 == 0) job.SetProgress(10 + (int)(80.0 * done / files.Count));
        }

        job.SetProgress(95);
        if (convertFailed > 0)
            job.Log($"有 {convertFailed} 张图片格式转换失败，已保持原格式导出", "warn");
        job.Log($"解密完成：{ok:N0} 张图片，跳过 {failed:N0} 个无法识别的文件", ok > 0 ? "ok" : "warn");
        sw.Stop();
        var html = new StringBuilder();
        html.Append($"<div class=\"report-actions\"><button class=\"btn btn-ghost btn-sm\" type=\"button\" data-open-path=\"{Escape(targetDir)}\"><svg class=\"icon\"><use href=\"#i-folder\"></use></svg>打开输出目录</button></div>");
        var lines = new List<string>
        {
            $"已解密 · {ok:N0} 张",
            $"跳过 · {failed:N0} 个",
            $"输出大小 · {FormatSize(bytes)}",
            $"输出目录 · {targetDir}",
            $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒",
        };
        if (format != "keep" && ffmpeg is null) lines.Insert(3, $"格式转换 · 未找到 ffmpeg，保持原格式");
        else if (convertFailed > 0) lines.Insert(3, $"格式转换 · {convertFailed} 张失败，保持原格式");
        return new ToolResult($"已解密 {ok:N0} 张图片", lines, html.ToString());
    }

    private static byte[]? ConvertImageFormat(string ffmpeg, byte[] data, string srcExt, string targetFormat)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WeChatTools");
        Directory.CreateDirectory(tempDir);
        var id = Guid.NewGuid().ToString("N");
        var src = Path.Combine(tempDir, id + srcExt);
        var dst = Path.Combine(tempDir, id + "." + targetFormat);
        try
        {
            File.WriteAllBytes(src, data);
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ffmpeg,
                    Arguments = $"-y -loglevel error -i \"{src}\" -frames:v 1 \"{dst}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                },
            };
            process.Start();
            process.StandardError.ReadToEndAsync();
            process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(30000))
            {
                try { process.Kill(true); } catch { }
            }
            return File.Exists(dst) && new FileInfo(dst).Length > 0 ? File.ReadAllBytes(dst) : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { if (File.Exists(src)) File.Delete(src); } catch { }
            try { if (File.Exists(dst)) File.Delete(dst); } catch { }
        }
    }

    // ───────────────────────── 聊天记录分析 ─────────────────────────

    private sealed class AnalysisStats
    {
        public long Total;
        public long TextCount;
        public long ActiveDays;
        public long ConversationCount;
        public int[] Hours = new int[24];
        public Dictionary<string, int> Types = new();
        public List<(string Month, int Count)> Months = new();
        public List<(string Name, int Count)> TopConversations = new();
        public List<(string Word, int Count)> TopWords = new();
        public int PeakHour;
        public string RangeLabel = "";
    }

    private static async Task<ToolResult> RunAnalysisAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var target = fields.GetValueOrDefault("target", "all");
        var conversation = fields.GetValueOrDefault("conversation", "");
        var report = fields.GetValueOrDefault("report", "full");
        var range = fields.GetValueOrDefault("range", "year");
        var sw = Stopwatch.StartNew();

        var snapshot = await LoadSnapshotForSourceAsync(fields, job, ct);

        var now = DateTimeOffset.Now;
        var cutoff = range switch
        {
            "quarter" => now.AddDays(-90).ToUnixTimeSeconds(),
            "year" => now.AddDays(-365).ToUnixTimeSeconds(),
            _ => 0L,
        };

        var convs = snapshot.Conversations.ToList();
        if (target == "single")
        {
            if (string.IsNullOrEmpty(conversation)) throw new InvalidOperationException("请选择要分析的会话。");
            convs = convs.Where(c => string.Equals(c.Username, conversation, StringComparison.Ordinal)).ToList();
            if (convs.Count == 0) throw new InvalidOperationException("未找到所选会话，请重新选择后再试。");
        }

        job.Log("正在统计消息量、活跃时段与高频词…");
        job.SetProgress(65);

        var stats = new AnalysisStats
        {
            RangeLabel = range switch { "quarter" => "最近三个月", "year" => "最近一年", _ => "全部时间" },
        };
        var days = new HashSet<int>();
        var wordCounter = new Dictionary<string, int>(StringComparer.Ordinal);
        var convCounts = new List<(string Name, int Count)>();
        var monthCounter = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var conv in convs)
        {
            ct.ThrowIfCancellationRequested();
            if (!snapshot.MessagesByConversation.TryGetValue(conv.Username, out var list)) continue;
            var convCount = 0;
            foreach (var msg in list)
            {
                if (msg.Timestamp < cutoff) continue;
                convCount++;
                stats.Total++;
                var time = DateTimeOffset.FromUnixTimeSeconds(msg.Timestamp).ToLocalTime();
                stats.Hours[time.Hour]++;
                days.Add(time.Year * 10000 + time.Month * 100 + time.Day);
                var monthKey = time.ToString("yyyy-MM");
                monthCounter[monthKey] = monthCounter.GetValueOrDefault(monthKey) + 1;

                var typeGroup = GroupType(msg.TypeLabel);
                stats.Types[typeGroup] = stats.Types.GetValueOrDefault(typeGroup) + 1;

                if (msg.TypeLabel == "文本" && !msg.IsSystem)
                {
                    stats.TextCount++;
                    CountWords(msg.Text, wordCounter);
                }
            }
            if (convCount > 0) convCounts.Add((conv.DisplayName, convCount));
        }

        stats.ActiveDays = days.Count;
        stats.ConversationCount = convCounts.Count;
        stats.PeakHour = Array.IndexOf(stats.Hours, stats.Hours.Max());
        stats.TopConversations = convCounts.OrderByDescending(c => c.Count).Take(8).ToList();
        stats.TopWords = wordCounter.OrderByDescending(w => w.Value).Take(16).Select(w => (w.Key, w.Value)).ToList();

        var months = new List<(string Month, int Count)>();
        var cursor = new DateTime(now.Year, now.Month, 1);
        for (var i = 11; i >= 0; i--)
        {
            var m = cursor.AddMonths(-i);
            var key = m.ToString("yyyy-MM");
            months.Add((key, monthCounter.GetValueOrDefault(key)));
        }
        stats.Months = months;

        job.SetProgress(85);
        var fragment = BuildAnalysisHtml(stats, report);
        var reportDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "WeChatTools", "reports");
        Directory.CreateDirectory(reportDir);
        var reportPath = Path.Combine(reportDir, $"chat_report_{DateTime.Now:yyyyMMdd_HHmmss}.html");
        await File.WriteAllTextAsync(reportPath, BuildStandaloneReport(stats, report, fragment), new UTF8Encoding(false), ct);

        job.Log($"分析完成：{stats.Total:N0} 条消息，{stats.ConversationCount} 个会话，{stats.ActiveDays} 个活跃日", "ok");
        job.Log($"报告已保存：{reportPath}", "ok");
        sw.Stop();

        var peakText = stats.Total > 0 ? $"{stats.PeakHour:00}:00 – {(stats.PeakHour + 1) % 24:00}:00" : "—";
        var topWord = stats.TopWords.Count > 0 ? $"「{stats.TopWords[0].Word}」" : "—";
        var lines = new List<string>
        {
            $"消息总数 · {stats.Total:N0} 条",
            $"参与会话 · {stats.ConversationCount} 个",
            $"活跃天数 · {stats.ActiveDays} 天",
            $"最活跃时段 · {peakText}",
            $"高频词 Top 1 · {topWord}",
            $"报告文件 · {reportPath}",
            $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒",
        };

        var html = fragment + $"<div class=\"report-actions\"><button class=\"btn btn-ghost btn-sm\" type=\"button\" data-open-path=\"{Escape(reportPath)}\"><svg class=\"icon\"><use href=\"#i-external\"></use></svg>打开完整报告</button></div>";
        return new ToolResult("分析报告已生成", lines, html);
    }

    private static string GroupType(string label) => label switch
    {
        "文本" => "文本",
        "图片" => "图片",
        "语音" => "语音",
        "视频" => "视频",
        "表情" => "表情",
        "通话" => "通话",
        "系统" => "系统",
        "红包" => "红包",
        "位置" => "位置",
        "名片" => "名片",
        "文件" or "链接" or "小程序" or "引用" or "转账" or "聊天记录" or "视频号" or "音乐" or "卡片" or "拍一拍" or "接龙" or "直播" or "礼物" or "亲属卡" => "卡片",
        _ => "其他",
    };

    private static void CountWords(string text, Dictionary<string, int> counter)
    {
        if (string.IsNullOrEmpty(text)) return;
        foreach (Match match in CjkRunRegex().Matches(text))
        {
            var run = match.Value;
            for (var i = 0; i + 2 <= run.Length; i++)
            {
                var bigram = run.Substring(i, 2);
                if (StopWords.Contains(bigram)) continue;
                counter[bigram] = counter.GetValueOrDefault(bigram) + 1;
            }
        }
        foreach (Match match in AsciiWordRegex().Matches(text))
        {
            var word = match.Value.ToLowerInvariant();
            if (word.Length < 2 || StopWords.Contains(word)) continue;
            counter[word] = counter.GetValueOrDefault(word) + 1;
        }
    }

    private static string BuildAnalysisHtml(AnalysisStats stats, string report)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"report\">");
        sb.Append("<div class=\"report-stats\">");
        sb.Append($"<div class=\"report-stat\"><span>消息总数</span><strong>{stats.Total:N0}</strong></div>");
        sb.Append($"<div class=\"report-stat\"><span>文本消息</span><strong>{stats.TextCount:N0}</strong></div>");
        sb.Append($"<div class=\"report-stat\"><span>参与会话</span><strong>{stats.ConversationCount}</strong></div>");
        sb.Append($"<div class=\"report-stat\"><span>活跃天数</span><strong>{stats.ActiveDays}</strong></div>");
        sb.Append("</div>");

        if (stats.Total == 0)
        {
            sb.Append("<div class=\"report-empty\">所选范围内没有消息，换个时间范围或会话试试。</div></div>");
            return sb.ToString();
        }

        if (report is "full" or "hours")
        {
            var max = Math.Max(1, stats.Hours.Max());
            sb.Append("<div class=\"report-section\"><h4>活跃时段分布</h4><div class=\"report-bars\">");
            for (var h = 0; h < 24; h++)
            {
                var pct = Math.Round(stats.Hours[h] * 100.0 / max);
                var peak = h == stats.PeakHour ? " is-peak" : "";
                sb.Append($"<div class=\"report-bar-col{peak}\" title=\"{h:00}:00 – {(h + 1) % 24:00}:00 · {stats.Hours[h]:N0} 条\"><div class=\"report-bar-track\"><div class=\"report-bar-fill\" style=\"height:{pct:0.#}%\"></div></div><span class=\"report-bar-label\">{(h % 3 == 0 ? h.ToString() : "")}</span></div>");
            }
            sb.Append("</div><p class=\"report-note\">最活跃时段：<b>" + $"{stats.PeakHour:00}:00 – {(stats.PeakHour + 1) % 24:00}:00" + "</b>（" + $"{stats.Hours[stats.PeakHour]:N0}" + " 条）</p></div>");
        }

        if (report is "full" or "stats")
        {
            sb.Append("<div class=\"report-section\"><h4>消息类型分布</h4><div class=\"report-hbars\">");
            var total = Math.Max(1, stats.Total);
            foreach (var (type, count) in stats.Types.OrderByDescending(t => t.Value))
            {
                var pct = count * 100.0 / total;
                sb.Append($"<div class=\"report-hbar\"><span class=\"report-hbar-label\">{Escape(type)}</span><div class=\"report-hbar-track\"><div class=\"report-hbar-fill\" style=\"width:{pct:0.#}%\"></div></div><span class=\"report-hbar-value\">{count:N0} · {pct:0.#}%</span></div>");
            }
            sb.Append("</div></div>");

            sb.Append("<div class=\"report-section\"><h4>最近 12 个月消息趋势</h4><div class=\"report-bars report-bars-months\">");
            var maxMonth = Math.Max(1, stats.Months.Max(m => m.Count));
            foreach (var (month, count) in stats.Months)
            {
                var pct = Math.Round(count * 100.0 / maxMonth);
                sb.Append($"<div class=\"report-bar-col\" title=\"{month} · {count:N0} 条\"><div class=\"report-bar-track\"><div class=\"report-bar-fill\" style=\"height:{pct:0.#}%\"></div></div><span class=\"report-bar-label\">{month[5..]}月</span></div>");
            }
            sb.Append("</div></div>");

            sb.Append("<div class=\"report-section\"><h4>最活跃会话 Top 8</h4><div class=\"report-hbars\">");
            var maxConv = Math.Max(1, stats.TopConversations.Count > 0 ? stats.TopConversations[0].Count : 1);
            foreach (var (name, count) in stats.TopConversations)
            {
                var pct = count * 100.0 / maxConv;
                sb.Append($"<div class=\"report-hbar\"><span class=\"report-hbar-label report-hbar-name\" title=\"{Escape(name)}\">{Escape(name)}</span><div class=\"report-hbar-track\"><div class=\"report-hbar-fill\" style=\"width:{pct:0.#}%\"></div></div><span class=\"report-hbar-value\">{count:N0} 条</span></div>");
            }
            sb.Append("</div></div>");
        }

        if (report is "full" or "words")
        {
            sb.Append("<div class=\"report-section\"><h4>高频词 Top 16</h4><div class=\"report-words\">");
            var maxWord = Math.Max(1, stats.TopWords.Count > 0 ? stats.TopWords[0].Count : 1);
            foreach (var (word, count) in stats.TopWords)
            {
                var scale = 0.85 + 0.55 * count / maxWord;
                sb.Append($"<span class=\"report-word\" style=\"font-size:{scale:0.00}rem\" title=\"{count:N0} 次\">{Escape(word)}<em>{count:N0}</em></span>");
            }
            sb.Append("</div><p class=\"report-note\">按中文双字词与英文单词统计，已过滤常见停用词。</p></div>");
        }

        sb.Append("</div>");
        return sb.ToString();
    }

    private static string BuildStandaloneReport(AnalysisStats stats, string report, string fragment)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append($"<title>聊天记录分析报告 · {DateTime.Now:yyyy-MM-dd}</title><style>");
        sb.Append("body{margin:0;background:#f3f5f8;color:#0f172a;font-family:'Segoe UI','Microsoft YaHei',system-ui,sans-serif;font-size:14px;line-height:1.6}");
        sb.Append("main{max-width:860px;margin:0 auto;padding:28px 16px 48px}h1{font-size:22px;margin:0 0 4px}p.sub{color:#8a94a6;margin:0 0 20px;font-size:13px}");
        sb.Append(".report{display:flex;flex-direction:column;gap:16px}.report-stats{display:grid;grid-template-columns:repeat(4,1fr);gap:12px}");
        sb.Append(".report-stat{background:#fff;border:1px solid #e5e9f0;border-radius:14px;padding:14px 16px}.report-stat span{display:block;color:#8a94a6;font-size:12px}.report-stat strong{display:block;font-size:22px;margin-top:2px}");
        sb.Append(".report-section{background:#fff;border:1px solid #e5e9f0;border-radius:14px;padding:16px 18px}.report-section h4{margin:0 0 12px;font-size:14px}");
        sb.Append(".report-bars{display:flex;align-items:flex-end;gap:6px;height:150px}.report-bar-col{flex:1;display:flex;flex-direction:column;align-items:center;gap:6px;height:100%}");
        sb.Append(".report-bar-track{flex:1;width:100%;display:flex;align-items:flex-end}.report-bar-fill{width:100%;min-height:2px;border-radius:5px 5px 2px 2px;background:linear-gradient(180deg,#34d98a,#07c160)}");
        sb.Append(".report-bar-col.is-peak .report-bar-fill{background:linear-gradient(180deg,#ffb347,#f97316)}.report-bar-label{font-size:10.5px;color:#8a94a6;height:14px}");
        sb.Append(".report-hbars{display:flex;flex-direction:column;gap:8px}.report-hbar{display:flex;align-items:center;gap:10px;font-size:12.5px}");
        sb.Append(".report-hbar-label{width:64px;color:#475467;flex-shrink:0}.report-hbar-name{width:150px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}");
        sb.Append(".report-hbar-track{flex:1;height:8px;border-radius:999px;background:#eef2f6;overflow:hidden}.report-hbar-fill{height:100%;border-radius:999px;background:linear-gradient(90deg,#07c160,#34d98a)}");
        sb.Append(".report-hbar-value{width:96px;text-align:right;color:#8a94a6;flex-shrink:0}");
        sb.Append(".report-words{display:flex;flex-wrap:wrap;gap:8px;align-items:center}.report-word{display:inline-flex;align-items:baseline;gap:4px;padding:4px 10px;border-radius:999px;background:#e7f8ef;color:#067a41;font-weight:600}");
        sb.Append(".report-word em{font-style:normal;font-size:11px;opacity:.65;font-weight:500}.report-note{color:#8a94a6;font-size:12px;margin:10px 0 0}.report-empty{color:#8a94a6;text-align:center;padding:24px}");
        sb.Append("@media(max-width:640px){.report-stats{grid-template-columns:repeat(2,1fr)}}");
        sb.Append("</style></head><body><main>");
        sb.Append($"<h1>聊天记录分析报告</h1><p class=\"sub\">统计范围：{Escape(stats.RangeLabel)} · 生成于 {DateTime.Now:yyyy-MM-dd HH:mm}</p>");
        sb.Append(fragment);
        sb.Append("</main></body></html>");
        return sb.ToString();
    }

    // ───────────────────────── 聊天记录备份 ─────────────────────────

    private static async Task<ToolResult> RunBackupAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var status = WeChatDetector.Detect();
        var source = ToolCatalog.ResolveTokens(fields.GetValueOrDefault("source", ""), status);
        if (string.IsNullOrWhiteSpace(source) || !Directory.Exists(source))
            throw new InvalidOperationException("源目录不存在，请检查微信数据目录是否正确。");
        var target = ToolCatalog.ResolveTokens(fields.GetValueOrDefault("target", ""), status);
        if (string.IsNullOrWhiteSpace(target))
            target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "WeChatTools", "backup");
        var mode = fields.GetValueOrDefault("mode", "full");
        var compress = fields.GetValueOrDefault("compress", "true") == "true";
        Directory.CreateDirectory(target);
        var sw = Stopwatch.StartNew();

        job.Log($"正在扫描源目录：{source}");
        var scanOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        var files = Directory.EnumerateFiles(source, "*", scanOptions)
            .Where(f => !f.EndsWith("-shm", StringComparison.OrdinalIgnoreCase))
            .ToList();
        long totalBytes = 0;
        foreach (var f in files)
        {
            try { totalBytes += new FileInfo(f).Length; } catch { /* file vanished */ }
        }
        job.Log($"发现 {files.Count:N0} 个文件，共 {FormatSize(totalBytes)}");
        if (files.Count == 0) throw new InvalidOperationException("源目录中没有可备份的文件。");

        long copiedFiles = 0;
        long copiedBytes = 0;
        var lastLog = DateTime.UtcNow;
        var lastProgress = DateTime.UtcNow;

        void ReportProgress(bool force = false)
        {
            var now = DateTime.UtcNow;
            if (!force && (now - lastLog).TotalSeconds < 1.2) return;
            lastLog = now;
            job.Log($"已处理 {copiedFiles:N0} / {files.Count:N0} 个文件（{FormatSize(copiedBytes)} / {FormatSize(totalBytes)}）");
            if ((now - lastProgress).TotalSeconds > 0.4)
            {
                lastProgress = now;
                job.SetProgress((int)Math.Min(99, copiedFiles * 100 / Math.Max(1, files.Count)));
            }
        }

        string resultPath;
        if (compress)
        {
            if (mode == "incremental")
                job.Log("压缩备份每次都会生成完整压缩包，不支持增量；如需增量备份请关闭「压缩备份」", "warn");
            var zipStamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var zipPath = Path.Combine(target, $"backup_{zipStamp}.zip");
            var suffix = 1;
            while (File.Exists(zipPath))
                zipPath = Path.Combine(target, $"backup_{zipStamp}_{suffix++}.zip");
            resultPath = zipPath;
            job.Log($"正在创建压缩备份：{zipPath}");
            await Task.Run(() =>
            {
                using var zipStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
                using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create);
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = Path.GetRelativePath(source, file).Replace('\\', '/');
                    var entry = archive.CreateEntry(rel, CompressionLevel.Fastest);
                    using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var output = entry.Open();
                    input.CopyTo(output, 1 << 20);
                    copiedFiles++;
                    copiedBytes += input.Length;
                    ReportProgress();
                }
            }, ct);
        }
        else
        {
            var destDir = Path.Combine(target, "data");
            if (mode != "incremental" && Directory.Exists(destDir))
            {
                try
                {
                    Directory.Delete(destDir, recursive: true);
                }
                catch (Exception ex)
                {
                    job.Log($"无法清理旧备份数据，将覆盖同名文件：{ex.Message}", "warn");
                }
            }
            Directory.CreateDirectory(destDir);
            var manifestPath = Path.Combine(target, "manifest.json");
            var manifest = mode == "incremental" ? LoadManifest(manifestPath) : new Dictionary<string, string>();
            resultPath = destDir;
            job.Log(mode == "incremental" ? "正在执行增量备份（仅复制新增或修改的文件）…" : "正在执行完整备份…");
            await Task.Run(() =>
            {
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = Path.GetRelativePath(source, file);
                    var dest = Path.Combine(destDir, rel);
                    var stamp = ComputeFileStamp(file);
                    if (mode == "incremental" && manifest.TryGetValue(rel, out var old) && old == stamp && File.Exists(dest))
                    {
                        copiedFiles++;
                        try { copiedBytes += new FileInfo(file).Length; } catch { }
                        ReportProgress();
                        continue;
                    }
                    var dir = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        input.CopyTo(output, 1 << 20);
                        copiedBytes += input.Length;
                    }
                    try { File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(file)); } catch { }
                    manifest[rel] = stamp;
                    copiedFiles++;
                    ReportProgress();
                }
            }, ct);
            SaveManifest(manifestPath, manifest);
        }

        ReportProgress(true);
        job.SetProgress(100);
        sw.Stop();
        var size = compress && File.Exists(resultPath) ? new FileInfo(resultPath).Length : copiedBytes;
        job.Log($"备份完成：{copiedFiles:N0} 个文件，{FormatSize(size)}，耗时 {sw.Elapsed.TotalSeconds:F1} 秒", "ok");

        var lines = new List<string>
        {
            $"备份方式 · {(compress ? "压缩归档" : mode == "incremental" ? "增量备份" : "完整备份")}",
            $"文件数量 · {copiedFiles:N0} 个",
            $"备份大小 · {FormatSize(size)}",
            $"备份位置 · {resultPath}",
            $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒",
        };
        var html = $"<div class=\"report-actions\"><button class=\"btn btn-ghost btn-sm\" type=\"button\" data-open-path=\"{Escape(target)}\"><svg class=\"icon\"><use href=\"#i-folder\"></use></svg>打开备份目录</button></div>";
        return new ToolResult("备份完成", lines, html);
    }

    private static string ComputeFileStamp(string path)
    {
        var fi = new FileInfo(path);
        var wal = new FileInfo(path + "-wal");
        var walStamp = wal.Exists ? $"{wal.Length}:{wal.LastWriteTimeUtc.Ticks}" : "0";
        return $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}:{walStamp}";
    }

    private static Dictionary<string, string> LoadManifest(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new Dictionary<string, string>();
        }
        catch { /* ignore corrupt manifest */ }
        return new Dictionary<string, string>();
    }

    private static void SaveManifest(string path, Dictionary<string, string> manifest)
    {
        try { File.WriteAllText(path, JsonSerializer.Serialize(manifest, JsonOptions)); }
        catch { /* manifest is an optimization */ }
    }

    // ───────────────────────── 公共辅助 ─────────────────────────

    private static KeyScanResult ExtractKeys(string dbStorageDir, Action<string>? log)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("读取微信数据库密钥仅支持 Windows。");
        return WeChatKeyService.ExtractKeys(dbStorageDir, log);
    }

    private static WeChatAccount RequireAccount()
    {
        var account = WeChatDataLocator.FindActiveAccount();
        if (account is null)
            throw new InvalidOperationException("未找到微信数据目录。请确认已安装微信并登录过。");
        return account;
    }

    private static string ResolveOutputDir(string raw, string subFolder)
    {
        var status = WeChatDetector.Detect();
        var dir = ToolCatalog.ResolveTokens(raw, status);
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "WeChatTools", subFolder);
        return dir;
    }

    private static string FormatTime(long timestamp) =>
        DateTimeOffset.FromUnixTimeSeconds(timestamp).ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    private static string FormatTimeFull(long timestamp) =>
        DateTimeOffset.FromUnixTimeSeconds(timestamp).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1L << 30) return $"{bytes / (double)(1L << 30):F2} GB";
        if (bytes >= 1L << 20) return $"{bytes / (double)(1L << 20):F1} MB";
        if (bytes >= 1L << 10) return $"{bytes / (double)(1L << 10):F1} KB";
        return $"{bytes} B";
    }

    private static string Escape(string? value) => WebUtility.HtmlEncode(value ?? "");

    private static string Highlight(string text, string keyword)
    {
        var escaped = Escape(text);
        var escapedKeyword = Escape(keyword);
        if (string.IsNullOrEmpty(escapedKeyword)) return escaped;
        return Regex.Replace(escaped, Regex.Escape(escapedKeyword), m => $"<mark>{m.Value}</mark>", RegexOptions.IgnoreCase);
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (name ?? "").Select(c => invalid.Contains(c) || c == '\\' || c == '/' ? '_' : c).ToArray();
        var result = new string(chars).Trim().TrimEnd('.');
        return result.Length > 60 ? result[..60] : result;
    }
}
