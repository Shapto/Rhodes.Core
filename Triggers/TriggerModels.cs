using System.Text.Json.Nodes;

namespace Rhodes.Core.Triggers;

/// <summary>
/// One trigger Shapto set up on the Triggers page. Settings holds the kind's own fields (see ITriggerCheck.Fields).
/// Cursor is the check's memory between runs (a log offset, a commit hash, which containers were running).
/// </summary>
public sealed record TriggerDefinition(
    long Id,
    string Name,
    bool Enabled,
    string Kind,
    JsonObject Settings,
    int IntervalMinutes,
    bool CheckOnWake,
    string Action,
    string Prompt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastCheckedAt,
    string? LastState,
    string? LastText,
    DateTimeOffset? LastFiredAt,
    string? Cursor)
{
    /// <summary>
    /// A setting as text, or the fallback when it's missing or blank.
    /// </summary>
    public string GetSetting(string name, string fallback = "")
    {
        var settingNode = Settings[name];
        var settingText = settingNode is JsonValue settingValue && settingValue.TryGetValue<string>(out var text) ? text : settingNode?.ToJsonString();
        return string.IsNullOrWhiteSpace(settingText) ? fallback : settingText.Trim();
    }

    public double GetNumberSetting(string name, double fallback)
    {
        return double.TryParse(GetSetting(name), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : fallback;
    }
}

/// <summary>
/// What the page sends to create or change a trigger.
/// </summary>
public sealed record TriggerInput(string Name, bool Enabled, string Kind, JsonObject? Settings, int IntervalMinutes, bool CheckOnWake, string Action, string? Prompt);

/// <summary>
/// One check of one trigger, and what came of it. Outcome: "none" (didn't fire), "card", "logged", "queued" (waiting for
/// Closure), "merged" (folded into a wake that was already waiting), "done", "failed" or "dropped" (waited over a day).
/// </summary>
public sealed record TriggerRun(long Id, long TriggerId, string TriggerName, DateTimeOffset CheckedAt, string State, bool Fired, string Text, string Outcome, string? Engine, long? TickId);

public static class TriggerStates
{
    public const string Ok = "ok";
    public const string Bad = "bad";
    public const string Error = "error";
}

public static class TriggerActions
{
    /// <summary>
    /// Wake Closure with the finding and the trigger's prompt; she looks into it and leaves a card or a journal entry.
    /// </summary>
    public const string Wake = "wake";

    /// <summary>
    /// Put the finding straight into the brief as a card. No model involved.
    /// </summary>
    public const string Card = "card";

    /// <summary>
    /// Only record it on the Triggers page.
    /// </summary>
    public const string Log = "log";

    public static readonly HashSet<string> All = [Wake, Card, Log];
}

public static class TriggerRunOutcomes
{
    public const string None = "none";
    public const string Card = "card";
    public const string Logged = "logged";
    public const string Queued = "queued";
    public const string Merged = "merged";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Dropped = "dropped";
}

/// <summary>
/// What a check found. Bad with IsEvent fires every time (new log lines, a new commit); bad without it only fires when
/// the trigger wasn't already bad (a disk that's still full doesn't fire again). Error means the check itself couldn't run.
/// </summary>
public sealed record TriggerCheckResult(string State, string Text, string? Cursor, bool IsEvent = false)
{
    public static TriggerCheckResult Ok(string text, string? cursor) => new(TriggerStates.Ok, text, cursor);

    public static TriggerCheckResult Bad(string text, string? cursor, bool isEvent = false) => new(TriggerStates.Bad, text, cursor, isEvent);

    public static TriggerCheckResult Failed(string text, string? cursor) => new(TriggerStates.Error, text, cursor);
}

/// <summary>
/// One field of a kind's settings, as the Triggers page draws it. Type is "text", "number", "select" or "textarea".
/// </summary>
public sealed record TriggerField(string Name, string Label, string Type, string Default, string Help, IReadOnlyList<string>? Options = null);

/// <summary>
/// One kind of check. The page builds its form from Fields, so a new kind shows up there without touching the page.
/// Checks run on the laptop (haven ones over ssh) and must not change anything.
/// </summary>
public interface ITriggerCheck
{
    string Kind { get; }

    string Title { get; }

    string Description { get; }

    IReadOnlyList<TriggerField> Fields { get; }

    /// <summary>
    /// A sensible check interval for a new trigger of this kind, in minutes.
    /// </summary>
    int DefaultIntervalMinutes { get; }

    Task<TriggerCheckResult> RunAsync(TriggerDefinition trigger, CancellationToken cancellationToken);
}

/// <summary>
/// One wake waiting for Closure: the trigger that fired, what it found, and Shapto's instructions for it.
/// </summary>
public sealed record TriggerWake(long RunId, long TriggerId, string TriggerName, string Prompt, string FoundText, DateTimeOffset FiredAt, string Kind = "");
