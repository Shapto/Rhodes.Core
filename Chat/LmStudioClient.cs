using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Rhodes.Core.Engines;
using Rhodes.Core.Tools;

namespace Rhodes.Core.Chat;

/// <summary>
/// Talks to the active engine's OpenAI-compatible chat endpoint (llama-server or RustingStrata, see EngineManager).
/// Always streams, and logs timing and token counts for every request.
/// </summary>
public sealed class LmStudioClient
{
    public const string ReasoningDelta = "reasoning";
    public const string ContentDelta = "content";

    private readonly HttpClient httpClient;
    private readonly EngineManager engineManager;
    private readonly ModelManager modelManager;
    private readonly ThinkingEffortSettings thinkingEffortSettings;
    private readonly ILogger<LmStudioClient> logger;

    private const int MinimumTokensForSpeed = 16;

    // How often RustingStrata's log is checked for its prompt progress (it writes a line about every 2 s).
    private static readonly TimeSpan StrataProgressInterval = TimeSpan.FromSeconds(1);

    // RustingStrata's progress lines: "[12:03:41] prefill: 850.2 tok/s, 12000 tok" and "decode: 31.0 tok/s, 400 tok".
    private static readonly Regex StrataPrefillPattern = new(@"prefill: ([0-9.]+) tok/s, ([0-9]+) tok");
    private static readonly Regex StrataDecodePattern = new(@"decode: ([0-9.]+) tok/s");

    private const int LightThinkingBudget = 1000;
    private const int FullThinkingBudget = 4000;
    private const int CodeThinkingBudget = 8000;
    /// <summary>
    /// What llama-server writes into her thinking when the budget runs out, just before it ends the thinking block.
    /// ChatLoop looks for it to notice a thought that was cut off mid-way and carried on in the answer.
    /// </summary>
    public const string ThinkingBudgetMessage = "\n\nOkay, I've thought about this enough. Time to answer.";

    /// <summary>
    /// Qwen3.6's recommended sampling for thinking mode (general tasks).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, double> ThinkingSampling = new Dictionary<string, double>
    {
        ["temperature"] = 1.0,
        ["top_p"] = 0.95,
        ["top_k"] = 20,
        ["min_p"] = 0.0,
        ["presence_penalty"] = 1.5,
        ["repeat_penalty"] = 1.0,
    };
    
    /// <summary>
    /// Qwen3.6's recommended sampling for thinking mode on precise coding tasks.
    /// No presence penalty: code repeats the same names on purpose, and a penalty pushes her to rename things and drift.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, double> CodeSampling = new Dictionary<string, double>
    {
        ["temperature"] = 0.6,
        ["top_p"] = 0.95,
        ["top_k"] = 20,
        ["min_p"] = 0.0,
        ["presence_penalty"] = 0.0,
        ["repeat_penalty"] = 1.0,
    };

    /// <summary>
    /// Qwen3.6's recommended sampling for non-thinking mode.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, double> InstantSampling = new Dictionary<string, double>
    {
        ["temperature"] = 0.7,
        ["top_p"] = 0.8,
        ["top_k"] = 20,
        ["min_p"] = 0.0,
        ["presence_penalty"] = 1.5,
        ["repeat_penalty"] = 1.0,
    };

    /// <summary>
    /// Thrown when a reply is stopped because thinking ran past the limit.
    /// </summary>
    public sealed class ThinkingLimitException(string message) : Exception(message);

    /// <summary>
    /// The laptop's model went away mid-request (crashed, killed, unloaded) and came back, but the reply had already started
    /// streaming, so it can't simply be sent again here: the caller undoes what it showed and redoes the step.
    /// Thrown only after WaitForModelAsync succeeded, so the caller can retry straight away.
    /// </summary>
    public sealed class ModelRestartedException(string message) : Exception(message);

    /// <summary>
    /// The laptop's model went away and didn't come back in time (or its reload failed).
    /// </summary>
    public sealed class ModelUnavailableException(string message, Exception? innerException = null) : Exception(message, innerException);

    /// <summary>
    /// How many times one request is sent again after the model crashed under it.
    /// </summary>
    private const int MaximumCrashRetries = 2;

    /// <summary>
    /// How long to wait for a crashed model to load again (LmStudio:CrashWaitMinutes).
    /// </summary>
    public TimeSpan CrashWaitTime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The model status check's current state (ModelStates), set at startup; the status check itself reloads a crashed model.
    /// </summary>
    public Func<string>? ReadModelState { get; set; }

    /// <summary>
    /// Whether the status check has given up loading (a failed load), so waiting is pointless.
    /// </summary>
    public Func<bool>? IsAutoLoadPaused { get; set; }

    public double? LastTokensPerSecond { get; private set; }

    private readonly HelperEngine? helperEngine;

    public LmStudioClient(EngineManager engineManager, ModelManager modelManager, ThinkingEffortSettings thinkingEffortSettings, string? apiKey, ILogger<LmStudioClient> logger, HelperEngine? helperEngine = null)
    {
        this.helperEngine = helperEngine;
        this.thinkingEffortSettings = thinkingEffortSettings;
        // No base address: the URL follows the active engine (engineManager.BaseUrl) on every request.
        var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5) };
        httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(30),
        };
        this.engineManager = engineManager;
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        this.modelManager = modelManager;
        this.logger = logger;
    }

    /// <summary>
    /// Streams one completion. onDelta gets each piece of reasoning or content as it arrives
    /// and returns false to stop generation early. Returns the whole assistant message at the end.
    /// Pass null for toolDefinitions to force a plain-text answer.
    /// samplingAdjustments (e.g. a scratch chat's own temperature) win over both the presets and the model's own sampling.
    /// endpoint sends the request somewhere other than the laptop's active engine (Closure B's engine on haven, a
    /// llama-server): Qwen's sampling presets are used there, and nothing about it is counted in the laptop's statistics.
    /// If the laptop's model crashes mid-request, this waits for it to load again and sends the request again; once part of
    /// the reply has reached onDelta it throws ModelRestartedException instead, unless restartFromScratchOnCrash says
    /// onDelta can simply see the reply again from the start.
    /// </summary>
    public async Task<JsonObject> StreamCompletionAsync(JsonArray messages, JsonArray? toolDefinitions, ThinkingLevel thinkingLevel, Func<string, string, Task<bool>> onDelta, CancellationToken cancellationToken, IReadOnlyDictionary<string, double>? samplingAdjustments = null, EngineEndpoint? endpoint = null, bool restartFromScratchOnCrash = false, Action<string>? onPromptProgress = null)
    {
        // Every model request passes here (chats, titles, memories, summaries, reviews, heartbeat, triggers, jobs), so this is
        // where the core falls back from one engine to the other.
        if (endpoint is null && !engineManager.IsAvailableToRhodes)
        {
            var havenEndpoint = helperEngine is null ? null : await helperEngine.GetIfAvailableAsync(cancellationToken);
            if (havenEndpoint is not null)
            {
                return await SendOnHavenAsync(havenEndpoint, messages, toolDefinitions, thinkingLevel, onDelta, cancellationToken, samplingAdjustments, restartFromScratchOnCrash, onPromptProgress);
            }

            if (engineManager.IsReserved)
            {
                throw new ModelUnavailableException(EngineManager.ReservedMessage + " haven's engine isn't up either.");
            }

            // Neither is up: the laptop request below fails with its usual message, or waits out a reload that's under way.
        }

        if (endpoint is null)
        {
            return await SendCompletionAsync(messages, toolDefinitions, thinkingLevel, onDelta, cancellationToken, samplingAdjustments, null, restartFromScratchOnCrash, onPromptProgress);
        }

        // On haven: if it goes away before anything reached the caller, the laptop takes the same request.
        var deliveredAnything = false;
        Func<string, string, Task<bool>> watchedOnDelta = (deltaKind, deltaText) =>
        {
            deliveredAnything = true;
            return onDelta(deltaKind, deltaText);
        };
        try
        {
            return await SendCompletionAsync(messages, toolDefinitions, thinkingLevel, watchedOnDelta, cancellationToken, samplingAdjustments, endpoint, restartFromScratchOnCrash, onPromptProgress);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException && !cancellationToken.IsCancellationRequested && (!deliveredAnything || restartFromScratchOnCrash) && engineManager.IsAvailableToRhodes)
        {
            helperEngine?.MarkDown(exception.Message);
            logger.LogWarning("{Engine} stopped answering ({Message}); sending the request to the laptop instead", endpoint.Name, exception.Message);
            if (ToolContext.EmitEvent is { } emitEvent)
            {
                await EmitSafelyAsync(emitEvent, endpoint.Name + " stopped answering · continuing on the laptop…");
            }

            return await SendCompletionAsync(messages, toolDefinitions, thinkingLevel, onDelta, cancellationToken, samplingAdjustments, null, restartFromScratchOnCrash, onPromptProgress);
        }
    }

    /// <summary>
    /// A laptop request while the laptop engine is down or reserved, sent to haven instead. haven has one slot, so this waits
    /// its turn for HavenLock, unless this flow already holds it (a turn running on haven).
    /// </summary>
    private async Task<JsonObject> SendOnHavenAsync(EngineEndpoint havenEndpoint, JsonArray messages, JsonArray? toolDefinitions, ThinkingLevel thinkingLevel, Func<string, string, Task<bool>> onDelta, CancellationToken cancellationToken, IReadOnlyDictionary<string, double>? samplingAdjustments, bool restartFromScratchOnCrash, Action<string>? onPromptProgress)
    {
        var takesSlot = !HelperEngine.HoldsHavenSlot;
        if (takesSlot)
        {
            if (helperEngine!.HavenLock.CurrentCount == 0 && ToolContext.EmitEvent is { } emitEvent)
            {
                await EmitSafelyAsync(emitEvent, $"the laptop engine isn't available · waiting for haven ({helperEngine.Status.BusyWith ?? "busy"})…");
            }

            await helperEngine.HavenLock.WaitAsync(cancellationToken);
            HelperEngine.HoldsHavenSlot = true;
        }

        try
        {
            logger.LogInformation("The laptop engine isn't available ({State}{Reserved}); sending this request to {Engine}", engineManager.State, engineManager.IsReserved ? ", reserved" : "", havenEndpoint.Name);
            return await SendCompletionAsync(messages, toolDefinitions, thinkingLevel, onDelta, cancellationToken, samplingAdjustments, havenEndpoint, restartFromScratchOnCrash, onPromptProgress);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            helperEngine!.MarkDown(exception.Message);
            throw;
        }
        finally
        {
            if (takesSlot)
            {
                HelperEngine.HoldsHavenSlot = false;
                helperEngine!.HavenLock.Release();
            }
        }
    }

    private async Task<JsonObject> SendCompletionAsync(JsonArray messages, JsonArray? toolDefinitions, ThinkingLevel thinkingLevel, Func<string, string, Task<bool>> onDelta, CancellationToken cancellationToken, IReadOnlyDictionary<string, double>? samplingAdjustments, EngineEndpoint? endpoint, bool restartFromScratchOnCrash, Action<string>? onPromptProgress)
    {
        var requestBody = new JsonObject
        {
            // The router picks the model by this name (its [section] in models.ini); a single-model llama-server ignores it.
            // RustingStrata gets the loaded file's name, so it never swaps models because of it.
            ["model"] = endpoint?.ModelName ?? modelManager.RequestModelName,
            ["messages"] = messages,
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
        };
        if (toolDefinitions is not null)
        {
            requestBody["tools"] = toolDefinitions;
        }
        // A model that sets its own sampling (rhodes.* in strata-models.ini) gets exactly that at every thinking level;
        // the presets are Qwen's recommendations and can push other models into loops (low temperature, no penalties).
        var sampling = (endpoint is null ? modelManager.SamplingOverride : null) ?? (thinkingLevel switch
        {
            ThinkingLevel.Off => InstantSampling,
            ThinkingLevel.Code => CodeSampling,
            _ => ThinkingSampling,
        });
        foreach (var (settingName, settingValue) in sampling)
        {
            requestBody[settingName] = settingValue;
        }

        foreach (var (settingName, settingValue) in samplingAdjustments ?? new Dictionary<string, double>())
        {
            requestBody[settingName] = settingValue;
        }

        if (thinkingLevel == ThinkingLevel.Off)
        {
            requestBody["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false };
        }
        else
        {
            var thinkingBudget = thinkingLevel switch
            {
                ThinkingLevel.Light => LightThinkingBudget,
                ThinkingLevel.Code => CodeThinkingBudget,
                _ => FullThinkingBudget,
            };
            // The THINK level's effort, for models with effort levels; the budget below still caps the length either way.
            if (thinkingEffortSettings.ForLevel(thinkingLevel) is { } reasoningEffort)
            {
                requestBody["reasoning_effort"] = reasoningEffort;
                requestBody["chat_template_kwargs"] = new JsonObject { ["reasoning_effort"] = reasoningEffort };
            }

            if (endpoint is null && engineManager.ThinkingStyle == ThinkingStyles.RustingStrata)
            {
                // RustingStrata ends the thinking block itself once thinking_budget tokens are used; it has no budget message.
                requestBody["thinking_budget"] = thinkingBudget;
            }
            else
            {
                requestBody["reasoning_budget_tokens"] = thinkingBudget;
                requestBody["reasoning_budget_message"] = ThinkingBudgetMessage;
            }
        }
        if (ReasoningReplay.Enabled)
        {
            // Qwen4's template drops thinking from earlier turns unless told to keep it (see ReasoningReplay).
            var templateArguments = requestBody["chat_template_kwargs"] as JsonObject ?? new JsonObject();
            templateArguments["preserve_thinking"] = true;
            requestBody["chat_template_kwargs"] = templateArguments;
        }

        // While the prompt is read nothing streams, so the chat page would only say "waiting…". Both engines can tell
        // how far along they are: llama-server in the stream itself (return_progress), RustingStrata in its log.
        var emitEvent = ToolContext.EmitEvent;
        var isStrata = endpoint is null && engineManager.IsStrata;
        // Closure B's background work has no chat stream, but its activity line wants the same progress (onPromptProgress).
        if ((emitEvent is not null || onPromptProgress is not null) && !isStrata)
        {
            requestBody["return_progress"] = true;
        }

        using var progressStop = new CancellationTokenSource();
        var strataProgressTask = emitEvent is not null && isStrata && engineManager.CurrentEngine is { } strataEngine
            ? ReportStrataProgressAsync(strataEngine.LogPath, emitEvent, progressStop.Token)
            : Task.CompletedTask;

        var requestText = requestBody.ToJsonString();
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var stopwatch = Stopwatch.StartNew();
                using var request = new HttpRequestMessage(HttpMethod.Post, (endpoint?.BaseUrl ?? engineManager.BaseUrl) + "/chat/completions")
                {
                    Content = new StringContent(requestText, Encoding.UTF8, "application/json"),
                };
                // llama-server always ends a stream with a finish reason and [DONE]; RustingStrata isn't held to that.
                var streamState = new StreamState { RequireProperEnd = endpoint is not null || !isStrata };
                try
                {
                    return await ReadCompletionAsync(request, stopwatch, onDelta, emitEvent, progressStop, endpoint?.Name, streamState, cancellationToken, onPromptProgress);
                }
                catch (Exception exception) when (endpoint is null && !cancellationToken.IsCancellationRequested && LooksLikeModelCrash(exception))
                {
                    // The laptop's model went away under the request (the 22:02 kind: the process died mid-prompt). The status
                    // check reloads it by itself; wait for that, then send the same request again, unless it had already
                    // started streaming (the caller has shown part of it and has to undo that first).
                    logger.LogWarning("The model stopped answering mid-request ({Message}); waiting for it to load again", exception.Message);
                    if (emitEvent is not null)
                    {
                        await EmitSafelyAsync(emitEvent, "the model crashed · waiting for it to load again…");
                    }

                    await WaitForModelAsync(cancellationToken, exception);
                    // A caller whose onDelta only watches (titles, memories, summaries) can just be fed the reply again from the start.
                    if (streamState.DeliveredAnything && !restartFromScratchOnCrash)
                    {
                        throw new ModelRestartedException($"the model crashed mid-reply and loaded again ({exception.Message})");
                    }

                    if (attempt >= MaximumCrashRetries)
                    {
                        throw new ModelUnavailableException($"the model crashed {attempt + 1} times on this request: {exception.Message}", exception);
                    }

                    logger.LogInformation("The model is back; sending the request again (attempt {Attempt})", attempt + 2);
                }
            }
        }
        finally
        {
            await progressStop.CancelAsync();
            await strataProgressTask;
        }
    }

    /// <summary>
    /// How far a stream got, so a crash can tell whether the caller has already shown part of the reply.
    /// </summary>
    private sealed class StreamState
    {
        public bool DeliveredAnything { get; set; }

        public bool RequireProperEnd { get; init; }
    }

    /// <summary>
    /// The stream ended before llama-server said it was done: the connection dropped, usually because the model's process died.
    /// </summary>
    private sealed class StreamCutOffException(string message) : IOException(message);

    /// <summary>
    /// Whether a failed request looks like the model going away rather than a bad request: the connection broke or the stream
    /// was cut off, or the server failed while the model isn't online. A too-long prompt (400, model online) isn't a crash.
    /// </summary>
    private bool LooksLikeModelCrash(Exception exception)
    {
        if (exception is HttpRequestException or IOException)
        {
            return true;
        }

        if (exception is InvalidOperationException && exception.Message.StartsWith("Model server returned", StringComparison.Ordinal))
        {
            var modelOnline = ReadModelState?.Invoke() == ModelStates.Online;
            var serverError = exception.Message.StartsWith("Model server returned 5", StringComparison.Ordinal);
            var connectionText = exception.Message.Contains("connection", StringComparison.OrdinalIgnoreCase) || exception.Message.Contains("not loaded", StringComparison.OrdinalIgnoreCase) || exception.Message.Contains("unavailable", StringComparison.OrdinalIgnoreCase);
            return !modelOnline || serverError || connectionText;
        }

        return false;
    }

    /// <summary>
    /// Waits until the laptop's model is online again (the status check reloads it), up to CrashWaitTime.
    /// Throws ModelUnavailableException if it doesn't come back or its reload failed.
    /// </summary>
    public async Task WaitForModelAsync(CancellationToken cancellationToken, Exception? cause = null)
    {
        if (ReadModelState is null)
        {
            throw new ModelUnavailableException("the model stopped answering", cause);
        }

        // The status check polls every 5 s: give it time to notice the model is gone, so "online" below is the reloaded one.
        await Task.Delay(TimeSpan.FromSeconds(6), cancellationToken);
        var waitStopwatch = Stopwatch.StartNew();
        var onlineChecks = 0;
        while (waitStopwatch.Elapsed < CrashWaitTime)
        {
            if (IsAutoLoadPaused?.Invoke() == true)
            {
                throw new ModelUnavailableException("the model is unloaded and won't load by itself (its reload failed, or it was unloaded on purpose) · press LOAD on the home page", cause);
            }

            // Two online readings in a row, so a status that hasn't caught up yet isn't taken for the reload.
            onlineChecks = ReadModelState() == ModelStates.Online ? onlineChecks + 1 : 0;
            if (onlineChecks >= 2)
            {
                logger.LogInformation("The model is online again after {Seconds:0} s", waitStopwatch.Elapsed.TotalSeconds + 6);
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
        }

        throw new ModelUnavailableException($"the model crashed and wasn't back within {CrashWaitTime.TotalMinutes:0} min", cause);
    }

    private async Task<JsonObject> ReadCompletionAsync(HttpRequestMessage request, Stopwatch stopwatch, Func<string, string, Task<bool>> onDelta, Func<ChatEvent, Task>? emitEvent, CancellationTokenSource progressStop, string? endpointName, StreamState streamState, CancellationToken cancellationToken, Action<string>? onPromptProgress = null)
    {
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var errorText = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"Model server returned {(int)response.StatusCode}: {errorText}");
        }

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(responseStream);

        var contentBuilder = new StringBuilder();
        var reasoningBuilder = new StringBuilder();
        var toolCallParts = new SortedDictionary<int, ToolCallParts>();
        JsonNode? usage = null;
        JsonNode? timings = null;
        double? firstTokenSeconds = null;
        var keepReading = true;
        var sawDone = false;
        var sawFinishReason = false;

        while (keepReading && await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var payload = line["data:".Length..].Trim();
            if (payload == "[DONE]")
            {
                sawDone = true;
                break;
            }

            var chunk = JsonNode.Parse(payload);
            if (chunk?["error"] is { } streamError)
            {
                throw new InvalidOperationException($"Model server returned an error mid-stream: {streamError.ToJsonString()}");
            }

            usage = chunk?["usage"] ?? usage;
            timings = chunk?["timings"] ?? timings;
            if (chunk?["prompt_progress"] is JsonObject promptProgress && firstTokenSeconds is null)
            {
                var progressText = DescribeLlamaProgress(promptProgress);
                onPromptProgress?.Invoke(progressText);
                if (emitEvent is not null)
                {
                    await EmitSafelyAsync(emitEvent, progressText);
                }
            }

            var choices = chunk?["choices"] as JsonArray;
            sawFinishReason |= choices is { Count: > 0 } && choices[0]?["finish_reason"] is JsonValue;
            var delta = choices is { Count: > 0 } ? choices[0]?["delta"] : null;
            if (delta is null)
            {
                continue;
            }

            var reasoningText = GetString(delta["reasoning_content"]) ?? GetString(delta["reasoning"]);
            var contentText = GetString(delta["content"]);
            var toolCallDeltas = delta["tool_calls"] as JsonArray;
            // llama-server puts an empty {"role":"assistant","content":null} delta in every prompt_progress chunk.
            // Only a delta that carries text or a tool call means the model has started writing.
            if (string.IsNullOrEmpty(reasoningText) && string.IsNullOrEmpty(contentText) && toolCallDeltas is null)
            {
                continue;
            }

            if (firstTokenSeconds is null)
            {
                firstTokenSeconds = stopwatch.Elapsed.TotalSeconds;
                // The model is writing now: the page's thinking/writing status takes over from the prompt progress.
                await progressStop.CancelAsync();
            }

            if (!string.IsNullOrEmpty(reasoningText))
            {
                reasoningBuilder.Append(reasoningText);
                streamState.DeliveredAnything = true;
                keepReading = await onDelta(ReasoningDelta, reasoningText);
            }

            if (keepReading && !string.IsNullOrEmpty(contentText))
            {
                contentBuilder.Append(contentText);
                streamState.DeliveredAnything = true;
                keepReading = await onDelta(ContentDelta, contentText);
            }

            if (toolCallDeltas is not null)
            {
                AccumulateToolCalls(toolCallParts, toolCallDeltas);
            }
        }

        // A stream that just ends, without [DONE] or a finish reason and without us stopping it, was cut off: taking it as the
        // whole reply would hand the caller half an answer (or a half-written tool call) as if it were finished.
        if (streamState.RequireProperEnd && keepReading && !sawDone && !sawFinishReason)
        {
            throw new StreamCutOffException("the reply stream ended before the model finished (connection dropped)");
        }

        logger.LogInformation(
            "Completion{OnEngine} in {Seconds:F1} s (first token {FirstTokenSeconds:F1} s): {PromptTokens} prompt tokens ({CachedTokens} cached), {CompletionTokens} generated{StoppedNote}",
            endpointName is null ? "" : " on " + endpointName,
            stopwatch.Elapsed.TotalSeconds,
            firstTokenSeconds,
            usage?["prompt_tokens"],
            usage?["prompt_tokens_details"]?["cached_tokens"],
            usage?["completion_tokens"],
            keepReading ? "" : ", stopped early");

        // haven's speed isn't the laptop's: only the laptop engine's replies update the dashboard's tok/s.
        var tokensPerSecond = RecordSpeed(usage, timings, stopwatch.Elapsed.TotalSeconds, firstTokenSeconds, updateDashboard: endpointName is null);

        var message = BuildMessage(contentBuilder, reasoningBuilder, toolCallParts);
        message["rhodes_prompt_tokens"] = usage?["prompt_tokens"]?.DeepClone();
        message["rhodes_completion_tokens"] = usage?["completion_tokens"]?.DeepClone();
        message["rhodes_cached_tokens"] = usage?["prompt_tokens_details"]?["cached_tokens"]?.DeepClone();
        message["rhodes_tokens_per_second"] = tokensPerSecond;
        return message;
    }

    /// <summary>
    /// llama-server's prompt_progress: total prompt tokens, how many came from the cache, how many are done so far.
    /// </summary>
    private static string DescribeLlamaProgress(JsonObject promptProgress)
    {
        var totalTokens = GetDouble(promptProgress["total"]) ?? 0;
        var cachedTokens = GetDouble(promptProgress["cache"]) ?? 0;
        var processedTokens = GetDouble(promptProgress["processed"]) ?? 0;
        var elapsedMilliseconds = GetDouble(promptProgress["time_ms"]) ?? 0;
        var newTokens = Math.Max(0, totalTokens - cachedTokens);
        var doneTokens = Math.Clamp(processedTokens - cachedTokens, 0, newTokens);
        var speedText = elapsedMilliseconds > 0 && doneTokens > 0 ? $" at {doneTokens / (elapsedMilliseconds / 1000):0} tok/s" : "";
        var cachedText = cachedTokens > 0 ? $" ({cachedTokens:N0} cached)" : "";
        return $"reading the prompt · {doneTokens:N0} / {newTokens:N0} tok{speedText}{cachedText}";
    }

    /// <summary>
    /// Follows RustingStrata's log until the first token: its prefill lines say how much of the prompt it has read.
    /// Only lines written after the request started count, so the end of the previous request isn't mistaken for this one.
    /// </summary>
    private static async Task ReportStrataProgressAsync(string logPath, Func<ChatEvent, Task> emitEvent, CancellationToken stopToken)
    {
        var startingLine = EngineManager.ReadLastLogLine(logPath);
        string? reportedLine = null;
        try
        {
            while (!stopToken.IsCancellationRequested)
            {
                await Task.Delay(StrataProgressInterval, stopToken);
                var lastLine = EngineManager.ReadLastLogLine(logPath);
                if (lastLine is null || lastLine == startingLine || lastLine == reportedLine)
                {
                    continue;
                }

                reportedLine = lastLine;
                if (StrataPrefillPattern.Match(lastLine) is { Success: true } prefillMatch)
                {
                    var tokensRead = long.Parse(prefillMatch.Groups[2].Value);
                    var tokensPerSecond = double.Parse(prefillMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                    await EmitSafelyAsync(emitEvent, $"reading the prompt · {tokensRead:N0} tok at {tokensPerSecond:0} tok/s");
                }
                else if (StrataDecodePattern.IsMatch(lastLine))
                {
                    // Writing before this request's first token: RustingStrata is still answering an earlier request
                    // (a side request like the answer check or titling), and this one waits its turn.
                    await EmitSafelyAsync(emitEvent, "waiting for the model · it's finishing another request");
                }
                else if (lastLine.Contains("request:", StringComparison.Ordinal))
                {
                    await EmitSafelyAsync(emitEvent, "the model took the request · reading the prompt…");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The first token arrived or the request ended.
        }
    }

    private static async Task EmitSafelyAsync(Func<ChatEvent, Task> emitEvent, string statusText)
    {
        try
        {
            await emitEvent(new ChatEvent("status", statusText));
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The page went away; the turn goes on without it.
        }
    }

    /// <summary>
    /// Uses llama-server's own measurement when it sends one; otherwise generated tokens over the time after the first token.
    /// Returns this request's speed, or null if it generated too little to measure.
    /// </summary>
    private double? RecordSpeed(JsonNode? usage, JsonNode? timings, double totalSeconds, double? firstTokenSeconds, bool updateDashboard)
    {
        var completionTokens = GetDouble(usage?["completion_tokens"]);
        if (completionTokens is null || completionTokens < MinimumTokensForSpeed)
        {
            return null;
        }

        var generationSeconds = totalSeconds - (firstTokenSeconds ?? 0);
        var measuredSpeed = GetDouble(timings?["predicted_per_second"]);
        var tokensPerSecond = measuredSpeed ?? (generationSeconds > 0 ? completionTokens / generationSeconds : null);
        if (updateDashboard)
        {
            LastTokensPerSecond = tokensPerSecond ?? LastTokensPerSecond;
        }

        return tokensPerSecond;
    }

    private static double? GetDouble(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;
    }

    /// <summary>
    /// Tool calls arrive in pieces: the name once, the arguments a few characters at a time, keyed by index.
    /// </summary>
    private static void AccumulateToolCalls(SortedDictionary<int, ToolCallParts> toolCallParts, JsonArray toolCallDeltas)
    {
        foreach (var toolCallDelta in toolCallDeltas)
        {
            var index = toolCallDelta?["index"]?.GetValue<int>() ?? toolCallParts.Count;
            if (!toolCallParts.TryGetValue(index, out var parts))
            {
                parts = new ToolCallParts();
                toolCallParts[index] = parts;
            }

            parts.Id ??= GetString(toolCallDelta?["id"]);
            parts.Name.Append(GetString(toolCallDelta?["function"]?["name"]));
            parts.Arguments.Append(GetString(toolCallDelta?["function"]?["arguments"]));
        }
    }

    private static JsonObject BuildMessage(StringBuilder contentBuilder, StringBuilder reasoningBuilder, SortedDictionary<int, ToolCallParts> toolCallParts)
    {
        var message = new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = contentBuilder.ToString(),
            ["reasoning_content"] = reasoningBuilder.ToString(),
        };

        if (toolCallParts.Count > 0)
        {
            var toolCalls = new JsonArray();
            foreach (var (index, parts) in toolCallParts)
            {
                toolCalls.Add(new JsonObject
                {
                    ["id"] = parts.Id ?? $"call_{index}",
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = parts.Name.ToString(),
                        ["arguments"] = parts.Arguments.ToString(),
                    },
                });
            }

            message["tool_calls"] = toolCalls;
        }

        return message;
    }

    private static string? GetString(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    private sealed class ToolCallParts
    {
        public string? Id { get; set; }

        public StringBuilder Name { get; } = new();

        public StringBuilder Arguments { get; } = new();
    }
}
