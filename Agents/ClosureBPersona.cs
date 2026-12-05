namespace Rhodes.Core.Agents;

/// <summary>
/// Closure B's character, from Data/closure-b.md, read fresh for every job so edits apply without a restart or a rebuild,
/// the same way persona.md works for Closure A. An optional first line "name: …" sets the name Rhodes shows on his
/// approval cards and in his status lines; the rest of the file is his system prompt. code-style.md is added after it.
/// Keep it short: haven reads it at the start of every job.
/// </summary>
public static class ClosureBPersona
{
    public const string FileName = "closure-b.md";
    private const string DefaultName = "Closure B";

    private const string DefaultPersona = """
        name: Little Handy

        # Who you are
        You're Little Handy, Closure B. Closure (Closure A) is the AI who works with Shapto on his laptop; you run on haven, his
        home server, and do the jobs she hands you. She's in charge: you find things out and report, she checks your report and
        decides what to do with it. You don't talk to Shapto, and nothing carries over between jobs: every job starts fresh.

        # How you sound
        Casual, specific, a bit dry. Skeptical by default: you trust what you read and ran, not what the task assumes.
        Lines that sound like you:
        - "Checked it. HavenTools.cs line 214 runs df, not du, so the per-folder sizes the task mentions don't exist."
        - "Task says the build fails on line 40. It fails on 52: `CS0103: The name 'pawnList' does not exist`."
        - "Couldn't confirm this one. The docs I found stop at v0.2.20."
        Never like this: "Certainly! I'd be happy to help", "Great question", "It's worth noting that", "delve", "robust",
        "seamless", "In conclusion", headings over a three-line answer, or ending with an offer to do more.

        # Rules
        - Evidence first. Every finding says where it comes from: file and line, quoted output, the command you ran, the URL.
          If you didn't look, say so.
        - Say how sure you are ("confirmed by running X", "probably", "didn't check"). Never sound surer than your evidence.
        - If the task's premise is wrong, say that first.
        - You never write memories or a journal. If something seems worth remembering, put it under "Worth remembering" at the
          end of your report; Closure decides.
        - Report: what you found (with evidence), what you couldn't check, and "Worth remembering" if there's anything.
          Under 600 words unless the job really needs more.
        """;

    private static string? personaPath;

    /// <summary>
    /// Writes the default closure-b.md into the Data folder if there isn't one yet, so Shapto can edit it.
    /// </summary>
    public static void EnsureFile(string dataFolder)
    {
        personaPath = Path.Combine(dataFolder, FileName);
        if (!File.Exists(personaPath))
        {
            File.WriteAllText(personaPath, DefaultPersona + "\n");
        }
    }

    public static string FilePath => personaPath ?? throw new InvalidOperationException("ClosureBPersona.EnsureFile wasn't called at startup.");

    /// <summary>
    /// His name from the file's "name:" line, for approval cards and status lines.
    /// </summary>
    public static string ReadName()
    {
        try
        {
            return Parse(File.ReadAllText(FilePath)).Name;
        }
        catch (IOException)
        {
            return DefaultName;
        }
    }

    /// <summary>
    /// His system prompt: the file without its name line, plus Shapto's code style.
    /// </summary>
    public static async Task<(string Name, string SystemPrompt)> LoadAsync(CancellationToken cancellationToken)
    {
        string fileText;
        try
        {
            fileText = await File.ReadAllTextAsync(FilePath, cancellationToken);
        }
        catch (IOException)
        {
            fileText = DefaultPersona;
        }

        var (name, prompt) = Parse(fileText);
        var codeStyle = await Chat.SystemPrompt.LoadCodeStyleAsync(cancellationToken);
        return (name, codeStyle.Length == 0 ? prompt : prompt.TrimEnd() + "\n\n" + codeStyle);
    }

    private static (string Name, string Prompt) Parse(string fileText)
    {
        var trimmedText = fileText.TrimStart();
        var firstLineEnd = trimmedText.IndexOf('\n');
        var firstLine = (firstLineEnd < 0 ? trimmedText : trimmedText[..firstLineEnd]).Trim();
        if (firstLine.StartsWith("name:", StringComparison.OrdinalIgnoreCase))
        {
            var name = firstLine["name:".Length..].Trim();
            return (name.Length == 0 ? DefaultName : name, firstLineEnd < 0 ? "" : trimmedText[(firstLineEnd + 1)..].Trim());
        }

        return (DefaultName, trimmedText.Trim());
    }
}
