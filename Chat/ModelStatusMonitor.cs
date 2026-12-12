using System.Net;
using Rhodes.Core.Engines;

namespace Rhodes.Core.Chat;

public static class ModelStates
{
    public const string Online = "online";
    public const string Loading = "loading";
    public const string Offline = "offline";
}

public sealed record ModelStatusSnapshot(string State, string Detail, double? TokensPerSecond, DateTimeOffset CheckedAt, string? Model = null)
{
    /// <summary>
    /// The error a message gets when the model isn't online.
    /// </summary>
    public string DescribeProblem()
    {
        return State == ModelStates.Loading ? "Closure's model is still loading. Try again in a moment." : $"Closure's model isn't available ({Detail}).";
    }
}

/// <summary>
/// Checks the model server every few seconds, so pages can show whether Closure's model is up
/// and a message fails right away instead of hanging when it isn't. While the engine is starting, stopping or
/// calibrating, that's the status. Otherwise in llama-server's router mode it reads the current model's
/// status from /models (and loads it when it isn't loaded); a plain server is asked /health instead.
/// </summary>
public sealed class ModelStatusMonitor : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(2);

    private readonly HttpClient healthClient;
    private readonly EngineManager engineManager;
    private readonly LmStudioClient lmStudioClient;
    private readonly ModelManager modelManager;
    private readonly ILogger<ModelStatusMonitor> logger;
    private readonly SemaphoreSlim checkLock = new(1, 1);
    private ModelStatusSnapshot currentStatus = new(ModelStates.Offline, "not checked yet", null, DateTimeOffset.MinValue);

    // True once llama-server itself has been loading the current model (a load was asked for, or the router said "loading").
    // Only then does "unloaded again" mean a failed load. "Loading" while the engine was still starting doesn't count:
    // right after a cold start the router lists the model as unloaded because nobody has asked it to load yet.
    private bool routerLoadSeen;

    private readonly HelperEngine? helperEngine;

    public ModelStatusMonitor(EngineManager engineManager, LmStudioClient lmStudioClient, ModelManager modelManager, ILogger<ModelStatusMonitor> logger, HelperEngine? helperEngine = null)
    {
        this.helperEngine = helperEngine;
        // The address follows the active engine, so each check builds its URL from engineManager.ServerRoot
        // (/health lives at the server root, not under /v1).
        healthClient = new HttpClient
        {
            Timeout = HealthTimeout,
        };
        this.engineManager = engineManager;
        this.lmStudioClient = lmStudioClient;
        this.modelManager = modelManager;
        this.logger = logger;
    }

    public ModelStatusSnapshot Current => currentStatus with { TokensPerSecond = lmStudioClient.LastTokensPerSecond, Model = modelManager.CurrentModel };

    /// <summary>
    /// Returns the status, checking again first if the last check didn't find the model online,
    /// so a server that just came back up doesn't have to wait for the next poll.
    /// </summary>
    /// <summary>
    /// Whether some engine can take a model request right now: the laptop's model is online, or haven's engine was up at
    /// its last check. Requests themselves go wherever is up (LmStudioClient), so this is the gate for work that can run anywhere.
    /// </summary>
    public bool CanServeNow => currentStatus.State == ModelStates.Online || helperEngine?.Status.State == "online";

    /// <summary>
    /// Null when the laptop's model is online or haven's engine is up (checking both again first), otherwise the problem
    /// a message gets.
    /// </summary>
    public async Task<string?> DescribeUnservableAsync(CancellationToken cancellationToken)
    {
        var laptopStatus = await GetFreshStatusAsync(cancellationToken);
        if (laptopStatus.State == ModelStates.Online)
        {
            return null;
        }

        if (helperEngine is not null && await helperEngine.GetIfAvailableAsync(cancellationToken) is not null)
        {
            return null;
        }

        return laptopStatus.DescribeProblem() + (helperEngine is null ? "" : " haven's engine isn't up either.");
    }

    public async Task<ModelStatusSnapshot> GetFreshStatusAsync(CancellationToken cancellationToken)
    {
        if (currentStatus.State != ModelStates.Online)
        {
            await CheckAsync(cancellationToken);
        }

        return Current;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval);
        do
        {
            await CheckAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task CheckAsync(CancellationToken cancellationToken)
    {
        await checkLock.WaitAsync(cancellationToken);
        try
        {
            var routerModels = await modelManager.RefreshAsync(cancellationToken);
            var engineDescription = DescribeEngine();
            if (engineDescription is not null)
            {
                // The engine is starting, stopping or down: whatever the router does next starts from scratch.
                routerLoadSeen = false;
            }

            var (state, detail) = engineDescription ?? (routerModels is { Count: > 0 } && engineManager.CurrentEngine?.ServesOneModel != true ? CheckRouterModel() : await QueryHealthAsync(cancellationToken));
            if (state != currentStatus.State)
            {
                logger.LogInformation("Model server is now {State} ({Detail})", state, detail);
            }

            currentStatus = new ModelStatusSnapshot(state, detail, null, DateTimeOffset.Now, modelManager.CurrentModel);
        }
        finally
        {
            checkLock.Release();
        }
    }

    /// <summary>
    /// The status while the engine itself isn't simply running (starting, calibrating, stopped, failed), or null when
    /// it is and the server should be asked.
    /// </summary>
    private (string State, string Detail)? DescribeEngine()
    {
        var engineName = engineManager.CurrentEngine?.Name ?? "engine";
        if (engineManager.IsReserved)
        {
            return (ModelStates.Offline, "the laptop engine is reserved for other programs · Closure answers from haven when its engine is up");
        }

        return engineManager.State switch
        {
            EngineStates.Starting or EngineStates.Stopping => (ModelStates.Loading, engineManager.Detail),
            EngineStates.Calibrating => (ModelStates.Loading, engineManager.Detail + " · Closure can't answer until it's done"),
            EngineStates.Stopped => (ModelStates.Offline, $"{engineName} is stopped · press LOAD on the home page"),
            EngineStates.Failed => (ModelStates.Offline, $"{engineName} failed: {engineManager.Detail}"),
            _ => null,
        };
    }

    /// <summary>
    /// Reads the current model's state from the router's list, and starts loading it when it's unloaded
    /// (at startup, or after the router unloaded it), unless Shapto unloaded it on purpose or the last load failed.
    /// </summary>
    private (string State, string Detail) CheckRouterModel()
    {
        var currentEntry = modelManager.CurrentEntry;
        if (currentEntry is null)
        {
            return (ModelStates.Offline, $"model \"{modelManager.CurrentModel}\" isn't in models.ini");
        }

        switch (currentEntry.Status)
        {
            case RouterModelStates.Loaded:
            case RouterModelStates.Sleeping:
                return (ModelStates.Online, "ready · " + currentEntry.Id);
            case RouterModelStates.Loading:
            case RouterModelStates.Downloading:
                routerLoadSeen = true;
                return (ModelStates.Loading, currentEntry.Status + " " + currentEntry.Id);
        }

        if (modelManager.AutoLoadPaused)
        {
            return (ModelStates.Offline, modelManager.LastLoadError is { } loadError ? $"{currentEntry.Id} failed to load: {loadError}" : $"{currentEntry.Id} is unloaded · press LOAD on the home page");
        }

        if (modelManager.IsLoadInProgress)
        {
            routerLoadSeen = true;
            return (ModelStates.Loading, "loading " + currentEntry.Id);
        }

        // Unloaded with no load running: either nothing asked yet (start it) or a load just ended without the model coming up.
        if (routerLoadSeen && currentStatus.State == ModelStates.Loading && currentStatus.Model == currentEntry.Id)
        {
            routerLoadSeen = false;
            modelManager.MarkLoadFailed("it stopped while loading (out of memory?) · see Logs/llama-server.log");
            return (ModelStates.Offline, $"{currentEntry.Id} failed to load · see Logs/llama-server.log");
        }

        routerLoadSeen = true;
        modelManager.StartLoad(currentEntry.Id);
        return (ModelStates.Loading, "loading " + currentEntry.Id);
    }

    /// <summary>
    /// Asks a plain (non-router) model server whether it's ready: /health (llama-server and RustingStrata both have it),
    /// or for a server without one, whether /v1/models answers.
    /// </summary>
    private async Task<(string State, string Detail)> QueryHealthAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var response = await healthClient.GetAsync(engineManager.ServerRoot + "/health", cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return (ModelStates.Online, engineManager.CurrentEngine?.ServesOneModel == true ? "ready · " + modelManager.CurrentModel : "ready");
            }

            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                return (ModelStates.Loading, "loading the model");
            }

            if (response.StatusCode != HttpStatusCode.NotFound)
            {
                return (ModelStates.Offline, $"health check returned {(int)response.StatusCode}");
            }

            using var modelsResponse = await healthClient.GetAsync(engineManager.BaseUrl + "/models", cancellationToken);
            return modelsResponse.IsSuccessStatusCode ? (ModelStates.Online, "ready (no /health; /v1/models answered)") : (ModelStates.Offline, $"no /health, and /v1/models returned {(int)modelsResponse.StatusCode}");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // A server that's busy can miss one check, so a timeout doesn't count as gone.
            return (ModelStates.Offline, $"no answer within {HealthTimeout.TotalSeconds:0} s");
        }
        catch (HttpRequestException exception)
        {
            engineManager.ReportUnreachable(exception.Message);
            return (ModelStates.Offline, exception.Message);
        }
    }
}
