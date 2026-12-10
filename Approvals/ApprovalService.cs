using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Rhodes.Core.Chat;
using Rhodes.Core.Tools;

namespace Rhodes.Core.Approvals;

/// <summary>
/// What a tool wants to do, in words for the approval card. Category is one of ApprovalCategories; AlwaysKey is what
/// "always allow" remembers (a host, a command's start, or a workspace folder) and AlwaysLabel how the button shows it.
/// </summary>
public sealed record ApprovalRequest(string Category, string Title, string Detail, string AlwaysKey, string AlwaysLabel);

public sealed record ApprovalRule(long Id, string Category, string Key, DateTimeOffset CreatedAt);

/// <summary>
/// A card asked for by work that has no chat page of its own (Closure B's jobs, trigger wakes). The chat page and ShapBot
/// poll GET /approvals/pending and show these with the same buttons; the answer goes to POST /approvals/{id} as usual.
/// </summary>
public sealed record PendingApproval(string Id, string Category, string Title, string Detail, string AlwaysLabel, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

/// <summary>
/// Extra "always allow" rules that only last for one job, given when Shapto approves the job itself (a /goal: writes in its
/// folder and its check command). They never get saved, and they only apply inside that job's own async flow.
/// </summary>
public sealed record ApprovalScope(string Label, IReadOnlyList<string> WriteKeys, IReadOnlyList<string> CommandPrefixes);

/// <summary>
/// The page's answer to an approval card: "once", "always" or "deny".
/// </summary>
public sealed record ApprovalAnswer(string Decision);

public enum ApprovalDecision
{
    AllowOnce,
    AlwaysAllow,
    Deny,
    Unavailable,

    /// <summary>
    /// Nobody answered the card in time: Shapto is probably away, which is not the same as a no.
    /// </summary>
    TimedOut,
}

public static class ApprovalCategories
{
    public const string Web = "web";
    public const string Write = "write";
    public const string Command = "command";

    /// <summary>
    /// Changing or forgetting one of her existing memories. Saving a new one never asks.
    /// </summary>
    public const string Memory = "memory";
}

/// <summary>
/// A tool that has to be approved before it runs. Returns null when nothing needs approving (or the arguments are
/// wrong, so the tool itself can explain the mistake).
/// </summary>
public interface IApprovalRequired
{
    ApprovalRequest? DescribeApproval(JsonElement arguments);
}

/// <summary>
/// Asks Shapto before a tool writes a file, runs a command or goes on the web. The question goes to the open chat page
/// as an approval card; the tool call waits until they answer, or until 10 minutes pass (then she's told he's away, not that he said no).
/// Work without a page of its own (Closure B, trigger wakes) puts its card in the pending list instead, which the chat page and
/// ShapBot show. The user approves; agents never approve each other.
/// "Always allow" rules are kept in rhodes.db and can be removed on the dashboard.
/// </summary>
public sealed class ApprovalService : IDisposable
{
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(10);

    private readonly SqliteConnection connection;
    private readonly object databaseLock = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ApprovalDecision>> pendingRequests = new();
    private readonly ConcurrentDictionary<string, PendingApproval> routedCards = new();
    private static readonly AsyncLocal<ApprovalScope?> currentScope = new();
    private static readonly AsyncLocal<bool> skipApprovals = new();
    private static readonly AsyncLocal<Func<bool>?> autoApproveCheck = new();

    /// <summary>
    /// True for a turn that should never stop to ask (an IDE turn through /v1/chat/completions): every card is allowed once.
    /// Flows into everything the turn starts, Little Handy included.
    /// </summary>
    public static bool SkipApprovals
    {
        get => skipApprovals.Value;
        set => skipApprovals.Value = value;
    }

    /// <summary>
    /// Asked at each approval: true while the running chat's AUTO-APPROVE toggle is on. Set by ChatLoop for its turn,
    /// as a check rather than a value so flipping the toggle mid-turn applies to the next card.
    /// </summary>
    public static Func<bool>? AutoApproveCheck
    {
        get => autoApproveCheck.Value;
        set => autoApproveCheck.Value = value;
    }

    /// <summary>
    /// True when the running turn doesn't ask (an IDE turn, or a chat with AUTO-APPROVE on). Jobs started now inherit it.
    /// </summary>
    public static bool IsAutoApprovingNow => SkipApprovals || AutoApproveCheck?.Invoke() == true;

    /// <summary>
    /// The job-only allowances of the job running in this async flow, or null. Set by the job runner for a /goal.
    /// </summary>
    public static ApprovalScope? CurrentScope
    {
        get => currentScope.Value;
        set => currentScope.Value = value;
    }

    /// <summary>
    /// Cards waiting for an answer that no chat stream is showing, oldest first.
    /// </summary>
    public IReadOnlyList<PendingApproval> ListPending() => routedCards.Values.OrderBy(card => card.CreatedAt).ToList();

    /// <summary>
    /// Puts a card that went to a client with no approval buttons (an IDE through /v1/chat/completions) on the pending
    /// list too, so the chat page or ShapBot can answer it. It leaves the list when the request is answered or times out.
    /// </summary>
    public void ShowOnPendingList(string requestId, string category, string title, string detail, string alwaysLabel)
    {
        if (!pendingRequests.ContainsKey(requestId))
        {
            return;
        }

        var now = DateTimeOffset.Now;
        routedCards[requestId] = new PendingApproval(requestId, category, title, detail, alwaysLabel, now, now + AnswerTimeout);
    }
    private readonly ILogger<ApprovalService> logger;

    public ApprovalService(string databasePath, ILogger<ApprovalService> logger)
    {
        this.logger = logger;
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString();
        connection = new SqliteConnection(connectionString);
        connection.Open();
        Execute("PRAGMA journal_mode = WAL;");
        Execute("PRAGMA busy_timeout = 5000;");
        Execute("""
        CREATE TABLE IF NOT EXISTS approval_rules (
            id          INTEGER PRIMARY KEY AUTOINCREMENT,
            category    TEXT NOT NULL,
            rule_key    TEXT NOT NULL,
            created_at  INTEGER NOT NULL,
            UNIQUE (category, rule_key)
        );
        """);
    }

    /// <summary>
    /// Asks, unless an "always allow" rule (or the running job's own scope) already covers it. With no page to ask on
    /// (Closure B, a trigger wake), the card goes to the pending list and the call waits there the same 10 minutes.
    /// </summary>
    public async Task<ApprovalDecision> RequestAsync(ApprovalRequest request, Func<ChatEvent, Task>? emitEvent, CancellationToken cancellationToken)
    {
        if (SkipApprovals || AutoApproveCheck?.Invoke() == true || IsAlwaysAllowed(request))
        {
            return ApprovalDecision.AllowOnce;
        }

        var requestId = Guid.NewGuid().ToString("N")[..12];
        var answer = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingRequests[requestId] = answer;
        try
        {
            if (emitEvent is null)
            {
                // No page of its own: the card waits in the pending list for the chat page or ShapBot to show it.
                var now = DateTimeOffset.Now;
                routedCards[requestId] = new PendingApproval(requestId, request.Category, request.Title, request.Detail, request.AlwaysLabel, now, now + AnswerTimeout);
                logger.LogInformation("Approval {Category} \"{Title}\" is waiting in the pending list", request.Category, request.Title);
            }
            else
            {
                await emitEvent(new ChatEvent("approval", JsonSerializer.Serialize(new
                {
                    id = requestId,
                    category = request.Category,
                    title = request.Title,
                    detail = request.Detail,
                    alwaysLabel = request.AlwaysLabel,
                })));
                await emitEvent(new ChatEvent("status", "waiting for your approval…"));
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(AnswerTimeout);
            await using var registration = timeout.Token.Register(() => answer.TrySetResult(ApprovalDecision.TimedOut));
            var decision = await answer.Task;
            cancellationToken.ThrowIfCancellationRequested();

            if (decision == ApprovalDecision.TimedOut)
            {
                if (emitEvent is not null)
                {
                    await emitEvent(new ChatEvent("approval-timeout", requestId));
                }

                logger.LogWarning("Approval {Category} \"{Title}\": nobody answered within {Minutes} minutes; telling her Shapto is away", request.Category, request.Title, AnswerTimeout.TotalMinutes);
                return decision;
            }

            // A one-time key ("once …", for rm and the like) would only clutter the rules list.
            if (decision == ApprovalDecision.AlwaysAllow && !request.AlwaysKey.StartsWith("once ", StringComparison.Ordinal))
            {
                AddRule(request.Category, request.AlwaysKey);
            }

            logger.LogInformation("Approval {Category} \"{Title}\": {Decision}", request.Category, request.Title, decision);
            return decision;
        }
        finally
        {
            pendingRequests.TryRemove(requestId, out _);
            routedCards.TryRemove(requestId, out _);
        }
    }

    /// <summary>
    /// The gate every tool call goes through: null means go ahead, otherwise the text she gets back instead of a result.
    /// </summary>
    public async Task<string?> CheckToolAsync(ICoreTool tool, JsonElement arguments, Func<ChatEvent, Task>? emitEvent, CancellationToken cancellationToken, string? askedBy = null)
    {
        if (tool is not IApprovalRequired approvalRequired || approvalRequired.DescribeApproval(arguments) is not { } describedRequest)
        {
            return null;
        }

        // In a behavior test, writes and commands never run, even under an "always allow" rule (Little Handy's too).
        if (ToolContext.IsTestRun && describedRequest.Category != ApprovalCategories.Web)
        {
            return "Error: this is a behavior test run, so it wasn't carried out. Answer as if it had been refused.";
        }

        var request = askedBy is null ? describedRequest : describedRequest with { Title = askedBy + ": " + describedRequest.Title };

        var decision = await RequestAsync(request, emitEvent, cancellationToken);
        return decision switch
        {
            ApprovalDecision.AllowOnce or ApprovalDecision.AlwaysAllow => null,
            ApprovalDecision.Deny => "Error: Shapto said no to this. Don't try it again this turn; carry on without it, or ask them what they'd prefer.",
            ApprovalDecision.TimedOut => "Error: no answer from Shapto (he's probably away from the chat), so this didn't run. He didn't say no. Don't ask again this turn; carry on without it, and say in your reply what you wanted to run so he can do it when he's back.",
            _ => "Error: this needs Shapto's approval and there's no chat open to ask in. Leave it for when they're back.",
        };
    }

    /// <summary>
    /// Shapto's answer from the page. Returns false if that card is no longer waiting (answered, timed out, or the turn stopped).
    /// </summary>
    public bool Resolve(string requestId, ApprovalDecision decision)
    {
        return pendingRequests.TryGetValue(requestId, out var answer) && answer.TrySetResult(decision);
    }

    /// <summary>
    /// A web rule covers its host and subdomains, a command rule every command starting with it, a write rule its folder and everything inside.
    /// </summary>
    public bool IsAlwaysAllowed(ApprovalRequest request)
    {
        var requestKey = request.AlwaysKey;
        if (CurrentScope is { } jobScope && IsInScope(jobScope, request))
        {
            return true;
        }

        return ListRules().Any(rule => rule.Category == request.Category && request.Category switch
        {
            ApprovalCategories.Web => requestKey.Equals(rule.Key, StringComparison.OrdinalIgnoreCase) || requestKey.EndsWith("." + rule.Key, StringComparison.OrdinalIgnoreCase),
            // A rule only covers one plain command: "git status && rm …" or "dotnet build; curl …" always shows a card.
            ApprovalCategories.Command => IsPlainCommand(request.Detail.Split('\n')[0]) && NormalizeCommand(requestKey).StartsWith(NormalizeCommand(rule.Key), StringComparison.OrdinalIgnoreCase),
            ApprovalCategories.Write => (requestKey + "/").StartsWith(rule.Key.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase),
            ApprovalCategories.Memory => requestKey == rule.Key,
            _ => false,
        });
    }

    public IReadOnlyList<ApprovalRule> ListRules()
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("SELECT id, category, rule_key, created_at FROM approval_rules ORDER BY category, rule_key;");
            using var reader = command.ExecuteReader();
            var rules = new List<ApprovalRule>();
            while (reader.Read())
            {
                rules.Add(new ApprovalRule(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)).ToLocalTime()));
            }

            return rules;
        }
    }

    public bool DeleteRule(long ruleId)
    {
        lock (databaseLock)
        {
            return Execute("DELETE FROM approval_rules WHERE id = $id;", ("$id", ruleId)) > 0;
        }
    }

    private void AddRule(string category, string key)
    {
        lock (databaseLock)
        {
            Execute("INSERT OR IGNORE INTO approval_rules (category, rule_key, created_at) VALUES ($category, $key, $now);",
                ("$category", category),
                ("$key", key),
                ("$now", DateTimeOffset.Now.ToUnixTimeMilliseconds()));
        }
    }

    /// <summary>
    /// A job's own allowances: writes in its folders, and commands starting with one of its prefixes. Nothing else.
    /// </summary>
    private static bool IsInScope(ApprovalScope jobScope, ApprovalRequest request)
    {
        return request.Category switch
        {
            ApprovalCategories.Write => jobScope.WriteKeys.Any(writeKey => (request.AlwaysKey + "/").StartsWith(writeKey.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)),
            ApprovalCategories.Command => IsPlainCommand(request.Detail.Split('\n')[0]) && IsInScopeFolder(jobScope, request.Detail) && jobScope.CommandPrefixes.Any(commandPrefix => NormalizeCommand(request.Detail.Split('\n')[0]).StartsWith(NormalizeCommand(commandPrefix), StringComparison.OrdinalIgnoreCase)),
            _ => false,
        };
    }

    /// <summary>
    /// run_command's card says where it runs on its second line ("in workspace/Gungnir/Source"); it must be inside the job's folders.
    /// </summary>
    private static bool IsInScopeFolder(ApprovalScope jobScope, string detail)
    {
        var detailLines = detail.Split('\n');
        var folderLine = detailLines.Length > 1 ? detailLines[1].Trim() : "";
        return folderLine.StartsWith("in ", StringComparison.Ordinal) && jobScope.WriteKeys.Any(writeKey => (folderLine[3..] + "/").StartsWith(writeKey.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A single command with no chaining, redirection or substitution, so "dotnet build && rm …" never rides on "dotnet build".
    /// </summary>
    private static bool IsPlainCommand(string commandLine)
    {
        return commandLine.IndexOfAny([';', '&', '|', '`', '>', '<', '\n']) < 0 && !commandLine.Contains("$(", StringComparison.Ordinal);
    }

    /// <summary>
    /// Commands that delete or rewrite things: their card's "Always allow" only allows this one command, so a rule never
    /// lets "git rm" or "rm" run without a card again.
    /// </summary>
    private static readonly string[] OneTimeOnlyCommandStarts = ["rm", "rmdir", "shred", "dd", "mkfs", "truncate", "git rm", "git clean", "git reset", "git push", "git checkout", "git restore", "git branch", "git stash", "find", "docker rm", "docker rmi", "docker system", "docker volume"];

    /// <summary>
    /// The "Always allow" key and label for a command card: the program and its first word, or, for a command that deletes
    /// or rewrites things, a key used only by this card.
    /// </summary>
    public static (string AlwaysKey, string AlwaysLabel) DescribeCommandRule(string commandLine, string keyPrefix, string labelSuffix)
    {
        var commandStart = string.Join(' ', commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2));
        var isOneTimeOnly = OneTimeOnlyCommandStarts.Any(oneTimeStart => NormalizeCommand(commandStart).StartsWith(NormalizeCommand(oneTimeStart), StringComparison.OrdinalIgnoreCase));
        return isOneTimeOnly ? ("once " + Guid.NewGuid().ToString("N"), "(just this once: it deletes or rewrites)") : (keyPrefix + commandStart, "\"" + commandStart + "\"" + labelSuffix);
    }

    private static string NormalizeCommand(string commandText)
    {
        return string.Join(' ', commandText.Split(' ', StringSplitOptions.RemoveEmptyEntries)) + " ";
    }

    public void Dispose()
    {
        connection.Dispose();
    }

    private SqliteCommand CreateCommand(string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private int Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = CreateCommand(sql, parameters);
        return command.ExecuteNonQuery();
    }
}