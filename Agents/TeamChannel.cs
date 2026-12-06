using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rhodes.Core.Approvals;
using Rhodes.Core.Tools;

namespace Rhodes.Core.Agents;

/// <summary>
/// One post in a team job's channel. Author is "A" or "B"; Kind is one of TeamChannel.Kinds.
/// </summary>
public sealed record TeamPost(int Number, string Author, string Kind, DateTimeOffset PostedAt, string Text);

/// <summary>
/// The shared channel of a team job: Data/jobs/{id}-channel.md, readable as plain markdown on the CLOSURE B page.
/// Both agents post findings, questions, claims on files, objections and proposals; each sees the other's new posts after
/// every tool call (ChannelAwareTool), so they don't work blind between rounds. Claims are enforced: a file the other one
/// claimed can't be written until it's released. Rhodes posts here too (check results, rollbacks), as author "Rhodes".
/// </summary>
public sealed class TeamChannel
{
    public static readonly string[] Kinds = ["finding", "question", "answer", "claim", "release", "objection", "proposal", "done", "report", "note"];

    private const int MaximumPostCharacters = 4000;

    private readonly string channelPath;
    private readonly object channelLock = new();
    private readonly List<TeamPost> posts = [];
    private readonly Dictionary<string, int> lastSeenByAuthor = [];

    public TeamChannel(string channelPath)
    {
        this.channelPath = channelPath;
        Load();
    }

    public static string DescribeAuthor(string author) => author switch
    {
        "A" => "Closure (A)",
        "B" => "Little Handy (B)",
        _ => author,
    };

    public TeamPost Post(string author, string kind, string text)
    {
        var trimmedText = text.Trim();
        if (trimmedText.Length > MaximumPostCharacters)
        {
            trimmedText = trimmedText[..MaximumPostCharacters] + "…";
        }

        lock (channelLock)
        {
            var post = new TeamPost(posts.Count + 1, author, kind, DateTimeOffset.Now, trimmedText);
            posts.Add(post);
            Directory.CreateDirectory(Path.GetDirectoryName(channelPath)!);
            File.AppendAllText(channelPath, Format(post));
            return post;
        }
    }

    public IReadOnlyList<TeamPost> All()
    {
        lock (channelLock)
        {
            return posts.ToList();
        }
    }

    /// <summary>
    /// Posts by anyone else since this author last looked, and marks them seen.
    /// </summary>
    public IReadOnlyList<TeamPost> TakeNewFor(string author)
    {
        lock (channelLock)
        {
            var lastSeen = lastSeenByAuthor.GetValueOrDefault(author);
            var newPosts = posts.Where(post => post.Number > lastSeen && post.Author != author).ToList();
            lastSeenByAuthor[author] = posts.Count;
            return newPosts;
        }
    }

    /// <summary>
    /// The newest posts as text, newest last, cut to fit maximumCharacters.
    /// </summary>
    public string Tail(int maximumCharacters)
    {
        lock (channelLock)
        {
            var builder = new StringBuilder();
            foreach (var post in posts.AsEnumerable().Reverse())
            {
                var postText = Format(post);
                if (builder.Length + postText.Length > maximumCharacters)
                {
                    builder.Insert(0, "[older posts left out; read_channel with all=true shows everything]\n");
                    break;
                }

                builder.Insert(0, postText);
            }

            return builder.ToString();
        }
    }

    /// <summary>
    /// Who holds a claim on this workspace path right now, or null. A claim on a folder covers everything in it.
    /// </summary>
    public string? FindClaimHolder(string workspacePath)
    {
        var normalizedPath = NormalizePath(workspacePath);
        lock (channelLock)
        {
            var activeClaims = new Dictionary<string, string>();
            foreach (var post in posts.Where(post => post.Kind is "claim" or "release"))
            {
                var claimedPath = NormalizePath(post.Text.Split('\n')[0].Split(" — ")[0]);
                if (post.Kind == "claim")
                {
                    activeClaims[claimedPath] = post.Author;
                }
                else if (activeClaims.TryGetValue(claimedPath, out var holder) && holder == post.Author)
                {
                    activeClaims.Remove(claimedPath);
                }
            }

            return activeClaims.FirstOrDefault(claim => normalizedPath == claim.Key || normalizedPath.StartsWith(claim.Key + "/", StringComparison.Ordinal)).Value;
        }
    }

    /// <summary>
    /// Whether both A and B posted "done" after the given post number: the job ends when they agree.
    /// </summary>
    public bool BothVotedDoneSince(int postNumber)
    {
        lock (channelLock)
        {
            var voters = posts.Where(post => post.Number > postNumber && post.Kind == "done").Select(post => post.Author).ToHashSet();
            return voters.Contains("A") && voters.Contains("B");
        }
    }

    public int Count
    {
        get
        {
            lock (channelLock)
            {
                return posts.Count;
            }
        }
    }

    public static string Format(TeamPost post)
    {
        return $"### #{post.Number} · {DescribeAuthor(post.Author)} · {post.Kind} · {post.PostedAt.ToString("HH:mm", CultureInfo.InvariantCulture)}\n{post.Text}\n\n";
    }

    private static string NormalizePath(string path)
    {
        var normalizedPath = path.Trim().Trim('`', '"', '\'').Replace('\\', '/').TrimEnd('/');
        normalizedPath = normalizedPath.StartsWith("./", StringComparison.Ordinal) ? normalizedPath[2..] : normalizedPath;
        return normalizedPath.StartsWith("workspace/", StringComparison.Ordinal) ? normalizedPath["workspace/".Length..] : normalizedPath;
    }

    /// <summary>
    /// Reads the channel file back after a restart, so a requeued job keeps its conversation and claims.
    /// </summary>
    private void Load()
    {
        if (!File.Exists(channelPath))
        {
            return;
        }

        var headerPattern = new System.Text.RegularExpressions.Regex(@"^### #(\d+) · (.+?) · (\w+) · (\d\d:\d\d)$");
        TeamPost? currentPost = null;
        var textBuilder = new StringBuilder();
        foreach (var line in File.ReadAllLines(channelPath))
        {
            var headerMatch = headerPattern.Match(line);
            if (headerMatch.Success)
            {
                if (currentPost is not null)
                {
                    posts.Add(currentPost with { Text = textBuilder.ToString().Trim() });
                }

                var authorName = headerMatch.Groups[2].Value;
                var author = authorName.EndsWith("(A)", StringComparison.Ordinal) ? "A" : authorName.EndsWith("(B)", StringComparison.Ordinal) ? "B" : authorName;
                currentPost = new TeamPost(int.Parse(headerMatch.Groups[1].Value, CultureInfo.InvariantCulture), author, headerMatch.Groups[3].Value, DateTimeOffset.Now, "");
                textBuilder.Clear();
            }
            else
            {
                textBuilder.AppendLine(line);
            }
        }

        if (currentPost is not null)
        {
            posts.Add(currentPost with { Text = textBuilder.ToString().Trim() });
        }

        foreach (var author in new[] { "A", "B" })
        {
            lastSeenByAuthor[author] = posts.Count;
        }
    }
}

/// <summary>
/// A team member's way to post in the channel.
/// </summary>
public sealed class PostToChannelTool : ICoreTool
{
    private readonly TeamChannel channel;
    private readonly string author;

    public PostToChannelTool(TeamChannel channel, string author)
    {
        this.channel = channel;
        this.author = author;
    }

    public string Name => "post_to_channel";

    public string Description =>
        "Post in this team job's shared channel. kind: finding (with its evidence), question, answer, claim (first line: the workspace path " +
        "you'll edit, e.g. \"Gungnir/Source/Recall.cs\"; the other one can't write there until you release it), release, objection (to their " +
        "work, with why), proposal (what to do next, or a split of the work), done (you think the whole job is finished; it ends when both of " +
        "you post done), note.";

    public JsonObject ParametersSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(TeamChannel.Kinds.Where(kind => kind != "report").Select(kind => (JsonNode)kind).ToArray()) },
            ["text"] = new JsonObject { ["type"] = "string", ["description"] = "The post. Findings and objections say what they rest on: file and line, output, link." },
        },
        ["required"] = new JsonArray("kind", "text"),
    };

    public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var kind = ToolArguments.GetRequiredString(arguments, "kind").Trim().ToLowerInvariant();
        if (!TeamChannel.Kinds.Contains(kind) || kind == "report")
        {
            throw new ToolArgumentException("kind must be one of: " + string.Join(", ", TeamChannel.Kinds.Where(knownKind => knownKind != "report")) + ".");
        }

        var text = ToolArguments.GetRequiredString(arguments, "text");
        if (kind == "claim" && channel.FindClaimHolder(text.Split('\n')[0].Split(" — ")[0]) is { } holder && holder != author)
        {
            throw new ToolArgumentException($"{TeamChannel.DescribeAuthor(holder)} already claimed that. Ask them in a question, or pick another part.");
        }

        var post = channel.Post(author, kind, text);
        return Task.FromResult($"Posted as #{post.Number}.");
    }
}

/// <summary>
/// Reads the whole channel, or what's new, on demand.
/// </summary>
public sealed class ReadChannelTool : ICoreTool
{
    private const int MaximumCharacters = 12000;
    private readonly TeamChannel channel;

    public ReadChannelTool(TeamChannel channel)
    {
        this.channel = channel;
    }

    public string Name => "read_channel";

    public string Description => "Read this team job's channel: every post (all=true), or the newest ones. New posts from the other one also appear after each of your tool calls.";

    public JsonObject ParametersSchema => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["all"] = new JsonObject { ["type"] = "boolean", ["description"] = "true for everything, from the first post. Default: the newest posts that fit." },
        },
    };

    public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var readAll = string.Equals(ToolArguments.GetOptionalString(arguments, "all"), "true", StringComparison.OrdinalIgnoreCase);
        var text = readAll ? string.Concat(channel.All().Select(TeamChannel.Format)) : channel.Tail(MaximumCharacters);
        if (text.Length > MaximumCharacters * 3)
        {
            text = "…" + text[^(MaximumCharacters * 3)..];
        }

        return Task.FromResult(text.Length == 0 ? "The channel is empty." : text);
    }
}

/// <summary>
/// Wraps one of a team member's tools: refuses writes to files the other one claimed, and appends the other's new channel
/// posts to every result, so each reads the channel before every step without having to remember to.
/// </summary>
public class ChannelAwareTool : ICoreTool
{
    private static readonly HashSet<string> WriteToolNames = ["write_file", "edit_file", "delete_file"];

    protected readonly ICoreTool innerTool;
    private readonly TeamChannel channel;
    private readonly string author;

    public ChannelAwareTool(ICoreTool innerTool, TeamChannel channel, string author)
    {
        this.innerTool = innerTool;
        this.channel = channel;
        this.author = author;
    }

    public static ICoreTool Wrap(ICoreTool innerTool, TeamChannel channel, string author)
    {
        return innerTool is IApprovalRequired ? new ChannelAwareApprovalTool(innerTool, channel, author) : new ChannelAwareTool(innerTool, channel, author);
    }

    public string Name => innerTool.Name;

    public string Description => innerTool.Description;

    public JsonObject ParametersSchema => innerTool.ParametersSchema;

    public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        if (WriteToolNames.Contains(innerTool.Name) && ToolArguments.GetOptionalString(arguments, "path") is { } writePath && channel.FindClaimHolder(writePath) is { } holder && holder != author)
        {
            throw new ToolArgumentException($"{TeamChannel.DescribeAuthor(holder)} has claimed {writePath}. Post a question or a proposal in the channel instead of editing it.");
        }

        var result = await innerTool.ExecuteAsync(arguments, cancellationToken);
        var newPosts = channel.TakeNewFor(author);
        return newPosts.Count == 0 ? result : result + "\n\n[New in the team channel:]\n" + string.Concat(newPosts.Select(TeamChannel.Format));
    }
}

/// <summary>
/// The same, for tools that need Shapto's approval: the card still comes from the inner tool.
/// </summary>
public sealed class ChannelAwareApprovalTool(ICoreTool innerTool, TeamChannel channel, string author) : ChannelAwareTool(innerTool, channel, author), IApprovalRequired
{
    public ApprovalRequest? DescribeApproval(JsonElement arguments) => ((IApprovalRequired)innerTool).DescribeApproval(arguments);
}
