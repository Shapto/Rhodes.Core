using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Rhodes.Core.Tools;
namespace Rhodes.Core.ArtifactPages
{
    /// <summary>
    /// [[rhodes-artifact:id|version|title]] in a tool result: the chat page shows a card that opens that version.
    /// </summary>
    public static partial class ArtifactMarkers
    {
        public static string Artifact(ArtifactRecord artifactRecord) =>
            $"[[rhodes-artifact:{artifactRecord.Id}|{artifactRecord.LatestVersion.ToString(CultureInfo.InvariantCulture)}|{artifactRecord.Title}]]";

        public static IReadOnlyList<(string Id, int Version, string Title)> Take(string toolResult)
        {
            return ArtifactPattern().Matches(toolResult)
                .Select(match => (match.Groups[1].Value, int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), match.Groups[3].Value))
                .ToList();
        }

        [GeneratedRegex(@"\[\[rhodes-artifact:([a-f0-9]{12})\|(\d+)\|([^|\]]+)\]\]")]
        private static partial Regex ArtifactPattern();
    }

    /// <summary>
    /// Shared checks for the artifact tools.
    /// </summary>
    internal static class ArtifactToolHelpers
    {
        public static void CheckSize(string content)
        {
            var contentBytes = Encoding.UTF8.GetByteCount(content);
            if (contentBytes > ArtifactStore.MaximumBytes)
            {
                throw new ToolArgumentException($"That's {contentBytes / 1024:N0} KB; an artifact can be at most {ArtifactStore.MaximumBytes / 1024 / 1024} MB. Make it smaller (load big libraries from a CDN instead of pasting them in).");
            }
        }

        public static ArtifactRecord FindOrExplain(ArtifactStore artifactStore, string artifactId)
        {
            return artifactStore.Find(artifactId.Trim())
                ?? throw new ToolArgumentException($"There's no artifact \"{artifactId}\". Call read_artifact without an id to list them, then use the 12-character id it shows.");
        }

        public static string DescribeSize(long bytes) => bytes < 1024 ? bytes + " B" : (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";

        /// <summary>
        /// The changed lines and a few around them, numbered, so she can see where her edit landed.
        /// </summary>
        public static string DescribeChangedLines(string text, int changeStartIndex, int newTextLength)
        {
            const int ContextLines = 3;
            var lines = text.Replace("\r\n", "\n").Split('\n');
            var firstChangedLine = text[..changeStartIndex].Count(character => character == '\n');
            var lastChangedLine = firstChangedLine + text.Substring(changeStartIndex, newTextLength).Count(character => character == '\n');
            var firstShownLine = Math.Max(0, firstChangedLine - ContextLines);
            var lastShownLine = Math.Min(lines.Length - 1, lastChangedLine + ContextLines);
            return Documents.DocumentStore.NumberLines(firstShownLine + 1, lines[firstShownLine..(lastShownLine + 1)]);
        }
    }

    /// <summary>
    /// Makes a new artifact: a self-contained HTML page (or SVG picture) that Shapto opens from a card in the chat.
    /// </summary>
    public sealed class CreateArtifactTool : ICoreTool
    {
        private readonly ArtifactStore artifactStore;

        public CreateArtifactTool(ArtifactStore artifactStore)
        {
            this.artifactStore = artifactStore;
        }

        public string Name => "create_artifact";

        public string Description =>
            "Make an artifact: a self-contained HTML page (or an SVG picture) that Shapto opens and uses from a card in this chat, " +
            "like Claude's artifacts. Use it for things he'll look at or use rather than read once: an interactive tool or calculator, " +
            "a visualisation, a chart of data, a diagram, a small game, a mockup of a UI. Not for plain answers, code he'll put in a project " +
            "(use the workspace) or files he asked for (send_files). Put HTML, CSS and JavaScript in one file; libraries can be loaded from " +
            "cdnjs.cloudflare.com or cdn.jsdelivr.net. It runs sandboxed: no forms, no cookies or localStorage, and it can't call Rhodes. " +
            "To change an artifact later, use edit_artifact with its id instead of making a new one.";

        public JsonObject ParametersSchema => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["title"] = new JsonObject { ["type"] = "string", ["description"] = "A short title for the card, e.g. \"Gungnir damage calculator\"." },
                ["content"] = new JsonObject { ["type"] = "string", ["description"] = "The whole page: an HTML document (<!DOCTYPE html>…) or, for kind svg, one <svg> element." },
                ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("html", "svg"), ["description"] = "html (default) or svg." },
            },
            ["required"] = new JsonArray("title", "content"),
        };

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            var title = ToolArguments.GetRequiredString(arguments, "title");
            var content = ToolArguments.GetRequiredString(arguments, "content");
            ToolArguments.RejectHistoryPlaceholder(content, "content");
            var kind = (ToolArguments.GetOptionalString(arguments, "kind") ?? "").Trim().ToLowerInvariant();
            if (kind.Length == 0)
            {
                kind = content.TrimStart().StartsWith("<svg", StringComparison.OrdinalIgnoreCase) ? ArtifactKinds.Svg : ArtifactKinds.Html;
            }

            if (!ArtifactKinds.IsKnown(kind))
            {
                throw new ToolArgumentException("kind must be \"html\" or \"svg\".");
            }

            ArtifactToolHelpers.CheckSize(content);
            if (ToolContext.IsTestRun)
            {
                return Task.FromResult($"(Test run: nothing was saved.) Would have created the {kind} artifact \"{ArtifactStore.CleanTitle(title)}\".");
            }

            var artifactRecord = artifactStore.Create(title, kind, content, ToolContext.CurrentConversationId);
            return Task.FromResult(
                $"Created artifact {artifactRecord.Id} \"{artifactRecord.Title}\" (v1, {ArtifactToolHelpers.DescribeSize(artifactRecord.Versions[0].Bytes)}). " +
                "It shows in the chat as a card he can open; don't paste its code into your reply. " +
                $"To change it, call edit_artifact with id {artifactRecord.Id}.\n{ArtifactMarkers.Artifact(artifactRecord)}");
        }
    }

    /// <summary>
    /// Changes an artifact by replacing text in its newest version (or rewriting it whole), saving the result as a new version.
    /// </summary>
    public sealed class EditArtifactTool : ICoreTool
    {
        private readonly ArtifactStore artifactStore;

        public EditArtifactTool(ArtifactStore artifactStore)
        {
            this.artifactStore = artifactStore;
        }

        public string Name => "edit_artifact";

        public string Description =>
            "Change an artifact you made; the result is saved as a new version and shows in the chat as a new card. " +
            "Prefer old_text/new_text: old_text is copied from the artifact (read_artifact shows it with line numbers; leave those out) " +
            "and must appear only once. Several changes at once go in edits. Only rewrite it whole with content when most of it changes. " +
            "title renames it.";

        public JsonObject ParametersSchema => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["id"] = new JsonObject { ["type"] = "string", ["description"] = "The artifact's 12-character id." },
                ["old_text"] = new JsonObject { ["type"] = "string", ["description"] = "The exact text to replace; include a line or two around it so it's unique." },
                ["new_text"] = new JsonObject { ["type"] = "string", ["description"] = "What goes there instead. Empty to delete old_text." },
                ["near_line"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["description"] = "Optional: the line where old_text starts, when the same text appears more than once." },
                ["edits"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "Several replacements, applied in order, saved as one version. Use instead of old_text/new_text.",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["old_text"] = new JsonObject { ["type"] = "string" },
                            ["new_text"] = new JsonObject { ["type"] = "string" },
                        },
                        ["required"] = new JsonArray("old_text", "new_text"),
                    },
                },
                ["content"] = new JsonObject { ["type"] = "string", ["description"] = "The whole new page, replacing the old one. Only when most of it changes." },
                ["title"] = new JsonObject { ["type"] = "string", ["description"] = "Optional new title." },
            },
            ["required"] = new JsonArray("id"),
        };

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            var artifactRecord = ArtifactToolHelpers.FindOrExplain(artifactStore, ToolArguments.GetRequiredString(arguments, "id"));
            var newTitle = ToolArguments.GetOptionalString(arguments, "title");
            var currentText = artifactStore.ReadVersion(artifactRecord, artifactRecord.LatestVersion)
                ?? throw new ToolArgumentException($"Artifact {artifactRecord.Id}'s newest version is missing on disk. Rewrite it whole with content.");

            var replacements = ReadReplacements(arguments);
            var wholeContent = ToolArguments.GetOptionalString(arguments, "content");
            if (replacements.Count > 0 && wholeContent is not null)
            {
                throw new ToolArgumentException("Give either old_text/new_text (or edits) or content, not both.");
            }

            string newText;
            string note;
            string changeDescription;
            if (wholeContent is not null)
            {
                ToolArguments.RejectHistoryPlaceholder(wholeContent, "content");
                if (wholeContent.Trim().Length == 0)
                {
                    throw new ToolArgumentException("content is empty. Give the whole new page, or use old_text/new_text for a smaller change.");
                }

                newText = wholeContent;
                note = "rewritten";
                changeDescription = "Rewrote it whole.";
            }
            else if (replacements.Count > 0)
            {
                newText = currentText;
                var nearLine = replacements.Count == 1 && ToolArguments.GetOptionalString(arguments, "near_line") is not null ? ToolArguments.GetOptionalInteger(arguments, "near_line", 1, 1, int.MaxValue) : (int?)null;
                var changeDescriptions = new StringBuilder();
                var appliedCount = 0;
                foreach (var (oldText, replacementText) in replacements)
                {
                    TextMatch textMatch;
                    try
                    {
                        textMatch = TextMatcher.Find(newText, oldText, replacementText, nearLine, "artifact " + artifactRecord.Id);
                    }
                    catch (ToolArgumentException exception)
                    {
                        // TextMatcher's hints are written for edit_file; point her at the artifact tools instead.
                        var artifactMessage = exception.Message.Replace("read_file", "read_artifact", StringComparison.Ordinal).Replace("the file", "the artifact", StringComparison.Ordinal);
                        var editNote = appliedCount > 0 ? " Nothing was saved, also not the edits before this one: fix this one and send them all again." : "";
                        throw new ToolArgumentException(artifactMessage + editNote);
                    }

                    if (textMatch.AlreadyApplied)
                    {
                        changeDescriptions.Append("An edit was already made (old_text isn't there but new_text is); skipped it.\n");
                        continue;
                    }

                    newText = newText[..textMatch.Start] + textMatch.Replacement + newText[(textMatch.Start + textMatch.Length)..];
                    appliedCount++;
                    var matchNote = textMatch.Strategy == "exact" ? "" : $" (old_text matched with {textMatch.Strategy}: check the result)";
                    changeDescriptions.Append($"Changed part{matchNote}:\n").Append(ArtifactToolHelpers.DescribeChangedLines(newText, textMatch.Start, textMatch.Replacement.Length));
                }

                if (appliedCount == 0 && string.IsNullOrWhiteSpace(newTitle))
                {
                    return Task.FromResult($"Nothing changed: those edits were already made to artifact {artifactRecord.Id}. Don't repeat them.");
                }

                note = "edited";
                changeDescription = changeDescriptions.ToString().TrimEnd();
            }
            else if (!string.IsNullOrWhiteSpace(newTitle))
            {
                newText = currentText;
                note = "renamed";
                changeDescription = "Only the title changed.";
            }
            else
            {
                throw new ToolArgumentException("Nothing to change. Give old_text and new_text, edits, content, or title.");
            }

            ArtifactToolHelpers.CheckSize(newText);
            if (ToolContext.IsTestRun)
            {
                return Task.FromResult($"(Test run: nothing was saved.) Would have saved artifact {artifactRecord.Id} as v{artifactRecord.LatestVersion + 1}.\n{changeDescription}");
            }

            var updatedRecord = artifactStore.AddVersion(artifactRecord.Id, newText, note, newTitle);
            return Task.FromResult(
                $"Saved artifact {updatedRecord.Id} \"{updatedRecord.Title}\" as v{updatedRecord.LatestVersion} ({ArtifactToolHelpers.DescribeSize(updatedRecord.Versions[^1].Bytes)}); it shows in the chat as a new card.\n" +
                changeDescription + "\n" + ArtifactMarkers.Artifact(updatedRecord));
        }

        private static List<(string OldText, string NewText)> ReadReplacements(JsonElement arguments)
        {
            var replacements = new List<(string OldText, string NewText)>();
            var singleOldText = ToolArguments.GetOptionalString(arguments, "old_text");
            if (singleOldText is not null)
            {
                if (singleOldText.Length == 0)
                {
                    throw new ToolArgumentException("old_text is empty. Copy the text you want to replace from the artifact.");
                }

                replacements.Add((singleOldText, ToolArguments.GetOptionalString(arguments, "new_text") ?? ""));
            }

            if (arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("edits", out var editsElement) && editsElement.ValueKind == JsonValueKind.Array)
            {
                if (singleOldText is not null)
                {
                    throw new ToolArgumentException("Give either old_text/new_text or edits, not both.");
                }

                foreach (var editElement in editsElement.EnumerateArray())
                {
                    var editOldText = ToolArguments.GetOptionalString(editElement, "old_text");
                    if (string.IsNullOrEmpty(editOldText))
                    {
                        throw new ToolArgumentException("Every item in edits needs a non-empty old_text.");
                    }

                    replacements.Add((editOldText, ToolArguments.GetOptionalString(editElement, "new_text") ?? ""));
                }
            }

            return replacements;
        }
    }

    /// <summary>
    /// Lists her artifacts, or shows one version's text with line numbers so she can edit it.
    /// </summary>
    public sealed class ReadArtifactTool : ICoreTool
    {
        private const int MaximumListed = 20;
        private const int DefaultLineCount = 400;
        private const int MaximumLineCount = 2000;

        private readonly ArtifactStore artifactStore;

        public ReadArtifactTool(ArtifactStore artifactStore)
        {
            this.artifactStore = artifactStore;
        }

        public string Name => "read_artifact";

        public string Description =>
            "Without id: list your artifacts (this chat's first). With id: show its newest version (or the version you pick) with line numbers, " +
            "to copy old_text from before edit_artifact.";

        public JsonObject ParametersSchema => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["id"] = new JsonObject { ["type"] = "string", ["description"] = "The artifact's 12-character id. Leave out to list them." },
                ["version"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["description"] = "Which version. Default: the newest." },
                ["start_line"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["description"] = "First line to show. Default 1." },
                ["line_count"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = MaximumLineCount, ["description"] = $"How many lines. Default {DefaultLineCount}." },
            },
        };

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            var artifactId = ToolArguments.GetOptionalString(arguments, "id");
            return Task.FromResult(string.IsNullOrWhiteSpace(artifactId) ? ListArtifacts() : ShowArtifact(artifactId, arguments));
        }

        private string ListArtifacts()
        {
            var artifactRecords = artifactStore.List(MaximumListed, ToolContext.CurrentConversationId);
            if (artifactRecords.Count == 0)
            {
                return "You haven't made any artifacts yet.";
            }

            var builder = new StringBuilder("Your artifacts, newest first (this chat's first):\n");
            foreach (var artifactRecord in artifactRecords)
            {
                var chatNote = artifactRecord.ConversationId is not null && artifactRecord.ConversationId == ToolContext.CurrentConversationId ? ", this chat" : "";
                builder.Append($"- {artifactRecord.Id} \"{artifactRecord.Title}\" ({artifactRecord.Kind}, v{artifactRecord.LatestVersion}{chatNote}, changed {artifactRecord.Versions[^1].CreatedAt:yyyy-MM-dd HH:mm})\n");
            }

            return builder.ToString().TrimEnd();
        }

        private string ShowArtifact(string artifactId, JsonElement arguments)
        {
            var artifactRecord = ArtifactToolHelpers.FindOrExplain(artifactStore, artifactId);
            var versionNumber = ToolArguments.GetOptionalInteger(arguments, "version", artifactRecord.LatestVersion, 1, Math.Max(1, artifactRecord.LatestVersion));
            var versionText = artifactStore.ReadVersion(artifactRecord, versionNumber)
                ?? throw new ToolArgumentException($"Version {versionNumber} of artifact {artifactRecord.Id} isn't on disk.");

            var lines = versionText.Replace("\r\n", "\n").Split('\n');
            var startLine = ToolArguments.GetOptionalInteger(arguments, "start_line", 1, 1, Math.Max(1, lines.Length));
            var lineCount = ToolArguments.GetOptionalInteger(arguments, "line_count", DefaultLineCount, 1, MaximumLineCount);
            var lastLine = Math.Min(lines.Length, startLine + lineCount - 1);

            var builder = new StringBuilder();
            var newestNote = versionNumber == artifactRecord.LatestVersion ? "newest" : $"newest is v{artifactRecord.LatestVersion}";
            builder.AppendLine($"Artifact {artifactRecord.Id} \"{artifactRecord.Title}\" ({artifactRecord.Kind}), v{versionNumber} ({newestNote}), lines {startLine}–{lastLine} of {lines.Length:N0}:");
            builder.Append(Documents.DocumentStore.NumberLines(startLine, lines[(startLine - 1)..lastLine]));
            builder.Append(lastLine >= lines.Length ? "[End of the artifact.]" : $"[Continue with start_line {lastLine + 1}.]");
            return builder.ToString();
        }
    }
}
