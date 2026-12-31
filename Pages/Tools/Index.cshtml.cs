using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WeChatTools.Services;

namespace WeChatTools.Pages.Tools
{
    public class IndexModel : PageModel
    {
        public string? Category { get; private set; }

        public void OnGet([FromQuery] string? category)
        {
            Category = ToolCatalog.GetCategory(category)?.Id;
        }
    }
}
