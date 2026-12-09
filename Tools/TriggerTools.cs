using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rhodes.Core.Approvals;
using Rhodes.Core.Triggers;

namespace Rhodes.Core.Tools
{
    /// <summary>
    /// Lets Closure see the triggers and set up her own: a reminder at a time, a log to watch, a chore on a schedule.
    /// Triggers she makes are marked with made_by = closure in their settings; she can only change or delete those.
    /// Creating, changing and deleting are approved by Shapto, so a wake can never quietly schedule more wakes.
    /// </summary>
    public sealed class ManageTriggersTool : ICoreTool, IApprovalRequired
    {
        public const string MadeBySetting = "made_by";
        public const string MadeByClosure = "closure";

        private const string AlwaysKey = ".rhodes-triggers";
        private const int MaximumOwnTriggers = 20;
        private const int MinimumIntervalMinutes = 5;
        private const int MaximumIntervalMinutes = 10080;
        private const int MaximumPromptCharacters = 2000;

        private readonly TriggerStore triggerStore;
        private readonly Dictionary<string, ITriggerCheck> checksByKind;

        public ManageTriggersTool(TriggerStore triggerStore, IEnumerable<ITriggerCheck> triggerChecks)
        {
            this.triggerStore = triggerStore;
            checksByKind = triggerChecks.ToDictionary(triggerCheck => triggerCheck.Kind, StringComparer.Ordinal);
        }

        public string Name => "manage_triggers";

        public string Description =>
            "See and set up triggers: things that wake you, leave a card or log a line when something happens or at a time. " +
            "action kinds lists the kinds and their settings; list shows every trigger; create, update and delete work on your own triggers only " +
            "(Shapto's are his: ask him instead). For a reminder use kind \"once\" with settings {\"at\": \"2026-12-10 17:20\", \"note\": \"…\"} and action card, " +
            "or action wake with a prompt saying what to look into first. Make a trigger only when Shapto asks or clearly agrees. He approves each change.";

        public JsonObject ParametersSchema => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("kinds", "list", "create", "update", "delete") },
                ["trigger_id"] = new JsonObject { ["type"] = "integer", ["description"] = "update/delete: the id from list." },
                ["name"] = new JsonObject { ["type"] = "string", ["description"] = "create/update: a few words, e.g. \"haven crash-fix reminder\"." },
                ["kind"] = new JsonObject { ["type"] = "string", ["description"] = "create/update: one of the kinds from action kinds, e.g. \"once\", \"schedule\", \"log_watch\"." },
                ["settings"] = new JsonObject { ["type"] = "object", ["description"] = "create/update: the kind's fields by name. Left-out fields keep their default (create) or current value (update)." },
                ["trigger_action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("wake", "card", "log"), ["description"] = "What happens when it fires: wake you, a card in the brief, or only a log line. Default card." },
                ["prompt"] = new JsonObject { ["type"] = "string", ["description"] = "wake only: what you should do when woken, and what to report back." },
                ["interval_minutes"] = new JsonObject { ["type"] = "integer", ["description"] = $"How often it checks, {MinimumIntervalMinutes} to {MaximumIntervalMinutes}. Left out: the kind's default. Ignored for \"once\"." },
                ["enabled"] = new JsonObject { ["type"] = "boolean", ["description"] = "update: turn it on or off. New triggers start on." },
            },
            ["required"] = new JsonArray("action"),
        };

        public ApprovalRequest? DescribeApproval(JsonElement arguments)
        {
            try
            {
                var change = Prepare(arguments);
                return change is null ? null : new ApprovalRequest(ApprovalCategories.Write, change.Title, change.Detail, AlwaysKey, "changes to her triggers");
            }
            catch (ToolArgumentException)
            {
                return null;
            }
        }

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            var action = ToolArguments.GetRequiredString(arguments, "action").Trim().ToLowerInvariant();
            if (action == "kinds")
            {
                return Task.FromResult(DescribeKinds());
            }

            if (action == "list")
            {
                return Task.FromResult(DescribeTriggers());
            }

            var change = Prepare(arguments) ?? throw new ToolArgumentException("action must be kinds, list, create, update or delete.");
            switch (change.Action)
            {
                case "create":
                {
                    var triggerId = triggerStore.Create(change.Input!);
                    return Task.FromResult($"Created trigger {triggerId} \"{change.Input!.Name}\". It shows on the Triggers page.");
                }

                case "update":
                    return Task.FromResult(triggerStore.Update(change.TriggerId, change.Input!) ? $"Updated trigger {change.TriggerId}." : $"There's no trigger {change.TriggerId} any more.");

                default:
                    return Task.FromResult(triggerStore.Delete(change.TriggerId) ? $"Deleted trigger {change.TriggerId}." : $"There's no trigger {change.TriggerId} any more.");
            }
        }

        /// <summary>
        /// Checks the arguments of a create, update or delete and builds what would be saved. Null for kinds and list,
        /// which change nothing and need no approval.
        /// </summary>
        private TriggerChange? Prepare(JsonElement arguments)
        {
            var action = ToolArguments.GetRequiredString(arguments, "action").Trim().ToLowerInvariant();
            switch (action)
            {
                case "kinds" or "list":
                    return null;

                case "create":
                {
                    if (triggerStore.List().Count(IsHers) >= MaximumOwnTriggers)
                    {
                        throw new ToolArgumentException($"You already have {MaximumOwnTriggers} triggers. Delete ones that are done (list shows them) before making more.");
                    }

                    var input = BuildInput(arguments, null);
                    return new TriggerChange(action, 0, input, "New trigger: " + input.Name, DescribeInput(input));
                }

                case "update":
                {
                    var existing = GetOwnTrigger(arguments);
                    var input = BuildInput(arguments, existing);
                    return new TriggerChange(action, existing.Id, input, "Change trigger: " + existing.Name, DescribeInput(input));
                }

                case "delete":
                {
                    var existing = GetOwnTrigger(arguments);
                    return new TriggerChange(action, existing.Id, null, "Delete trigger: " + existing.Name, $"{existing.Kind}, {existing.Action}\n{existing.Settings.ToJsonString()}");
                }

                default:
                    throw new ToolArgumentException("action must be kinds, list, create, update or delete.");
            }
        }

        private TriggerDefinition GetOwnTrigger(JsonElement arguments)
        {
            var triggerIdText = ToolArguments.GetRequiredString(arguments, "trigger_id");
            if (!long.TryParse(triggerIdText, out var triggerId) || triggerStore.Get(triggerId) is not { } existing)
            {
                throw new ToolArgumentException($"There's no trigger \"{triggerIdText}\". Use action list to see the ids.");
            }

            if (!IsHers(existing))
            {
                throw new ToolArgumentException($"\"{existing.Name}\" is one of Shapto's triggers. Tell him what you'd change and let him do it on the Triggers page.");
            }

            return existing;
        }

        /// <summary>
        /// The trigger as it would be saved: the arguments over the current trigger (update) or the kind's defaults (create).
        /// </summary>
        private TriggerInput BuildInput(JsonElement arguments, TriggerDefinition? existing)
        {
            var name = ToolArguments.GetOptionalString(arguments, "name")?.Trim() is { Length: > 0 } newName ? newName : existing?.Name ?? throw new ToolArgumentException("Give the trigger a name.");
            var kind = ToolArguments.GetOptionalString(arguments, "kind")?.Trim() is { Length: > 0 } newKind ? newKind : existing?.Kind ?? throw new ToolArgumentException("Missing \"kind\". action kinds lists them.");
            if (!checksByKind.TryGetValue(kind, out var triggerCheck))
            {
                throw new ToolArgumentException($"Unknown kind \"{kind}\". action kinds lists them.");
            }

            var settings = BuildSettings(arguments, triggerCheck, existing is not null && existing.Kind == kind ? existing.Settings : null);
            var triggerAction = ToolArguments.GetOptionalString(arguments, "trigger_action")?.Trim().ToLowerInvariant() ?? existing?.Action ?? TriggerActions.Card;
            if (!TriggerActions.All.Contains(triggerAction))
            {
                throw new ToolArgumentException("trigger_action must be wake, card or log.");
            }

            var prompt = ToolArguments.GetOptionalString(arguments, "prompt")?.Trim() ?? existing?.Prompt ?? "";
            ToolArguments.RejectHistoryPlaceholder(prompt, "prompt");
            if (prompt.Length > MaximumPromptCharacters)
            {
                throw new ToolArgumentException($"Keep the prompt under {MaximumPromptCharacters} characters.");
            }

            if (triggerAction == TriggerActions.Wake && prompt.Length == 0)
            {
                throw new ToolArgumentException("A wake needs a prompt: what you should look into and what to report back.");
            }

            var intervalMinutes = kind == OnceCheck.OnceKind ? triggerCheck.DefaultIntervalMinutes : ToolArguments.GetOptionalInteger(arguments, "interval_minutes", existing?.IntervalMinutes ?? triggerCheck.DefaultIntervalMinutes, MinimumIntervalMinutes, MaximumIntervalMinutes);
            var enabledText = ToolArguments.GetOptionalString(arguments, "enabled");
            var enabled = enabledText is null ? existing?.Enabled ?? true : enabledText == "true";
            if (kind == OnceCheck.OnceKind)
            {
                RequireFutureTime(settings);
            }

            return new TriggerInput(name, enabled, kind, settings, intervalMinutes, existing?.CheckOnWake ?? true, triggerAction, prompt);
        }

        /// <summary>
        /// The kind's fields: given ones over current ones over defaults. Unknown names and options outside a select are refused,
        /// so a typo can't leave a trigger that silently never fires.
        /// </summary>
        private static JsonObject BuildSettings(JsonElement arguments, ITriggerCheck triggerCheck, JsonObject? currentSettings)
        {
            var settings = currentSettings?.DeepClone().AsObject() ?? new JsonObject();
            foreach (var field in triggerCheck.Fields.Where(field => !settings.ContainsKey(field.Name) && field.Default.Length > 0))
            {
                settings[field.Name] = field.Default;
            }

            if (arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("settings", out var settingsElement) && settingsElement.ValueKind == JsonValueKind.Object)
            {
                var fieldsByName = triggerCheck.Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
                foreach (var property in settingsElement.EnumerateObject())
                {
                    if (!fieldsByName.TryGetValue(property.Name, out var field))
                    {
                        throw new ToolArgumentException($"\"{triggerCheck.Kind}\" has no setting \"{property.Name}\". Its settings: {string.Join(", ", fieldsByName.Keys)}.");
                    }

                    var value = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString()! : property.Value.GetRawText();
                    if (field.Options is { Count: > 0 } options && !options.Contains(value))
                    {
                        throw new ToolArgumentException($"\"{field.Name}\" must be one of: {string.Join(", ", options)}.");
                    }

                    settings[field.Name] = value;
                }
            }

            settings[MadeBySetting] = MadeByClosure;
            return settings;
        }

        private static void RequireFutureTime(JsonObject settings)
        {
            var atText = settings["at"] is JsonValue atValue && atValue.TryGetValue<string>(out var text) ? text : "";
            if (OnceCheck.ParseTime(atText) is not { } fireAt)
            {
                throw new ToolArgumentException($"A \"once\" trigger needs settings.at as \"{OnceCheck.TimeFormat}\" in local time, e.g. \"{DateTime.Now.AddDays(1):yyyy-MM-dd} 17:20\". It's {DateTime.Now.ToString(OnceCheck.TimeFormat, CultureInfo.InvariantCulture)} now.");
            }

            if (fireAt <= DateTimeOffset.Now)
            {
                throw new ToolArgumentException($"{atText} has already passed. It's {DateTime.Now.ToString(OnceCheck.TimeFormat, CultureInfo.InvariantCulture)} now.");
            }
        }

        private static bool IsHers(TriggerDefinition trigger) => trigger.GetSetting(MadeBySetting) == MadeByClosure;

        private static string DescribeInput(TriggerInput input)
        {
            var builder = new StringBuilder();
            builder.AppendLine($"{input.Kind} → {input.Action}{(input.Kind == OnceCheck.OnceKind ? "" : $", every {input.IntervalMinutes} min")}{(input.Enabled ? "" : " (off)")}");
            builder.AppendLine(input.Settings?.ToJsonString() ?? "{}");
            if (input.Prompt is { Length: > 0 } prompt)
            {
                builder.AppendLine("Prompt: " + prompt);
            }

            return builder.ToString().TrimEnd();
        }

        private string DescribeKinds()
        {
            var builder = new StringBuilder();
            foreach (var triggerCheck in checksByKind.Values.OrderBy(triggerCheck => triggerCheck.Kind, StringComparer.Ordinal))
            {
                builder.AppendLine($"{triggerCheck.Kind}: {triggerCheck.Title}. {triggerCheck.Description} (default every {triggerCheck.DefaultIntervalMinutes} min)");
                foreach (var field in triggerCheck.Fields)
                {
                    var options = field.Options is { Count: > 0 } fieldOptions ? $" [{string.Join("|", fieldOptions)}]" : "";
                    var defaultText = field.Default.Length > 0 ? $" (default {field.Default})" : "";
                    builder.AppendLine($"  - {field.Name}{options}{defaultText}: {field.Help}");
                }
            }

            return builder.ToString().TrimEnd();
        }

        private string DescribeTriggers()
        {
            var triggers = triggerStore.List();
            if (triggers.Count == 0)
            {
                return "There are no triggers.";
            }

            var builder = new StringBuilder();
            foreach (var trigger in triggers)
            {
                var owner = IsHers(trigger) ? "yours" : "Shapto's";
                var lastText = trigger.LastText is { Length: > 0 } text ? $" — {(text.Length > 120 ? text[..120] + "…" : text)}" : "";
                builder.AppendLine($"[{trigger.Id}] {trigger.Name} ({owner}): {trigger.Kind} → {trigger.Action}, {(trigger.Enabled ? "on" : "off")}, last {trigger.LastState ?? "never checked"}{lastText}");
            }

            return builder.ToString().TrimEnd();
        }

        private sealed record TriggerChange(string Action, long TriggerId, TriggerInput? Input, string Title, string Detail);
    }
}
