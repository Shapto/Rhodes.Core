using System.Text.Json;
using System.Text.Json.Nodes;
using Rhodes.Core.Chat;
using Rhodes.Core.Engines;
using Rhodes.Core.Heartbeat;

namespace Rhodes.Core.Scratch;

/// <summary>
/// One message of a scratch chat as the page sends it: role is "user" or "assistant".
/// </summary>
public sealed record ScratchMessage(string Role, string Content);

/// <summary>
/// A scratch-chat turn: the whole history (the page keeps it, the core saves nothing), the system prompt and sampling.
/// </summary>
public sealed record ScratchChatRequest(List<ScratchMessage>? Messages, string? SystemPrompt, double? Temperature, string? Thinking);

/// <summary>
/// The scratch chat: a throwaway LM Studio–style chat on whichever engine is running, for roleplay and other personas.
/// It never touches Closure's memory, tools, conversations or persona, and nothing about it is saved on the core.
/// </summary>
public static class ScratchEndpoints
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app)
    {
        app.MapGet("/scratch/personas", (ScratchPersonaStore personaStore) => personaStore.List());
        app.MapPost("/scratch/personas", (ScratchPersona persona, ScratchPersonaStore personaStore) =>
            personaStore.Save(persona) is { } errorText ? Results.BadRequest(errorText) : Results.Ok(personaStore.List()));
        app.MapDelete("/scratch/personas/{name}", (string name, ScratchPersonaStore personaStore) =>
            personaStore.Delete(name) ? Results.Ok(personaStore.List()) : Results.NotFound());

        app.MapGet("/scratch/engine", (EngineManager engineManager, ModelManager modelManager) => Results.Ok(new
        {
            EngineName = engineManager.CurrentEngine?.Name,
            EngineKind = engineManager.CurrentEngine?.Kind,
            Model = modelManager.RequestModelName,
            modelManager.ContextTokens,
        }));

        app.MapPost("/scratch/stream", StreamTurnAsync);
    }

    private static async Task StreamTurnAsync(ScratchChatRequest chatRequest, LmStudioClient lmStudioClient, ModelStatusMonitor modelStatusMonitor, ActivityTracker activityTracker, HttpContext httpContext, CancellationToken cancellationToken)
    {
        // Counts as Shapto being around, so the heartbeat doesn't wake Closure in the middle of a roleplay.
        using var chatActivity = activityTracker.BeginChat();
        httpContext.Response.ContentType = "text/event-stream";
        httpContext.Response.Headers.CacheControl = "no-cache";

        async Task SendAsync(object payload)
        {
            await httpContext.Response.WriteAsync($"data: {JsonSerializer.Serialize(payload, WebJsonOptions)}\n\n", cancellationToken);
            await httpContext.Response.Body.FlushAsync(cancellationToken);
        }

        var conversationMessages = chatRequest.Messages ?? [];
        if (conversationMessages.Count == 0 || conversationMessages[^1].Role != "user")
        {
            await SendAsync(new { type = "error", text = "The last message has to be yours." });
            return;
        }

        var modelStatus = await modelStatusMonitor.GetFreshStatusAsync(cancellationToken);
        if (modelStatus.State != ModelStates.Online)
        {
            await SendAsync(new { type = "error", text = modelStatus.DescribeProblem() });
            return;
        }

        var requestMessages = new JsonArray();
        if (!string.IsNullOrWhiteSpace(chatRequest.SystemPrompt))
        {
            requestMessages.Add(new JsonObject { ["role"] = "system", ["content"] = chatRequest.SystemPrompt });
        }

        foreach (var scratchMessage in conversationMessages)
        {
            var role = scratchMessage.Role == "assistant" ? "assistant" : "user";
            requestMessages.Add(new JsonObject { ["role"] = role, ["content"] = scratchMessage.Content ?? "" });
        }

        var samplingAdjustments = new Dictionary<string, double>();
        if (chatRequest.Temperature is { } temperature)
        {
            samplingAdjustments["temperature"] = Math.Clamp(temperature, 0, 2);
        }

        try
        {
            // The page closing cancels the request, which stops generation: a scratch turn has nothing worth finishing alone.
            var responseMessage = await lmStudioClient.StreamCompletionAsync(
                requestMessages,
                null,
                ScratchThinking.ToLevel(chatRequest.Thinking),
                async (deltaKind, deltaText) =>
                {
                    await SendAsync(new { type = deltaKind == LmStudioClient.ReasoningDelta ? "reasoning" : "content", text = deltaText });
                    return true;
                },
                cancellationToken,
                samplingAdjustments);

            // Models that write their thinking inside the content get it split off here, so the page can swap in the clean answer.
            var (reasoningText, answerText) = ThinkingSplitter.Split(responseMessage["content"]?.GetValue<string>(), responseMessage["reasoning_content"]?.GetValue<string>());
            await SendAsync(new
            {
                type = "done",
                answer = answerText,
                reasoning = reasoningText,
                promptTokens = responseMessage["rhodes_prompt_tokens"]?.GetValue<double>(),
                completionTokens = responseMessage["rhodes_completion_tokens"]?.GetValue<double>(),
                tokensPerSecond = responseMessage["rhodes_tokens_per_second"]?.GetValue<double>(),
            });
        }
        catch (OperationCanceledException)
        {
            // Stop was pressed or the page went away.
        }
        catch (Exception exception)
        {
            await SendAsync(new { type = "error", text = exception.Message });
        }
    }
}
