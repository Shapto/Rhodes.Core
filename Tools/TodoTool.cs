using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rhodes.Core.Tools
{
    /// <summary>
    /// One item of a chat's todo list. Status is pending, in_progress or done.
    /// </summary>
    public sealed record TodoItem(string Text, string Status);

    /// <summary>
    /// Each chat's todo list, in Data/todos/{chat id}.json. The list lives outside the messages, so compaction can't fold it
    /// away: the summary gets a copy word for word (DescribeForSummary), and todo_list always returns the whole thing.
    /// Configured once at startup.
    /// </summary>
    public static class TodoLists
    {
        public static readonly IReadOnlyList<string> Statuses = ["pending", "in_progress", "done"];

        private static readonly ConcurrentDictionary<string, object> fileLocks = new();
        private static string? todosFolder;

        public static void Configure(string folder)
        {
            todosFolder = folder;
            Directory.CreateDirectory(folder);
        }

        public static IReadOnlyList<TodoItem> Read(string conversationId)
        {
            var filePath = PathFor(conversationId);
            if (filePath is null || !File.Exists(filePath))
            {
                return [];
            }

            lock (fileLocks.GetOrAdd(conversationId, _ => new object()))
            {
                try
                {
                    return JsonSerializer.Deserialize<List<TodoItem>>(File.ReadAllText(filePath), JsonSerializerOptions.Web) ?? [];
                }
                catch (JsonException)
                {
                    return [];
                }
            }
        }

        public static void Write(string conversationId, IReadOnlyList<TodoItem> items)
        {
            var filePath = PathFor(conversationId) ?? throw new InvalidOperationException("The todo lists folder isn't set up.");
            lock (fileLocks.GetOrAdd(conversationId, _ => new object()))
            {
                if (items.Count == 0)
                {
                    File.Delete(filePath);
                    return;
                }

                File.WriteAllText(filePath, JsonSerializer.Serialize(items, JsonSerializerOptions.Web));
            }
        }

        /// <summary>
        /// The list as she sees it: one line per item with a checkbox, numbered.
        /// </summary>
        public static string Describe(IReadOnlyList<TodoItem> items)
        {
            if (items.Count == 0)
            {
                return "(empty)";
            }

            var builder = new StringBuilder();
            for (var itemIndex = 0; itemIndex < items.Count; itemIndex++)
            {
                var box = items[itemIndex].Status switch
                {
                    "done" => "[x]",
                    "in_progress" => "[>]",
                    _ => "[ ]",
                };
                builder.Append(itemIndex + 1).Append(". ").Append(box).Append(' ').AppendLine(items[itemIndex].Text);
            }

            return builder.ToString().TrimEnd();
        }

        /// <summary>
        /// The block compaction appends to the summary while anything on the list is still open; "" otherwise.
        /// </summary>
        public static string DescribeForSummary(string conversationId)
        {
            var items = Read(conversationId);
            return items.All(item => item.Status == "done") ? "" : "\n\n## Your todo list (kept word for word; update it with todo_list)\n" + Describe(items);
        }

        private static string? PathFor(string conversationId)
        {
            if (todosFolder is null || conversationId.Length == 0 || conversationId.Any(character => !char.IsLetterOrDigit(character) && character is not '-' and not '_'))
            {
                return null;
            }

            return Path.Combine(todosFolder, conversationId + ".json");
        }
    }

    /// <summary>
    /// Her plan for a long task as a checklist she keeps up to date. Writing the list replaces it; leaving todos out reads it.
    /// Every call returns the whole list, so the current plan is always in the newest tool result. Chats only.
    /// After hermes-agent's todo tool (MIT).
    /// </summary>
    public sealed class TodoTool : ICoreTool
    {
        private const int MaximumItems = 30;
        private const int MaximumItemCharacters = 300;

        public string Name => "todo_list";

        public string Description =>
            "Your checklist for a task with several steps (more than 3), kept outside the chat so it survives compaction. " +
            "Pass todos to replace the whole list (mark one in_progress while you work on it, done when it's finished and checked); " +
            "leave todos out to read it. Write it at the start of a long task and update it as you go, so you don't lose your place.";

        public JsonObject ParametersSchema => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["todos"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "The whole list, in order. An empty array clears it.",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["text"] = new JsonObject { ["type"] = "string" },
                            ["status"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("pending", "in_progress", "done") },
                        },
                        ["required"] = new JsonArray("text", "status"),
                    },
                },
            },
        };

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            var conversationId = ToolContext.CurrentConversationId ?? throw new ToolArgumentException("todo_list only works in a chat with Shapto.");
            if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("todos", out var todosElement) || todosElement.ValueKind == JsonValueKind.Null)
            {
                return Task.FromResult("Your todo list:\n" + TodoLists.Describe(TodoLists.Read(conversationId)));
            }

            if (todosElement.ValueKind != JsonValueKind.Array)
            {
                throw new ToolArgumentException("todos has to be an array of {\"text\", \"status\"} items.");
            }

            var items = new List<TodoItem>();
            foreach (var itemElement in todosElement.EnumerateArray())
            {
                var text = itemElement.ValueKind == JsonValueKind.Object && itemElement.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String ? textElement.GetString()!.Trim() : itemElement.ValueKind == JsonValueKind.String ? itemElement.GetString()!.Trim() : "";
                var status = itemElement.ValueKind == JsonValueKind.Object && itemElement.TryGetProperty("status", out var statusElement) && statusElement.ValueKind == JsonValueKind.String ? statusElement.GetString()!.Trim().ToLowerInvariant() : "pending";
                if (text.Length == 0)
                {
                    continue;
                }

                if (!TodoLists.Statuses.Contains(status))
                {
                    throw new ToolArgumentException($"\"{status}\" isn't a status. Use pending, in_progress or done.");
                }

                items.Add(new TodoItem(text.Length > MaximumItemCharacters ? text[..MaximumItemCharacters] : text, status));
            }

            if (items.Count > MaximumItems)
            {
                throw new ToolArgumentException($"That's {items.Count} items; keep it to {MaximumItems} or fewer (group small steps).");
            }

            TodoLists.Write(conversationId, items);
            var openCount = items.Count(item => item.Status != "done");
            var note = items.Count == 0 ? "Cleared." : openCount == 0 ? "Everything is done." : $"{openCount} open.";
            return Task.FromResult($"Saved. {note}\n" + TodoLists.Describe(items));
        }
    }
}
