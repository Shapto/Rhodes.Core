using System.Text.Json.Nodes;
using Rhodes.Core.Chat;
using Rhodes.Core.Engines;
using Rhodes.Core.Heartbeat;
using Rhodes.Core.Memory;

namespace Rhodes.Core.Triggers;

/// <summary>
/// What a manual "check now" found, for the Triggers page.
/// </summary>
public sealed record TriggerCheckReport(long TriggerId, string Name, string State, string Text, bool Fired, string Outcome);

/// <summary>
/// The Triggers page's engine panel: Closure B on haven, the laptop, and the wake queue.
/// </summary>
public sealed record TriggerEngineStatus(HelperEngineStatus Haven, string LaptopModelState, int QueuedWakes, string? RunningWake, string? RunningOn, string? WaitingFor);

/// <summary>
/// Replaces the heartbeat's timed ticks: Closure is only woken when something happened.
/// Two loops run side by side:
/// - The check loop runs each enabled trigger's check on its interval (and all of them right after the laptop wakes up,
///   to catch up on what haven did meanwhile). Checks are plain code: no model involved.
/// - The wake loop hands fired triggers to Closure. With haven's engine up, that's Closure B, and it runs right away,
///   in parallel with whatever Shapto is doing with Closure A on the laptop. With haven's engine down, it's the old way:
///   the laptop's engine, only once Shapto has been quiet for a while, stopped by any chat that starts, and run again after.
/// </summary>
public sealed class TriggerService : BackgroundService
{
    private static readonly TimeSpan CheckLoopInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WakeLoopInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SleepGap = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan WakeExpiry = TimeSpan.FromHours(24);

    private readonly TriggerStore triggerStore;
    private readonly IReadOnlyDictionary<string, ITriggerCheck> checksByKind;
    private readonly HeartbeatRunner heartbeatRunner;
    private readonly HeartbeatStore heartbeatStore;
    private readonly Memory.MemoryReviewer memoryReviewer;
    private readonly HelperEngine helperEngine;
    private readonly ActivityTracker activityTracker;
    private readonly ModelStatusMonitor modelStatusMonitor;
    private readonly ILogger<TriggerService> logger;
    private readonly bool enabled;
    private readonly TimeSpan laptopIdleTime;
    private readonly SemaphoreSlim checkLock = new(1, 1);
    private readonly SemaphoreSlim wakeSignal = new(0, 1);
    private readonly object stateLock = new();

    private DateTimeOffset lastCheckLoopAt = DateTimeOffset.Now;
    private CancellationTokenSource? runningLaptopWakeCancellation;
    private string? runningWakeName;
    private string? runningWakeEngine;

    public TriggerService(TriggerStore triggerStore, IEnumerable<ITriggerCheck> triggerChecks, HeartbeatRunner heartbeatRunner, HeartbeatStore heartbeatStore, HelperEngine helperEngine, ActivityTracker activityTracker, ModelStatusMonitor modelStatusMonitor, Memory.MemoryReviewer memoryReviewer, IConfiguration configuration, ILogger<TriggerService> logger)
    {
        this.memoryReviewer = memoryReviewer;
        this.triggerStore = triggerStore;
        checksByKind = triggerChecks.ToDictionary(triggerCheck => triggerCheck.Kind);
        this.heartbeatRunner = heartbeatRunner;
        this.heartbeatStore = heartbeatStore;
        this.helperEngine = helperEngine;
        this.activityTracker = activityTracker;
        this.modelStatusMonitor = modelStatusMonitor;
        this.logger = logger;
        enabled = configuration.GetValue("Triggers:Enabled", true);
        laptopIdleTime = TimeSpan.FromMinutes(configuration.GetValue("Triggers:LaptopIdleMinutes", 10));
        activityTracker.ChatStarted += StopLaptopWake;
    }

    /// <summary>
    /// True while background work (a wake or one of Closure B's jobs) is using the laptop's engine, so other background
    /// work there (titles, the memory pass) waits. Work on haven doesn't count: it leaves the laptop free.
    /// </summary>
    public bool IsLaptopWakeRunning
    {
        get
        {
            return helperEngine.IsLaptopBusy;
        }
    }

    public IReadOnlyCollection<ITriggerCheck> Checks => checksByKind.Values.ToList();

    public bool IsKnownKind(string kind) => checksByKind.ContainsKey(kind);

    /// <summary>
    /// The home page's heartbeat row, kept in the old shape so the page keeps working.
    /// </summary>
    public HeartbeatStatus GetHeartbeatStatus()
    {
        var engineStatus = GetEngineStatus();
        var watchingCount = triggerStore.List().Count(trigger => trigger.Enabled);
        var waitingFor = !enabled ? "triggers are turned off in settings" : engineStatus.QueuedWakes > 0 ? engineStatus.WaitingFor : $"{watchingCount} triggers watching · haven's engine {engineStatus.Haven.State}";
        return new HeartbeatStatus(enabled, engineStatus.RunningWake is not null, waitingFor, heartbeatStore.GetLastTickAt(), activityTracker.LastActivityAt, (int)laptopIdleTime.TotalMinutes, 0, heartbeatRunner.AllowWeb);
    }

    public TriggerEngineStatus GetEngineStatus()
    {
        var queuedCount = triggerStore.ListQueuedWakes().Count;
        lock (stateLock)
        {
            return new TriggerEngineStatus(helperEngine.Status, modelStatusMonitor.Current.State, queuedCount, runningWakeName, runningWakeEngine, queuedCount > 0 && runningWakeName is null ? DescribeLaptopWait() ?? "starting soon" : null);
        }
    }

    /// <summary>
    /// Runs one trigger's check now, acting on it exactly as a scheduled check would.
    /// </summary>
    public async Task<TriggerCheckReport?> CheckNowAsync(long triggerId, CancellationToken cancellationToken)
    {
        var trigger = triggerStore.Get(triggerId);
        if (trigger is null)
        {
            return null;
        }

        await checkLock.WaitAsync(cancellationToken);
        try
        {
            return await CheckAsync(trigger, cancellationToken);
        }
        finally
        {
            checkLock.Release();
            SignalWakeLoop();
        }
    }

    /// <summary>
    /// The home page's button: every enabled trigger checked now, whatever its interval.
    /// </summary>
    public async Task<IReadOnlyList<TriggerCheckReport>> CheckAllNowAsync(CancellationToken cancellationToken)
    {
        await checkLock.WaitAsync(cancellationToken);
        try
        {
            var reports = new List<TriggerCheckReport>();
            foreach (var trigger in triggerStore.List().Where(trigger => trigger.Enabled))
            {
                reports.Add(await CheckAsync(trigger, cancellationToken));
            }

            return reports;
        }
        finally
        {
            checkLock.Release();
            SignalWakeLoop();
        }
    }

    /// <summary>
    /// Queues a wake for a trigger with its last finding, without checking: for trying out a trigger's prompt.
    /// </summary>
    /// <summary>
    /// The home page's WRITE ONE NOW: wakes Closure to write a journal entry, through the first journal trigger
    /// (made, disabled, if there isn't one). Returns the trigger's id.
    /// </summary>
    public long WriteJournalNow()
    {
        var journalTrigger = triggerStore.List().FirstOrDefault(trigger => trigger.Kind == JournalCheck.JournalKind);
        var triggerId = journalTrigger?.Id ?? triggerStore.Create(DefaultJournalTrigger);
        WakeNow(triggerId);
        return triggerId;
    }

    /// <summary>
    /// The journal trigger a new install gets: off, so she only writes when Shapto starts it, until he gives it a time.
    /// </summary>
    private static readonly TriggerInput DefaultJournalTrigger = new("journal", false, JournalCheck.JournalKind, new JsonObject { ["time"] = "" }, 1440, false, TriggerActions.Wake, "");

    public bool WakeNow(long triggerId)
    {
        var trigger = triggerStore.Get(triggerId);
        if (trigger is null)
        {
            return false;
        }

        var text = "(Shapto started this wake by hand to try the trigger out.) Last finding: " + (trigger.LastText ?? "none yet");
        var runId = triggerStore.AddManualRun(trigger, text);
        triggerStore.EnqueueOrMerge(runId, trigger.Id, text);
        SignalWakeLoop();
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!enabled)
        {
            logger.LogInformation("Triggers are turned off (Triggers:Enabled)");
            return;
        }

        var wakeLoop = RunWakeLoopAsync(stoppingToken);
        var isCatchUp = true;
        using var timer = new PeriodicTimer(CheckLoopInterval);
        do
        {
            var now = DateTimeOffset.Now;
            if (now - lastCheckLoopAt > SleepGap)
            {
                // The timer couldn't fire while the laptop slept: catch up on everything haven did meanwhile.
                logger.LogInformation("Triggers: the laptop woke up after {Minutes:0} min; checking every trigger that checks on wake", (now - lastCheckLoopAt).TotalMinutes);
                isCatchUp = true;
            }

            lastCheckLoopAt = now;
            try
            {
                await RunDueChecksAsync(now, isCatchUp, stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Triggers: the check loop failed");
            }

            isCatchUp = false;
            SignalWakeLoop();
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));

        await wakeLoop;
    }

    private async Task RunDueChecksAsync(DateTimeOffset now, bool isCatchUp, CancellationToken cancellationToken)
    {
        await checkLock.WaitAsync(cancellationToken);
        try
        {
            foreach (var trigger in triggerStore.List().Where(trigger => trigger.Enabled && IsDue(trigger, now, isCatchUp)))
            {
                await CheckAsync(trigger, cancellationToken);
            }
        }
        finally
        {
            checkLock.Release();
        }
    }

    private static bool IsDue(TriggerDefinition trigger, DateTimeOffset now, bool isCatchUp)
    {
        if (trigger.LastCheckedAt is not { } lastCheckedAt)
        {
            return true;
        }

        var isScheduled = IsScheduledKind(trigger.Kind);
        if (isScheduled && ScheduleCheck.GetTodaysTime(trigger, now) is { } todaysTime)
        {
            return now >= todaysTime && lastCheckedAt < todaysTime;
        }

        var sinceLastCheck = now - lastCheckedAt;
        return sinceLastCheck >= TimeSpan.FromMinutes(trigger.IntervalMinutes) || isCatchUp && trigger.CheckOnWake && !isScheduled && sinceLastCheck > TimeSpan.FromMinutes(1);
    }

    /// <summary>
    /// One check, recorded, and acted on if it fired. The caller holds checkLock.
    /// </summary>
    private async Task<TriggerCheckReport> CheckAsync(TriggerDefinition trigger, CancellationToken cancellationToken)
    {
        TriggerCheckResult result;
        if (!checksByKind.TryGetValue(trigger.Kind, out var triggerCheck))
        {
            result = TriggerCheckResult.Failed($"unknown kind \"{trigger.Kind}\"", trigger.Cursor);
        }
        else if (IsScheduledKind(trigger.Kind) && trigger.LastCheckedAt is null)
        {
            // A new schedule starts counting from now instead of firing the moment it's saved.
            result = TriggerCheckResult.Ok("waiting for its first scheduled time", null);
        }
        else
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(CheckTimeout);
            try
            {
                result = await triggerCheck.RunAsync(trigger, timeoutSource.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                result = TriggerCheckResult.Failed($"the check took over {CheckTimeout.TotalMinutes:0} min and was stopped", trigger.Cursor);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Trigger {TriggerName}: the check crashed", trigger.Name);
                result = TriggerCheckResult.Failed(exception.Message, trigger.Cursor);
            }
        }

        // State-like findings (a full disk) fire when they turn bad; event-like ones (new log lines, a push) every time.
        var fired = result.State == TriggerStates.Bad && (result.IsEvent || trigger.LastState != TriggerStates.Bad);
        if (fired && trigger.Kind == MemoryTidyCheck.MemoryTidyKind)
        {
            // The tidy is its own work, not a wake: it runs in the background and reports with a card.
            var tidyRunId = triggerStore.RecordCheck(trigger, DateTimeOffset.Now, result, fired, TriggerRunOutcomes.Running);
            StartMemoryTidy(trigger, tidyRunId);
            return new TriggerCheckReport(trigger.Id, trigger.Name, result.State, result.Text, fired, TriggerRunOutcomes.Running);
        }

        var outcome = !fired ? TriggerRunOutcomes.None : trigger.Action switch
        {
            TriggerActions.Card => TriggerRunOutcomes.Card,
            TriggerActions.Log => TriggerRunOutcomes.Logged,
            _ => TriggerRunOutcomes.None,
        };
        var runId = triggerStore.RecordCheck(trigger, DateTimeOffset.Now, result, fired, outcome);
        if (fired)
        {
            logger.LogInformation("Trigger {TriggerName} fired ({Action}): {Text}", trigger.Name, trigger.Action, result.Text.ReplaceLineEndings(" "));
            if (trigger.Action == TriggerActions.Card)
            {
                var cardTitle = trigger.Name.Length > 70 ? trigger.Name[..70] : trigger.Name;
                var cardBody = result.Text.Length > 450 ? result.Text[..450] + "…" : result.Text;
                heartbeatStore.AddBriefCard(null, cardTitle, cardBody);
            }
            else if (trigger.Action == TriggerActions.Wake)
            {
                triggerStore.EnqueueOrMerge(runId, trigger.Id, result.Text);
                outcome = TriggerRunOutcomes.Queued;
            }
        }

        return new TriggerCheckReport(trigger.Id, trigger.Name, result.State, result.Text, fired, outcome);
    }

    /// <summary>
    /// Kinds that fire on a schedule (an interval, or daily after a set time) rather than on something they found.
    /// </summary>
    private static bool IsScheduledKind(string kind) => kind is "schedule" or JournalCheck.JournalKind or MemoryTidyCheck.MemoryTidyKind;

    /// <summary>
    /// Runs the memory tidy in the background: on haven's engine when it's up and free, else on the laptop between Shapto's
    /// messages (MemoryReviewer waits for a quiet model there). Records how it went and leaves a card in the brief.
    /// </summary>
    private void StartMemoryTidy(TriggerDefinition trigger, long runId)
    {
        var maximumChanges = (int)Math.Clamp(trigger.GetNumberSetting("maximum_changes", 20), 1, 200);
        var applyDeletes = trigger.GetSetting("deletes", "ask") == "auto";
        _ = Task.Run(async () =>
        {
            var engineName = "laptop";
            try
            {
                var havenEndpoint = await helperEngine.GetIfAvailableAsync(CancellationToken.None);
                var usesHaven = havenEndpoint is not null && await helperEngine.HavenLock.WaitAsync(0);
                MemoryTidyResult tidyResult;
                HelperEngine.HoldsHavenSlot = usesHaven;
                try
                {
                    engineName = usesHaven ? havenEndpoint!.Name : "laptop";
                    RecordTidyOutcome(TriggerRunOutcomes.Running);
                    tidyResult = await memoryReviewer.TidyAsync(maximumChanges, applyDeletes, usesHaven ? havenEndpoint : null, CancellationToken.None);
                }
                finally
                {
                    if (usesHaven)
                    {
                        HelperEngine.HoldsHavenSlot = false;
                        helperEngine.HavenLock.Release();
                    }
                }

                RecordTidyOutcome(TriggerRunOutcomes.Done);
                if (!tidyResult.Skipped && (tidyResult.Changes > 0 || tidyResult.DeletesProposed > 0))
                {
                    heartbeatStore.AddBriefCard(null, "memory tidy", char.ToUpperInvariant(tidyResult.Describe()[0]) + tidyResult.Describe()[1..] + ". Every change can be undone on the memory panel (TIDY CHANGES).");
                }
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Trigger {TriggerName}: the memory tidy failed", trigger.Name);
                RecordTidyOutcome(TriggerRunOutcomes.Failed);
            }

            // A tidy started from the memory panel without a trigger has no run to record.
            void RecordTidyOutcome(string outcome)
            {
                if (runId != 0)
                {
                    triggerStore.SetRunOutcome(runId, outcome, engineName);
                }
            }
        });
    }

    /// <summary>
    /// The memory panel's TIDY NOW: runs the memory tidy right away with the memory tidy trigger's settings (or the defaults
    /// when there's no such trigger). Returns false when a review or tidy is already running.
    /// </summary>
    public bool RunMemoryTidyNow()
    {
        if (memoryReviewer.GetStatus().Running)
        {
            return false;
        }

        var tidyTrigger = triggerStore.List().FirstOrDefault(trigger => trigger.Kind == MemoryTidyCheck.MemoryTidyKind)
            ?? new TriggerDefinition(0, "memory tidy", true, MemoryTidyCheck.MemoryTidyKind, new JsonObject(), 1440, false, TriggerActions.Log, "", DateTimeOffset.Now, null, null, null, null, null);
        var runId = tidyTrigger.Id == 0 ? 0 : triggerStore.AddManualRun(tidyTrigger, "(Shapto started the memory tidy from the memory panel.)");
        StartMemoryTidy(tidyTrigger, runId);
        return true;
    }

    /// <summary>
    /// Adds the memory tidy trigger once, on the first start after it existed, so it runs without being set up by hand.
    /// A marker file remembers that, so deleting the trigger on the page keeps it deleted.
    /// </summary>
    public static void AddMemoryTidyOnce(TriggerStore triggerStore, string scriptsFolder)
    {
        var markerPath = Path.Combine(scriptsFolder, ".memory-tidy-added");
        if (File.Exists(markerPath))
        {
            return;
        }

        Directory.CreateDirectory(scriptsFolder);
        if (!triggerStore.List().Any(trigger => trigger.Kind == MemoryTidyCheck.MemoryTidyKind))
        {
            triggerStore.Create(new TriggerInput("memory tidy", true, MemoryTidyCheck.MemoryTidyKind, new JsonObject { ["time"] = "", ["maximum_changes"] = "20", ["deletes"] = "ask" }, 1440, false, TriggerActions.Log, ""));
        }

        File.WriteAllText(markerPath, "The memory tidy trigger was added once; delete this file to have it added again.\n");
    }

    /// <summary>
    /// Hands queued wakes to Closure, one at a time: on haven whenever its engine is up, on the laptop only when it's free.
    /// </summary>
    private async Task RunWakeLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await wakeSignal.WaitAsync(WakeLoopInterval, stoppingToken);
                while (await RunNextWakeAsync(stoppingToken))
                {
                    // Keep going while there are wakes that can run now.
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Triggers: the wake loop failed");
            }
        }
    }

    /// <summary>
    /// Runs the oldest queued wake if an engine can take it now. Returns true when it ran one (so the loop tries the next).
    /// </summary>
    private async Task<bool> RunNextWakeAsync(CancellationToken stoppingToken)
    {
        var queuedWakes = triggerStore.ListQueuedWakes();
        foreach (var expiredWake in queuedWakes.Where(wake => DateTimeOffset.Now - wake.FiredAt > WakeExpiry))
        {
            triggerStore.SetRunOutcome(expiredWake.RunId, TriggerRunOutcomes.Dropped);
            logger.LogInformation("Trigger {TriggerName}: a wake waited over a day and was dropped", expiredWake.TriggerName);
        }

        var wake = queuedWakes.FirstOrDefault(queuedWake => DateTimeOffset.Now - queuedWake.FiredAt <= WakeExpiry);
        if (wake is null)
        {
            return false;
        }

        // haven's one slot is shared with Closure B's jobs: a wake takes it when it's free. When a long job holds it, the wake
        // runs on the laptop if the laptop is free, rather than waiting an hour behind a goal.
        var havenEndpoint = await helperEngine.GetIfAvailableAsync(stoppingToken);
        if (havenEndpoint is not null && await helperEngine.HavenLock.WaitAsync(0, stoppingToken))
        {
            HelperEngine.HoldsHavenSlot = true;
            try
            {
                return await RunWakeOnHavenAsync(wake, havenEndpoint, stoppingToken);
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
            return await RunWakeOnLaptopAsync(wake, stoppingToken);
        }
        finally
        {
            helperEngine.LaptopLock.Release();
        }
    }

    /// <summary>
    /// Closure B: runs next to whatever Shapto is doing on the laptop, so a chat starting doesn't stop it.
    /// If haven fails partway, the wake goes back in the queue and runs again on whichever engine is free.
    /// </summary>
    private async Task<bool> RunWakeOnHavenAsync(TriggerWake wake, EngineEndpoint havenEndpoint, CancellationToken stoppingToken)
    {
        SetRunning(wake, havenEndpoint.Name);
        triggerStore.SetRunOutcome(wake.RunId, TriggerRunOutcomes.Running, havenEndpoint.Name);
        try
        {
            var tick = await heartbeatRunner.RunWakeAsync(wake, havenEndpoint, stoppingToken);
            triggerStore.SetRunOutcome(wake.RunId, tick.Outcome == HeartbeatOutcomes.Failed ? TriggerRunOutcomes.Failed : TriggerRunOutcomes.Done, havenEndpoint.Name, tick.Id);
            return true;
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or IOException)
        {
            helperEngine.MarkDown(exception.Message);
            triggerStore.SetRunOutcome(wake.RunId, TriggerRunOutcomes.Queued);
            return true;
        }
        catch (OperationCanceledException)
        {
            triggerStore.SetRunOutcome(wake.RunId, TriggerRunOutcomes.Queued);
            throw;
        }
        finally
        {
            SetRunning(null, null);
        }
    }

    /// <summary>
    /// The fallback: the laptop's engine, which Closure A needs for chats. A chat starting stops the wake; it goes back
    /// in the queue and runs once Shapto is quiet again. Afterwards the latest chat's cache is warmed back up.
    /// </summary>
    private async Task<bool> RunWakeOnLaptopAsync(TriggerWake wake, CancellationToken stoppingToken)
    {
        using var wakeCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        lock (stateLock)
        {
            runningLaptopWakeCancellation = wakeCancellation;
        }

        SetRunning(wake, "laptop");
        triggerStore.SetRunOutcome(wake.RunId, TriggerRunOutcomes.Running, "laptop");
        try
        {
            var tick = await heartbeatRunner.RunWakeAsync(wake, null, wakeCancellation.Token);
            triggerStore.SetRunOutcome(wake.RunId, tick.Outcome == HeartbeatOutcomes.Failed ? TriggerRunOutcomes.Failed : TriggerRunOutcomes.Done, "laptop", tick.Id);
            try
            {
                await heartbeatRunner.WarmUpLatestChatAsync(wakeCancellation.Token);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Triggers: warming the latest chat back up failed");
            }

            return true;
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            // A chat started: the wake waits for the next quiet stretch.
            triggerStore.SetRunOutcome(wake.RunId, TriggerRunOutcomes.Queued);
            return false;
        }
        catch (OperationCanceledException)
        {
            triggerStore.SetRunOutcome(wake.RunId, TriggerRunOutcomes.Queued);
            throw;
        }
        finally
        {
            lock (stateLock)
            {
                runningLaptopWakeCancellation = null;
            }

            SetRunning(null, null);
        }
    }

    /// <summary>
    /// Why a wake can't run on the laptop right now, in words for the pages; null when it can.
    /// </summary>
    private string? DescribeLaptopWait()
    {
        if (modelStatusMonitor.Current.State != ModelStates.Online)
        {
            return "haven isn't free and the laptop's model isn't online";
        }

        if (activityTracker.IsChatRunning)
        {
            return "haven isn't free · the laptop is busy with a chat";
        }

        var quietFor = DateTimeOffset.Now - activityTracker.LastActivityAt;
        return quietFor < laptopIdleTime ? $"haven isn't free · on the laptop after {laptopIdleTime.TotalMinutes:0} min of quiet (now {Math.Max(0, (int)quietFor.TotalMinutes)} min)" : null;
    }

    private void SetRunning(TriggerWake? wake, string? engineName)
    {
        lock (stateLock)
        {
            helperEngine.SetBusy((engineName ?? runningWakeEngine) == "haven", wake is null ? null : "wake: " + wake.TriggerName);
            runningWakeName = wake?.TriggerName;
            runningWakeEngine = engineName;
        }
    }

    private void StopLaptopWake()
    {
        lock (stateLock)
        {
            runningLaptopWakeCancellation?.Cancel();
        }
    }

    private void SignalWakeLoop()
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

    public override void Dispose()
    {
        activityTracker.ChatStarted -= StopLaptopWake;
        checkLock.Dispose();
        wakeSignal.Dispose();
        base.Dispose();
    }

    /// <summary>
    /// The triggers a fresh install starts with: haven's disks, its containers, and whether it answers at all.
    /// Plus a disabled example of a script trigger, and the scripts folder with a README.
    /// </summary>
    public static void SeedDefaults(TriggerStore triggerStore, string scriptsFolder)
    {
        if (!Directory.Exists(scriptsFolder))
        {
            Directory.CreateDirectory(scriptsFolder);
            File.WriteAllText(Path.Combine(scriptsFolder, "README.md"), ScriptsReadme);
            File.WriteAllText(Path.Combine(scriptsFolder, "example-check.sh"), ExampleScript);
        }

        if (!triggerStore.IsEmpty())
        {
            return;
        }

        triggerStore.Create(new TriggerInput("haven disk space", true, "haven_metric", new JsonObject { ["metric"] = "disk", ["mount"] = "", ["above"] = "90" }, 30, true, TriggerActions.Wake,
            "Say which disk it is and what is most likely filling it: check the containers and their logs. Remember /DATA holds media and backups, /mnt/SSDStorage holds models, databases and the Minecraft servers. End with what Shapto could delete or move."));
        triggerStore.Create(new TriggerInput("haven containers", true, "haven_container", new JsonObject { ["containers"] = "*" }, 10, true, TriggerActions.Wake,
            "Read the log of the container that stopped or restarted (haven_containers, action logs) and find out why. If it crashed, quote the error lines. If it was stopped on purpose (no errors, clean shutdown), a journal line is enough."));
        triggerStore.Create(new TriggerInput("haven reachable", true, "haven_metric", new JsonObject { ["metric"] = "reachable" }, 10, true, TriggerActions.Card, ""));
        triggerStore.Create(DefaultJournalTrigger);
        triggerStore.Create(new TriggerInput("example script", false, "script", new JsonObject { ["file"] = "example-check.sh", ["timeout_seconds"] = "60" }, 60, true, TriggerActions.Card, ""));
    }

    private const string ScriptsReadme = """
        # Trigger scripts

        A trigger of the kind "script" runs one of these files on the laptop and reads the **last line it prints** as JSON:

            {"fire": true, "text": "what happened, in a sentence or a few lines"}

        - `fire`: true when something is wrong or happened. (Or `"state": "bad"` / `"ok"`.)
        - `text`: what Closure (or the card) gets. Shown on the Triggers page either way.
        - `cursor` (optional): any text to remember until the next run; it comes back in `$TRIGGER_CURSOR`.
        - `event` (optional): true to fire every time it's bad. Without it, a trigger fires once when it turns bad
          and not again until it has been ok in between (a full disk doesn't fire every 10 minutes).

        The script also gets `$TRIGGER_NAME`, `$TRIGGER_LAST_STATE` and `$TRIGGER_SETTINGS` (the trigger's settings as JSON).
        `.sh` runs with bash, `.py` with python3; anything else must be executable. A non-zero exit code counts as the
        check failing, not as firing. It runs in this folder, with a timeout (60 s unless the trigger says otherwise).

        To reach haven from a script: `ssh -o BatchMode=yes shapto@192.168.1.180 'command'` (the same key Rhodes uses).
        """;

    private const string ExampleScript = """
        #!/usr/bin/env bash
        # Example: fires when the newest file in ~/Backups is more than two days old.
        # Copy it, change it, and point a "script" trigger at the copy.
        set -euo pipefail

        backupFolder="$HOME/Backups"
        newestFile=$(ls -t "$backupFolder" 2>/dev/null | head -n 1 || true)
        if [[ -z "$newestFile" ]]; then
            echo '{"fire": true, "text": "There are no backups in ~/Backups at all."}'
            exit 0
        fi

        ageHours=$(( ( $(date +%s) - $(stat -c %Y "$backupFolder/$newestFile") ) / 3600 ))
        if (( ageHours > 48 )); then
            echo "{\"fire\": true, \"text\": \"The newest backup ($newestFile) is $ageHours hours old.\"}"
        else
            echo "{\"fire\": false, \"text\": \"Newest backup is $ageHours hours old.\"}"
        fi
        """;
}
