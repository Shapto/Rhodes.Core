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

    /// <summary>
    /// Paused by Shapto: not finished, not in the queue. Resume puts it back in the queue and it picks up where it was
    /// (a goal from its round count and notes).
    /// </summary>
    public const string Paused = "paused";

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
/// <summary>
/// A message Shapto sends to a running, waiting or paused job from the Closure B page.
/// </summary>
public sealed record JobMessage(string Text);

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
        // auto_approve: the job was started from an AUTO-APPROVE chat (or an IDE turn), so it runs without approval cards.
        // notice_seen: Shapto dismissed its "finished" notice. Jobs from before the column count as seen (DEFAULT 1);
        // new jobs are inserted with 0, so their notice waits until he dismisses it, however long that takes.
        AddColumnIfMissing("auto_approve", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing("notice_seen", "INTEGER NOT NULL DEFAULT 1");
        // When it was paused, so resuming can move the time budget's start forward by the paused time.
        AddColumnIfMissing("paused_at", "INTEGER");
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

    public long Create(string kind, string title, string brief, string? conversationId, string? goalFolder = null, string? goalCheck = null, int goalMaximumRounds = 0, int goalMaximumMinutes = 0, bool autoApprove = false)
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("""
            INSERT INTO jobs (kind, title, brief, conversation_id, created_at, goal_folder, goal_check, goal_maximum_rounds, goal_maximum_minutes, auto_approve, notice_seen)
            VALUES ($kind, $title, $brief, $conversationId, $now, $goalFolder, $goalCheck, $maximumRounds, $maximumMinutes, $autoApprove, 0);
            SELECT last_insert_rowid();
            """,
                ("$autoApprove", autoApprove ? 1 : 0),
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

    /// <summary>
    /// True when the job was started from an AUTO-APPROVE chat or an IDE turn: JobService runs it without approval cards.
    /// </summary>
    public bool IsAutoApproved(long jobId)
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("SELECT auto_approve FROM jobs WHERE id = $id;", ("$id", jobId));
            return Convert.ToInt64(command.ExecuteScalar() ?? 0L) != 0;
        }
    }

    /// <summary>
    /// Finished jobs whose notice Shapto hasn't dismissed yet, newest first: the chat page keeps showing them until he does,
    /// so a goal that finished at 3 a.m. is still there in the morning.
    /// </summary>
    public IReadOnlyList<Job> ListUnseenFinished(int limit)
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("SELECT " + JobColumns + " FROM jobs WHERE notice_seen = 0 AND status IN ('done', 'failed', 'cancelled', 'stopped') ORDER BY finished_at DESC LIMIT $limit;", ("$limit", limit));
            return ReadJobs(command);
        }
    }

    public bool MarkNoticeSeen(long jobId)
    {
        lock (databaseLock)
        {
            return Execute("UPDATE jobs SET notice_seen = 1 WHERE id = $id;", ("$id", jobId)) > 0;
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

    /// <summary>
    /// Pauses a waiting or running job. A running one is stopped by JobService through its cancellation token, and since
    /// it's no longer "running" by then, it isn't put back in the queue.
    /// </summary>
    public bool Pause(long jobId)
    {
        lock (databaseLock)
        {
            return Execute("UPDATE jobs SET status = 'paused', paused_at = $now WHERE id = $id AND status IN ('queued', 'running');",
                ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                ("$id", jobId)) > 0;
        }
    }

    /// <summary>
    /// Back in the queue after a pause. The paused time doesn't count against its time budget: started_at moves forward by it.
    /// </summary>
    public bool Resume(long jobId)
    {
        lock (databaseLock)
        {
            return Execute("""
            UPDATE jobs SET status = 'queued',
                started_at = CASE WHEN started_at IS NULL OR paused_at IS NULL THEN started_at ELSE started_at + ($now - paused_at) END,
                paused_at = NULL
            WHERE id = $id AND status = 'paused';
            """,
                ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                ("$id", jobId)) > 0;
        }
    }

    public string MessagesPath(long jobId) => Path.Combine(NotesFolder, $"{jobId}-messages.md");

    /// <summary>
    /// A message from Shapto for a job that hasn't finished. It's kept in its own file and shown in full at the top of every
    /// later round (it never scrolls out like old notes do), so it steers the rest of the job without restarting it.
    /// A team job also gets it in its channel, which both of them read.
    /// </summary>
    public void AddMessageFromShapto(long jobId, string kind, string messageText)
    {
        var stampedMessage = $"## {DateTimeOffset.Now:yyyy-MM-dd HH:mm}\n{messageText.Trim()}\n\n";
        lock (databaseLock)
        {
            File.AppendAllText(MessagesPath(jobId), stampedMessage);
            if (kind == JobKinds.Team)
            {
                File.AppendAllText(ChannelPath(jobId), "\n\n## Message from Shapto\n" + messageText.Trim() + "\n");
            }
        }
    }

    public string ReadMessagesFromShapto(long jobId)
    {
        var messagesPath = MessagesPath(jobId);
        return File.Exists(messagesPath) ? File.ReadAllText(messagesPath).Trim() : "";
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
            return Execute("UPDATE jobs SET status = 'cancelled', outcome = 'cancelled', finished_at = $now WHERE id = $id AND status IN ('queued', 'running', 'paused');",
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

    private void AddColumnIfMissing(string columnName, string columnDefinition)
    {
        using var command = CreateCommand("SELECT COUNT(*) FROM pragma_table_info('jobs') WHERE name = $name;", ("$name", columnName));
        if (Convert.ToInt64(command.ExecuteScalar()) == 0)
        {
            Execute($"ALTER TABLE jobs ADD COLUMN {columnName} {columnDefinition};");
        }
    }

    private int Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = CreateCommand(sql, parameters);
        return command.ExecuteNonQuery();
    }
}
