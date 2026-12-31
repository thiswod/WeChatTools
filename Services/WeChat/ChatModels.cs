namespace WeChatTools.Services.WeChat;

public sealed record ConversationInfo(
    string Username,
    string DisplayName,
    bool IsGroup,
    int MessageCount,
    long LastTimestamp,
    string TableName,
    string DbFile);

public sealed record ChatMessage(
    string Conversation,
    long LocalId,
    long ServerId,
    string SenderUsername,
    string SenderName,
    long Timestamp,
    int TypeCode,
    string TypeLabel,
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

public sealed class ChatSnapshot
{
    public required string Wxid { get; init; }
    public required string AccountDir { get; init; }
    public required Dictionary<string, string> Contacts { get; init; }
    public required List<ConversationInfo> Conversations { get; init; }
    public required Dictionary<string, List<ChatMessage>> MessagesByConversation { get; init; }
    public long TotalMessages { get; init; }
    public int DecryptedDatabases { get; init; }
    public double LoadSeconds { get; init; }
}
