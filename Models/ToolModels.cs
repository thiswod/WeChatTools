namespace WeChatTools.Models;

public sealed record ToolCategory(
    string Id,
    string Name,
    string Description,
    string Accent,
    string Icon);

public sealed record ToolField(
    string Key,
    string Label,
    string Type,
    string? Default = null,
    string? Placeholder = null,
    string? Help = null,
    string[]? Options = null,
    int Min = 1,
    int Max = 10,
    string? ShowWhen = null);

public sealed record ToolDefinition(
    string Id,
    string Name,
    string Summary,
    string Description,
    string CategoryId,
    string Icon,
    string[] Tags,
    bool Hot,
    bool Featured,
    bool RequiresClose,
    string Version,
    string ActionLabel,
    string[] Steps,
    string[] Notes,
    ToolField[] Fields,
    string[] DemoLogs,
    string DemoResultTitle,
    string[] DemoResultLines);

public sealed record ClientTool(
    string Id,
    string Name,
    string Summary,
    string Category,
    string CategoryName,
    string Accent,
    string Icon,
    bool Hot,
    string[] Tags);

public sealed record WeChatStatus(
    bool Installed,
    bool Running,
    string? Edition,
    string? Version,
    string? InstallPath,
    int ProcessCount,
    string? DataPath,
    string DetectedAt)
{
    public static WeChatStatus Unknown { get; } = new(false, false, null, null, null, 0, null, "");
}
