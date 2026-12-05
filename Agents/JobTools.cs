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

        var jobId = jobStore.Create(JobKinds.Job, title.Length > 80 ? title[..80] : title, brief, ToolContext.CurrentConversationId);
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
    private const int DefaultMaximumRounds = 8;
    private const int DefaultMaximumMinutes = 60;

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
            ["maximum_rounds"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 30, ["description"] = "Default 8." },
            ["maximum_minutes"] = new JsonObject { ["type"] = "integer", ["minimum"] = 5, ["maximum"] = 480, ["description"] = "Default 60." },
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
        var jobId = jobStore.Create(JobKinds.Goal, goal.Title, goal.Objective, ToolContext.CurrentConversationId, goal.FolderRelative, goal.CheckCommand, goal.MaximumRounds, goal.MaximumMinutes);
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

        var maximumRounds = ToolArguments.GetOptionalInteger(arguments, "maximum_rounds", DefaultMaximumRounds, 1, 30);
        var maximumMinutes = ToolArguments.GetOptionalInteger(arguments, "maximum_minutes", DefaultMaximumMinutes, 5, 480);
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

    public CheckJobTool(JobStore jobStore)
    {
        this.jobStore = jobStore;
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
        if (job.Kind == JobKinds.Goal && job.LastCheckOutput is { Length: > 0 } checkOutput)
        {
            builder.AppendLine($"Last check ({job.GoalCheck}), after round {job.GoalRounds}:");
            builder.AppendLine(checkOutput);
        }

        var notes = jobStore.ReadNotes(job.Id);
        if (notes.Length > 0)
        {
            builder.AppendLine("His notes:");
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
