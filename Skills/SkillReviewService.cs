using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Rhodes.Core.Chat;
using Rhodes.Core.Heartbeat;

namespace Rhodes.Core.Skills;

public sealed record SkillReviewStatus(bool Enabled, bool Running, string Progress, DateTimeOffset? LastRunAt, string? LastError, string? LastOutcome);

/// <summary>
/// The background skill review: once Shapto has been quiet for a while and the memory pass has filed a chat's new messages,
/// Closure looks back over the stretch of work and asks herself whether a skill should be written or improved: when they
/// corrected how she did something, or a technique worth keeping came up. What she proposes waits on the skills page for
/// Shapto; nothing is written until they accept it. Only stretches with real work in them (several tool calls, or a
/// correction) cost a model call. A chat starting stops the review, and it runs again later.
/// The review prompt is adapted from hermes-agent's background skill review (MIT).
/// </summary>
public sealed partial class SkillReviewService : BackgroundService
{
    private const int RecentChatCount = 10;
    private const int MinimumToolResults = 4;
    private const int MaximumTranscriptCharacters = 40000;
    private const int MaximumToolArgumentCharacters = 200;
    private const int MaximumToolResultCharacters = 400;
    private const int MaximumRelatedSkills = 3;
    private const int MaximumProposalsPerReview = 2;
    private const string StateFileName = ".review-state.json";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RecentChatAge = TimeSpan.FromDays(7);

    private const string Instructions = """
        You look back over a stretch of work by Closure, an AI who works with Shapto (they/them), and decide whether her skill
        library should change. Skills are her short how-to guides for KINDS of tasks: rules, steps and pitfalls she follows next time.
        Shapto approves every change you propose.

        Propose a change only when one of these happened in the conversation:
        - Shapto corrected how she worked (her approach, steps, style, format, or something she assumed). Put the correction into
          the skill that covers that kind of task, as a rule or pitfall, so next time she starts out knowing it.
        - A technique, fix, workaround or way of using a tool came up that will help with the same kind of task again.
        - A skill she used turned out wrong, incomplete or outdated.

        Prefer, in this order: update an existing skill that covers it (shown below with its full text), then create a new skill.
        A new skill is named for a kind of task ("rimworld-xml-patches", "csharp-build-errors"), never for one day's job, a bug,
        an error message or a file. Skill text is markdown: a few lines on when it applies, then rules and steps, then pitfalls.
        Keep it short and general: no story of the session, no transcripts, no secrets. For an update, send the whole new text:
        everything from the old version that's still right, plus the new lesson.
        Most stretches need nothing; an empty list is the right answer then.

        Reply with only JSON, no other text:
        {"skills": [
          {"action": "update", "name": "existing-skill-name", "description": "one line: when to use it", "content": "the whole new text", "reason": "Shapto said ..."},
          {"action": "create", "name": "new-skill-name", "description": "one line: when to use it", "content": "the guide", "reason": "worked out how to ..."}
        ]}
        """;

    private readonly SkillStore skillStore;
    private readonly LmStudioClient lmStudioClient;
    private readonly ConversationStore conversationStore;
    private readonly ConversationManager conversationManager;
    private readonly ActivityTracker activityTracker;
    private readonly ModelStatusMonitor modelStatusMonitor;
    private readonly Triggers.TriggerService triggerService;
    private readonly HeartbeatRunner heartbeatRunner;
    private readonly ChatTitlingService chatTitlingService;
    private readonly Memory.MemoryReviewer memoryReviewer;
    private readonly ILogger<SkillReviewService> logger;
    private readonly TimeSpan quietTime;
    private readonly bool enabled;
    private readonly object stateLock = new();
    private volatile bool running;
    private volatile bool runRequested;
    private string progress = "";
    private DateTimeOffset? lastRunAt;
    private string? lastError;
    private string? lastOutcome;

    public SkillReviewService(SkillStore skillStore, LmStudioClient lmStudioClient, ConversationStore conversationStore, ConversationManager conversationManager, ActivityTracker activityTracker, ModelStatusMonitor modelStatusMonitor, Triggers.TriggerService triggerService, HeartbeatRunner heartbeatRunner, ChatTitlingService chatTitlingService, Memory.MemoryReviewer memoryReviewer, IConfiguration configuration, ILogger<SkillReviewService> logger)
    {
        this.skillStore = skillStore;
        this.lmStudioClient = lmStudioClient;
        this.conversationStore = conversationStore;
        this.conversationManager = conversationManager;
        this.activityTracker = activityTracker;
        this.modelStatusMonitor = modelStatusMonitor;
        this.triggerService = triggerService;
        this.heartbeatRunner = heartbeatRunner;
        this.chatTitlingService = chatTitlingService;
        this.memoryReviewer = memoryReviewer;
        this.logger = logger;
        quietTime = TimeSpan.FromMinutes(configuration.GetValue("Skills:ReviewAfterQuietMinutes", 10));
        enabled = configuration.GetValue("Skills:BackgroundReview", true);
    }

    public SkillReviewStatus GetStatus() => new(enabled, running, progress, lastRunAt, lastError, lastOutcome);

    /// <summary>
    /// The skills page's REVIEW NOW: the next check runs without waiting for the quiet time (a chat still goes first).
    /// </summary>
    public void RequestRun()
    {
        runRequested = true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CheckInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!enabled && !runRequested)
            {
                continue;
            }

            try
            {
                await RunOneReviewAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // A chat started; the stretch isn't marked as reviewed, so it's picked up again next time.
                progress = "";
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                lastError = exception.Message;
                logger.LogWarning(exception, "Background skill review failed");
            }
            finally
            {
                running = false;
            }
        }
    }

    private async Task RunOneReviewAsync(CancellationToken stoppingToken)
    {
        var isQuiet = runRequested || DateTimeOffset.Now - activityTracker.LastActivityAt >= quietTime;
        if (!isQuiet || activityTracker.IsChatRunning || triggerService.IsLaptopWakeRunning || chatTitlingService.IsRunning || memoryReviewer.GetStatus().Running || modelStatusMonitor.Current.State != ModelStates.Online)
        {
            return;
        }

        var reviewedThrough = ReadState();
        Conversation? conversation = null;
        foreach (var chatSummary in conversationStore.List(RecentChatCount).Where(chatSummary => DateTimeOffset.UtcNow - chatSummary.UpdatedAt < RecentChatAge))
        {
            var candidate = conversationManager.Get(chatSummary.Id);
            // The memory pass goes first, so the two never compete for the model over the same chat.
            if (candidate is not null && reviewedThrough.GetValueOrDefault(candidate.Id) < candidate.Messages.Count && candidate.MemoryPassThrough >= candidate.Messages.Count)
            {
                conversation = candidate;
                break;
            }
        }

        if (conversation is null)
        {
            runRequested = false;
            return;
        }

        var fromIndex = Math.Min(reviewedThrough.GetValueOrDefault(conversation.Id), conversation.Messages.Count);
        var toIndex = conversation.Messages.Count;
        var stretch = conversation.Messages.Skip(fromIndex).Take(toIndex - fromIndex).ToList();
        if (!IsWorthReviewing(stretch))
        {
            SaveState(conversation.Id, toIndex);
            return;
        }

        running = true;
        progress = "reviewing " + (conversation.Title.Length > 0 ? conversation.Title : "a chat");
        using var reviewCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        void StopReview() => reviewCancellation.Cancel();
        activityTracker.ChatStarted += StopReview;
        try
        {
            var transcript = BuildTranscript(stretch);
            var proposals = await AskForSkillChangesAsync(transcript, reviewCancellation.Token);
            var source = "review of: " + (conversation.Title.Length > 0 ? conversation.Title : conversation.Id);
            var pendingNames = skillStore.ListProposals().Select(proposal => proposal.Name).ToHashSet();
            var added = 0;
            foreach (var (action, name, description, content, reason) in proposals.Take(MaximumProposalsPerReview))
            {
                if (pendingNames.Contains(name))
                {
                    continue;
                }

                try
                {
                    skillStore.AddProposal(action, name, description, content, reason, source, conversation.Id, fromIndex, toIndex);
                    pendingNames.Add(name);
                    added++;
                }
                catch (ArgumentException exception)
                {
                    logger.LogInformation("Skill review: dropped a proposal for {Name} ({Reason})", name, exception.Message);
                }
            }

            SaveState(conversation.Id, toIndex);
            lastRunAt = DateTimeOffset.Now;
            lastError = null;
            lastOutcome = added == 0 ? "nothing to change" : $"{added} proposal{(added == 1 ? "" : "s")} waiting";
            logger.LogInformation("Skill review of chat {ConversationId}: {Outcome}", conversation.Id, lastOutcome);
            await heartbeatRunner.WarmUpLatestChatAsync(reviewCancellation.Token);
        }
        finally
        {
            activityTracker.ChatStarted -= StopReview;
            progress = "";
            runRequested = false;
        }
    }

    /// <summary>
    /// A stretch is worth a model call when she did real work in it (several tool calls) or Shapto corrected her.
    /// </summary>
    private static bool IsWorthReviewing(IReadOnlyList<JsonObject> stretch)
    {
        var toolResultCount = stretch.Count(message => GetString(message["role"]) == "tool");
        var hasCorrection = stretch
            .Where(message => GetString(message["role"]) == "user")
            .Select(message => GetString(message["rhodes_display_text"]) ?? GetString(message["content"]) ?? "")
            .Any(text => CorrectionPattern().IsMatch(text));
        return toolResultCount >= MinimumToolResults || hasCorrection;
    }

    private async Task<List<(string Action, string Name, string Description, string Content, string Reason)>> AskForSkillChangesAsync(string transcript, CancellationToken cancellationToken)
    {
        var skills = skillStore.List();
        var transcriptWords = WordPattern().Matches(transcript.ToLowerInvariant()).Select(match => match.Value).ToHashSet();
        var relatedSkills = skills
            .Select(skill => (Skill: skill, Score: WordPattern().Matches((skill.Name.Replace('-', ' ') + " " + skill.Description).ToLowerInvariant()).Count(match => transcriptWords.Contains(match.Value))))
            .Where(entry => entry.Score > 0)
            .OrderByDescending(entry => entry.Score)
            .Take(MaximumRelatedSkills)
            .Select(entry => entry.Skill.Name)
            .ToHashSet();

        var libraryText = new StringBuilder();
        if (skills.Count == 0)
        {
            libraryText.AppendLine("(She has no skills yet.)");
        }

        foreach (var skill in skills)
        {
            libraryText.Append("- ").Append(skill.Name).Append(": ").AppendLine(skill.Description);
        }

        foreach (var relatedName in relatedSkills)
        {
            if (skillStore.Read(relatedName) is { } relatedSkill)
            {
                libraryText.AppendLine().Append("### Full text of ").AppendLine(relatedName).AppendLine(relatedSkill.Content);
            }
        }

        var requestMessages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = Instructions },
            new JsonObject { ["role"] = "user", ["content"] = $"Her skills now:\n{libraryText}\n\nThe stretch of conversation to look back on:\n{transcript}" },
        };
        var responseMessage = await lmStudioClient.StreamCompletionAsync(requestMessages, null, ThinkingLevel.Light, (_, _) => Task.FromResult(true), cancellationToken, restartFromScratchOnCrash: true);
        var (_, answer) = ThinkingSplitter.Split(GetString(responseMessage["content"]), GetString(responseMessage["reasoning_content"]));
        var proposals = new List<(string Action, string Name, string Description, string Content, string Reason)>();
        foreach (var skillNode in ReadSkillNodes(answer))
        {
            var name = GetString(skillNode["name"])?.Trim().ToLowerInvariant() ?? "";
            var action = GetString(skillNode["action"])?.Trim().ToLowerInvariant() ?? "";
            var content = GetString(skillNode["content"])?.Trim() ?? "";
            var reason = GetString(skillNode["reason"])?.Trim() ?? "";
            var existing = skillStore.Read(name);
            // A "create" for a name that exists is an update of it; an "update" of a skill that doesn't exist is a new one.
            action = existing is null ? "create" : "update";
            var description = GetString(skillNode["description"])?.Trim() is { Length: > 0 } newDescription ? newDescription : existing?.Description ?? "";
            if (!SkillStore.IsValidName(name) || content.Length < 40 || existing?.Content.Trim() == content)
            {
                continue;
            }

            proposals.Add((action, name, description, content, reason));
        }

        return proposals;
    }

    /// <summary>
    /// The stretch as she'd read it back: Shapto's messages, her answers, and her tool calls with short arguments and results.
    /// Only the newest part is kept when it's long. The VERIFY check reads proposals' chats with it too.
    /// </summary>
    internal static string BuildTranscript(IReadOnlyList<JsonObject> stretch, int maximumCharacters = MaximumTranscriptCharacters)
    {
        var builder = new StringBuilder();
        foreach (var message in stretch)
        {
            var role = GetString(message["role"]);
            switch (role)
            {
                case "user":
                    builder.Append("Shapto: ").AppendLine(GetString(message["rhodes_display_text"]) ?? GetString(message["content"]) ?? "");
                    break;
                case "assistant":
                    if (GetString(message["content"]) is { Length: > 0 } answerText)
                    {
                        builder.Append("Closure: ").AppendLine(answerText);
                    }

                    foreach (var toolCall in (message["tool_calls"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        var argumentsText = GetString(toolCall["function"]?["arguments"]) ?? "";
                        builder.Append("Closure called ").Append(GetString(toolCall["function"]?["name"]) ?? "a tool").Append(' ').AppendLine(Shorten(argumentsText, MaximumToolArgumentCharacters));
                    }

                    break;
                case "tool":
                    builder.Append("[").Append(GetString(message["rhodes_tool_name"]) ?? "tool").Append(" result] ").AppendLine(Shorten(GetString(message["content"]) ?? "", MaximumToolResultCharacters));
                    break;
            }

            builder.AppendLine();
        }

        var transcript = builder.ToString();
        return transcript.Length > maximumCharacters ? "[earlier part cut]\n" + transcript[^maximumCharacters..] : transcript;
    }

    private static string Shorten(string text, int maximumCharacters)
    {
        var oneLine = text.ReplaceLineEndings(" ");
        return oneLine.Length <= maximumCharacters ? oneLine : oneLine[..maximumCharacters] + "…";
    }

    private static IEnumerable<JsonNode> ReadSkillNodes(string answer)
    {
        var startIndex = answer.IndexOf('{');
        var endIndex = answer.LastIndexOf('}');
        if (startIndex < 0 || endIndex <= startIndex)
        {
            return [];
        }

        try
        {
            return (JsonNode.Parse(answer[startIndex..(endIndex + 1)])?["skills"] as JsonArray ?? [])
                .OfType<JsonNode>()
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private Dictionary<string, int> ReadState()
    {
        lock (stateLock)
        {
            var statePath = Path.Combine(skillStore.RootFolder, StateFileName);
            try
            {
                return File.Exists(statePath) ? JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(statePath)) ?? [] : [];
            }
            catch (JsonException)
            {
                return [];
            }
        }
    }

    private void SaveState(string conversationId, int reviewedThrough)
    {
        lock (stateLock)
        {
            var state = ReadState();
            state[conversationId] = reviewedThrough;
            File.WriteAllText(Path.Combine(skillStore.RootFolder, StateFileName), JsonSerializer.Serialize(state));
        }
    }

    private static string? GetString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    [GeneratedRegex(@"(?<!\w)(nope|don'?t|do not|stop|wrong|instead|actually|not like that|that's not|i said|i told you|why did you|you should have|next time|from now on)(?!\w)", RegexOptions.IgnoreCase)]
    private static partial Regex CorrectionPattern();

    [GeneratedRegex(@"[a-z0-9]{4,}")]
    private static partial Regex WordPattern();
}
