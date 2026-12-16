using System.Text.Json.Nodes;

namespace Rhodes.Core.Chat;

/// <summary>
/// One chat: its messages as the model sees them (plus Rhodes-only "rhodes_" fields), timing and its write lock.
/// </summary>
public sealed class Conversation
{
    public Conversation(string id)
    {
        Id = id;
    }

    public string Id { get; }

    public string Title { get; set; } = "";

    /// <summary>
    /// True once Shapto renames the chat by hand; automatic titling never overwrites it.
    /// </summary>
    public bool TitleIsManual { get; set; }

    /// <summary>
    /// True for a new chat until the model has named it. ChatTitlingService does that once Shapto goes quiet,
    /// so a title request never wipes the cache in the middle of a conversation.
    /// </summary>
    public bool TitlePending { get; set; }

    /// <summary>
    /// This chat's review mode (off, auto, on: see ReviewModes). Null means the dashboard default applies.
    /// </summary>
    public string? ReviewMode { get; set; }

    /// <summary>
    /// The chat's AUTO-APPROVE toggle: when on, her tools run without approval cards, like Claude Code's auto mode.
    /// Read at each approval, so flipping it mid-turn applies to the next card.
    /// </summary>
    public bool AutoApprove { get; set; }

    public const string TalkToA = "a";
    public const string TalkToB = "b";

    /// <summary>
    /// Who this chat talks to: "a" is Closure (on the laptop, or on haven while A's engine is off), "b" is Closure B on haven,
    /// with his own character. Read at the start of each turn.
    /// </summary>
    public string TalkTo { get; set; } = TalkToA;

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;

    public List<JsonObject> Messages { get; } = [];

    /// <summary>
    /// The other versions of Shapto's messages on the shown path, by the message's index (see ConversationBranching).
    /// </summary>
    public Dictionary<int, MessageFork> Forks { get; set; } = [];

    public DateTimeOffset? LastUserMessageAt { get; set; }

    public SemaphoreSlim TurnLock { get; } = new(1, 1);

    public string Summary { get; set; } = "";

    public int SummaryCoversThrough { get; set; }

    public int ToolResultsCollapsedBefore { get; set; }

    /// <summary>
    /// Messages before this index have been through the background memory pass (or the one before compaction).
    /// </summary>
    public int MemoryPassThrough { get; set; }

    public int? LastContextTokens { get; set; }

    public int LastRequestCharacters { get; set; }

    /// <summary>
    /// Of LastRequestCharacters: how much was the system prompt plus summary, and how much was injected memories.
    /// </summary>
    public int LastSystemCharacters { get; set; }

    public int LastMemoryCharacters { get; set; }
}

/// <summary>
/// One message from a page or bot. Regenerate reruns one of Shapto's messages as a new version: EditIndex picks which
/// (default: his last), and a non-empty Message replaces its text, which makes it an edit.
/// </summary>
public sealed record ChatRequest(string Message, string? Client, string? Thinking, string? ConversationId, IReadOnlyList<string>? AttachmentIds, bool? Regenerate, string? Review = null, bool? AutoApprove = null, string? TalkTo = null, int? EditIndex = null);

public sealed record ReviewChoice(string Mode);

public sealed record AutoApproveChoice(bool Enabled);

public sealed record TalkToChoice(string TalkTo);

/// <summary>
/// Numbers for one finished turn: the last model call's prompt and cache, everything generated across all calls.
/// </summary>
public sealed record TurnStatistics(int? PromptTokens, int? CachedTokens, int GeneratedTokens, double? TokensPerSecond, double Seconds, int ModelCalls);

/// <summary>
/// Rough split of the context in tokens: persona plus summary, injected memories, and everything else.
/// </summary>
public sealed record ContextSplit(int System, int Memory, int Chat);

public enum ChatDeleteOutcome
{
    Deleted,
    NotFound,
    Busy,
}

public sealed record TitleRequest(string Title);

public sealed record PinRequest(bool Pinned);

public sealed record ToolStep(string ToolName, string Arguments, string Result);

public sealed record TurnResult(string Reply, string Reasoning, IReadOnlyList<ToolStep> ToolSteps, IReadOnlyList<string> InjectedMemories, double ElapsedSeconds, ThinkingLevel ThinkingLevel, TurnStatistics Statistics);

public sealed record ChatEvent(string Type, string? Text = null, string? ToolName = null, string? Result = null);