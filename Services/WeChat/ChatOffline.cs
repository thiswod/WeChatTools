using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace WeChatTools.Services.WeChat;

public sealed record OfflineImportMeta(
    string Name,
    string Kind,
    string SourcePath,
    string ImportedAt,
    string Wxid,
    int Conversations,
    long Messages,
    long FirstTimestamp,
    long LastTimestamp);

public static partial class ChatStore
{
    private static readonly JsonSerializerOptions OfflineJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions OfflineMetaJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
    };

    public static string OfflineRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WeChatTools", "offline");

    public static string SaveOfflineSnapshot(string name, ChatSnapshot snapshot, OfflineImportMeta meta)
    {
        var safeName = SanitizeFileName(name);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "import_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var dir = Path.Combine(OfflineRoot, safeName);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "snapshot.json"), JsonSerializer.Serialize(snapshot, OfflineJsonOptions), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "meta.json"), JsonSerializer.Serialize(meta with { Name = safeName }, OfflineMetaJsonOptions), new UTF8Encoding(false));
        return dir;
    }

    public static List<OfflineImportMeta> ListOfflineImports()
    {
        var list = new List<OfflineImportMeta>();
        if (!Directory.Exists(OfflineRoot)) return list;
        foreach (var dir in Directory.EnumerateDirectories(OfflineRoot))
        {
            if (!File.Exists(Path.Combine(dir, "snapshot.json"))) continue;
            try
            {
                var metaPath = Path.Combine(dir, "meta.json");
                if (File.Exists(metaPath))
                {
                    var meta = JsonSerializer.Deserialize<OfflineImportMeta>(File.ReadAllText(metaPath), OfflineMetaJsonOptions);
                    if (meta is not null)
                    {
                        list.Add(meta);
                        continue;
                    }
                }
                list.Add(new OfflineImportMeta(Path.GetFileName(dir), "unknown", "", File.GetLastWriteTime(dir).ToString("yyyy-MM-dd HH:mm:ss"), "", 0, 0, 0, 0));
            }
            catch
            {
                // Skip unreadable offline entries.
            }
        }
        return list.OrderByDescending(m => m.ImportedAt, StringComparer.Ordinal).ToList();
    }

    public static ChatSnapshot LoadOfflineSnapshot(string? name, Action<string>? log = null)
    {
        string dir;
        if (string.IsNullOrWhiteSpace(name))
        {
            var latest = ListOfflineImports().FirstOrDefault();
            if (latest is null)
                throw new InvalidOperationException("还没有导入离线聊天记录，请先使用「聊天记录导入」工具导入。");
            dir = Path.Combine(OfflineRoot, latest.Name);
            log?.Invoke($"使用最近一次导入的离线数据：{latest.Name}");
        }
        else
        {
            var trimmed = name.Trim();
            dir = Path.Combine(OfflineRoot, SanitizeFileName(trimmed));
            if (!Directory.Exists(dir))
            {
                var match = ListOfflineImports().FirstOrDefault(m => m.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                    throw new InvalidOperationException($"找不到离线数据「{trimmed}」，请在「聊天记录导入」的结果中查看已导入的名称，或留空使用最近一次导入。");
                dir = Path.Combine(OfflineRoot, match.Name);
            }
        }
        var snapshotPath = Path.Combine(dir, "snapshot.json");
        if (!File.Exists(snapshotPath)) throw new InvalidOperationException("离线数据文件已损坏或缺失，请重新导入。");
        log?.Invoke($"正在读取离线数据：{Path.GetFileName(dir)} …");
        return JsonSerializer.Deserialize<ChatSnapshot>(File.ReadAllText(snapshotPath), OfflineJsonOptions)
            ?? throw new InvalidOperationException("离线数据读取失败，请重新导入。");
    }
}
