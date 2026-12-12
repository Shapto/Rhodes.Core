using System.Diagnostics;
using Rhodes.Core.Settings;

namespace Rhodes.Core.Engines;

/// <summary>
/// Where a request goes when it doesn't go to the laptop's own engine. Name is for logs and the page ("haven"),
/// BaseUrl ends in /v1 like the laptop engine's, ModelName is sent as "model" (a single-model llama-server ignores it).
/// </summary>
public sealed record EngineEndpoint(string Name, string BaseUrl, string ModelName, int ContextTokens);

/// <summary>
/// What the page shows about Closure B's engine. State is "online", "loading", "offline" or "off" (turned off in settings).
/// BusyWith names the background work using it right now, if any.
/// </summary>
public sealed record HelperEngineStatus(bool Enabled, string State, string BaseUrl, DateTimeOffset? CheckedAt, string? Detail, string? BusyWith);

/// <summary>
/// Closure B's engine: the llama.cpp container on haven. When it answers its /health check, background work
/// (jobs, goals, trigger wakes, Little Handy) runs there, next to Closure A on the laptop instead of in turn with her, and A's
/// prompt cache stays hers. When it doesn't, everything falls back to the laptop engine, the way Rhodes worked before.
/// The check is cached for HealthCacheSeconds; a request that fails on haven marks it down at once (MarkDown).
///
/// Settings come from the [helper] section of Data/engines.ini (url, model, context, enabled), else from
/// Helper:BaseUrl / Helper:ModelName / Helper:ContextTokens / Helper:Enabled in appsettings. Both are read on every check,
/// so edits apply without a restart.
///
/// haven's server has one slot (-np 1): two jobs at once would only take turns and wipe each other's cache. So background
/// work takes HavenLock for its whole run, and the laptop's background work (when haven is down) takes LaptopLock.
/// </summary>
public sealed class HelperEngine
{
    public const string EnabledSettingKey = "Helper:Enabled";
    public const string BaseUrlSettingKey = "Helper:BaseUrl";
    public const string ModelNameSettingKey = "Helper:ModelName";
    public const string ContextTokensSettingKey = "Helper:ContextTokens";

    private const string DefaultBaseUrl = "http://192.168.1.180:8088/v1";
    private const string DefaultModelName = "qwen4";
    private const int DefaultContextTokens = 32768;
    private const int HealthCacheSeconds = 30;

    private readonly LocalSettingsFile localSettingsFile;
    private readonly IConfiguration startupConfiguration;
    private readonly EngineCatalog engineCatalog;
    private readonly ILogger<HelperEngine> logger;
    private readonly HttpClient healthClient = new() { Timeout = TimeSpan.FromSeconds(4) };
    private readonly SemaphoreSlim checkLock = new(1, 1);
    private readonly object busyLock = new();

    private string lastState = "offline";
    private string? lastDetail;
    private DateTimeOffset? lastCheckedAt;
    private string? havenBusyWith;
    private string? laptopBusyWith;

    public HelperEngine(LocalSettingsFile localSettingsFile, IConfiguration startupConfiguration, EngineCatalog engineCatalog, ILogger<HelperEngine> logger)
    {
        this.localSettingsFile = localSettingsFile;
        this.startupConfiguration = startupConfiguration;
        this.engineCatalog = engineCatalog;
        this.logger = logger;
    }

    /// <summary>
    /// Held for the whole of one background run on haven (a job, a goal round, a wake).
    /// </summary>
    public SemaphoreSlim HavenLock { get; } = new(1, 1);

    private static readonly AsyncLocal<bool> holdsHavenSlot = new();

    /// <summary>
    /// Whether the code running now already holds HavenLock. Whoever takes the lock sets it (and clears it before
    /// releasing), so a model request made further down the same flow uses the slot it has instead of waiting on itself.
    /// It flows into awaited calls and tasks started from there, never back out to the caller.
    /// </summary>
    public static bool HoldsHavenSlot
    {
        get => holdsHavenSlot.Value;
        set => holdsHavenSlot.Value = value;
    }

    /// <summary>
    /// Held for the whole of one background run on the laptop engine, so a job and a wake never run there together.
    /// </summary>
    public SemaphoreSlim LaptopLock { get; } = new(1, 1);

    /// <summary>
    /// True while background work (a job or a wake) is using the laptop's engine, so titles and the memory pass wait.
    /// </summary>
    public bool IsLaptopBusy => LaptopLock.CurrentCount == 0;

    public bool Enabled => !string.Equals(ReadSetting("enabled", EnabledSettingKey), "false", StringComparison.OrdinalIgnoreCase);

    public string BaseUrl => (ReadSetting("url", BaseUrlSettingKey) ?? DefaultBaseUrl).TrimEnd('/');

    public HelperEngineStatus Status
    {
        get
        {
            lock (busyLock)
            {
                return new HelperEngineStatus(Enabled, Enabled ? lastState : "off", BaseUrl, lastCheckedAt, lastDetail, havenBusyWith);
            }
        }
    }

    public string? LaptopBusyWith
    {
        get
        {
            lock (busyLock)
            {
                return laptopBusyWith;
            }
        }
    }

    /// <summary>
    /// Records what's using an engine, for the pages. Pass null to clear.
    /// </summary>
    public void SetBusy(bool onHaven, string? description)
    {
        lock (busyLock)
        {
            if (onHaven)
            {
                havenBusyWith = description;
            }
            else
            {
                laptopBusyWith = description;
            }
        }
    }

    /// <summary>
    /// haven's engine if it's up right now, otherwise null (meaning: use the laptop engine).
    /// </summary>
    public async Task<EngineEndpoint?> GetIfAvailableAsync(CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            return null;
        }

        await checkLock.WaitAsync(cancellationToken);
        try
        {
            var isFresh = lastCheckedAt is { } checkedAt && DateTimeOffset.Now - checkedAt < TimeSpan.FromSeconds(HealthCacheSeconds);
            if (!isFresh)
            {
                await CheckHealthAsync(cancellationToken);
            }

            return lastState == "online" ? BuildEndpoint() : null;
        }
        finally
        {
            checkLock.Release();
        }
    }

    /// <summary>
    /// A request to haven just failed: treat it as down until the next check, so nothing else waits on it.
    /// </summary>
    public void MarkDown(string reason)
    {
        if (lastState == "online")
        {
            logger.LogWarning("Closure B's engine on haven stopped answering ({Reason}); background work falls back to the laptop", reason);
        }

        lastState = "offline";
        lastDetail = reason;
        lastCheckedAt = DateTimeOffset.Now;
    }

    private async Task CheckHealthAsync(CancellationToken cancellationToken)
    {
        // llama-server's /health sits at the root, not under /v1. 200 = ready, 503 = still loading the model.
        var rootUrl = BaseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? BaseUrl[..^3] : BaseUrl;
        var previousState = lastState;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var response = await healthClient.GetAsync(rootUrl + "/health", cancellationToken);
            lastState = response.IsSuccessStatusCode ? "online" : (int)response.StatusCode == 503 ? "loading" : "offline";
            lastDetail = response.IsSuccessStatusCode ? $"answered in {stopwatch.ElapsedMilliseconds} ms" : $"/health returned {(int)response.StatusCode}";
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            lastState = "offline";
            lastDetail = exception is TaskCanceledException ? "no answer within 4 s" : exception.Message;
        }

        lastCheckedAt = DateTimeOffset.Now;
        if (lastState != previousState)
        {
            logger.LogInformation("Closure B's engine on haven is {State} ({Detail})", lastState, lastDetail);
        }
    }

    private EngineEndpoint BuildEndpoint()
    {
        var contextTokens = int.TryParse(ReadSetting("context", ContextTokensSettingKey), out var configuredTokens) && configuredTokens > 0 ? configuredTokens : DefaultContextTokens;
        return new EngineEndpoint("haven", BaseUrl, ReadSetting("model", ModelNameSettingKey) ?? DefaultModelName, contextTokens);
    }

    /// <summary>
    /// A setting from engines.ini's [helper] section first, then appsettings.Local.json, then appsettings.json.
    /// </summary>
    private string? ReadSetting(string iniKey, string settingKey)
    {
        string? iniValue = null;
        try
        {
            iniValue = IniFile.Read(engineCatalog.EnginesFilePath)
                .FirstOrDefault(section => string.Equals(section.Name, EngineCatalog.HelperSectionName, StringComparison.OrdinalIgnoreCase))?
                .Get(iniKey);
        }
        catch (IOException)
        {
            // No engines.ini (or it's being written): the appsettings values apply.
        }

        var settingValue = iniValue ?? localSettingsFile.Read(settingKey) ?? startupConfiguration[settingKey];
        return string.IsNullOrWhiteSpace(settingValue) ? null : settingValue.Trim();
    }
}
