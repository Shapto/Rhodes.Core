using Microsoft.AspNetCore.Mvc;
using Rhodes.Core.Approvals;
using Rhodes.Core.Chat;
using Rhodes.Core.Documents;
using Rhodes.Core.Memory;
using Rhodes.Core.Settings;
using Rhodes.Core.Tools;
using Rhodes.Core.Web;
using Rhodes.Core.Workspace;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Rhodes.Core.Heartbeat;
using Rhodes.Core.Triggers;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true);

// Everything lives in one RhodesIsland folder, so the core finds its Data folder by walking up from wherever it runs
// (RhodesIsland\Core when published, RhodesIsland\Rhodes.Core\bin\� when run from source). Settings and keys in
// Data\appsettings.Local.json win over the ones next to the core, so publishing a new build never loses them.
var rhodesDataFolder = builder.Configuration["Rhodes:DataFolder"] ?? FindDataFolder(AppContext.BaseDirectory) ?? FindDataFolder(builder.Environment.ContentRootPath);
if (rhodesDataFolder is not null)
{
    builder.Configuration.AddJsonFile(Path.Combine(rhodesDataFolder, "appsettings.Local.json"), optional: true);
}

var configuredDatabasePath = builder.Configuration["Memory:DatabasePath"];
// A Memory:DatabasePath that's set but doesn't exist is almost always a typo: stop instead of quietly using another memory.db.
if (!string.IsNullOrWhiteSpace(configuredDatabasePath) && !File.Exists(configuredDatabasePath))
{
    throw new InvalidOperationException($"Memory:DatabasePath is set to \"{configuredDatabasePath}\", but there's no file there. Fix the path, or remove the setting to use Data/memory.db.");
}

var databasePath = !string.IsNullOrWhiteSpace(configuredDatabasePath) ? configuredDatabasePath : rhodesDataFolder is null ? null : Path.Combine(rhodesDataFolder, "memory.db");
if (databasePath is null || !File.Exists(databasePath))
{
    throw new InvalidOperationException($"Couldn't find memory.db. Put the core inside the RhodesIsland folder next to Data, or set Memory:DatabasePath (it was \"{configuredDatabasePath}\").");
}

var memoryStore = new MemoryStore(databasePath);
var memoryBackupFolder = builder.Configuration["Memory:BackupFolder"];
memoryStore.CreateBackup(string.IsNullOrWhiteSpace(memoryBackupFolder) ? Path.Combine(Path.GetDirectoryName(databasePath)!, "backups") : memoryBackupFolder, builder.Configuration.GetValue("Memory:BackupCopiesToKeep", 7));
builder.Services.AddSingleton(memoryStore);
var decayHalfLifeDays = builder.Configuration.GetValue("Memory:DecayHalfLifeDays", 30.0);
builder.Services.AddSingleton(new MemoryRanker(memoryStore, decayHalfLifeDays));
builder.Services.AddSingleton<ICoreTool, SearchMemoryTool>();
builder.Services.AddSingleton<ICoreTool, SaveMemoryTool>();
builder.Services.AddSingleton<ICoreTool, UpdateMemoryTool>();
builder.Services.AddSingleton<ICoreTool, ForgetMemoryTool>();
builder.Services.AddSingleton<ICoreTool, WebSearchTool>();
builder.Services.AddSingleton<ICoreTool, WebFetchTool>();
builder.Services.AddSingleton<ICoreTool, SearchDocumentTool>();
builder.Services.AddSingleton<ICoreTool, ReadDocumentTool>();
builder.Services.AddSingleton<ICoreTool, SearchChatsTool>();
builder.Services.AddSingleton<ICoreTool, ReadChatTool>();
builder.Services.AddSingleton<ICoreTool, AskShaptoTool>();

// Her workspace (a sandbox folder for code) and the approval cards that guard writes, commands and the web.
var dataFolder = Path.GetDirectoryName(databasePath)!;
var workspacePath = builder.Configuration["Workspace:Path"] ?? Path.Combine(dataFolder, "workspace");
builder.Services.AddSingleton(new WorkspaceFolder(workspacePath));
// Shapto's AGENTS.md notes per workspace folder, and each chat's todo list (Data/todos).
FolderNotes.Configure(workspacePath);
TodoLists.Configure(Path.Combine(dataFolder, "todos"));
builder.Services.AddSingleton<ICoreTool, TodoTool>();
// Her skills (Data/skills): how-to guides listed in her system prompt, read with skill_view, changed with skill_manage
// (approved on the card), and proposed by the background review for the Skills page.
var skillStore = new Rhodes.Core.Skills.SkillStore(Path.Combine(dataFolder, "skills"));
Rhodes.Core.Chat.SystemPrompt.SkillLibrary = skillStore;
builder.Services.AddSingleton(skillStore);
builder.Services.AddSingleton<ICoreTool, SkillViewTool>();
builder.Services.AddSingleton<ICoreTool, SkillManageTool>();
builder.Services.AddSingleton(serviceProvider => new ApprovalService(Path.Combine(dataFolder, "rhodes.db"), serviceProvider.GetRequiredService<ILogger<ApprovalService>>()));
builder.Services.AddSingleton<ICoreTool, ListFilesTool>();
builder.Services.AddSingleton<ICoreTool, ReadFileTool>();
builder.Services.AddSingleton<ICoreTool, WriteFileTool>();
builder.Services.AddSingleton<ICoreTool, EditFileTool>();
builder.Services.AddSingleton<ICoreTool, DeleteFileTool>();
builder.Services.AddSingleton<ICoreTool, RunCommandTool>();
builder.Services.AddSingleton<ICoreTool, CloneRepoTool>();
// Videos (attached or in the workspace) are read with ffmpeg; files she sends Shapto are copied to Data/outbox.
Rhodes.Core.Media.VideoReader.TranscribeCommand = builder.Configuration["Media:TranscribeCommand"];
builder.Services.AddSingleton(new OutboxStore(Path.Combine(dataFolder, "outbox")));
builder.Services.AddSingleton<ICoreTool, ReadVideoTool>();
builder.Services.AddSingleton<ICoreTool, ViewImageTool>();
// .NET DLLs (workspace, attachments, the RimWorld install, Workshop mods) decompiled with ilspycmd.
builder.Services.AddSingleton<ICoreTool, DecompileTool>();
builder.Services.AddSingleton<ICoreTool, CreateZipTool>();
builder.Services.AddSingleton<ICoreTool, SendFilesTool>();
// Artifacts: pages and pictures she makes for Shapto (Data/artifacts), opened from a card in the chat and run sandboxed.
builder.Services.AddSingleton(new Rhodes.Core.ArtifactPages.ArtifactStore(Path.Combine(dataFolder, "artifacts")));
builder.Services.AddSingleton<ICoreTool, Rhodes.Core.ArtifactPages.CreateArtifactTool>();
builder.Services.AddSingleton<ICoreTool, Rhodes.Core.ArtifactPages.EditArtifactTool>();
builder.Services.AddSingleton<ICoreTool, Rhodes.Core.ArtifactPages.ReadArtifactTool>();
// Attached videos can be big: up to 1 GB through the upload form (UploadStore checks the real limits per kind).
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(formOptions => formOptions.MultipartBodyLengthLimit = 1100L * 1024 * 1024);
// Closure B: his character is Data/closure-b.md (read fresh every job), his loop is WorkerRunner. Little Handy is B used
// blocking inside A's turn; dispatch_job and start_goal hand him background work that JobService runs.
Rhodes.Core.Agents.ClosureBPersona.EnsureFile(dataFolder);
builder.Services.AddSingleton<Rhodes.Core.Agents.WorkerActivity>();
builder.Services.AddSingleton<Rhodes.Core.Agents.WorkerRunner>();
builder.Services.AddSingleton<ICoreTool, Rhodes.Core.Agents.StartTeamJobTool>();
builder.Services.AddSingleton(new Rhodes.Core.Agents.JobStore(Path.Combine(dataFolder, "rhodes.db"), Path.Combine(dataFolder, "jobs")));
builder.Services.AddSingleton<Rhodes.Core.Agents.JobService>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<Rhodes.Core.Agents.JobService>());
builder.Services.AddSingleton<ICoreTool, LittleHandyTool>();
builder.Services.AddSingleton<ICoreTool, Rhodes.Core.Agents.DispatchJobTool>();
builder.Services.AddSingleton<ICoreTool, Rhodes.Core.Agents.StartGoalTool>();
builder.Services.AddSingleton<ICoreTool, Rhodes.Core.Agents.CheckJobTool>();
builder.Services.AddSingleton<ICoreTool, Rhodes.Core.Agents.ListJobsTool>();
builder.Services.AddSingleton<ICoreTool, Rhodes.Core.Agents.CancelJobTool>();

// haven, the home server: status, containers and approved commands over SSH with this computer's existing key.
builder.Services.AddSingleton<HavenConnection>();
builder.Services.AddSingleton<ICoreTool, HavenStatusTool>();
builder.Services.AddSingleton<ICoreTool, HavenContainersTool>();
builder.Services.AddSingleton<ICoreTool, HavenRunCommandTool>();
builder.Services.AddSingleton<ICoreTool, HavenCopyFileTool>();

// The knowledge library: reference material (decompiled RimWorld, Shapto's repos, .NET docs, lore) in RhodesIsland/Knowledge,
// keyword-indexed into Data/knowledge.db. Indexing runs in the background at startup and only redoes changed files.
var knowledgeFolder = builder.Configuration["Knowledge:Path"] ?? Path.Combine(Path.GetDirectoryName(dataFolder)!, "Knowledge");
builder.Services.AddSingleton(new Rhodes.Core.Knowledge.KnowledgeDatabase(Path.Combine(dataFolder, "knowledge.db"), knowledgeFolder));
builder.Services.AddSingleton<Rhodes.Core.Knowledge.KnowledgeIndexer>();
builder.Services.AddSingleton<Rhodes.Core.Knowledge.KnowledgeIndexService>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<Rhodes.Core.Knowledge.KnowledgeIndexService>());
builder.Services.AddSingleton<ICoreTool, SearchKnowledgeTool>();
builder.Services.AddSingleton<ICoreTool, ReadKnowledgeTool>();

// The home page's SYSTEM panel (vitals and power buttons), the Files page and the scratch chat.
builder.Services.AddSingleton<Rhodes.Core.SystemControl.PowerControl>();
builder.Services.AddSingleton(serviceProvider => new Rhodes.Core.SystemControl.SystemStatusReader(dataFolder, serviceProvider.GetRequiredService<Rhodes.Core.SystemControl.PowerControl>()));
builder.Services.AddSingleton(Rhodes.Core.Files.FileRoots.FromConfiguration(builder.Configuration, Path.GetDirectoryName(dataFolder)!, workspacePath, knowledgeFolder));
builder.Services.AddSingleton(new Rhodes.Core.Scratch.ScratchPersonaStore(Path.Combine(dataFolder, "scratch-personas.json")));

// Sandboxed Python for her math (see PythonSandbox for the three layers).
// On Linux, Data/python/python is the wrapper from Setup-Rhodes.sh that runs Python with no network.
string pythonFileName = OperatingSystem.IsWindows() ? "python.exe" : "python";
builder.Services.AddSingleton(new Rhodes.Core.Sandbox.PythonSandbox(
    builder.Configuration["Python:Path"] ?? Path.Combine(dataFolder, "python", pythonFileName),
    Path.Combine(dataFolder, "python-sandbox")));
builder.Services.AddSingleton<ICoreTool, RunPythonTool>();

// The behavior test set: saved prompts with expected behavior, run from the workbench.
builder.Services.AddSingleton(serviceProvider => new Rhodes.Core.Testing.BehaviorTestRunner(
    serviceProvider.GetRequiredService<ChatLoop>(),
    serviceProvider.GetRequiredService<ConversationManager>(),
    serviceProvider.GetRequiredService<ApprovalService>(),
    serviceProvider.GetRequiredService<ActivityTracker>(),
    serviceProvider.GetRequiredService<WorkspaceFolder>(),
    dataFolder,
    serviceProvider.GetRequiredService<ILogger<Rhodes.Core.Testing.BehaviorTestRunner>>()));
builder.Services.AddSingleton(serviceProvider => new WebReader(builder.Configuration["GitHub:Token"], serviceProvider.GetRequiredService<ILogger<WebReader>>()));

var personaPath = builder.Configuration["Persona:Path"] ?? Path.Combine(Path.GetDirectoryName(databasePath)!, "persona.md");
Rhodes.Core.Chat.SystemPrompt.EnsureCodeStyleFile(personaPath);
// Closure A's persona, for her turns inside team jobs (she runs with her own character there too).
builder.Services.AddSingleton(new Rhodes.Core.Agents.AgentFiles(personaPath));
var contextTokens = builder.Configuration.GetValue("Chat:ContextTokens", 64000);
builder.Services.AddSingleton(new UploadStore(Path.Combine(Path.GetDirectoryName(databasePath)!, "uploads")));
builder.Services.AddSingleton(new DocumentStore(Path.Combine(Path.GetDirectoryName(databasePath)!, "rhodes.db"), Path.Combine(Path.GetDirectoryName(databasePath)!, "documents")));

// The model picker and settings on the home page save to Data/appsettings.Local.json (the file that wins at startup).
var localSettingsPath = Path.Combine(rhodesDataFolder ?? dataFolder, "appsettings.Local.json");
if (rhodesDataFolder is null)
{
    builder.Configuration.AddJsonFile(localSettingsPath, optional: true);
}

var localSettingsFile = new Rhodes.Core.Settings.LocalSettingsFile(localSettingsPath);
builder.Services.AddSingleton(localSettingsFile);

// The review mode new chats start with (the extra passes after her answer; see ReviewModes). Each chat can pick its own.
builder.Services.AddSingleton(new ReviewDefaults(builder.Configuration[ReviewModes.SettingKey]));

// The reasoning effort each THINK level asks for (models with effort levels use it; the rest ignore it).
builder.Services.AddSingleton(new ThinkingEffortSettings(
    builder.Configuration[ThinkingEffortSettings.LightSettingKey],
    builder.Configuration[ThinkingEffortSettings.FullSettingKey],
    builder.Configuration[ThinkingEffortSettings.CodeSettingKey]));
ReasoningReplay.Set(builder.Configuration[ReasoningReplay.SettingKey]);
builder.Services.AddSingleton(new CompactionSettings(
    builder.Configuration[CompactionSettings.StartSettingKey],
    builder.Configuration[CompactionSettings.TargetSettingKey]));

// The model engines (llama.cpp, RustingStrata) from Data/engines.ini: which one runs, and starting and stopping its
// server. The first engines.ini takes llama.cpp's address from the old LmStudio:BaseUrl setting.
builder.Services.AddSingleton(new Rhodes.Core.Engines.EngineCatalog(rhodesDataFolder ?? dataFolder, builder.Configuration["LmStudio:BaseUrl"]));
builder.Services.AddSingleton(serviceProvider => new Rhodes.Core.Engines.EngineManager(
    serviceProvider.GetRequiredService<Rhodes.Core.Engines.EngineCatalog>(),
    builder.Configuration[Rhodes.Core.Engines.EngineManager.EngineSettingKey],
    builder.Configuration[Rhodes.Core.Engines.EngineManager.StrataModelSettingKey],
    localSettingsFile,
    serviceProvider.GetRequiredService<ILogger<Rhodes.Core.Engines.EngineManager>>(),
    bool.TryParse(builder.Configuration[Rhodes.Core.Engines.EngineManager.ReservedSettingKey], out var engineReserved) && engineReserved));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<Rhodes.Core.Engines.EngineManager>());

builder.Services.AddSingleton(serviceProvider => new ModelManager(
    serviceProvider.GetRequiredService<Rhodes.Core.Engines.EngineManager>(),
    builder.Configuration[ModelManager.SettingKey] ?? "",
    contextTokens,
    builder.Configuration[ModelManager.VisionSettingKey],
    localSettingsFile,
    serviceProvider.GetRequiredService<ILogger<ModelManager>>()));
builder.Services.AddSingleton(serviceProvider => new Rhodes.Core.Settings.CoreSettings(
    localSettingsFile,
    builder.Configuration,
    serviceProvider.GetRequiredService<ModelManager>(),
    serviceProvider.GetRequiredService<ReviewDefaults>(),
    serviceProvider.GetRequiredService<ThinkingEffortSettings>(),
    serviceProvider.GetRequiredService<CompactionSettings>(),
    serviceProvider.GetRequiredService<ILogger<Rhodes.Core.Settings.CoreSettings>>()));

builder.Services.AddSingleton(serviceProvider => new LmStudioClient(
    serviceProvider.GetRequiredService<Rhodes.Core.Engines.EngineManager>(),
    serviceProvider.GetRequiredService<ModelManager>(),
    serviceProvider.GetRequiredService<ThinkingEffortSettings>(),
    builder.Configuration["LmStudio:ApiKey"],
    serviceProvider.GetRequiredService<ILogger<LmStudioClient>>(),
    serviceProvider.GetRequiredService<Rhodes.Core.Engines.HelperEngine>()));

builder.Services.AddSingleton(serviceProvider => new ModelStatusMonitor(
    serviceProvider.GetRequiredService<Rhodes.Core.Engines.EngineManager>(),
    serviceProvider.GetRequiredService<LmStudioClient>(),
    serviceProvider.GetRequiredService<ModelManager>(),
    serviceProvider.GetRequiredService<ILogger<ModelStatusMonitor>>(),
    serviceProvider.GetRequiredService<Rhodes.Core.Engines.HelperEngine>()));
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<ModelStatusMonitor>());

var conversationStore = new ConversationStore(Path.Combine(Path.GetDirectoryName(databasePath)!, "rhodes.db"));
builder.Services.AddSingleton(conversationStore);
builder.Services.AddSingleton<ConversationManager>();
builder.Services.AddSingleton<ConversationBranching>();
builder.Services.AddHostedService<MemoryBackupService>();

builder.Services.AddSingleton(serviceProvider => new ChatLoop(
    serviceProvider.GetRequiredService<LmStudioClient>(),
    serviceProvider.GetRequiredService<MemoryRanker>(),
    conversationStore,
    serviceProvider.GetRequiredService<UploadStore>(),
    serviceProvider.GetRequiredService<DocumentStore>(),
    serviceProvider.GetRequiredService<HeartbeatStore>(),
    serviceProvider.GetRequiredService<ApprovalService>(),
    serviceProvider.GetServices<ICoreTool>(),
    personaPath,
    builder.Configuration.GetValue("Chat:MaximumThinkingCharacters", 24000),
    serviceProvider.GetRequiredService<ModelManager>(),
    serviceProvider.GetRequiredService<ReviewDefaults>(),
    serviceProvider.GetRequiredService<ILogger<ChatLoop>>(),
    serviceProvider.GetRequiredService<Rhodes.Core.Agents.JobStore>(),
    serviceProvider.GetRequiredService<Rhodes.Core.Engines.HelperEngine>(),
    serviceProvider.GetRequiredService<Rhodes.Core.Engines.EngineManager>()));

builder.Services.AddSingleton<ChatTitler>();
builder.Services.AddSingleton<RunningTurns>();

// Closure B's engine on haven (see HelperEngine): background work runs there when it's up, next to Closure A on the laptop.
builder.Services.AddSingleton<Rhodes.Core.Engines.HelperEngine>();

// Wakes: Closure is woken by triggers Shapto sets up on the Triggers page (see TriggerService), not on a timer.
builder.Services.AddSingleton<ActivityTracker>();
builder.Services.AddSingleton(new HeartbeatStore(Path.Combine(Path.GetDirectoryName(databasePath)!, "rhodes.db")));
builder.Services.AddSingleton(serviceProvider => new HeartbeatRunner(
    serviceProvider.GetRequiredService<LmStudioClient>(),
    serviceProvider.GetRequiredService<HeartbeatStore>(),
    conversationStore,
    serviceProvider.GetRequiredService<ConversationManager>(),
    serviceProvider.GetRequiredService<ChatLoop>(),
    serviceProvider.GetRequiredService<ApprovalService>(),
    serviceProvider.GetServices<ICoreTool>(),
    personaPath,
    builder.Configuration.GetValue("Heartbeat:AllowWeb", false),
    serviceProvider.GetRequiredService<ILogger<HeartbeatRunner>>()));
var triggerScriptsFolder = Path.Combine(dataFolder, "triggers");
var triggerStore = new TriggerStore(Path.Combine(dataFolder, "rhodes.db"));
TriggerService.SeedDefaults(triggerStore, triggerScriptsFolder);
TriggerService.AddMemoryTidyOnce(triggerStore, triggerScriptsFolder);
builder.Services.AddSingleton(triggerStore);
builder.Services.AddSingleton<ITriggerCheck, HavenMetricCheck>();
builder.Services.AddSingleton<ITriggerCheck, HavenContainerCheck>();
builder.Services.AddSingleton<ITriggerCheck, LogWatchCheck>();
builder.Services.AddSingleton<ITriggerCheck, GitRemoteCheck>();
builder.Services.AddSingleton<ITriggerCheck, HttpCheck>();
builder.Services.AddSingleton<ITriggerCheck>(new ScriptCheck(triggerScriptsFolder));
builder.Services.AddSingleton<ITriggerCheck, ScheduleCheck>();
builder.Services.AddSingleton<ITriggerCheck, OnceCheck>();
builder.Services.AddSingleton<ITriggerCheck, JournalCheck>();
builder.Services.AddSingleton<ITriggerCheck, MemoryTidyCheck>();
builder.Services.AddSingleton<TriggerService>();
builder.Services.AddSingleton<ICoreTool, ManageTriggersTool>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<TriggerService>());

builder.Services.AddSingleton(serviceProvider => new ConversationCompactor(
    serviceProvider.GetRequiredService<LmStudioClient>(),
    serviceProvider.GetRequiredService<ChatLoop>(),
    serviceProvider.GetRequiredService<ChatTitler>(),
    serviceProvider.GetRequiredService<MemoryExtractor>(),
    conversationStore,
    personaPath,
    serviceProvider.GetRequiredService<ModelManager>(),
    serviceProvider.GetRequiredService<CompactionSettings>(),
    serviceProvider.GetRequiredService<ILogger<ConversationCompactor>>()));

// Memory upkeep: filing durable facts after a chat goes quiet (and before compaction), and Closure's cleanup proposals.
builder.Services.AddSingleton<MemoryExtractor>();
builder.Services.AddHostedService<MemoryPassService>();
builder.Services.AddSingleton<Rhodes.Core.Skills.SkillReviewService>();
builder.Services.AddSingleton<Rhodes.Core.Skills.SkillVerifier>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<Rhodes.Core.Skills.SkillReviewService>());

// New chats get their model title once Shapto goes quiet, not mid-conversation (see ChatTitlingService).
builder.Services.AddSingleton<ChatTitlingService>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<ChatTitlingService>());
builder.Services.AddSingleton(serviceProvider => new MemoryReviewer(
    Path.Combine(Path.GetDirectoryName(databasePath)!, "rhodes.db"),
    serviceProvider.GetRequiredService<MemoryStore>(),
    serviceProvider.GetRequiredService<LmStudioClient>(),
    serviceProvider.GetRequiredService<ActivityTracker>(),
    serviceProvider.GetRequiredService<ModelStatusMonitor>(),
    serviceProvider.GetRequiredService<HeartbeatRunner>(),
    serviceProvider.GetRequiredService<ILogger<MemoryReviewer>>()));



var app = builder.Build();

// A crashed laptop model is reloaded by the status check; model calls wait for that and carry on (LmStudioClient).
{
    var crashAwareClient = app.Services.GetRequiredService<LmStudioClient>();
    var statusMonitor = app.Services.GetRequiredService<ModelStatusMonitor>();
    var crashModelManager = app.Services.GetRequiredService<ModelManager>();
    crashAwareClient.ReadModelState = () => statusMonitor.Current.State;
    crashAwareClient.IsAutoLoadPaused = () => crashModelManager.AutoLoadPaused;
    crashAwareClient.CrashWaitTime = TimeSpan.FromMinutes(Math.Clamp(app.Configuration.GetValue("LmStudio:CrashWaitMinutes", 5), 1, 30));
}
app.Logger.LogInformation("Data folder: {DataFolder}", dataFolder);

// Every page and API call needs the access token (see AccessGate); this runs before the pages are served.
var accessGate = new Rhodes.Core.Security.AccessGate(
    Rhodes.Core.Security.AccessGate.LoadOrCreateToken(builder.Configuration["Security:AccessToken"], Path.GetDirectoryName(databasePath)!, app.Logger),
    builder.Configuration.GetValue("Security:AllowLocalhost", true));
app.Use(accessGate.InvokeAsync);

app.MapPost("/auth/login", async (Rhodes.Core.Security.LoginRequest loginRequest, HttpContext httpContext) =>
{
    if (!accessGate.IsCorrect(loginRequest.Token?.Trim()))
    {
        // A pause after each wrong token makes guessing slow.
        await Task.Delay(1000);
        return Results.Problem("That token isn't right.", statusCode: StatusCodes.Status401Unauthorized);
    }

    httpContext.Response.Cookies.Append(Rhodes.Core.Security.AccessGate.CookieName, loginRequest.Token!.Trim(), new CookieOptions
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Expires = DateTimeOffset.Now.AddYears(1),
        Path = "/",
    });
    return Results.Ok();
});
app.MapPost("/auth/logout", (HttpContext httpContext) =>
{
    httpContext.Response.Cookies.Delete(Rhodes.Core.Security.AccessGate.CookieName);
    return Results.Ok();
});

// "no-cache" makes the browser check with the core before reusing a page file, so edits show up on the first reload.
// Unchanged files still come back as a cheap "not modified", so nothing gets slower on the LAN.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = staticFileContext => staticFileContext.Context.Response.Headers.CacheControl = "no-cache",
});
app.MapGet("/", () => Results.Redirect("/home.html"));
app.MapGet("/status", (ModelStatusMonitor modelStatusMonitor) => modelStatusMonitor.Current);
Rhodes.Core.SystemControl.SystemEndpoints.Map(app);
Rhodes.Core.Files.FileEndpoints.Map(app);
Rhodes.Core.ArtifactPages.ArtifactEndpoints.Map(app);
Rhodes.Core.Scratch.ScratchEndpoints.Map(app);
// OpenAI-compatible /v1 for IDEs (Rider, Visual Studio, VS Code): base URL http://<laptop>:<port>/v1, API key = access token.
Rhodes.Core.Chat.OpenAiEndpoints.Map(app, dataFolder);

// Model switching (llama-server router mode, one [section] per model in models.ini, or RustingStrata's models file)
// and the home page's settings.
app.MapGet("/models", async (ModelManager modelManager, Rhodes.Core.Engines.EngineManager engineManager, CancellationToken cancellationToken) =>
{
    var routerModels = await modelManager.RefreshAsync(cancellationToken);
    return Results.Ok(new
    {
        Reachable = routerModels is not null,
        EngineKind = engineManager.CurrentEngine?.Kind,
        EngineName = engineManager.CurrentEngine?.Name,
        modelManager.IsRouter,
        modelManager.CurrentModel,
        modelManager.ContextTokens,
        modelManager.VisionEnabled,
        modelManager.AutoLoadPaused,
        modelManager.LastLoadError,
        Models = modelManager.KnownModels.Select(routerModel => new { routerModel.Id, routerModel.Status, routerModel.FilePath, routerModel.ContextTokens, routerModel.HasVision, routerModel.Calibrated, routerModel.Arguments }),
    });
});

// The ENGINE panel: which engine runs Closure's model, switching it, starting and stopping its server,
// and calibrating RustingStrata's model.
app.MapGet("/engines", (Rhodes.Core.Engines.EngineManager engineManager) =>
{
    var engineCatalog = engineManager.Catalog;
    var currentEngine = engineManager.CurrentEngine;
    return Results.Ok(new
    {
        Current = currentEngine?.Name,
        engineManager.State,
        engineManager.Detail,
        engineManager.LastError,
        engineManager.LastLogLine,
        engineManager.CalibrationStartedAt,
        engineManager.LastCalibrationResult,
        Reserved = engineManager.IsReserved,
        CatalogProblem = engineCatalog.Problem,
        engineManager.EnginesFilePath,
        Engines = engineCatalog.Engines.Select(engine => new
        {
            engine.Name,
            engine.Kind,
            engine.BaseUrl,
            engine.CanStart,
            engine.ContextTokens,
            engine.ThinkingStyle,
            engine.LogPath,
            engine.ModelsFile,
            IsCurrent = engine.Name == currentEngine?.Name,
        }),
    });
});
app.MapPost("/engines/select", (Rhodes.Core.Engines.EngineChoice engineChoice, Rhodes.Core.Engines.EngineManager engineManager, ModelManager modelManager) =>
{
    if (engineManager.RequestSwitch(engineChoice.Engine) is { } errorText)
    {
        return Results.BadRequest(errorText);
    }

    // A model unloaded on purpose earlier shouldn't keep llama.cpp idle after switching back to it.
    modelManager.ResumeAutoLoad();
    return Results.Ok();
});
app.MapPost("/engines/start", (Rhodes.Core.Engines.EngineManager engineManager, ModelManager modelManager) =>
{
    if (engineManager.RequestStart() is { } errorText)
    {
        return Results.BadRequest(errorText);
    }

    modelManager.ResumeAutoLoad();
    return Results.Ok();
});
app.MapPost("/engines/stop", (Rhodes.Core.Engines.EngineManager engineManager) =>
    engineManager.RequestStop() is { } errorText ? Results.BadRequest(errorText) : Results.Ok());
// RESERVE / RELEASE: keeps Rhodes off the laptop engine while another program (a game on PolyStrata) uses it.
app.MapPost("/engines/reserve", (Rhodes.Core.Engines.EngineReserveChoice reserveChoice, Rhodes.Core.Engines.EngineManager engineManager, ModelManager modelManager) =>
{
    engineManager.SetReserved(reserveChoice.Reserved);
    if (!reserveChoice.Reserved)
    {
        modelManager.ResumeAutoLoad();
    }

    return Results.Ok(new { reserved = engineManager.IsReserved });
});
app.MapPost("/engines/calibrate", (Rhodes.Core.Engines.EngineManager engineManager) =>
    engineManager.RequestCalibration() is { } errorText ? Results.BadRequest(errorText) : Results.Ok());
app.MapPost("/models/select", (ModelChoice modelChoice, ModelManager modelManager) =>
    modelManager.Select(modelChoice.Model) is { } errorText ? Results.BadRequest(errorText) : Results.Ok());
app.MapPost("/models/unload", async (ModelChoice modelChoice, ModelManager modelManager, CancellationToken cancellationToken) =>
    await modelManager.UnloadAsync(modelChoice.Model, cancellationToken) is { } errorText ? Results.BadRequest(errorText) : Results.Ok());
app.MapGet("/settings", (Rhodes.Core.Settings.CoreSettings coreSettings) => coreSettings.List());
app.MapPost("/settings", (SettingChange settingChange, Rhodes.Core.Settings.CoreSettings coreSettings) =>
    coreSettings.Save(settingChange.Key, settingChange.Value) is { } errorText ? Results.BadRequest(errorText) : Results.Ok(coreSettings.List()));
app.MapPost("/knowledge/reindex", (Rhodes.Core.Knowledge.KnowledgeIndexService knowledgeIndexService) =>
{
    knowledgeIndexService.RequestReindex();
    return Results.Ok();
});
app.MapPost("/core/restart", (IHostApplicationLifetime applicationLifetime) =>
    Rhodes.Core.Settings.CoreSettings.StartRestart(applicationLifetime) is { } errorText ? Results.BadRequest(errorText) : Results.Ok());

// Profile pictures live in Data\pictures
var picturesFolder = Path.Combine(Path.GetDirectoryName(databasePath)!, "pictures");
var pictureTypes = new (string Extension, string ContentType)[] { (".png", "image/png"), (".jpg", "image/jpeg"), (".jpeg", "image/jpeg"), (".webp", "image/webp"), (".gif", "image/gif") };
app.MapGet("/pictures/{personName}", (string personName) =>
{
    if (personName is not ("closure" or "shapto"))
    {
        return Results.NotFound();
    }

    var picture = pictureTypes
        .Select(pictureType => (Path: Path.Combine(picturesFolder, personName + pictureType.Extension), pictureType.ContentType))
        .FirstOrDefault(candidate => File.Exists(candidate.Path));
    return picture.Path is null ? Results.NotFound() : Results.File(picture.Path, picture.ContentType);
});

app.MapGet("/memory/inject-preview", (string message, ChatLoop chatLoop) => chatLoop.FindMemoriesToInject(message));

app.MapGet("/memory/find", (string text, MemoryStore store) => store.FindContaining(text, 200)
    .Select(memory => new { memory.Id, memory.Type, memory.Content }));

var webJsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
app.MapPost("/memory/{memoryId}/delete", (string memoryId, MemoryStore store) => store.Delete(memoryId) ? Results.Ok() : Results.NotFound());

// Closure's changes to existing memories (update_memory, forget_memory), newest first, and the UNDO button on their chips.
app.MapGet("/memory/changes", (int? limit, MemoryStore store) => store.ListChanges(Math.Clamp(limit ?? 50, 1, 500)));
app.MapPost("/memory/changes/{changeId:long}/undo", (long changeId, MemoryStore store) =>
{
    try
    {
        return Results.Ok(store.UndoChange(changeId));
    }
    catch (MemoryChangeException exception)
    {
        return Results.Conflict(exception.Message);
    }
});

app.MapPost("/chat", async (ChatRequest chatRequest, ChatLoop chatLoop, ConversationManager conversationManager, ConversationCompactor conversationCompactor, ModelStatusMonitor modelStatusMonitor, ActivityTracker activityTracker, IHostApplicationLifetime applicationLifetime, CancellationToken cancellationToken) =>
{
    using var chatActivity = activityTracker.BeginChat();
    // Either engine will do: a chat runs on haven when the laptop's engine is down or reserved.
    if (await modelStatusMonitor.DescribeUnservableAsync(cancellationToken) is { } unservableProblem)
    {
        return Results.Problem(unservableProblem, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var conversation = string.IsNullOrEmpty(chatRequest.ConversationId) ? conversationManager.Create() : conversationManager.Get(chatRequest.ConversationId);
    if (conversation is null)
    {
        return Results.NotFound("That chat doesn't exist.");
    }

    ApplyRequestedReviewMode(conversation, chatRequest, conversationStore);

    var turnResult = await chatLoop.RunTurnAsync(conversation, chatRequest.Message, chatRequest.AttachmentIds ?? [], chatRequest.Client ?? "test console", chatRequest.Thinking ?? "auto", null, cancellationToken);
    // The model title comes later, once I'm quiet (ChatTitlingService), so it doesn't wipe the cache mid-chat.
    _ = Task.Run(async () =>
    {
        try
        {
            await conversationCompactor.CompactIfNeededAsync(conversation, null, applicationLifetime.ApplicationStopping);
        }
        catch (OperationCanceledException)
        {
            // The core is stopping; compaction runs again after the next reply.
        }
        catch (Exception exception)
        {
            app.Logger.LogError(exception, "Compacting chat {ConversationId} after a reply failed", conversation.Id);
        }
    });
    return Results.Ok(new { conversationId = conversation.Id, turnResult });
});

app.MapPost("/chat/stream", async (ChatRequest chatRequest, ModelManager modelManager, ChatLoop chatLoop, ConversationManager conversationManager, ConversationBranching conversationBranching, ConversationCompactor conversationCompactor, ModelStatusMonitor modelStatusMonitor, ActivityTracker activityTracker, RunningTurns runningTurns, IHostApplicationLifetime applicationLifetime, HttpContext httpContext, CancellationToken cancellationToken) =>
{
    using var chatActivity = activityTracker.BeginChat();
    httpContext.Response.ContentType = "text/event-stream";
    httpContext.Response.Headers.CacheControl = "no-cache";

    // The page leaving (going home, closing the tab) must not stop the turn: once it's gone, events are dropped
    // and the turn finishes and saves on its own. Only the Stop button cancels it (POST /chats/{id}/stop).
    var pageIsGone = false;
    Rhodes.Core.Chat.RunningTurns.RunningTurn? loggedTurn = null;
    async Task SendAsync(object payload)
    {
        // Logged for pages that open this chat mid-turn (GET /chats/{id}/turn/stream), whether or not this page is still here.
        if (loggedTurn is not null && JsonSerializer.SerializeToNode(payload, webJsonOptions) is System.Text.Json.Nodes.JsonObject loggedEvent)
        {
            loggedTurn.Record(loggedEvent);
        }

        if (pageIsGone)
        {
            return;
        }

        try
        {
            await httpContext.Response.WriteAsync($"data: {JsonSerializer.Serialize(payload, webJsonOptions)}\n\n", cancellationToken);
            await httpContext.Response.Body.FlushAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
            pageIsGone = true;
        }
    }
    // Either engine will do: a chat runs on haven when the laptop's engine is down or reserved.
    if (await modelStatusMonitor.DescribeUnservableAsync(cancellationToken) is { } unservableProblem)
    {
        await SendAsync(new { type = "error", text = unservableProblem });
        return;
    }
    var conversation = string.IsNullOrEmpty(chatRequest.ConversationId) ? conversationManager.Create() : conversationManager.Get(chatRequest.ConversationId);
    if (conversation is null)
    {
        await SendAsync(new { type = "error", text = "That chat doesn't exist anymore. Start a new one." });
        return;
    }

    ApplyRequestedReviewMode(conversation, chatRequest, conversationStore);

    using var runningTurn = runningTurns.Begin(conversation.Id, applicationLifetime.ApplicationStopping);
    loggedTurn = runningTurn;
    var turnToken = runningTurn.Token;
    await SendAsync(new { type = "conversation", text = conversation.Id });
    NewVariant? newVariant = null;
    var turnFinished = false;
    try
    {
        var messageText = chatRequest.Message;
        var attachmentIds = chatRequest.AttachmentIds ?? [];
        if (chatRequest.Regenerate == true)
        {
            // Regenerate reruns one of Shapto's messages (his last unless EditIndex says otherwise) as a new version;
            // with new text, it's an edit of that message. The old version is kept for the page's ◀ ▶ arrows.
            var editIndex = chatRequest.EditIndex ?? ConversationBranching.FindLastUserIndex(conversation);
            if (ConversationBranching.DescribeWhyNotEditable(conversation, editIndex) is { } editProblem)
            {
                await SendAsync(new { type = "error", text = editIndex < 0 ? "There's no reply to regenerate in this chat." : editProblem });
                return;
            }

            newVariant = await conversationBranching.BeginVariantAsync(conversation, editIndex, turnToken);
            messageText = string.IsNullOrWhiteSpace(chatRequest.Message) ? newVariant.MessageText : chatRequest.Message;
            attachmentIds = newVariant.AttachmentIds;
        }

        // Compaction normally runs after a reply; this catches a chat that grew past the limit in a turn that failed.
        if (await conversationCompactor.CompactIfNeededAsync(conversation, statusText => SendAsync(new { type = "status", text = statusText }), turnToken))
        {
            await SendAsync(new { type = "compacted", text = conversation.Title, contextTokens = conversation.LastContextTokens, contextLimit = modelManager.ContextTokens, contextSplit = ConversationManager.EstimateContextSplit(conversation) });
        }

        var userMessageIndex = conversation.Messages.Count;
        runningTurn.StartIndex = userMessageIndex;
        var turnResult = await chatLoop.RunTurnAsync(conversation, messageText, attachmentIds, chatRequest.Client ?? "test page", chatRequest.Thinking ?? "auto", chatEvent => SendAsync(chatEvent), turnToken, keepPartialOnStop: newVariant is null);
        turnFinished = true;
        await SendAsync(new { type = "done", text = $"{turnResult.ElapsedSeconds:F1} s", userMessageIndex, replyMessageIndex = conversation.Messages.Count - 1, contextTokens = conversation.LastContextTokens, contextLimit = modelManager.ContextTokens, contextSplit = ConversationManager.EstimateContextSplit(conversation), statistics = turnResult.Statistics, sentAt = DateTimeOffset.Now });

        // The model title comes later, once I'm quiet (ChatTitlingService), so it doesn't wipe the cache mid-chat.
        var compacted = await conversationCompactor.CompactIfNeededAsync(conversation, statusText => TrySendAsync(new { type = "status", text = statusText }), CancellationToken.None);
        if (compacted)
        {
            await TrySendAsync(new { type = "compacted", text = conversation.Title, contextTokens = conversation.LastContextTokens, contextLimit = modelManager.ContextTokens, contextSplit = ConversationManager.EstimateContextSplit(conversation) });
        }
    }
    catch (Exception exception) when (exception is not OperationCanceledException)
    {
        await SendAsync(new { type = "error", text = exception.Message });
    }
    catch (OperationCanceledException) when (turnToken.IsCancellationRequested)
    {
        // I pressed stop (or the core is shutting down): the turn is kept as far as it got, marked as stopped
        // (a regenerate's is rolled back instead, and the old turn put back below).
    }
    finally
    {
        // A new version that failed or was stopped is dropped and the one shown before comes back.
        if (newVariant is not null && !turnFinished)
        {
            await conversationBranching.AbandonVariantAsync(conversation, newVariant);
        }
    }

    // SendAsync already ignores a page that's gone; kept so the compaction calls read the same as before.
    Task TrySendAsync(object payload) => SendAsync(payload);
});

// The REVIEW buttons in the chat bar: the dashboard default for new chats, and saving a chat's own choice.
app.MapGet("/review/default", (ReviewDefaults reviewDefaults) => Results.Ok(new { reviewDefaults.Mode }));
app.MapPost("/chats/{conversationId}/review", (string conversationId, ReviewChoice reviewChoice, ConversationManager conversationManager, ConversationStore conversationStore) =>
{
    var conversation = conversationManager.Get(conversationId);
    if (conversation is null)
    {
        return Results.NotFound();
    }

    if (ReviewModes.Parse(reviewChoice.Mode) is not { } reviewMode)
    {
        return Results.BadRequest("The review mode has to be off, auto or on.");
    }

    // Takes effect at the next decision point, also in a turn that's running right now.
    conversation.ReviewMode = reviewMode;
    conversationStore.SaveReviewMode(conversation);
    return Results.Ok();
});

// The Stop button: cancels the chat's running turn (it's rolled back). Leaving the page doesn't, so the turn finishes on its own.
// The AUTO-APPROVE toggle in the chat bar: her tools run without approval cards in this chat while it's on.
app.MapPost("/chats/{conversationId}/auto-approve", (string conversationId, AutoApproveChoice autoApproveChoice, ConversationManager conversationManager, ConversationStore conversationStore) =>
{
    var conversation = conversationManager.Get(conversationId);
    if (conversation is null)
    {
        return Results.NotFound("That chat doesn't exist.");
    }

    conversation.AutoApprove = autoApproveChoice.Enabled;
    conversationStore.SaveAutoApprove(conversation);
    app.Logger.LogInformation("Chat {ConversationId}: auto-approve {State}", conversation.Id, conversation.AutoApprove ? "on" : "off");
    return Results.Ok(new { enabled = conversation.AutoApprove });
});

// The TALK TO switch in the chat bar: Closure (A) or Closure B on haven. Applies from the next message on.
app.MapPost("/chats/{conversationId}/talk-to", (string conversationId, TalkToChoice talkToChoice, ConversationManager conversationManager, ConversationStore conversationStore) =>
{
    var conversation = conversationManager.Get(conversationId);
    if (conversation is null)
    {
        return Results.NotFound("That chat doesn't exist.");
    }

    conversation.TalkTo = talkToChoice.TalkTo == Conversation.TalkToB ? Conversation.TalkToB : Conversation.TalkToA;
    conversationStore.SaveTalkTo(conversation);
    app.Logger.LogInformation("Chat {ConversationId}: talks to {TalkTo}", conversation.Id, conversation.TalkTo == Conversation.TalkToB ? "Closure B" : "Closure");
    return Results.Ok(new { talkTo = conversation.TalkTo });
});

app.MapPost("/chats/{conversationId}/stop", (string conversationId, RunningTurns runningTurns) =>
    runningTurns.Stop(conversationId) ? Results.Ok() : Results.NotFound("Nothing is running in that chat."));

// Lets a page that comes back to a chat mid-reply know to wait for it instead of showing the chat as if nothing were happening.
app.MapGet("/chats/{conversationId}/turn", (string conversationId, RunningTurns runningTurns) =>
    Results.Ok(new { running = runningTurns.IsRunning(conversationId), startIndex = runningTurns.Find(conversationId)?.StartIndex }));

// A running turn as it happens, for a page that opened the chat mid-turn: everything so far, then live until it ends.
// Leaving this stream doesn't touch the turn.
app.MapGet("/chats/{conversationId}/turn/stream", async (string conversationId, RunningTurns runningTurns, HttpContext httpContext, CancellationToken cancellationToken) =>
{
    if (runningTurns.Find(conversationId) is not { } runningTurn)
    {
        httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    httpContext.Response.ContentType = "text/event-stream";
    httpContext.Response.Headers.CacheControl = "no-cache";
    var position = 0;
    var lastTextLength = 0;
    try
    {
        while (true)
        {
            var (events, nextPosition, nextLastTextLength, ended, newEvent) = runningTurn.ReadFrom(position, lastTextLength);
            foreach (var eventJson in events)
            {
                await httpContext.Response.WriteAsync($"data: {eventJson}\n\n", cancellationToken);
            }

            await httpContext.Response.Body.FlushAsync(cancellationToken);
            (position, lastTextLength) = (nextPosition, nextLastTextLength);
            if (ended)
            {
                return;
            }

            // A comment line every 15 s keeps proxies and the browser from dropping a quiet stream (long tool runs, approvals).
            var keepAlive = Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
            if (await Task.WhenAny(newEvent, keepAlive) == keepAlive)
            {
                await httpContext.Response.WriteAsync(": waiting\n\n", cancellationToken);
                await httpContext.Response.Body.FlushAsync(cancellationToken);
            }
        }
    }
    catch (Exception exception) when (exception is OperationCanceledException or IOException)
    {
        // The page left; the turn carries on.
    }
});

app.MapGet("/chats", (ConversationStore conversationStore) => conversationStore.List(50));

app.MapGet("/uploads/{uploadId}", (string uploadId, UploadStore uploadStore) =>
    uploadStore.Load(uploadId) is { } upload ? Results.Text(upload.Text, "text/plain; charset=utf-8") : Results.NotFound());

// The original file as uploaded, for showing attached images on the page.
app.MapGet("/uploads/{uploadId}/raw", (string uploadId, UploadStore uploadStore) =>
    uploadStore.FindFilePath(uploadId) is { } filePath ? Results.File(filePath, uploadStore.Load(uploadId)?.Record.MediaType ?? "application/octet-stream", enableRangeProcessing: true) : Results.NotFound());

app.MapPost("/uploads", async (IFormFile file, UploadStore uploadStore, CancellationToken cancellationToken) =>
{
    try
    {
        await using var fileStream = file.OpenReadStream();
        return Results.Ok(await uploadStore.SaveAsync(file.FileName, fileStream, cancellationToken));
    }
    catch (UploadRejectedException exception)
    {
        return Results.BadRequest(exception.Message);
    }
}).DisableAntiforgery().WithMetadata(new RequestSizeLimitAttribute(1100L * 1024 * 1024));

// A file Closure sent with send_files, as a download.
// ?inline=true serves an image as an image, for the picture the chat page shows above its download card.
var inlineOutboxTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp", [".bmp"] = "image/bmp" };
app.MapGet("/outbox/{outboxId}", (string outboxId, bool? inline, OutboxStore outboxStore) =>
{
    if (outboxStore.Find(outboxId) is not { } filePath)
    {
        return Results.NotFound();
    }

    return inline == true && inlineOutboxTypes.TryGetValue(Path.GetExtension(filePath), out var imageType) ? Results.File(filePath, imageType) : Results.File(filePath, "application/octet-stream", Path.GetFileName(filePath));
});

app.MapDelete("/chats/{conversationId}", (string conversationId, ConversationManager conversationManager) => conversationManager.Delete(conversationId) switch
{
    ChatDeleteOutcome.Deleted => Results.Ok(),
    ChatDeleteOutcome.Busy => Results.Conflict("Closure is still working in that chat. Stop the reply or wait, then delete it."),
    _ => Results.NotFound(),
});

app.MapPost("/chats/{conversationId}/title", (string conversationId, TitleRequest titleRequest, ConversationManager conversationManager, ConversationStore conversationStore) =>
{
    var conversation = conversationManager.Get(conversationId);
    if (conversation is null)
    {
        return Results.NotFound();
    }
    var newTitle = titleRequest.Title.Trim();
    if (newTitle.Length == 0)
    {
        return Results.BadRequest("The title can't be empty.");
    }

    conversation.Title = newTitle.Length > 60 ? newTitle[..60] : newTitle;
    conversation.TitleIsManual = true;
    conversation.TitlePending = false;
    conversationStore.SaveTitle(conversation);
    return Results.Ok(new { conversation.Title });
});

app.MapPost("/chats/{conversationId}/messages/{messageIndex:int}/pin", (string conversationId, int messageIndex, PinRequest pinRequest, ConversationManager conversationManager) =>
{
    var conversation = conversationManager.Get(conversationId);
    if (conversation is null)
    {
        return Results.NotFound();
    }

    return conversationManager.SetPinned(conversation, messageIndex, pinRequest.Pinned) ? Results.Ok() : Results.Conflict("That message can't be pinned right now (wait until her reply is finished).");
});

app.MapGet("/chats/{conversationId}/compaction", (string conversationId, ConversationManager conversationManager) =>
    conversationManager.Get(conversationId) is { } conversation
        ? Results.Ok(new { conversation.Summary, conversation.SummaryCoversThrough, conversation.ToolResultsCollapsedBefore, conversation.LastContextTokens, MessageCount = conversation.Messages.Count })
        : Results.NotFound());

// The context limit shown is the current model's (its ctx-size or ctx), the same number compaction plans with.
app.MapGet("/chats/{conversationId}", (string conversationId, ConversationManager conversationManager, ModelManager modelManager) =>
    conversationManager.Get(conversationId) is { } conversation ? Results.Ok(ConversationManager.ToView(conversation, modelManager.ContextTokens)) : Results.NotFound());

// The chat as a Markdown file, for the ⤓ button in the chat list.
app.MapGet("/chats/{conversationId}/export", (string conversationId, ConversationManager conversationManager) =>
{
    if (conversationManager.Get(conversationId) is not { } conversation)
    {
        return Results.NotFound();
    }

    var invalidCharacters = Path.GetInvalidFileNameChars();
    var safeTitle = new string((string.IsNullOrWhiteSpace(conversation.Title) ? "chat" : conversation.Title).Select(character => invalidCharacters.Contains(character) ? '_' : character).ToArray()).Trim();
    return Results.File(System.Text.Encoding.UTF8.GetBytes(ConversationManager.BuildMarkdown(conversation)), "text/markdown; charset=utf-8", safeTitle + ".md");
});

// The ◀ 2/3 ▶ arrows on one of Shapto's messages: shows another version of it (and of everything after it).
app.MapPost("/chats/{conversationId}/messages/{messageIndex:int}/variant", (string conversationId, int messageIndex, BranchChoice branchChoice, ConversationManager conversationManager, ConversationBranching conversationBranching, ModelManager modelManager) =>
{
    if (conversationManager.Get(conversationId) is not { } conversation)
    {
        return Results.NotFound();
    }

    return conversationBranching.SwitchVariant(conversation, messageIndex, branchChoice.Variant) is { } switchProblem ? Results.Conflict(switchProblem) : Results.Ok(ConversationManager.ToView(conversation, modelManager.ContextTokens));
});

app.MapGet("/memory/list", (string? type, string? search, string? sort, int? offset, int? limit, MemoryStore store) =>
{
    var memoryPage = store.ListMemories(type, search, sort ?? "newest", Math.Max(0, offset ?? 0), Math.Clamp(limit ?? 30, 1, 100));
    var memories = memoryPage.Memories
        .Select(memory => new { memory.Id, memory.Content, memory.Type, memory.Tags, memory.Source, memory.Confidence, memory.CreatedAt, memory.LastAccessedAt, memory.AccessCount, memory.NeedsReview })
        .ToList();
    return Results.Ok(new { memoryPage.Total, Memories = memories });
});
app.MapGet("/memory/statistics", (MemoryStore store) => store.GetStatistics());

app.MapGet("/memory/search", (string query, MemoryStore store) => store.Search(query, limit: 5, includeArchive: false));
app.MapGet("/memory/recent", (MemoryStore store) => store.GetRecent(10));
app.MapGet("/memory/breakdown", (MemoryStore store) => store.GetBreakdown());
app.MapGet("/memory/review", (MemoryStore store) => store.GetNeedingReview()
    .Select(memory => new { memory.Id, memory.LegacyCategory, memory.Content }));

app.MapGet("/memory/category/{category}", (string category, MemoryStore store) => store.GetByLegacyCategory(category, 100)
    .Select(memory => new { memory.Id, memory.Content }));
app.MapGet("/memory/rank", (string query, MemoryRanker ranker) => ranker.Rank(query, limit: 8, includeArchive: false, countAsAccess: false)
    .Select(rankedMemory => new
    {
        rankedMemory.Memory.Type,
        rankedMemory.Memory.Content,
        Score = Math.Round(rankedMemory.CompositeScore, 3),
        Match = Math.Round(rankedMemory.Similarity, 2),
        Recency = Math.Round(rankedMemory.Recency, 2),
        Use = Math.Round(rankedMemory.Frequency, 2),
    }));

app.MapPost("/memory/{memoryId}/type", (string memoryId, string type, MemoryStore store) =>
{
    if (!MemoryTypes.All.Contains(type))
    {
        return Results.BadRequest($"Type must be one of: {string.Join(", ", MemoryTypes.All)}");
    }

    return store.SetType(memoryId, type) ? Results.Ok() : Results.NotFound();
});

// The workbench builds its tool form from these, so a new tool shows up there without touching the page.
app.MapGet("/tools", ([FromServices] IEnumerable<ICoreTool> tools) => tools
    .Select(tool => new { tool.Name, tool.Description, Parameters = tool.ParametersSchema })
    .OrderBy(toolInfo => toolInfo.Name));

app.MapGet("/documents", (DocumentStore documentStore) => documentStore.ListRecent(40)
    .Select(document => new { document.Id, document.Name, document.Source, document.LineCount, Tokens = (int)(document.Characters * DocumentStore.TokensPerCharacter), document.CreatedAt }));

// The same map Closure gets when a big file is attached, built fresh so map fixes show on old documents too.
app.MapGet("/documents/{documentId}/map", (string documentId, DocumentStore documentStore) =>
{
    var document = documentStore.Find(documentId);
    var text = document is null ? null : documentStore.ReadAllText(documentId);
    return text is null ? Results.NotFound() : Results.Text(DocumentMap.Describe(document!, DocumentStore.SplitLines(text)), "text/plain; charset=utf-8");
});

app.MapPost("/tools/{toolName}", async (string toolName, JsonElement arguments, [FromServices] IEnumerable<ICoreTool> tools, CancellationToken cancellationToken) =>
{
    var tool = tools.FirstOrDefault(candidateTool => candidateTool.Name == toolName);
    if (tool is null)
    {
        return Results.NotFound($"No tool named {toolName}.");
    }

    // Tools that write or run commands only run from a chat, where Shapto approves each call.
    // Running them here would skip the approval card, for anyone on the network. Web tools are fine to try here.
    if (tool is IApprovalRequired approvalRequired && approvalRequired.DescribeApproval(arguments) is { Category: not ApprovalCategories.Web })
    {
        return Results.Text($"Error: {toolName} changes files or runs commands, so it only runs from a chat with Closure, where you approve it.");
    }

    try
    {
        return Results.Text(await tool.ExecuteAsync(arguments, cancellationToken));
    }
    catch (ToolArgumentException exception)
    {
        return Results.Text($"Error: {exception.Message}");
    }
});

app.MapGet("/heartbeat", (TriggerService triggerService) => triggerService.GetHeartbeatStatus());
app.MapGet("/heartbeat/ticks", (int? limit, HeartbeatStore heartbeatStore) => heartbeatStore.ListTicks(Math.Clamp(limit ?? 20, 1, 100)));
// The home page's button: every trigger checked now. Anything that fires wakes her as usual (on haven right away if it's up).
app.MapPost("/heartbeat/run", async (TriggerService triggerService) =>
{
    var reports = await triggerService.CheckAllNowAsync(CancellationToken.None);
    return Results.Ok(new { Checked = reports.Count, Fired = reports.Count(report => report.Fired), Reports = reports });
});

// ---------- triggers ----------

var scriptNamePattern = new System.Text.RegularExpressions.Regex("^[A-Za-z0-9][A-Za-z0-9._-]{0,80}$");

app.MapGet("/triggers", (TriggerStore store) => store.List());
app.MapGet("/triggers/kinds", (TriggerService triggerService) => triggerService.Checks
    .Select(triggerCheck => new { triggerCheck.Kind, triggerCheck.Title, triggerCheck.Description, triggerCheck.Fields, triggerCheck.DefaultIntervalMinutes })
    .OrderBy(kindInfo => kindInfo.Title));
app.MapGet("/triggers/engines", (TriggerService triggerService) => triggerService.GetEngineStatus());
app.MapGet("/triggers/runs", (int? limit, long? triggerId, bool? fired, TriggerStore store) => store.ListRuns(Math.Clamp(limit ?? 50, 1, 500), triggerId, fired ?? false));

string? ValidateTrigger(TriggerInput input, TriggerService triggerService)
{
    if (string.IsNullOrWhiteSpace(input.Name))
    {
        return "Give the trigger a name.";
    }

    if (!triggerService.IsKnownKind(input.Kind))
    {
        return $"Unknown kind \"{input.Kind}\".";
    }

    return TriggerActions.All.Contains(input.Action) ? null : "Action must be wake, card or log.";
}

app.MapPost("/triggers", (TriggerInput input, TriggerStore store, TriggerService triggerService) =>
    ValidateTrigger(input, triggerService) is { } problem ? Results.BadRequest(problem) : Results.Ok(new { Id = store.Create(input) }));
app.MapPut("/triggers/{triggerId:long}", (long triggerId, TriggerInput input, TriggerStore store, TriggerService triggerService) =>
    ValidateTrigger(input, triggerService) is { } problem ? Results.BadRequest(problem) : store.Update(triggerId, input) ? Results.Ok() : Results.NotFound());
app.MapDelete("/triggers/{triggerId:long}", (long triggerId, TriggerStore store) => store.Delete(triggerId) ? Results.Ok() : Results.NotFound());
// Not tied to the request: closing the page shouldn't cut a check short.
app.MapPost("/triggers/{triggerId:long}/check", async (long triggerId, TriggerService triggerService) =>
    await triggerService.CheckNowAsync(triggerId, CancellationToken.None) is { } report ? Results.Ok(report) : Results.NotFound());
app.MapPost("/triggers/{triggerId:long}/wake", (long triggerId, TriggerService triggerService) => triggerService.WakeNow(triggerId) ? Results.Ok() : Results.NotFound());

// Scripts for "script" triggers live in Data/triggers. Only plain file names: nothing outside that folder can be read or written.
app.MapGet("/triggers/scripts", () => Directory.CreateDirectory(triggerScriptsFolder)
    .GetFiles()
    .Where(file => !file.Name.StartsWith('.'))
    .OrderBy(file => file.Name)
    .Select(file => new { file.Name, Size = file.Length, Modified = file.LastWriteTime }));
app.MapGet("/triggers/scripts/{fileName}", (string fileName) =>
{
    var scriptPath = Path.Combine(triggerScriptsFolder, fileName);
    return !scriptNamePattern.IsMatch(fileName) ? Results.BadRequest("Only a plain file name.") : File.Exists(scriptPath) ? Results.Text(File.ReadAllText(scriptPath), "text/plain; charset=utf-8") : Results.NotFound();
});
app.MapPut("/triggers/scripts/{fileName}", async (string fileName, HttpRequest request) =>
{
    if (!scriptNamePattern.IsMatch(fileName))
    {
        return Results.BadRequest("Only a plain file name: letters, digits, dots, dashes and underscores.");
    }

    using var bodyReader = new StreamReader(request.Body);
    // Scripts run with bash on Linux: Windows line endings would break them.
    var scriptText = (await bodyReader.ReadToEndAsync()).Replace("\r\n", "\n");
    Directory.CreateDirectory(triggerScriptsFolder);
    await File.WriteAllTextAsync(Path.Combine(triggerScriptsFolder, fileName), scriptText, new System.Text.UTF8Encoding(false));
    return Results.Ok();
});
app.MapDelete("/triggers/scripts/{fileName}", (string fileName) =>
{
    var scriptPath = Path.Combine(triggerScriptsFolder, fileName);
    if (!scriptNamePattern.IsMatch(fileName) || !File.Exists(scriptPath))
    {
        return Results.NotFound();
    }

    File.Delete(scriptPath);
    return Results.Ok();
});


app.MapGet("/journal", (int? limit, int? offset, HeartbeatStore heartbeatStore) =>
    Results.Ok(new { Total = heartbeatStore.CountJournal(), Entries = heartbeatStore.ListJournal(Math.Clamp(limit ?? 10, 1, 50), Math.Max(0, offset ?? 0)) }));
// The home page's WRITE ONE NOW: wakes her to write an entry (as soon as haven or the laptop is free).
app.MapPost("/journal/write", (TriggerService triggerService) => Results.Ok(new { TriggerId = triggerService.WriteJournalNow() }));
app.MapDelete("/journal/{entryId:long}", (long entryId, HeartbeatStore heartbeatStore) => heartbeatStore.DeleteJournalEntry(entryId) ? Results.Ok() : Results.NotFound());

app.MapPost("/approvals/{requestId}", (string requestId, ApprovalAnswer approvalAnswer, ApprovalService approvalService) =>
{
    var decision = approvalAnswer.Decision switch
    {
        "once" => ApprovalDecision.AllowOnce,
        "always" => ApprovalDecision.AlwaysAllow,
        _ => ApprovalDecision.Deny,
    };
    return approvalService.Resolve(requestId, decision) ? Results.Ok() : Results.NotFound("That request isn't waiting anymore (answered, timed out, or the reply was stopped).");
});
app.MapGet("/approvals/rules", (ApprovalService approvalService) => approvalService.ListRules());
// Cards from work without a chat stream of its own (Closure B's jobs, trigger wakes). The chat page and ShapBot poll this.
app.MapGet("/approvals/pending", (ApprovalService approvalService) => approvalService.ListPending());

// ---------- Closure B's jobs ----------

app.MapGet("/jobs", (int? limit, Rhodes.Core.Agents.JobStore jobStore) => jobStore.List(Math.Clamp(limit ?? 30, 1, 200)));
app.MapGet("/jobs/{jobId:long}", (long jobId, Rhodes.Core.Agents.JobStore jobStore, Rhodes.Core.Agents.WorkerActivity workerActivity) =>
    jobStore.Get(jobId) is { } job ? Results.Ok(new { Job = job, Notes = jobStore.ReadNotes(jobId), Channel = File.Exists(jobStore.ChannelPath(jobId)) ? File.ReadAllText(jobStore.ChannelPath(jobId)) : "", Activity = workerActivity.Describe(jobId), Messages = jobStore.ReadMessagesFromShapto(jobId) }) : Results.NotFound());
app.MapPost("/jobs/{jobId:long}/cancel", (long jobId, Rhodes.Core.Agents.JobService jobService) => jobService.Cancel(jobId) ? Results.Ok() : Results.Conflict("That job isn't waiting, running or paused."));
// Pause stops a job where it is without ending it; resume puts it back in the queue (a goal carries on from its round).
app.MapPost("/jobs/{jobId:long}/pause", (long jobId, Rhodes.Core.Agents.JobService jobService) => jobService.Pause(jobId) ? Results.Ok() : Results.Conflict("That job isn't waiting or running."));
app.MapPost("/jobs/{jobId:long}/resume", (long jobId, Rhodes.Core.Agents.JobService jobService) => jobService.Resume(jobId) ? Results.Ok() : Results.Conflict("That job isn't paused."));
// A message for B mid-job: added to its notes (a team job's channel), read at the start of his next round.
app.MapPost("/jobs/{jobId:long}/message", (long jobId, Rhodes.Core.Agents.JobMessage jobMessage, Rhodes.Core.Agents.JobStore jobStore) =>
{
    if (jobStore.Get(jobId) is not { } job)
    {
        return Results.NotFound();
    }

    if (Rhodes.Core.Agents.JobStatuses.Finished.Contains(job.Status))
    {
        return Results.Conflict("That job already finished. Tell Closure instead.");
    }

    if (string.IsNullOrWhiteSpace(jobMessage.Text))
    {
        return Results.BadRequest("The message is empty.");
    }

    jobStore.AddMessageFromShapto(jobId, job.Kind, jobMessage.Text);
    return Results.Ok();
});
app.MapGet("/jobs/status", (Rhodes.Core.Agents.JobService jobService, Rhodes.Core.Engines.HelperEngine helperEngine) =>
    Results.Ok(new { Haven = helperEngine.Status, LaptopBusyWith = helperEngine.LaptopBusyWith, WaitingFor = jobService.DescribeWait(), Name = Rhodes.Core.Agents.ClosureBPersona.ReadName() }));

// What the chat page and ShapBot poll for: cards waiting for an answer, and jobs that finished recently (for a notice).
app.MapGet("/background", (int? finishedWithinMinutes, ApprovalService approvalService, Rhodes.Core.Agents.JobStore jobStore) =>
{
    var since = DateTimeOffset.Now - TimeSpan.FromMinutes(Math.Clamp(finishedWithinMinutes ?? 10, 1, 1440));
    var finishedJobs = jobStore.List(20)
        .Where(job => job.FinishedAt is { } finishedAt && finishedAt >= since)
        .Select(job => new { job.Id, job.Title, job.Kind, job.Status, job.Outcome, job.FinishedAt });
    // UnseenJobs: finished jobs whose notice wasn't dismissed yet, however old (an overnight goal is still there in the morning).
    var unseenJobs = jobStore.ListUnseenFinished(20)
        .Select(job => new { job.Id, job.Title, job.Kind, job.Status, job.Outcome, job.FinishedAt, job.GoalRounds, job.ToolCalls });
    return Results.Ok(new { Approvals = approvalService.ListPending(), FinishedJobs = finishedJobs, UnseenJobs = unseenJobs });
});
// Dismissing a finished-job notice (the × on the chat page): it's gone everywhere, not just in that browser.
app.MapPost("/jobs/{jobId:long}/seen", (long jobId, Rhodes.Core.Agents.JobStore jobStore) => jobStore.MarkNoticeSeen(jobId) ? Results.Ok() : Results.NotFound());

// The two characters, editable from the page: Closure A's persona.md and Closure B's closure-b.md. Both are read fresh
// on every request, so a save applies to the next reply or job without a restart.
string? ResolvePersonaFile(string which) => which switch
{
    "a" => personaPath,
    "b" => Rhodes.Core.Agents.ClosureBPersona.FilePath,
    "code-style" => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(personaPath))!, Rhodes.Core.Chat.SystemPrompt.CodeStyleFileName),
    _ => null,
};
app.MapGet("/personas/{which}", (string which) =>
    ResolvePersonaFile(which) is { } filePath ? Results.Text(File.Exists(filePath) ? File.ReadAllText(filePath) : "", "text/plain; charset=utf-8") : Results.NotFound());
app.MapPut("/personas/{which}", async (string which, HttpRequest request) =>
{
    if (ResolvePersonaFile(which) is not { } filePath)
    {
        return Results.NotFound();
    }

    using var bodyReader = new StreamReader(request.Body);
    var fileText = await bodyReader.ReadToEndAsync();
    if (string.IsNullOrWhiteSpace(fileText))
    {
        return Results.BadRequest("That would leave the file empty.");
    }

    // The old version is kept next to it, so a bad edit is one rename away from undone.
    if (File.Exists(filePath))
    {
        File.Copy(filePath, filePath + ".previous", overwrite: true);
    }

    await File.WriteAllTextAsync(filePath, fileText.Replace("\r\n", "\n"), new System.Text.UTF8Encoding(false));
    return Results.Ok();
});
app.MapDelete("/approvals/rules/{ruleId:long}", (long ruleId, ApprovalService approvalService) => approvalService.DeleteRule(ruleId) ? Results.Ok() : Results.NotFound());

app.MapGet("/brief", (HeartbeatStore heartbeatStore) => heartbeatStore.ListActiveBriefCards());
app.MapPost("/brief/{cardId:long}", (long cardId, BriefCardUpdate briefCardUpdate, HeartbeatStore heartbeatStore) =>
    !BriefCardStatuses.SetByShapto.Contains(briefCardUpdate.Status) ? Results.BadRequest("Status must be useful, not_useful, saved or dismissed.") : heartbeatStore.SetBriefCardStatus(cardId, briefCardUpdate.Status) ? Results.Ok() : Results.NotFound());

app.MapGet("/memory/proposals", (MemoryReviewer memoryReviewer) => Results.Ok(new { Status = memoryReviewer.GetStatus(), Proposals = memoryReviewer.ListOpenWithMemories() }));
app.MapPost("/memory/proposals/run", (MemoryReviewer memoryReviewer) => memoryReviewer.Start() ? Results.Ok() : Results.Conflict("A review is already running."));
// The memory tidy's own changes, newest first, for the memory panel's TIDY CHANGES list (each with UNDO), and TIDY NOW.
// The Skills page: her skills, the changes the background review proposed, and Shapto's own edits.
app.MapGet("/skills", (Rhodes.Core.Skills.SkillStore store, Rhodes.Core.Skills.SkillReviewService skillReviewService) =>
    Results.Ok(new { Skills = store.List(), Proposals = store.ListProposals(), Review = skillReviewService.GetStatus() }));
app.MapGet("/skills/{name}", (string name, Rhodes.Core.Skills.SkillStore store) =>
    store.Read(name) is { } skill ? Results.Ok(new { Name = name, skill.Description, skill.Content, Files = store.List().FirstOrDefault(skillInfo => skillInfo.Name == name)?.SupportFiles ?? [] }) : Results.NotFound());
app.MapPut("/skills/{name}", (string name, Rhodes.Core.Skills.SkillEdit skillEdit, Rhodes.Core.Skills.SkillStore store) =>
{
    try
    {
        store.Save(name, skillEdit.Description ?? "", skillEdit.Content ?? "");
        return Results.Ok();
    }
    catch (ArgumentException exception)
    {
        return Results.BadRequest(exception.Message);
    }
});
app.MapPost("/skills/{name}/archive", (string name, Rhodes.Core.Skills.SkillStore store) => store.Archive(name) ? Results.Ok() : Results.NotFound());
app.MapPost("/skills/proposals/{proposalId}", (string proposalId, Rhodes.Core.Skills.SkillDecision skillDecision, Rhodes.Core.Skills.SkillStore store) =>
{
    try
    {
        return Results.Ok(new { Outcome = store.Decide(proposalId, skillDecision.Decision == "accept", skillDecision.Description, skillDecision.Content) });
    }
    catch (ArgumentException exception)
    {
        return Results.BadRequest(exception.Message);
    }
});
// VERIFY on a proposal: a second look against the chat it came from; the result is stored on the proposal.
app.MapPost("/skills/proposals/{proposalId}/verify", async (string proposalId, Rhodes.Core.Skills.SkillVerifier skillVerifier, CancellationToken cancellationToken) =>
{
    var outcome = await skillVerifier.VerifyAsync(proposalId, cancellationToken);
    return outcome.Result is { } result ? Results.Ok(result) : Results.Problem(outcome.Problem, statusCode: outcome.StatusCode);
});
// FIX FROM CHECK: rewrites a checked proposal from its findings; the rewrite replaces it on the page, waiting for Shapto.
app.MapPost("/skills/proposals/{proposalId}/revise", async (string proposalId, Rhodes.Core.Skills.SkillVerifier skillVerifier, CancellationToken cancellationToken) =>
{
    var outcome = await skillVerifier.ReviseAsync(proposalId, cancellationToken);
    return outcome.Result is { } result ? Results.Ok(result) : Results.Problem(outcome.Problem, statusCode: outcome.StatusCode);
});
app.MapPost("/skills/review/run", (Rhodes.Core.Skills.SkillReviewService skillReviewService) =>
{
    skillReviewService.RequestRun();
    return Results.Ok();
});
app.MapGet("/memory/tidy/changes", (MemoryStore store) => store.ListChanges(500).Where(change => change.ChangedBy == MemoryReviewer.TidyChangedBy).Take(100));
app.MapPost("/memory/tidy/run", (TriggerService triggerService) => triggerService.RunMemoryTidyNow() ? Results.Ok() : Results.Conflict("A memory review or tidy is already running."));
app.MapPost("/memory/proposals/{proposalId:long}", (long proposalId, ProposalDecision proposalDecision, MemoryReviewer memoryReviewer) =>
    Results.Ok(new { Outcome = memoryReviewer.Decide(proposalId, proposalDecision.Decision == "accept") }));

app.MapGet("/tests", (Rhodes.Core.Testing.BehaviorTestRunner behaviorTestRunner) =>
{
    var (status, results) = behaviorTestRunner.GetResults();
    return Results.Ok(new { Status = status, Tests = behaviorTestRunner.LoadTests(), Results = results });
});
app.MapPost("/tests/run", (string? id, Rhodes.Core.Testing.BehaviorTestRunner behaviorTestRunner) =>
    behaviorTestRunner.Start(string.IsNullOrWhiteSpace(id) ? null : id) ? Results.Ok() : Results.Conflict("Tests are already running."));

app.Run();

/// <summary>
/// The first folder named Data with a memory.db in it, looking next to the starting folder and then next to each parent.
/// </summary>
// A new chat's first message carries the REVIEW mode picked before the chat existed; it's saved with the chat.
static void ApplyRequestedReviewMode(Conversation conversation, ChatRequest chatRequest, ConversationStore conversationStore)
{
    if (ReviewModes.Parse(chatRequest.Review) is { } requestedMode && requestedMode != conversation.ReviewMode)
    {
        conversation.ReviewMode = requestedMode;
        conversationStore.SaveReviewMode(conversation);
    }

    // AUTO-APPROVE picked before a new chat existed is saved with its first message, same as the review mode.
    if (chatRequest.AutoApprove is { } requestedAutoApprove && requestedAutoApprove != conversation.AutoApprove)
    {
        conversation.AutoApprove = requestedAutoApprove;
        conversationStore.SaveAutoApprove(conversation);
    }

    // TALK TO picked before a new chat existed is saved with its first message too.
    if (chatRequest.TalkTo is Conversation.TalkToA or Conversation.TalkToB && chatRequest.TalkTo != conversation.TalkTo)
    {
        conversation.TalkTo = chatRequest.TalkTo;
        conversationStore.SaveTalkTo(conversation);
    }
}

static string? FindDataFolder(string startFolder)
{
    for (var folder = new DirectoryInfo(startFolder); folder is not null; folder = folder.Parent)
    {
        var candidateFolder = Path.Combine(folder.FullName, "Data");
        if (File.Exists(Path.Combine(candidateFolder, "memory.db")))
        {
            return candidateFolder;
        }
    }

    return null;
}