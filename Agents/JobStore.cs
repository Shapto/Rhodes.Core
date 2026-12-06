using Microsoft.Data.Sqlite;

namespace Rhodes.Core.Agents;

public static class JobKinds
{
    /// <summary>
    /// A read-only job: research, a review, a summary. Done when B writes his report.
    /// </summary>
    public const string Job = "job";

    /// <summary>
    /// A /goal: B works in rounds until a check Rhodes runs passes, never because he says it's done.
    /// </summary>
    public const string Goal = "goal";

    /// <summary>
    /// A and B work on it together as equals, in rounds, sharing a channel. See TeamJobRunner.
    /// </summary>
    public const string Team = "team";
}

public static class JobStatuses
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    /// <summary>
    /// A goal that ran out of rounds or time, or stopped making progress, before its check passed.
    /// </summary>
    public const string Stopped = "stopped";

    public static readonly HashSet<string> Finished = [Done, Failed, Cancelled, Stopped];
}

/// <summary>
/// One job for Closure B. Brief is what A wrote (goal, scope, what done means, what to report). For a goal, GoalFolder is the
/// workspace folder it works in, GoalCheck the command Rhodes runs to decide it's done, and the budget is GoalMaximumRounds
/// rounds or GoalMaximumMinutes minutes. Outcome says how a finished job ended, in a few words ("check passed", "stuck: …").
/// </summary>
public sealed record Job(
    long Id,
    string Kind,
    string Title,
    string Brief,
    string Status,
    string? Outcome,
    string? ConversationId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    string? Engine,
    int ToolCalls,
    int Attempts,
    string? Report,
    bool Delivered,
    string? GoalFolder,
    string? GoalCheck,
    int GoalMaximumRounds,
    int GoalMaximumMinutes,
    int GoalRounds,
    string? LastCheckOutput);

/// <summary>
/// A team job's state between rounds. CheckMode is "pass" (exit code 0) or "score" (the last number printed, lower is better).
/// BaselinePassed: whether the check passed before anyone changed anything (then it guards against breaking things instead
/// of being the goal). BestCommit is the git commit to roll back to; Branch is where their work goes.
/// QuietRounds counts rounds in a row with no new findings, no file changes and no better score.
/// </summary>
public sealed record TeamJobState(long JobId, string CheckMode, bool? BaselinePassed, double? BestScore, string? BestCommit, string? Branch, int QuietRounds);

/// <summary>
/// Closure B's jobs, in rhodes.db. A queued job survives a restart; one that was running when the core stopped goes back
/// in the queue and picks up from its notes file.
/// </summary>
public sealed class JobStore : IDisposable
{
    private const string JobColumns = "id, kind, title, brief, status, outcome, conversation_id, created_at, started_at, finished_at, engine, tool_calls, attempts, report, delivered, goal_folder, goal_check, goal_maximum_rounds, goal_maximum_minutes, goal_rounds, last_check_output";

    private readonly SqliteConnection connection;
    private readonly object databaseLock = new();

    public JobStore(string databasePath, string notesFolder)
    {
        NotesFolder = notesFolder;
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
        CREATE TABLE IF NOT EXISTS jobs (
            id                    INTEGER PRIMARY KEY AUTOINCREMENT,
            kind                  TEXT NOT NULL,
            title                 TEXT NOT NULL,
            brief                 TEXT NOT NULL,
            status                TEXT NOT NULL DEFAULT 'queued',
            outcome               TEXT,
            conversation_id       TEXT,
            created_at            INTEGER NOT NULL,
            started_at            INTEGER,
            finished_at           INTEGER,
            engine                TEXT,
            tool_calls            INTEGER NOT NULL DEFAULT 0,
            attempts              INTEGER NOT NULL DEFAULT 0,
            report                TEXT,
            delivered             INTEGER NOT NULL DEFAULT 0,
            goal_folder           TEXT,
            goal_check            TEXT,
            goal_maximum_rounds   INTEGER NOT NULL DEFAULT 0,
            goal_maximum_minutes  INTEGER NOT NULL DEFAULT 0,
            goal_rounds           INTEGER NOT NULL DEFAULT 0,
            last_check_output     TEXT
        );
        """);
        Execute("UPDATE jobs SET status = 'queued' WHERE status = 'running';");
        // What a team job remembers between rounds (and across a restart): how its check works and the best state so far.
        Execute("""
        CREATE TABLE IF NOT EXISTS team_jobs (
            job_id           INTEGER PRIMARY KEY,
            check_mode       TEXT NOT NULL DEFAULT 'pass',
            baseline_passed  INTEGER,
            best_score       REAL,
            best_commit      TEXT,
            branch           TEXT,
            quiet_rounds     INTEGER NOT NULL DEFAULT 0
        );
        """);
        Directory.CreateDirectory(notesFolder);
    }

    public string NotesFolder { get; }

    public string NotesPath(long jobId) => Path.Combine(NotesFolder, $"{jobId}.md");

    public string ReadNotes(long jobId)
    {
        var notesPath = NotesPath(jobId);
        return File.Exists(notesPath) ? File.ReadAllText(notesPath) : "";
    }

    public long Create(string kind, string title, string brief, string? conversationId, string? goalFolder = null, string? goalCheck = null, int goalMaximumRounds = 0, int goalMaximumMinutes = 0)
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("""
            INSERT INTO jobs (kind, title, brief, conversation_id, created_at, goal_folder, goal_check, goal_maximum_rounds, goal_maximum_minutes)
            VALUES ($kind, $title, $brief, $conversationId, $now, $goalFolder, $goalCheck, $maximumRounds, $maximumMinutes);
            SELECT last_insert_rowid();
            """,
                ("$kind", kind),
                ("$title", title),
                ("$brief", brief),
                ("$conversationId", conversationId),
                ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                ("$goalFolder", goalFolder),
                ("$goalCheck", goalCheck),
                ("$maximumRounds", goalMaximumRounds),
                ("$maximumMinutes", goalMaximumMinutes));
            return Convert.ToInt64(command.ExecuteScalar());
        }
    }

    public string ChannelPath(long jobId) => Path.Combine(NotesFolder, $"{jobId}-channel.md");

    public void SaveTeamState(TeamJobState teamState)
    {
        lock (databaseLock)
        {
            Execute("""
            INSERT OR REPLACE INTO team_jobs (job_id, check_mode, baseline_passed, best_score, best_commit, branch, quiet_rounds)
            VALUES ($jobId, $checkMode, $baselinePassed, $bestScore, $bestCommit, $branch, $quietRounds);
            """,
                ("$jobId", teamState.JobId),
                ("$checkMode", teamState.CheckMode),
                ("$baselinePassed", teamState.BaselinePassed is null ? null : teamState.BaselinePassed.Value ? 1 : 0),
                ("$bestScore", teamState.BestScore),
                ("$bestCommit", teamState.BestCommit),
                ("$branch", teamState.Branch),
                ("$quietRounds", teamState.QuietRounds));
        }
    }

    public TeamJobState? GetTeamState(long jobId)
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("SELECT check_mode, baseline_passed, best_score, best_commit, branch, quiet_rounds FROM team_jobs WHERE job_id = $jobId;", ("$jobId", jobId));
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            return new TeamJobState(
                JobId: jobId,
                CheckMode: reader.GetString(0),
                BaselinePassed: reader.IsDBNull(1) ? null : reader.GetInt64(1) != 0,
                BestScore: reader.IsDBNull(2) ? null : reader.GetDouble(2),
                BestCommit: reader.IsDBNull(3) ? null : reader.GetString(3),
                Branch: reader.IsDBNull(4) ? null : reader.GetString(4),
                QuietRounds: (int)reader.GetInt64(5));
        }
    }

    public Job? Get(long jobId)
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("SELECT " + JobColumns + " FROM jobs WHERE id = $id;", ("$id", jobId));
            return ReadJobs(command).FirstOrDefault();
        }
    }

    public IReadOnlyList<Job> List(int limit)
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("SELECT " + JobColumns + " FROM jobs ORDER BY id DESC LIMIT $limit;", ("$limit", limit));
            return ReadJobs(command);
        }
    }

    public Job? NextQueued()
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("SELECT " + JobColumns + " FROM jobs WHERE status = 'queued' ORDER BY id LIMIT 1;");
            return ReadJobs(command).FirstOrDefault();
        }
    }

    /// <summary>
    /// Finished jobs Closure A hasn't been told about yet, oldest first.
    /// </summary>
    public IReadOnlyList<Job> ListUndelivered()
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("SELECT " + JobColumns + " FROM jobs WHERE delivered = 0 AND status IN ('done', 'failed', 'cancelled', 'stopped') ORDER BY finished_at;");
            return ReadJobs(command);
        }
    }

    public void MarkDelivered(IEnumerable<long> jobIds)
    {
        lock (databaseLock)
        {
            foreach (var jobId in jobIds)
            {
                Execute("UPDATE jobs SET delivered = 1 WHERE id = $id;", ("$id", jobId));
            }
        }
    }

    public void MarkStarted(long jobId, string engine)
    {
        lock (databaseLock)
        {
            Execute("UPDATE jobs SET status = 'running', engine = $engine, attempts = attempts + 1, started_at = COALESCE(started_at, $now) WHERE id = $id;",
                ("$engine", engine),
                ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                ("$id", jobId));
        }
    }

    /// <summary>
    /// Back in the queue (a chat took the laptop, or haven went away); its notes file keeps what it found so far.
    /// </summary>
    public void Requeue(long jobId)
    {
        lock (databaseLock)
        {
            Execute("UPDATE jobs SET status = 'queued' WHERE id = $id AND status = 'running';", ("$id", jobId));
        }
    }

    public void AddToolCalls(long jobId, int toolCalls)
    {
        lock (databaseLock)
        {
            Execute("UPDATE jobs SET tool_calls = tool_calls + $count WHERE id = $id;", ("$count", toolCalls), ("$id", jobId));
        }
    }

    public void RecordGoalRound(long jobId, int rounds, string checkOutput)
    {
        lock (databaseLock)
        {
            Execute("UPDATE jobs SET goal_rounds = $rounds, last_check_output = $output WHERE id = $id;", ("$rounds", rounds), ("$output", checkOutput), ("$id", jobId));
        }
    }

    public void Finish(long jobId, string status, string outcome, string report)
    {
        lock (databaseLock)
        {
            Execute("UPDATE jobs SET status = $status, outcome = $outcome, report = $report, finished_at = $now WHERE id = $id AND status NOT IN ('done', 'failed', 'cancelled', 'stopped');",
                ("$status", status),
                ("$outcome", outcome),
                ("$report", report),
                ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                ("$id", jobId));
        }
    }

    /// <summary>
    /// Cancels a job that hasn't finished. A running one is stopped by JobService through its cancellation token.
    /// </summary>
    public bool Cancel(long jobId)
    {
        lock (databaseLock)
        {
            return Execute("UPDATE jobs SET status = 'cancelled', outcome = 'cancelled', finished_at = $now WHERE id = $id AND status IN ('queued', 'running');",
                ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                ("$id", jobId)) > 0;
        }
    }

    public void Dispose()
    {
        connection.Dispose();
    }

    private static List<Job> ReadJobs(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var jobs = new List<Job>();
        while (reader.Read())
        {
            jobs.Add(new Job(
                Id: reader.GetInt64(0),
                Kind: reader.GetString(1),
                Title: reader.GetString(2),
                Brief: reader.GetString(3),
                Status: reader.GetString(4),
                Outcome: reader.IsDBNull(5) ? null : reader.GetString(5),
                ConversationId: reader.IsDBNull(6) ? null : reader.GetString(6),
                CreatedAt: DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7)).ToLocalTime(),
                StartedAt: reader.IsDBNull(8) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(8)).ToLocalTime(),
                FinishedAt: reader.IsDBNull(9) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9)).ToLocalTime(),
                Engine: reader.IsDBNull(10) ? null : reader.GetString(10),
                ToolCalls: (int)reader.GetInt64(11),
                Attempts: (int)reader.GetInt64(12),
                Report: reader.IsDBNull(13) ? null : reader.GetString(13),
                Delivered: reader.GetInt64(14) != 0,
                GoalFolder: reader.IsDBNull(15) ? null : reader.GetString(15),
                GoalCheck: reader.IsDBNull(16) ? null : reader.GetString(16),
                GoalMaximumRounds: (int)reader.GetInt64(17),
                GoalMaximumMinutes: (int)reader.GetInt64(18),
                GoalRounds: (int)reader.GetInt64(19),
                LastCheckOutput: reader.IsDBNull(20) ? null : reader.GetString(20)));
        }

        return jobs;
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
