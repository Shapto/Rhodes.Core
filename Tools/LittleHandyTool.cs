using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Rhodes.Core.Approvals;
using Rhodes.Core.Chat;
using Rhodes.Core.Engines;

namespace Rhodes.Core.Tools
{
    /// <summary>
    /// Little Handy: Closure B, used blocking inside Closure A's turn. She hands him one self-contained job (dig something up,
    /// give an overview, review code); he works it in his own fresh context with read-only tools and hands back a short report,
    /// so the digging never fills her chat. His character is Data/closure-b.md. For work she doesn't wait on, she uses dispatch_job.
    /// One job at a time. His steps show in her trail, and anything that needs approval asks Shapto as usual, marked as his.
    /// </summary>
    public sealed partial class LittleHandyTool : ICoreTool
    {
        private const int MaximumSteps = 20;

        private static readonly HashSet<string> HandyToolNames =
        [
            "search_memory", "search_chats", "read_chat", "search_document", "read_document", "web_search", "web_fetch", "list_files", "read_file",
            "search_knowledge", "read_knowledge", "skill_view", "decompile",
        ];

        /// <summary>
        /// The line a claim check ends with when every claim checked out, so Rhodes knows the draft can go out as it is.
        /// </summary>
        public const string AllClaimsVerifiedMarker = "ALL_CLAIMS_VERIFIED";

        private const int MaximumCheckedDraftCharacters = 12000;
        private const int MaximumLibraryLookups = 15;

        // Names too common to be worth looking up: they exist everywhere and would only crowd out the interesting ones.
        private static readonly HashSet<string> CommonCodeNames = new(StringComparer.Ordinal)
        {
            "ToString", "Equals", "GetHashCode", "GetType", "Add", "Remove", "Contains", "Count", "Length", "WriteLine", "Write", "Log", "Message", "Warning", "Error",
            "Serializable", "Obsolete", "print", "require", "pairs", "ipairs", "tostring", "tonumber",
        };

        private static readonly Dictionary<string, string> ModeInstructions = new()
        {
            ["dig"] = "Find the specific thing asked for. Quote the exact lines, messages or passages that answer it, with where they are.",
            ["overview"] = "Map it: the structure, the main parts and how they connect, where things start, anything that stands out. Read enough to be accurate, not every file.",
            ["review"] =
                "Review the code named in the task: bugs, risky spots, missing error handling, confusing parts. Check that every API, method and setting it uses really exists (search_knowledge, read_file). Point at exact files and lines. Keep real problems separate from style.\n" +
                "Count these as real problems, not style:\n" +
                "- Code that only handles the example it was tested on: compare it with everything the task asked for (every rule and case), not just the sample input and output.\n" +
                "- Parsing or formatting numbers or dates without CultureInfo.InvariantCulture (double.Parse, decimal.TryParse, ToString(\"N0\") and the like): Shapto's PC uses Lithuanian regional settings, where 1.5 is written 1,5, so such code breaks there.\n" +
                "Then go through Shapto's code style point by point, and list every abbreviated name you find (doc, d, kvp, val, dict, mv, e, ex and the like), with its line.",
            ["verify"] =
                "Check the facts in Closure's draft answer before Shapto sees it. List every factual claim in it: about Shapto's code, files, setup or plans, and about APIs, " +
                "class and method names, file paths, settings, versions and how things behave. Skip opinions, advice, jokes and style. Mark each claim:\n" +
                "- VERIFIED: shown in what she looked at this turn, or confirmed now with your tools. Say where.\n" +
                "- WRONG: your tools show otherwise. Say what is true and where you saw it.\n" +
                "- UNVERIFIED: you couldn't confirm it either way.\n" +
                "Check every claim that isn't already covered: search_knowledge first (RimWorld source and Defs, Shapto's repos, .NET docs, lore), then the other tools. " +
                "Never mark a claim VERIFIED from your own knowledge alone.\n" +
                "Code in the draft counts as claims too: check every type, method, attribute and parameter it uses, and that the call matches a real overload " +
                "(a method that exists but doesn't take those arguments is WRONG). An attribute or member that the documentation you read doesn't mention is WRONG " +
                "when the documentation shows a different way to do the same thing, otherwise UNVERIFIED. Quoted error messages and exact output are claims as well.\n" +
                "Only if every claim is VERIFIED, end your report with the line " + AllClaimsVerifiedMarker + " on its own. Otherwise don't write that word anywhere.",
        };

        private readonly IServiceProvider serviceProvider;
        private readonly Agents.WorkerRunner workerRunner;
        private readonly HelperEngine helperEngine;
        private readonly ILogger<LittleHandyTool> logger;
        private readonly SemaphoreSlim jobLock = new(1, 1);

        public LittleHandyTool(IServiceProvider serviceProvider, Agents.WorkerRunner workerRunner, HelperEngine helperEngine, ILogger<LittleHandyTool> logger)
        {
            this.serviceProvider = serviceProvider;
            this.workerRunner = workerRunner;
            this.helperEngine = helperEngine;
            this.logger = logger;
        }

        public string Name => "little_handy";

        public string Description =>
            "Hand a big, self-contained job to Little Handy, your helper. Use him instead of doing it yourself whenever a job would take you more than about 3 reads: " +
            "a whole repo or folder, a long log or document, many past chats, or a code review. He works in his own context with read-only tools and returns a short report, " +
            "so your context stays small. When Shapto asks for Little Handy, always use him. He can't see this chat: put every link, path, id and detail he needs in the task. One job at a time.";

        public JsonObject ParametersSchema => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["task"] = new JsonObject { ["type"] = "string", ["description"] = "The job, with every link, path, document id or name he needs." },
                ["mode"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray("dig", "overview", "review"),
                    ["description"] = "dig: find something specific. overview: map a codebase or topic. review: check code for problems.",
                },
            },
            ["required"] = new JsonArray("task", "mode"),
        };

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            var task = ToolArguments.GetRequiredString(arguments, "task").Trim();
            var mode = ToolArguments.GetOptionalString(arguments, "mode")?.Trim().ToLowerInvariant() ?? "dig";
            if (!ModeInstructions.TryGetValue(mode, out var modeInstruction))
            {
                throw new ToolArgumentException("\"mode\" must be dig, overview or review.");
            }

            if (!await jobLock.WaitAsync(0, cancellationToken))
            {
                return "Error: Little Handy is already on a job. Wait for his report, or do this one yourself.";
            }

            try
            {
                return await RunJobAsync(task, mode, modeInstruction, cancellationToken);
            }
            finally
            {
                jobLock.Release();
            }
        }

        /// <summary>
        /// Little Handy's assumption check, run by Rhodes (not by Closure) before a substantial answer goes out:
        /// he lists the draft's factual claims and checks the ones not already backed by what she looked at this turn.
        /// Returns his report when something is wrong or unverified, or null when everything checked out or he couldn't run.
        /// His context is thrown away afterwards, so the check costs her context nothing.
        /// </summary>
        public async Task<string?> CheckClaimsAsync(string shaptoMessage, string draftAnswer, string turnEvidence, CancellationToken cancellationToken)
        {
            if (!await jobLock.WaitAsync(0, cancellationToken))
            {
                return null;
            }

            try
            {
                var shownDraft = draftAnswer.Length > MaximumCheckedDraftCharacters ? draftAnswer[..MaximumCheckedDraftCharacters] + "\n[draft cut short]" : draftAnswer;
                var task = $"""
                    Shapto asked:
                    {shaptoMessage}

                    Closure's draft answer:
                    ---
                    {shownDraft}
                    ---

                    {turnEvidence}

                    {BuildLibraryLookups(draftAnswer)}
                    """;
                var report = await RunJobAsync(task, "verify", ModeInstructions["verify"], cancellationToken);
                if (ZeroToolCallsPattern().IsMatch(report) && IsCleanPass(report))
                {
                    // Passing a draft without looking anything up is just agreeing with her; send him back once to actually check.
                    logger.LogInformation("Little Handy passed the draft without checking anything; asking him to check");
                    report = await RunJobAsync(task, "verify", ModeInstructions["verify"] + "\nYour last attempt marked everything VERIFIED without a single tool call. That isn't a check. Look up every API, attribute and member in her code with search_knowledge before you mark anything.", cancellationToken);
                }

                logger.LogInformation("Little Handy's fact-check report:\n{Report}", report.Length > 4000 ? report[..4000] + "\n[report cut short in the log]" : report);
                if (report.StartsWith("Error", StringComparison.Ordinal))
                {
                    logger.LogWarning("Little Handy's fact check failed, so the draft goes out unchecked");
                    return null;
                }

                return IsCleanPass(report) ? null : report;
            }
            finally
            {
                jobLock.Release();
            }
        }

        /// <summary>
        /// Looks up every attribute, method and Harmony special name used in the draft's code blocks in the knowledge library,
        /// so Little Handy starts from facts instead of from her draft. A name the library doesn't contain at all, when the library
        /// has that topic's docs (Harmony, .NET, Godot, CC: Tweaked), is a strong sign she made it up.
        /// </summary>
        private string BuildLibraryLookups(string draftAnswer)
        {
            var knowledgeDatabase = serviceProvider.GetService<Knowledge.KnowledgeDatabase>();
            if (knowledgeDatabase is null)
            {
                return "";
            }

            // Names from code blocks, plus `inline code` in the prose, where made-up names hide just as often.
            var codeText = string.Join("\n", CodeFencePattern().Matches(draftAnswer).Select(match => match.Groups["code"].Value));
            var proseText = CodeFencePattern().Replace(draftAnswer, "");
            var codeNames = CodeNamePattern().Matches(codeText).Select(match => match.Groups["name"].Value);
            var inlineNames = InlineCodePattern().Matches(proseText)
                .Select(match => InlineNamePattern().Match(match.Groups["code"].Value))
                .Where(match => match.Success)
                .Select(match => match.Groups["name"].Value);
            var lookedUpNames = inlineNames
                .Concat(codeNames)
                .Where(name => name.Length > 2 && !CommonCodeNames.Contains(name))
                .Distinct(StringComparer.Ordinal)
                .Take(MaximumLibraryLookups)
                .ToList();
            if (lookedUpNames.Count == 0)
            {
                return "";
            }

            var builder = new StringBuilder("Library lookups Rhodes ran for the names in her code (\"not found\" means the exact name appears nowhere in the knowledge library):\n");
            foreach (var lookedUpName in lookedUpNames)
            {
                var searchResults = knowledgeDatabase.Search(lookedUpName, null, 10);
                var exactResult = searchResults.FirstOrDefault(result => result.Title.Contains(lookedUpName, StringComparison.Ordinal) || result.Snippet.Replace("[", "").Replace("]", "").Contains(lookedUpName, StringComparison.Ordinal));
                builder.AppendLine(exactResult is null
                    ? $"- {lookedUpName}: not found"
                    : $"- {lookedUpName}: found in {exactResult.RelativePath} lines {exactResult.StartLine}-{exactResult.EndLine} ({exactResult.Title})");
            }

            builder.Append("Treat a \"not found\" API or attribute as probably made up when the library covers that topic: mark it WRONG unless your own search finds it, and say what the documentation uses instead.");
            return builder.ToString();
        }

        /// <summary>
        /// A report passes only when its last line is the marker and it marks nothing WRONG or UNVERIFIED.
        /// Checking just for the marker let reports through that mentioned it in passing ("so I can't write ALL_CLAIMS_VERIFIED").
        /// </summary>
        private static bool IsCleanPass(string report)
        {
            var lastLine = report.Split('\n').Select(line => line.Trim().Trim('*', '`', '.', ' ')).LastOrDefault(line => line.Length > 0) ?? "";
            return lastLine == AllClaimsVerifiedMarker && !Regex.IsMatch(report, @"\b(WRONG|UNVERIFIED)\b");
        }

        /// <summary>
        /// One blocking job inside Closure A's turn, run by Closure B's loop (WorkerRunner): on haven when its engine is up and
        /// free, else on the laptop. His steps show in her trail; his approval cards appear in her stream, labelled with his name.
        /// </summary>
        private async Task<string> RunJobAsync(string task, string mode, string modeInstruction, CancellationToken cancellationToken)
        {
            var emitEvent = ToolContext.EmitEvent;
            // What he looks up doesn't count as read by her: she only sees his summary, not the memories.
            ToolContext.ReadMemoryIds = null;
            // He has his own context, so her read budget doesn't apply to him: his reads keep their fixed size.
            ToolContext.CurrentReadBudget = null;
            var readTools = serviceProvider.GetServices<ICoreTool>()
                .Where(coreTool => HandyToolNames.Contains(coreTool.Name))
                .ToList();
            var jobText = "Closure handed you this job in the middle of her chat with Shapto and is waiting for your report. " +
                "You have read-only tools and can't see her chat, only this task.\n\n" +
                $"Job ({mode}): {task}\n\n{modeInstruction}";

            // haven is shared with background jobs: if one is running there, he works on the laptop rather than wait behind it.
            var holdsHaven = await helperEngine.HavenLock.WaitAsync(0, cancellationToken);
            if (holdsHaven)
            {
                HelperEngine.HoldsHavenSlot = true;
            }

            try
            {
                var helperEndpoint = holdsHaven ? await helperEngine.GetIfAvailableAsync(cancellationToken) : null;
                if (helperEndpoint is not null)
                {
                    helperEngine.SetBusy(true, "Little Handy · " + mode);
                }

                var handyTools = readTools
                    .Append(new Agents.AskHelperTool(workerRunner, readTools, () => helperEndpoint, fallBackToLaptop: true))
                    .ToList();
                var thinkingLevel = mode is "review" or "verify" ? ThinkingLevel.Code : ThinkingLevel.Light;
                var request = new Agents.WorkerRequest(jobText, handyTools, thinkingLevel, MaximumSteps, emitEvent, "little handy", FallBackToLaptop: true);
                var result = await workerRunner.RunAsync(request, helperEndpoint, cancellationToken);
                return $"Little Handy's report ({result.ToolCallCount} tool calls, {result.Seconds:0} s{(result.Engine == "haven" ? ", on haven" : "")}):\n{result.Report}";
            }
            finally
            {
                if (holdsHaven)
                {
                    HelperEngine.HoldsHavenSlot = false;
                    helperEngine.SetBusy(true, null);
                    helperEngine.HavenLock.Release();
                }
            }
        }

        [GeneratedRegex(@"```[^\n]*\n(?<code>.*?)```", RegexOptions.Singleline)]
        private static partial Regex CodeFencePattern();

        // [Attribute], .Method( and Harmony's __special names.
        [GeneratedRegex(@"\[(?<name>[A-Z]\w+)\s*[\](,]|\.(?<name>[A-Za-z_]\w*)\s*\(|\b(?<name>__[a-z]\w*)")]
        private static partial Regex CodeNamePattern();

        [GeneratedRegex(@"(?<!`)`(?<code>[^`\n]+)`(?!`)")]
        private static partial Regex InlineCodePattern();

        // The name an inline code span starts with: [HarmonyArgument] → HarmonyArgument, RemoveAll(...) → RemoveAll, __result → __result.
        [GeneratedRegex(@"^\[?(?<name>[A-Za-z_]\w+)")]
        private static partial Regex InlineNamePattern();

        [GeneratedRegex(@"^Little Handy's report \(0 tool calls")]
        private static partial Regex ZeroToolCallsPattern();
    }
}