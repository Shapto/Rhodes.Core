using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rhodes.Core.Chat;

/// <summary>
/// The versions of one of Shapto's messages, made by editing it or regenerating the reply. The chat's Messages always hold
/// the version being shown (its slot here is null); the others wait here with everything that followed them.
/// </summary>
public sealed class MessageFork
{
    public int ActiveVariant { get; set; }

    public List<ForkVariant?> Variants { get; set; } = [];
}

/// <summary>
/// One stashed version: the messages from the fork onwards as they were, and the forks further down that went with them.
/// </summary>
public sealed class ForkVariant
{
    public List<JsonObject> Messages { get; set; } = [];

    public Dictionary<int, MessageFork> Forks { get; set; } = [];
}

/// <summary>
/// Where the page's ◀ 2/3 ▶ arrows come from. Editing any of Shapto's messages (or regenerating a reply) keeps the old
/// version instead of deleting it: the chat from that message onwards is stashed in a fork, and the new run is a new version.
/// Switching versions swaps the stashed messages back in. Only the shown path is ever sent to the model or searched.
/// Forks inside the compacted part are dropped, since the summary was written from one version only.
/// </summary>
public sealed class ConversationBranching
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly ConversationStore conversationStore;
    private readonly ILogger<ConversationBranching> logger;

    public ConversationBranching(ConversationStore conversationStore, ILogger<ConversationBranching> logger)
    {
        this.conversationStore = conversationStore;
        this.logger = logger;
    }

    public static string Serialize(Dictionary<int, MessageFork> forks) => forks.Count == 0 ? "" : JsonSerializer.Serialize(forks, JsonOptions);

    public static Dictionary<int, MessageFork> Deserialize(string? forksJson)
    {
        if (string.IsNullOrWhiteSpace(forksJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<int, MessageFork>>(forksJson, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// The index of Shapto's last message, or -1. That's the message a plain regenerate reruns.
    /// </summary>
    public static int FindLastUserIndex(Conversation conversation) => conversation.Messages.FindLastIndex(message => GetString(message["role"]) == "user");

    /// <summary>
    /// Why the message at userIndex can't get a new version, or null if it can.
    /// </summary>
    public static string? DescribeWhyNotEditable(Conversation conversation, int userIndex)
    {
        if (userIndex < 0 || userIndex >= conversation.Messages.Count || GetString(conversation.Messages[userIndex]["role"]) != "user")
        {
            return "That isn't one of your messages in this chat.";
        }

        return userIndex < conversation.SummaryCoversThrough ? "That message is in the compacted part of the chat, so it can't be changed anymore." : null;
    }

    /// <summary>
    /// Starts a new version of Shapto's message at userIndex: the current one, and everything after it, is stashed, and the chat
    /// ends just before that message so the turn can run it again. Returns the message's text and file ids.
    /// The caller holds no lock; this takes the turn lock itself.
    /// </summary>
    public async Task<NewVariant> BeginVariantAsync(Conversation conversation, int userIndex, CancellationToken cancellationToken)
    {
        await conversation.TurnLock.WaitAsync(cancellationToken);
        try
        {
            if (DescribeWhyNotEditable(conversation, userIndex) is { } problem)
            {
                throw new InvalidOperationException(problem);
            }

            var userMessage = conversation.Messages[userIndex];
            var messageText = GetString(userMessage["rhodes_display_text"]) ?? "";
            var attachmentIds = (userMessage["rhodes_attachments"] as JsonArray ?? [])
                .Select(attachmentChip => GetString(attachmentChip?["id"]))
                .OfType<string>()
                .ToList();

            if (!conversation.Forks.TryGetValue(userIndex, out var fork))
            {
                fork = new MessageFork { ActiveVariant = 0, Variants = [null] };
                conversation.Forks[userIndex] = fork;
            }

            var previousVariant = fork.ActiveVariant;
            fork.Variants[previousVariant] = TakeTail(conversation, userIndex);
            fork.Variants.Add(null);
            fork.ActiveVariant = fork.Variants.Count - 1;
            AfterTailChanged(conversation, userIndex);
            return new NewVariant(userIndex, previousVariant, messageText, attachmentIds);
        }
        finally
        {
            conversation.TurnLock.Release();
        }
    }

    /// <summary>
    /// Undoes BeginVariantAsync after the new version's turn failed or was stopped: whatever the turn added is dropped and
    /// the version that was shown before comes back, so a rerun that doesn't finish never loses anything.
    /// </summary>
    public async Task AbandonVariantAsync(Conversation conversation, NewVariant newVariant)
    {
        await conversation.TurnLock.WaitAsync(CancellationToken.None);
        try
        {
            if (!conversation.Forks.TryGetValue(newVariant.UserIndex, out var fork) || conversation.Messages.Count < newVariant.UserIndex || fork.Variants[fork.ActiveVariant] is not null)
            {
                logger.LogWarning("Chat {ConversationId}: couldn't put the previous version back; the chat changed in the meantime", conversation.Id);
                return;
            }

            TakeTail(conversation, newVariant.UserIndex);
            fork.Variants.RemoveAt(fork.ActiveVariant);
            RestoreTail(conversation, newVariant.UserIndex, fork, newVariant.PreviousVariant);
            if (fork.Variants.Count == 1)
            {
                conversation.Forks.Remove(newVariant.UserIndex);
            }

            AfterTailChanged(conversation, newVariant.UserIndex);
            logger.LogInformation("Chat {ConversationId}: the new version didn't finish, so the previous one was put back", conversation.Id);
        }
        finally
        {
            conversation.TurnLock.Release();
        }
    }

    /// <summary>
    /// Shows another version of Shapto's message at userIndex. Returns null when it worked, otherwise what went wrong.
    /// Refused while a turn runs in the chat.
    /// </summary>
    public string? SwitchVariant(Conversation conversation, int userIndex, int variantIndex)
    {
        if (!conversation.TurnLock.Wait(0))
        {
            return "Closure is still working in this chat. Wait for her reply, or stop it, first.";
        }

        try
        {
            if (!conversation.Forks.TryGetValue(userIndex, out var fork))
            {
                return "That message has only one version.";
            }

            if (userIndex < conversation.SummaryCoversThrough)
            {
                return "That message is in the compacted part of the chat, so its versions can't be switched anymore.";
            }

            if (variantIndex < 0 || variantIndex >= fork.Variants.Count)
            {
                return "There's no such version.";
            }

            if (variantIndex == fork.ActiveVariant)
            {
                return null;
            }

            fork.Variants[fork.ActiveVariant] = TakeTail(conversation, userIndex);
            RestoreTail(conversation, userIndex, fork, variantIndex);
            AfterTailChanged(conversation, userIndex);
            return null;
        }
        finally
        {
            conversation.TurnLock.Release();
        }
    }

    /// <summary>
    /// Drops the forks the summary now covers. Called after compaction.
    /// </summary>
    public static bool DropCompactedForks(Conversation conversation)
    {
        var compactedForkIndexes = conversation.Forks.Keys.Where(forkIndex => forkIndex < conversation.SummaryCoversThrough).ToList();
        foreach (var forkIndex in compactedForkIndexes)
        {
            conversation.Forks.Remove(forkIndex);
        }

        return compactedForkIndexes.Count > 0;
    }

    /// <summary>
    /// Takes the messages from fromIndex onwards out of the chat, with the forks that sit among them.
    /// </summary>
    private static ForkVariant TakeTail(Conversation conversation, int fromIndex)
    {
        var tail = new ForkVariant { Messages = conversation.Messages.Skip(fromIndex).ToList() };
        conversation.Messages.RemoveRange(fromIndex, conversation.Messages.Count - fromIndex);
        foreach (var forkIndex in conversation.Forks.Keys.Where(forkIndex => forkIndex > fromIndex).ToList())
        {
            tail.Forks[forkIndex] = conversation.Forks[forkIndex];
            conversation.Forks.Remove(forkIndex);
        }

        return tail;
    }

    private static void RestoreTail(Conversation conversation, int fromIndex, MessageFork fork, int variantIndex)
    {
        var variant = fork.Variants[variantIndex] ?? new ForkVariant();
        conversation.Messages.AddRange(variant.Messages);
        foreach (var (forkIndex, innerFork) in variant.Forks)
        {
            conversation.Forks[forkIndex] = innerFork;
        }

        fork.Variants[variantIndex] = null;
        fork.ActiveVariant = variantIndex;
    }

    /// <summary>
    /// Everything that depends on the messages from fromIndex onwards: counters that point past the end, the header's
    /// "last message" time, and the stored copy (messages and forks).
    /// </summary>
    private void AfterTailChanged(Conversation conversation, int fromIndex)
    {
        if (conversation.MemoryPassThrough > fromIndex)
        {
            // The new version gets its own memory pass.
            conversation.MemoryPassThrough = fromIndex;
            conversationStore.SaveMemoryPassThrough(conversation);
        }

        conversation.ToolResultsCollapsedBefore = Math.Min(conversation.ToolResultsCollapsedBefore, conversation.Messages.Count);
        conversation.LastContextTokens = null;
        // Stored too: the tail was replaced, so the old size no longer describes the chat and compaction must measure again.
        conversationStore.SaveContextTokens(conversation);
        var lastUserMessage = conversation.Messages.LastOrDefault(message => GetString(message["role"]) == "user");
        var lastSentAtText = GetString(lastUserMessage?["rhodes_sent_at"]);
        conversation.LastUserMessageAt = lastUserMessage is null ? null : DateTimeOffset.TryParse(lastSentAtText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var lastSentAt) ? lastSentAt : conversation.LastUserMessageAt;

        conversationStore.DeleteMessagesFrom(conversation, fromIndex);
        conversationStore.SaveNewMessages(conversation, fromIndex);
        conversationStore.SaveForks(conversation);
    }

    private static string? GetString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }
}

/// <summary>
/// A version BeginVariantAsync started: where, which version was shown before (to go back to if the turn fails),
/// and the message's text and file ids for the rerun.
/// </summary>
public sealed record NewVariant(int UserIndex, int PreviousVariant, string MessageText, IReadOnlyList<string> AttachmentIds);

public sealed record BranchChoice(int Variant);
