using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using WeChatTools.Services.WeChat;

namespace WeChatTools.Services;

public sealed record ToolLogEntry(string Time, string Level, string Text);

public sealed record ToolResult(string Title, IReadOnlyList<string> Lines, string? Html = null);

public sealed record ToolJobEvent(
    string Type,
    string? Time = null,
    string? Level = null,
    string? Text = null,
    int? Value = null,
    string? Status = null,
    string? Message = null,
    string? Title = null,
    IReadOnlyList<string>? Lines = null,
    string? Html = null,
    long? At = null);

public sealed class ToolJob
{
    private readonly List<ToolJobEvent> _events = [];
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, string> _media = new();

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string ToolId { get; }
    public string Status { get; private set; } = "running";
    public int Progress { get; private set; }
    public ToolResult? Result { get; private set; }
    public string? Error { get; private set; }
    public DateTime StartedAt { get; } = DateTime.Now;
    public CancellationTokenSource Cts { get; } = new();

    public ToolJob(string toolId) => ToolId = toolId;

    public void Log(string text) => Log(text, "info");

    public void Log(string text, string level)
    {
        Emit(new ToolJobEvent("log", Time: DateTime.Now.ToString("HH:mm:ss"), Level: level, Text: text));
    }

    public void SetProgress(int value)
    {
        Progress = Math.Clamp(value, 0, 100);
        Emit(new ToolJobEvent("progress", Value: Progress));
    }

    public void Complete(ToolResult result)
    {
        Result = result;
        Status = "done";
        Emit(new ToolJobEvent("result", Title: result.Title, Lines: result.Lines, Html: result.Html));
        Emit(new ToolJobEvent("status", Status: "done"));
    }

    public void Fail(string error)
    {
        Error = error;
        Status = "error";
        Emit(new ToolJobEvent("status", Status: "error", Message: error));
    }

    public void Cancel()
    {
        Status = "cancelled";
        Emit(new ToolJobEvent("status", Status: "cancelled", Message: "已停止"));
    }

    public void Emit(ToolJobEvent ev)
    {
        lock (_gate) { _events.Add(ev); }
        _signal.Release();
    }

    public void InitLive(string title, string subtitle)
        => Emit(new ToolJobEvent("live-init", Title: title, Text: subtitle));

    public void EmitItem(string title, string html, int count)
        => Emit(new ToolJobEvent("item", Title: title, Html: html, Value: count, At: DateTimeOffset.Now.ToUnixTimeMilliseconds()));

    public string? RegisterMedia(string fullPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath)) return null;
            var ext = Path.GetExtension(fullPath).ToLowerInvariant();
            var token = Guid.NewGuid().ToString("N") + ext;
            _media[token] = fullPath;
            return $"/api/tools/jobs/{Id}/media/{token}";
        }
        catch
        {
            return null;
        }
    }

    public bool TryGetMedia(string token, out string path) => _media.TryGetValue(token, out path!);

    public IReadOnlyList<ToolJobEvent> SnapshotEvents()
    {
        lock (_gate) { return _events.ToList(); }
    }

    public async IAsyncEnumerable<ToolJobEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var cursor = 0;
        while (true)
        {
            ToolJobEvent? next = null;
            lock (_gate)
            {
                if (cursor < _events.Count) next = _events[cursor++];
            }

            if (next is not null)
            {
                yield return next;
                if (next.Type == "status" && next.Status is "done" or "error" or "cancelled")
                    yield break;
                continue;
            }

            await _signal.WaitAsync(ct);
        }
    }
}

public sealed class ToolJobManager
{
    private readonly ConcurrentDictionary<string, ToolJob> _jobs = new();
    private readonly ConcurrentDictionary<string, string> _latestByTool = new(StringComparer.OrdinalIgnoreCase);

    public ToolJob Start(string toolId, Dictionary<string, string> fields)
    {
        var job = new ToolJob(toolId);
        _jobs[job.Id] = job;
        _latestByTool[toolId] = job.Id;
        _ = Task.Run(() => ExecuteAsync(job, fields));
        TrimOldJobs();
        return job;
    }

    public bool TryGet(string id, out ToolJob job) => _jobs.TryGetValue(id, out job!);

    public bool AnyRunning() => _jobs.Values.Any(job => job.Status == "running");

    public ToolJob? GetLatestForTool(string toolId)
    {
        if (!_latestByTool.TryGetValue(toolId, out var id)) return null;
        return _jobs.TryGetValue(id, out var job) ? job : null;
    }

    public bool Cancel(string id)
    {
        if (!_jobs.TryGetValue(id, out var job)) return false;
        try { job.Cts.Cancel(); } catch { /* already disposed */ }
        return true;
    }

    private static async Task ExecuteAsync(ToolJob job, Dictionary<string, string> fields)
    {
        try
        {
            var result = await ChatTools.RunAsync(job.ToolId, fields, job, job.Cts.Token);
            job.Complete(result);
        }
        catch (OperationCanceledException)
        {
            job.Cancel();
        }
        catch (Exception ex)
        {
            job.Log(ex.Message, "error");
            job.Fail(ex.Message);
        }
    }

    private void TrimOldJobs()
    {
        if (_jobs.Count <= 80) return;
        var keep = new HashSet<string>(_latestByTool.Values, StringComparer.Ordinal);
        foreach (var pair in _jobs.OrderBy(p => p.Value.StartedAt).Take(_jobs.Count - 60))
        {
            if (pair.Value.Status != "running" && !keep.Contains(pair.Key)) _jobs.TryRemove(pair.Key, out _);
        }
    }

    public static readonly JsonSerializerOptions EventJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
