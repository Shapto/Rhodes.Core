using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rhodes.Core.Chat;
using Rhodes.Core.Engines;
using Rhodes.Core.Tools;

namespace Rhodes.Core.Agents;

/// <summary>
/// Closure B's notebook for one job: Data/jobs/{id}.md. He writes findings as he goes, so partial work survives a crash
/// or a stop, A can look in with check_job, and a job that's restarted (on the laptop after a chat interrupted it) picks up from it.
/// Made per job, never registered as a normal tool.
/// </summary>
public sealed class WriteNotesTool : ICoreTool
{
    private const int MaximumNoteCharacters = 2000;
    private readonly string notesPath;

    public WriteNotesTool(string notesPath)
    {
        this.notesPath = notesPath;
    }

    public string Name => "write_notes";

    public string Description =>
        "Add a note to this job's notes file: a finding with its evidence, what you checked, what's left. Write one after every " +
        "real finding, so nothing is lost if the job stops. Closure can read them while you work.";

    public JsonObject ParametersSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["note"] = new JsonObject { ["type"] = "string", ["description"] = "A few lines, with the file/line, output or link it rests on." },
        },
        ["required"] = new JsonArray("note"),
    };

    public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var note = ToolArguments.GetRequiredString(arguments, "note").Trim();
        if (note.Length > MaximumNoteCharacters)
        {
            note = note[..MaximumNoteCharacters] + "…";
        }

        Directory.CreateDirectory(Path.GetDirectoryName(notesPath)!);
        await File.AppendAllTextAsync(notesPath, $"\n## {DateTimeOffset.Now.ToString("HH:mm", CultureInfo.InvariantCulture)}\n{note}\n", cancellationToken);
        return "Noted.";
    }
}

/// <summary>
/// B's one level of delegation: a helper with the same read-only tools and a fresh, empty context, for a big search that would
/// otherwise fill B's own. Runs on the same engine, one after the other: it keeps B's context clean, it doesn't make anything faster.
/// The helper gets no ask_helper of his own, so there are never chains.
/// </summary>
public sealed class AskHelperTool : ICoreTool
{
    private const int HelperMaximumSteps = 15;

    private readonly WorkerRunner workerRunner;
    private readonly IReadOnlyList<ICoreTool> helperTools;
    private readonly Func<EngineEndpoint?> currentEndpoint;
    private readonly bool fallBackToLaptop;

    public AskHelperTool(WorkerRunner workerRunner, IReadOnlyList<ICoreTool> helperTools, Func<EngineEndpoint?> currentEndpoint, bool fallBackToLaptop)
    {
        this.workerRunner = workerRunner;
        this.helperTools = helperTools;
        this.currentEndpoint = currentEndpoint;
        this.fallBackToLaptop = fallBackToLaptop;
    }

    public string Name => "ask_helper";

    public string Description =>
        "Hand one big, self-contained search to a helper with a fresh context (read a whole folder, a long log, many chats) and get " +
        "back a short report, so your own context stays small. He can't see your job: put every path and detail in the task. " +
        "Not faster than doing it yourself; only use it when the reading would crowd out your context.";

    public JsonObject ParametersSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["task"] = new JsonObject { ["type"] = "string", ["description"] = "What to find, where to look, and what to report back with evidence." },
        },
        ["required"] = new JsonArray("task"),
    };

    public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var task = ToolArguments.GetRequiredString(arguments, "task").Trim();
        var jobText = "You're a helper on a single search for Closure B. Read-only tools, nothing to change. " +
            "Report what you found with file paths and line numbers, quoted output or links, then what you couldn't check.\n\nTask: " + task;
        var request = new WorkerRequest(jobText, helperTools, ThinkingLevel.Light, HelperMaximumSteps, null, "helper", fallBackToLaptop);
        var result = await workerRunner.RunAsync(request, currentEndpoint(), cancellationToken);
        return $"Helper's report ({result.ToolCallCount} tool calls, {result.Seconds:0} s):\n{result.Report}";
    }
}
