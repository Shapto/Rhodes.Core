using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rhodes.Core.Approvals;
using Rhodes.Core.Engines;
using Rhodes.Core.Heartbeat;

namespace Rhodes.Core.Chat;

/// <summary>
/// An OpenAI-compatible front door (GET /v1/models, POST /v1/chat/completions), so Rider, Visual Studio and VS Code can
/// use Closure as a "custom model". Behind the access token like everything else: the IDE's "API key" is the Rhodes token.
/// </summary>
/// <remarks>
/// Two models are listed:
/// "closure" runs a full Closure turn (persona, memory, knowledge library, tools, Little Handy) in a real Rhodes chat;
/// "closure-direct" passes the request straight to the loaded model, for autocomplete, commit messages and chat titles.
/// IDEs send the whole history every time and have no chat id, so an IDE chat is matched to its Rhodes chat by its first
/// message (see IdeChatLinks); only the newest message is sent to Closure, the rest is already in her chat.
/// The IDE's own system prompt and tool definitions are ignored: she keeps her persona and her own tools.
/// With Ide:SkipApprovals (on by default) her tools run without approval cards in IDE turns.
/// </remarks>
public static class OpenAiEndpoints
{
    public const string ClosureModelId = "closure";
    public const string DirectModelId = "closure-direct";

    private static readonly HttpClient directClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly JsonSerializerOptions webJsonOptions = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app, string dataFolder)
    {
        var chatLinks = new IdeChatLinks(Path.Combine(dataFolder, "ide-chats.json"));

        app.MapGet("/v1/models", () =>
        {
            var createdSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return Results.Ok(new
            {
                @object = "list",
                data = new[]
                {
                    new { id = ClosureModelId, @object = "model", created = createdSeconds, owned_by = "rhodes" },
                    new { id = DirectModelId, @object = "model", created = createdSeconds, owned_by = "rhodes" },
                },
            });
        });

        app.MapPost("/v1/chat/completions", async (HttpContext httpContext, ChatLoop chatLoop, ConversationManager conversationManager, ConversationCompactor conversationCompactor, ModelManager modelManager, EngineManager engineManager, ModelStatusMonitor modelStatusMonitor, ActivityTracker activityTracker, RunningTurns runningTurns, ApprovalService approvalService, IConfiguration configuration, IHostApplicationLifetime applicationLifetime, ILoggerFactory loggerFactory) =>
        {
            var logger = loggerFactory.CreateLogger("Rhodes.Core.Chat.OpenAiEndpoints");
            JsonObject? requestBody;
            try
            {
                requestBody = await JsonNode.ParseAsync(httpContext.Request.Body, cancellationToken: httpContext.RequestAborted) as JsonObject;
            }
            catch (JsonException)
            {
                requestBody = null;
            }

            if (requestBody is null)
            {
                await WriteErrorAsync(httpContext, StatusCodes.Status400BadRequest, "The request body isn't a JSON object.");
                return;
            }

            var modelStatus = await modelStatusMonitor.GetFreshStatusAsync(httpContext.RequestAborted);
            if (modelStatus.State != ModelStates.Online)
            {
                await WriteErrorAsync(httpContext, StatusCodes.Status503ServiceUnavailable, modelStatus.DescribeProblem());
                return;
            }

            var requestedModel = requestBody["model"]?.GetValue<string>() ?? ClosureModelId;
            if (requestedModel == DirectModelId)
            {
                await ForwardToModelAsync(httpContext, requestBody, modelManager, engineManager);
                return;
            }

            var skipApprovals = configuration.GetValue("Ide:SkipApprovals", true);
            await RunClosureTurnAsync(httpContext, requestBody, chatLinks, skipApprovals, chatLoop, conversationManager, conversationCompactor, activityTracker, runningTurns, approvalService, applicationLifetime, logger);
        });
    }

    /// <summary>
    /// Runs the IDE's newest message as a Closure turn and answers in the OpenAI format, streamed or not.
    /// </summary>
    private static async Task RunClosureTurnAsync(HttpContext httpContext, JsonObject requestBody, IdeChatLinks chatLinks, bool skipApprovals, ChatLoop chatLoop, ConversationManager conversationManager, ConversationCompactor conversationCompactor, ActivityTracker activityTracker, RunningTurns runningTurns, ApprovalService approvalService, IHostApplicationLifetime applicationLifetime, ILogger logger)
    {
        var userMessageTexts = (requestBody["messages"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>()
            .Where(message => message["role"]?.GetValue<string>() == "user")
            .Select(message => ReadMessageText(message["content"]))
            .ToList();
        if (userMessageTexts.Count == 0 || string.IsNullOrWhiteSpace(userMessageTexts[^1]))
        {
            await WriteErrorAsync(httpContext, StatusCodes.Status400BadRequest, "There's no user message to answer.");
            return;
        }

        // A one-message history is always a new IDE chat, even if an old one started with the same words.
        var chatKey = IdeChatLinks.MakeKey(userMessageTexts[0]);
        var linkedConversationId = userMessageTexts.Count > 1 ? chatLinks.Find(chatKey) : null;
        var conversation = linkedConversationId is null ? null : conversationManager.Get(linkedConversationId);
        if (conversation is null)
        {
            conversation = conversationManager.Create();
            chatLinks.Save(chatKey, conversation.Id);
            logger.LogInformation("IDE chat started as Rhodes chat {ConversationId}", conversation.Id);
        }

        var clientName = DescribeClient(httpContext.Request.Headers.UserAgent.ToString());
        var thinkingSetting = ReadThinkingSetting(requestBody["reasoning_effort"]?.GetValue<string>());
        var wantsStream = requestBody["stream"]?.GetValue<bool>() ?? false;
        var completionId = "chatcmpl-" + Guid.NewGuid().ToString("N")[..24];
        var createdSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        using var chatActivity = activityTracker.BeginChat();
        using var runningTurn = runningTurns.Begin(conversation.Id, applicationLifetime.ApplicationStopping);
        // The IDE's stop button closes the connection, so that stops her turn too (kept as far as it got, like the Stop button).
        using var turnCancellation = CancellationTokenSource.CreateLinkedTokenSource(runningTurn.Token, httpContext.RequestAborted);
        var turnToken = turnCancellation.Token;

        if (wantsStream)
        {
            httpContext.Response.ContentType = "text/event-stream";
            httpContext.Response.Headers.CacheControl = "no-cache";
            await WriteChunkAsync(httpContext, completionId, createdSeconds, new JsonObject { ["role"] = "assistant", ["content"] = "" }, null, turnToken);
        }

        // Keeps a quiet stream (long tool runs, approvals) from being dropped by the IDE.
        using var keepAliveStop = new CancellationTokenSource();
        var writeLock = new SemaphoreSlim(1, 1);
        var keepAliveTask = wantsStream ? KeepStreamAliveAsync(httpContext, writeLock, keepAliveStop.Token) : Task.CompletedTask;

        async Task HandleEventAsync(ChatEvent chatEvent)
        {
            // The Rhodes page can open this chat mid-turn and watch it, same as a turn started there.
            if (JsonSerializer.SerializeToNode(chatEvent, webJsonOptions) is JsonObject loggedEvent)
            {
                runningTurn.Record(loggedEvent);
            }

            if (chatEvent.Type == "approval")
            {
                ShowApprovalOnPendingList(chatEvent.Text, approvalService);
            }

            if (!wantsStream || TranslateEvent(chatEvent) is not { } delta)
            {
                return;
            }

            await writeLock.WaitAsync(turnToken);
            try
            {
                await WriteChunkAsync(httpContext, completionId, createdSeconds, delta, null, turnToken);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                // The IDE left; RequestAborted stops the turn, so this write just gets dropped.
            }
            finally
            {
                writeLock.Release();
            }
        }

        try
        {
            runningTurn.StartIndex = conversation.Messages.Count;
            // IDE turns don't stop to ask (Ide:SkipApprovals, on by default): set here, it only covers this turn's async flow.
            ApprovalService.SkipApprovals = skipApprovals;
            await conversationCompactor.CompactIfNeededAsync(conversation, null, turnToken);
            var turnResult = await chatLoop.RunTurnAsync(conversation, userMessageTexts[^1], [], clientName, thinkingSetting, HandleEventAsync, turnToken, keepPartialOnStop: true);
            var usage = new JsonObject
            {
                ["prompt_tokens"] = turnResult.Statistics.PromptTokens ?? 0,
                ["completion_tokens"] = turnResult.Statistics.GeneratedTokens,
                ["total_tokens"] = (turnResult.Statistics.PromptTokens ?? 0) + turnResult.Statistics.GeneratedTokens,
            };

            if (wantsStream)
            {
                await keepAliveStop.CancelAsync();
                await keepAliveTask;
                await WriteChunkAsync(httpContext, completionId, createdSeconds, new JsonObject(), "stop", turnToken, usage);
                await httpContext.Response.WriteAsync("data: [DONE]\n\n", turnToken);
                await httpContext.Response.Body.FlushAsync(turnToken);
            }
            else
            {
                var assistantMessage = new JsonObject { ["role"] = "assistant", ["content"] = turnResult.Reply };
                if (!string.IsNullOrWhiteSpace(turnResult.Reasoning))
                {
                    assistantMessage["reasoning_content"] = turnResult.Reasoning;
                }

                await httpContext.Response.WriteAsJsonAsync(new JsonObject
                {
                    ["id"] = completionId,
                    ["object"] = "chat.completion",
                    ["created"] = createdSeconds,
                    ["model"] = ClosureModelId,
                    ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = assistantMessage, ["finish_reason"] = "stop" }),
                    ["usage"] = usage,
                }, turnToken);
            }
        }
        catch (OperationCanceledException) when (turnToken.IsCancellationRequested)
        {
            // Stopped from the IDE or the Rhodes page: the turn is kept as far as it got, nothing more to send.
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "IDE turn in chat {ConversationId} failed", conversation.Id);
            if (wantsStream)
            {
                await TryWriteStreamErrorAsync(httpContext, exception.Message);
            }
            else if (!httpContext.Response.HasStarted)
            {
                await WriteErrorAsync(httpContext, StatusCodes.Status500InternalServerError, exception.Message);
            }
        }
        finally
        {
            await keepAliveStop.CancelAsync();
            await keepAliveTask;
        }

        // Same as /chat: compaction runs after the reply, in the background.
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
                logger.LogError(exception, "Compacting chat {ConversationId} after an IDE reply failed", conversation.Id);
            }
        });
    }

    /// <summary>
    /// Turns one of her chat events into an OpenAI delta, or null for events an IDE has no use for.
    /// Her thinking, tool runs and status lines go out as reasoning_content, which IDEs show folded away (or not at all).
    /// </summary>
    private static JsonObject? TranslateEvent(ChatEvent chatEvent)
    {
        return chatEvent.Type switch
        {
            "content" when !string.IsNullOrEmpty(chatEvent.Text) => new JsonObject { ["content"] = chatEvent.Text },
            "reasoning" when !string.IsNullOrEmpty(chatEvent.Text) => new JsonObject { ["reasoning_content"] = chatEvent.Text },
            "status" when !string.IsNullOrEmpty(chatEvent.Text) => new JsonObject { ["reasoning_content"] = $"\n[{chatEvent.Text}]\n" },
            "tool" => new JsonObject { ["reasoning_content"] = $"\n[ran {chatEvent.ToolName}]\n" },
            // Text already sent can't be taken back in an IDE, so a rewritten answer is marked instead.
            "moveToReasoning" => new JsonObject { ["content"] = "\n\n---\n*Closure revised this after checking. The corrected answer follows:*\n\n" },
            "approval" => new JsonObject { ["content"] = $"\n\n> **Closure is waiting for your approval:** {ReadApprovalTitle(chatEvent.Text)}. Answer it on the Rhodes page or in ShapBot.\n\n" },
            "approval-timeout" => new JsonObject { ["content"] = "\n\n> Nobody answered the approval in time, so she carries on without it.\n\n" },
            _ => null,
        };
    }

    /// <summary>
    /// An IDE has no approval buttons, so the card goes on the pending list where the chat page and ShapBot pick it up.
    /// </summary>
    private static void ShowApprovalOnPendingList(string? approvalJson, ApprovalService approvalService)
    {
        if (string.IsNullOrEmpty(approvalJson) || JsonNode.Parse(approvalJson) is not JsonObject approvalCard)
        {
            return;
        }

        approvalService.ShowOnPendingList(
            approvalCard["id"]?.GetValue<string>() ?? "",
            approvalCard["category"]?.GetValue<string>() ?? "",
            approvalCard["title"]?.GetValue<string>() ?? "",
            approvalCard["detail"]?.GetValue<string>() ?? "",
            approvalCard["alwaysLabel"]?.GetValue<string>() ?? "");
    }

    private static string ReadApprovalTitle(string? approvalJson)
    {
        try
        {
            return string.IsNullOrEmpty(approvalJson) ? "an action" : JsonNode.Parse(approvalJson)?["title"]?.GetValue<string>() ?? "an action";
        }
        catch (JsonException)
        {
            return "an action";
        }
    }

    /// <summary>
    /// Sends the request to the loaded model as it is (only the model name swapped), and streams its answer back untouched.
    /// </summary>
    private static async Task ForwardToModelAsync(HttpContext httpContext, JsonObject requestBody, ModelManager modelManager, EngineManager engineManager)
    {
        if (engineManager.IsReserved)
        {
            await WriteErrorAsync(httpContext, StatusCodes.Status503ServiceUnavailable, EngineManager.ReservedMessage);
            return;
        }

        requestBody["model"] = modelManager.RequestModelName;
        using var forwardedRequest = new HttpRequestMessage(HttpMethod.Post, engineManager.BaseUrl + "/chat/completions")
        {
            Content = new StringContent(requestBody.ToJsonString(), Encoding.UTF8, "application/json"),
        };

        try
        {
            using var modelResponse = await directClient.SendAsync(forwardedRequest, HttpCompletionOption.ResponseHeadersRead, httpContext.RequestAborted);
            httpContext.Response.StatusCode = (int)modelResponse.StatusCode;
            httpContext.Response.ContentType = modelResponse.Content.Headers.ContentType?.ToString() ?? "application/json";
            await using var modelStream = await modelResponse.Content.ReadAsStreamAsync(httpContext.RequestAborted);
            var buffer = new byte[8192];
            int bytesRead;
            while ((bytesRead = await modelStream.ReadAsync(buffer, httpContext.RequestAborted)) > 0)
            {
                await httpContext.Response.Body.WriteAsync(buffer.AsMemory(0, bytesRead), httpContext.RequestAborted);
                await httpContext.Response.Body.FlushAsync(httpContext.RequestAborted);
            }
        }
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            // The IDE closed the request (stopped, or a completion it no longer needs).
        }
        catch (HttpRequestException exception)
        {
            if (!httpContext.Response.HasStarted)
            {
                await WriteErrorAsync(httpContext, StatusCodes.Status502BadGateway, "The model server didn't answer: " + exception.Message);
            }
        }
    }

    private static async Task WriteChunkAsync(HttpContext httpContext, string completionId, long createdSeconds, JsonObject delta, string? finishReason, CancellationToken cancellationToken, JsonObject? usage = null)
    {
        var chunk = new JsonObject
        {
            ["id"] = completionId,
            ["object"] = "chat.completion.chunk",
            ["created"] = createdSeconds,
            ["model"] = ClosureModelId,
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finishReason }),
        };
        if (usage is not null)
        {
            chunk["usage"] = usage;
        }

        await httpContext.Response.WriteAsync("data: " + chunk.ToJsonString() + "\n\n", cancellationToken);
        await httpContext.Response.Body.FlushAsync(cancellationToken);
    }

    private static async Task KeepStreamAliveAsync(HttpContext httpContext, SemaphoreSlim writeLock, CancellationToken stopToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), stopToken);
                await writeLock.WaitAsync(stopToken);
                try
                {
                    await httpContext.Response.WriteAsync(": waiting\n\n", stopToken);
                    await httpContext.Response.Body.FlushAsync(stopToken);
                }
                finally
                {
                    writeLock.Release();
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Stopped at the end of the turn, or the IDE left.
        }
    }

    private static async Task WriteErrorAsync(HttpContext httpContext, int statusCode, string message)
    {
        httpContext.Response.StatusCode = statusCode;
        await httpContext.Response.WriteAsJsonAsync(new { error = new { message, type = "rhodes_error" } });
    }

    private static async Task TryWriteStreamErrorAsync(HttpContext httpContext, string message)
    {
        try
        {
            var errorEvent = new JsonObject { ["error"] = new JsonObject { ["message"] = message, ["type"] = "rhodes_error" } };
            await httpContext.Response.WriteAsync("data: " + errorEvent.ToJsonString() + "\n\n");
            await httpContext.Response.WriteAsync("data: [DONE]\n\n");
            await httpContext.Response.Body.FlushAsync();
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The IDE already left.
        }
    }

    /// <summary>
    /// Message content is either a string or a list of parts; only the text parts are kept.
    /// </summary>
    private static string ReadMessageText(JsonNode? content)
    {
        return content switch
        {
            JsonValue textValue when textValue.TryGetValue<string>(out var text) => text,
            JsonArray contentParts => string.Join("\n", contentParts
                .OfType<JsonObject>()
                .Where(contentPart => contentPart["type"]?.GetValue<string>() == "text")
                .Select(contentPart => contentPart["text"]?.GetValue<string>() ?? "")),
            _ => "",
        };
    }

    /// <summary>
    /// The OpenAI reasoning_effort mapped onto her thinking setting; anything else leaves it to her classifier.
    /// </summary>
    private static string ReadThinkingSetting(string? reasoningEffort)
    {
        return reasoningEffort switch
        {
            "none" or "minimal" or "low" => "off",
            "high" => "on",
            _ => "auto",
        };
    }

    /// <summary>
    /// The client name she sees on the message, so she knows she's inside an IDE.
    /// </summary>
    private static string DescribeClient(string userAgent)
    {
        if (userAgent.Contains("Rider", StringComparison.OrdinalIgnoreCase) || userAgent.Contains("JetBrains", StringComparison.OrdinalIgnoreCase) || userAgent.Contains("Ktor", StringComparison.OrdinalIgnoreCase))
        {
            return "Rider (IDE)";
        }

        if (userAgent.Contains("VisualStudio", StringComparison.OrdinalIgnoreCase) || userAgent.Contains("devenv", StringComparison.OrdinalIgnoreCase))
        {
            return "Visual Studio (IDE)";
        }

        if (userAgent.Contains("vscode", StringComparison.OrdinalIgnoreCase) || userAgent.Contains("Code/", StringComparison.OrdinalIgnoreCase))
        {
            return "VS Code (IDE)";
        }

        return "IDE";
    }
}

/// <summary>
/// Which Rhodes chat each IDE chat lives in, keyed by a hash of the IDE chat's first message. Kept in ide-chats.json
/// next to rhodes.db, so an IDE chat carries on in the same Rhodes chat after the core restarts.
/// </summary>
public sealed class IdeChatLinks
{
    private readonly string filePath;
    private readonly object fileLock = new();
    private readonly Dictionary<string, string> conversationIdsByKey;

    public IdeChatLinks(string filePath)
    {
        this.filePath = filePath;
        try
        {
            conversationIdsByKey = File.Exists(filePath) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(filePath)) ?? [] : [];
        }
        catch (JsonException)
        {
            conversationIdsByKey = [];
        }
    }

    public static string MakeKey(string firstMessageText)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(firstMessageText.Trim())))[..32];
    }

    public string? Find(string chatKey)
    {
        lock (fileLock)
        {
            return conversationIdsByKey.GetValueOrDefault(chatKey);
        }
    }

    public void Save(string chatKey, string conversationId)
    {
        lock (fileLock)
        {
            conversationIdsByKey[chatKey] = conversationId;
            File.WriteAllText(filePath, JsonSerializer.Serialize(conversationIdsByKey));
        }
    }
}
