using Microsoft.AspNetCore.Mvc.RazorPages;
using WeChatTools.Models;
using WeChatTools.Services;

namespace WeChatTools.Pages
{
    public class SettingsModel : PageModel
    {
        public WeChatStatus Status { get; private set; } = WeChatStatus.Unknown;

        public void OnGet()
        {
            Status = WeChatDetector.Detect();
        }
    }
}
