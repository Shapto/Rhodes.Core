using System.Text.Json.Nodes;

namespace Rhodes.Core.Chat;

/// <summary>
/// One message as a page shows it. VariantCount and ActiveVariant are set on Shapto's messages that have more than one
/// version (edited, or the reply regenerated), for the ◀ 2/3 ▶ arrows; 0 otherwise.
/// </summary>
public sealed record DisplayMessage(int Index, string Role, string Text, string? Reasoning, string? ToolName, JsonNode? Attachments, string? SentAt, JsonNode? Statistics, JsonNode? Questions, bool Pinned, string? AnsweredBy = null, int VariantCount = 0, int ActiveVariant = 0);
public sealed record ConversationView(string Id, string Title, string Summary, int SummaryCoversThrough, int? ContextTokens, int ContextLimit, ContextSplit? ContextSplit, IReadOnlyList<DisplayMessage> Messages, string? ReviewMode = null, bool AutoApprove = false, string TalkTo = Conversation.TalkToA);

/// <summary>
/// Hands out one shared Conversation object per chat id, loading it from rhodes.db the first time.
/// </summary>
public sealed class ConversationManager
{
    private readonly ConversationStore conversationStore;
    private readonly Dictionary<string, Conversation> loadedConversations = [];
    private readonly object loadLock = new();

    public ConversationManager(ConversationStore conversationStore)
    {
        this.conversationStore = conversationStore;
    }

    public Conversation Create()
    {
        var conversation = conversationStore.Create();
        lock (loadLock)
        {
            loadedConversations[conversation.Id] = conversation;
        }

        return conversation;
    }

    public Conversation? Get(string conversationId)
    {
        lock (loadLock)
        {
            if (loadedConversations.TryGetValue(conversationId, out var loadedConversation))
            {
                return loadedConversation;
            }

            var conversation = conversationStore.Load(conversationId);
            if (conversation is not null)
            {
                loadedConversations[conversationId] = conversation;
            }

            return conversation;
        }
    }

    /// <summary>
    /// Deletes a chat, unless a turn or compaction is running in it right now.
    /// </summary>
    public ChatDeleteOutcome Delete(string conversationId)
    {
        lock (loadLock)
        {
            if (loadedConversations.TryGetValue(conversationId, out var loadedConversation))
            {
                if (!loadedConversation.TurnLock.Wait(0))
                {
                    return ChatDeleteOutcome.Busy;
                }

                loadedConversations.Remove(conversationId);
                loadedConversation.TurnLock.Release();
            }

            return conversationStore.Delete(conversationId) ? ChatDeleteOutcome.Deleted : ChatDeleteOutcome.NotFound;
        }
    }

    /// <summary>
    /// Scales the last request's character counts to its real token count. Null until the chat has had a reply since the core started.
    /// </summary>
    public static ContextSplit? EstimateContextSplit(Conversation conversation)
    {
        if (conversation.LastContextTokens is not { } usedTokens || conversation.LastRequestCharacters <= 0)
        {
            return null;
        }

        var tokensPerCharacter = (double)usedTokens / conversation.LastRequestCharacters;
        var systemTokens = (int)(conversation.LastSystemCharacters * tokensPerCharacter);
        var memoryTokens = (int)(conversation.LastMemoryCharacters * tokensPerCharacter);
        return new ContextSplit(systemTokens, memoryTokens, Math.Max(0, usedTokens - systemTokens - memoryTokens));
    }

    /// <summary>
    /// What a page shows: the messages with their positions, where the summary begins (so the page can draw the marker),
    /// and how full the context is.
    /// </summary>
    public static ConversationView ToView(Conversation conversation, int contextLimit)
    {
        var displayMessages = conversation.Messages
            .Select((message, index) => new DisplayMessage(
                index,
                GetString(message["role"]) ?? "",
                GetString(message["rhodes_display_text"]) ?? GetString(message["content"]) ?? "",
                GetString(message["rhodes_reasoning"]),
                GetString(message["rhodes_tool_name"]),
                message["rhodes_attachments"]?.DeepClone(),
                GetString(message["rhodes_sent_at"]),
                message["rhodes_statistics"]?.DeepClone(),
                message["rhodes_questions"]?.DeepClone(),
                message["rhodes_pinned"] is JsonValue pinnedValue && pinnedValue.TryGetValue<bool>(out var isPinned) && isPinned,
                GetString(message["rhodes_answered_by"]),
                conversation.Forks.TryGetValue(index, out var fork) ? fork.Variants.Count : 0,
                conversation.Forks.TryGetValue(index, out var shownFork) ? shownFork.ActiveVariant : 0))
            .Where(displayMessage => displayMessage.Text.Length > 0 || displayMessage.Reasoning is not null || displayMessage.Attachments is JsonArray { Count: > 0 } || displayMessage.Questions is not null)
            .ToList();
        return new ConversationView(conversation.Id, conversation.Title, conversation.Summary, conversation.SummaryCoversThrough, conversation.LastContextTokens, contextLimit, EstimateContextSplit(conversation), displayMessages, conversation.ReviewMode, conversation.AutoApprove, conversation.TalkTo);
    }

    /// <summary>
    /// The chat as a Markdown file: the title, the summary of the compacted part, then each message under a heading with its
    /// time. Her replies keep their Markdown; tool steps become one line each, thinking is left out. Only the shown versions.
    /// </summary>
    public static string BuildMarkdown(Conversation conversation)
    {
        var builder = new System.Text.StringBuilder();
        builder.Append("# ").Append(string.IsNullOrWhiteSpace(conversation.Title) ? "Untitled chat" : conversation.Title).Append("\n\n");
        builder.Append("*Exported from Rhodes on ").Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)).Append(".*\n\n");
        if (!string.IsNullOrWhiteSpace(conversation.Summary))
        {
            builder.Append("## Summary of the earlier part\n\n").Append(conversation.Summary.Trim()).Append("\n\n");
        }

        string? lastSpeaker = null;
        foreach (var (message, index) in conversation.Messages.Select((message, index) => (message, index)))
        {
            if (index < conversation.SummaryCoversThrough)
            {
                continue;
            }

            var role = GetString(message["role"]);
            if (role == "user")
            {
                var sentAt = DateTimeOffset.TryParse(GetString(message["rhodes_sent_at"]), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var sentAtTime) ? " · " + sentAtTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) : "";
                builder.Append("## Shapto").Append(sentAt).Append("\n\n");
                builder.Append((GetString(message["rhodes_display_text"]) ?? GetString(message["content"]) ?? "").Trim()).Append("\n\n");
                if (message["rhodes_attachments"] is JsonArray { Count: > 0 } attachmentChips)
                {
                    var fileNames = attachmentChips.Select(attachmentChip => GetString(attachmentChip?["fileName"])).OfType<string>();
                    builder.Append("*Attached: ").Append(string.Join(", ", fileNames)).Append("*\n\n");
                }

                lastSpeaker = "user";
            }
            else if (role == "assistant")
            {
                var answerText = (GetString(message["content"]) ?? "").Trim();
                if (answerText.Length == 0)
                {
                    continue;
                }

                if (lastSpeaker != "closure")
                {
                    var speaker = GetString(message["rhodes_answered_by"]) == "b" ? "Closure B" : "Closure";
                    builder.Append("## ").Append(speaker).Append("\n\n");
                    lastSpeaker = "closure";
                }

                builder.Append(answerText).Append("\n\n");
            }
            else if (role == "tool" && GetString(message["rhodes_tool_name"]) is { } toolName)
            {
                if (lastSpeaker != "closure")
                {
                    builder.Append("## Closure\n\n");
                    lastSpeaker = "closure";
                }

                builder.Append("> *used `").Append(toolName).Append("`*\n\n");
            }
        }

        return builder.ToString().TrimEnd() + "\n";
    }

    /// <summary>
    /// Pins or unpins one of Shapto's messages or one of her answers. Pinned messages survive compaction word for word.
    /// Returns false when the index isn't a pinnable message, or a turn is running in the chat.
    /// </summary>
    public bool SetPinned(Conversation conversation, int messageIndex, bool pinned)
    {
        if (messageIndex < 0 || messageIndex >= conversation.Messages.Count || GetString(conversation.Messages[messageIndex]["role"]) is not ("user" or "assistant") || !conversation.TurnLock.Wait(0))
        {
            return false;
        }

        try
        {
            if (pinned)
            {
                conversation.Messages[messageIndex]["rhodes_pinned"] = true;
            }
            else
            {
                conversation.Messages[messageIndex].Remove("rhodes_pinned");
            }

            conversationStore.SaveMessage(conversation, messageIndex);
            return true;
        }
        finally
        {
            conversation.TurnLock.Release();
        }
    }

    private static string? GetString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }
}