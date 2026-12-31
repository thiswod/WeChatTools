using System.Globalization;
using System.Text;
using System.Text.Json;
using SilkCodec.NET;

namespace WeChatTools.Services.WeChat;

public static partial class ChatTools
{
    private const int RecallPollMs = 400;
    private const int RecallHistoryCommits = 240;
    private const long RecallHistoryBytes = 32L * 1024 * 1024;

    private sealed record RecallRecord(
        DateTime CapturedAt, string Conversation, string Sender,
        string OriginalType, string OriginalText, string RecallText, long OriginalTimestamp,
        ChatMessage? Original = null, string? MediaFile = null, string? MediaNote = null,
        byte[]? VoiceAudio = null);

    private sealed record CachedRow(long RawType, ChatMessage Message, string ContentStamp)
    {
        public int TypeCode => Message.TypeCode;
        public string TypeLabel => Message.TypeLabel;
        public string Text => Message.Text;
        public string SenderName => Message.SenderName;
        public long Timestamp => Message.Timestamp;
        public bool IsRecall => Message.IsRecall;
    }

    private sealed record RecallMedia(string? File, string? Note);

    private sealed class RecallCommit
    {
        public int DbSizeBefore { get; init; }
        public long Bytes { get; set; }
        public List<(int PageNo, byte[] OldPage)> OldPages { get; } = new();
    }

    private sealed class RecallVoiceStore : IDisposable
    {
        private readonly string _srcDb;
        private readonly string _walPath;
        private readonly string _liveDb;
        private readonly string _recoverDb;
        private readonly byte[] _key;
        private readonly Dictionary<string, long> _chatIds = new(StringComparer.Ordinal);
        private readonly List<RecallCommit> _history = new();
        private long _historyBytes;

        private byte[] _dbSalt = new byte[SqlCipherDecryptor.SaltSize];
        private bool _walActive;
        private uint _walSalt1;
        private uint _walSalt2;
        private long _walOffset = 32;
        private int _pageCount;
        private string _mainStamp = "";

        public RecallVoiceStore(string srcDb, byte[] key, string liveDb)
        {
            _srcDb = srcDb;
            _walPath = srcDb + "-wal";
            _liveDb = liveDb;
            _recoverDb = Path.Combine(Path.GetDirectoryName(liveDb)!, "recall_media_recover.db");
            _key = key;
        }

        public void Start()
        {
            FullResync();
            LoadChatIds();
        }

        private string MainStamp()
        {
            try
            {
                var fi = new FileInfo(_srcDb);
                return fi.Exists ? $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}" : "missing";
            }
            catch
            {
                return Guid.NewGuid().ToString("N");
            }
        }

        private void FullResync()
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var before = MainStamp();
                var salt = SqlCipherDecryptor.ReadSalt(_srcDb);
                var pages = SqlCipherDecryptor.DecryptDatabase(_srcDb, _liveDb, _key, mergeWal: true, out var walMerged, out var salt1, out var salt2, out var nextOffset);
                var after = MainStamp();
                if (before != after && attempt < 2) continue;
                _dbSalt = salt;
                _pageCount = pages;
                _walActive = walMerged;
                _walSalt1 = salt1;
                _walSalt2 = salt2;
                _walOffset = walMerged ? nextOffset : 32;
                _mainStamp = after;
                _history.Clear();
                _historyBytes = 0;
                return;
            }
        }

        private bool ApplyDelta(SqlCipherDecryptor.WalDelta delta)
        {
            var applied = false;
            foreach (var commit in delta.Commits)
            {
                if (commit.DbSizeAfter <= 0 || commit.Pages.Count == 0) continue;
                var hist = new RecallCommit { DbSizeBefore = _pageCount };
                using (var fs = new FileStream(_liveDb, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                {
                    foreach (var (pageNo, _) in commit.Pages)
                    {
                        if (pageNo <= 0 || pageNo > _pageCount) continue;
                        var old = new byte[SqlCipherDecryptor.PageSize];
                        fs.Seek((long)(pageNo - 1) * SqlCipherDecryptor.PageSize, SeekOrigin.Begin);
                        if (fs.ReadAtLeast(old, old.Length, throwOnEndOfStream: false) == old.Length)
                        {
                            hist.OldPages.Add((pageNo, old));
                            hist.Bytes += old.Length;
                        }
                    }
                    foreach (var (pageNo, page) in commit.Pages)
                    {
                        if (pageNo <= 0 || page.Length < SqlCipherDecryptor.PageSize) continue;
                        fs.Seek((long)(pageNo - 1) * SqlCipherDecryptor.PageSize, SeekOrigin.Begin);
                        fs.Write(page, 0, SqlCipherDecryptor.PageSize);
                    }
                    var target = (long)Math.Max(commit.DbSizeAfter, 1) * SqlCipherDecryptor.PageSize;
                    if (fs.Length != target) fs.SetLength(target);
                }
                _pageCount = commit.DbSizeAfter;
                _history.Add(hist);
                _historyBytes += hist.Bytes;
                applied = true;
            }
            _walOffset = delta.NextOffset;
            while (_history.Count > RecallHistoryCommits || _historyBytes > RecallHistoryBytes)
            {
                if (_history.Count == 0) break;
                _historyBytes -= _history[0].Bytes;
                _history.RemoveAt(0);
            }
            return applied;
        }

        public void Poll()
        {
            var mainChanged = MainStamp() != _mainStamp;
            var header = SqlCipherDecryptor.ReadWalHeader(_walPath);
            if (header.Valid && _walActive && header.Salt1 == _walSalt1 && header.Salt2 == _walSalt2 && _walOffset >= 32 && _walOffset <= header.Length)
            {
                var delta = SqlCipherDecryptor.ReadWalDelta(_walPath, _key, _dbSalt, _walSalt1, _walSalt2, _walOffset);
                if (!delta.HeaderValid)
                {
                    FullResync();
                    return;
                }
                ApplyDelta(delta);
                _mainStamp = MainStamp();
                return;
            }
            if (!header.Valid && !mainChanged)
            {
                if (_walActive)
                {
                    _walActive = false;
                    _walOffset = 32;
                }
                return;
            }
            FullResync();
        }

        private void LoadChatIds()
        {
            _chatIds.Clear();
            try
            {
                using var con = ChatStore.OpenReadOnly(_liveDb);
                using var cmd = con.CreateCommand();
                cmd.CommandText = "SELECT rowid, user_name FROM Name2Id";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (reader.IsDBNull(1)) continue;
                    var name = reader.GetString(1);
                    if (!string.IsNullOrEmpty(name)) _chatIds[name] = reader.GetInt64(0);
                }
            }
            catch
            {
                // 读取会话映射失败时按跨会话条件查找。
            }
        }

        public List<(string UserName, long CreateTime, long LocalId, byte[] Data)> ListVoices(int limit)
        {
            var list = new List<(string, long, long, byte[])>();
            try
            {
                using var con = ChatStore.OpenReadOnly(_liveDb);
                using var cmd = con.CreateCommand();
                cmd.CommandText = "SELECT COALESCE(n.user_name, ''), v.create_time, v.local_id, v.voice_data FROM VoiceInfo v LEFT JOIN Name2Id n ON n.rowid = v.chat_name_id ORDER BY v.create_time DESC, v.local_id DESC" + (limit > 0 ? " LIMIT $lim" : "");
                if (limit > 0) cmd.Parameters.AddWithValue("$lim", limit);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (reader.IsDBNull(3)) continue;
                    var data = (byte[])reader.GetValue(3);
                    if (data.Length == 0) continue;
                    list.Add((reader.IsDBNull(0) ? "" : reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), data));
                }
            }
            catch
            {
                // 读取失败时返回已读取的部分。
            }
            return list;
        }

        public byte[]? FindVoice(string username, long localId, long createTime)
        {
            long? chatId = _chatIds.TryGetValue(username, out var id) ? id : null;
            var found = QueryVoice(_liveDb, chatId, localId, createTime);
            if (found is not null) return found;
            if (_history.Count == 0) return null;
            try
            {
                File.Copy(_liveDb, _recoverDb, overwrite: true);
                for (var i = _history.Count - 1; i >= 0; i--)
                {
                    RevertHistory(_history[i]);
                    found = QueryVoice(_recoverDb, chatId, localId, createTime);
                    if (found is not null) return found;
                }
            }
            catch
            {
                // 回捞失败时按未找到处理。
            }
            finally
            {
                try { if (File.Exists(_recoverDb)) File.Delete(_recoverDb); } catch { /* ignore */ }
            }
            return null;
        }

        private static byte[]? QueryVoice(string dbPath, long? chatId, long localId, long createTime)
        {
            try
            {
                using var con = ChatStore.OpenReadOnly(dbPath);
                using var cmd = con.CreateCommand();
                if (chatId is not null)
                {
                    cmd.CommandText = "SELECT voice_data FROM VoiceInfo WHERE chat_name_id = $c AND create_time = $t AND local_id = $l LIMIT 1";
                    cmd.Parameters.AddWithValue("$c", chatId.Value);
                    cmd.Parameters.AddWithValue("$t", createTime);
                    cmd.Parameters.AddWithValue("$l", localId);
                }
                else
                {
                    cmd.CommandText = "SELECT voice_data FROM VoiceInfo WHERE local_id = $l AND create_time = $t LIMIT 1";
                    cmd.Parameters.AddWithValue("$l", localId);
                    cmd.Parameters.AddWithValue("$t", createTime);
                }
                using var reader = cmd.ExecuteReader();
                if (!reader.Read() || reader.IsDBNull(0)) return null;
                var bytes = (byte[])reader.GetValue(0);
                return bytes.Length > 0 ? bytes : null;
            }
            catch
            {
                return null;
            }
        }

        private void RevertHistory(RecallCommit commit)
        {
            using var fs = new FileStream(_recoverDb, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            foreach (var (pageNo, oldPage) in commit.OldPages)
            {
                if (pageNo <= 0 || oldPage.Length < SqlCipherDecryptor.PageSize) continue;
                fs.Seek((long)(pageNo - 1) * SqlCipherDecryptor.PageSize, SeekOrigin.Begin);
                fs.Write(oldPage, 0, SqlCipherDecryptor.PageSize);
            }
            var target = (long)Math.Max(commit.DbSizeBefore, 1) * SqlCipherDecryptor.PageSize;
            if (fs.Length != target) fs.SetLength(target);
        }

        public void Dispose()
        {
            try { if (File.Exists(_recoverDb)) File.Delete(_recoverDb); } catch { /* ignore */ }
        }
    }

    private sealed class RecallWatcher : IDisposable
    {
        private readonly string _srcDb;
        private readonly string _walPath;
        private readonly string _liveDb;
        private readonly string _recoverDb;
        private readonly byte[] _key;
        private readonly string _wxid;
        private readonly Dictionary<string, string> _contacts;
        private readonly Dictionary<string, string> _md5ToUser;
        private readonly string _mode;
        private readonly string _conversation;
        private readonly RecallVoiceStore? _voiceStore;
        private readonly Dictionary<(string Table, long LocalId), byte[]> _voiceCache = new();
        private readonly Dictionary<(string Table, long LocalId), CachedRow> _cache = new();
        private readonly List<RecallCommit> _history = new();
        private long _historyBytes;

        private byte[] _dbSalt = new byte[SqlCipherDecryptor.SaltSize];
        private bool _walActive;
        private uint _walSalt1;
        private uint _walSalt2;
        private long _walOffset = 32;
        private int _pageCount;
        private string _mainStamp = "";

        public Action<RecallRecord>? OnRecall { get; set; }
        public int CachedCount => _cache.Count;

        public RecallWatcher(string srcDb, byte[] key, string liveDb, string wxid, Dictionary<string, string> contacts, Dictionary<string, string> md5ToUser, string mode, string conversation, RecallVoiceStore? voiceStore = null)
        {
            _srcDb = srcDb;
            _voiceStore = voiceStore;
            _walPath = srcDb + "-wal";
            _liveDb = liveDb;
            _recoverDb = Path.Combine(Path.GetDirectoryName(liveDb)!, "recall_recover.db");
            _key = key;
            _wxid = wxid;
            _contacts = contacts;
            _md5ToUser = md5ToUser;
            _mode = mode;
            _conversation = conversation;
        }

        public void Start()
        {
            FullResync();
            Scan(initial: true);
        }

        public bool Poll()
        {
            try { _voiceStore?.Poll(); } catch { /* ignore media db errors */ }
            var mainChanged = MainStamp() != _mainStamp;
            var header = SqlCipherDecryptor.ReadWalHeader(_walPath);

            if (header.Valid && _walActive && header.Salt1 == _walSalt1 && header.Salt2 == _walSalt2 && _walOffset >= 32 && _walOffset <= header.Length)
            {
                var delta = SqlCipherDecryptor.ReadWalDelta(_walPath, _key, _dbSalt, _walSalt1, _walSalt2, _walOffset);
                if (!delta.HeaderValid)
                {
                    FullResync();
                    Scan(initial: false);
                    return true;
                }
                var applied = ApplyDelta(delta);
                _mainStamp = MainStamp();
                if (applied || mainChanged)
                {
                    Scan(initial: false);
                    return true;
                }
                return false;
            }

            if (!header.Valid && !mainChanged)
            {
                if (_walActive)
                {
                    _walActive = false;
                    _walOffset = 32;
                }
                return false;
            }

            FullResync();
            Scan(initial: false);
            return true;
        }

        private string MainStamp()
        {
            try
            {
                var fi = new FileInfo(_srcDb);
                return fi.Exists ? $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}" : "missing";
            }
            catch
            {
                return Guid.NewGuid().ToString("N");
            }
        }

        private void FullResync()
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var before = MainStamp();
                var salt = SqlCipherDecryptor.ReadSalt(_srcDb);
                var pages = SqlCipherDecryptor.DecryptDatabase(_srcDb, _liveDb, _key, mergeWal: true, out var walMerged, out var salt1, out var salt2, out var nextOffset);
                var after = MainStamp();
                if (before != after && attempt < 2) continue;
                _dbSalt = salt;
                _pageCount = pages;
                _walActive = walMerged;
                _walSalt1 = salt1;
                _walSalt2 = salt2;
                _walOffset = walMerged ? nextOffset : 32;
                _mainStamp = after;
                _history.Clear();
                _historyBytes = 0;
                return;
            }
        }

        private bool ApplyDelta(SqlCipherDecryptor.WalDelta delta)
        {
            var applied = false;
            foreach (var commit in delta.Commits)
            {
                if (commit.DbSizeAfter <= 0 || commit.Pages.Count == 0) continue;
                var hist = new RecallCommit { DbSizeBefore = _pageCount };
                using (var fs = new FileStream(_liveDb, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                {
                    foreach (var (pageNo, _) in commit.Pages)
                    {
                        if (pageNo <= 0 || pageNo > _pageCount) continue;
                        var old = new byte[SqlCipherDecryptor.PageSize];
                        fs.Seek((long)(pageNo - 1) * SqlCipherDecryptor.PageSize, SeekOrigin.Begin);
                        if (fs.ReadAtLeast(old, old.Length, throwOnEndOfStream: false) == old.Length)
                        {
                            hist.OldPages.Add((pageNo, old));
                            hist.Bytes += old.Length;
                        }
                    }
                    foreach (var (pageNo, page) in commit.Pages)
                    {
                        if (pageNo <= 0 || page.Length < SqlCipherDecryptor.PageSize) continue;
                        fs.Seek((long)(pageNo - 1) * SqlCipherDecryptor.PageSize, SeekOrigin.Begin);
                        fs.Write(page, 0, SqlCipherDecryptor.PageSize);
                    }
                    var target = (long)Math.Max(commit.DbSizeAfter, 1) * SqlCipherDecryptor.PageSize;
                    if (fs.Length != target) fs.SetLength(target);
                }
                _pageCount = commit.DbSizeAfter;
                _history.Add(hist);
                _historyBytes += hist.Bytes;
                applied = true;
            }
            _walOffset = delta.NextOffset;
            while (_history.Count > RecallHistoryCommits || _historyBytes > RecallHistoryBytes)
            {
                if (_history.Count == 0) break;
                _historyBytes -= _history[0].Bytes;
                _history.RemoveAt(0);
            }
            return applied;
        }

        private void Scan(bool initial)
        {
            using var con = ChatStore.OpenReadOnly(_liveDb);
            var name2Id = ChatStore.LoadName2Id(con);
            foreach (var table in ChatStore.ListMessageTables(con))
            {
                var md5 = table.Length > 4 ? table[4..] : table;
                var username = _md5ToUser.TryGetValue(md5, out var u) ? u : $"unknown_{md5[..Math.Min(8, md5.Length)]}";
                if (_mode == "session" && !string.IsNullOrEmpty(_conversation) && !string.Equals(username, _conversation, StringComparison.Ordinal)) continue;
                var convName = ChatStore.DisplayName(_contacts, _wxid, username);

                var pending = new List<(long LocalId, long RawType, string Stamp)>();
                using (var cmd = con.CreateCommand())
                {
                    cmd.CommandText = $"SELECT local_id, local_type, create_time, length(message_content), length(compress_content), WCDB_CT_message_content, length(packed_info_data) FROM \"{table}\" ORDER BY local_id DESC LIMIT 200";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var localId = reader.GetInt64(0);
                        var rawType = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
                        var createTime = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
                        var contentLen = reader.IsDBNull(3) ? -1L : reader.GetInt64(3);
                        var compressLen = reader.IsDBNull(4) ? -1L : reader.GetInt64(4);
                        var ct = reader.IsDBNull(5) ? 0L : Convert.ToInt64(reader.GetValue(5), CultureInfo.InvariantCulture);
                        var packedLen = reader.IsDBNull(6) ? -1L : reader.GetInt64(6);
                        var stamp = $"{contentLen}:{compressLen}:{ct}:{packedLen}";
                        if (_cache.TryGetValue((table, localId), out var old) && old.RawType == rawType && old.Timestamp == createTime && old.ContentStamp == stamp) continue;
                        pending.Add((localId, rawType, stamp));
                    }
                }
                if (pending.Count == 0) continue;

                foreach (var row in pending)
                {
                    ChatMessage msg;
                    using (var cmd = con.CreateCommand())
                    {
                        cmd.CommandText = $"SELECT local_id, server_id, local_type, create_time, real_sender_id, message_content, compress_content, WCDB_CT_message_content, packed_info_data FROM \"{table}\" WHERE local_id = $id";
                        cmd.Parameters.AddWithValue("$id", row.LocalId);
                        using var reader = cmd.ExecuteReader();
                        if (!reader.Read()) continue;
                        msg = ChatStore.ParseRow(reader, username, _wxid, _contacts, name2Id);
                    }
                    if (!initial && msg.TypeCode == 34 && !msg.IsRecall)
                        TryGetVoiceAudio(table, username, msg);
                    var current = new CachedRow(row.RawType, msg, row.Stamp);
                    var rowKey = (table, row.LocalId);
                    if (_cache.TryGetValue(rowKey, out var old))
                    {
                        if (!initial && current.IsRecall && !old.IsRecall)
                        {
                            var recovered = TryRecoverOriginal(table, row.LocalId, username, name2Id);
                            Emit(table, username, recovered ?? old, current, convName, msg.Timestamp);
                        }
                        _cache[rowKey] = current;
                    }
                    else
                    {
                        if (!initial && current.IsRecall)
                        {
                            var recovered = TryRecoverOriginal(table, row.LocalId, username, name2Id);
                            Emit(table, username, recovered, current, convName, msg.Timestamp);
                        }
                        _cache[rowKey] = current;
                    }
                }
            }
        }

        private void Emit(string table, string username, CachedRow? original, CachedRow recall, string convName, long timestamp)
        {
            if (original is null) return;
            byte[]? voiceAudio = null;
            if (original.Message.TypeCode == 34)
                voiceAudio = TryGetVoiceAudio(table, username, original.Message);
            var record = new RecallRecord(
                CapturedAt: DateTime.Now,
                Conversation: convName,
                Sender: original.SenderName,
                OriginalType: original.TypeLabel,
                OriginalText: original.Text,
                RecallText: recall.Text,
                OriginalTimestamp: original.Timestamp,
                Original: original.Message,
                VoiceAudio: voiceAudio);
            OnRecall?.Invoke(record);
        }

        private byte[]? TryGetVoiceAudio(string table, string username, ChatMessage message)
        {
            if (_voiceCache.TryGetValue((table, message.LocalId), out var cached)) return cached;
            if (_voiceStore is null) return null;
            var data = _voiceStore.FindVoice(username, message.LocalId, message.Timestamp);
            if (data is not null) _voiceCache[(table, message.LocalId)] = data;
            return data;
        }

        private CachedRow? TryRecoverOriginal(string table, long localId, string username, Dictionary<long, string> name2Id)
        {
            if (_history.Count == 0) return null;
            try
            {
                File.Copy(_liveDb, _recoverDb, overwrite: true);
                for (var i = _history.Count - 1; i >= 0; i--)
                {
                    RevertHistory(_history[i]);
                    using var con = ChatStore.OpenReadOnly(_recoverDb);
                    using var cmd = con.CreateCommand();
                    cmd.CommandText = $"SELECT local_id, server_id, local_type, create_time, real_sender_id, message_content, compress_content, WCDB_CT_message_content, packed_info_data FROM \"{table}\" WHERE local_id = $id";
                    cmd.Parameters.AddWithValue("$id", localId);
                    using var reader = cmd.ExecuteReader();
                    if (!reader.Read()) continue;
                    var msg = ChatStore.ParseRow(reader, username, _wxid, _contacts, name2Id);
                    if (msg.IsRecall) continue;
                    return new CachedRow(msg.TypeCode, msg, "");
                }
            }
            catch
            {
                // 回捞失败时按未捕获处理。
            }
            finally
            {
                try { if (File.Exists(_recoverDb)) File.Delete(_recoverDb); } catch { /* ignore */ }
            }
            return null;
        }

        private void RevertHistory(RecallCommit commit)
        {
            using var fs = new FileStream(_recoverDb, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            foreach (var (pageNo, oldPage) in commit.OldPages)
            {
                if (pageNo <= 0 || oldPage.Length < SqlCipherDecryptor.PageSize) continue;
                fs.Seek((long)(pageNo - 1) * SqlCipherDecryptor.PageSize, SeekOrigin.Begin);
                fs.Write(oldPage, 0, SqlCipherDecryptor.PageSize);
            }
            var target = (long)Math.Max(commit.DbSizeBefore, 1) * SqlCipherDecryptor.PageSize;
            if (fs.Length != target) fs.SetLength(target);
        }

        public void Dispose()
        {
            try { if (File.Exists(_recoverDb)) File.Delete(_recoverDb); } catch { /* ignore */ }
        }
    }

    private static async Task<ToolResult> RunAntiRecallAsync(Dictionary<string, string> fields, ToolJob job, CancellationToken ct)
    {
        var mode = fields.GetValueOrDefault("mode", "background");
        var conversation = fields.GetValueOrDefault("conversation", "");
        var save = fields.GetValueOrDefault("save", "true") == "true";
        var status = WeChatDetector.Detect();
        var targetDir = ToolCatalog.ResolveTokens(fields.GetValueOrDefault("target", ""), status);
        if (string.IsNullOrWhiteSpace(targetDir))
            targetDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "WeChatTools", "recall");
        if (save) Directory.CreateDirectory(targetDir);

        var account = RequireAccount();
        job.Log("正在提取数据库密钥…");
        var scan = ExtractKeys(account.DbStorageDir, job.Log);
        if (scan.Keys.Count == 0)
            throw new InvalidOperationException("未能提取数据库密钥，请确认微信正在运行并已登录。");

        var msgKey = scan.Keys.Values.FirstOrDefault(k => k.RelativePath.EndsWith(@"message\message_0.db", StringComparison.OrdinalIgnoreCase))
                     ?? scan.Keys.Values.FirstOrDefault(k => k.RelativePath.Contains("message_", StringComparison.OrdinalIgnoreCase) && k.RelativePath.EndsWith(".db", StringComparison.OrdinalIgnoreCase));
        if (msgKey is null) throw new InvalidOperationException("未找到消息数据库密钥。");
        var key = Convert.FromHexString(msgKey.EncKeyHex);
        var srcDb = Path.Combine(account.DbStorageDir, msgKey.RelativePath);

        var cacheDir = ChatStore.EnsureDecrypted(account, scan.Keys, job.Log);
        var contacts = ChatStore.LoadContacts(Path.Combine(cacheDir, "contact", "contact.db"));
        var md5ToUser = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var username in contacts.Keys) md5ToUser[ChatStore.Md5Hex(username)] = username;
        md5ToUser[ChatStore.Md5Hex(account.Wxid)] = account.Wxid;

        var liveDir = Path.Combine(ChatStore.GetCacheDir(account.Wxid), "live");
        Directory.CreateDirectory(liveDir);
        var liveDb = Path.Combine(liveDir, "message_0.db");

        RecallVoiceStore? voiceStore = null;
        var mediaKey = scan.Keys.Values.FirstOrDefault(k => k.RelativePath.EndsWith(@"message\media_0.db", StringComparison.OrdinalIgnoreCase));
        if (mediaKey is not null)
        {
            job.Log("正在加载语音数据库…");
            try
            {
                var store = new RecallVoiceStore(Path.Combine(account.DbStorageDir, mediaKey.RelativePath), Convert.FromHexString(mediaKey.EncKeyHex), Path.Combine(liveDir, "media_0.db"));
                await Task.Run(() => store.Start(), ct);
                voiceStore = store;
                job.Log("语音数据库已就绪：语音撤回会导出原音频并转为 WAV 播放", "ok");
            }
            catch (Exception ex)
            {
                job.Log($"加载语音数据库失败：{ex.Message}（语音撤回将无法导出音频）", "warn");
            }
        }
        else
        {
            job.Log("未获取到语音数据库密钥，语音撤回将无法导出音频", "warn");
        }
        using var voiceLease = voiceStore;

        var recalls = new List<RecallRecord>();
        var jsonlPath = Path.Combine(targetDir, "recalls.jsonl");
        var txtPath = Path.Combine(targetDir, "recalls.txt");
        var started = DateTime.Now;

        string? imageKey = null;
        var imageKeyTried = false;
        var imageKeyAttemptAt = DateTime.MinValue;

        string? ResolveImageKey()
        {
            if (imageKey is not null) return imageKey;
            if (imageKeyTried && DateTime.UtcNow - imageKeyAttemptAt < TimeSpan.FromSeconds(60)) return null;
            imageKeyTried = true;
            imageKeyAttemptAt = DateTime.UtcNow;
            try
            {
                imageKey = ImageService.FindImageKey(account, job.Log);
                if (imageKey is null) job.Log("未获取到图片密钥：撤回的图片暂时只能保留 md5 信息", "warn");
            }
            catch (Exception ex)
            {
                job.Log($"获取图片密钥失败：{ex.Message}", "warn");
            }
            return imageKey;
        }

        void HandleRecall(RecallRecord record)
        {
            var enriched = record;
            if (record.Original is not null)
            {
                if (save)
                {
                    var media = ExportRecallMedia(account, record.Original, targetDir, record.Original.CardKind == "image" ? ResolveImageKey() : null, record.VoiceAudio, job.Log);
                    enriched = record with { MediaFile = media.File, MediaNote = media.Note };
                }
                else if (record.Original.CardKind == "voice")
                {
                    enriched = record with { MediaNote = "未开启本地保存，语音音频未导出" };
                }
            }
            recalls.Add(enriched);
            var mediaText = enriched.MediaFile is not null
                ? $"（已保存 {enriched.MediaFile}）"
                : !string.IsNullOrWhiteSpace(enriched.MediaNote) ? $"（{enriched.MediaNote}）" : "";
            job.Log($"检测到撤回：{enriched.Conversation} · {enriched.Sender} 撤回了一条消息 → 原内容：{enriched.OriginalText}{mediaText}", "ok");
            if (save)
            {
                try
                {
                    var line = JsonSerializer.Serialize(new
                    {
                        capturedAt = enriched.CapturedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                        conversation = enriched.Conversation,
                        sender = enriched.Sender,
                        originalType = enriched.OriginalType,
                        originalTypeCode = enriched.Original?.TypeCode,
                        originalText = enriched.OriginalText,
                        recallText = enriched.RecallText,
                        originalTime = FormatTime(enriched.OriginalTimestamp),
                        mediaFile = enriched.MediaFile,
                        mediaNote = enriched.MediaNote,
                    }, JsonOptions);
                    File.AppendAllText(jsonlPath, line.ReplaceLineEndings(" ") + Environment.NewLine, new UTF8Encoding(false));
                    File.AppendAllText(txtPath, $"[{enriched.CapturedAt:yyyy-MM-dd HH:mm:ss}] {enriched.Conversation} · {enriched.Sender}：{enriched.OriginalText}{mediaText}{Environment.NewLine}", new UTF8Encoding(false));
                }
                catch (Exception ex)
                {
                    job.Log($"保存撤回记录失败：{ex.Message}", "warn");
                }
            }
            string? mediaUrl = null;
            string? posterUrl = null;
            if (!string.IsNullOrWhiteSpace(enriched.MediaFile))
            {
                var full = Path.Combine(targetDir, enriched.MediaFile.Replace('/', Path.DirectorySeparatorChar));
                mediaUrl = job.RegisterMedia(full);
                if (enriched.MediaFile.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                    posterUrl = job.RegisterMedia(Path.ChangeExtension(full, ".jpg"));
            }
            job.EmitItem("撤回记录", BuildRecallCard(enriched, mediaUrl, posterUrl), recalls.Count);
        }

        using var watcher = new RecallWatcher(srcDb, key, liveDb, account.Wxid, contacts, md5ToUser, mode, conversation, voiceStore)
        {
            OnRecall = HandleRecall,
        };

        job.Log("正在读取当前消息状态…");
        await Task.Run(() => watcher.Start(), ct);
        job.Log($"已缓存 {watcher.CachedCount:N0} 条最近消息，监听已启动（约每 {RecallPollMs / 1000.0:0.#} 秒检查一次，快撤回也会尝试从 WAL 日志回捞原文）", "ok");
        job.Log("保持微信与本工具运行，撤回事件会实时显示在这里。点击「停止监听」结束。", "info");
        job.InitLive("撤回记录", "捕获到撤回消息会实时显示在这里，图片 / 表情 / 视频带缩略预览，语音可直接播放");
        job.SetProgress(100);

        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(RecallPollMs, ct); }
            catch (OperationCanceledException) { break; }

            try
            {
                await Task.Run(() => watcher.Poll(), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                job.Log($"读取最新消息失败：{ex.Message}", "warn");
            }
        }

        job.Log("监听已停止", "info");
        var duration = DateTime.Now - started;
        var lines = new List<string>
        {
            $"监听时长 · {duration.Hours:00}:{duration.Minutes:00}:{duration.Seconds:00}",
            $"捕获撤回 · {recalls.Count} 条",
        };
        var mediaCount = recalls.Count(r => !string.IsNullOrWhiteSpace(r.MediaFile));
        if (mediaCount > 0) lines.Add($"保存媒体 · {mediaCount} 个");
        if (save) lines.Add($"保存位置 · {targetDir}");

        var html = new StringBuilder();
        if (recalls.Count == 0)
        {
            html.Append("<div class=\"report-empty\">本次监听期间没有检测到撤回消息。</div>");
        }
        else
        {
            html.Append("<div class=\"report-table-wrap\"><table class=\"report-table\" data-paginate=\"10\"><colgroup><col style=\"width:76px\"><col style=\"width:132px\"><col style=\"width:92px\"><col style=\"width:84px\"><col></colgroup><thead><tr><th>时间</th><th>会话</th><th>发送者</th><th>原消息类型</th><th>原消息内容</th></tr></thead><tbody>");
            foreach (var r in recalls.AsEnumerable().Reverse())
            {
                html.Append("<tr>");
                html.Append($"<td class=\"nowrap\">{Escape(r.CapturedAt.ToString("HH:mm:ss"))}</td>");
                html.Append($"<td class=\"nowrap\" title=\"{Escape(r.Conversation)}\">{Escape(r.Conversation)}</td>");
                html.Append($"<td class=\"nowrap\" title=\"{Escape(r.Sender)}\">{Escape(r.Sender)}</td>");
                html.Append($"<td class=\"nowrap\">{Escape(r.OriginalType)}</td>");
                html.Append($"<td class=\"report-text\">{Escape(r.OriginalText)}{RenderRecallMedia(r, targetDir)}</td>");
                html.Append("</tr>");
            }
            html.Append("</tbody></table></div>");
        }
        if (save && recalls.Count > 0)
            html.Append($"<div class=\"report-actions\"><button class=\"btn btn-ghost btn-sm\" type=\"button\" data-open-path=\"{Escape(targetDir)}\"><svg class=\"icon\"><use href=\"#i-folder\"></use></svg>打开记录目录</button></div>");

        return new ToolResult("监听已停止", lines, html.ToString());
    }

    private static string BuildRecallCard(RecallRecord record, string? mediaUrl, string? posterUrl, int? lineIndex = null)
    {
        var isImage = mediaUrl is not null && IsRecallImageFile(record.MediaFile);
        var isVideo = mediaUrl is not null && record.MediaFile is not null && record.MediaFile.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);
        var preview = posterUrl ?? (isImage ? mediaUrl : null);
        var icon = record.Original?.CardKind switch
        {
            "image" => "i-image",
            "voice" => "i-audio-wave",
            "sticker" => "i-smile",
            "video" => "i-video",
            "file" => "i-files",
            _ => record.OriginalType switch
            {
                "图片" => "i-image",
                "语音" => "i-audio-wave",
                "表情" => "i-smile",
                "视频" => "i-video",
                "文件" => "i-files",
                _ => "i-message",
            },
        };
        var note = record.MediaFile is not null
            ? (string.IsNullOrWhiteSpace(record.MediaNote) ? $"已保存：{record.MediaFile}" : $"已保存：{record.MediaFile} · {record.MediaNote}")
            : record.MediaNote;
        var fullTitle = string.IsNullOrWhiteSpace(note) ? record.OriginalText : $"{record.OriginalText} · {note}";
        var sb = new StringBuilder();
        sb.Append(lineIndex is null ? "<article class=\"recall-card\">" : $"<article class=\"recall-card\" data-line=\"{lineIndex.Value}\">");
        if (isImage || isVideo)
        {
            var kind = isVideo ? "video" : "image";
            var action = isVideo ? "播放视频" : "查看原图";
            var posterAttr = isVideo && posterUrl is not null ? $" data-poster=\"{Escape(posterUrl)}\"" : "";
            var inner = preview is not null
                ? $"<img src=\"{Escape(preview)}\" alt=\"\" loading=\"lazy\">"
                : $"<svg class=\"icon\"><use href=\"#{icon}\"></use></svg>";
            sb.Append($"<button class=\"recall-thumb recall-thumb-btn{(preview is null ? " is-icon" : "")}\" type=\"button\" data-preview=\"{Escape(mediaUrl!)}\" data-kind=\"{kind}\"{posterAttr} title=\"{action}\" aria-label=\"{action}\">{inner}</button>");
        }
        else if (preview is not null)
            sb.Append($"<div class=\"recall-thumb\"><img src=\"{Escape(preview)}\" alt=\"\" loading=\"lazy\"></div>");
        else
            sb.Append($"<div class=\"recall-thumb is-icon\"><svg class=\"icon\"><use href=\"#{icon}\"></use></svg></div>");
        sb.Append("<div class=\"recall-main\">");
        sb.Append("<div class=\"recall-head\">");
        sb.Append($"<span class=\"recall-conv\" title=\"{Escape(record.Conversation)}\">{Escape(record.Conversation)}</span>");
        sb.Append($"<span class=\"recall-sender\">{Escape(record.Sender)}</span>");
        sb.Append($"<span class=\"badge badge-soft\">{Escape(record.OriginalType)}</span>");
        sb.Append($"<time class=\"recall-time\">{Escape(record.CapturedAt.ToString("HH:mm:ss"))}</time>");
        if (lineIndex is not null)
            sb.Append($"<button class=\"recall-del\" type=\"button\" data-del-line=\"{lineIndex.Value}\" title=\"删除这条记录\" aria-label=\"删除记录\"><svg class=\"icon\"><use href=\"#i-x\"></use></svg></button>");
        sb.Append("</div>");
        var audioUrl = mediaUrl is not null && IsRecallAudioFile(record.MediaFile) ? mediaUrl : null;
        sb.Append("<div class=\"recall-line\">");
        if (audioUrl is not null)
            sb.Append($"<button class=\"recall-play\" type=\"button\" data-src=\"{Escape(audioUrl)}\" title=\"播放语音\" aria-label=\"播放语音\"><svg class=\"icon\"><use href=\"#i-play\"></use></svg></button>");
        sb.Append($"<div class=\"recall-text\" title=\"{Escape(fullTitle)}\"><span class=\"recall-content\">{Escape(record.OriginalText)}</span>");
        if (!string.IsNullOrWhiteSpace(note))
            sb.Append($"<span class=\"recall-note\"> · {Escape(note)}</span>");
        sb.Append("</div></div>");
        sb.Append("</div></article>");
        return sb.ToString();
    }

    public static (int Total, List<string> Cards) GetRecallHistoryPage(string targetDir, int offset, int limit, string? query = null)
    {
        var cards = new List<string>();
        if (string.IsNullOrWhiteSpace(targetDir)) return (0, cards);
        string jsonlPath;
        try
        {
            targetDir = Path.GetFullPath(targetDir);
            jsonlPath = Path.Combine(targetDir, "recalls.jsonl");
        }
        catch
        {
            return (0, cards);
        }
        if (!File.Exists(jsonlPath)) return (0, cards);
        var records = new List<(int Line, RecallRecord Record)>();
        var keyword = query?.Trim() ?? "";
        try
        {
            var lineNo = -1;
            foreach (var raw in File.ReadLines(jsonlPath))
            {
                lineNo++;
                var line = raw.Trim();
                if (line.Length == 0) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    string Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    var capturedText = Str("capturedAt");
                    if (!DateTime.TryParseExact(capturedText, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var capturedAt))
                        capturedAt = DateTime.MinValue;
                    var note = NullIfEmpty(Str("mediaNote"));
                    if (note is not null && note.Contains("不在本地保存语音音频", StringComparison.Ordinal))
                        note = "未捕获到语音音频文件（已被微信清理）";
                    var record = new RecallRecord(
                        CapturedAt: capturedAt,
                        Conversation: Str("conversation"),
                        Sender: Str("sender"),
                        OriginalType: Str("originalType"),
                        OriginalText: Str("originalText"),
                        RecallText: Str("recallText"),
                        OriginalTimestamp: 0,
                        Original: null,
                        MediaFile: NullIfEmpty(Str("mediaFile")),
                        MediaNote: note);
                    if (IsPlaceholderRecall(record)) continue;
                    if (keyword.Length > 0
                        && !record.Conversation.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        && !record.Sender.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        && !record.OriginalText.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        && !record.OriginalType.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        && !record.RecallText.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        && !(record.MediaFile?.Contains(keyword, StringComparison.OrdinalIgnoreCase) ?? false))
                        continue;
                    records.Add((lineNo, record));
                }
                catch
                {
                    // 跳过损坏的记录行。
                }
            }
        }
        catch
        {
            return (0, cards);
        }
        var total = records.Count;
        if (total == 0) return (0, cards);
        var skip = Math.Clamp(offset, 0, total);
        var take = Math.Clamp(limit, 1, 100);
        for (var i = total - 1 - skip; i >= 0 && cards.Count < take; i--)
        {
            var (lineIndex, record) = records[i];
            string? mediaUrl = null;
            string? posterUrl = null;
            if (!string.IsNullOrWhiteSpace(record.MediaFile))
            {
                var full = Path.Combine(targetDir, record.MediaFile.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(full))
                {
                    mediaUrl = RecallHistoryMediaUrl(targetDir, record.MediaFile);
                    if (record.MediaFile.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                    {
                        var poster = Path.ChangeExtension(full, ".jpg");
                        if (File.Exists(poster))
                            posterUrl = RecallHistoryMediaUrl(targetDir, Path.ChangeExtension(record.MediaFile, ".jpg").Replace('\\', '/'));
                    }
                }
            }
            cards.Add(BuildRecallCard(record, mediaUrl, posterUrl, lineIndex));
        }
        return (total, cards);
    }

    public static bool DeleteRecallHistoryLine(string targetDir, int lineIndex)
    {
        if (string.IsNullOrWhiteSpace(targetDir) || lineIndex < 0) return false;
        string root;
        try { root = Path.GetFullPath(targetDir); } catch { return false; }
        var jsonlPath = Path.Combine(root, "recalls.jsonl");
        if (!File.Exists(jsonlPath)) return false;
        try
        {
            var lines = File.ReadAllLines(jsonlPath).ToList();
            if (lineIndex >= lines.Count) return false;
            lines.RemoveAt(lineIndex);
            File.WriteAllLines(jsonlPath, lines, new UTF8Encoding(false));
            RebuildRecallTxt(root, lines);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool ClearRecallHistory(string targetDir)
    {
        if (string.IsNullOrWhiteSpace(targetDir)) return false;
        string root;
        try { root = Path.GetFullPath(targetDir); } catch { return false; }
        if (!Directory.Exists(root)) return false;
        try
        {
            var jsonlPath = Path.Combine(root, "recalls.jsonl");
            if (File.Exists(jsonlPath)) File.Delete(jsonlPath);
            var txtPath = Path.Combine(root, "recalls.txt");
            if (File.Exists(txtPath)) File.Delete(txtPath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void RebuildRecallTxt(string targetDir, IEnumerable<string> jsonlLines)
    {
        var sb = new StringBuilder();
        foreach (var raw in jsonlLines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                var mediaFile = Str("mediaFile");
                var mediaNote = Str("mediaNote");
                var mediaText = mediaFile.Length > 0 ? $"（已保存 {mediaFile}）" : mediaNote.Length > 0 ? $"（{mediaNote}）" : "";
                sb.Append($"[{Str("capturedAt")}] {Str("conversation")} · {Str("sender")}：{Str("originalText")}{mediaText}{Environment.NewLine}");
            }
            catch
            {
                // 跳过无法解析的行。
            }
        }
        File.WriteAllText(Path.Combine(targetDir, "recalls.txt"), sb.ToString(), new UTF8Encoding(false));
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool IsPlaceholderRecall(RecallRecord record) =>
        string.IsNullOrWhiteSpace(record.OriginalType) || record.OriginalType == "未知"
        || string.IsNullOrWhiteSpace(record.OriginalText)
        || record.OriginalText.Contains("未捕获到原消息内容", StringComparison.Ordinal)
        || record.OriginalText.Contains("监听开始前已撤回", StringComparison.Ordinal);

    private static string RecallHistoryMediaUrl(string targetDir, string relativeFile) =>
        $"/api/recall/history/media?target={Uri.EscapeDataString(targetDir)}&file={Uri.EscapeDataString(relativeFile)}";

    private static bool IsRecallImageFile(string? file) =>
        !string.IsNullOrEmpty(file) && Path.GetExtension(file).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp";

    private static bool IsRecallAudioFile(string? file) =>
        !string.IsNullOrEmpty(file) && Path.GetExtension(file).ToLowerInvariant() is ".wav";

    private static string RenderRecallMedia(RecallRecord record, string targetDir)
    {
        if (string.IsNullOrWhiteSpace(record.MediaFile))
            return string.IsNullOrWhiteSpace(record.MediaNote)
                ? ""
                : $"<div class=\"report-note\" style=\"margin:4px 0 0\">{Escape(record.MediaNote)}</div>";
        var sb = new StringBuilder();
        var full = Path.Combine(targetDir, record.MediaFile.Replace('/', Path.DirectorySeparatorChar));
        var ext = Path.GetExtension(full).ToLowerInvariant();
        var preview = ext == ".mp4" ? Path.ChangeExtension(full, ".jpg") : full;
        var previewExt = Path.GetExtension(preview).ToLowerInvariant();
        var mime = previewExt switch { ".jpg" or ".jpeg" => "jpeg", ".png" => "png", ".gif" => "gif", ".webp" => "webp", _ => null };
        if (mime is not null && File.Exists(preview))
        {
            try
            {
                var info = new FileInfo(preview);
                if (info.Length > 0 && info.Length <= 600 * 1024)
                {
                    var bytes = File.ReadAllBytes(preview);
                    sb.Append($"<div style=\"margin:6px 0\"><img src=\"data:image/{mime};base64,{Convert.ToBase64String(bytes)}\" alt=\"撤回内容\" style=\"max-width:180px;max-height:140px;border-radius:8px;border:1px solid var(--border);background:#fff\"></div>");
                }
            }
            catch
            {
                // 预览失败时仅显示文件信息。
            }
        }
        var note = string.IsNullOrWhiteSpace(record.MediaNote) ? record.MediaFile : $"{record.MediaFile} · {record.MediaNote}";
        sb.Append($"<div class=\"report-note\" style=\"margin:2px 0 0\">已保存：{Escape(note)}</div>");
        return sb.ToString();
    }

    private static RecallMedia ExportRecallMedia(WeChatAccount account, ChatMessage original, string targetDir, string? imageKey, byte[]? voiceAudio, Action<string> log)
    {
        try
        {
            return original.CardKind switch
            {
                "image" => ExportRecallImage(account, original, targetDir, imageKey),
                "voice" => ExportRecallVoice(original, voiceAudio, targetDir, log),
                "sticker" => ExportRecallSticker(account, original, targetDir, log),
                "video" when original.TypeCode == 43 => ExportRecallVideo(account, original, targetDir),
                "file" => ExportRecallFile(account, original, targetDir),
                _ => new RecallMedia(null, null),
            };
        }
        catch (Exception ex)
        {
            log($"保存撤回媒体失败：{ex.Message}");
            return new RecallMedia(null, "保存媒体失败");
        }
    }

    private static RecallMedia ExportRecallImage(WeChatAccount account, ChatMessage original, string targetDir, string? imageKey)
    {
        var md5 = original.MediaMd5;
        if (imageKey is null)
            return new RecallMedia(null, string.IsNullOrEmpty(md5) ? "未获取到图片密钥，无法导出原图" : $"未获取到图片密钥，无法导出原图（md5 {md5}）");
        var exported = ImageService.ExportImage(account, imageKey, targetDir, original.Conversation, original.Timestamp, original.MediaSize, original.MediaHdSize, original.MediaThumbSize, md5);
        if (exported is null)
            return new RecallMedia(null, string.IsNullOrEmpty(md5) ? "本地未找到原图或缩略图" : $"本地未找到原图或缩略图（md5 {md5}）");
        var full = Path.Combine(targetDir, exported.Value.Src.Replace('/', Path.DirectorySeparatorChar));
        var dim = ImageService.GetImageSize(full);
        var note = dim is not null ? $"{dim.Value.Width}×{dim.Value.Height} · {FormatSize(exported.Value.Bytes)}" : FormatSize(exported.Value.Bytes);
        return new RecallMedia(exported.Value.Src, note);
    }

    private static RecallMedia ExportRecallVoice(ChatMessage original, byte[]? voiceAudio, string targetDir, Action<string> log)
    {
        if (voiceAudio is null || voiceAudio.Length == 0)
        {
            return new RecallMedia(null, string.IsNullOrWhiteSpace(original.VoiceTranscript)
                ? "本地未找到这条语音的音频文件（可能已被微信清理）"
                : "本地未找到这条语音的音频文件，已保留转写文字");
        }
        var outDir = Path.Combine(targetDir, "voices");
        Directory.CreateDirectory(outDir);
        var stem = $"voice_{original.Timestamp}_{original.LocalId}";
        var silkPath = Path.Combine(outDir, stem + ".silk");
        if (!File.Exists(silkPath) || new FileInfo(silkPath).Length != voiceAudio.Length)
            File.WriteAllBytes(silkPath, voiceAudio);
        var wavPath = Path.Combine(outDir, stem + ".wav");
        try
        {
            var pcm = new SilkDecoder(new SilkDecoderOptions { SampleRate = 24000 }).Decode(voiceAudio);
            WriteWav(wavPath, pcm, 24000);
            return new RecallMedia("voices/" + stem + ".wav", FormatSize(new FileInfo(wavPath).Length));
        }
        catch (Exception ex)
        {
            log($"语音解码失败：{ex.Message}");
            return new RecallMedia("voices/" + stem + ".silk", "原始 SILK 音频（解码失败，未生成 WAV）");
        }
    }

    private static void WriteWav(string path, byte[] pcm, int sampleRate)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var bw = new BinaryWriter(fs);
        var dataLen = pcm.Length;
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataLen);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataLen);
        bw.Write(pcm);
    }

    private static RecallMedia ExportRecallSticker(WeChatAccount account, ChatMessage original, string targetDir, Action<string> log)
    {
        var md5 = original.StickerMd5;
        if (string.IsNullOrEmpty(md5) || md5.Length != 32) return new RecallMedia(null, "表情缺少 md5，无法定位本地文件");
        var decoded = StickerService.DecodeSticker(account, md5, log);
        if (decoded is null) return new RecallMedia(null, $"本地未缓存该表情或无法解码（md5 {md5}）");
        var outDir = Path.Combine(targetDir, "stickers");
        Directory.CreateDirectory(outDir);
        var name = Path.GetFileName(decoded);
        var dest = Path.Combine(outDir, name);
        if (!File.Exists(dest) || new FileInfo(dest).Length != new FileInfo(decoded).Length)
            CopyRecallFile(decoded, dest);
        return new RecallMedia("stickers/" + name, FormatSize(new FileInfo(dest).Length));
    }

    private static RecallMedia ExportRecallVideo(WeChatAccount account, ChatMessage original, string targetDir)
    {
        if (original.MediaSize is not > 0)
            return new RecallMedia(null, "视频信息缺少文件大小，无法定位本地视频");
        var found = MediaService.FindVideo(account, original.MediaSize.Value);
        if (found is null)
            return new RecallMedia(null, string.IsNullOrEmpty(original.MediaMd5) ? "本地未下载该视频" : $"本地未下载该视频（md5 {original.MediaMd5}）");
        var outDir = Path.Combine(targetDir, "videos");
        Directory.CreateDirectory(outDir);
        var stem = Path.GetFileNameWithoutExtension(found.Value.Video);
        var dest = Path.Combine(outDir, stem + ".mp4");
        if (!File.Exists(dest) || new FileInfo(dest).Length != new FileInfo(found.Value.Video).Length)
            CopyRecallFile(found.Value.Video, dest);
        if (found.Value.Cover is not null)
        {
            var poster = Path.Combine(outDir, stem + ".jpg");
            if (!File.Exists(poster) || new FileInfo(poster).Length != new FileInfo(found.Value.Cover).Length)
                CopyRecallFile(found.Value.Cover, poster);
        }
        return new RecallMedia("videos/" + stem + ".mp4", FormatSize(new FileInfo(dest).Length));
    }

    private static RecallMedia ExportRecallFile(WeChatAccount account, ChatMessage original, string targetDir)
    {
        var name = original.CardTitle;
        if (string.IsNullOrWhiteSpace(name)) return new RecallMedia(null, "文件名缺失，无法定位本地文件");
        var root = Path.Combine(account.AccountDir, "msg", "file");
        string? found = null;
        if (Directory.Exists(root))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                {
                    if (!string.Equals(Path.GetFileName(file), name, StringComparison.OrdinalIgnoreCase)) continue;
                    if (original.MediaSize is > 0 && new FileInfo(file).Length != original.MediaSize.Value) continue;
                    found = file;
                    break;
                }
            }
            catch
            {
                // 枚举失败时按未找到处理。
            }
        }
        if (found is null) return new RecallMedia(null, $"本地未找到该文件（{name}）");
        var outDir = Path.Combine(targetDir, "files");
        Directory.CreateDirectory(outDir);
        var safeName = SanitizeFileName(name);
        var dest = Path.Combine(outDir, safeName);
        var idx = 1;
        while (File.Exists(dest) && new FileInfo(dest).Length != new FileInfo(found).Length)
        {
            var stem = Path.GetFileNameWithoutExtension(safeName);
            var ext = Path.GetExtension(safeName);
            dest = Path.Combine(outDir, $"{stem} ({idx++}){ext}");
        }
        if (!File.Exists(dest)) CopyRecallFile(found, dest);
        return new RecallMedia("files/" + Path.GetFileName(dest), FormatSize(new FileInfo(dest).Length));
    }

    private static void CopyRecallFile(string source, string dest)
    {
        if (File.Exists(dest))
        {
            var attr = File.GetAttributes(dest);
            if ((attr & FileAttributes.ReadOnly) != 0) File.SetAttributes(dest, attr & ~FileAttributes.ReadOnly);
        }
        File.Copy(source, dest, overwrite: true);
        try
        {
            var attr = File.GetAttributes(dest);
            if ((attr & FileAttributes.ReadOnly) != 0) File.SetAttributes(dest, attr & ~FileAttributes.ReadOnly);
        }
        catch
        {
            // 去除只读属性失败不影响文件内容。
        }
    }
}
