﻿using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Rhodes.Core.Chat;

/// <summary>
/// The chat turns that are running right now, by chat id. A turn keeps going when its page closes or navigates away;
/// only the Stop button (POST /chats/{id}/stop) or the core shutting down cancels it.
/// Each turn keeps a log of its events, so a page that opens the chat mid-turn (a reload, or a turn ShapBot started)
/// can replay it and then follow along live (GET /chats/{id}/turn/stream).
/// </summary>
public sealed class RunningTurns
{
    private readonly ConcurrentDictionary<string, RunningTurn> turns = new();

    /// <summary>
    /// Registers a turn for the chat. Dispose the result when the turn ends; its Token is what the turn should run on.
    /// </summary>
    public RunningTurn Begin(string conversationId, CancellationToken shutdownToken)
    {
        var runningTurn = new RunningTurn(this, conversationId, CancellationTokenSource.CreateLinkedTokenSource(shutdownToken));
        turns[conversationId] = runningTurn;
        return runningTurn;
    }

    /// <summary>
    /// Stops the chat's running turn. Returns false when nothing was running.
    /// </summary>
    public bool Stop(string conversationId)
    {
        return turns.TryGetValue(conversationId, out var runningTurn) && runningTurn.Cancel();
    }

    public bool IsRunning(string conversationId)
    {
        return turns.ContainsKey(conversationId);
    }

    /// <summary>
    /// The chat's running turn, to watch, or null.
    /// </summary>
    public RunningTurn? Find(string conversationId)
    {
        return turns.TryGetValue(conversationId, out var runningTurn) ? runningTurn : null;
    }

    private void End(string conversationId, RunningTurn runningTurn)
    {
        // Only remove our own entry: a newer turn of the same chat may already have replaced it.
        turns.TryRemove(new KeyValuePair<string, RunningTurn>(conversationId, runningTurn));
    }

    public sealed class RunningTurn : IDisposable
    {
        /// <summary>
        /// A safety cap on the log; text deltas are merged, so a normal turn stays far below it.
        /// </summary>
        private const int MaximumLoggedEvents = 20000;

        private readonly RunningTurns runningTurns;
        private readonly string conversationId;
        private readonly CancellationTokenSource turnCancellation;
        private readonly List<JsonObject> loggedEvents = [];
        private readonly object logLock = new();
        private TaskCompletionSource newEventSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool ended;

        public RunningTurn(RunningTurns runningTurns, string conversationId, CancellationTokenSource turnCancellation)
        {
            this.runningTurns = runningTurns;
            this.conversationId = conversationId;
            this.turnCancellation = turnCancellation;
        }

        public CancellationToken Token => turnCancellation.Token;

        /// <summary>
        /// Where the turn's message (Shapto's) sits in the chat, once the turn has got that far; null before then
        /// (while a regenerate takes the old reply out, or compaction runs).
        /// </summary>
        public int? StartIndex { get; set; }

        /// <summary>
        /// Adds an event to the log. Consecutive text deltas of the same kind are merged into one event.
        /// </summary>
        public void Record(JsonObject chatEvent)
        {
            lock (logLock)
            {
                var lastEvent = loggedEvents.Count > 0 ? loggedEvents[^1] : null;
                var isTextDelta = IsTextEvent(chatEvent);
                if (isTextDelta && lastEvent is not null && IsTextEvent(lastEvent) && lastEvent["type"]?.GetValue<string>() == chatEvent["type"]?.GetValue<string>())
                {
                    lastEvent["text"] = (lastEvent["text"]?.GetValue<string>() ?? "") + (chatEvent["text"]?.GetValue<string>() ?? "");
                }
                else if (loggedEvents.Count < MaximumLoggedEvents)
                {
                    loggedEvents.Add(isTextDelta ? (JsonObject)chatEvent.DeepClone() : chatEvent);
                }

                newEventSignal.TrySetResult();
                newEventSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        /// <summary>
        /// What a watcher hasn't had yet: the events from position on, preceded by the new end of the last event it got
        /// when that was a text event that has grown since (deltas are merged into it). Also whether the turn has ended,
        /// and a task that completes when something new is logged.
        /// </summary>
        /// <param name="position">How many events the watcher has had.</param>
        /// <param name="lastTextLength">How much of the last one's text it had.</param>
        public (IReadOnlyList<string> Events, int NextPosition, int NextLastTextLength, bool Ended, Task NewEvent) ReadFrom(int position, int lastTextLength)
        {
            lock (logLock)
            {
                var events = new List<string>();
                if (position > 0 && position <= loggedEvents.Count && TextLength(loggedEvents[position - 1]) is { } grownLength && grownLength > lastTextLength)
                {
                    var grownEvent = loggedEvents[position - 1];
                    events.Add(new JsonObject { ["type"] = grownEvent["type"]!.GetValue<string>(), ["text"] = grownEvent["text"]!.GetValue<string>()[lastTextLength..] }.ToJsonString());
                }

                for (var eventIndex = position; eventIndex < loggedEvents.Count; eventIndex++)
                {
                    events.Add(loggedEvents[eventIndex].ToJsonString());
                }

                var nextLastTextLength = loggedEvents.Count > 0 ? TextLength(loggedEvents[^1]) ?? 0 : 0;
                return (events, loggedEvents.Count, nextLastTextLength, ended, newEventSignal.Task);
            }
        }

        private static int? TextLength(JsonObject loggedEvent) => IsTextEvent(loggedEvent) ? loggedEvent["text"]?.GetValue<string>().Length ?? 0 : null;

        /// <summary>
        /// A plain piece of her reply or thinking: type content or reasoning, and nothing else but its text.
        /// </summary>
        private static bool IsTextEvent(JsonObject chatEvent)
        {
            return chatEvent["type"]?.GetValue<string>() is "content" or "reasoning" && chatEvent.All(property => property.Key is "type" or "text" || property.Value is null);
        }

        public bool Cancel()
        {
            try
            {
                turnCancellation.Cancel();
                return true;
            }
            catch (ObjectDisposedException)
            {
                // The turn finished between the lookup and the cancel.
                return false;
            }
        }

        public void Dispose()
        {
            runningTurns.End(conversationId, this);
            lock (logLock)
            {
                ended = true;
                newEventSignal.TrySetResult();
            }

            turnCancellation.Dispose();
        }
    }
}
