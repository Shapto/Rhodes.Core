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
/// </summary>
public sealed record WorkerRequest(
    string JobText,
    IReadOnlyList<ICoreTool> Tools,
    ThinkingLevel ThinkingLevel,
    int MaximumSteps,
    Func<ChatEvent, Task>? EmitEvent,
    string StatusPrefix,
    bool FallBackToLaptop,
    Func<ToolStep, Task>? OnToolStep = null);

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
public sealed class WorkerRunner
{
    private const double ContextLimit = 0.75;
    private const int MaximumShownResultCharacters = 400;
    private const int MaximumReportCharacters = 10000;

    private readonly LmStudioClient lmStudioClient;
    private readonly ApprovalService approvalService;
    private readonly HelperEngine helperEngine;
    private readonly ILogger<WorkerRunner> logger;
    private readonly int laptopContextTokens;

    public WorkerRunner(LmStudioClient lmStudioClient, ApprovalService approvalService, HelperEngine helperEngine, IConfiguration configuration, ILogger<WorkerRunner> logger)
    {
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
        var stopwatch = Stopwatch.StartNew();
        var (workerName, persona) = await ClosureBPersona.LoadAsync(cancellationToken);
        var toolDefinitions = BuildToolDefinitions(request.Tools);
        var requestMessages = new JsonArray
        {
            new JsonObject { ["role"] = "system", ["content"] = persona },
            new JsonObject { ["role"] = "user", ["content"] = request.JobText },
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

        for (var stepNumber = 0; stepNumber <= request.MaximumSteps; stepNumber++)
        {
            var requestCharacters = requestMessages.ToJsonString().Length;
            var estimatedTokens = previousRequestCharacters > 0 && previousPromptTokens is { } knownTokens ? (double)requestCharacters * knownTokens / previousRequestCharacters : requestCharacters / 3.5;
            var offerTools = stepNumber < request.MaximumSteps && estimatedTokens <= contextTokens * ContextLimit;
            var stepMessages = (JsonArray)requestMessages.DeepClone();
            if (!offerTools)
            {
                stepMessages.Add(new JsonObject { ["role"] = "user", ["content"] = "No more tool calls. Write your report now from what you found, and list what you didn't get to." });
            }

            JsonObject responseMessage;
            try
            {
                responseMessage = await lmStudioClient.StreamCompletionAsync(stepMessages, offerTools ? (JsonArray)toolDefinitions.DeepClone() : null, request.ThinkingLevel, (_, _) => Task.FromResult(true), cancellationToken, endpoint: endpoint);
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
                responseMessage = await lmStudioClient.StreamCompletionAsync((JsonArray)requestMessages.DeepClone(), offerTools ? (JsonArray)toolDefinitions.DeepClone() : null, request.ThinkingLevel, (_, _) => Task.FromResult(true), cancellationToken);
            }

            previousRequestCharacters = requestCharacters;
            previousPromptTokens = GetInteger(responseMessage["rhodes_prompt_tokens"]) ?? previousPromptTokens;
            var (_, answer) = ThinkingSplitter.Split(GetString(responseMessage["content"]), GetString(responseMessage["reasoning_content"]));
            var toolCalls = responseMessage["tool_calls"] as JsonArray;
            if (!offerTools || toolCalls is not { Count: > 0 })
            {
                logger.LogInformation("{WorkerName} finished: {Steps} tool calls in {Seconds:0.0} s on {Engine}", workerName, toolCallCount, stopwatch.Elapsed.TotalSeconds, endpoint?.Name ?? "the laptop");
                var report = answer.Length > MaximumReportCharacters ? answer[..MaximumReportCharacters] + "\n[report cut short]" : answer;
                return new WorkerResult(report.Length == 0 ? "(he came back without a report)" : report, toolCallCount, stopwatch.Elapsed.TotalSeconds, endpoint?.Name ?? "laptop");
            }

            requestMessages.Add(new JsonObject { ["role"] = "assistant", ["content"] = answer, ["tool_calls"] = toolCalls.DeepClone() });
            foreach (var toolCall in toolCalls)
            {
                var toolName = GetString(toolCall!["function"]?["name"]) ?? "";
                var argumentsNode = toolCall["function"]?["arguments"];
                var argumentsText = argumentsNode is JsonValue argumentsValue && argumentsValue.TryGetValue<string>(out var argumentsString) ? argumentsString : argumentsNode?.ToJsonString() ?? "{}";
                await EmitAsync(request.EmitEvent, new ChatEvent("status", $"{request.StatusPrefix}: {toolName}…"));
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

        return new WorkerResult("Error: he didn't finish.", toolCallCount, stopwatch.Elapsed.TotalSeconds, endpoint?.Name ?? "laptop");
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
}
