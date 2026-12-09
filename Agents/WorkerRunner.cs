using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rhodes.Core.Approvals;
using Rhodes.Core.Chat;
using Rhodes.Core.Engines;
using Rhodes.Core.Tools;

namespace Rhodes.Core.Agents;

/// <summary>
/// One run of Closure B's loop. JobText is everything he's told (he sees nothing else); Tools are what he may use.
/// EmitEvent is Closure A's open chat stream when he works inside her turn (Little Handy), or null for background work,
/// whose approval cards then go to the pending list. StatusPrefix starts his status lines ("little handy", "closure b").
/// OnToolStep is called after every tool call, for progress counters and stuck detection.
/// FallBackToLaptop: when haven fails mid-run, carry on on the laptop (Little Handy) instead of throwing (background jobs requeue).
/// NotesPath: the job's notes file, handed back as the report if he never writes a usable one.
/// AgentName and SystemPrompt run the same loop as someone else: Closure A taking part in a team job. Left out, it's Closure B
/// with closure-b.md.
/// </summary>
public sealed record WorkerRequest(
    string JobText,
    IReadOnlyList<ICoreTool> Tools,
    ThinkingLevel ThinkingLevel,
    int MaximumSteps,
    Func<ChatEvent, Task>? EmitEvent,
    string StatusPrefix,
    bool FallBackToLaptop,
    Func<ToolStep, Task>? OnToolStep = null,
    string? NotesPath = null,
    string? AgentName = null,
    string? SystemPrompt = null,
    string? ActivityKey = null);

/// <summary>
/// His report, how many tool calls it took, how long, and which engine ended up running it.
/// </summary>
public sealed record WorkerResult(string Report, int ToolCallCount, double Seconds, string Engine);

/// <summary>
/// haven's engine failed partway through a run that may not fall back to the laptop. The caller marks it down and requeues.
/// </summary>
public sealed class HelperEngineFailedException(string message, Exception innerException) : Exception(message, innerException);

/// <summary>
/// Closure B's agent loop, shared by Little Handy (blocking, inside A's turn), background jobs, goals and delegation:
/// model call, tool calls, model call… in his own message list and context, thrown away at the end. Only the report goes back.
/// His character comes from closure-b.md (see ClosureBPersona), read fresh every run.
/// </summary>
public sealed partial class WorkerRunner
{
    private const double ContextLimit = 0.75;

    // Past this share of the context, old tool results are cut down to make room, before tools are taken away at ContextLimit.
    // haven's 32K context holds about five 250-line reads; without this, a job ended after five reads whatever its size.
    private const double TrimThreshold = 0.55;
    private const int KeptNewestToolResults = 2;
    private const int TrimmedResultCharacters = 400;
    private const int MaximumShownResultCharacters = 400;
    private const int MaximumReportCharacters = 10000;

    private readonly LmStudioClient lmStudioClient;
    private readonly ApprovalService approvalService;
    private readonly HelperEngine helperEngine;
    private readonly Memory.MemoryRanker memoryRanker;
    private readonly ILogger<WorkerRunner> logger;
    private readonly int laptopContextTokens;
    private readonly WorkerActivity workerActivity;

    /// <summary>
    /// How long one model call may go without the model writing anything before it counts as stuck (Jobs:StallMinutes).
    /// Generous, because nothing streams while a big prompt is read in.
    /// </summary>
    private readonly TimeSpan stallTimeout;

    public WorkerRunner(LmStudioClient lmStudioClient, ApprovalService approvalService, HelperEngine helperEngine, Memory.MemoryRanker memoryRanker, WorkerActivity workerActivity, IConfiguration configuration, ILogger<WorkerRunner> logger)
    {
        this.workerActivity = workerActivity;
        stallTimeout = TimeSpan.FromMinutes(Math.Max(1, configuration.GetValue("Jobs:StallMinutes", 10)));
        this.memoryRanker = memoryRanker;
        this.lmStudioClient = lmStudioClient;
        this.approvalService = approvalService;
        this.helperEngine = helperEngine;
        this.logger = logger;
        laptopContextTokens = configuration.GetValue("Chat:ContextTokens", 64000);
    }

    /// <summary>
    /// Runs the loop on endpoint (haven), or on the laptop's engine when endpoint is null.
    /// </summary>
    public async Task<WorkerResult> RunAsync(WorkerRequest request, EngineEndpoint? endpoint, CancellationToken cancellationToken)
    {
        try
        {
            return await RunCoreAsync(request, endpoint, cancellationToken);
        }
        finally
        {
            if (request.ActivityKey is { } activityKey)
            {
                workerActivity.Clear(activityKey);
            }
        }
    }

    private void ReportActivity(WorkerRequest request, string text)
    {
        if (request.ActivityKey is { } activityKey)
        {
            workerActivity.Set(activityKey, text);
        }
    }

    /// <summary>
    /// One model call, with a watchdog: if the model writes nothing for stallTimeout, the call is given up on with an
    /// InvalidOperationException saying so (haven gets marked down and the work moves on; on the laptop, the caller decides).
    /// While llama-server reads the prompt in, its progress shows on the activity line ("reading the prompt · 6,200 / 14,000
    /// tok at 90 tok/s") and counts as activity, so a slow re-read on haven isn't mistaken for a stall.
    /// </summary>
    private async Task<JsonObject> CallModelAsync(WorkerRequest request, string workerName, int stepNumber, JsonArray stepMessages, JsonArray? toolDefinitions, EngineEndpoint? endpoint, CancellationToken cancellationToken)
    {
        var engineName = endpoint?.Name ?? "the laptop";
        ReportActivity(request, $"step {stepNumber + 1}: waiting for the model on {engineName}");
        using var stallSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var lastOutputTicks = DateTimeOffset.UtcNow.UtcTicks;
        var wroteAnything = false;
        var stalled = false;
        var callStopwatch = Stopwatch.StartNew();
        var watchdog = Task.Run(async () =>
        {
            while (!stallSource.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), stallSource.Token);
                if (DateTimeOffset.UtcNow.UtcTicks - Interlocked.Read(ref lastOutputTicks) > stallTimeout.Ticks)
                {
                    stalled = true;
                    stallSource.Cancel();
                }
            }
        });
        try
        {
            var responseMessage = await lmStudioClient.StreamCompletionAsync(stepMessages, toolDefinitions, request.ThinkingLevel, (_, _) =>
            {
                Interlocked.Exchange(ref lastOutputTicks, DateTimeOffset.UtcNow.UtcTicks);
                if (request.ActivityKey is { } activityKey)
                {
                    if (!wroteAnything)
                    {
                        wroteAnything = true;
                        workerActivity.Set(activityKey, $"step {stepNumber + 1}: the model is writing on {engineName}");
                    }

                    workerActivity.Touch(activityKey);
                }

                return Task.FromResult(true);
            }, stallSource.Token, endpoint: endpoint, onPromptProgress: progressText =>
            {
                Interlocked.Exchange(ref lastOutputTicks, DateTimeOffset.UtcNow.UtcTicks);
                if (request.ActivityKey is { } activityKey)
                {
                    workerActivity.Update(activityKey, $"step {stepNumber + 1}: {progressText} on {engineName}");
                    workerActivity.Touch(activityKey);
                }
            });
            logger.LogInformation("{WorkerName} step {Step}: the model answered on {Engine} in {Seconds:0.0} s", workerName, stepNumber + 1, engineName, callStopwatch.Elapsed.TotalSeconds);
            return responseMessage;
        }
        catch (OperationCanceledException) when (stalled && !cancellationToken.IsCancellationRequested)
        {
            var reason = wroteAnything ? $"the model on {engineName} stopped writing for {stallTimeout.TotalMinutes:0} min" : $"the model on {engineName} sent nothing for {stallTimeout.TotalMinutes:0} min (stuck, or busy with something else)";
            logger.LogWarning("{WorkerName} step {Step}: {Reason}; giving up on this call", workerName, stepNumber + 1, reason);
            throw new InvalidOperationException(reason);
        }
        finally
        {
            stallSource.Cancel();
            try
            {
                await watchdog;
            }
            catch (OperationCanceledException)
            {
                // The watchdog stops with the call.
            }
        }
    }

    private async Task<WorkerResult> RunCoreAsync(WorkerRequest request, EngineEndpoint? endpoint, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var (workerName, persona) = request.SystemPrompt is { } systemPrompt ? (request.AgentName ?? "Closure", systemPrompt) : await ClosureBPersona.LoadAsync(cancellationToken);
        var toolDefinitions = BuildToolDefinitions(request.Tools);
        // The same memories Closure A would get for this text, picked the same way (ChatLoop's rules), read-only:
        // he never writes memories.
        var memoryBlock = ChatLoop.BuildMemoryBlock(ChatLoop.FindMemoriesToInject(memoryRanker, request.JobText));
        var requestMessages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = persona },
            new JsonObject { ["role"] = "user", ["content"] = memoryBlock + request.JobText },
        };
        if (endpoint is not null && requestMessages.ToJsonString().Length / 3.5 > endpoint.ContextTokens * 0.5)
        {
            // A job this big would leave him no room in haven's smaller context: the laptop takes it, if it may.
            if (!request.FallBackToLaptop)
            {
                throw new HelperEngineFailedException("the job is too big for haven's context", new InvalidOperationException("context"));
            }

            endpoint = null;
        }

        var contextTokens = endpoint?.ContextTokens ?? laptopContextTokens;
        var completedCalls = new HashSet<string>();
        var toolCallCount = 0;
        var previousRequestCharacters = 0;
        int? previousPromptTokens = null;
        await EmitAsync(request.EmitEvent, new ChatEvent("status", $"{request.StatusPrefix}: starting{(endpoint is null ? "" : " on haven")}…"));

        var forceReport = false;
        var crashRetries = 0;
        var contextRetried = false;
        var reportRetried = false;
        for (var stepNumber = 0; stepNumber <= request.MaximumSteps; stepNumber++)
        {
            // Like Closure A's history: a call that already ran doesn't need to carry a whole file in its arguments.
            foreach (var earlierToolCalls in requestMessages.OfType<JsonObject>().Select(message => message["tool_calls"]).OfType<JsonArray>())
            {
                ChatLoop.ShortenBigArguments(earlierToolCalls);
            }

            var requestCharacters = requestMessages.ToJsonString().Length;
            var estimatedTokens = EstimateTokens(requestCharacters, previousRequestCharacters, previousPromptTokens);
            if (estimatedTokens > contextTokens * TrimThreshold && TrimOldToolResults(requestMessages, KeptNewestToolResults) > 0)
            {
                requestCharacters = requestMessages.ToJsonString().Length;
                estimatedTokens = EstimateTokens(requestCharacters, previousRequestCharacters, previousPromptTokens);
                await EmitAsync(request.EmitEvent, new ChatEvent("status", $"{request.StatusPrefix}: making room in his context…"));
            }

            var offerTools = !forceReport && stepNumber < request.MaximumSteps && estimatedTokens <= contextTokens * ContextLimit;
            var stepMessages = (JsonArray)requestMessages.DeepClone();
            if (!offerTools)
            {
                stepMessages.Add(new JsonObject { ["role"] = "user", ["content"] = "No more tool calls. Write your report now as plain text from what you found, and list what you didn't get to." });
            }

            JsonObject responseMessage;
            try
            {
                responseMessage = await CallModelAsync(request, workerName, stepNumber, stepMessages, offerTools ? (JsonArray)toolDefinitions.DeepClone() : null, endpoint, cancellationToken);
            }
            catch (LmStudioClient.ModelRestartedException exception) when (crashRetries < 2)
            {
                // The laptop's model crashed partway through this reply and has loaded again: do the step over.
                // Tool results so far are kept, so nothing runs twice.
                crashRetries++;
                logger.LogWarning("{WorkerName}: {Message}; redoing step {Step}", workerName, exception.Message, stepNumber + 1);
                stepNumber--;
                continue;
            }
            catch (InvalidOperationException exception) when (ContextOverflowPattern().IsMatch(exception.Message))
            {
                // The engine's context is full: that's not haven being down. Cut everything old down once and try again,
                // then fall back to writing the report with what's left.
                logger.LogWarning("{WorkerName}: the request didn't fit the context ({Message})", workerName, exception.Message);
                if (!contextRetried && TrimOldToolResults(requestMessages, 0) > 0)
                {
                    contextRetried = true;
                }
                else if (forceReport)
                {
                    return new WorkerResult(BuildFallbackReport(request, "his context filled up before he could write a report"), toolCallCount, stopwatch.Elapsed.TotalSeconds, endpoint?.Name ?? "laptop");
                }
                else
                {
                    forceReport = true;
                }

                previousPromptTokens = null;
                stepNumber--;
                continue;
            }
            catch (Exception exception) when (endpoint is not null && exception is HttpRequestException or InvalidOperationException or IOException && !cancellationToken.IsCancellationRequested)
            {
                helperEngine.MarkDown(exception.Message);
                if (!request.FallBackToLaptop)
                {
                    throw new HelperEngineFailedException("haven's engine stopped answering: " + exception.Message, exception);
                }

                // haven went away mid-job: he carries on on the laptop, with the laptop's context size.
                endpoint = null;
                contextTokens = laptopContextTokens;
                logger.LogWarning("{WorkerName}: haven's engine failed mid-job ({Message}); finishing on the laptop", workerName, exception.Message);
                await EmitAsync(request.EmitEvent, new ChatEvent("status", $"{request.StatusPrefix}: haven stopped answering · carrying on on the laptop…"));
                responseMessage = await CallModelAsync(request, workerName, stepNumber, (JsonArray)stepMessages.DeepClone(), offerTools ? (JsonArray)toolDefinitions.DeepClone() : null, null, cancellationToken);
            }

            previousRequestCharacters = requestCharacters;
            previousPromptTokens = GetInteger(responseMessage["rhodes_prompt_tokens"]) ?? previousPromptTokens;
            var (_, answer) = ThinkingSplitter.Split(GetString(responseMessage["content"]), GetString(responseMessage["reasoning_content"]));
            var toolCalls = responseMessage["tool_calls"] as JsonArray;
            if (!offerTools || toolCalls is not { Count: > 0 })
            {
                // With tools off, Qwen sometimes writes a tool call as text instead of a report. One more try, then his notes.
                if (answer.Trim().Length == 0 || ChatLoop.LeakedToolCallPattern().IsMatch(answer))
                {
                    if (!reportRetried)
                    {
                        reportRetried = true;
                        forceReport = true;
                        requestMessages.Add(new JsonObject { ["role"] = "user", ["content"] = "Tools are off now. Write your report as plain text: what you found, with evidence, and what you didn't get to." });
                        continue;
                    }

                    logger.LogWarning("{WorkerName} gave no usable report after {Steps} tool calls", workerName, toolCallCount);
                    return new WorkerResult(BuildFallbackReport(request, "he didn't write a usable report"), toolCallCount, stopwatch.Elapsed.TotalSeconds, endpoint?.Name ?? "laptop");
                }

                logger.LogInformation("{WorkerName} finished: {Steps} tool calls in {Seconds:0.0} s on {Engine}", workerName, toolCallCount, stopwatch.Elapsed.TotalSeconds, endpoint?.Name ?? "the laptop");
                var report = answer.Length > MaximumReportCharacters ? answer[..MaximumReportCharacters] + "\n[report cut short]" : answer;
                return new WorkerResult(report, toolCallCount, stopwatch.Elapsed.TotalSeconds, endpoint?.Name ?? "laptop");
            }

            requestMessages.Add(new JsonObject { ["role"] = "assistant", ["content"] = answer, ["tool_calls"] = toolCalls.DeepClone() });
            foreach (var toolCall in toolCalls)
            {
                var toolName = GetString(toolCall!["function"]?["name"]) ?? "";
                var argumentsNode = toolCall["function"]?["arguments"];
                var argumentsText = argumentsNode is JsonValue argumentsValue && argumentsValue.TryGetValue<string>(out var argumentsString) ? argumentsString : argumentsNode?.ToJsonString() ?? "{}";
                await EmitAsync(request.EmitEvent, new ChatEvent("status", $"{request.StatusPrefix}: {toolName}…"));
                var shortArguments = argumentsText.Length > 120 ? argumentsText[..120] + "…" : argumentsText;
                ReportActivity(request, $"step {stepNumber + 1}: running {toolName} {shortArguments} (if this sits here, check for an approval card)");
                logger.LogInformation("{WorkerName} step {Step}: {ToolName} {Arguments}", workerName, stepNumber + 1, toolName, shortArguments);
                var result = completedCalls.Add(toolName + "\n" + argumentsText) ? await RunToolAsync(request, workerName, toolName, argumentsText, cancellationToken) : "You already made this exact call; use the result above.";
                toolCallCount++;
                var shownResult = result.Length > MaximumShownResultCharacters ? result[..MaximumShownResultCharacters] + "…" : result;
                await EmitAsync(request.EmitEvent, new ChatEvent("tool", argumentsText, "handy · " + toolName, shownResult));
                if (request.OnToolStep is not null)
                {
                    await request.OnToolStep(new ToolStep(toolName, argumentsText, result));
                }

                requestMessages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = GetString(toolCall["id"]), ["content"] = result });
            }
        }

        return new WorkerResult(BuildFallbackReport(request, "he ran out of steps"), toolCallCount, stopwatch.Elapsed.TotalSeconds, endpoint?.Name ?? "laptop");
    }

    private static double EstimateTokens(int requestCharacters, int previousRequestCharacters, int? previousPromptTokens)
    {
        return previousRequestCharacters > 0 && previousPromptTokens is { } knownTokens ? (double)requestCharacters * knownTokens / previousRequestCharacters : requestCharacters / 3.5;
    }

    /// <summary>
    /// Cuts every tool result except the newest keepNewest down to its start, so he can keep working in a small context.
    /// What he found should already be in his notes; the cut text tells him to read again in a smaller range if he needs it.
    /// Returns how many results it cut.
    /// </summary>
    private static int TrimOldToolResults(JsonArray requestMessages, int keepNewest)
    {
        var toolMessages = requestMessages
            .OfType<JsonObject>()
            .Where(message => GetString(message["role"]) == "tool")
            .ToList();
        var trimmedCount = 0;
        foreach (var toolMessage in toolMessages.Take(Math.Max(0, toolMessages.Count - keepNewest)))
        {
            var content = GetString(toolMessage["content"]) ?? "";
            if (content.Length <= TrimmedResultCharacters + 200)
            {
                continue;
            }

            toolMessage["content"] = content[..TrimmedResultCharacters] + $"\n[… {content.Length - TrimmedResultCharacters:N0} more characters cut to make room in your context. Read it again in a smaller range if you still need it.]";
            trimmedCount++;
        }

        return trimmedCount;
    }

    /// <summary>
    /// What goes back when he never wrote a usable report: his notes, if the job has any, so the work isn't lost.
    /// </summary>
    private static string BuildFallbackReport(WorkerRequest request, string reason)
    {
        var notes = request.NotesPath is { } notesPath && File.Exists(notesPath) ? File.ReadAllText(notesPath).Trim() : "";
        return notes.Length == 0 ? $"Error: {reason}, and he kept no notes." : $"(No report: {reason}. His notes from the job:)\n{notes}";
    }

    private async Task<string> RunToolAsync(WorkerRequest request, string workerName, string toolName, string argumentsText, CancellationToken cancellationToken)
    {
        var tool = request.Tools.FirstOrDefault(candidateTool => candidateTool.Name == toolName);
        if (tool is null)
        {
            return $"Error: \"{toolName}\" isn't one of your tools. You have: {string.Join(", ", request.Tools.Select(candidateTool => candidateTool.Name))}.";
        }

        try
        {
            using var argumentsDocument = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsText) ? "{}" : argumentsText);
            // His cards are labelled with his name. With no stream (background work) they go to the pending list for Shapto.
            var refusal = await approvalService.CheckToolAsync(tool, argumentsDocument.RootElement, request.EmitEvent, cancellationToken, workerName);
            return refusal ?? await tool.ExecuteAsync(argumentsDocument.RootElement, cancellationToken);
        }
        catch (JsonException)
        {
            return "Error: the arguments weren't valid JSON.";
        }
        catch (ToolArgumentException exception)
        {
            return $"Error: {exception.Message}";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "{WorkerName}'s {ToolName} failed", workerName, toolName);
            return $"Error: the tool failed ({exception.Message}).";
        }
    }

    private static Task EmitAsync(Func<ChatEvent, Task>? emitEvent, ChatEvent chatEvent)
    {
        return emitEvent is null ? Task.CompletedTask : emitEvent(chatEvent);
    }

    public static JsonArray BuildToolDefinitions(IEnumerable<ICoreTool> coreTools)
    {
        var definitions = new JsonArray();
        foreach (var coreTool in coreTools)
        {
            definitions.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = coreTool.Name, ["description"] = coreTool.Description, ["parameters"] = coreTool.ParametersSchema },
            });
        }

        return definitions;
    }

    private static string? GetString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    private static int? GetInteger(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
    }

    // llama-server: "the request exceeds the available context size", "n_ctx"; other servers say "context length".
    [System.Text.RegularExpressions.GeneratedRegex(@"(?i)exceed\w*\s+(the\s+)?(available\s+)?context|context\s+(size|length|window)|\bn_ctx\b")]
    private static partial System.Text.RegularExpressions.Regex ContextOverflowPattern();
}
