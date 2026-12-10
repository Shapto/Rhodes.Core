using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Rhodes.Core.Chat;
using Rhodes.Core.Heartbeat;

namespace Rhodes.Core.Skills;

/// <summary>
/// What a VERIFY or FIX FROM CHECK click got: the result for the page (the stored check, or the rewritten proposal), or why
/// there is none (Problem, with the HTTP status the page should get).
/// </summary>
public sealed record SkillCheckOutcome(object? Result, string? Problem, int StatusCode);

/// <summary>
/// The skills page's VERIFY button: a second look at a proposed skill before Shapto accepts it. A fresh model call that
/// didn't write the skill reads it next to the chat it came from and reports which claims the chat backs up, which it
/// doesn't, anything risky (approvals, deleting, sudo, secrets, haven), a description that's too broad or too narrow, and
/// overlap with her other skills. Rhodes itself checks that the paths the skill names exist on this computer.
/// It's the same model that wrote the skill, so it catches things the chat contradicts, not every mistake; Shapto still
/// decides. FIX FROM CHECK then rewrites the proposal from the check's findings (dropping what the chat doesn't back up and
/// anything risky), and the rewrite waits on the page like the original. A chat starting stops either, so they never hold
/// up a conversation.
/// </summary>
public sealed partial class SkillVerifier
{
    private const int MaximumTranscriptCharacters = 60000;
    private const int MaximumFindings = 8;
    private const int ConversationSearchCount = 200;
    private const string SourcePrefix = "review of: ";
    private static readonly string[] CheckedPathRoots = ["/home/", "/mnt/", "/media/", "/etc/", "/usr/", "/opt/", "/var/", "/srv/", "/tmp/", "/root/", "/DATA/"];
    private static readonly string[] Verdicts = ["looks right", "check", "wrong"];
    private static readonly string[] FindingKinds = ["supported", "unsupported", "risky", "scope", "duplicate"];

    private const string Instructions = """
        You check a skill that was proposed for Closure's skill library, before Shapto (they/them) decides whether to accept it.
        Closure is an AI who works with Shapto; skills are her short how-to guides for kinds of tasks. You did not write this
        skill. Be skeptical and compare it with the conversation it came from, which is your evidence.

        Look for:
        - supported: what the conversation clearly backs up (say briefly what in the conversation shows it).
        - unsupported: rules, facts, paths, commands, settings or "Shapto said" claims the conversation doesn't back up, or a
          one-off remark or a single case stretched into a general rule.
        - risky: anything that would have her skip or reduce approvals, delete things, use sudo or root, handle passwords,
          keys or other secrets, reach haven, or act without asking where Shapto would normally approve first.
        - scope: a description so broad it would load for unrelated tasks, or so narrow it's about one day's job.
        - duplicate: overlap with one of her existing skills (listed below).
        For an update, judge mainly what changed from the current version.

        Verdict: "looks right" when nothing is unsupported or risky; "check" when some details are unsupported or the scope is
        off; "wrong" when the main lesson isn't backed up by the conversation or anything is risky. Without the conversation,
        never answer "looks right": say "check" and judge only risk, scope and duplicates.

        Reply with only JSON, no other text, at most eight findings of one or two sentences each:
        {"verdict": "check", "summary": "one sentence for Shapto", "findings": [{"kind": "unsupported", "text": "..."}]}
        """;

    private const string ReviseInstructions = """
        You rewrite a skill that was proposed for Closure's skill library, using the findings of a check that compared it with
        the conversation it came from. Closure is an AI who works with Shapto (they/them); skills are her short how-to guides
        for kinds of tasks. Shapto still approves the result.

        - Keep everything the check found backed up, in the same words where they're fine.
        - For each "not backed up" finding: remove the claim, or narrow it to exactly what the conversation shows. Never keep
          an unverified fact as a rule; if it's worth knowing, say plainly that it is unverified and how to check it.
        - Remove every "risky" rule outright.
        - Fix the description for each "scope" finding. For a "duplicate" finding, keep only what the other skill lacks.
        - Resolve contradictions instead of hedging both ways.
        Keep the same markdown shape (when it applies, rules and steps, pitfalls), short and general, with no story of the session.

        Reply with only JSON, no other text:
        {"description": "one line: when to use it", "content": "the whole new text"}
        """;

    private readonly SkillStore skillStore;
    private readonly LmStudioClient lmStudioClient;
    private readonly ConversationStore conversationStore;
    private readonly ConversationManager conversationManager;
    private readonly ActivityTracker activityTracker;
    private readonly ModelStatusMonitor modelStatusMonitor;
    private readonly ILogger<SkillVerifier> logger;
    private readonly Tools.HavenConnection? havenConnection;
    private readonly SemaphoreSlim verifyGate = new(1, 1);

    public SkillVerifier(SkillStore skillStore, LmStudioClient lmStudioClient, ConversationStore conversationStore, ConversationManager conversationManager, ActivityTracker activityTracker, ModelStatusMonitor modelStatusMonitor, ILogger<SkillVerifier> logger, Tools.HavenConnection? havenConnection = null)
    {
        this.havenConnection = havenConnection;
        this.skillStore = skillStore;
        this.lmStudioClient = lmStudioClient;
        this.conversationStore = conversationStore;
        this.conversationManager = conversationManager;
        this.activityTracker = activityTracker;
        this.modelStatusMonitor = modelStatusMonitor;
        this.logger = logger;
    }

    /// <summary>
    /// Checks one waiting proposal and stores the result on it, so the page shows it after a refresh too.
    /// </summary>
    public Task<SkillCheckOutcome> VerifyAsync(string proposalId, CancellationToken requestCancellation)
    {
        return RunExclusiveAsync(proposalId, requestCancellation, async (proposal, cancellationToken) =>
        {
            var (transcript, sourceNote) = FindSourceTranscript(proposal);
            var missingPaths = await KeepMissingOnHavenAsync(FindMissingPaths(proposal.Content), cancellationToken);
            var answer = await AskVerifyAsync(proposal, transcript, cancellationToken);
            var verification = ReadVerification(answer, missingPaths, sourceNote, transcript is not null);
            if (!skillStore.SetVerification(proposal.Id, verification))
            {
                return new SkillCheckOutcome(null, "That proposal was decided while it was being checked.", StatusCodes.Status404NotFound);
            }

            logger.LogInformation("Skill proposal {Name} verified: {Verdict}", proposal.Name, verification.Verdict);
            return new SkillCheckOutcome(verification, null, StatusCodes.Status200OK);
        });
    }

    /// <summary>
    /// FIX FROM CHECK: rewrites a checked proposal from its findings and stores the rewrite in its place. Its check is
    /// cleared, so the page offers VERIFY again for the new text.
    /// </summary>
    public Task<SkillCheckOutcome> ReviseAsync(string proposalId, CancellationToken requestCancellation)
    {
        return RunExclusiveAsync(proposalId, requestCancellation, async (proposal, cancellationToken) =>
        {
            if (proposal.Verification is not { } verification)
            {
                return new SkillCheckOutcome(null, "Run VERIFY first: the fix works from the check's findings.", StatusCodes.Status409Conflict);
            }

            var (transcript, _) = FindSourceTranscript(proposal);
            var answer = await AskReviseAsync(proposal, verification, transcript, cancellationToken);
            if (!TryReadRevision(answer, out var description, out var content))
            {
                return new SkillCheckOutcome(null, "The rewrite couldn't be read. Try again.", StatusCodes.Status502BadGateway);
            }

            if (content.Trim() == proposal.Content.Trim() && description.Trim() == proposal.Description.Trim())
            {
                return new SkillCheckOutcome(null, "The rewrite came back unchanged.", StatusCodes.Status409Conflict);
            }

            try
            {
                if (!skillStore.ReviseProposal(proposal.Id, description, content))
                {
                    return new SkillCheckOutcome(null, "That proposal was decided while it was being rewritten.", StatusCodes.Status404NotFound);
                }
            }
            catch (ArgumentException exception)
            {
                return new SkillCheckOutcome(null, "The rewrite can't be saved as a skill: " + exception.Message, StatusCodes.Status422UnprocessableEntity);
            }

            logger.LogInformation("Skill proposal {Name} rewritten from its check", proposal.Name);
            return new SkillCheckOutcome(skillStore.GetProposal(proposal.Id), null, StatusCodes.Status200OK);
        });
    }

    /// <summary>
    /// Runs one check or rewrite at a time, never during a chat and only with the model up; a chat starting stops it.
    /// </summary>
    private async Task<SkillCheckOutcome> RunExclusiveAsync(string proposalId, CancellationToken requestCancellation, Func<SkillProposal, CancellationToken, Task<SkillCheckOutcome>> work)
    {
        if (skillStore.GetProposal(proposalId) is not { } proposal)
        {
            return new SkillCheckOutcome(null, "That proposal was already decided.", StatusCodes.Status404NotFound);
        }

        if (activityTracker.IsChatRunning)
        {
            return new SkillCheckOutcome(null, "Closure is in a chat right now. Try again when she's done.", StatusCodes.Status409Conflict);
        }

        var modelStatus = modelStatusMonitor.Current;
        if (modelStatus.State != ModelStates.Online)
        {
            return new SkillCheckOutcome(null, modelStatus.DescribeProblem(), StatusCodes.Status409Conflict);
        }

        if (!await verifyGate.WaitAsync(0, requestCancellation))
        {
            return new SkillCheckOutcome(null, "Another check is running. Try again when it's done.", StatusCodes.Status409Conflict);
        }

        using var workCancellation = CancellationTokenSource.CreateLinkedTokenSource(requestCancellation);
        void StopWork() => workCancellation.Cancel();
        activityTracker.ChatStarted += StopWork;
        try
        {
            return await work(proposal, workCancellation.Token);
        }
        catch (OperationCanceledException) when (!requestCancellation.IsCancellationRequested)
        {
            return new SkillCheckOutcome(null, "A chat started, so it stopped. Try again later.", StatusCodes.Status409Conflict);
        }
        finally
        {
            activityTracker.ChatStarted -= StopWork;
            verifyGate.Release();
        }
    }

    /// <summary>
    /// The conversation the proposal came from: its exact stretch when the proposal recorded one, else the chat found by the
    /// title in its source line (older proposals), else nothing. SourceNote tells Shapto which it was.
    /// </summary>
    private (string? Transcript, string SourceNote) FindSourceTranscript(SkillProposal proposal)
    {
        var conversation = proposal.ConversationId is { Length: > 0 } conversationId ? conversationManager.Get(conversationId) : null;
        if (conversation is not null && proposal.FromIndex is { } fromIndex && proposal.ToIndex is { } toIndex && toIndex <= conversation.Messages.Count && fromIndex < toIndex)
        {
            var stretch = conversation.Messages.Skip(fromIndex).Take(toIndex - fromIndex).ToList();
            return (SkillReviewService.BuildTranscript(stretch, MaximumTranscriptCharacters), "compared with the part of the chat it came from");
        }

        if (conversation is null && proposal.Source.StartsWith(SourcePrefix, StringComparison.Ordinal))
        {
            var sourceName = proposal.Source[SourcePrefix.Length..].Trim();
            conversation = conversationManager.Get(sourceName);
            if (conversation is null)
            {
                var titleMatch = conversationStore.List(ConversationSearchCount)
                    .Where(summary => string.Equals(summary.Title, sourceName, StringComparison.Ordinal))
                    .OrderByDescending(summary => summary.UpdatedAt)
                    .FirstOrDefault();
                conversation = titleMatch is null ? null : conversationManager.Get(titleMatch.Id);
            }
        }

        if (conversation is null || conversation.Messages.Count == 0)
        {
            return (null, "the chat it came from wasn't found, so only risk, scope and overlap were checked");
        }

        return (SkillReviewService.BuildTranscript(conversation.Messages, MaximumTranscriptCharacters), "compared with the whole chat it came from (newest part if long)");
    }

    private async Task<string> AskVerifyAsync(SkillProposal proposal, string? transcript, CancellationToken cancellationToken)
    {
        var request = new StringBuilder();
        request.AppendLine("Her existing skills:");
        var skills = skillStore.List().Where(skill => skill.Name != proposal.Name).ToList();
        if (skills.Count == 0)
        {
            request.AppendLine("(none)");
        }

        foreach (var skill in skills)
        {
            request.Append("- ").Append(skill.Name).Append(": ").AppendLine(skill.Description);
        }

        request.AppendLine().Append("The proposal: ").Append(proposal.Action == "create" ? "a new skill" : "an update of a skill").Append(" named ").AppendLine(proposal.Name);
        request.Append("Description: ").AppendLine(proposal.Description);
        request.Append("Stated reason: ").AppendLine(proposal.Reason.Length > 0 ? proposal.Reason : "(none given)");
        if (proposal.Action != "create" && skillStore.Read(proposal.Name) is { } currentSkill)
        {
            request.AppendLine().AppendLine("Current version:").AppendLine(currentSkill.Content);
        }

        request.AppendLine().AppendLine("Proposed text:").AppendLine(proposal.Content);
        request.AppendLine().AppendLine(transcript is null ? "The conversation it came from is not available." : "The conversation it came from:\n" + transcript);

        var requestMessages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = Instructions },
            new JsonObject { ["role"] = "user", ["content"] = request.ToString() },
        };
        var responseMessage = await lmStudioClient.StreamCompletionAsync(requestMessages, null, ThinkingLevel.Light, (_, _) => Task.FromResult(true), cancellationToken, restartFromScratchOnCrash: true);
        var (_, answer) = ThinkingSplitter.Split(GetString(responseMessage["content"]), GetString(responseMessage["reasoning_content"]));
        return answer;
    }

    private async Task<string> AskReviseAsync(SkillProposal proposal, SkillVerification verification, string? transcript, CancellationToken cancellationToken)
    {
        var request = new StringBuilder();
        request.Append("Skill name: ").AppendLine(proposal.Name);
        request.Append("Description: ").AppendLine(proposal.Description);
        request.AppendLine().AppendLine("Proposed text:").AppendLine(proposal.Content);
        request.AppendLine().Append("The check's verdict: ").Append(verification.Verdict).Append(". ").AppendLine(verification.Summary);
        request.AppendLine("Its findings:");
        foreach (var finding in verification.Findings)
        {
            request.Append("- ").Append(finding.Kind).Append(": ").AppendLine(finding.Text);
        }

        if (verification.MissingPaths.Count > 0)
        {
            request.Append("- unsupported: these paths exist neither on Closure's computer nor on haven: ").AppendLine(string.Join(", ", verification.MissingPaths));
        }

        request.AppendLine().AppendLine(transcript is null ? "The conversation it came from is not available." : "The conversation it came from:\n" + transcript);
        var requestMessages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = ReviseInstructions },
            new JsonObject { ["role"] = "user", ["content"] = request.ToString() },
        };
        var responseMessage = await lmStudioClient.StreamCompletionAsync(requestMessages, null, ThinkingLevel.Light, (_, _) => Task.FromResult(true), cancellationToken, restartFromScratchOnCrash: true);
        var (_, answer) = ThinkingSplitter.Split(GetString(responseMessage["content"]), GetString(responseMessage["reasoning_content"]));
        return answer;
    }

    private static bool TryReadRevision(string answer, out string description, out string content)
    {
        description = "";
        content = "";
        var startIndex = answer.IndexOf('{');
        var endIndex = answer.LastIndexOf('}');
        if (startIndex < 0 || endIndex <= startIndex)
        {
            return false;
        }

        try
        {
            if (JsonNode.Parse(answer[startIndex..(endIndex + 1)]) is not JsonObject answerObject)
            {
                return false;
            }

            description = GetString(answerObject["description"])?.Trim() ?? "";
            content = GetString(answerObject["content"])?.Trim() ?? "";
            return description.Length > 0 && content.Length > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Turns the model's JSON into a stored check. A missing path or an unreadable answer pushes "looks right" down to "check",
    /// and without the source chat the verdict is never "looks right".
    /// </summary>
    private static SkillVerification ReadVerification(string answer, IReadOnlyList<string> missingPaths, string sourceNote, bool hadSource)
    {
        var verdict = "check";
        var summary = "The check's answer couldn't be read. Try again.";
        var findings = new List<SkillFinding>();
        var startIndex = answer.IndexOf('{');
        var endIndex = answer.LastIndexOf('}');
        if (startIndex >= 0 && endIndex > startIndex)
        {
            try
            {
                if (JsonNode.Parse(answer[startIndex..(endIndex + 1)]) is JsonObject answerObject)
                {
                    var givenVerdict = GetString(answerObject["verdict"])?.Trim().ToLowerInvariant() ?? "";
                    verdict = Verdicts.Contains(givenVerdict) ? givenVerdict : "check";
                    summary = GetString(answerObject["summary"])?.Trim() is { Length: > 0 } givenSummary ? givenSummary : "No summary given.";
                    foreach (var findingNode in (answerObject["findings"] as JsonArray ?? []).OfType<JsonObject>().Take(MaximumFindings))
                    {
                        var kind = GetString(findingNode["kind"])?.Trim().ToLowerInvariant() ?? "";
                        var text = GetString(findingNode["text"])?.Trim() ?? "";
                        if (text.Length > 0)
                        {
                            findings.Add(new SkillFinding(FindingKinds.Contains(kind) ? kind : "unsupported", text));
                        }
                    }
                }
            }
            catch (JsonException)
            {
                verdict = "check";
            }
        }

        if (verdict == "looks right" && (missingPaths.Count > 0 || !hadSource))
        {
            verdict = "check";
        }

        return new SkillVerification(verdict, summary, findings, missingPaths, sourceNote, DateTimeOffset.Now);
    }

    /// <summary>
    /// Of the paths missing on this computer, the ones that aren't on haven either: skills about haven name haven's paths
    /// (/DATA/AppData, /mnt/SSDStorage), which only exist there. When haven doesn't answer, all of them are kept.
    /// </summary>
    private async Task<List<string>> KeepMissingOnHavenAsync(List<string> missingPaths, CancellationToken cancellationToken)
    {
        if (missingPaths.Count == 0 || havenConnection is null)
        {
            return missingPaths;
        }

        // Each path quoted for the shell; "~/" becomes "$HOME/" so it expands on haven.
        var quotedPaths = missingPaths.Select(pathText => pathText.StartsWith("~/", StringComparison.Ordinal) ? "\"$HOME\"/'" + pathText[2..].Replace("'", "'\\''") + "'" : "'" + pathText.Replace("'", "'\\''") + "'");
        var command = "for checked_path in " + string.Join(" ", quotedPaths) + "; do [ -e \"$checked_path\" ] && echo \"FOUND $checked_path\"; done; true";
        var result = await havenConnection.RunAsync(command, TimeSpan.FromSeconds(15), cancellationToken);
        if (result.Unreachable || result.TimedOut || result.ExitCode != 0)
        {
            return missingPaths;
        }

        var foundOnHaven = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith("FOUND ", StringComparison.Ordinal))
            .Select(line => line["FOUND ".Length..])
            .ToHashSet();
        return missingPaths
            .Where(pathText => !foundOnHaven.Contains(pathText) && !foundOnHaven.Any(foundPath => pathText.StartsWith("~/", StringComparison.Ordinal) && foundPath.EndsWith("/" + pathText[2..], StringComparison.Ordinal)))
            .ToList();
    }

    /// <summary>
    /// Paths in the skill text (absolute under the usual roots, or ~/...) that don't exist on this computer. Placeholders like
    /// &lt;name&gt; or * are skipped. A path on haven shows up here too, since only this computer is checked.
    /// </summary>
    private static List<string> FindMissingPaths(string content)
    {
        var homeFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var missingPaths = new List<string>();
        foreach (Match pathMatch in PathPattern().Matches(content))
        {
            var pathText = pathMatch.Groups["path"].Value.TrimEnd('.', ',', ':', ';', ')', '!', '?');
            if (pathText.IndexOfAny(['*', '<', '>', '{', '}', '$', '[', ']']) >= 0 || missingPaths.Contains(pathText))
            {
                continue;
            }

            var isHomePath = pathText.StartsWith("~/", StringComparison.Ordinal);
            if (!isHomePath && !CheckedPathRoots.Any(root => pathText.StartsWith(root, StringComparison.Ordinal)))
            {
                continue;
            }

            var fullPath = isHomePath ? Path.Combine(homeFolder, pathText[2..]) : pathText;
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            {
                missingPaths.Add(pathText);
            }
        }

        return missingPaths;
    }

    private static string? GetString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    [GeneratedRegex(@"(?<![\w:/.-])(?<path>~?/[^\s`'""()<>,;|]+)")]
    private static partial Regex PathPattern();
}
