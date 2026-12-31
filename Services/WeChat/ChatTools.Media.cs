using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using NAudio.MediaFoundation;
using NAudio.Wave;
using SilkCodec.NET;

namespace WeChatTools.Services.WeChat;

public static partial class ChatTools
{
    // ───────────────────────── 语音转 MP3 ─────────────────────────

    private static readonly string[] AudioExtensions = [".silk", ".slk", ".amr", ".aud", ".mp3", ".wav", ".m4a", ".aac", ".ogg", ".flac"];

    private static async Task<ToolResult> RunSilkAudioAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var status = WeChatDetector.Detect();
        var origin = fields.GetValueOrDefault("origin", "wechat") == "dir" ? "dir" : "wechat";
        var format = fields.GetValueOrDefault("format", "mp3") == "wav" ? "wav" : "mp3";
        var targetDir = ResolveOutputDir(fields.GetValueOrDefault("target", ""), "audio");
        if (origin == "wechat")
            return await ExportWeChatVoicesAsync(fields, format, targetDir, sw, job, ct);

        var source = ToolCatalog.ResolveTokens(fields.GetValueOrDefault("source", ""), status);
        if (string.IsNullOrWhiteSpace(source)) source = Path.Combine(RequireAccount().AccountDir, "msg", "attach");
        return await ConvertVoiceDirectoryAsync(source, format, targetDir, sw, job, ct);
    }

    private static async Task<ToolResult> ConvertVoiceDirectoryAsync(string source, string format, string targetDir, Stopwatch sw, ToolJob job, CancellationToken ct)
    {
        job.Log("正在扫描语音文件…");
        if (!Directory.Exists(source)) throw new InvalidOperationException($"语音目录不存在：{source}");
        var files = new List<string>();
        var enumOptions = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true };
        foreach (var file in Directory.EnumerateFiles(source, "*", enumOptions))
        {
            ct.ThrowIfCancellationRequested();
            if (AudioExtensions.Contains(Path.GetExtension(file).ToLowerInvariant())) files.Add(file);
        }
        files = files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0)
        {
            job.Log("未找到语音文件：目录中没有 .silk / .amr 等音频文件", "warn");
            var lines0 = new List<string>
            {
                $"扫描目录 · {source}",
                "发现文件 · 0 个",
                "说明 · 微信 4.x 的语音音频存放在本地语音库（media_0.db）中，可选择「微信 4.x 语音库」直接导出",
                "建议 · 使用「撤回消息查看」导出被撤回的语音为 WAV 播放",
                $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒",
            };
            return new ToolResult("未找到语音文件", lines0, "<div class=\"report-empty\">目录中没有找到 .silk / .amr 等语音文件。微信 4.x 的语音数据存放在本地语音库（media_0.db）中，可把「语音来源」切换为「微信 4.x 语音库」直接导出转换。</div>");
        }

        var silkCount = files.Count(IsSilkFile);
        var ffmpeg = StickerService.FindFfmpeg();
        job.Log($"发现 {files.Count:N0} 个音频文件" + (silkCount > 0 ? $"（其中 {silkCount} 个 SILK，使用内置解码器直接转换）" : ""));
        if (ffmpeg is null && silkCount < files.Count)
            job.Log("未找到 ffmpeg，非 SILK 格式的音频将被跳过（可设置 FFMPEG_PATH 或安装 ffmpeg）", "warn");
        job.Log("正在加载解码器…");
        Directory.CreateDirectory(targetDir);

        var ok = 0;
        var failed = 0;
        var skippedOther = 0;
        var fallbackWav = 0;
        long totalBytes = 0;
        var exported = new List<(string Name, long Size)>();
        var done = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            var stem = Path.GetFileNameWithoutExtension(file);
            try
            {
                if (IsSilkFile(file))
                {
                    var silk = File.ReadAllBytes(file);
                    var pcm = new SilkDecoder(new SilkDecoderOptions { SampleRate = 24000 }).Decode(silk);
                    var dest = Path.Combine(targetDir, stem + "." + format);
                    if (format == "mp3")
                    {
                        try
                        {
                            EncodePcmToMp3(pcm, dest);
                        }
                        catch
                        {
                            try { if (File.Exists(dest)) File.Delete(dest); } catch { /* ignore */ }
                            dest = Path.Combine(targetDir, stem + ".wav");
                            WriteWav(dest, pcm, 24000);
                            fallbackWav++;
                        }
                    }
                    else
                    {
                        WriteWav(dest, pcm, 24000);
                    }
                    if (File.Exists(dest) && new FileInfo(dest).Length > 0)
                    {
                        var size = new FileInfo(dest).Length;
                        ok++;
                        totalBytes += size;
                        exported.Add((Path.GetFileName(dest), size));
                    }
                    else
                    {
                        failed++;
                    }
                }
                else if (ffmpeg is not null)
                {
                    var dest = Path.Combine(targetDir, stem + "." + format);
                    var temp = Path.Combine(targetDir, "." + Guid.NewGuid().ToString("N") + "." + format);
                    try
                    {
                        var args = format == "wav"
                            ? $"-y -loglevel error -i \"{file}\" -vn -ac 2 -ar 44100 \"{temp}\""
                            : $"-y -loglevel error -i \"{file}\" -vn -ac 2 -ar 44100 -b:a 128k \"{temp}\"";
                        if (RunFfmpegProcess(ffmpeg, args) && File.Exists(temp) && new FileInfo(temp).Length > 0)
                        {
                            File.Move(temp, dest, overwrite: true);
                            var size = new FileInfo(dest).Length;
                            ok++;
                            totalBytes += size;
                            exported.Add((Path.GetFileName(dest), size));
                        }
                        else
                        {
                            failed++;
                        }
                    }
                    finally
                    {
                        try { if (File.Exists(temp)) File.Delete(temp); } catch { /* ignore */ }
                    }
                }
                else
                {
                    skippedOther++;
                    failed++;
                }
            }
            catch
            {
                failed++;
            }
            if (done % 10 == 0 || done == files.Count) job.SetProgress(10 + (int)(80.0 * done / files.Count));
        }

        var actualFormat = fallbackWav > 0 && ok == fallbackWav ? "wav" : format;
        job.Log($"已转换 {ok} 个文件" + (fallbackWav > 0 ? $"（其中 {fallbackWav} 个因 MP3 编码不可用输出为 WAV）" : "") + (failed > 0 ? $"，跳过 {failed} 个（缺少 ffmpeg {skippedOther} 个 / 损坏或不支持 {failed - skippedOther} 个）" : ""), ok > 0 ? "ok" : "warn");
        job.Log("转换完成", "ok");
        var lines = new List<string>
        {
            $"输出格式 · {actualFormat.ToUpperInvariant()}",
            $"已转换 · {ok} 个（{FormatSize(totalBytes)}）",
            $"跳过 · {failed} 个" + (skippedOther > 0 ? $"（缺少 ffmpeg {skippedOther} 个）" : ""),
            $"输出目录 · {targetDir}",
            $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒",
        };
        return BuildVoiceResult($"已转换 {ok} 个语音文件", lines, exported, targetDir);
    }

    private static async Task<ToolResult> ExportWeChatVoicesAsync(Dictionary<string, string> fields, string format, string targetDir, Stopwatch sw, ToolJob job, CancellationToken ct)
    {
        var account = RequireAccount();
        var limitText = fields.GetValueOrDefault("limit", "100");
        var limit = limitText == "all" ? -1 : (int.TryParse(limitText, out var n) && n > 0 ? n : 100);
        job.Log("正在提取数据库密钥…");
        var scan = ExtractKeys(account.DbStorageDir, job.Log);
        var mediaKey = scan.Keys.Values.FirstOrDefault(k => k.RelativePath.EndsWith(@"message\media_0.db", StringComparison.OrdinalIgnoreCase));
        if (mediaKey is null) throw new InvalidOperationException("未获取到语音数据库密钥，请确认微信正在运行并已登录。");
        var liveDir = Path.Combine(ChatStore.GetCacheDir(account.Wxid), "live");
        Directory.CreateDirectory(liveDir);
        var store = new RecallVoiceStore(Path.Combine(account.DbStorageDir, mediaKey.RelativePath), Convert.FromHexString(mediaKey.EncKeyHex), Path.Combine(liveDir, "media_0.db"));
        using var lease = store;
        job.Log("正在读取语音库…");
        await Task.Run(() => store.Start(), ct);
        var voices = store.ListVoices(limit);
        job.Log($"语音库中找到 {voices.Count:N0} 条语音");
        if (voices.Count == 0)
        {
            var empty = new List<string> { "语音来源 · 微信 4.x 语音库", "语音数量 · 0 条", $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒" };
            return new ToolResult("语音库中没有语音", empty, "<div class=\"report-empty\">微信语音库中没有找到可导出的语音记录。</div>");
        }

        Dictionary<string, string> contacts;
        try
        {
            var cacheDir = ChatStore.EnsureDecrypted(account, scan.Keys, job.Log);
            contacts = ChatStore.LoadContacts(Path.Combine(cacheDir, "contact", "contact.db"));
        }
        catch
        {
            contacts = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        Directory.CreateDirectory(targetDir);
        var ok = 0;
        var failed = 0;
        var fallbackWav = 0;
        long totalBytes = 0;
        var exported = new List<(string Name, long Size)>();
        var done = 0;
        foreach (var voice in voices)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            var display = contacts.TryGetValue(voice.UserName, out var name) && !string.IsNullOrWhiteSpace(name)
                ? name
                : (string.IsNullOrWhiteSpace(voice.UserName) ? "未知会话" : voice.UserName);
            var stamp = DateTimeOffset.FromUnixTimeSeconds(voice.CreateTime).ToLocalTime().ToString("yyyyMMdd_HHmmss");
            var stem = SanitizeFileName($"{display}_{stamp}_{voice.LocalId}");
            try
            {
                var pcm = new SilkDecoder(new SilkDecoderOptions { SampleRate = 24000 }).Decode(voice.Data);
                var dest = Path.Combine(targetDir, stem + "." + format);
                if (format == "mp3")
                {
                    try
                    {
                        EncodePcmToMp3(pcm, dest);
                    }
                    catch
                    {
                        try { if (File.Exists(dest)) File.Delete(dest); } catch { /* ignore */ }
                        dest = Path.Combine(targetDir, stem + ".wav");
                        WriteWav(dest, pcm, 24000);
                        fallbackWav++;
                    }
                }
                else
                {
                    WriteWav(dest, pcm, 24000);
                }
                var size = new FileInfo(dest).Length;
                ok++;
                totalBytes += size;
                exported.Add((Path.GetFileName(dest), size));
            }
            catch
            {
                failed++;
            }
            if (done % 10 == 0 || done == voices.Count) job.SetProgress(10 + (int)(85.0 * done / voices.Count));
        }

        var actualFormat = fallbackWav > 0 && ok == fallbackWav ? "wav" : format;
        job.Log($"已导出 {ok} 个语音" + (fallbackWav > 0 ? $"（其中 {fallbackWav} 个输出为 WAV）" : "") + (failed > 0 ? $"，失败 {failed} 个" : ""), ok > 0 ? "ok" : "warn");
        job.Log("转换完成", "ok");
        var lines = new List<string>
        {
            "语音来源 · 微信 4.x 语音库（media_0.db）",
            $"输出格式 · {actualFormat.ToUpperInvariant()}",
            $"已转换 · {ok} 个（{FormatSize(totalBytes)}）",
            $"失败 · {failed} 个",
            $"输出目录 · {targetDir}",
            $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒",
        };
        return BuildVoiceResult($"已转换 {ok} 个语音文件", lines, exported, targetDir);
    }

    private static ToolResult BuildVoiceResult(string title, List<string> lines, List<(string Name, long Size)> exported, string targetDir)
    {
        var sb = new StringBuilder();
        if (exported.Count == 0)
        {
            sb.Append("<div class=\"report-empty\">没有转换成功的音频文件。</div>");
        }
        else
        {
            sb.Append("<div class=\"report-table-wrap\"><table class=\"report-table\" data-paginate=\"10\"><colgroup><col><col style=\"width:100px\"></colgroup><thead><tr><th>文件</th><th>大小</th></tr></thead><tbody>");
            foreach (var item in exported.Take(500))
                sb.Append($"<tr><td class=\"report-text\">{Escape(item.Name)}</td><td class=\"nowrap\">{FormatSize(item.Size)}</td></tr>");
            sb.Append("</tbody></table></div>");
            if (exported.Count > 500) sb.Append($"<p class=\"report-note\">共 {exported.Count} 个文件，仅显示前 500 个。</p>");
            sb.Append($"<div class=\"report-actions\"><button class=\"btn btn-ghost btn-sm\" type=\"button\" data-open-path=\"{Escape(targetDir)}\"><svg class=\"icon\"><use href=\"#i-folder\"></use></svg>打开输出目录</button></div>");
        }
        return new ToolResult(title, lines, sb.ToString());
    }

    private static bool IsSilkFile(string file)
    {
        var ext = Path.GetExtension(file).ToLowerInvariant();
        return ext is ".silk" or ".slk";
    }

    private static void EncodePcmToMp3(byte[] pcm, string destPath)
    {
        using var ms = new MemoryStream(pcm);
        using var reader = new RawSourceWaveStream(ms, new WaveFormat(24000, 16, 1));
        MediaFoundationEncoder.EncodeToMp3(reader, destPath, 64000);
    }

    private static bool RunFfmpegProcess(string ffmpeg, string arguments, int timeoutMs = 60000)
    {
        try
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
            process.StandardError.ReadToEndAsync();
            process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(true); } catch { }
                return false;
            }
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    // ───────────────────────── 视频解密 ─────────────────────────

    private static byte[]? TryDecryptMp4Dat(byte[] raw)
    {
        if (raw.Length < 16) return null;
        if (raw[4] == 'f' && raw[5] == 't' && raw[6] == 'y' && raw[7] == 'p') return raw;
        var key = (byte)(raw[4] ^ (byte)'f');
        if ((byte)(raw[5] ^ key) == 't' && (byte)(raw[6] ^ key) == 'y' && (byte)(raw[7] ^ key) == 'p')
        {
            var outBuf = new byte[raw.Length];
            for (var i = 0; i < raw.Length; i++) outBuf[i] = (byte)(raw[i] ^ key);
            return outBuf;
        }
        return null;
    }

    private static Task<ToolResult> RunDatVideoAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var status = WeChatDetector.Detect();
        var source = ToolCatalog.ResolveTokens(fields.GetValueOrDefault("source", ""), status);
        var targetDir = ResolveOutputDir(fields.GetValueOrDefault("target", ""), "videos");
        var keep = fields.GetValueOrDefault("keep", "true") != "false";
        if (string.IsNullOrWhiteSpace(source)) source = Path.Combine(RequireAccount().AccountDir, "msg", "video");
        if (!Directory.Exists(source)) throw new InvalidOperationException($"视频目录不存在：{source}");

        job.Log("正在扫描视频文件…");
        var enumOptions = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true };
        var datFiles = new List<string>();
        var mp4Files = new List<string>();
        foreach (var file in Directory.EnumerateFiles(source, "*", enumOptions))
        {
            ct.ThrowIfCancellationRequested();
            if (file.EndsWith(".mp4.dat", StringComparison.OrdinalIgnoreCase)) datFiles.Add(file);
            else if (file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) mp4Files.Add(file);
        }
        datFiles.Sort(StringComparer.OrdinalIgnoreCase);
        mp4Files.Sort(StringComparer.OrdinalIgnoreCase);
        job.Log($"发现 {datFiles.Count} 个 .mp4.dat 文件、{mp4Files.Count} 个 MP4 文件");
        if (datFiles.Count == 0 && mp4Files.Count == 0)
            return Task.FromResult(new ToolResult("没有找到视频文件", [$"扫描目录 · {source}", "视频文件 · 0 个", $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒"], "<div class=\"report-empty\">目录中没有找到 .mp4.dat 或 .mp4 视频文件。</div>"));

        Directory.CreateDirectory(targetDir);
        var ok = 0;
        var failed = 0;
        var copied = 0;
        var removed = 0;
        long totalBytes = 0;
        var exported = new List<(string Name, long Size)>();

        foreach (var file in datFiles)
        {
            ct.ThrowIfCancellationRequested();
            byte[] raw;
            try { raw = File.ReadAllBytes(file); }
            catch { failed++; continue; }
            var plain = TryDecryptMp4Dat(raw);
            if (plain is null) { failed++; continue; }
            var rel = Path.GetRelativePath(source, file);
            var destRel = rel[..^4];
            var dest = Path.Combine(targetDir, destRel);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.WriteAllBytes(dest, plain);
                ok++;
                var size = plain.Length;
                totalBytes += size;
                exported.Add((destRel, size));
                if (!keep)
                {
                    try { File.Delete(file); removed++; } catch { }
                }
            }
            catch
            {
                failed++;
            }
        }

        foreach (var file in mp4Files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var rel = Path.GetRelativePath(source, file);
                var dest = Path.Combine(targetDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                if (!File.Exists(dest) || new FileInfo(dest).Length != new FileInfo(file).Length)
                    File.Copy(file, dest, overwrite: true);
                copied++;
                var size = new FileInfo(dest).Length;
                totalBytes += size;
                exported.Add((rel, size));
            }
            catch
            {
                failed++;
            }
        }

        job.Log($"已解密 {ok} 个 .mp4.dat、复制 {copied} 个 MP4" + (failed > 0 ? $"，跳过 {failed} 个" : ""), ok + copied > 0 ? "ok" : "warn");
        if (removed > 0) job.Log($"已删除 {removed} 个原始 .mp4.dat 文件");
        job.Log("解密完成", "ok");
        var lines = new List<string>
        {
            "输出格式 · MP4",
            $"解密 .mp4.dat · {ok} 个",
            $"复制 MP4 · {copied} 个",
            $"总大小 · {FormatSize(totalBytes)}",
            $"输出目录 · {targetDir}",
            $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒",
        };
        if (failed > 0) lines.Insert(4, $"跳过 · {failed} 个");
        var sb = new StringBuilder();
        if (exported.Count == 0)
        {
            sb.Append("<div class=\"report-empty\">没有成功导出的视频文件。</div>");
        }
        else
        {
            sb.Append("<div class=\"report-table-wrap\"><table class=\"report-table\" data-paginate=\"10\"><colgroup><col><col style=\"width:100px\"></colgroup><thead><tr><th>视频</th><th>大小</th></tr></thead><tbody>");
            foreach (var item in exported.Take(80))
                sb.Append($"<tr><td class=\"report-text\">{Escape(item.Name)}</td><td class=\"nowrap\">{FormatSize(item.Size)}</td></tr>");
            sb.Append("</tbody></table></div>");
            if (exported.Count > 80) sb.Append($"<p class=\"report-note\">共 {exported.Count} 个文件，仅显示前 80 个。</p>");
            sb.Append($"<div class=\"report-actions\"><button class=\"btn btn-ghost btn-sm\" type=\"button\" data-open-path=\"{Escape(targetDir)}\"><svg class=\"icon\"><use href=\"#i-folder\"></use></svg>打开输出目录</button></div>");
        }
        return Task.FromResult(new ToolResult($"已导出 {ok + copied} 个视频", lines, sb.ToString()));
    }

    // ───────────────────────── 表情包提取 ─────────────────────────

    private static HashSet<string> CollectLocalStickerMd5s(string accountDir)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Scan(string dir, bool stripThumb)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var file in Directory.EnumerateFiles(dir, "*", options))
                {
                    var name = Path.GetFileName(file);
                    if (stripThumb && name.EndsWith(".thumb", StringComparison.OrdinalIgnoreCase)) name = name[..^6];
                    if (name.Length == 32 && name.All(Uri.IsHexDigit)) set.Add(name.ToLowerInvariant());
                }
            }
            catch
            {
                // Ignore enumeration errors.
            }
        }
        Scan(Path.Combine(accountDir, "business", "emoticon", "Persist"), false);
        Scan(Path.Combine(accountDir, "business", "emoticon", "Thumb"), true);
        Scan(Path.Combine(accountDir, "business", "emoticon", "PersistStore"), false);
        var cacheDir = Path.Combine(accountDir, "cache");
        if (Directory.Exists(cacheDir))
        {
            try
            {
                foreach (var month in Directory.EnumerateDirectories(cacheDir, "*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                    Scan(Path.Combine(month, "Emoticon"), false);
            }
            catch
            {
                // Ignore enumeration errors.
            }
        }
        return set;
    }

    private static async Task<ToolResult> RunEmojiExtractAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var source = fields.GetValueOrDefault("source", "all");
        var targetDir = ResolveOutputDir(fields.GetValueOrDefault("target", ""), "emoji");
        var toGif = fields.GetValueOrDefault("gif", "true") != "false";
        var account = RequireAccount();

        var favMd5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (source is "all" or "fav")
        {
            job.Log("正在读取表情索引…");
            favMd5s = CollectLocalStickerMd5s(account.AccountDir);
        }

        var chatMd5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (source is "all" or "chat")
        {
            job.Log("正在读取聊天记录中的表情…");
            var snapshot = await Task.Run(() => ChatStore.LoadSnapshot(account, job.Log, job.SetProgress, ct), ct);
            foreach (var list in snapshot.MessagesByConversation.Values)
            {
                foreach (var msg in list)
                {
                    if (!string.IsNullOrEmpty(msg.StickerMd5) && msg.StickerMd5.Length == 32 && msg.StickerMd5.All(Uri.IsHexDigit))
                        chatMd5s.Add(msg.StickerMd5.ToLowerInvariant());
                }
            }
        }

        job.Log($"发现 {favMd5s.Count} 个收藏表情 / {chatMd5s.Count} 个聊天表情");
        var all = new HashSet<string>(favMd5s, StringComparer.OrdinalIgnoreCase);
        all.UnionWith(chatMd5s);
        if (all.Count == 0)
            return new ToolResult("没有找到表情", ["收藏表情 · 0 个", "聊天表情 · 0 个", $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒"], "<div class=\"report-empty\">没有找到可导出的表情包。</div>");

        job.Log("正在读取表情密钥…");
        var ffmpeg = toGif ? StickerService.FindFfmpeg() : null;
        if (toGif && ffmpeg is null)
            job.Log("未检测到 ffmpeg，无法转换为 GIF，将按原始格式导出", "warn");
        Directory.CreateDirectory(targetDir);
        var ok = 0;
        var failed = 0;
        var gifConverted = 0;
        long totalBytes = 0;
        var exported = new List<(string Name, long Size)>();
        var done = 0;
        foreach (var md5 in all.OrderBy(m => m, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            done++;
            string? decoded = null;
            try { decoded = await Task.Run(() => StickerService.DecodeSticker(account, md5, job.Log), ct); }
            catch { decoded = null; }
            if (decoded is null) { failed++; continue; }
            var ext = Path.GetExtension(decoded).ToLowerInvariant();
            var destName = md5 + ext;
            var dest = Path.Combine(targetDir, destName);
            try
            {
                if (toGif && ext != ".gif" && ffmpeg is not null)
                {
                    var gifDest = Path.Combine(targetDir, md5 + ".gif");
                    var temp = Path.Combine(targetDir, "." + md5 + ".tmp.gif");
                    var args = $"-y -loglevel error -i \"{decoded}\" -vf \"scale=240:-1:flags=lanczos,split[a][b];[a]palettegen[p];[b][p]paletteuse\" -loop 0 \"{temp}\"";
                    if (RunFfmpegProcess(ffmpeg, args) && File.Exists(temp) && new FileInfo(temp).Length > 0)
                    {
                        File.Move(temp, gifDest, overwrite: true);
                        dest = gifDest;
                        destName = md5 + ".gif";
                        gifConverted++;
                    }
                    else
                    {
                        try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                        File.Copy(decoded, dest, overwrite: true);
                    }
                }
                else
                {
                    File.Copy(decoded, dest, overwrite: true);
                }
                var size = new FileInfo(dest).Length;
                ok++;
                totalBytes += size;
                exported.Add((destName, size));
            }
            catch
            {
                failed++;
            }
            if (done % 10 == 0) job.SetProgress(20 + (int)(70.0 * done / all.Count));
        }

        job.Log($"已导出 {ok} 个表情" + (failed > 0 ? $"（{failed} 个无法解码，已跳过）" : ""), ok > 0 ? "ok" : "warn");
        job.Log("提取完成", "ok");
        var lines = new List<string>
        {
            $"收藏表情 · {favMd5s.Count} 个",
            $"聊天表情 · {chatMd5s.Count} 个",
            $"已导出 · {ok} 个（{FormatSize(totalBytes)}）",
        };
        if (failed > 0) lines.Add($"无法解码 · {failed} 个");
        if (toGif && gifConverted > 0) lines.Add($"转为 GIF · {gifConverted} 个");
        if (toGif && ffmpeg is null) lines.Add("GIF 转换 · 未找到 ffmpeg，保持原格式");
        lines.Add($"输出目录 · {targetDir}");
        lines.Add($"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒");
        var sb = new StringBuilder();
        if (exported.Count == 0)
        {
            sb.Append("<div class=\"report-empty\">没有成功导出的表情文件。</div>");
        }
        else
        {
            sb.Append("<div class=\"report-table-wrap\"><table class=\"report-table\" data-paginate=\"10\"><colgroup><col><col style=\"width:100px\"></colgroup><thead><tr><th>表情文件</th><th>大小</th></tr></thead><tbody>");
            foreach (var item in exported.Take(60))
                sb.Append($"<tr><td class=\"report-text\">{Escape(item.Name)}</td><td class=\"nowrap\">{FormatSize(item.Size)}</td></tr>");
            sb.Append("</tbody></table></div>");
            if (exported.Count > 60) sb.Append($"<p class=\"report-note\">共 {exported.Count} 个文件，仅显示前 60 个。</p>");
            sb.Append($"<div class=\"report-actions\"><button class=\"btn btn-ghost btn-sm\" type=\"button\" data-open-path=\"{Escape(targetDir)}\"><svg class=\"icon\"><use href=\"#i-folder\"></use></svg>打开输出目录</button></div>");
        }
        return new ToolResult($"已导出 {ok} 个表情", lines, sb.ToString());
    }

    // ───────────────────────── 文件整理 ─────────────────────────

    private static string ClassifyFileType(string extension)
    {
        var ext = extension.ToLowerInvariant();
        if (ext is ".doc" or ".docx" or ".pdf" or ".txt" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".md" or ".csv" or ".rtf" or ".wps" or ".odt") return "文档";
        if (ext is ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".heic" or ".tif" or ".tiff" or ".svg" or ".ico") return "图片";
        if (ext is ".mp4" or ".mov" or ".avi" or ".mkv" or ".flv" or ".wmv" or ".m4v" or ".ts" or ".webm") return "视频";
        if (ext is ".mp3" or ".wav" or ".flac" or ".aac" or ".m4a" or ".ogg" or ".amr" or ".silk" or ".wma") return "音频";
        if (ext is ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".bz2" or ".xz") return "压缩包";
        if (ext is ".exe" or ".msi" or ".bat" or ".cmd" or ".sh" or ".apk" or ".dll" or ".appx" or ".msix") return "程序";
        if (ext is ".psd" or ".ai" or ".sketch" or ".fig" or ".xd") return "设计文件";
        if (ext is ".json" or ".xml" or ".yaml" or ".yml" or ".sql" or ".cs" or ".js" or ".ts" or ".py" or ".java" or ".html" or ".css" or ".ini" or ".log") return "代码与配置";
        return "其他";
    }

    private static Task<ToolResult> RunFileOrganizerAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var status = WeChatDetector.Detect();
        var source = ToolCatalog.ResolveTokens(fields.GetValueOrDefault("source", ""), status);
        var mode = fields.GetValueOrDefault("mode", "type");
        var preview = fields.GetValueOrDefault("preview", "true") != "false";
        if (string.IsNullOrWhiteSpace(source)) source = Path.Combine(RequireAccount().AccountDir, "msg", "file");
        if (!Directory.Exists(source)) throw new InvalidOperationException($"文件目录不存在：{source}");
        source = Path.GetFullPath(source);

        job.Log("正在扫描文件目录…");
        var files = new List<string>();
        var enumOptions = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true };
        foreach (var file in Directory.EnumerateFiles(source, "*", enumOptions))
        {
            ct.ThrowIfCancellationRequested();
            files.Add(file);
        }
        job.Log($"发现 {files.Count:N0} 个文件");
        if (files.Count == 0)
            return Task.FromResult(new ToolResult("没有找到文件", [$"文件目录 · {source}", "文件数量 · 0 个", $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒"], "<div class=\"report-empty\">目录中没有文件可整理。</div>"));

        job.Log("正在生成整理方案…");
        var plan = new List<(string Source, string Dest, string Group)>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(source, file);
            var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string group;
            string destDir;
            if (mode == "month")
            {
                var month = parts.Length >= 2 && Regex.IsMatch(parts[0], @"^\d{4}-\d{2}$") ? parts[0] : File.GetLastWriteTime(file).ToString("yyyy-MM");
                group = SanitizeFileName(month);
                if (string.IsNullOrWhiteSpace(group)) group = "其他";
                destDir = Path.Combine(source, group);
            }
            else if (mode == "monthtype")
            {
                var month = parts.Length >= 2 && Regex.IsMatch(parts[0], @"^\d{4}-\d{2}$") ? parts[0] : File.GetLastWriteTime(file).ToString("yyyy-MM");
                var type = ClassifyFileType(Path.GetExtension(file));
                var monthDir = SanitizeFileName(month);
                var typeDir = SanitizeFileName(type);
                if (string.IsNullOrWhiteSpace(monthDir)) monthDir = "其他";
                if (string.IsNullOrWhiteSpace(typeDir)) typeDir = "其他";
                group = monthDir + " / " + typeDir;
                destDir = Path.Combine(source, monthDir, typeDir);
            }
            else
            {
                group = SanitizeFileName(ClassifyFileType(Path.GetExtension(file)));
                if (string.IsNullOrWhiteSpace(group)) group = "其他";
                destDir = Path.Combine(source, group);
            }
            var currentDir = Path.GetDirectoryName(file) ?? source;
            if (string.Equals(currentDir, destDir, StringComparison.OrdinalIgnoreCase))
            {
                plan.Add((file, file, group));
                continue;
            }
            var baseName = Path.GetFileNameWithoutExtension(file);
            var ext = Path.GetExtension(file);
            var candidate = Path.Combine(destDir, Path.GetFileName(file));
            var i = 1;
            while (!used.Add(candidate) || (File.Exists(candidate) && !string.Equals(candidate, file, StringComparison.OrdinalIgnoreCase)))
                candidate = Path.Combine(destDir, $"{baseName}_{i++}{ext}");
            plan.Add((file, candidate, group));
        }
        var moves = plan.Where(p => !string.Equals(p.Source, p.Dest, StringComparison.OrdinalIgnoreCase)).ToList();
        var groups = plan.GroupBy(p => p.Group).OrderByDescending(g => g.Count()).ToList();
        job.Log(string.Join(" / ", groups.Select(g => $"{g.Key} {g.Count()} 个")));

        var moved = 0;
        var failed = 0;
        if (!preview)
        {
            job.Log("正在移动文件…");
            var done = 0;
            foreach (var item in moves)
            {
                ct.ThrowIfCancellationRequested();
                done++;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(item.Dest)!);
                    File.Move(item.Source, item.Dest, overwrite: false);
                    moved++;
                }
                catch
                {
                    failed++;
                }
                if (done % 100 == 0) job.SetProgress(10 + (int)(80.0 * done / moves.Count));
            }
            job.Log($"整理完成，共移动 {moved} 个文件" + (failed > 0 ? $"（{failed} 个失败）" : ""), "ok");
        }
        else
        {
            job.Log($"预览模式：共 {moves.Count} 个文件待移动，关闭「先预览再执行」后执行移动", "ok");
        }

        var modeLabel = mode switch { "month" => "按月份", "monthtype" => "按月份 + 类型", _ => "按文件类型" };
        var lines = new List<string>
        {
            $"整理方式 · {modeLabel}",
            $"文件总数 · {files.Count:N0} 个",
            $"待移动 · {moves.Count:N0} 个",
            $"生成文件夹 · {groups.Count} 个",
        };
        if (!preview) lines.Add($"已移动 · {moved:N0} 个" + (failed > 0 ? $"（失败 {failed} 个）" : ""));
        lines.Add($"模式 · {(preview ? "预览（未移动文件）" : "已执行")}");
        lines.Add($"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒");

        var sb = new StringBuilder();
        sb.Append("<div class=\"report-table-wrap\"><table class=\"report-table\"><colgroup><col style=\"width:160px\"><col style=\"width:90px\"><col></colgroup><thead><tr><th>目标文件夹</th><th>文件数</th><th>示例</th></tr></thead><tbody>");
        foreach (var g in groups.Take(30))
        {
            var sample = string.Join("、", g.Take(3).Select(p => Path.GetFileName(p.Source)));
            sb.Append($"<tr><td class=\"nowrap\">{Escape(g.Key)}</td><td class=\"nowrap\">{g.Count():N0}</td><td class=\"report-text\">{Escape(sample)}</td></tr>");
        }
        sb.Append("</tbody></table></div>");
        if (preview)
            sb.Append("<p class=\"report-note\">当前为预览模式，没有移动任何文件。确认无误后关闭「先预览再执行」重新运行即可整理。</p>");
        else
            sb.Append($"<div class=\"report-actions\"><button class=\"btn btn-ghost btn-sm\" type=\"button\" data-open-path=\"{Escape(source)}\"><svg class=\"icon\"><use href=\"#i-folder\"></use></svg>打开文件目录</button></div>");
        var title = preview ? $"预览：{moves.Count} 个文件待整理" : $"已整理 {moved} 个文件";
        return Task.FromResult(new ToolResult(title, lines, sb.ToString()));
    }
}
