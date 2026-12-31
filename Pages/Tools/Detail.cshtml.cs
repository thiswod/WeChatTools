using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WeChatTools.Models;
using WeChatTools.Services;

namespace WeChatTools.Pages.Tools
{
    public class DetailModel : PageModel
    {
        public ToolDefinition? Tool { get; private set; }
        public ToolCategory? Category { get; private set; }
        public WeChatStatus Status { get; private set; } = WeChatStatus.Unknown;
        public bool Implemented { get; private set; }
        public string DemoJson { get; private set; } = "{}";

        public IActionResult OnGet([FromRoute] string id)
        {
            Tool = ToolCatalog.GetTool(id);
            if (Tool is null)
                return NotFound();

            Category = ToolCatalog.GetCategory(Tool.CategoryId);
            Status = WeChatDetector.Detect();
            Implemented = ToolCatalog.IsImplemented(Tool.Id);

            var jsonOptions = new JsonSerializerOptions
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            };
            DemoJson = JsonSerializer.Serialize(new
            {
                ActionLabel = Tool.ActionLabel,
                Logs = Tool.DemoLogs,
                ResultTitle = Tool.DemoResultTitle,
                ResultLines = Tool.DemoResultLines
            }, jsonOptions);
            return Page();
        }
    }
}
