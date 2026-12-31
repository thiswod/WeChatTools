using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using WeChatTools.Services;
using WeChatTools.Services.WeChat;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorPages();
builder.Services.AddSingleton<ToolJobManager>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
}

app.UseRouting();

app.MapStaticAssets();
app.MapRazorPages()
   .WithStaticAssets();

app.MapGet("/api/wechat/status", (bool? refresh) => Results.Json(WeChatDetector.Detect(refresh == true)));

app.MapPost("/api/tools/{toolId}/run", (string toolId, Dictionary<string, string>? fields, ToolJobManager jobs) =>
{
    if (!ToolCatalog.IsImplemented(toolId))
        return Results.Json(new { error = "该工具尚未接入真实功能。" }, statusCode: 400);
    var job = jobs.Start(toolId, fields ?? new Dictionary<string, string>());
    return Results.Json(new { jobId = job.Id });
});

app.MapGet("/api/tools/jobs/{jobId}", (string jobId, ToolJobManager jobs) =>
{
    if (!jobs.TryGet(jobId, out var job)) return Results.NotFound();
    return Results.Json(new
    {
        status = job.Status,
        progress = job.Progress,
        logs = job.SnapshotEvents().Where(e => e.Type == "log").Select(e => new { time = e.Time, level = e.Level, text = e.Text }),
        events = job.SnapshotEvents().Where(e => e.Type is "live-init" or "item").Select(e => new { type = e.Type, title = e.Title, text = e.Text, html = e.Html, value = e.Value, at = e.At }),
        result = job.Result is null ? null : new { title = job.Result.Title, lines = job.Result.Lines, html = job.Result.Html },
        error = job.Error,
    }, ToolJobManager.EventJsonOptions);
});

app.MapGet("/api/tools/jobs/{jobId}/media/{token}", (string jobId, string token, ToolJobManager jobs) =>
{
    if (!jobs.TryGet(jobId, out var job) || !job.TryGetMedia(token, out var path) || !File.Exists(path))
        return Results.NotFound();
    var type = Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".mp4" => "video/mp4",
        ".wav" => "audio/wav",
        ".silk" => "application/octet-stream",
        _ => "application/octet-stream",
    };
    return Results.File(path, type, enableRangeProcessing: true);
});

app.MapGet("/api/recall/history", (string? target, int? offset, int? limit, string? q) =>
{
    try
    {
        var dir = string.IsNullOrWhiteSpace(target)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "WeChatTools", "recall")
            : target.Trim();
        var skip = Math.Max(0, offset ?? 0);
        var pageSize = Math.Clamp(limit ?? 10, 1, 50);
        var (total, cards) = ChatTools.GetRecallHistoryPage(dir, skip, pageSize, q);
        return Results.Json(new { ok = true, total, offset = skip, limit = pageSize, cards }, ToolJobManager.EventJsonOptions);
    }
    catch (Exception ex)
    {
        return Results.Json(new { ok = false, error = ex.Message, total = 0, offset = 0, limit = 10, cards = Array.Empty<string>() }, ToolJobManager.EventJsonOptions);
    }
});

app.MapGet("/api/recall/history/media", (string? target, string? file) =>
{
    if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(file)) return Results.NotFound();
    try
    {
        var root = Path.GetFullPath(target.Trim());
        if (!Directory.Exists(root)) return Results.NotFound();
        var rel = file.Trim().Replace('\\', '/');
        if (rel.StartsWith('/') || Path.IsPathRooted(rel) || rel.Split('/').Any(seg => seg == "..")) return Results.NotFound();
        var full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
        var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) return Results.NotFound();
        if (!File.Exists(full)) return Results.NotFound();
        var type = Path.GetExtension(full).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".mp4" => "video/mp4",
            ".wav" => "audio/wav",
            _ => null,
        };
        if (type is null) return Results.NotFound();
        return Results.File(full, type, enableRangeProcessing: true);
    }
    catch
    {
        return Results.NotFound();
    }
});

app.MapPost("/api/recall/history/delete", (RecallHistoryDeleteRequest request) =>
{
    var dir = string.IsNullOrWhiteSpace(request.Target)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "WeChatTools", "recall")
        : request.Target.Trim();
    var ok = ChatTools.DeleteRecallHistoryLine(dir, request.Line);
    return Results.Json(new { ok });
});

app.MapPost("/api/recall/history/clear", (RecallHistoryClearRequest request) =>
{
    var dir = string.IsNullOrWhiteSpace(request.Target)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "WeChatTools", "recall")
        : request.Target.Trim();
    var ok = ChatTools.ClearRecallHistory(dir);
    return Results.Json(new { ok });
});

app.MapGet("/api/tools/{toolId}/job", (string toolId, ToolJobManager jobs) =>
{
    var job = jobs.GetLatestForTool(toolId);
    if (job is null) return Results.Json(new { jobId = (string?)null });
    return Results.Json(new
    {
        jobId = job.Id,
        status = job.Status,
        progress = job.Progress,
        startedAt = job.StartedAt.ToString("HH:mm:ss"),
    }, ToolJobManager.EventJsonOptions);
});

app.MapGet("/api/tools/jobs/{jobId}/stream", async (string jobId, HttpContext ctx, ToolJobManager jobs) =>
{
    if (!jobs.TryGet(jobId, out var job))
    {
        ctx.Response.StatusCode = 404;
        return;
    }

    ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
    ctx.Response.Headers.CacheControl = "no-cache, no-transform";
    ctx.Response.Headers["X-Accel-Buffering"] = "no";
    ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

    try
    {
        await foreach (var ev in job.ReadEventsAsync(ctx.RequestAborted))
        {
            var json = JsonSerializer.Serialize(ev, ToolJobManager.EventJsonOptions);
            await ctx.Response.WriteAsync($"data: {json}\n\n", ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
        }
    }
    catch (OperationCanceledException)
    {
        // Client disconnected.
    }
});

app.MapPost("/api/tools/jobs/{jobId}/cancel", (string jobId, ToolJobManager jobs) =>
    jobs.Cancel(jobId) ? Results.Json(new { ok = true }) : Results.NotFound());

app.MapGet("/api/chat/conversations", () =>
{
    try
    {
        var account = WeChatDataLocator.FindActiveAccount();
        if (account is null)
            return Results.Json(new { ok = false, error = "未找到微信数据目录", conversations = Array.Empty<object>() });
        var items = ChatStore.GetConversations(account);
        return Results.Json(new
        {
            ok = true,
            conversations = items.Select(c => new
            {
                username = c.Username,
                name = c.DisplayName,
                isGroup = c.IsGroup,
                count = c.MessageCount,
                lastTime = c.LastTimestamp,
            }),
        });
    }
    catch (Exception ex)
    {
        return Results.Json(new { ok = false, error = ex.Message, conversations = Array.Empty<object>() });
    }
});

app.MapGet("/api/cache/usage", () =>
{
    try
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WeChatTools", "cache");
        long bytes = 0;
        var files = 0;
        if (Directory.Exists(root))
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                try { bytes += new FileInfo(file).Length; files++; } catch { /* ignore */ }
            }
        }
        return Results.Json(new { ok = true, bytes, files, path = root });
    }
    catch (Exception ex)
    {
        return Results.Json(new { ok = false, error = ex.Message });
    }
});

app.MapPost("/api/cache/clear", (ToolJobManager jobs) =>
{
    if (jobs.AnyRunning())
        return Results.Json(new { ok = false, error = "有工具正在运行，请先停止后再清理缓存" }, statusCode: 409);
    try
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WeChatTools", "cache");
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        return Results.Json(new { ok = true });
    }
    catch (Exception ex)
    {
        return Results.Json(new { ok = false, error = ex.Message }, statusCode: 500);
    }
});

app.MapPost("/api/system/open", (OpenPathRequest request) =>
{
    if (string.IsNullOrWhiteSpace(request.Path))
        return Results.Json(new { ok = false, error = "路径为空" }, statusCode: 400);
    var path = request.Path.Trim();
    if (!File.Exists(path) && !Directory.Exists(path))
        return Results.Json(new { ok = false, error = "路径不存在" }, statusCode: 404);
    try
    {
        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        return Results.Json(new { ok = true });
    }
    catch (Exception ex)
    {
        return Results.Json(new { ok = false, error = ex.Message }, statusCode: 500);
    }
});

app.MapGet("/api/fs/list", (string? path, string? files) =>
{
    try
    {
        var current = (path ?? "").Trim().Trim('"');
        var showFiles = !string.IsNullOrEmpty(files);
        if (current.Length == 0)
        {
            var drives = DriveInfo.GetDrives()
                .Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Network)
                .Select(d => new { name = d.Name.TrimEnd('\\') + (string.IsNullOrWhiteSpace(d.VolumeLabel) ? "" : $"（{d.VolumeLabel}）"), path = d.RootDirectory.FullName, isDir = true, size = 0L })
                .ToList();
            return Results.Json(new { ok = true, path = "", parent = (string?)null, entries = drives });
        }
        if (File.Exists(current))
        {
            var parentDir = Path.GetDirectoryName(current);
            if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir)) current = parentDir;
        }
        if (!Directory.Exists(current))
            return Results.Json(new { ok = false, error = "目录不存在", path = current, parent = (string?)null, entries = Array.Empty<object>() });
        var dirInfo = new DirectoryInfo(current);
        var entries = new List<object>();
        foreach (var d in dirInfo.GetDirectories()
            .Where(d => (d.Attributes & FileAttributes.System) == 0 && (d.Attributes & FileAttributes.Hidden) == 0)
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            entries.Add(new { name = d.Name, path = d.FullName, isDir = true, size = 0L });
        }
        if (showFiles)
        {
            foreach (var f in dirInfo.GetFiles()
                .Where(f => (f.Attributes & FileAttributes.System) == 0 && (f.Attributes & FileAttributes.Hidden) == 0)
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Take(500))
            {
                entries.Add(new { name = f.Name, path = f.FullName, isDir = false, size = f.Length });
            }
        }
        var parent = Directory.GetParent(current)?.FullName;
        return Results.Json(new { ok = true, path = current, parent, entries });
    }
    catch (Exception ex)
    {
        return Results.Json(new { ok = false, error = ex.Message, path = path ?? "", parent = (string?)null, entries = Array.Empty<object>() });
    }
});

app.MapPost("/api/fs/mkdir", (MkdirRequest request) =>
{
    try
    {
        var parent = (request.Path ?? "").Trim();
        var name = (request.Name ?? "").Trim();
        if (parent.Length == 0 || !Directory.Exists(parent))
            return Results.Json(new { ok = false, error = "当前目录不存在" }, statusCode: 400);
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return Results.Json(new { ok = false, error = "文件夹名称无效" }, statusCode: 400);
        var target = Path.Combine(parent, name);
        Directory.CreateDirectory(target);
        return Results.Json(new { ok = true, path = target });
    }
    catch (Exception ex)
    {
        return Results.Json(new { ok = false, error = ex.Message }, statusCode: 500);
    }
});

app.Run();

public sealed record OpenPathRequest(string? Path);

public sealed record MkdirRequest(string? Path, string? Name);

public sealed record RecallHistoryDeleteRequest(string? Target, int Line);

public sealed record RecallHistoryClearRequest(string? Target);
