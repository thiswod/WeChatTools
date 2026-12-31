using System.Globalization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WeChatTools.Models;
using WeChatTools.Services;

namespace WeChatTools.Pages
{
    public class IndexModel : PageModel
    {
        public WeChatStatus Status { get; private set; } = WeChatStatus.Unknown;
        public string Greeting { get; private set; } = "你好";
        public string Today { get; private set; } = string.Empty;

        public void OnGet()
        {
            Status = WeChatDetector.Detect();
            var hour = DateTime.Now.Hour;
            Greeting = hour switch
            {
                < 6 => "夜深了",
                < 9 => "早上好",
                < 12 => "上午好",
                < 14 => "中午好",
                < 18 => "下午好",
                _ => "晚上好",
            };
            Today = DateTime.Now.ToString("M月d日 dddd", new CultureInfo("zh-CN"));
        }
    }
}
