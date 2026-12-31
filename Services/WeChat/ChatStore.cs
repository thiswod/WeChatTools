using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using ZstdSharp;

namespace WeChatTools.Services.WeChat;

public static partial class ChatStore
{
    private static readonly object DecryptGate = new();
    private static readonly object ConversationCacheGate = new();
    private static (string Key, DateTime At, List<ConversationInfo> Items)? _conversationCache;

    [GeneratedRegex(@"^(wxid_[0-9A-Za-z]+|[0-9]+@chatroom|filehelper):\n")]
    private static partial Regex GroupPrefixRegex();

    [GeneratedRegex(@"<content>(.*?)</content>", RegexOptions.Singleline)]
    private static partial Regex ContentRegex();

    [GeneratedRegex(@"<replacemsg>(.*?)</replacemsg>", RegexOptions.Singleline)]
    private static partial Regex ReplaceMsgRegex();

    [GeneratedRegex(@"<[^>\n]{1,400}>")]
    private static partial Regex TagRegex();

    private static KeyScanResult ExtractKeys(string dbStorageDir, Action<string>? log)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("读取微信数据库密钥仅支持 Windows。");
        return WeChatKeyService.ExtractKeys(dbStorageDir, log);
    }

    public static string CacheRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WeChatTools", "cache");

    public static string GetCacheDir(string wxid) => Path.Combine(CacheRoot, SanitizeFileName(wxid));

    public static string Md5Hex(string value) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    public static string DisplayName(Dictionary<string, string> contacts, string myWxid, string username)
    {
        if (string.IsNullOrEmpty(username)) return "未知";
        if (string.Equals(username, myWxid, StringComparison.OrdinalIgnoreCase)) return "我";
        return contacts.TryGetValue(username, out var name) && !string.IsNullOrWhiteSpace(name) ? name : username;
    }

    public static string EnsureDecrypted(WeChatAccount account, IReadOnlyDictionary<string, DbKeyInfo> keys, Action<string>? log = null)
    {
        lock (DecryptGate)
        {
            var cacheDir = GetCacheDir(account.Wxid);
            Directory.CreateDirectory(cacheDir);
            var stampPath = Path.Combine(cacheDir, "stamp.json");
            var stamps = LoadStamps(stampPath);
            var changed = false;

            var targets = new List<string> { @"contact\contact.db", @"session\session.db" };
            targets.AddRange(keys.Keys.Where(k =>
                k.StartsWith(@"message\message_", StringComparison.OrdinalIgnoreCase) &&
                k.EndsWith(".db", StringComparison.OrdinalIgnoreCase)));

            foreach (var rel in targets.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!keys.TryGetValue(rel, out var keyInfo)) continue;
                var src = Path.Combine(account.DbStorageDir, rel);
                if (!File.Exists(src)) continue;
                var dest = Path.Combine(cacheDir, rel);
                var stamp = ComputeStamp(src);
                if (stamps.TryGetValue(rel, out var old) && old == stamp && File.Exists(dest)) continue;

                log?.Invoke($"正在解密 {rel} …");
                SqlCipherDecryptor.DecryptDatabase(src, dest, Convert.FromHexString(keyInfo.EncKeyHex));
                stamps[rel] = stamp;
                changed = true;
            }

            if (changed) SaveStamps(stampPath, stamps);
            return cacheDir;
        }
    }

    public static ChatSnapshot LoadSnapshot(WeChatAccount account, Action<string>? log = null, Action<int>? progress = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        log?.Invoke("正在提取数据库密钥…");
        var scan = ExtractKeys(account.DbStorageDir, log);
        if (scan.Keys.Count == 0)
            throw new InvalidOperationException("未能从微信进程内存中提取到数据库密钥。请确认微信正在运行并已登录，然后重试。");
        log?.Invoke($"密钥提取完成：{scan.Keys.Count}/{scan.TotalDatabases} 个数据库（{scan.ElapsedSeconds:F1} 秒）");
        ct.ThrowIfCancellationRequested();
        progress?.Invoke(15);

        var cacheDir = EnsureDecrypted(account, scan.Keys, log);
        ct.ThrowIfCancellationRequested();
        progress?.Invoke(35);

        var snapshot = BuildSnapshotFromCache(cacheDir, account.Wxid, account.AccountDir, progress, ct);
        sw.Stop();
        return new ChatSnapshot
        {
            Wxid = snapshot.Wxid,
            AccountDir = snapshot.AccountDir,
            Contacts = snapshot.Contacts,
            Conversations = snapshot.Conversations,
            MessagesByConversation = snapshot.MessagesByConversation,
            TotalMessages = snapshot.TotalMessages,
            DecryptedDatabases = snapshot.DecryptedDatabases,
            LoadSeconds = sw.Elapsed.TotalSeconds,
        };
    }

    public static ChatSnapshot BuildSnapshotFromCache(string cacheDir, string wxid, string accountDir, Action<int>? progress = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var contacts = LoadContacts(Path.Combine(cacheDir, "contact", "contact.db"));
        var md5ToUser = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var username in contacts.Keys) md5ToUser[Md5Hex(username)] = username;
        md5ToUser[Md5Hex(wxid)] = wxid;

        var conversations = new List<ConversationInfo>();
        var messagesByConversation = new Dictionary<string, List<ChatMessage>>(StringComparer.Ordinal);
        long totalMessages = 0;
        var dbCount = 0;

        var messageDir = Path.Combine(cacheDir, "message");
        var dbFiles = Directory.Exists(messageDir)
            ? Directory.GetFiles(messageDir, "message_*.db").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
            : [];

        foreach (var dbFile in dbFiles)
        {
            ct.ThrowIfCancellationRequested();
            dbCount++;
            var dbName = Path.GetFileName(dbFile);
            using var con = OpenReadOnly(dbFile);
            var name2Id = LoadName2Id(con);
            var tables = ListMessageTables(con);

            foreach (var table in tables)
            {
                ct.ThrowIfCancellationRequested();
                var md5 = table.Length > 4 ? table[4..] : table;
                var username = md5ToUser.TryGetValue(md5, out var u) ? u : $"unknown_{md5[..Math.Min(8, md5.Length)]}";
                var isGroup = username.EndsWith("@chatroom", StringComparison.OrdinalIgnoreCase);
                var display = DisplayName(contacts, wxid, username);
                var list = new List<ChatMessage>();

                using var cmd = con.CreateCommand();
                cmd.CommandText = $"SELECT local_id, server_id, local_type, create_time, real_sender_id, message_content, compress_content, WCDB_CT_message_content, packed_info_data FROM \"{table}\" ORDER BY create_time ASC, local_id ASC";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var message = ParseRow(reader, username, wxid, contacts, name2Id);
                    list.Add(message);
                }

                if (list.Count == 0) continue;
                messagesByConversation[username] = list;
                totalMessages += list.Count;
                conversations.Add(new ConversationInfo(
                    Username: username,
                    DisplayName: display,
                    IsGroup: isGroup,
                    MessageCount: list.Count,
                    LastTimestamp: list[^1].Timestamp,
                    TableName: table,
                    DbFile: dbName));
            }
        }

        conversations = conversations.OrderByDescending(c => c.LastTimestamp).ToList();
        sw.Stop();
        progress?.Invoke(100);
        return new ChatSnapshot
        {
            Wxid = wxid,
            AccountDir = accountDir,
            Contacts = contacts,
            Conversations = conversations,
            MessagesByConversation = messagesByConversation,
            TotalMessages = totalMessages,
            DecryptedDatabases = dbCount,
            LoadSeconds = sw.Elapsed.TotalSeconds,
        };
    }

    public static List<ConversationInfo> GetConversations(WeChatAccount account, Action<string>? log = null, CancellationToken ct = default)
    {
        var cacheKey = account.Wxid + "|" + ComputeStamp(Path.Combine(account.DbStorageDir, "message", "message_0.db"));
        lock (ConversationCacheGate)
        {
            if (_conversationCache is { } cached && cached.Key == cacheKey && DateTime.UtcNow - cached.At < TimeSpan.FromSeconds(20))
                return cached.Items;
        }

        var scan = ExtractKeys(account.DbStorageDir, log);
        if (scan.Keys.Count == 0)
            throw new InvalidOperationException("未能提取数据库密钥，请确认微信正在运行并已登录。");

        var cacheDir = EnsureDecrypted(account, scan.Keys, log);
        var contacts = LoadContacts(Path.Combine(cacheDir, "contact", "contact.db"));
        var md5ToUser = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var username in contacts.Keys) md5ToUser[Md5Hex(username)] = username;
        md5ToUser[Md5Hex(account.Wxid)] = account.Wxid;

        var items = new List<ConversationInfo>();
        var messageDir = Path.Combine(cacheDir, "message");
        if (Directory.Exists(messageDir))
        {
            foreach (var dbFile in Directory.GetFiles(messageDir, "message_*.db").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                var dbName = Path.GetFileName(dbFile);
                using var con = OpenReadOnly(dbFile);
                foreach (var table in ListMessageTables(con))
                {
                    var md5 = table.Length > 4 ? table[4..] : table;
                    var username = md5ToUser.TryGetValue(md5, out var u) ? u : $"unknown_{md5[..Math.Min(8, md5.Length)]}";
                    using var cmd = con.CreateCommand();
                    cmd.CommandText = $"SELECT COUNT(*), MAX(create_time) FROM \"{table}\"";
                    using var reader = cmd.ExecuteReader();
                    if (!reader.Read()) continue;
                    var count = reader.GetInt32(0);
                    if (count == 0) continue;
                    var last = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
                    items.Add(new ConversationInfo(
                        Username: username,
                        DisplayName: DisplayName(contacts, account.Wxid, username),
                        IsGroup: username.EndsWith("@chatroom", StringComparison.OrdinalIgnoreCase),
                        MessageCount: count,
                        LastTimestamp: last,
                        TableName: table,
                        DbFile: dbName));
                }
            }
        }

        items = items.OrderByDescending(c => c.LastTimestamp).ToList();
        lock (ConversationCacheGate)
        {
            _conversationCache = (cacheKey, DateTime.UtcNow, items);
        }
        return items;
    }

    public static SqliteConnection OpenReadOnly(string path)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };
        var con = new SqliteConnection(builder.ToString());
        con.Open();
        return con;
    }

    public static Dictionary<string, string> LoadContacts(string contactDbPath)
    {
        var contacts = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(contactDbPath)) return contacts;
        using var con = OpenReadOnly(contactDbPath);
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT username, remark, nick_name, alias FROM contact";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var username = reader.IsDBNull(0) ? "" : reader.GetString(0);
            if (string.IsNullOrEmpty(username)) continue;
            var remark = reader.IsDBNull(1) ? "" : reader.GetString(1);
            var nick = reader.IsDBNull(2) ? "" : reader.GetString(2);
            var alias = reader.IsDBNull(3) ? "" : reader.GetString(3);
            contacts[username] = FirstNonEmpty(remark, nick, alias, username);
        }
        return contacts;
    }

    public static Dictionary<long, string> LoadName2Id(SqliteConnection con)
    {
        var map = new Dictionary<long, string>();
        try
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT rowid, user_name FROM Name2Id";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0) || reader.IsDBNull(1)) continue;
                map[reader.GetInt64(0)] = reader.GetString(1);
            }
        }
        catch
        {
            // Name2Id is optional for some databases.
        }
        return map;
    }

    public static List<string> ListMessageTables(SqliteConnection con)
    {
        var tables = new List<string>();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name LIKE 'Msg_%'";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var name = reader.GetString(0);
            if (name.Length > 4) tables.Add(name);
        }
        return tables;
    }

    public static ChatMessage ParseRow(SqliteDataReader reader, string conversation, string myWxid, Dictionary<string, string> contacts, Dictionary<long, string> name2Id)
    {
        var localId = reader.GetInt64(0);
        var serverId = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
        var rawType = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
        var typeCode = (int)(rawType & 0xFFFFFFFF);
        var createTime = reader.IsDBNull(3) ? 0 : reader.GetInt64(3);
        var senderId = reader.IsDBNull(4) ? 0 : reader.GetInt64(4);
        var contentObj = reader.IsDBNull(5) ? null : reader.GetValue(5);
        var compressObj = reader.IsDBNull(6) ? null : reader.GetValue(6);
        var ct = reader.IsDBNull(7) ? 0 : Convert.ToInt32(reader.GetValue(7), CultureInfo.InvariantCulture);
        var packed = reader.IsDBNull(8) ? null : reader.GetValue(8) as byte[];

        var body = DecodeContent(contentObj, compressObj, ct);
        string? prefixSender = null;
        var prefixMatch = GroupPrefixRegex().Match(body);
        if (prefixMatch.Success)
        {
            prefixSender = prefixMatch.Groups[1].Value;
            body = body[prefixMatch.Length..];
        }

        var senderUsername = prefixSender;
        if (senderUsername is null && name2Id.TryGetValue(senderId, out var resolved))
            senderUsername = resolved;
        senderUsername ??= "";
        var senderName = DisplayName(contacts, myWxid, senderUsername);

        var parsed = Classify(typeCode, body, packed);
        return new ChatMessage(conversation, localId, serverId, senderUsername, senderName, createTime, typeCode,
            parsed.Label, parsed.Text, parsed.IsSystem, parsed.IsRecall,
            parsed.StickerMd5, parsed.QuoteSender, parsed.QuoteText, parsed.CardKind, parsed.CardTitle, parsed.CardDesc, parsed.CardUrl,
            parsed.VoiceSeconds, parsed.VoiceTranscript, parsed.MediaSize, parsed.MediaMd5, parsed.MediaSeconds, parsed.MediaThumbSize, parsed.MediaHdSize);
    }

    public sealed record ParsedContent(
        string Label,
        string Text,
        bool IsSystem,
        bool IsRecall,
        string? StickerMd5 = null,
        string? QuoteSender = null,
        string? QuoteText = null,
        string? CardKind = null,
        string? CardTitle = null,
        string? CardDesc = null,
        string? CardUrl = null,
        double? VoiceSeconds = null,
        string? VoiceTranscript = null,
        long? MediaSize = null,
        string? MediaMd5 = null,
        double? MediaSeconds = null,
        long? MediaThumbSize = null,
        long? MediaHdSize = null);

    public static ParsedContent Classify(int typeCode, string body, byte[]? packed = null)
    {
        switch (typeCode)
        {
            case 1:
            case 2:
                return new("文本", CleanText(body), false, false);
            case 3:
                return ParseImage(body);
            case 34:
                return ParseVoice(body, packed);
            case 42:
                return ParseCard(body);
            case 43:
                return ParseVideo(body);
            case 47:
                return ParseSticker(body);
            case 48:
                return ParseLocation(body);
            case 49:
                return ParseAppMessage(body);
            case 50:
                return ParseVoip(body);
            case 10000:
            case 10002:
            case 10003:
            case 10004:
                var (sysText, recall) = ParseSystemMessage(body);
                return new("系统", sysText, true, recall);
            default:
                return new("其他", $"[消息类型 {typeCode}]", false, false);
        }
    }

    private static ParsedContent ParseVoice(string body, byte[]? packed)
    {
        var seconds = 0.0;
        var match = Regex.Match(body, "voicelength=\"(\\d+)\"");
        if (match.Success && long.TryParse(match.Groups[1].Value, out var ms)) seconds = ms / 1000.0;
        var transcript = VoiceTranscript(packed);
        var text = seconds > 0 ? $"[语音] {seconds:0.#}″" : "[语音]";
        if (!string.IsNullOrWhiteSpace(transcript)) text += $" 转文字：{transcript}";
        return new("语音", text, false, false, CardKind: "voice",
            VoiceSeconds: seconds > 0 ? seconds : null,
            VoiceTranscript: string.IsNullOrWhiteSpace(transcript) ? null : transcript);
    }

    private static string? VoiceTranscript(byte[]? packed)
    {
        if (packed is null || packed.Length == 0) return null;
        try
        {
            foreach (var (field, value) in ReadProtoFields(packed))
            {
                if (field != 5 || value is not byte[] inner) continue;
                foreach (var (f2, v2) in ReadProtoFields(inner))
                {
                    if (f2 == 2 && v2 is byte[] text)
                    {
                        var s = Encoding.UTF8.GetString(text).Trim();
                        if (s.Length > 0) return s;
                    }
                }
            }
        }
        catch
        {
            // Malformed protobuf payloads are treated as "no transcript".
        }
        return null;
    }

    private static IEnumerable<(int Field, object Value)> ReadProtoFields(byte[] buffer)
    {
        var i = 0;
        while (i < buffer.Length)
        {
            var tag = ReadVarint(buffer, ref i);
            var field = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            switch (wire)
            {
                case 0:
                    yield return (field, ReadVarint(buffer, ref i));
                    break;
                case 1:
                    if (i + 8 > buffer.Length) yield break;
                    yield return (field, buffer.AsSpan(i, 8).ToArray());
                    i += 8;
                    break;
                case 2:
                    var len = (int)ReadVarint(buffer, ref i);
                    if (len < 0 || i + len > buffer.Length) yield break;
                    yield return (field, buffer.AsSpan(i, len).ToArray());
                    i += len;
                    break;
                case 5:
                    if (i + 4 > buffer.Length) yield break;
                    yield return (field, buffer.AsSpan(i, 4).ToArray());
                    i += 4;
                    break;
                default:
                    yield break;
            }
        }
    }

    private static ulong ReadVarint(byte[] buffer, ref int index)
    {
        ulong result = 0;
        var shift = 0;
        while (index < buffer.Length)
        {
            var b = buffer[index++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
            shift += 7;
            if (shift > 63) break;
        }
        return result;
    }

    private static ParsedContent ParseCard(string body)
    {
        var nick = ExtractAttr(body, "nickname");
        var text = string.IsNullOrWhiteSpace(nick) ? "[名片]" : $"[名片] {nick}";
        return new("名片", text, false, false, CardKind: "card", CardTitle: nick);
    }

    private static ParsedContent ParseImage(string body)
    {
        var md5 = ExtractAttr(body, "md5");
        if (md5.Length != 32) md5 = "";
        return new("图片", "[图片]", false, false, CardKind: "image",
            MediaSize: ParseLongAttr(body, "length"),
            MediaMd5: md5.Length == 32 ? md5 : null,
            MediaThumbSize: ParseLongAttr(body, "cdnthumblength"),
            MediaHdSize: ParseLongAttr(body, "hdlength"));
    }

    private static ParsedContent ParseVideo(string body)
    {
        var text = "[视频]";
        double? seconds = null;
        var match = Regex.Match(body, "playlength=\"(\\d+)\"");
        if (match.Success && long.TryParse(match.Groups[1].Value, out var sec) && sec > 0)
        {
            text = $"[视频] {sec}″";
            seconds = sec;
        }
        var md5 = ExtractAttr(body, "md5");
        if (md5.Length != 32) md5 = ExtractAttr(body, "newmd5");
        return new("视频", text, false, false, CardKind: "video",
            MediaSize: ParseLongAttr(body, "length"),
            MediaMd5: md5.Length == 32 ? md5 : null,
            MediaSeconds: seconds);
    }

    private static long? ParseLongAttr(string body, string name)
    {
        var match = Regex.Match(body, name + "\\s*=\\s*\"(\\d+)\"", RegexOptions.IgnoreCase);
        return match.Success && long.TryParse(match.Groups[1].Value, out var value) && value > 0 ? value : null;
    }

    private static ParsedContent ParseSticker(string body)
    {
        var md5 = ExtractAttr(body, "md5");
        if (md5.Length != 32) md5 = ExtractAttr(body, "androidmd5");
        if (md5.Length != 32) md5 = ExtractAttr(body, "externmd5");
        if (md5.Length != 32) md5 = "";
        return new("表情", "[表情]", false, false, StickerMd5: md5.Length == 32 ? md5 : null, CardKind: "sticker");
    }

    private static ParsedContent ParseLocation(string body)
    {
        var poi = ExtractAttr(body, "poiname");
        var label = ExtractAttr(body, "label");
        var text = "[位置]";
        if (!string.IsNullOrWhiteSpace(poi)) text += " " + poi;
        if (!string.IsNullOrWhiteSpace(label) && label != poi) text += " · " + label;
        return new("位置", text, false, false, CardKind: "location", CardTitle: poi, CardDesc: label);
    }

    private static ParsedContent ParseVoip(string body)
    {
        var msg = CleanText(ExtractTag(body, "msg"));
        if (string.IsNullOrWhiteSpace(msg))
        {
            var dur = ExtractTag(body, "duration");
            msg = !string.IsNullOrWhiteSpace(dur) && dur != "0" ? $"通话时长 {dur} 秒" : "通话邀请";
        }
        return new("通话", $"[通话] {msg}", false, false, CardKind: "call", CardTitle: msg);
    }

    public static ParsedContent ParseAppMessage(string body)
    {
        var referIdx = body.IndexOf("<refermsg>", StringComparison.OrdinalIgnoreCase);
        var outer = referIdx >= 0 ? body[..referIdx] : body;
        var title = CleanText(ExtractTag(outer, "title"));
        var des = CleanText(ExtractTag(outer, "des"));
        var url = CleanCdata(ExtractTag(outer, "url"));
        var sub = ExtractTag(outer, "type");

        if (referIdx >= 0)
        {
            var referBlock = ExtractBlock(body, "refermsg");
            var quotedRaw = ExtractTag(referBlock, "content");
            var quotedSender = CleanText(ExtractTag(referBlock, "displayname"));
            var quotedType = ExtractTag(referBlock, "type");
            var quotedText = SummarizeQuoted(quotedRaw, quotedType);
            var reply = string.IsNullOrWhiteSpace(title) ? "[引用]" : title;
            var text = $"[引用] {reply}";
            if (!string.IsNullOrWhiteSpace(quotedText)) text += $"（引用 {quotedSender}：{quotedText}）";
            return new("引用", text, false, false, CardKind: "quote", CardTitle: reply, CardDesc: quotedText,
                QuoteSender: quotedSender, QuoteText: quotedText);
        }

        switch (sub)
        {
            case "1":
            case "5":
                {
                    var text = $"[链接] {(string.IsNullOrWhiteSpace(title) ? url : title)}";
                    if (!string.IsNullOrWhiteSpace(des) && des != title) text += $" · {des}";
                    return new("链接", text, false, false, CardKind: "link", CardTitle: title, CardDesc: des, CardUrl: url);
                }
            case "3":
                {
                    var text = $"[音乐] {title}";
                    if (!string.IsNullOrWhiteSpace(des)) text += $" - {des}";
                    return new("音乐", text, false, false, CardKind: "music", CardTitle: title, CardDesc: des, CardUrl: url);
                }
            case "4":
                return new("视频", $"[视频] {(string.IsNullOrWhiteSpace(title) ? "分享视频" : title)}", false, false, CardKind: "video", CardTitle: title, CardDesc: des, CardUrl: url);
            case "6":
                {
                    var size = ExtractTag(outer, "totallen");
                    long bytes = 0;
                    if (!long.TryParse(size, out bytes)) bytes = 0;
                    var sizeText = bytes > 0 ? FormatBytes(bytes) : "";
                    var text = $"[文件] {title}";
                    if (sizeText.Length > 0) text += $" · {sizeText}";
                    return new("文件", text, false, false, CardKind: "file", CardTitle: title, CardDesc: sizeText, CardUrl: url,
                        MediaSize: bytes > 0 ? bytes : null);
                }
            case "8":
                {
                    var md5 = ExtractTag(outer, "emoticonmd5");
                    if (md5.Length != 32) md5 = ExtractAttr(outer, "md5");
                    return new("表情", "[表情]", false, false, StickerMd5: md5.Length == 32 ? md5 : null, CardKind: "sticker");
                }
            case "17":
            case "53":
                {
                    var label = sub == "53" ? "接龙" : "位置";
                    var text = string.IsNullOrWhiteSpace(title) ? des : title;
                    return new(label, $"[{label}] {text}", false, false, CardKind: sub == "53" ? "solitaire" : "location", CardTitle: title, CardDesc: des);
                }
            case "19":
                {
                    var lines = ParseRecordLines(outer);
                    var text = $"[聊天记录] {(string.IsNullOrWhiteSpace(title) ? "聊天记录" : title)}";
                    if (lines.Count > 0) text += "：" + string.Join(" / ", lines.Take(3));
                    return new("聊天记录", text, false, false, CardKind: "record", CardTitle: title, CardDesc: string.Join("\n", lines));
                }
            case "33":
            case "36":
                {
                    var source = CleanText(ExtractTag(outer, "sourcedisplayname"));
                    var text = $"[小程序] {title}";
                    if (!string.IsNullOrWhiteSpace(des)) text += $" · {des}";
                    else if (!string.IsNullOrWhiteSpace(source)) text += $" · {source}";
                    return new("小程序", text, false, false, CardKind: "miniprogram", CardTitle: title,
                        CardDesc: string.IsNullOrWhiteSpace(des) ? source : des, CardUrl: url);
                }
            case "47":
                {
                    var content = CleanText(ExtractTag(outer, "content"));
                    var text = string.IsNullOrWhiteSpace(content)
                        ? $"[卡片] {(string.IsNullOrWhiteSpace(title) ? "不支持的消息" : title)}"
                        : content;
                    return new("卡片", text, false, false, CardKind: "card", CardTitle: title, CardDesc: content);
                }
            case "51":
                {
                    var feed = ExtractBlock(outer, "finderFeed");
                    var nick = CleanText(ExtractTag(feed, "nickname"));
                    var desc = CleanText(ExtractTag(feed, "desc"));
                    var text = "[视频号]";
                    if (!string.IsNullOrWhiteSpace(nick)) text += $" {nick}";
                    if (!string.IsNullOrWhiteSpace(desc)) text += $"：{desc}";
                    else if (!string.IsNullOrWhiteSpace(title) && !title.Contains("当前版本", StringComparison.Ordinal)) text += $"：{title}";
                    return new("视频号", text, false, false, CardKind: "videochannel", CardTitle: nick, CardDesc: desc);
                }
            case "62":
                return new("拍一拍", string.IsNullOrWhiteSpace(title) ? "[拍一拍]" : title, false, false, CardKind: "pat", CardTitle: title);
            case "63":
                return new("直播", $"[直播] {(string.IsNullOrWhiteSpace(title) ? "直播" : title)}", false, false, CardKind: "live", CardTitle: title);
            case "115":
                {
                    var wish = CleanText(ExtractTag(outer, "wishmessage"));
                    var text = $"[礼物] {title}";
                    if (!string.IsNullOrWhiteSpace(wish)) text += $" · {wish}";
                    return new("礼物", text, false, false, CardKind: "gift", CardTitle: title, CardDesc: wish);
                }
            case "130":
                {
                    var name = CleanText(ExtractTag(outer, "filename"));
                    return new("视频", $"[视频] {(string.IsNullOrWhiteSpace(name) ? "视频文件" : name)}", false, false, CardKind: "video", CardTitle: name);
                }
            case "2000":
                {
                    var pay = ExtractBlock(outer, "wcpayinfo");
                    var fee = CleanText(ExtractTag(pay, "feedesc"));
                    var text = $"[转账] {(string.IsNullOrWhiteSpace(fee) ? title : fee)}";
                    if (!string.IsNullOrWhiteSpace(des)) text += $" · {des}";
                    return new("转账", text, false, false, CardKind: "transfer", CardTitle: title,
                        CardDesc: string.IsNullOrWhiteSpace(fee) ? des : $"{fee} {des}".Trim());
                }
            case "2001":
                {
                    var pay = ExtractBlock(outer, "wcpayinfo");
                    var wish = CleanText(ExtractTag(pay, "sendertitle"));
                    var detail = string.IsNullOrWhiteSpace(des) ? wish : des;
                    var text = $"[红包] {(string.IsNullOrWhiteSpace(detail) ? title : detail)}";
                    return new("红包", text, false, false, CardKind: "redpacket", CardTitle: title, CardDesc: detail);
                }
            case "2002":
                return new("亲属卡", $"[亲属卡] {title}" + (string.IsNullOrWhiteSpace(des) ? "" : $" · {des}"), false, false, CardKind: "card", CardTitle: title, CardDesc: des);
            default:
                {
                    var text = $"[卡片] {(string.IsNullOrWhiteSpace(title) ? "未命名内容" : title)}";
                    if (!string.IsNullOrWhiteSpace(des)) text += $" · {des}";
                    return new("卡片", text, false, false, CardKind: "card", CardTitle: title, CardDesc: des, CardUrl: url);
                }
        }
    }

    private static string SummarizeQuoted(string raw, string quotedType)
    {
        var content = (raw ?? "").Trim();
        if (content.Length == 0) return "";
        if (content.Contains('<'))
        {
            var idx = content.IndexOf("<msg", StringComparison.OrdinalIgnoreCase);
            var xml = idx > 0 ? content[idx..] : content;
            var summary = SummarizeXml(xml);
            if (!string.IsNullOrWhiteSpace(summary)) return summary;
        }
        var text = CleanText(content);
        return text.Length > 120 ? text[..120] + "…" : text;
    }

    private static string SummarizeXml(string xml)
    {
        if (xml.Contains("<appmsg", StringComparison.OrdinalIgnoreCase))
            return ParseAppMessage(xml).Text;
        if (xml.Contains("<img", StringComparison.OrdinalIgnoreCase)) return "[图片]";
        if (xml.Contains("<videomsg", StringComparison.OrdinalIgnoreCase)) return "[视频]";
        if (xml.Contains("<voicemsg", StringComparison.OrdinalIgnoreCase)) return "[语音]";
        if (xml.Contains("<emoji", StringComparison.OrdinalIgnoreCase)) return "[表情]";
        if (xml.Contains("<location", StringComparison.OrdinalIgnoreCase)) return ParseLocation(xml).Text;
        if (xml.Contains("<voipmsg", StringComparison.OrdinalIgnoreCase) || xml.Contains("<voipinvitemsg", StringComparison.OrdinalIgnoreCase)) return "[通话]";
        var text = CleanText(xml);
        return text.Length > 120 ? text[..120] + "…" : text;
    }

    private static List<string> ParseRecordLines(string body)
    {
        var lines = new List<string>();
        var record = ExtractTag(body, "recorditem");
        if (string.IsNullOrWhiteSpace(record)) return lines;
        var info = ExtractTag(record, "info");
        if (string.IsNullOrWhiteSpace(info)) info = record;
        foreach (var line in CleanText(info).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.Length > 0) lines.Add(line);
        }
        return lines;
    }

    private static string ExtractTag(string body, string name)
    {
        if (string.IsNullOrEmpty(body)) return "";
        var open = "<" + name;
        var idx = -1;
        var search = 0;
        while (search < body.Length)
        {
            var found = body.IndexOf(open, search, StringComparison.OrdinalIgnoreCase);
            if (found < 0) break;
            var after = found + open.Length;
            if (after < body.Length && (body[after] == '>' || body[after] == ' ' || body[after] == '/' || body[after] == '\t' || body[after] == '\n' || body[after] == '\r'))
            {
                idx = found;
                break;
            }
            search = found + 1;
        }
        if (idx < 0) return "";
        var gt = body.IndexOf('>', idx);
        if (gt < 0) return "";
        if (gt > 0 && body[gt - 1] == '/') return "";
        var close = "</" + name + ">";
        var end = body.IndexOf(close, gt + 1, StringComparison.OrdinalIgnoreCase);
        if (end < 0) return "";
        var value = body[(gt + 1)..end].Trim();
        if (value.StartsWith("<![CDATA[", StringComparison.Ordinal) && value.EndsWith("]]>", StringComparison.Ordinal))
            value = value[9..^3];
        return WebUtility.HtmlDecode(value);
    }

    private static string ExtractBlock(string body, string name)
    {
        if (string.IsNullOrEmpty(body)) return "";
        var open = "<" + name + ">";
        var start = body.IndexOf(open, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return "";
        start += open.Length;
        var close = "</" + name + ">";
        var end = body.IndexOf(close, start, StringComparison.OrdinalIgnoreCase);
        return end < 0 ? body[start..] : body[start..end];
    }

    private static string ExtractAttr(string body, string name)
    {
        if (string.IsNullOrEmpty(body)) return "";
        var match = Regex.Match(body, "(?<![A-Za-z0-9_])" + name + "\\s*=\\s*\"([^\"]*)\"", RegexOptions.IgnoreCase);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value) : "";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1L << 30) return $"{bytes / (double)(1L << 30):F2} GB";
        if (bytes >= 1L << 20) return $"{bytes / (double)(1L << 20):F1} MB";
        if (bytes >= 1L << 10) return $"{bytes / (double)(1L << 10):F1} KB";
        return $"{bytes} B";
    }

    public static (string Text, bool IsRecall) ParseSystemMessage(string body)
    {
        var isRecall = body.Contains("revokemsg", StringComparison.OrdinalIgnoreCase) ||
                       body.Contains("撤回了一条消息", StringComparison.Ordinal);
        if (body.Contains("<sysmsg", StringComparison.OrdinalIgnoreCase))
        {
            var match = ContentRegex().Match(body);
            if (!match.Success) match = ReplaceMsgRegex().Match(body);
            if (match.Success)
            {
                var text = CleanText(match.Groups[1].Value);
                if (!string.IsNullOrWhiteSpace(text)) return (text, isRecall);
            }
            var plain = CleanText(TagRegex().Replace(body, ""));
            return (string.IsNullOrWhiteSpace(plain) ? "[系统消息]" : plain, isRecall);
        }
        var cleaned = CleanText(body);
        return (string.IsNullOrWhiteSpace(cleaned) ? "[系统消息]" : cleaned, isRecall);
    }

    public static string DecodeContent(object? contentObj, object? compressObj, int ct)
    {
        var raw = contentObj ?? compressObj;
        if (raw is null) return "";
        if (raw is string s) return s;
        if (raw is byte[] bytes)
        {
            if (bytes.Length == 0) return "";
            if (ct == 4)
            {
                var decompressed = TryZstd(bytes);
                if (decompressed is not null) bytes = decompressed;
            }
            return DecodeBytes(bytes);
        }
        return raw.ToString() ?? "";
    }

    public static byte[]? TryZstd(byte[] data)
    {
        try
        {
            using var decompressor = new Decompressor();
            return decompressor.Unwrap(data).ToArray();
        }
        catch
        {
            return null;
        }
    }

    public static string DecodeBytes(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch
        {
            try
            {
                return Encoding.GetEncoding("GBK").GetString(bytes);
            }
            catch
            {
                return Encoding.Latin1.GetString(bytes);
            }
        }
    }

    public static string CleanText(string value)
    {
        var text = CleanCdata(value ?? "").Trim();
        if (text.Length == 0) return "";
        if (text.Contains('<') && text.Contains('>'))
            text = TagRegex().Replace(text, "");
        return WebUtility.HtmlDecode(text).Trim();
    }

    private static string CleanCdata(string value)
    {
        var text = (value ?? "").Trim();
        if (text.StartsWith("<![CDATA[", StringComparison.Ordinal) && text.EndsWith("]]>", StringComparison.Ordinal))
            text = text[9..^3];
        return text;
    }

    private static string ExtractTag(string body, Regex regex)
    {
        var match = regex.Match(body ?? "");
        return match.Success ? match.Groups[1].Value : "";
    }

    private static string FirstNonEmpty(params string[] values)
    {
        foreach (var value in values)
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        return "";
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }

    private static string ComputeStamp(string sourcePath)
    {
        try
        {
            var fi = new FileInfo(sourcePath);
            if (!fi.Exists) return "missing";
            var wal = new FileInfo(sourcePath + "-wal");
            var walStamp = wal.Exists ? $"{wal.Length}:{wal.LastWriteTimeUtc.Ticks}" : "0";
            return $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}:{walStamp}";
        }
        catch
        {
            return Guid.NewGuid().ToString("N");
        }
    }

    private static Dictionary<string, string> LoadStamps(string path)
    {
        try
        {
            if (!File.Exists(path)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))
                   ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void SaveStamps(string path, Dictionary<string, string> stamps)
    {
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(stamps, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Stamp persistence is an optimization only.
        }
    }
}
