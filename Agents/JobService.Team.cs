using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Rhodes.Core.Approvals;
using Rhodes.Core.Chat;
using Rhodes.Core.Engines;
using Rhodes.Core.Tools;
using Rhodes.Core.Workspace;

namespace Rhodes.Core.Agents;

/// <summary>
/// Where Closure A's own persona lives, for her turns inside team jobs.
/// </summary>
public sealed record AgentFiles(string PersonaPath);

/// <summary>
/// Team jobs: Closure A and Closure B on one task as equals, in rounds.
/// - Each round both work at the same time: B on haven, A on the laptop when Shapto has been quiet (a chat stops her turn;
///   she sits that round out). Without haven they take turns on the laptop. They split the work by claiming files or
///   questions in the shared channel, see each other's new posts after every tool call, and review and object to each
///   other's work there.
/// - After each round Rhodes commits their changes on the job's own branch and runs the check, if there is one. Its numbers
///   outrank both of them: a pass/fail check that passed before they started guards against breaking things (a failing round
///   is rolled back); one that failed before is the goal (passing ends the job). A score check keeps only rounds that beat
///   the best score so far.
/// - The job ends when both post "done" in the same round, the goal check passes, the budget runs out, or two rounds in a
///   row bring nothing new.
/// </summary>
public sealed partial class JobService
{
    private const int TeamRoundMaximumSteps = 15;
    private const int MaximumChannelCharactersInRound = 6000;
    private const int QuietRoundsBeforeStop = 2;

    /// <summary>
    /// How often, while B works and the laptop is busy, Rhodes checks whether A can join the round.
    /// </summary>
    private static readonly TimeSpan LaptopJoinCheckInterval = TimeSpan.FromSeconds(15);
    private const int MaximumCheckCharactersInChannel = 1500;
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(2);

    private static readonly string[] TeamWriteToolNames = ["write_file", "edit_file", "run_command"];

    private async Task RunTeamAsync(Job job, EngineEndpoint? havenEndpoint, CancellationToken cancellationToken)
    {
        var channel = new TeamChannel(jobStore.ChannelPath(job.Id));
        var teamState = jobStore.GetTeamState(job.Id) ?? new TeamJobState(job.Id, job.GoalCheck is null ? "none" : "pass", null, null, null, null, 0);
        string? folderPath = null;
        string? folderKey = null;
        if (job.GoalFolder is not null)
        {
            folderPath = workspaceFolder.Resolve(job.GoalFolder);
            folderKey = "workspace/" + workspaceFolder.ToRelative(folderPath);
            Directory.CreateDirectory(folderPath);
            ApprovalService.CurrentScope = new ApprovalScope($"team job #{job.Id}", [folderKey], GoalCommandPrefixes.Concat(job.GoalCheck is null ? [] : [job.GoalCheck]).ToList());
            if (teamState.Branch is null)
            {
                teamState = await StartTeamBranchAsync(job, folderPath, teamState, cancellationToken);
            }
        }

        if (job.GoalCheck is not null && teamState.BaselinePassed is null)
        {
            var (baselinePassed, baselineScore, baselineOutput) = await RunTeamCheckAsync(job.GoalCheck, folderPath ?? workspaceFolder.RootPath, cancellationToken);
            teamState = teamState with { BaselinePassed = baselinePassed, BestScore = teamState.CheckMode == "score" ? baselineScore : null };
            var baselineText = teamState.CheckMode == "score" ? $"score before anyone changed anything: {(baselineScore is null ? "none (the check failed)" : baselineScore.Value.ToString(CultureInfo.InvariantCulture))}, lower is better" : baselinePassed ? "it passes already, so it guards against breaking things: a round that makes it fail is rolled back" : "it fails now; making it pass is the goal";
            channel.Post("Rhodes", "note", $"Check: `{job.GoalCheck}`. {baselineText}.\n{Tail(baselineOutput, MaximumCheckCharactersInChannel)}");
            jobStore.SaveTeamState(teamState);
        }

        var startedAt = jobStore.Get(job.Id)?.StartedAt ?? DateTimeOffset.Now;
        var deadline = startedAt + TimeSpan.FromMinutes(job.GoalMaximumMinutes);
        var round = job.GoalRounds;
        var lastReports = new Dictionary<string, string>();
        var personaA = await SystemPrompt.LoadAsync(agentFiles.PersonaPath, cancellationToken);

        while (true)
        {
            if (round >= job.GoalMaximumRounds || DateTimeOffset.Now > deadline)
            {
                FinishTeam(job, JobStatuses.Stopped, round >= job.GoalMaximumRounds ? $"used all {job.GoalMaximumRounds} rounds" : $"ran past {job.GoalMaximumMinutes} minutes", teamState, lastReports);
                return;
            }

            round++;
            var roundStartPost = channel.Count;
            var requestB = BuildTeamRequest(job, "B", round, channel, teamState, havenEndpoint, folderKey, null);
            WorkerRequest BuildRequestA() => BuildTeamRequest(job, "A", round, channel, teamState, null, folderKey, personaA);
            WorkerResult? resultA;
            WorkerResult resultB;
            if (havenEndpoint is not null)
            {
                // The real parallel case: B on haven while A takes the laptop, if Shapto isn't using it.
                var taskB = workerRunner.RunAsync(requestB, havenEndpoint, cancellationToken);
                var taskA = TryRunOnLaptopAsync(job, BuildRequestA, taskB, channel, cancellationToken);
                await Task.WhenAll((Task)taskB, taskA);
                resultB = taskB.Result;
                resultA = taskA.Result;
            }
            else
            {
                // haven is down: both on the laptop, one after the other. This whole job already waits for quiet and stops for a chat.
                try
                {
                    resultB = await workerRunner.RunAsync(requestB, null, cancellationToken);
                    resultA = await workerRunner.RunAsync(BuildRequestA(), null, cancellationToken);
                }
                catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException or LmStudioClient.ModelUnavailableException or LmStudioClient.ModelRestartedException && !cancellationToken.IsCancellationRequested)
                {
                    // Both run on the laptop here, so without its model there's nobody to work: the job goes back in the queue
                    // and carries on from this round once a model answers again.
                    throw new HelperEngineFailedException("the laptop's model stopped answering: " + exception.Message, exception);
                }
            }

            channel.Post("B", "report", resultB.Report);
            lastReports["B"] = resultB.Report;
            jobStore.AddToolCalls(job.Id, resultB.ToolCallCount + (resultA?.ToolCallCount ?? 0));
            if (resultA is not null)
            {
                channel.Post("A", "report", resultA.Report);
                lastReports["A"] = resultA.Report;
            }
            else
            {
                channel.Post("Rhodes", "note", "Closure (A) sat this round out: the laptop wasn't free while B worked (Shapto was using it, or a chat stopped her).");
            }

            var (keptChange, improved, checkSummary, goalReached) = await SettleTeamRoundAsync(job, round, folderPath, channel, teamState, cancellationToken);
            teamState = teamState with { BestScore = checkSummary.BestScore, BestCommit = checkSummary.BestCommit };
            jobStore.RecordGoalRound(job.Id, round, checkSummary.Text);
            if (goalReached)
            {
                jobStore.SaveTeamState(teamState);
                FinishTeam(job, JobStatuses.Done, $"the check passed in round {round}", teamState, lastReports);
                return;
            }

            if (channel.BothVotedDoneSince(roundStartPost))
            {
                jobStore.SaveTeamState(teamState);
                FinishTeam(job, JobStatuses.Done, $"both agreed it's done in round {round}", teamState, lastReports);
                return;
            }

            var substantivePosts = channel.All().Count(post => post.Number > roundStartPost && post.Author is "A" or "B" && post.Kind is "finding" or "claim" or "proposal" or "objection" or "answer");
            var progressed = substantivePosts > 0 || keptChange || improved;
            teamState = teamState with { QuietRounds = progressed ? 0 : teamState.QuietRounds + 1 };
            jobStore.SaveTeamState(teamState);
            if (teamState.QuietRounds >= QuietRoundsBeforeStop)
            {
                FinishTeam(job, JobStatuses.Stopped, $"no progress for {QuietRoundsBeforeStop} rounds", teamState, lastReports);
                return;
            }
        }
    }

    /// <summary>
    /// The text one of them gets for a round: the job, their partner, the channel so far and the rules of working together.
    /// </summary>
    private WorkerRequest BuildTeamRequest(Job job, string author, int round, TeamChannel channel, TeamJobState teamState, EngineEndpoint? endpoint, string? folderKey, string? systemPromptA)
    {
        var partner = author == "A" ? "Little Handy (Closure B), on haven" : "Closure (Closure A), on Shapto's laptop";
        var jobText = new StringBuilder();
        jobText.AppendLine($"Team job #{job.Id}, round {round} of at most {job.GoalMaximumRounds}. Shapto isn't here; nobody is waiting on a reply.");
        jobText.AppendLine($"You work on it together with {partner}, as equals, at the same time. You share a channel: post_to_channel, read_channel.");
        jobText.AppendLine(round == 1
            ? "First, agree on a split: read the channel, then post a proposal or a claim for the part you'll take (a file, a folder or a question) before you start on it."
            : "Read the channel below first: answer questions to you, deal with objections, and carry on with your part.");
        jobText.AppendLine(author == "B"
            ? "Closure only works when Shapto's laptop is free: she may join partway through your turn, or sit a round out. Don't wait for her answer; if nobody has claimed a part, claim one and get on with it."
            : "You may be joining partway through Little Handy's turn: read what he's claimed and posted, and take a part he hasn't.");
        jobText.AppendLine("Post findings with their evidence as you go. Review your partner's work (their findings, git diff in the folder) and post an objection when something's wrong, with why.");
        jobText.AppendLine("You can't edit a file your partner claimed: ask in the channel instead. Release a claim when you're finished with it.");
        jobText.AppendLine("When you think the whole job is finished, post kind done with why. It ends when you both post done in the same round. Don't post done just to agree.");
        jobText.AppendLine("You don't write memories here; anything worth remembering goes in your report, and Closure decides later.");
        if (folderKey is not null)
        {
            jobText.AppendLine($"Code lives in {folderKey}, on the branch {teamState.Branch}. Writes there and build/test/git commands there need no approval for this job. Rhodes commits after each round.");
        }

        if (job.GoalCheck is not null)
        {
            var checkText = teamState.CheckMode == "score" ? $"prints a score, lower is better; only rounds that beat the best ({(teamState.BestScore is null ? "none yet" : teamState.BestScore.Value.ToString(CultureInfo.InvariantCulture))}) are kept" : teamState.BaselinePassed == true ? "passes now and must keep passing: a round that breaks it is rolled back" : "fails now; making it pass ends the job";
            jobText.AppendLine($"After each round Rhodes runs `{job.GoalCheck}`: it {checkText}. Its result counts, not what either of you says.");
        }

        jobText.AppendLine("Your context is small: read big files in ranges, and post findings right after you make them.");
        jobText.AppendLine("End your turn with a short report: what you did this round, what you found, what's next.");
        jobText.AppendLine();
        jobText.AppendLine("The job:");
        jobText.AppendLine(job.Brief);
        var channelTail = channel.Tail(MaximumChannelCharactersInRound);
        jobText.AppendLine();
        jobText.AppendLine(channelTail.Length == 0 ? "The channel is empty so far." : "The channel so far:\n" + channelTail);
        channel.TakeNewFor(author);

        var allTools = serviceProvider.GetServices<ICoreTool>().ToList();
        var toolNames = (folderKey is null ? ReadToolNames : ReadToolNames.Concat(TeamWriteToolNames)).ToHashSet();
        var memberTools = allTools
            .Where(coreTool => toolNames.Contains(coreTool.Name))
            .Select(coreTool => ChannelAwareTool.Wrap(coreTool, channel, author))
            .ToList();
        memberTools.Add(new PostToChannelTool(channel, author));
        memberTools.Add(new ReadChannelTool(channel));
        if (author == "B")
        {
            var helperTools = allTools.Where(coreTool => ReadToolNames.Contains(coreTool.Name)).ToList();
            memberTools.Add(new AskHelperTool(workerRunner, helperTools, () => endpoint, fallBackToLaptop: false));
        }

        var thinkingLevel = folderKey is null ? ThinkingLevel.Full : ThinkingLevel.Code;
        return author == "A"
            ? new WorkerRequest(jobText.ToString(), memberTools, thinkingLevel, TeamRoundMaximumSteps, null, "closure a", FallBackToLaptop: false, NotesPath: jobStore.ChannelPath(job.Id), AgentName: "Closure", SystemPrompt: systemPromptA, ActivityKey: WorkerActivity.KeyFor(job.Id, "Closure (A)"))
            : new WorkerRequest(jobText.ToString(), memberTools, thinkingLevel, TeamRoundMaximumSteps, null, "closure b", FallBackToLaptop: false, NotesPath: jobStore.ChannelPath(job.Id), ActivityKey: WorkerActivity.KeyFor(job.Id, "Little Handy (B)"));
    }

    /// <summary>
    /// A's turn while B works on haven. She joins as soon as the laptop is free and Shapto has been quiet for
    /// Jobs:LaptopIdleMinutes, even partway through B's turn (her request is built then, so she sees the channel as it is);
    /// once she's started, the round waits for her. If B finishes before the laptop frees up, she sits the round out.
    /// A chat starting stops her turn. Null when she sat the round out.
    /// </summary>
    private async Task<WorkerResult?> TryRunOnLaptopAsync(Job job, Func<WorkerRequest> buildRequest, Task partnerTask, TeamChannel channel, CancellationToken jobToken)
    {
        var joinedLate = false;
        while (DescribeLaptopWait() is not null || !await helperEngine.LaptopLock.WaitAsync(0, jobToken))
        {
            if (partnerTask.IsCompleted)
            {
                return null;
            }

            joinedLate = true;
            await Task.WhenAny(partnerTask, Task.Delay(LaptopJoinCheckInterval, jobToken));
            jobToken.ThrowIfCancellationRequested();
        }

        if (joinedLate)
        {
            channel.Post("Rhodes", "note", "Closure (A) joins this round now: the laptop just became free.");
        }

        // What she did this turn, so a turn a chat cuts short still leaves a report (and her next round knows what she read).
        var finishedSteps = new List<ToolStep>();
        var builtRequest = buildRequest();
        var request = builtRequest with
        {
            OnToolStep = async toolStep =>
            {
                lock (finishedSteps)
                {
                    finishedSteps.Add(toolStep);
                }

                if (builtRequest.OnToolStep is not null)
                {
                    await builtRequest.OnToolStep(toolStep);
                }
            },
        };
        var turnStopwatch = System.Diagnostics.Stopwatch.StartNew();

        using var laptopCancellation = CancellationTokenSource.CreateLinkedTokenSource(jobToken);
        lock (laptopRunLock)
        {
            runningLaptopJob = laptopCancellation;
        }

        helperEngine.SetBusy(false, $"team job #{job.Id}: Closure A");
        try
        {
            return await workerRunner.RunAsync(request, null, laptopCancellation.Token);
        }
        catch (OperationCanceledException) when (!jobToken.IsCancellationRequested)
        {
            // Shapto started a chat: the laptop is his. Her turn stops, but what she did stays as her report.
            List<ToolStep> stepsSoFar;
            lock (finishedSteps)
            {
                stepsSoFar = [.. finishedSteps];
            }

            logger.LogInformation("Team job {JobId}: Closure A's turn stopped for a chat after {Steps} tool calls", job.Id, stepsSoFar.Count);
            return stepsSoFar.Count == 0 ? null : new WorkerResult(DescribeStoppedTurn(stepsSoFar), stepsSoFar.Count, turnStopwatch.Elapsed.TotalSeconds, "laptop");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidOperationException or LmStudioClient.ModelUnavailableException or LmStudioClient.ModelRestartedException && !jobToken.IsCancellationRequested)
        {
            // The laptop's model went away under her (crashed, unloaded, the engine restarted). That's her turn, not the job:
            // B's round still counts, and she joins again once the model is back.
            logger.LogWarning("Team job {JobId}: Closure A's turn ended because the laptop's model stopped answering: {Message}", job.Id, exception.Message);
            channel.Post("Rhodes", "note", $"Closure (A)'s turn ended early: the laptop's model stopped answering ({exception.Message}). Her edits so far stay; she joins again when it's back.");
            return null;
        }
        finally
        {
            lock (laptopRunLock)
            {
                runningLaptopJob = null;
            }

            helperEngine.SetBusy(false, null);
            helperEngine.LaptopLock.Release();
        }
    }

    /// <summary>
    /// The report for a turn of A's that a chat cut short: what she ran, with the start of each result, so the next round
    /// (hers or B's) doesn't redo it.
    /// </summary>
    private static string DescribeStoppedTurn(IReadOnlyList<ToolStep> steps)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"(Stopped when Shapto started a chat, after {steps.Count} tool calls, before writing a report. What she ran:)");
        foreach (var step in steps.TakeLast(20))
        {
            var arguments = step.Arguments.Length > 100 ? step.Arguments[..100] + "…" : step.Arguments;
            var firstLine = step.Result.Split('\n', 2)[0];
            builder.AppendLine($"- {step.ToolName} {arguments} → {(firstLine.Length > 120 ? firstLine[..120] + "…" : firstLine)}");
        }

        return builder.ToString().TrimEnd();
    }

    private sealed record TeamCheckSummary(string Text, double? BestScore, string? BestCommit);

    /// <summary>
    /// After a round: commit their changes, run the check, and keep or roll back the round by its result. Posts what happened.
    /// </summary>
    private async Task<(bool KeptChange, bool Improved, TeamCheckSummary Summary, bool GoalReached)> SettleTeamRoundAsync(Job job, int round, string? folderPath, TeamChannel channel, TeamJobState teamState, CancellationToken cancellationToken)
    {
        var bestCommit = teamState.BestCommit;
        string? roundCommit = null;
        if (folderPath is not null)
        {
            var statusResult = await RunGitAsync("status --porcelain", folderPath, cancellationToken);
            if (statusResult.Output.Trim().Length > 0)
            {
                await RunGitAsync($"add -A", folderPath, cancellationToken);
                await RunGitAsync($"commit -q -m \"team job #{job.Id}, round {round}\"", folderPath, cancellationToken);
                roundCommit = (await RunGitAsync("rev-parse HEAD", folderPath, cancellationToken)).Output.Trim();
            }
        }

        if (job.GoalCheck is null)
        {
            var noCheckText = roundCommit is null ? "no changes this round" : $"committed round {round} as {roundCommit[..Math.Min(8, roundCommit.Length)]}";
            channel.Post("Rhodes", "note", noCheckText);
            return (roundCommit is not null, false, new TeamCheckSummary(noCheckText, teamState.BestScore, roundCommit ?? bestCommit), false);
        }

        var (passed, score, output) = await RunTeamCheckAsync(job.GoalCheck, folderPath ?? workspaceFolder.RootPath, cancellationToken);
        var outputTail = Tail(output, MaximumCheckCharactersInChannel);
        if (teamState.CheckMode == "score")
        {
            var beatsBest = score is not null && (teamState.BestScore is null || score < teamState.BestScore);
            if (beatsBest)
            {
                channel.Post("Rhodes", "note", $"Round {round} scored {score!.Value.ToString(CultureInfo.InvariantCulture)}: the best so far (was {(teamState.BestScore is null ? "none" : teamState.BestScore.Value.ToString(CultureInfo.InvariantCulture))}). Kept.\n{outputTail}");
                return (roundCommit is not null, true, new TeamCheckSummary($"score {score} (best)\n{outputTail}", score, roundCommit ?? bestCommit), false);
            }

            await RollBackAsync(folderPath, roundCommit, bestCommit, cancellationToken);
            var scoreText = score is null ? "the check failed" : $"it scored {score.Value.ToString(CultureInfo.InvariantCulture)}";
            channel.Post("Rhodes", "note", $"Round {round}: {scoreText}, not better than the best ({(teamState.BestScore is null ? "none" : teamState.BestScore.Value.ToString(CultureInfo.InvariantCulture))}).{(roundCommit is null ? "" : " Rolled back to the best version.")}\n{outputTail}");
            return (false, false, new TeamCheckSummary($"{scoreText}; best stays {teamState.BestScore}\n{outputTail}", teamState.BestScore, bestCommit), false);
        }

        if (teamState.BaselinePassed == true && !passed)
        {
            // The check passed before they started: breaking it undoes the round.
            await RollBackAsync(folderPath, roundCommit, bestCommit, cancellationToken);
            channel.Post("Rhodes", "objection", $"After round {round} the check fails, and it passed before.{(roundCommit is null ? "" : " Rolled back to the last version that passed.")} Find out what broke it.\n{outputTail}");
            return (false, false, new TeamCheckSummary($"failed; rolled back\n{outputTail}", null, bestCommit), false);
        }

        channel.Post("Rhodes", "note", $"After round {round} the check {(passed ? "passes" : "still fails")}.\n{outputTail}");
        var goalReached = teamState.BaselinePassed == false && passed;
        return (roundCommit is not null, false, new TeamCheckSummary($"{(passed ? "passed" : "failed")}\n{outputTail}", null, roundCommit ?? bestCommit), goalReached);
    }

    /// <summary>
    /// Their own branch to work on: a new repo if the folder isn't one, and a starting-point commit with whatever was there,
    /// so a roll back never touches anything from before the job and Shapto can diff or merge the branch afterwards.
    /// </summary>
    private async Task<TeamJobState> StartTeamBranchAsync(Job job, string folderPath, TeamJobState teamState, CancellationToken cancellationToken)
    {
        if ((await RunGitAsync("rev-parse --is-inside-work-tree", folderPath, cancellationToken)).ExitCode != 0)
        {
            await RunGitAsync("init -q", folderPath, cancellationToken);
        }

        var branch = $"rhodes-team-{job.Id}";
        await RunGitAsync($"switch -q -c {branch}", folderPath, cancellationToken);
        await RunGitAsync("add -A", folderPath, cancellationToken);
        await RunGitAsync($"commit -q --allow-empty -m \"team job #{job.Id}: starting point\"", folderPath, cancellationToken);
        var startCommit = (await RunGitAsync("rev-parse HEAD", folderPath, cancellationToken)).Output.Trim();
        var startedState = teamState with { Branch = branch, BestCommit = startCommit };
        jobStore.SaveTeamState(startedState);
        return startedState;
    }

    private async Task RollBackAsync(string? folderPath, string? roundCommit, string? bestCommit, CancellationToken cancellationToken)
    {
        if (folderPath is not null && roundCommit is not null && bestCommit is not null)
        {
            await RunGitAsync($"reset -q --hard {bestCommit}", folderPath, cancellationToken);
        }
    }

    /// <summary>
    /// Runs the job's check. Passed is exit code 0; Score is the last number it printed (only when it passed).
    /// </summary>
    private static async Task<(bool Passed, double? Score, string Output)> RunTeamCheckAsync(string checkCommand, string folderPath, CancellationToken cancellationToken)
    {
        var checkResult = await ProcessRunner.RunAsync(checkCommand, folderPath, CheckTimeout, cancellationToken);
        var passed = !checkResult.TimedOut && checkResult.ExitCode == 0;
        var lastNumber = NumberPattern().Matches(checkResult.Output).LastOrDefault();
        var score = passed && lastNumber is not null && double.TryParse(lastNumber.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedScore) ? parsedScore : (double?)null;
        var header = checkResult.TimedOut ? $"timed out after {CheckTimeout.TotalMinutes:0} min" : $"exit code {checkResult.ExitCode}";
        return (passed, score, header + "\n" + checkResult.Output);
    }

    /// <summary>
    /// git with an identity set, since the workspace may have none configured.
    /// </summary>
    private static Task<ProcessResult> RunGitAsync(string arguments, string folderPath, CancellationToken cancellationToken)
    {
        return ProcessRunner.RunAsync($"git -c user.name=Rhodes -c user.email=rhodes@localhost {arguments}", folderPath, GitTimeout, cancellationToken);
    }

    private void FinishTeam(Job job, string status, string outcome, TeamJobState teamState, IReadOnlyDictionary<string, string> lastReports)
    {
        var report = new StringBuilder();
        report.AppendLine($"Team job: {outcome}.");
        if (teamState.Branch is not null)
        {
            report.AppendLine($"Their work is on the branch {teamState.Branch} in workspace/{job.GoalFolder} (best version: {teamState.BestCommit?[..Math.Min(8, teamState.BestCommit.Length)]}). Nothing is merged; the folder is still on that branch (git switch - goes back).");
        }

        if (teamState.CheckMode == "score")
        {
            report.AppendLine($"Best score: {(teamState.BestScore is null ? "none" : teamState.BestScore.Value.ToString(CultureInfo.InvariantCulture))} (lower is better).");
        }

        foreach (var (author, lastReport) in lastReports.OrderBy(entry => entry.Key))
        {
            report.AppendLine();
            report.AppendLine($"{TeamChannel.DescribeAuthor(author)}'s last report:");
            report.AppendLine(lastReport);
        }

        report.AppendLine();
        report.AppendLine($"The whole conversation is in Data/jobs/{job.Id}-channel.md (check_job shows it).");
        jobStore.Finish(job.Id, status, outcome, report.ToString());
    }

    [GeneratedRegex(@"-?\d+(?:\.\d+)?")]
    private static partial Regex NumberPattern();
}
