using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rhodes.Core.Approvals;
using Rhodes.Core.Chat;
using Rhodes.Core.Engines;
using Rhodes.Core.Tools;
using Rhodes.Core.Triggers;

namespace Rhodes.Core.Heartbeat;

/// <summary>
/// Runs one wake: a trigger Shapto set up fired, and Closure gets what it found plus his instructions for it.
/// She looks into it with read-only tools (haven's status and logs included), then leaves a card, a journal entry,
/// or, only if the problem already went away, nothing, saying what she checked. Each wake is logged as a tick,
/// so the home page's "while you were away" list shows it. Runs on haven's engine (Closure B) when it's up, else on the laptop.
/// </summary>
public sealed class HeartbeatRunner
{
    private const int MaximumToolSteps = 8;
    private const int RecentJournalCount = 3;
    private const int JournalWakeRecentEntries = 5;
    private const int JournalWakeRecentChats = 5;
    private const int MaximumMessageCharacters = 300;
    private const int MaximumAnswerCharacters = 4000;
    private const int MaximumFoundCharacters = 5000;

    private static readonly string[] OfflineToolNames =
    [
        "search_memory", "search_chats", "read_chat", "search_document", "read_document",
        "search_knowledge", "read_knowledge", "list_files", "read_file", "haven_status", "haven_containers",
    ];

    private static readonly string[] WebToolNames = ["web_search", "web_fetch"];

    private readonly LmStudioClient lmStudioClient;
    private readonly HeartbeatStore heartbeatStore;
    private readonly ConversationStore conversationStore;
    private readonly ConversationManager conversationManager;
    private readonly ChatLoop chatLoop;
    private readonly IReadOnlyList<ICoreTool> wakeTools;
    private readonly string personaPath;
    private readonly ApprovalService approvalService;
    private readonly ILogger<HeartbeatRunner> logger;

    public HeartbeatRunner(LmStudioClient lmStudioClient, HeartbeatStore heartbeatStore, ConversationStore conversationStore, ConversationManager conversationManager, ChatLoop chatLoop, ApprovalService approvalService, IEnumerable<ICoreTool> coreTools, string personaPath, bool allowWeb, ILogger<HeartbeatRunner> logger)
    {
        this.approvalService = approvalService;
        this.lmStudioClient = lmStudioClient;
        this.heartbeatStore = heartbeatStore;
        this.conversationStore = conversationStore;
        this.conversationManager = conversationManager;
        this.chatLoop = chatLoop;
        this.personaPath = personaPath;
        this.logger = logger;

        // Tools that look things up. Memory changes and file writes are never offered here; anything else that needs
        // approval (restarting a container) only runs under an "always allow" rule, since nobody can be asked.
        var allowedNames = allowWeb ? OfflineToolNames.Concat(WebToolNames).ToHashSet() : OfflineToolNames.ToHashSet();
        wakeTools = coreTools
            .Where(coreTool => allowedNames.Contains(coreTool.Name))
            .ToList();
        AllowWeb = allowWeb;
    }

    public bool AllowWeb { get; }

    /// <summary>
    /// Runs one wake. endpoint is haven's engine, or null for the laptop's. Throws HttpRequestException (or
    /// InvalidOperationException from the engine) when haven fails, so the caller can mark it down and queue the wake again.
    /// </summary>
    public async Task<HeartbeatTick> RunWakeAsync(TriggerWake wake, EngineEndpoint? endpoint, CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.Now;
        var stopwatch = Stopwatch.StartNew();
        var engineName = endpoint?.Name ?? "laptop";
        var tickLabel = $"{wake.TriggerName} · on {engineName}";
        var tickId = heartbeatStore.StartTick(tickLabel, startedAt);
        var isJournalWake = wake.Kind == Triggers.JournalCheck.JournalKind;
        var journalTool = new WriteJournalTool(heartbeatStore, tickId, isJournalWake ? WriteJournalTool.JournalWakeEntryCharacters : WriteJournalTool.ShortEntryCharacters);
        var cardTool = new LeaveCardTool(heartbeatStore, tickId, ignoreCardLimit: true);
        // A journal wake is for writing: the lookup tools and the pen, no cards.
        var tickTools = isJournalWake ? wakeTools.Append(journalTool).ToList() : wakeTools.Append(journalTool).Append(cardTool).ToList();
        var journalNudged = false;
        var toolDefinitions = BuildToolDefinitions(tickTools);
        var steps = new List<ToolStep>();
        int? promptTokens = null;

        try
        {
            var systemPrompt = await SystemPrompt.LoadAsync(personaPath, cancellationToken);
            var requestMessages = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = isJournalWake ? BuildJournalPrompt(wake, startedAt, engineName) : BuildWakePrompt(wake, startedAt, engineName) },
            };
            var completedCalls = new HashSet<string>();
            var note = "";

            for (var stepNumber = 0; stepNumber <= MaximumToolSteps; stepNumber++)
            {
                var offerTools = stepNumber < MaximumToolSteps;
                var answerCharacters = 0;
                // A copy each step: the client attaches the list to its request body, and a JSON node can only have one parent.
                var responseMessage = await lmStudioClient.StreamCompletionAsync(
                    (JsonArray)requestMessages.DeepClone(),
                    offerTools ? (JsonArray)toolDefinitions.DeepClone() : null,
                    isJournalWake ? ThinkingLevel.Full : ThinkingLevel.Light,
                    (deltaKind, deltaText) =>
                    {
                        answerCharacters += deltaKind == LmStudioClient.ContentDelta ? deltaText.Length : 0;
                        return Task.FromResult(answerCharacters <= MaximumAnswerCharacters);
                    },
                    cancellationToken,
                    endpoint: endpoint);
                promptTokens = GetInteger(responseMessage["rhodes_prompt_tokens"]) ?? promptTokens;

                var (_, answer) = ThinkingSplitter.Split(GetString(responseMessage["content"]), GetString(responseMessage["reasoning_content"]));
                var toolCalls = responseMessage["tool_calls"] as JsonArray;
                if (offerTools && toolCalls is { Count: > 0 })
                {
                    requestMessages.Add(new JsonObject
                    {
                        ["role"] = "assistant",
                        ["content"] = answer,
                        ["tool_calls"] = toolCalls.DeepClone(),
                    });
                    foreach (var toolCall in toolCalls)
                    {
                        var (toolName, argumentsText) = ReadToolCall(toolCall!);
                        var callKey = toolName + "\n" + argumentsText;
                        var result = completedCalls.Add(callKey) ? await RunToolAsync(tickTools, toolName, argumentsText, cancellationToken) : "You already made this exact call; use the result above.";
                        steps.Add(new ToolStep(toolName, argumentsText, result));
                        requestMessages.Add(new JsonObject
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = GetString(toolCall!["id"]),
                            ["content"] = result,
                        });
                    }

                    continue;
                }

                if (isJournalWake && !journalTool.EntryWritten && !journalNudged && stepNumber < MaximumToolSteps)
                {
                    // Woken to write: an answer in place of an entry gets one reminder to put it in the journal.
                    journalNudged = true;
                    requestMessages.Add(new JsonObject { ["role"] = "assistant", ["content"] = answer });
                    requestMessages.Add(new JsonObject { ["role"] = "user", ["content"] = "You haven't written the entry yet. Put it in your journal now with write_journal, then end with one short line." });
                    continue;
                }

                note = answer;
                break;
            }

            var usedTool = steps.Any(step => step.ToolName != journalTool.Name && step.ToolName != cardTool.Name);
            var outcome = cardTool.CardLeft ? HeartbeatOutcomes.Card : journalTool.EntryWritten ? HeartbeatOutcomes.Journal : usedTool ? HeartbeatOutcomes.Looked : HeartbeatOutcomes.Nothing;
            var shownNote = ShortenNote(note, outcome);
            heartbeatStore.FinishTick(tickId, stopwatch.Elapsed.TotalSeconds, outcome, shownNote, steps, promptTokens);
            logger.LogInformation("Wake {TickId} ({Trigger}, on {Engine}): {Outcome} in {Seconds:0.0} s · {Note}", tickId, wake.TriggerName, engineName, outcome, stopwatch.Elapsed.TotalSeconds, shownNote);
            return new HeartbeatTick(tickId, startedAt, stopwatch.Elapsed.TotalSeconds, tickLabel, outcome, shownNote, steps, promptTokens);
        }
        catch (OperationCanceledException)
        {
            heartbeatStore.FinishTick(tickId, stopwatch.Elapsed.TotalSeconds, HeartbeatOutcomes.Interrupted, "Stopped to make room for a chat; it will run again.", steps, promptTokens);
            logger.LogInformation("Wake {TickId} stopped for a chat", tickId);
            throw;
        }
        catch (Exception exception) when (endpoint is not null && exception is HttpRequestException or InvalidOperationException or IOException)
        {
            heartbeatStore.FinishTick(tickId, stopwatch.Elapsed.TotalSeconds, HeartbeatOutcomes.Interrupted, "haven's engine stopped answering; it will run again.", steps, promptTokens);
            throw;
        }
        catch (Exception exception)
        {
            heartbeatStore.FinishTick(tickId, stopwatch.Elapsed.TotalSeconds, HeartbeatOutcomes.Failed, exception.Message, steps, promptTokens);
            logger.LogWarning(exception, "Wake {TickId} failed", tickId);
            return new HeartbeatTick(tickId, startedAt, stopwatch.Elapsed.TotalSeconds, tickLabel, HeartbeatOutcomes.Failed, exception.Message, steps, promptTokens);
        }
    }

    /// <summary>
    /// A wake on the laptop replaced the chat in llama-server's single cache slot. Re-reading the most recent chat now means
    /// Shapto's next message there is answered at normal speed instead of re-reading everything first.
    /// </summary>
    public async Task WarmUpLatestChatAsync(CancellationToken cancellationToken)
    {
        var latestSummary = conversationStore.List(1).FirstOrDefault();
        var conversation = latestSummary is null ? null : conversationManager.Get(latestSummary.Id);
        if (conversation is null || conversation.Messages.Count == 0 || !await conversation.TurnLock.WaitAsync(0, cancellationToken))
        {
            return;
        }

        try
        {
            await chatLoop.WarmUpCacheAsync(conversation, cancellationToken);
        }
        finally
        {
            conversation.TurnLock.Release();
        }
    }

    /// <summary>
    /// What she wakes up to. It goes in the user message so the system prompt stays her normal persona.
    /// There's always a reason to be awake now, so "nothing" isn't offered as a normal answer.
    /// </summary>
    private string BuildWakePrompt(TriggerWake wake, DateTimeOffset now, string engineName)
    {
        var builder = new StringBuilder();
        builder.Append('[').Append(now.ToString("dddd yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append(" · woken by a trigger · running on ").Append(engineName).AppendLine("]");
        builder.AppendLine("Shapto isn't here and nobody is waiting for a reply. You were woken because a trigger he set up fired.");
        builder.AppendLine();
        builder.Append("Trigger: \"").Append(wake.TriggerName).Append("\", fired ").Append(DescribeAge(now, wake.FiredAt)).AppendLine(" ago.");
        builder.AppendLine("What it found:");
        builder.AppendLine(wake.FoundText.Length > MaximumFoundCharacters ? wake.FoundText[..MaximumFoundCharacters] + "\n[…]" : wake.FoundText);
        if (wake.Prompt.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine("Shapto's instructions for this trigger:");
            builder.AppendLine(wake.Prompt);
        }

        AppendLatestChat(builder, now);
        AppendJournal(builder);
        AppendBrief(builder);

        var lookupTools = string.Join(", ", wakeTools.Select(wakeTool => wakeTool.Name));
        builder.AppendLine();
        builder.AppendLine("What to do:");
        builder.AppendLine($"1. Look into it first ({lookupTools}): check what the finding says is really so, and find the cause if you can. Quote what you saw; don't guess.");
        builder.AppendLine("2. If Shapto should know or do something, leave one card with leave_card: what happened, what you found, and the next step. Cards from triggers always get into the brief.");
        builder.AppendLine("3. If it's only worth remembering (it fixed itself, or it's a pattern you're starting to see), write one journal entry with write_journal instead.");
        builder.AppendLine("Ending with neither is only right when you checked and it has already gone away; then your last line says what you checked.");
        builder.AppendLine("You can't message Shapto, change memories or files, or restart things from here, so don't claim you did. Don't invent events.");
        builder.AppendLine("End with one short line saying what you did, like \"Left a card: /DATA at 93%, mostly Minecraft backups.\"");
        return builder.ToString();
    }

    /// <summary>
    /// What she wakes up to when she's woken to write in her journal: the last few chats, her recent entries (so she
    /// doesn't repeat herself) and Shapto's prompt if he gave one. No finding to look into.
    /// </summary>
    private string BuildJournalPrompt(TriggerWake wake, DateTimeOffset now, string engineName)
    {
        var builder = new StringBuilder();
        builder.Append('[').Append(now.ToString("dddd yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append(" · journal time · running on ").Append(engineName).AppendLine("]");
        builder.AppendLine("Shapto isn't here and nobody is waiting for a reply. You were woken to write in your journal.");
        if (wake.Prompt.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine("Shapto's note for this entry:");
            builder.AppendLine(wake.Prompt);
        }

        AppendRecentChats(builder, now);
        var journalEntries = heartbeatStore.ListJournal(JournalWakeRecentEntries);
        builder.AppendLine();
        if (journalEntries.Count == 0)
        {
            builder.AppendLine("This is your first journal entry.");
        }
        else
        {
            builder.AppendLine("Your latest journal entries, newest first (build on them; don't repeat them):");
            foreach (var journalEntry in journalEntries)
            {
                builder.Append("- ").Append(journalEntry.WrittenAt.ToString("ddd dd MMM HH:mm", CultureInfo.InvariantCulture)).Append(": ").AppendLine(Shorten(journalEntry.Text, 600));
            }
        }

        var lookupTools = string.Join(", ", wakeTools.Select(wakeTool => wakeTool.Name));
        builder.AppendLine();
        builder.AppendLine("What to do:");
        builder.AppendLine($"1. Look back first if you want to ({lookupTools}): reread a chat, check what you remember, look at something you worked on.");
        builder.AppendLine("2. Then write one entry with write_journal, in your own voice, as a note to yourself: what happened since your last entry, what you made of it, what you're wondering about or want to try. Up to about 400 words.");
        builder.AppendLine("It's yours, not a report to Shapto (he can read it, though): no to-do lists, no questions for him, no summaries of chats for their own sake. Only write about things that really happened; don't invent events.");
        builder.AppendLine("You can't message Shapto, change memories or files from here.");
        builder.AppendLine("End with one short line about what you wrote about.");
        return builder.ToString();
    }

    /// <summary>
    /// The last few chats, a line each with what Shapto last said: what a journal entry can look back on.
    /// </summary>
    private void AppendRecentChats(StringBuilder builder, DateTimeOffset now)
    {
        var recentSummaries = conversationStore.List(JournalWakeRecentChats);
        if (recentSummaries.Count == 0)
        {
            return;
        }

        builder.AppendLine();
        builder.AppendLine("Recent chats (read_chat has the whole thing):");
        foreach (var chatSummary in recentSummaries)
        {
            var conversation = conversationManager.Get(chatSummary.Id);
            var lastUserMessage = conversation?.Messages.LastOrDefault(message => GetString(message["role"]) == "user");
            builder.Append("- \"").Append(chatSummary.Title.Length == 0 ? "untitled" : chatSummary.Title).Append("\" (id ").Append(chatSummary.Id).Append("), ").Append(DescribeAge(now, chatSummary.UpdatedAt.ToLocalTime())).Append(" ago");
            builder.AppendLine(lastUserMessage is null ? "" : ". He last said: " + Shorten(GetString(lastUserMessage["rhodes_display_text"]) ?? "", MaximumMessageCharacters));
        }
    }

    /// <summary>
    /// The newest chat in two lines, so a wake can connect to what Shapto was just doing ("the build you were fixing").
    /// </summary>
    private void AppendLatestChat(StringBuilder builder, DateTimeOffset now)
    {
        var latestSummary = conversationStore.List(1).FirstOrDefault();
        var conversation = latestSummary is null ? null : conversationManager.Get(latestSummary.Id);
        var lastUserMessage = conversation?.Messages.LastOrDefault(message => GetString(message["role"]) == "user");
        if (latestSummary is null || lastUserMessage is null)
        {
            return;
        }

        builder.AppendLine();
        builder.Append("For context, Shapto's latest chat: \"").Append(latestSummary.Title.Length == 0 ? "untitled" : latestSummary.Title).Append("\", ").Append(DescribeAge(now, latestSummary.UpdatedAt.ToLocalTime())).AppendLine(" ago.");
        builder.Append("He last said: ").AppendLine(Shorten(GetString(lastUserMessage["rhodes_display_text"]) ?? "", MaximumMessageCharacters));
    }

    private void AppendJournal(StringBuilder builder)
    {
        var journalEntries = heartbeatStore.ListJournal(RecentJournalCount);
        if (journalEntries.Count == 0)
        {
            return;
        }

        builder.AppendLine();
        builder.AppendLine("Your latest journal entries (don't repeat them):");
        foreach (var journalEntry in journalEntries)
        {
            builder.Append("- ").Append(journalEntry.WrittenAt.ToString("ddd dd MMM HH:mm", CultureInfo.InvariantCulture)).Append(": ").AppendLine(Shorten(journalEntry.Text, MaximumMessageCharacters));
        }
    }

    /// <summary>
    /// The brief as it stands, plus what Shapto thought of earlier cards, so she leaves more of what helps and less of what doesn't.
    /// </summary>
    private void AppendBrief(StringBuilder builder)
    {
        var activeCards = heartbeatStore.ListActiveBriefCards();
        builder.AppendLine();
        builder.AppendLine(activeCards.Count == 0 ? "The morning brief is empty." : $"The morning brief has {activeCards.Count} cards (don't repeat one that's already there):");
        foreach (var activeCard in activeCards)
        {
            builder.Append("- \"").Append(activeCard.Title).AppendLine("\"");
        }

        var ratedCards = heartbeatStore.ListRatedBriefCards(6);
        var usefulTitles = ratedCards.Where(card => card.Status != BriefCardStatuses.NotUseful).Select(card => "\"" + card.Title + "\"").ToList();
        var notUsefulTitles = ratedCards.Where(card => card.Status == BriefCardStatuses.NotUseful).Select(card => "\"" + card.Title + "\"").ToList();
        if (usefulTitles.Count > 0)
        {
            builder.Append("Shapto found these useful: ").AppendLine(string.Join(", ", usefulTitles));
        }

        if (notUsefulTitles.Count > 0)
        {
            builder.Append("Shapto didn't find these useful: ").AppendLine(string.Join(", ", notUsefulTitles));
        }
    }

    private async Task<string> RunToolAsync(IReadOnlyList<ICoreTool> tickTools, string toolName, string argumentsText, CancellationToken cancellationToken)
    {
        var tool = tickTools.FirstOrDefault(candidateTool => candidateTool.Name == toolName);
        if (tool is null)
        {
            return $"Error: \"{toolName}\" isn't available during a wake. Available: {string.Join(", ", tickTools.Select(candidateTool => candidateTool.Name))}.";
        }

        try
        {
            using var argumentsDocument = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsText) ? "{}" : argumentsText);
            // Nobody can be asked during a wake, so anything that needs approval only runs if Shapto has "always allowed" it.
            var refusal = await approvalService.CheckToolAsync(tool, argumentsDocument.RootElement, null, cancellationToken);
            return refusal ?? await tool.ExecuteAsync(argumentsDocument.RootElement, cancellationToken);
        }
        catch (JsonException)
        {
            return "Error: the arguments weren't valid JSON. Call again with a JSON object.";
        }
        catch (ToolArgumentException exception)
        {
            return $"Error: {exception.Message}";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Wake tool {ToolName} failed", toolName);
            return $"Error: the tool failed ({exception.Message}).";
        }
    }

    /// <summary>
    /// Her closing line for the away log. If she wrote more than one line, the last one is kept, since that's where
    /// the prompt asks for it; if she wrote nothing, the outcome speaks for itself.
    /// </summary>
    private static string ShortenNote(string note, string outcome)
    {
        var closingLine = note.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        if (closingLine.Length == 0)
        {
            return outcome == HeartbeatOutcomes.Card ? "Left a card in the brief." : outcome == HeartbeatOutcomes.Journal ? "Wrote in her journal." : outcome == HeartbeatOutcomes.Looked ? "Looked into it; it had gone away." : "Ended without looking into it.";
        }

        return Shorten(closingLine, 200);
    }

    private static string Shorten(string text, int maximumCharacters)
    {
        var singleLine = string.Join(' ', text.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return singleLine.Length > maximumCharacters ? singleLine[..maximumCharacters].TrimEnd() + "…" : singleLine;
    }

    private static string DescribeAge(DateTimeOffset now, DateTimeOffset then)
    {
        var age = now - then;
        return age.TotalHours < 1 ? $"{Math.Max(1, (int)age.TotalMinutes)} min" : age.TotalDays < 1 ? $"{(int)age.TotalHours} h" : (int)age.TotalDays == 1 ? "1 day" : $"{(int)age.TotalDays} days";
    }

    private static (string ToolName, string ArgumentsText) ReadToolCall(JsonNode toolCall)
    {
        var toolName = GetString(toolCall["function"]?["name"]) ?? "";
        var argumentsNode = toolCall["function"]?["arguments"];
        var argumentsText = argumentsNode is JsonValue argumentsValue && argumentsValue.TryGetValue<string>(out var argumentsString) ? argumentsString : argumentsNode?.ToJsonString() ?? "{}";
        return (toolName, argumentsText);
    }

    private static JsonArray BuildToolDefinitions(IEnumerable<ICoreTool> coreTools)
    {
        var definitions = new JsonArray();
        foreach (var coreTool in coreTools)
        {
            definitions.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = coreTool.Name,
                    ["description"] = coreTool.Description,
                    ["parameters"] = coreTool.ParametersSchema,
                },
            });
        }

        return definitions;
    }

    private static string? GetString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    private static int? GetInteger(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
    }
}
