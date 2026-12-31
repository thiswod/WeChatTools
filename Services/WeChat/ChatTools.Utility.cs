using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WeChatTools.Services.WeChat;

public static partial class ChatTools
{
    // ───────────────────────── 时间戳转换 ─────────────────────────

    private static Task<ToolResult> RunTimestampAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var raw = fields.GetValueOrDefault("value", "").Trim();
        var unit = fields.GetValueOrDefault("unit", "s");
        if (raw.Length == 0) throw new InvalidOperationException("请输入时间戳或日期时间。");
        job.Log("正在识别输入格式…");

        long seconds;
        string sourceType;
        var digits = raw.StartsWith('-') ? raw[1..] : raw;
        if (digits.Length > 0 && digits.All(char.IsDigit) && long.TryParse(raw, out var number))
        {
            if (unit == "ms" || digits.Length >= 13)
            {
                seconds = number / 1000;
                sourceType = "Unix 时间戳（毫秒）";
            }
            else
            {
                seconds = number;
                sourceType = "Unix 时间戳（秒）";
            }
        }
        else
        {
            if (!DateTime.TryParse(raw, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var dt) &&
                !DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out dt))
                throw new InvalidOperationException("无法识别输入，请输入 10/13 位时间戳或日期时间（如 2026-12-28 17:20:00）。");
            seconds = new DateTimeOffset(dt).ToUnixTimeSeconds();
            sourceType = "日期时间";
        }
        job.Log($"识别为{sourceType}");
        if (seconds < -62135596800 || seconds > 253402300799)
            throw new InvalidOperationException("时间超出可转换范围。");
        job.Log("正在转换…");

        var local = DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime();
        var utc = DateTimeOffset.FromUnixTimeSeconds(seconds).ToUniversalTime();
        var diff = DateTimeOffset.UtcNow - local;
        string relative;
        if (Math.Abs(diff.TotalSeconds) < 60) relative = "刚刚";
        else if (Math.Abs(diff.TotalMinutes) < 60) relative = diff.TotalMinutes >= 0 ? $"{Math.Floor(diff.TotalMinutes)} 分钟前" : $"{Math.Floor(-diff.TotalMinutes)} 分钟后";
        else if (Math.Abs(diff.TotalHours) < 24) relative = diff.TotalHours >= 0 ? $"{Math.Floor(diff.TotalHours)} 小时前" : $"{Math.Floor(-diff.TotalHours)} 小时后";
        else if (Math.Abs(diff.TotalDays) < 30) relative = diff.TotalDays >= 0 ? $"{Math.Floor(diff.TotalDays)} 天前" : $"{Math.Floor(-diff.TotalDays)} 天后";
        else relative = local.ToString("yyyy-MM-dd");

        var rows = new List<(string Key, string Value)>
        {
            ("输入类型", sourceType),
            ("时间戳（秒）", seconds.ToString()),
            ("时间戳（毫秒）", (seconds * 1000).ToString()),
            ("本地时间", $"{local:yyyy-MM-dd HH:mm:ss}（{WeekdayName(local.DayOfWeek)}）"),
            ("UTC 时间", $"{utc:yyyy-MM-dd HH:mm:ss}"),
            ("ISO 8601", local.ToString("yyyy-MM-ddTHH:mm:sszzz")),
            ("相对时间", relative),
        };
        var lines = rows.Select(r => $"{r.Key} · {r.Value}").ToList();
        job.Log("转换完成", "ok");
        return Task.FromResult(new ToolResult("转换完成", lines, BuildKeyValueTable(rows)));
    }

    private static string WeekdayName(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "星期一",
        DayOfWeek.Tuesday => "星期二",
        DayOfWeek.Wednesday => "星期三",
        DayOfWeek.Thursday => "星期四",
        DayOfWeek.Friday => "星期五",
        DayOfWeek.Saturday => "星期六",
        _ => "星期日",
    };

    private static string BuildKeyValueTable(IEnumerable<(string Key, string Value)> rows)
    {
        var sb = new StringBuilder();
        sb.Append("<div class=\"report-table-wrap\"><table class=\"report-table\"><colgroup><col style=\"width:180px\"><col></colgroup><tbody>");
        foreach (var (key, value) in rows)
        {
            sb.Append("<tr>");
            sb.Append($"<td class=\"nowrap\">{Escape(key)}</td>");
            sb.Append($"<td class=\"report-text\">{Escape(value)}</td>");
            sb.Append("</tr>");
        }
        sb.Append("</tbody></table></div>");
        return sb.ToString();
    }

    // ───────────────────────── 链接转换 ─────────────────────────

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return result;
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            var key = idx >= 0 ? pair[..idx] : pair;
            var value = idx >= 0 ? pair[(idx + 1)..] : "";
            try
            {
                key = Uri.UnescapeDataString(key.Replace("+", " "));
                value = Uri.UnescapeDataString(value.Replace("+", " "));
            }
            catch
            {
                // Keep the raw text when percent-encoding is malformed.
            }
            if (key.Length > 0) result[key] = value;
        }
        return result;
    }

    private static bool LooksLikeMiniappPath(string value)
    {
        if (value.Contains("://") || value.StartsWith('/')) return false;
        return Regex.IsMatch(value, @"^(pages|package[A-Za-z0-9]*|subpackages)/", RegexOptions.IgnoreCase);
    }

    private static Task<ToolResult> RunLinkConvertAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var source = fields.GetValueOrDefault("source", "").Trim();
        var target = fields.GetValueOrDefault("target", "url");
        if (source.Length == 0) throw new InvalidOperationException("请粘贴要转换的链接。");
        job.Log("正在解析链接…");

        var details = new List<string>();
        string type;
        var normalized = source;
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? appId = null, miniPath = null, miniQuery = null, envVersion = null, ticket = null, shortName = null, shortPage = null, shortToken = null;

        if (source.StartsWith("weixin://", StringComparison.OrdinalIgnoreCase))
        {
            var rest = source["weixin://".Length..];
            var qIndex = rest.IndexOf('?');
            var pathPart = qIndex >= 0 ? rest[..qIndex] : rest;
            var queryPart = qIndex >= 0 ? rest[(qIndex + 1)..] : "";
            query = ParseQueryString(queryPart);
            if (pathPart.StartsWith("dl/business", StringComparison.OrdinalIgnoreCase) && query.TryGetValue("appid", out var qAppId))
            {
                type = "小程序明文 URL Scheme";
                appId = qAppId;
                miniPath = query.GetValueOrDefault("path");
                miniQuery = query.GetValueOrDefault("query");
                envVersion = query.GetValueOrDefault("env_version");
                details.Add($"appid · {appId}");
                if (!string.IsNullOrEmpty(miniPath)) details.Add($"path · {miniPath}");
                if (!string.IsNullOrEmpty(miniQuery)) details.Add($"query · {miniQuery}");
                if (!string.IsNullOrEmpty(envVersion)) details.Add($"env_version · {envVersion}");
                var canonical = $"weixin://dl/business/?appid={Uri.EscapeDataString(appId ?? "")}";
                if (!string.IsNullOrEmpty(miniPath)) canonical += $"&path={Uri.EscapeDataString(miniPath)}";
                if (!string.IsNullOrEmpty(miniQuery)) canonical += $"&query={Uri.EscapeDataString(miniQuery)}";
                if (!string.IsNullOrEmpty(envVersion)) canonical += $"&env_version={Uri.EscapeDataString(envVersion)}";
                normalized = canonical;
            }
            else if (pathPart.StartsWith("dl/business", StringComparison.OrdinalIgnoreCase) && query.TryGetValue("t", out var qTicket))
            {
                type = "小程序加密 URL Scheme";
                ticket = qTicket;
                details.Add($"ticket · {ticket}");
                if (query.TryGetValue("cq", out var cq)) details.Add($"cq · {cq}");
            }
            else
            {
                type = "微信内部链接（weixin://）";
                details.Add($"路径 · {pathPart}");
                foreach (var (k, v) in query) details.Add($"参数 {k} · {v}");
            }
        }
        else if (source.StartsWith("#小程序://", StringComparison.OrdinalIgnoreCase))
        {
            type = "小程序 Short Link";
            var body = source["#小程序://".Length..];
            var parts = body.Split('/', StringSplitOptions.RemoveEmptyEntries);
            shortName = parts.Length > 0 ? parts[0] : "";
            shortPage = parts.Length > 1 ? parts[1] : "";
            shortToken = parts.Length > 2 ? parts[2] : "";
            details.Add($"小程序 · {shortName}");
            if (shortPage.Length > 0) details.Add($"页面 · {shortPage}");
            if (shortToken.Length > 0) details.Add($"短链码 · {shortToken}");
        }
        else if (source.Contains("wxaurl.cn", StringComparison.OrdinalIgnoreCase) || source.Contains("wxmpurl.cn", StringComparison.OrdinalIgnoreCase))
        {
            type = "小程序 URL Link（加密短链）";
            var url = source.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? source : "https://" + source;
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                query = ParseQueryString(uri.Query.TrimStart('?'));
                ticket = uri.AbsolutePath.Trim('/');
                details.Add($"ticket · {ticket}");
                details.Add($"域名 · {uri.Host}");
                if (query.TryGetValue("cq", out var cq)) details.Add($"cq · {cq}");
                normalized = uri.ToString();
            }
        }
        else if (source.StartsWith("wxp://", StringComparison.OrdinalIgnoreCase))
        {
            type = "微信支付码（wxp://）";
            details.Add("说明 · 微信个人收款码，仅微信内可识别");
        }
        else if (source.Contains("weixin.qq.com", StringComparison.OrdinalIgnoreCase) || source.Contains("wechat.com", StringComparison.OrdinalIgnoreCase))
        {
            type = "微信官方链接";
            var url = source.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? source : "https://" + source;
            normalized = url;
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                query = ParseQueryString(uri.Query.TrimStart('?'));
                foreach (var (k, v) in query) details.Add($"参数 {k} · {v}");
            }
        }
        else if (LooksLikeMiniappPath(source))
        {
            type = "小程序页面路径";
            var idx = source.IndexOf('?');
            miniPath = (idx >= 0 ? source[..idx] : source).TrimStart('/');
            miniQuery = idx >= 0 ? source[(idx + 1)..] : "";
            details.Add($"path · {miniPath}");
            if (miniQuery.Length > 0) details.Add($"query · {miniQuery}");
        }
        else if (Uri.TryCreate(source, UriKind.Absolute, out var plainUri))
        {
            type = "普通 URL";
            normalized = plainUri.ToString();
            query = ParseQueryString(plainUri.Query.TrimStart('?'));
            foreach (var (k, v) in query) details.Add($"参数 {k} · {v}");
            if (query.TryGetValue("appid", out var qAppId) && query.TryGetValue("path", out var qPath))
            {
                appId = qAppId;
                miniPath = qPath;
                miniQuery = query.GetValueOrDefault("query");
            }
        }
        else
        {
            throw new InvalidOperationException("无法识别链接格式，请粘贴 weixin:// 链接、wxaurl.cn 短链、小程序路径或普通 URL。");
        }

        job.Log($"识别为{type}");
        job.Log("正在转换…");

        string result;
        var notes = new List<string>();
        switch (target)
        {
            case "miniapp":
                if (!string.IsNullOrEmpty(miniPath))
                {
                    result = string.IsNullOrEmpty(miniQuery) ? miniPath : $"{miniPath}?{miniQuery}";
                }
                else if (shortName is not null)
                {
                    result = string.Join(" / ", new[] { shortName, shortPage, shortToken }.Where(s => !string.IsNullOrEmpty(s)));
                }
                else if (ticket is not null)
                {
                    result = source;
                    notes.Add("加密 Scheme / URL Link 无法离线还原小程序路径，需要在微信内打开或由微信服务端接口解析");
                }
                else
                {
                    result = normalized;
                }
                break;
            case "qr":
                result = normalized;
                break;
            default:
                result = normalized;
                if (source.StartsWith("weixin://", StringComparison.OrdinalIgnoreCase))
                    notes.Add("weixin:// 是微信内部 Scheme，没有公开的 https 形式；可在微信内打开或生成二维码");
                if (source.StartsWith("#小程序://", StringComparison.OrdinalIgnoreCase))
                    notes.Add("#小程序:// 是微信内专用短链，只能在微信中打开");
                break;
        }

        var qrFile = (string?)null;
        byte[]? qrPng = null;
        if (target == "qr")
        {
            job.Log("正在生成二维码…");
            qrPng = QrCodeHelper.EncodePng(result);
            var dir = ResolveOutputDir("", "qr");
            Directory.CreateDirectory(dir);
            qrFile = Path.Combine(dir, $"link_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            File.WriteAllBytes(qrFile, qrPng);
        }

        job.Log("转换完成", "ok");
        var lines = new List<string>
        {
            $"原始类型 · {type}",
            $"目标格式 · {TargetLabel(target)}",
            $"转换结果 · {result}",
        };
        lines.AddRange(details);
        lines.AddRange(notes);
        if (qrFile is not null) lines.Add($"二维码文件 · {qrFile}");

        var sb = new StringBuilder();
        sb.Append(BuildKeyValueTable(new[]
        {
            ("原始类型", type),
            ("目标格式", TargetLabel(target)),
            ("转换结果", result),
        }));
        if (details.Count > 0)
            sb.Append(BuildKeyValueTable(details.Select(d => SplitDetail(d))));
        if (notes.Count > 0)
            sb.Append($"<p class=\"report-note\">{Escape(string.Join("；", notes))}</p>");
        if (qrPng is not null)
        {
            sb.Append($"<div style=\"margin:12px 0\"><img src=\"data:image/png;base64,{Convert.ToBase64String(qrPng)}\" alt=\"二维码\" style=\"width:220px;height:220px;border-radius:10px;background:#fff;padding:8px\"></div>");
            sb.Append($"<div class=\"report-actions\"><button class=\"btn btn-ghost btn-sm\" type=\"button\" data-open-path=\"{Escape(Path.GetDirectoryName(qrFile)! )}\"><svg class=\"icon\"><use href=\"#i-folder\"></use></svg>打开二维码目录</button></div>");
        }
        return Task.FromResult(new ToolResult("转换完成", lines, sb.ToString()));
    }

    private static (string Key, string Value) SplitDetail(string detail)
    {
        var idx = detail.IndexOf(" · ", StringComparison.Ordinal);
        return idx > 0 ? (detail[..idx], detail[(idx + 3)..]) : (detail, "");
    }

    private static string TargetLabel(string target) => target switch
    {
        "miniapp" => "小程序路径",
        "qr" => "二维码内容",
        _ => "普通 URL",
    };

    // ───────────────────────── 二维码工具 ─────────────────────────

    private static string ClassifyQrContent(string text)
    {
        if (text.StartsWith("wxp://", StringComparison.OrdinalIgnoreCase)) return "微信个人码";
        if (text.Contains("weixin.qq.com/g/", StringComparison.OrdinalIgnoreCase)) return "微信群二维码";
        if (text.StartsWith("weixin://", StringComparison.OrdinalIgnoreCase)) return "微信内部链接";
        if (text.StartsWith("#小程序://", StringComparison.OrdinalIgnoreCase)) return "小程序短链";
        if (text.Contains("wxaurl.cn", StringComparison.OrdinalIgnoreCase) || text.Contains("wxmpurl.cn", StringComparison.OrdinalIgnoreCase)) return "小程序 URL Link";
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "普通链接";
        return "文本";
    }

    private static Task<ToolResult> RunQrToolAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var mode = fields.GetValueOrDefault("mode", "decode");
        var content = fields.GetValueOrDefault("content", "").Trim();
        if (content.Length == 0)
            throw new InvalidOperationException(mode == "decode" ? "请填写二维码图片路径。" : "请输入要生成二维码的文本或链接。");
        var sw = Stopwatch.StartNew();

        if (mode == "decode")
        {
            job.Log("正在读取二维码图片…");
            var path = content.Trim('"');
            if (!File.Exists(path)) throw new InvalidOperationException($"图片不存在：{path}");
            job.Log("正在识别二维码内容…");
            var text = QrCodeHelper.Decode(path);
            if (string.IsNullOrEmpty(text)) throw new InvalidOperationException("未能识别出二维码内容，请确认图片清晰且包含二维码。");
            var kind = ClassifyQrContent(text);
            var preview = text.Length > 48 ? text[..48] + "…" : text;
            job.Log($"解析成功：{preview}（{kind}）", "ok");
            var lines = new List<string>
            {
                $"二维码类型 · {kind}",
                $"内容长度 · {text.Length} 个字符",
                $"二维码内容 · {text}",
                $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒",
            };
            var sb = new StringBuilder();
            sb.Append(BuildKeyValueTable(new[]
            {
                ("二维码类型", kind),
                ("内容长度", $"{text.Length} 个字符"),
            }));
            sb.Append($"<div class=\"report-code\" style=\"margin-top:10px;word-break:break-all;white-space:pre-wrap;background:rgba(15,23,42,.05);border-radius:10px;padding:12px;font-family:Consolas,monospace\">{Escape(text)}</div>");
            if (text.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                sb.Append($"<div class=\"report-actions\"><a class=\"btn btn-ghost btn-sm\" href=\"{Escape(text)}\" target=\"_blank\" rel=\"noopener\">在浏览器打开</a></div>");
            return Task.FromResult(new ToolResult("解析成功", lines, sb.ToString()));
        }

        job.Log("正在生成二维码…");
        var png = QrCodeHelper.EncodePng(content);
        var dir = ResolveOutputDir(fields.GetValueOrDefault("target", ""), "qr");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"qr_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        File.WriteAllBytes(file, png);
        job.Log($"二维码已生成：{file}", "ok");
        var lines2 = new List<string>
        {
            $"内容长度 · {content.Length} 个字符",
            $"图片尺寸 · 320 × 320",
            $"二维码文件 · {file}",
            $"耗时 · {sw.Elapsed.TotalSeconds:F1} 秒",
        };
        var sb2 = new StringBuilder();
        sb2.Append($"<div style=\"margin:4px 0 12px\"><img src=\"data:image/png;base64,{Convert.ToBase64String(png)}\" alt=\"二维码\" style=\"width:220px;height:220px;border-radius:10px;background:#fff;padding:8px\"></div>");
        sb2.Append($"<div class=\"report-actions\"><button class=\"btn btn-ghost btn-sm\" type=\"button\" data-open-path=\"{Escape(dir)}\"><svg class=\"icon\"><use href=\"#i-folder\"></use></svg>打开输出目录</button></div>");
        return Task.FromResult(new ToolResult("二维码已生成", lines2, sb2.ToString()));
    }
}
