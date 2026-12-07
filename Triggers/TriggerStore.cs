using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Rhodes.Core.Triggers;

/// <summary>
/// Triggers and the log of their checks, in rhodes.db. A wake waiting for Closure is a run whose outcome is "queued",
/// so waiting wakes survive a core restart.
/// </summary>
public sealed class TriggerStore : IDisposable
{
    private const int MaximumStoredTextCharacters = 6000;
    private const int KeptRunsPerTrigger = 200;

    private const string TriggerColumns = "id, name, enabled, kind, settings, interval_minutes, check_on_wake, action, prompt, created_at, last_checked_at, last_state, last_text, last_fired_at, cursor";
    private const string RunColumns = "id, trigger_id, trigger_name, checked_at, state, fired, text, outcome, engine, tick_id";

    private readonly SqliteConnection connection;
    private readonly object databaseLock = new();

    public TriggerStore(string databasePath)
    {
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
        CREATE TABLE IF NOT EXISTS triggers (
            id                INTEGER PRIMARY KEY AUTOINCREMENT,
            name              TEXT NOT NULL,
            enabled           INTEGER NOT NULL DEFAULT 1,
            kind              TEXT NOT NULL,
            settings          TEXT NOT NULL DEFAULT '{}',
            interval_minutes  INTEGER NOT NULL DEFAULT 15,
            check_on_wake     INTEGER NOT NULL DEFAULT 1,
            action            TEXT NOT NULL DEFAULT 'wake',
            prompt            TEXT NOT NULL DEFAULT '',
            created_at        INTEGER NOT NULL,
            last_checked_at   INTEGER,
            last_state        TEXT,
            last_text         TEXT,
            last_fired_at     INTEGER,
            cursor            TEXT
        );
        """);
        Execute("""
        CREATE TABLE IF NOT EXISTS trigger_runs (
            id            INTEGER PRIMARY KEY AUTOINCREMENT,
            trigger_id    INTEGER NOT NULL,
            trigger_name  TEXT NOT NULL,
            checked_at    INTEGER NOT NULL,
            state         TEXT NOT NULL,
            fired         INTEGER NOT NULL DEFAULT 0,
            text          TEXT NOT NULL DEFAULT '',
            outcome       TEXT NOT NULL DEFAULT 'none',
            engine        TEXT,
            tick_id       INTEGER
        );
        """);
        Execute("CREATE INDEX IF NOT EXISTS trigger_runs_by_trigger ON trigger_runs (trigger_id, id);");
        Execute("CREATE INDEX IF NOT EXISTS trigger_runs_by_outcome ON trigger_runs (outcome);");
        // A wake that was running when the core stopped never finished: it goes back in the queue.
        Execute("UPDATE trigger_runs SET outcome = 'queued' WHERE outcome = 'running';");
    }

    public bool IsEmpty()
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("SELECT COUNT(*) FROM triggers;");
            return Convert.ToInt64(command.ExecuteScalar()) == 0;
        }
    }

    public IReadOnlyList<TriggerDefinition> List()
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("SELECT " + TriggerColumns + " FROM triggers ORDER BY name COLLATE NOCASE;");
            return ReadTriggers(command);
        }
    }

    public TriggerDefinition? Get(long triggerId)
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("SELECT " + TriggerColumns + " FROM triggers WHERE id = $id;", ("$id", triggerId));
            return ReadTriggers(command).FirstOrDefault();
        }
    }

    public long Create(TriggerInput input)
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("""
            INSERT INTO triggers (name, enabled, kind, settings, interval_minutes, check_on_wake, action, prompt, created_at)
            VALUES ($name, $enabled, $kind, $settings, $interval, $onWake, $action, $prompt, $now);
            SELECT last_insert_rowid();
            """, InputParameters(input).Append(("$now", (object?)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())).ToArray());
            return Convert.ToInt64(command.ExecuteScalar());
        }
    }

    /// <summary>
    /// Saves changes. When the kind or its settings change, what the check remembered (cursor, last state) no longer
    /// applies, so it starts fresh: a log watch moved to another file mustn't fire on that file's whole history.
    /// </summary>
    public bool Update(long triggerId, TriggerInput input)
    {
        lock (databaseLock)
        {
            var existing = Get(triggerId);
            if (existing is null)
            {
                return false;
            }

            var checkChanged = existing.Kind != input.Kind || existing.Settings.ToJsonString() != (input.Settings ?? new JsonObject()).ToJsonString();
            var resetClause = checkChanged ? ", cursor = NULL, last_state = NULL, last_text = NULL" : "";
            Execute("""
            UPDATE triggers SET name = $name, enabled = $enabled, kind = $kind, settings = $settings, interval_minutes = $interval,
                                check_on_wake = $onWake, action = $action, prompt = $prompt
            """ + resetClause + " WHERE id = $id;", InputParameters(input).Append(("$id", (object?)triggerId)).ToArray());
            return true;
        }
    }

    public bool Delete(long triggerId)
    {
        lock (databaseLock)
        {
            Execute("DELETE FROM trigger_runs WHERE trigger_id = $id AND outcome <> 'queued';", ("$id", triggerId));
            Execute("UPDATE trigger_runs SET outcome = 'dropped' WHERE trigger_id = $id AND outcome = 'queued';", ("$id", triggerId));
            return Execute("DELETE FROM triggers WHERE id = $id;", ("$id", triggerId)) > 0;
        }
    }

    /// <summary>
    /// Stores one check's result on the trigger and in the log, and returns the run's id. A check that failed to run
    /// (haven didn't answer) keeps the trigger's last real state, so a full disk that was already reported isn't
    /// reported again just because one check in between couldn't reach haven.
    /// </summary>
    public long RecordCheck(TriggerDefinition trigger, DateTimeOffset checkedAt, TriggerCheckResult result, bool fired, string outcome)
    {
        var storedText = result.Text.Length > MaximumStoredTextCharacters ? result.Text[..MaximumStoredTextCharacters] + "\n[…]" : result.Text;
        var checkedMilliseconds = checkedAt.ToUnixTimeMilliseconds();
        lock (databaseLock)
        {
            Execute("""
            UPDATE triggers SET last_checked_at = $checkedAt,
                                last_state = CASE WHEN $state = 'error' THEN last_state ELSE $state END,
                                last_text = CASE WHEN $state = 'error' THEN 'check failed: ' || $text ELSE $text END,
                                cursor = $cursor,
                                last_fired_at = CASE WHEN $fired = 1 THEN $checkedAt ELSE last_fired_at END
            WHERE id = $id;
            """,
                ("$checkedAt", checkedMilliseconds),
                ("$state", result.State),
                ("$text", storedText),
                ("$cursor", result.Cursor),
                ("$fired", fired ? 1 : 0),
                ("$id", trigger.Id));
            using var insertCommand = CreateCommand("""
            INSERT INTO trigger_runs (trigger_id, trigger_name, checked_at, state, fired, text, outcome)
            VALUES ($triggerId, $name, $checkedAt, $state, $fired, $text, $outcome);
            SELECT last_insert_rowid();
            """,
                ("$triggerId", trigger.Id),
                ("$name", trigger.Name),
                ("$checkedAt", checkedMilliseconds),
                ("$state", result.State),
                ("$fired", fired ? 1 : 0),
                ("$text", storedText),
                ("$outcome", outcome));
            var runId = Convert.ToInt64(insertCommand.ExecuteScalar());
            // Quiet checks pile up fastest; the log keeps the newest few hundred per trigger, and every waiting wake.
            Execute("""
            DELETE FROM trigger_runs WHERE trigger_id = $triggerId AND outcome <> 'queued'
              AND id NOT IN (SELECT id FROM trigger_runs WHERE trigger_id = $triggerId ORDER BY id DESC LIMIT $keep);
            """,
                ("$triggerId", trigger.Id),
                ("$keep", KeptRunsPerTrigger));
            return runId;
        }
    }

    /// <summary>
    /// A run Shapto started by hand (WAKE NOW): logged like a fired check, but the trigger's own state is left alone.
    /// </summary>
    public long AddManualRun(TriggerDefinition trigger, string text)
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("""
            INSERT INTO trigger_runs (trigger_id, trigger_name, checked_at, state, fired, text, outcome)
            VALUES ($triggerId, $name, $checkedAt, 'manual', 1, $text, 'none');
            SELECT last_insert_rowid();
            """,
                ("$triggerId", trigger.Id),
                ("$name", trigger.Name),
                ("$checkedAt", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                ("$text", text));
            return Convert.ToInt64(command.ExecuteScalar());
        }
    }

    /// <summary>
    /// Puts a fired run in the queue for Closure, unless the same trigger already has a wake waiting: then the new finding
    /// is added to that one (she gets one wake about it, with everything), and this run is marked merged. Returns the waiting run's id.
    /// </summary>
    public long EnqueueOrMerge(long runId, long triggerId, string text)
    {
        lock (databaseLock)
        {
            using var findCommand = CreateCommand("SELECT id FROM trigger_runs WHERE trigger_id = $triggerId AND outcome = 'queued' AND id <> $runId ORDER BY id LIMIT 1;",
                ("$triggerId", triggerId),
                ("$runId", runId));
            if (findCommand.ExecuteScalar() is long waitingRunId)
            {
                Execute("UPDATE trigger_runs SET text = substr(text || char(10) || char(10) || 'Then: ' || $text, 1, $maximum) WHERE id = $id;",
                    ("$text", text),
                    ("$maximum", MaximumStoredTextCharacters),
                    ("$id", waitingRunId));
                Execute("UPDATE trigger_runs SET outcome = 'merged' WHERE id = $id;", ("$id", runId));
                return waitingRunId;
            }

            Execute("UPDATE trigger_runs SET outcome = 'queued' WHERE id = $id;", ("$id", runId));
            return runId;
        }
    }

    /// <summary>
    /// Wakes waiting for Closure, oldest first, with their trigger's current prompt.
    /// </summary>
    public IReadOnlyList<TriggerWake> ListQueuedWakes()
    {
        lock (databaseLock)
        {
            using var command = CreateCommand("""
            SELECT trigger_runs.id, trigger_runs.trigger_id, trigger_runs.trigger_name, COALESCE(triggers.prompt, ''), trigger_runs.text, trigger_runs.checked_at, COALESCE(triggers.kind, '')
            FROM trigger_runs LEFT JOIN triggers ON triggers.id = trigger_runs.trigger_id
            WHERE trigger_runs.outcome = 'queued'
            ORDER BY trigger_runs.id;
            """);
            using var reader = command.ExecuteReader();
            var wakes = new List<TriggerWake>();
            while (reader.Read())
            {
                wakes.Add(new TriggerWake(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)).ToLocalTime(), reader.GetString(6)));
            }

            return wakes;
        }
    }

    public void SetRunOutcome(long runId, string outcome, string? engine = null, long? tickId = null)
    {
        lock (databaseLock)
        {
            Execute("UPDATE trigger_runs SET outcome = $outcome, engine = COALESCE($engine, engine), tick_id = COALESCE($tickId, tick_id) WHERE id = $id;",
                ("$outcome", outcome),
                ("$engine", engine),
                ("$tickId", tickId),
                ("$id", runId));
        }
    }

    public IReadOnlyList<TriggerRun> ListRuns(int limit, long? triggerId, bool firedOnly)
    {
        lock (databaseLock)
        {
            var whereClause = (triggerId is null ? "1 = 1" : "trigger_id = $triggerId") + (firedOnly ? " AND fired = 1" : "");
            using var command = CreateCommand("SELECT " + RunColumns + " FROM trigger_runs WHERE " + whereClause + " ORDER BY id DESC LIMIT $limit;",
                ("$triggerId", triggerId),
                ("$limit", limit));
            using var reader = command.ExecuteReader();
            var runs = new List<TriggerRun>();
            while (reader.Read())
            {
                runs.Add(new TriggerRun(
                    Id: reader.GetInt64(0),
                    TriggerId: reader.GetInt64(1),
                    TriggerName: reader.GetString(2),
                    CheckedAt: DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)).ToLocalTime(),
                    State: reader.GetString(4),
                    Fired: reader.GetInt64(5) != 0,
                    Text: reader.GetString(6),
                    Outcome: reader.GetString(7),
                    Engine: reader.IsDBNull(8) ? null : reader.GetString(8),
                    TickId: reader.IsDBNull(9) ? null : reader.GetInt64(9)));
            }

            return runs;
        }
    }

    public void Dispose()
    {
        connection.Dispose();
    }

    private static IEnumerable<(string Name, object? Value)> InputParameters(TriggerInput input)
    {
        return
        [
            ("$name", input.Name.Trim()),
            ("$enabled", input.Enabled ? 1 : 0),
            ("$kind", input.Kind),
            ("$settings", (input.Settings ?? new JsonObject()).ToJsonString()),
            ("$interval", Math.Clamp(input.IntervalMinutes, 1, 10080)),
            ("$onWake", input.CheckOnWake ? 1 : 0),
            ("$action", input.Action),
            ("$prompt", (input.Prompt ?? "").Trim()),
        ];
    }

    private static List<TriggerDefinition> ReadTriggers(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var triggers = new List<TriggerDefinition>();
        while (reader.Read())
        {
            JsonObject settings;
            try
            {
                settings = JsonNode.Parse(reader.GetString(4)) as JsonObject ?? new JsonObject();
            }
            catch (System.Text.Json.JsonException)
            {
                settings = new JsonObject();
            }

            triggers.Add(new TriggerDefinition(
                Id: reader.GetInt64(0),
                Name: reader.GetString(1),
                Enabled: reader.GetInt64(2) != 0,
                Kind: reader.GetString(3),
                Settings: settings,
                IntervalMinutes: (int)reader.GetInt64(5),
                CheckOnWake: reader.GetInt64(6) != 0,
                Action: reader.GetString(7),
                Prompt: reader.GetString(8),
                CreatedAt: DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9)).ToLocalTime(),
                LastCheckedAt: reader.IsDBNull(10) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(10)).ToLocalTime(),
                LastState: reader.IsDBNull(11) ? null : reader.GetString(11),
                LastText: reader.IsDBNull(12) ? null : reader.GetString(12),
                LastFiredAt: reader.IsDBNull(13) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(13)).ToLocalTime(),
                Cursor: reader.IsDBNull(14) ? null : reader.GetString(14)));
        }

        return triggers;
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
