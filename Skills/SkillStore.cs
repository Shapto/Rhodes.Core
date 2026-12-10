using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rhodes.Core.Skills;

/// <summary>
/// One skill as the skills page and the index show it. SupportFiles are its references/, templates/ and scripts/ files.
/// </summary>
public sealed record SkillInfo(string Name, string Description, DateTimeOffset UpdatedAt, int Views, DateTimeOffset? LastViewedAt, IReadOnlyList<string> SupportFiles);

/// <summary>
/// A skill change waiting for Shapto: a new skill (create) or a new version of one (update), from the background review.
/// Source says where it came from ("review of: chat title"); ConversationId and the message range say exactly which stretch
/// (older proposals have none). Verification is the last VERIFY check; RevisedAt is set when FIX FROM CHECK rewrote it.
/// CurrentContent is filled in for the page.
/// </summary>
public sealed record SkillProposal(string Id, string Action, string Name, string Description, string Content, string Reason, string Source, DateTimeOffset CreatedAt, string? CurrentContent = null, string? ConversationId = null, int? FromIndex = null, int? ToIndex = null, SkillVerification? Verification = null, DateTimeOffset? RevisedAt = null);

/// <summary>
/// The VERIFY check of a proposal: a verdict ("looks right", "check", "wrong"), a one-line summary, the findings, the paths
/// in the skill that don't exist on this computer, and what the check could compare against (SourceNote).
/// </summary>
public sealed record SkillVerification(string Verdict, string Summary, IReadOnlyList<SkillFinding> Findings, IReadOnlyList<string> MissingPaths, string SourceNote, DateTimeOffset CheckedAt);

/// <summary>
/// One finding of a VERIFY check. Kind is supported, unsupported, risky, scope or duplicate.
/// </summary>
public sealed record SkillFinding(string Kind, string Text);

public sealed record SkillUsage(int Views, DateTimeOffset? LastViewedAt);

/// <summary>
/// Closure's skills: short how-to guides for kinds of tasks, her procedural memory (her memories are facts; skills are how
/// to do things for Shapto). Each lives in Data/skills/{name}/SKILL.md, a small frontmatter (name, description) and the
/// guide, with optional references/, templates/ and scripts/ files next to it. Archived skills move to Data/skills/.archive,
/// never deleted. Changes from the background review wait in Data/skills/.pending until Shapto accepts them on the skills
/// page; changes she makes with skill_manage in a chat are approved there on the approval card instead.
/// The layout follows hermes-agent's skills (MIT) and the agentskills.io SKILL.md format.
/// </summary>
public sealed partial class SkillStore
{
    public const int MaximumContentCharacters = 12000;
    public const int MaximumDescriptionCharacters = 200;
    public const string SkillFileName = "SKILL.md";
    private const string ArchiveFolderName = ".archive";
    private const string PendingFolderName = ".pending";
    private const string UsageFileName = ".usage.json";
    private static readonly string[] SupportFolderNames = ["references", "templates", "scripts"];

    private readonly object storeLock = new();

    public SkillStore(string rootFolder)
    {
        RootFolder = rootFolder;
        Directory.CreateDirectory(rootFolder);
        Directory.CreateDirectory(Path.Combine(rootFolder, PendingFolderName));
        var readmePath = Path.Combine(rootFolder, "README.md");
        if (!File.Exists(readmePath))
        {
            File.WriteAllText(readmePath, Readme);
        }
    }

    public string RootFolder { get; }

    /// <summary>
    /// A skill name: lowercase letters, digits and dashes, 2 to 48 characters, like "rimworld-xml-patches".
    /// </summary>
    public static bool IsValidName(string name) => SkillNamePattern().IsMatch(name);

    public IReadOnlyList<SkillInfo> List()
    {
        lock (storeLock)
        {
            var usage = ReadUsage();
            return Directory.EnumerateDirectories(RootFolder)
                .Select(Path.GetFileName)
                .OfType<string>()
                .Where(IsValidName)
                .Where(name => File.Exists(SkillFilePath(name)))
                .Order(StringComparer.Ordinal)
                .Select(name => new SkillInfo(
                    name,
                    ParseFrontmatter(File.ReadAllText(SkillFilePath(name))).Description,
                    File.GetLastWriteTime(SkillFilePath(name)),
                    usage.GetValueOrDefault(name)?.Views ?? 0,
                    usage.GetValueOrDefault(name)?.LastViewedAt,
                    ListSupportFiles(name)))
                .ToList();
        }
    }

    /// <summary>
    /// A skill's description and guide (SKILL.md without its frontmatter), or null when there's no such skill.
    /// </summary>
    public (string Description, string Content)? Read(string name)
    {
        lock (storeLock)
        {
            if (!IsValidName(name) || !File.Exists(SkillFilePath(name)))
            {
                return null;
            }

            var (description, content) = ParseFrontmatter(File.ReadAllText(SkillFilePath(name)));
            return (description, content);
        }
    }

    /// <summary>
    /// One of a skill's support files, or null. filePath is relative to the skill's folder, like "references/defs.md".
    /// </summary>
    public string? ReadSupportFile(string name, string filePath)
    {
        lock (storeLock)
        {
            return ResolveSupportFile(name, filePath) is { } fullPath && File.Exists(fullPath) ? File.ReadAllText(fullPath) : null;
        }
    }

    /// <summary>
    /// Writes a skill's SKILL.md, creating the skill if it's new.
    /// </summary>
    public void Save(string name, string description, string content)
    {
        ValidateForSave(name, description, content);
        lock (storeLock)
        {
            Directory.CreateDirectory(Path.Combine(RootFolder, name));
            File.WriteAllText(SkillFilePath(name), BuildSkillFile(name, description, content));
        }
    }

    /// <summary>
    /// Writes one support file of an existing skill (references/, templates/ or scripts/).
    /// </summary>
    public void SaveSupportFile(string name, string filePath, string content)
    {
        lock (storeLock)
        {
            if (!File.Exists(SkillFilePath(name)))
            {
                throw new ArgumentException($"There's no skill \"{name}\" to add a file to.");
            }

            var fullPath = ResolveSupportFile(name, filePath) ?? throw new ArgumentException("A support file goes in references/, templates/ or scripts/, e.g. \"references/defs.md\".");
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, content);
        }
    }

    /// <summary>
    /// Moves a skill to .archive (a timestamped copy, never deleted). Returns false when there's no such skill.
    /// </summary>
    public bool Archive(string name)
    {
        lock (storeLock)
        {
            var skillFolder = Path.Combine(RootFolder, name);
            if (!IsValidName(name) || !Directory.Exists(skillFolder))
            {
                return false;
            }

            var archiveFolder = Path.Combine(RootFolder, ArchiveFolderName);
            Directory.CreateDirectory(archiveFolder);
            Directory.Move(skillFolder, Path.Combine(archiveFolder, name + "-" + DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)));
            return true;
        }
    }

    public void RecordView(string name)
    {
        lock (storeLock)
        {
            var usage = ReadUsage();
            var previous = usage.GetValueOrDefault(name);
            usage[name] = new SkillUsage((previous?.Views ?? 0) + 1, DateTimeOffset.Now);
            try
            {
                File.WriteAllText(Path.Combine(RootFolder, UsageFileName), JsonSerializer.Serialize(usage, JsonSerializerOptions.Web));
            }
            catch (IOException)
            {
                // Usage counts are only for the page; a failed write never matters.
            }
        }
    }

    /// <summary>
    /// The skills list her system prompt ends with; "" when there are no skills. It only changes when a skill is added,
    /// renamed or re-described, so the prompt stays cacheable.
    /// </summary>
    public string BuildIndex()
    {
        var skills = List();
        if (skills.Count == 0)
        {
            return "";
        }

        var builder = new StringBuilder();
        builder.AppendLine("## Your skills");
        builder.AppendLine("Skills are your own how-to guides for kinds of tasks you've done with Shapto, written from what worked and from their corrections. " +
            "When a task matches one, read it with skill_view before you start, and follow it. When Shapto corrects how you do something a skill covers, " +
            "or you find a better way, update the skill with skill_manage (read it first); Shapto approves each change.");
        foreach (var skill in skills)
        {
            builder.Append("- ").Append(skill.Name).Append(": ").AppendLine(skill.Description);
        }

        return builder.ToString().TrimEnd();
    }

    public SkillProposal AddProposal(string action, string name, string description, string content, string reason, string source, string? conversationId = null, int? fromIndex = null, int? toIndex = null)
    {
        ValidateForSave(name, description, content);
        var proposal = new SkillProposal(Guid.NewGuid().ToString("N")[..12], action, name, description.Trim(), content.Trim(), reason.Trim(), source, DateTimeOffset.Now, null, conversationId, fromIndex, toIndex);
        lock (storeLock)
        {
            File.WriteAllText(ProposalPath(proposal.Id), JsonSerializer.Serialize(proposal, JsonSerializerOptions.Web));
        }

        return proposal;
    }

    /// <summary>
    /// Waiting proposals, oldest first, each with the skill's current text for the page's before/after.
    /// </summary>
    public IReadOnlyList<SkillProposal> ListProposals()
    {
        lock (storeLock)
        {
            return Directory.EnumerateFiles(Path.Combine(RootFolder, PendingFolderName), "*.json")
                .Select(ReadProposalFile)
                .OfType<SkillProposal>()
                .OrderBy(proposal => proposal.CreatedAt)
                .Select(proposal => proposal with { CurrentContent = File.Exists(SkillFilePath(proposal.Name)) ? ParseFrontmatter(File.ReadAllText(SkillFilePath(proposal.Name))).Content : null })
                .ToList();
        }
    }

    /// <summary>
    /// One waiting proposal by id, or null when it was decided or never existed.
    /// </summary>
    public SkillProposal? GetProposal(string proposalId)
    {
        lock (storeLock)
        {
            return ProposalIdPattern().IsMatch(proposalId) ? ReadProposalFile(ProposalPath(proposalId)) : null;
        }
    }

    /// <summary>
    /// Stores a VERIFY result on a waiting proposal. False when the proposal was decided meanwhile.
    /// </summary>
    public bool SetVerification(string proposalId, SkillVerification verification)
    {
        lock (storeLock)
        {
            var proposalPath = ProposalPath(proposalId);
            if (!ProposalIdPattern().IsMatch(proposalId) || ReadProposalFile(proposalPath) is not { } proposal)
            {
                return false;
            }

            File.WriteAllText(proposalPath, JsonSerializer.Serialize(proposal with { Verification = verification, CurrentContent = null }, JsonSerializerOptions.Web));
            return true;
        }
    }

    /// <summary>
    /// Replaces a waiting proposal's text with a rewrite (FIX FROM CHECK). Its check is cleared, since it no longer matches.
    /// False when the proposal was decided meanwhile; throws ArgumentException when the rewrite can't be saved as a skill.
    /// </summary>
    public bool ReviseProposal(string proposalId, string description, string content)
    {
        lock (storeLock)
        {
            var proposalPath = ProposalPath(proposalId);
            if (!ProposalIdPattern().IsMatch(proposalId) || ReadProposalFile(proposalPath) is not { } proposal)
            {
                return false;
            }

            ValidateForSave(proposal.Name, description, content);
            var revised = proposal with { Description = description.Trim(), Content = content.Trim(), Verification = null, RevisedAt = DateTimeOffset.Now, CurrentContent = null };
            File.WriteAllText(proposalPath, JsonSerializer.Serialize(revised, JsonSerializerOptions.Web));
            return true;
        }
    }

    /// <summary>
    /// Accepts (optionally with Shapto's edits) or rejects a proposal. Returns "accepted", "rejected" or "gone".
    /// </summary>
    public string Decide(string proposalId, bool accept, string? editedDescription, string? editedContent)
    {
        lock (storeLock)
        {
            var proposalPath = ProposalPath(proposalId);
            if (!ProposalIdPattern().IsMatch(proposalId) || ReadProposalFile(proposalPath) is not { } proposal)
            {
                return "gone";
            }

            if (accept)
            {
                var description = string.IsNullOrWhiteSpace(editedDescription) ? proposal.Description : editedDescription.Trim();
                var content = string.IsNullOrWhiteSpace(editedContent) ? proposal.Content : editedContent.Trim();
                ValidateForSave(proposal.Name, description, content);
                Directory.CreateDirectory(Path.Combine(RootFolder, proposal.Name));
                File.WriteAllText(SkillFilePath(proposal.Name), BuildSkillFile(proposal.Name, description, content));
            }

            File.Delete(proposalPath);
            return accept ? "accepted" : "rejected";
        }
    }

    /// <summary>
    /// Throws ArgumentException with a message for her (or the page) when a skill can't be saved like this.
    /// </summary>
    public static void ValidateForSave(string name, string description, string content)
    {
        if (!IsValidName(name))
        {
            throw new ArgumentException($"\"{name}\" isn't a usable skill name: lowercase letters, digits and dashes, 2–48 characters, named for a kind of task (\"rimworld-xml-patches\"), not one day's job.");
        }

        if (string.IsNullOrWhiteSpace(description) || description.Trim().Length > MaximumDescriptionCharacters || description.Contains('\n'))
        {
            throw new ArgumentException($"The description has to be one line of at most {MaximumDescriptionCharacters} characters saying when to use the skill.");
        }

        if (string.IsNullOrWhiteSpace(content) || content.Length > MaximumContentCharacters)
        {
            throw new ArgumentException($"A skill's text has to be between 1 and {MaximumContentCharacters:N0} characters. Put long reference material in a references/ file.");
        }
    }

    private string SkillFilePath(string name) => Path.Combine(RootFolder, name, SkillFileName);

    private string ProposalPath(string proposalId) => Path.Combine(RootFolder, PendingFolderName, proposalId + ".json");

    private static SkillProposal? ReadProposalFile(string filePath)
    {
        try
        {
            return File.Exists(filePath) ? JsonSerializer.Deserialize<SkillProposal>(File.ReadAllText(filePath), JsonSerializerOptions.Web) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string? ResolveSupportFile(string name, string filePath)
    {
        if (!IsValidName(name) || string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var normalizedPath = filePath.Replace('\\', '/').Trim().TrimStart('/');
        var firstFolder = normalizedPath.Split('/')[0];
        if (!SupportFolderNames.Contains(firstFolder) || normalizedPath.Split('/').Any(part => part is "" or "." or ".."))
        {
            return null;
        }

        var skillFolder = Path.GetFullPath(Path.Combine(RootFolder, name));
        var fullPath = Path.GetFullPath(Path.Combine(skillFolder, normalizedPath));
        return fullPath.StartsWith(skillFolder + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? fullPath : null;
    }

    private IReadOnlyList<string> ListSupportFiles(string name)
    {
        var skillFolder = Path.Combine(RootFolder, name);
        return SupportFolderNames
            .Select(folderName => Path.Combine(skillFolder, folderName))
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            .Select(filePath => Path.GetRelativePath(skillFolder, filePath).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private Dictionary<string, SkillUsage> ReadUsage()
    {
        var usagePath = Path.Combine(RootFolder, UsageFileName);
        try
        {
            return File.Exists(usagePath) ? JsonSerializer.Deserialize<Dictionary<string, SkillUsage>>(File.ReadAllText(usagePath), JsonSerializerOptions.Web) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string BuildSkillFile(string name, string description, string content)
    {
        return $"---\nname: {name}\ndescription: {description.Trim()}\n---\n\n{content.Trim()}\n";
    }

    /// <summary>
    /// The description from a SKILL.md's frontmatter and the text after it. A file without frontmatter is all text.
    /// </summary>
    private static (string Description, string Content) ParseFrontmatter(string fileText)
    {
        var normalized = fileText.Replace("\r\n", "\n");
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            return ("", normalized.Trim());
        }

        var endIndex = normalized.IndexOf("\n---", 4, StringComparison.Ordinal);
        if (endIndex < 0)
        {
            return ("", normalized.Trim());
        }

        var description = normalized[4..endIndex]
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("description:", StringComparison.Ordinal))
            .Select(line => line["description:".Length..].Trim().Trim('"'))
            .FirstOrDefault() ?? "";
        var afterFrontmatter = normalized[(endIndex + 4)..];
        return (description, afterFrontmatter.Trim());
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,47}$")]
    private static partial Regex SkillNamePattern();

    [GeneratedRegex("^[a-f0-9]{12}$")]
    private static partial Regex ProposalIdPattern();

    private const string Readme = """
        # Closure's skills

        Each folder is one skill: `SKILL.md` (a short frontmatter with `name` and `description`, then the guide) and, if needed,
        `references/`, `templates/` and `scripts/` files. Closure sees the list of names and descriptions in her system prompt and
        reads a skill with skill_view before a task it covers.

        - Edit skills on the Skills page or here by hand; Rhodes reads them fresh every message.
        - `.pending/` holds changes from the background review waiting for you on the Skills page.
        - `.archive/` holds archived skills. Nothing is ever deleted.
        """;
}

/// <summary>
/// Shapto's own edit of a skill on the Skills page.
/// </summary>
public sealed record SkillEdit(string? Description, string? Content);

/// <summary>
/// Shapto's answer to a proposed skill change, with his edits of it when he changed it before accepting.
/// </summary>
public sealed record SkillDecision(string Decision, string? Description, string? Content);
