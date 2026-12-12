using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Rhodes.Core.Approvals;
using Rhodes.Core.Chat;
using Rhodes.Core.Engines;
using Rhodes.Core.Heartbeat;
using Rhodes.Core.Tools;
using Rhodes.Core.Workspace;

namespace Rhodes.Core.Agents;

/// <summary>
/// Runs Closure B's background jobs, one at a time, while Closure A carries on with Shapto.
/// - haven's engine up: the job runs there right away, in parallel with A's chats on the laptop.
/// - haven's engine down: today's behavior on the laptop's engine, but only once Shapto has been quiet for a while;
///   a chat starting stops the job, which goes back in the queue and picks up from its notes file.
/// A plain job ends with B's report. A goal (/goal) runs in rounds: after each round Rhodes runs the goal's check command,
/// and only that passing ends it as done. Out of rounds or time, or no progress, it stops and reports what it got to.
/// Finished jobs reach A in her next turn as a "finished jobs" block (see ChatLoop).
/// </summary>
public sealed partial class JobService : BackgroundService
{
    private static readonly TimeSpan LoopInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromMinutes(10);
    private const int JobMaximumSteps = 30;
    private const int GoalRoundMaximumSteps = 20;
    private const int MaximumShownCheckCharacters = 4000;
    private const int MaximumShownNotesCharacters = 4000;

    // His context on haven is small; without this he read whole files and ran out after about five reads.
    private const string ContextAdvice = "Your context is small. Read big files in ranges (read_file with start_line and line_count, search first to find where to look), " +
        "and put each finding in your notes right after you read it: older tool results get cut down to make room as you go.";

    private static readonly string[] ReadToolNames =
    [
        "search_memory", "search_chats", "read_chat", "search_document", "read_document", "web_search", "web_fetch",
        "list_files", "read_file", "search_knowledge", "read_knowledge", "haven_status", "haven_containers", "skill_view", "decompile",
    ];

    private static readonly string[] GoalWriteToolNames = ["write_file", "edit_file", "run_command"];

    // Commands a goal may run in its own folder without asking, besides its check. Anything else still asks Shapto.
    private static readonly string[] GoalCommandPrefixes = ["dotnet build", "dotnet test", "dotnet restore", "git status", "git diff", "git log", "ls", "cat", "grep", "find", "head", "tail", "wc"];

    private readonly JobStore jobStore;
    private readonly WorkerRunner workerRunner;
    private readonly HelperEngine helperEngine;
    private readonly IServiceProvider serviceProvider;
    private readonly ActivityTracker activityTracker;
    private readonly ModelStatusMonitor modelStatusMonitor;
    private readonly WorkspaceFolder workspaceFolder;
    private readonly AgentFiles agentFiles;
    private readonly ILogger<JobService> logger;
    private readonly TimeSpan laptopIdleTime;
    private readonly SemaphoreSlim wakeSignal = new(0, 1);
    private readonly ConcurrentDictionary<long, CancellationTokenSource> runningJobs = new();
    private readonly object laptopRunLock = new();
    private CancellationTokenSource? runningLaptopJob;

    public JobService(JobStore jobStore, WorkerRunner workerRunner, HelperEngine helperEngine, IServiceProvider serviceProvider, ActivityTracker activityTracker, ModelStatusMonitor modelStatusMonitor, WorkspaceFolder workspaceFolder, AgentFiles agentFiles, IConfiguration configuration, ILogger<JobService> logger)
    {
        this.agentFiles = agentFiles;
        this.jobStore = jobStore;
        this.workerRunner = workerRunner;
        this.helperEngine = helperEngine;
        this.serviceProvider = serviceProvider;
        this.activityTracker = activityTracker;
        this.modelStatusMonitor = modelStatusMonitor;
        this.workspaceFolder = workspaceFolder;
        this.logger = logger;
        laptopIdleTime = TimeSpan.FromMinutes(configuration.GetValue("Jobs:LaptopIdleMinutes", 5));
        activityTracker.ChatStarted += StopLaptopJob;
    }

    /// <summary>
    /// A new job is queued: look at the queue now instead of at the next 15-second check.
    /// </summary>
    public void Signal()
    {
        if (wakeSignal.CurrentCount == 0)
        {
            try
            {
                wakeSignal.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signalled.
            }
        }
    }

    public bool Cancel(long jobId)
    {
        var cancelled = jobStore.Cancel(jobId);
        if (runningJobs.TryGetValue(jobId, out var jobCancellation))
        {
            jobCancellation.Cancel();
        }

        return cancelled;
    }

    /// <summary>
    /// Pauses a job: a running one stops where it is (its notes and, for a goal, its round count are kept) and the queue
    /// moves on. It stays paused until Resume, which puts it back in the queue.
    /// </summary>
    public bool Pause(long jobId)
    {
        var paused = jobStore.Pause(jobId);
        if (paused && runningJobs.TryGetValue(jobId, out var jobCancellation))
        {
            jobCancellation.Cancel();
        }

        return paused;
    }

    public bool Resume(long jobId)
    {
        var resumed = jobStore.Resume(jobId);
        if (resumed)
        {
            Signal();
        }

        return resumed;
    }

    /// <summary>
    /// Why queued jobs aren't running, for the pages; null when nothing is waiting or one is running.
    /// </summary>
    public string? DescribeWait()
    {
        if (jobStore.NextQueued() is null || !runningJobs.IsEmpty)
        {
            return null;
        }

        if (helperEngine.Status.State == "online")
        {
            return helperEngine.Status.BusyWith is { } busyWith ? $"haven is busy ({busyWith})" : "starting on haven";
        }

        return DescribeLaptopWait() ?? "starting on the laptop";
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await wakeSignal.WaitAsync(LoopInterval, stoppingToken);
                while (await RunNextJobAsync(stoppingToken))
                {
                    // Keep going while jobs can run.
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Jobs: the job loop failed");
            }
        }
    }

    private async Task<bool> RunNextJobAsync(CancellationToken stoppingToken)
    {
        var job = jobStore.NextQueued();
        if (job is null)
        {
            return false;
        }

        var havenEndpoint = await helperEngine.GetIfAvailableAsync(stoppingToken);
        if (havenEndpoint is not null)
        {
            await helperEngine.HavenLock.WaitAsync(stoppingToken);
            HelperEngine.HoldsHavenSlot = true;
            try
            {
                return await RunJobAsync(job, havenEndpoint, stoppingToken);
            }
            finally
            {
                HelperEngine.HoldsHavenSlot = false;
                helperEngine.HavenLock.Release();
            }
        }

        if (DescribeLaptopWait() is not null || !await helperEngine.LaptopLock.WaitAsync(0, stoppingToken))
        {
            return false;
        }

        try
        {
            using var laptopCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            lock (laptopRunLock)
            {
                runningLaptopJob = laptopCancellation;
            }

            var ran = await RunJobAsync(job, null, laptopCancellation.Token);
            return ran && !laptopCancellation.IsCancellationRequested;
        }
        finally
        {
            lock (laptopRunLock)
            {
                runningLaptopJob = null;
            }

            helperEngine.LaptopLock.Release();
        }
    }

    /// <summary>
    /// Runs one job (or the rest of a goal) on the given engine. Returns true if the queue can move on.
    /// </summary>
    private async Task<bool> RunJobAsync(Job job, EngineEndpoint? endpoint, CancellationToken cancellationToken)
    {
        var engineName = endpoint?.Name ?? "laptop";
        using var jobCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        runningJobs[job.Id] = jobCancellation;
        // Started from an AUTO-APPROVE chat or an IDE turn: the whole job (every round, its helpers) runs without cards.
        ApprovalService.SkipApprovals = jobStore.IsAutoApproved(job.Id);
        jobStore.MarkStarted(job.Id, engineName);
        helperEngine.SetBusy(endpoint is not null, $"job #{job.Id}: {job.Title}");
        logger.LogInformation("Job {JobId} ({Kind}) \"{Title}\" starting on {Engine}", job.Id, job.Kind, job.Title, engineName);
        try
        {
            if (job.Kind == JobKinds.Goal)
            {
                await RunGoalAsync(job, endpoint, jobCancellation.Token);
            }
            else if (job.Kind == JobKinds.Team)
            {
                await RunTeamAsync(job, endpoint, jobCancellation.Token);
            }
            else
            {
                var result = await workerRunner.RunAsync(BuildJobRequest(job, endpoint), endpoint, jobCancellation.Token);
                jobStore.AddToolCalls(job.Id, result.ToolCallCount);
                var failed = result.Report.StartsWith("Error", StringComparison.Ordinal);
                jobStore.Finish(job.Id, failed ? JobStatuses.Failed : JobStatuses.Done, failed ? "didn't finish" : $"report after {result.ToolCallCount} tool calls", result.Report);
            }

            logger.LogInformation("Job {JobId} finished", job.Id);
            return true;
        }
        catch (HelperEngineFailedException exception)
        {
            logger.LogWarning("Job {JobId}: {Message}; back in the queue", job.Id, exception.Message);
            jobStore.Requeue(job.Id);
            return true;
        }
        catch (LmStudioClient.ModelUnavailableException exception)
        {
            // The laptop's model crashed and didn't come back in time: not the job's fault. It runs again once it's back.
            logger.LogWarning("Job {JobId}: {Message}; back in the queue", job.Id, exception.Message);
            jobStore.Requeue(job.Id);
            return true;
        }
        catch (OperationCanceledException)
        {
            if (jobStore.Get(job.Id)?.Status == JobStatuses.Running)
            {
                // Not cancelled by A or Shapto: a chat took the laptop, or the core is stopping. It runs again later.
                jobStore.Requeue(job.Id);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            return true;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Job {JobId} failed", job.Id);
            jobStore.Finish(job.Id, JobStatuses.Failed, "failed: " + exception.Message, "Error: " + exception.Message);
            return true;
        }
        finally
        {
            runningJobs.TryRemove(job.Id, out _);
            helperEngine.SetBusy(endpoint is not null, null);
        }
    }

    private WorkerRequest BuildJobRequest(Job job, EngineEndpoint? endpoint)
    {
        var notes = jobStore.ReadNotes(job.Id);
        var jobText = new StringBuilder();
        jobText.AppendLine($"Background job #{job.Id} from Closure. She isn't waiting on you: she reads your report in her next turn and checks it before acting on it.");
        jobText.AppendLine("You have read-only tools: nothing you do changes anything. Write each real finding to your notes with write_notes as you go.");
        jobText.AppendLine(ContextAdvice);
        jobText.AppendLine();
        jobText.AppendLine(job.Brief);
        AppendMessagesFromShapto(jobText, job.Id);
        if (notes.Length > 0)
        {
            jobText.AppendLine();
            jobText.AppendLine("This job was interrupted before. Your notes so far (carry on from them, don't redo them):");
            jobText.AppendLine(notes.Length > MaximumShownNotesCharacters ? "…" + notes[^MaximumShownNotesCharacters..] : notes);
        }

        var tools = BuildTools(job, endpoint, ReadToolNames);
        return new WorkerRequest(jobText.ToString(), tools, ThinkingLevel.Full, JobMaximumSteps, null, "closure b", FallBackToLaptop: false, NotesPath: jobStore.NotesPath(job.Id), ActivityKey: WorkerActivity.KeyFor(job.Id, "Little Handy"));
    }

    /// <summary>
    /// The core tools by name, plus this job's notes file and one level of delegation (whose helper gets only the read tools).
    /// </summary>
    private List<ICoreTool> BuildTools(Job job, EngineEndpoint? endpoint, IEnumerable<string> toolNames)
    {
        var allTools = serviceProvider.GetServices<ICoreTool>().ToList();
        var wantedNames = toolNames.ToHashSet();
        var jobTools = allTools.Where(coreTool => wantedNames.Contains(coreTool.Name)).ToList();
        var helperTools = allTools.Where(coreTool => ReadToolNames.Contains(coreTool.Name)).ToList();
        jobTools.Add(new WriteNotesTool(jobStore.NotesPath(job.Id)));
        jobTools.Add(new AskHelperTool(workerRunner, helperTools, () => endpoint, fallBackToLaptop: false));
        return jobTools;
    }

    /// <summary>
    /// A goal: rounds of B's work, each followed by Rhodes running the check. Only the check passing makes it done.
    /// Writes in the goal's folder and its check and build commands are allowed for this job only (Shapto approved them
    /// when the goal started); anything else still asks him.
    /// </summary>
    private async Task RunGoalAsync(Job job, EngineEndpoint? endpoint, CancellationToken cancellationToken)
    {
        var goalFolderPath = workspaceFolder.Resolve(job.GoalFolder);
        var goalKey = "workspace/" + workspaceFolder.ToRelative(goalFolderPath);
        var checkCommand = job.GoalCheck ?? throw new InvalidOperationException("The goal has no check command.");
        ApprovalService.CurrentScope = new ApprovalScope($"goal #{job.Id}", [goalKey], GoalCommandPrefixes.Append(checkCommand).ToList());
        Directory.CreateDirectory(goalFolderPath);

        var startedAt = jobStore.Get(job.Id)?.StartedAt ?? DateTimeOffset.Now;
        var deadline = startedAt + TimeSpan.FromMinutes(job.GoalMaximumMinutes);
        var round = job.GoalRounds;
        var lastCheckOutput = job.LastCheckOutput ?? "";
        var lastReport = "";
        var recentCheckFingerprints = new List<string>();
        var notesPath = jobStore.NotesPath(job.Id);

        while (true)
        {
            if (round >= job.GoalMaximumRounds || DateTimeOffset.Now > deadline)
            {
                var budgetText = round >= job.GoalMaximumRounds ? $"used all {job.GoalMaximumRounds} rounds" : $"ran past {job.GoalMaximumMinutes} minutes";
                FinishGoal(job, JobStatuses.Stopped, $"out of budget ({budgetText}) before the check passed", lastReport, lastCheckOutput);
                return;
            }

            round++;
            var changedFiles = false;
            var request = BuildGoalRequest(job, round, goalKey, checkCommand, lastCheckOutput, endpoint) with
            {
                OnToolStep = toolStep =>
                {
                    changedFiles |= toolStep.ToolName is "write_file" or "edit_file" && !toolStep.Result.StartsWith("Error", StringComparison.Ordinal);
                    return Task.CompletedTask;
                },
            };
            var result = await workerRunner.RunAsync(request, endpoint, cancellationToken);
            jobStore.AddToolCalls(job.Id, result.ToolCallCount);
            lastReport = result.Report;

            // The check decides, never his report.
            var checkResult = await ProcessRunner.RunAsync(checkCommand, goalFolderPath, CheckTimeout, cancellationToken);
            var passed = !checkResult.TimedOut && checkResult.ExitCode == 0;
            lastCheckOutput = (checkResult.TimedOut ? $"timed out after {CheckTimeout.TotalMinutes:0} min" : $"exit code {checkResult.ExitCode}") + "\n" + Tail(checkResult.Output, MaximumShownCheckCharacters);
            jobStore.RecordGoalRound(job.Id, round, lastCheckOutput);
            await File.AppendAllTextAsync(notesPath, $"\n## Round {round}: check {(passed ? "passed" : "failed")} ({(checkResult.TimedOut ? "timed out" : "exit " + checkResult.ExitCode)}){(changedFiles ? "" : ", no files changed")}\n", cancellationToken);
            logger.LogInformation("Goal {JobId} round {Round}: check {Result}", job.Id, round, passed ? "passed" : "failed");
            if (passed)
            {
                FinishGoal(job, JobStatuses.Done, $"check passed in round {round}", lastReport, lastCheckOutput);
                return;
            }

            // No progress: the same failure after a round that changed nothing, or three rounds failing the same way.
            recentCheckFingerprints.Add(Fingerprint(checkResult.Output));
            var sameAsLast = recentCheckFingerprints.Count >= 2 && recentCheckFingerprints[^1] == recentCheckFingerprints[^2];
            var sameThreeTimes = recentCheckFingerprints.Count >= 3 && recentCheckFingerprints.TakeLast(3).Distinct().Count() == 1;
            if (sameAsLast && !changedFiles || sameThreeTimes)
            {
                var stuckText = sameThreeTimes ? "the check failed the same way three rounds in a row" : "a round changed no files and the check failed the same way";
                FinishGoal(job, JobStatuses.Stopped, "stuck: " + stuckText, lastReport, lastCheckOutput);
                return;
            }
        }
    }

    private WorkerRequest BuildGoalRequest(Job job, int round, string goalKey, string checkCommand, string lastCheckOutput, EngineEndpoint? endpoint)
    {
        var notes = jobStore.ReadNotes(job.Id);
        var jobText = new StringBuilder();
        jobText.AppendLine($"Goal #{job.Id} from Closure, round {round} of at most {job.GoalMaximumRounds}.");
        jobText.AppendLine($"You work in {goalKey}. Writes there, and \"{checkCommand}\" and build/test commands run there, need no approval for this goal; anything else asks Shapto.");
        jobText.AppendLine($"After this round Rhodes runs: {checkCommand}  (in {goalKey}). The goal is done only when that exits with code 0, not when you say so.");
        jobText.AppendLine("Make real progress toward that this round: read the failure, find the cause in the code, fix it, build it yourself if that helps. " +
            "Write what you changed and why with write_notes. End the round with a short report: what you changed, what you expect the check to do, what's left.");
        jobText.AppendLine(ContextAdvice);
        jobText.AppendLine();
        jobText.AppendLine(job.Brief);
        AppendMessagesFromShapto(jobText, job.Id);
        if (lastCheckOutput.Length > 0)
        {
            jobText.AppendLine();
            jobText.AppendLine("The check after the last round:");
            jobText.AppendLine(lastCheckOutput);
        }

        if (notes.Length > 0)
        {
            jobText.AppendLine();
            jobText.AppendLine("Your notes from earlier rounds:");
            jobText.AppendLine(notes.Length > MaximumShownNotesCharacters ? "…" + notes[^MaximumShownNotesCharacters..] : notes);
        }

        var tools = BuildTools(job, endpoint, ReadToolNames.Concat(GoalWriteToolNames));
        return new WorkerRequest(jobText.ToString(), tools, ThinkingLevel.Code, GoalRoundMaximumSteps, null, "closure b", FallBackToLaptop: false, NotesPath: jobStore.NotesPath(job.Id), ActivityKey: WorkerActivity.KeyFor(job.Id, "Little Handy"));
    }

    /// <summary>
    /// Shapto's messages sent while the job ran (from the Closure B page), in full: they come after the brief and win over it.
    /// </summary>
    private void AppendMessagesFromShapto(StringBuilder jobText, long jobId)
    {
        var messages = jobStore.ReadMessagesFromShapto(jobId);
        if (messages.Length == 0)
        {
            return;
        }

        jobText.AppendLine();
        jobText.AppendLine("Messages from Shapto, sent while this job was running. Where they disagree with the brief or your earlier plan, they win:");
        jobText.AppendLine(messages);
    }

    private void FinishGoal(Job job, string status, string outcome, string lastReport, string lastCheckOutput)
    {
        var report = $"Goal: {outcome}.\n\nB's last report:\n{(lastReport.Length == 0 ? "(none)" : lastReport)}\n\nThe last check ({job.GoalCheck}):\n{lastCheckOutput}";
        jobStore.Finish(job.Id, status, outcome, report);
    }

    /// <summary>
    /// The check output with numbers blanked out, so timings and counters don't hide that it failed the same way.
    /// </summary>
    private static string Fingerprint(string checkOutput)
    {
        var normalizedOutput = DigitPattern().Replace(checkOutput, "#");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedOutput)));
    }

    private static string Tail(string text, int maximumCharacters)
    {
        var trimmed = text.TrimEnd();
        return trimmed.Length > maximumCharacters ? "…" + trimmed[^maximumCharacters..] : trimmed;
    }

    private string? DescribeLaptopWait()
    {
        if (modelStatusMonitor.Current.State != ModelStates.Online)
        {
            return "haven's engine is down and the laptop's model isn't online";
        }

        if (activityTracker.IsChatRunning)
        {
            return "haven's engine is down · the laptop is busy with a chat";
        }

        if (helperEngine.IsLaptopBusy)
        {
            return "haven's engine is down · the laptop is busy with " + (helperEngine.LaptopBusyWith ?? "other background work");
        }

        var quietFor = DateTimeOffset.Now - activityTracker.LastActivityAt;
        return quietFor < laptopIdleTime ? $"haven's engine is down · on the laptop after {laptopIdleTime.TotalMinutes:0} min of quiet (now {Math.Max(0, (int)quietFor.TotalMinutes)} min)" : null;
    }

    private void StopLaptopJob()
    {
        lock (laptopRunLock)
        {
            runningLaptopJob?.Cancel();
        }
    }

    public override void Dispose()
    {
        activityTracker.ChatStarted -= StopLaptopJob;
        wakeSignal.Dispose();
        base.Dispose();
    }

    [GeneratedRegex(@"\d+")]
    private static partial Regex DigitPattern();
}
