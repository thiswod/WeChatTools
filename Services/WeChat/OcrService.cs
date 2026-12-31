using System.Text;
using System.Text.RegularExpressions;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace WeChatTools.Services.WeChat;

/// <summary>
/// 用 Windows 自带的 OCR（Windows.Media.Ocr）识别图片与表情里的文字，
/// 结果用于 AI 阅读版 Markdown 的图片说明（可选功能，系统没有中文 OCR 语言包时自动跳过）。
/// </summary>
public static class OcrService
{
    private static readonly object Gate = new();
    private static bool _initialized;
    private static OcrEngine? _engine;

    private static OcrEngine? Engine
    {
        get
        {
            lock (Gate)
            {
                if (_initialized) return _engine;
                _initialized = true;
                try
                {
                    _engine = OcrEngine.TryCreateFromLanguage(new Language("zh-Hans-CN"))
                        ?? OcrEngine.TryCreateFromUserProfileLanguages();
                }
                catch
                {
                    _engine = null;
                }
                return _engine;
            }
        }
    }

    public static bool IsAvailable => Engine is not null;

    public static string? Recognize(string path)
    {
        var engine = Engine;
        if (engine is null || !File.Exists(path)) return null;
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0) return null;
            return RecognizeAsync(engine, bytes).GetAwaiter().GetResult();
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> RecognizeAsync(OcrEngine engine, byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var bitmap = await decoder.GetSoftwareBitmapAsync();
        var result = await engine.RecognizeAsync(bitmap);
        return Normalize(result.Text);
    }

    private static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
            }
            else
            {
                sb.Append(ch);
            }
        }
        var s = sb.ToString().Trim();
        s = Regex.Replace(s, @"(?<=[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff])\s+(?=[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff])", "");
        if (s.Length < 2) return "";
        if (s.Length > 60) s = s[..60] + "…";
        return s;
    }
}
