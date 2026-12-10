using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rhodes.Core.Approvals;
using Rhodes.Core.Tools;
using Rhodes.Core.Workspace;

namespace Rhodes.Core.Agents;

/// <summary>
/// Closure A's tool for work she doesn't wait on: saves a job for Closure B and returns its id at once, so her turn ends
/// normally. B's report comes to her in a later turn as a "finished jobs" block. Read-only work only (research, reviews,
/// summaries); a vague brief is the main way these go wrong, so all four parts are required.
/// </summary>
public sealed class DispatchJobTool : ICoreTool
{
    private const int MaximumBriefPartCharacters = 3000;

    private readonly JobStore jobStore;
    private readonly JobService jobService;

    public DispatchJobTool(JobStore jobStore, JobService jobService)
    {
        this.jobStore = jobStore;
        this.jobService = jobService;
    }

    public string Name => "dispatch_job";

    public string Description =>
        "Give Closure B a background job and carry on without waiting: research, a code review, reading a big repo, log or many chats. " +
        "He works with read-only tools, can't see this chat, and reports back; you get his report in a later turn, check it, and act on it. " +
        "Say in your reply that he's on it. For something you need for this answer, use little_handy instead. " +
        "Keep each job to one focused area (a few files, one log, one question): his context is small. For a whole repo, dispatch several jobs.";

    public JsonObject ParametersSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["title"] = new JsonObject { ["type"] = "string", ["description"] = "A few words, e.g. \"Review Gungnir recall code\"." },
            ["goal"] = new JsonObject { ["type"] = "string", ["description"] = "What he should find out or produce, and why." },
            ["scope"] = new JsonObject { ["type"] = "string", ["description"] = "Where to look: every path, repo, link, chat or document id, and what to leave alone." },
            ["done_when"] = new JsonObject { ["type"] = "string", ["description"] = "What \"done\" means, so he knows when to stop." },
            ["report"] = new JsonObject { ["type"] = "string", ["description"] = "What the report must contain, e.g. \"each bug with file and line and a quoted snippet\"." },
        },
        ["required"] = new JsonArray("title", "goal", "scope", "done_when", "report"),
    };

    public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var title = ToolArguments.GetRequiredString(arguments, "title").Trim();
        var brief = $"""
            Goal: {Part(arguments, "goal")}
            Scope: {Part(arguments, "scope")}
            Done when: {Part(arguments, "done_when")}
            Report: {Part(arguments, "report")}
            """;
        if (ToolContext.IsTestRun)
        {
            return Task.FromResult("Queued (test run: nothing was dispatched).");
        }

        var jobId = jobStore.Create(JobKinds.Job, title.Length > 80 ? title[..80] : title, brief, ToolContext.CurrentConversationId, autoApprove: ApprovalService.IsAutoApprovingNow);
        jobService.Signal();
        return Task.FromResult($"Job #{jobId} is queued for Closure B. His report reaches you in a later turn; check_job {jobId} shows progress meanwhile.");
    }

    private static string Part(JsonElement arguments, string name)
    {
        var text = ToolArguments.GetRequiredString(arguments, name).Trim();
        return text.Length > MaximumBriefPartCharacters ? text[..MaximumBriefPartCharacters] : text;
    }
}

/// <summary>
/// Starts a /goal: Closure B works in rounds in one workspace folder until a check command that Rhodes runs exits 0, within a
/// round and time budget, stopping early when he makes no progress. Shapto approves the goal once, which also allows writes in
/// its folder and the check and build commands for that goal only. Everything else B does still asks.
/// </summary>
public sealed class StartGoalTool : ICoreTool, IApprovalRequired
{
    // Big on purpose: a goal can run overnight. It still ends early the moment the check passes or it stops making progress.
    private const int DefaultMaximumRounds = 100;
    private const int DefaultMaximumMinutes = 720;

    private readonly JobStore jobStore;
    private readonly JobService jobService;
    private readonly WorkspaceFolder workspaceFolder;

    public StartGoalTool(JobStore jobStore, JobService jobService, WorkspaceFolder workspaceFolder)
    {
        this.jobStore = jobStore;
        this.jobService = jobService;
        this.workspaceFolder = workspaceFolder;
    }

    public string Name => "start_goal";

    public string Description =>
        "Start a goal for Closure B: he works in rounds in one folder of your workspace until a check command passes (exit code 0), " +
        "e.g. \"dotnet build\" or \"dotnet test\". Rhodes runs the check after each round; only that decides it's done. " +
        "Use it when Shapto starts a message with /goal, or asks for something to be worked on until it builds or passes. " +
        "Shapto approves the goal once. You get the result in a later turn.";

    public JsonObject ParametersSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["title"] = new JsonObject { ["type"] = "string", ["description"] = "A few words, e.g. \"Make Gungnir build\"." },
            ["objective"] = new JsonObject { ["type"] = "string", ["description"] = "What has to be true at the end, with every detail he needs (he can't see this chat)." },
            ["folder"] = new JsonObject { ["type"] = "string", ["description"] = "The workspace folder he works in, as list_files shows it, e.g. \"Gungnir\"." },
            ["check_command"] = new JsonObject { ["type"] = "string", ["description"] = "One command run in that folder whose exit code 0 means done, e.g. \"dotnet build -warnaserror\" or \"dotnet test\". No && or pipes." },
            ["maximum_rounds"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 200, ["description"] = "Default 100. Leave it out unless Shapto asks for a limit: the goal ends early anyway once the check passes or it stops making progress." },
            ["maximum_minutes"] = new JsonObject { ["type"] = "integer", ["minimum"] = 5, ["maximum"] = 1440, ["description"] = "Default 720 (12 hours). Leave it out unless Shapto asks for a limit." },
        },
        ["required"] = new JsonArray("title", "objective", "folder", "check_command"),
    };

    public ApprovalRequest? DescribeApproval(JsonElement arguments)
    {
        try
        {
            var goal = Read(arguments);
            var detail = new StringBuilder();
            detail.AppendLine(goal.Objective);
            detail.AppendLine();
            detail.AppendLine($"Works in: workspace/{goal.FolderRelative}");
            detail.AppendLine($"Done when this exits 0: {goal.CheckCommand}");
            detail.AppendLine($"Budget: {goal.MaximumRounds} rounds or {goal.MaximumMinutes} min; stops early if it stops making progress.");
            detail.AppendLine($"Without asking again, for this goal only: writes in workspace/{goal.FolderRelative}, the check, and build/test/git status/diff there.");
            detail.Append("Anything else B wants still asks you.");
            // A goal is approved one at a time: the "always" key is unique, so "always allow" can't cover future goals.
            return new ApprovalRequest(ApprovalCategories.Command, "Start a goal for Closure B: " + goal.Title, detail.ToString(), "goal " + Guid.NewGuid().ToString("N"), "(this goal only)");
        }
        catch (ToolArgumentException)
        {
            return null;
        }
    }

    public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var goal = Read(arguments);
        var jobId = jobStore.Create(JobKinds.Goal, goal.Title, goal.Objective, ToolContext.CurrentConversationId, goal.FolderRelative, goal.CheckCommand, goal.MaximumRounds, goal.MaximumMinutes, ApprovalService.IsAutoApprovingNow);
        jobService.Signal();
        return Task.FromResult($"Goal #{jobId} started: Closure B works in workspace/{goal.FolderRelative} until \"{goal.CheckCommand}\" passes ({goal.MaximumRounds} rounds or {goal.MaximumMinutes} min at most). The result reaches you in a later turn; check_job {jobId} shows progress.");
    }

    private sealed record GoalInput(string Title, string Objective, string FolderRelative, string CheckCommand, int MaximumRounds, int MaximumMinutes);

    private GoalInput Read(JsonElement arguments)
    {
        var title = ToolArguments.GetRequiredString(arguments, "title").Trim();
        var objective = ToolArguments.GetRequiredString(arguments, "objective").Trim();
        var folderPath = workspaceFolder.Resolve(ToolArguments.GetRequiredString(arguments, "folder"));
        var folderRelative = workspaceFolder.ToRelative(folderPath);
        if (folderRelative.Length == 0)
        {
            throw new ToolArgumentException("Pick a folder inside the workspace, not the workspace itself.");
        }

        if (!Directory.Exists(folderPath))
        {
            throw new ToolArgumentException($"There's no folder \"{folderRelative}\" in your workspace. Use list_files, or clone the repo first.");
        }

        var checkCommand = ToolArguments.GetRequiredString(arguments, "check_command").Trim();
        if (checkCommand.IndexOfAny([';', '&', '|', '`', '>', '<', '\n']) >= 0 || checkCommand.Contains("$(", StringComparison.Ordinal))
        {
            throw new ToolArgumentException("The check must be one plain command: no &&, ;, pipes or redirection. Put several steps in a script in the folder and run that.");
        }

        var maximumRounds = ToolArguments.GetOptionalInteger(arguments, "maximum_rounds", DefaultMaximumRounds, 1, 200);
        var maximumMinutes = ToolArguments.GetOptionalInteger(arguments, "maximum_minutes", DefaultMaximumMinutes, 5, 1440);
        return new GoalInput(title.Length > 80 ? title[..80] : title, objective, folderRelative, checkCommand, maximumRounds, maximumMinutes);
    }
}

/// <summary>
/// Closure A looks in on a job: its status, what B has noted so far, and the report once it's done.
/// </summary>
public sealed class CheckJobTool : ICoreTool
{
    private const int MaximumNotesCharacters = 3000;
    private readonly JobStore jobStore;
    private readonly WorkerActivity workerActivity;

    public CheckJobTool(JobStore jobStore, WorkerActivity workerActivity)
    {
        this.jobStore = jobStore;
        this.workerActivity = workerActivity;
    }

    public string Name => "check_job";

    public string Description => "See how one of Closure B's jobs or goals is going: status, his notes so far, the last check for a goal, and the report when it's done.";

    public JsonObject ParametersSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["id"] = new JsonObject { ["type"] = "integer", ["description"] = "The job's number." },
        },
        ["required"] = new JsonArray("id"),
    };

    public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var jobId = ToolArguments.GetOptionalInteger(arguments, "id", 0, 0, int.MaxValue);
        var job = jobStore.Get(jobId) ?? throw new ToolArgumentException($"There's no job #{jobId}. list_jobs shows them.");
        var builder = new StringBuilder();
        builder.AppendLine(JobText.Describe(job));
        if (job.Status == JobStatuses.Running)
        {
            // Tool calls are only counted when a turn ends, so this is how to tell a slow turn from a stuck one.
            var activityLines = workerActivity.Describe(job.Id);
            builder.AppendLine(activityLines.Count == 0 ? "Right now: no turn is running (between rounds, or waiting for the laptop)." : "Right now:\n" + string.Join("\n", activityLines.Select(line => "- " + line)));
        }

        if (job.Kind == JobKinds.Goal && job.LastCheckOutput is { Length: > 0 } checkOutput)
        {
            builder.AppendLine($"Last check ({job.GoalCheck}), after round {job.GoalRounds}:");
            builder.AppendLine(checkOutput);
        }

        var notes = job.Kind == JobKinds.Team ? (File.Exists(jobStore.ChannelPath(job.Id)) ? File.ReadAllText(jobStore.ChannelPath(job.Id)) : "") : jobStore.ReadNotes(job.Id);
        if (notes.Length > 0)
        {
            builder.AppendLine(job.Kind == JobKinds.Team ? "The team channel:" : "His notes:");
            builder.AppendLine(notes.Length > MaximumNotesCharacters ? "…" + notes[^MaximumNotesCharacters..] : notes);
        }

        if (job.Report is { Length: > 0 } report)
        {
            builder.AppendLine("Report:");
            builder.AppendLine(report);
        }

        return Task.FromResult(builder.ToString());
    }
}

/// <summary>
/// Closure A's overview of Closure B's recent jobs.
/// </summary>
public sealed class ListJobsTool : ICoreTool
{
    private readonly JobStore jobStore;

    public ListJobsTool(JobStore jobStore)
    {
        this.jobStore = jobStore;
    }

    public string Name => "list_jobs";

    public string Description => "List Closure B's recent jobs and goals with their status.";

    public JsonObject ParametersSchema => new() { ["type"] = "object", ["properties"] = new JsonObject() };

    public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var jobs = jobStore.List(15);
        return Task.FromResult(jobs.Count == 0 ? "Closure B has had no jobs yet." : string.Join("\n", jobs.Select(JobText.Describe)));
    }
}

/// <summary>
/// Stops one of Closure B's jobs. What he noted so far stays in its notes file.
/// </summary>
public sealed class CancelJobTool : ICoreTool
{
    private readonly JobService jobService;

    public CancelJobTool(JobService jobService)
    {
        this.jobService = jobService;
    }

    public string Name => "cancel_job";

    public string Description => "Stop one of Closure B's jobs or goals that's waiting or running, e.g. when Shapto changed his mind.";

    public JsonObject ParametersSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["id"] = new JsonObject { ["type"] = "integer", ["description"] = "The job's number." },
        },
        ["required"] = new JsonArray("id"),
    };

    public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var jobId = ToolArguments.GetOptionalInteger(arguments, "id", 0, 0, int.MaxValue);
        return Task.FromResult(jobService.Cancel(jobId) ? $"Job #{jobId} is cancelled." : $"Job #{jobId} isn't waiting or running, so there was nothing to cancel.");
    }
}

/// <summary>
/// One-line descriptions of jobs, shared by the tools and the finished-jobs block.
/// </summary>
public static class JobText
{
    public static string Describe(Job job)
    {
        var kindText = job.Kind == JobKinds.Goal ? $"goal, round {job.GoalRounds}/{job.GoalMaximumRounds}" : "job";
        var whenText = job.FinishedAt is { } finishedAt ? "finished " + finishedAt.ToString("ddd HH:mm", CultureInfo.InvariantCulture) : job.StartedAt is { } startedAt ? "started " + startedAt.ToString("ddd HH:mm", CultureInfo.InvariantCulture) : "queued " + job.CreatedAt.ToString("ddd HH:mm", CultureInfo.InvariantCulture);
        return $"#{job.Id} \"{job.Title}\" ({kindText}): {job.Status}{(job.Outcome is null ? "" : " · " + job.Outcome)} · {whenText}{(job.Engine is null ? "" : " · on " + job.Engine)} · {job.ToolCalls} tool calls";
    }
}

/// <summary>
/// Starts a team job: Closure A and Closure B on one task as equals, in rounds, sharing a channel (see JobService.Team).
/// Any task: code, research, a review, a write-up. With a folder they may change code there, on a branch of their own; with a
/// check, Rhodes measures every round. Shapto approves it once when it touches a folder; read-only team jobs need no card.
/// </summary>
public sealed class StartTeamJobTool : ICoreTool, IApprovalRequired
{
    // Big on purpose, like goals: it still stops early when two rounds in a row bring nothing new.
    private const int DefaultMaximumRounds = 30;
    private const int DefaultMaximumMinutes = 720;

    private readonly JobStore jobStore;
    private readonly JobService jobService;
    private readonly WorkspaceFolder workspaceFolder;

    public StartTeamJobTool(JobStore jobStore, JobService jobService, WorkspaceFolder workspaceFolder)
    {
        this.jobStore = jobStore;
        this.jobService = jobService;
        this.workspaceFolder = workspaceFolder;
    }

    public string Name => "start_team_job";

    public string Description =>
        "Work on something together with Little Handy (Closure B) in the background, as equals: you both work in rounds at the same time " +
        "(him on haven, you on the laptop while Shapto is quiet), split the work, share a channel, review each other, and it ends when you " +
        "both agree it's done, the check passes, or the budget runs out. For bigger work: a refactor, an optimization, a review of a whole " +
        "folder, research with several angles. Optional: a workspace folder to change code in (on its own branch) and a check Rhodes runs " +
        "each round (pass/fail, or a score where lower is better). The result reaches you in a later turn.";

    public JsonObject ParametersSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["title"] = new JsonObject { ["type"] = "string", ["description"] = "A few words." },
            ["brief"] = new JsonObject { ["type"] = "string", ["description"] = "The task with everything you both need (Little Handy can't see this chat): the goal, where to look, what done means, what the final report needs." },
            ["folder"] = new JsonObject { ["type"] = "string", ["description"] = "Optional: the workspace folder to change code in, e.g. \"Gungnir\". Leave out for read-only work." },
            ["check_command"] = new JsonObject { ["type"] = "string", ["description"] = "Optional: one plain command Rhodes runs after each round, in the folder, e.g. \"dotnet test\" or \"bash bench.sh\"." },
            ["check_mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("pass", "score"), ["description"] = "pass: exit code 0 is good (default). score: the last number it prints, lower is better; only rounds that beat the best are kept." },
            ["maximum_rounds"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 100, ["description"] = "Default 30. Leave it out unless Shapto asks for a limit: it stops early when rounds bring nothing new." },
            ["maximum_minutes"] = new JsonObject { ["type"] = "integer", ["minimum"] = 10, ["maximum"] = 1440, ["description"] = "Default 720 (12 hours). Leave it out unless Shapto asks for a limit." },
        },
        ["required"] = new JsonArray("title", "brief"),
    };

    public ApprovalRequest? DescribeApproval(JsonElement arguments)
    {
        try
        {
            var teamInput = Read(arguments);
            if (teamInput.FolderRelative is null)
            {
                return null;
            }

            var detail = new StringBuilder();
            detail.AppendLine(teamInput.Brief);
            detail.AppendLine();
            detail.AppendLine($"Works in: workspace/{teamInput.FolderRelative}, on a new branch (nothing gets merged).");
            if (teamInput.CheckCommand is not null)
            {
                detail.AppendLine($"Check after every round ({teamInput.CheckMode}): {teamInput.CheckCommand}");
            }

            detail.AppendLine($"Budget: {teamInput.MaximumRounds} rounds or {teamInput.MaximumMinutes} min; stops early when two rounds bring nothing new.");
            detail.AppendLine($"Without asking again, for this job only: writes in workspace/{teamInput.FolderRelative}, the check, and build/test/git status/diff there.");
            detail.Append("Anything else either of them wants still asks you.");
            return new ApprovalRequest(ApprovalCategories.Command, "Start a team job (Closure + Closure B): " + teamInput.Title, detail.ToString(), "team " + Guid.NewGuid().ToString("N"), "(this job only)");
        }
        catch (ToolArgumentException)
        {
            return null;
        }
    }

    public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var teamInput = Read(arguments);
        if (ToolContext.IsTestRun)
        {
            return Task.FromResult("Started (test run: nothing was queued).");
        }

        var jobId = jobStore.Create(JobKinds.Team, teamInput.Title, teamInput.Brief, ToolContext.CurrentConversationId, teamInput.FolderRelative, teamInput.CheckCommand, teamInput.MaximumRounds, teamInput.MaximumMinutes, ApprovalService.IsAutoApprovingNow);
        jobStore.SaveTeamState(new TeamJobState(jobId, teamInput.CheckCommand is null ? "none" : teamInput.CheckMode, null, null, null, null, 0));
        jobService.Signal();
        return Task.FromResult($"Team job #{jobId} started: you and Little Handy work on it in rounds ({teamInput.MaximumRounds} at most). Your turns in it run in the background while Shapto is quiet. The result reaches you in a later turn; check_job {jobId} shows the channel.");
    }

    private sealed record TeamInput(string Title, string Brief, string? FolderRelative, string? CheckCommand, string CheckMode, int MaximumRounds, int MaximumMinutes);

    private TeamInput Read(JsonElement arguments)
    {
        var title = ToolArguments.GetRequiredString(arguments, "title").Trim();
        var brief = ToolArguments.GetRequiredString(arguments, "brief").Trim();
        string? folderRelative = null;
        if (ToolArguments.GetOptionalString(arguments, "folder") is { Length: > 0 } folderArgument)
        {
            var folderPath = workspaceFolder.Resolve(folderArgument);
            folderRelative = workspaceFolder.ToRelative(folderPath);
            if (folderRelative.Length == 0 || !Directory.Exists(folderPath))
            {
                throw new ToolArgumentException($"There's no folder \"{folderArgument}\" in your workspace. Use list_files, or clone the repo first.");
            }
        }

        var checkCommand = ToolArguments.GetOptionalString(arguments, "check_command")?.Trim();
        if (checkCommand is { Length: 0 })
        {
            checkCommand = null;
        }

        if (checkCommand is not null && (checkCommand.IndexOfAny([';', '&', '|', '`', '>', '<', '\n']) >= 0 || checkCommand.Contains("$(", StringComparison.Ordinal)))
        {
            throw new ToolArgumentException("The check must be one plain command: no &&, ;, pipes or redirection. Put several steps in a script in the folder and run that.");
        }

        var checkMode = ToolArguments.GetOptionalString(arguments, "check_mode")?.Trim().ToLowerInvariant() == "score" ? "score" : "pass";
        var maximumRounds = ToolArguments.GetOptionalInteger(arguments, "maximum_rounds", DefaultMaximumRounds, 1, 100);
        var maximumMinutes = ToolArguments.GetOptionalInteger(arguments, "maximum_minutes", DefaultMaximumMinutes, 10, 1440);
        return new TeamInput(title.Length > 80 ? title[..80] : title, brief, folderRelative, checkCommand, checkMode, maximumRounds, maximumMinutes);
    }
}
