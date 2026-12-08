using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rhodes.Core.Memory
{

    /// <summary>
    /// The memory types from the design doc, stored in the closure_memory_meta side table.
    /// </summary>
    public static class MemoryTypes
    {
        public const string Fact = "fact";
        public const string Preference = "preference";
        public const string Project = "project";
        public const string Event = "event";
        public const string Persona = "persona";
        public const string Archive = "archive";

        public static readonly IReadOnlySet<string> All = new HashSet<string> { Fact, Preference, Project, Event, Persona, Archive };
    }

    /// <summary>
    /// One memory: the original khtsly row plus Closure's type from the side table.
    /// </summary>
    public sealed record MemoryRecord(
        string Id,
        string Content,
        string Type,
        string LegacyCategory,
        IReadOnlyList<string> Tags,
        double Confidence,
        string Source,
        string Scope,
        string? Project,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        DateTimeOffset LastAccessedAt,
        int AccessCount,
        bool NeedsReview);

    /// <summary>
    /// A keyword search result. KeywordScore is the negated bm25 rank, so higher means a better match.
    /// </summary>
    public sealed record MemorySearchHit(MemoryRecord Memory, double KeywordScore);

    /// <summary>
    /// One page of the dashboard's memory list, plus how many memories match in total.
    /// </summary>
    public sealed record MemoryPage(IReadOnlyList<MemoryRecord> Memories, long Total);

    /// <summary>
    /// Counts for the dashboard: all memories, per type, flagged for review, and saved in the last 7 days.
    /// </summary>
    public sealed record MemoryStatistics(long Total, IReadOnlyDictionary<string, long> ByType, long NeedsReview, long SavedThisWeek);

    /// <summary>
    /// One row of the import breakdown: how many memories share an old category, source and review flag.
    /// </summary>
    public sealed record MemoryBreakdownRow(string Category, string Source, bool NeedsReview, long Count);

    /// <summary>
    /// The kinds of change Closure can make to a memory that already exists.
    /// </summary>
    public static class MemoryChangeKinds
    {
        /// <summary>
        /// A new memory replaced the old one; the old one was archived as history.
        /// </summary>
        public const string Update = "update";

        /// <summary>
        /// A new memory replaced the old one, and the old one was moved to the trash because it was never true.
        /// </summary>
        public const string Correct = "correct";

        /// <summary>
        /// The memory was moved to the trash.
        /// </summary>
        public const string Forget = "forget";

        /// <summary>
        /// The memory tidy merged this memory and others into a new one; the old ones were archived. One change is logged per
        /// old memory, all with the same NewMemoryId, and undoing any of them undoes the whole merge.
        /// </summary>
        public const string Merge = "merge";

        /// <summary>
        /// The memory tidy archived the memory as outdated: still searchable, never injected.
        /// </summary>
        public const string Archive = "archive";

        /// <summary>
        /// The memory tidy changed the memory's type. NewContent holds the new type.
        /// </summary>
        public const string Retype = "retype";
    }

    /// <summary>
    /// One logged change to an existing memory, with everything needed to undo it.
    /// NewMemoryId and NewContent are null for a forget; UndoneAt is null until it's undone.
    /// </summary>
    public sealed record MemoryChange(
        long Id,
        string Kind,
        string MemoryId,
        string? NewMemoryId,
        string OldContent,
        string OldType,
        string? NewContent,
        string Reason,
        string ChangedBy,
        DateTimeOffset ChangedAt,
        DateTimeOffset? UndoneAt);

    /// <summary>
    /// Thrown when a change can't be made or undone; the message says why, in words for Closure or Shapto.
    /// </summary>
    public sealed class MemoryChangeException(string message) : Exception(message);

    /// <summary>
    /// Reads and writes memory.db in place. The khtsly memories table keeps its exact shape;
    /// everything Closure adds lives in closure_* side tables, and no triggers touch memories,
    /// so the old plugin can still open the file if we ever roll back.
    /// </summary>
    public sealed class MemoryStore : IDisposable
    {
        private const int MaximumContentLength = 4000;
        private const int MaximumTagsPerMemory = 10;
        private const int MaximumTagLength = 50;
        private const int MaximumQueryWords = 32;

        private const string MemoryColumns = """
        memories.id, memories.content, memories.category, memories.tags, memories.confidence,
        memories.source, memories.scope, memories.project, memories.created_at, memories.updated_at,
        memories.last_accessed_at, memories.access_count,
        closure_memory_meta.type, closure_memory_meta.needs_review
        """;

        private const string BackfillMetaSql = """
        INSERT OR IGNORE INTO closure_memory_meta (memory_id, type, needs_review, imported_category)
        SELECT id,
               CASE category
                   WHEN 'fact' THEN 'fact'
                   WHEN 'preference' THEN 'preference'
                   WHEN 'instruction' THEN 'preference'
                   WHEN 'project' THEN 'project'
                   WHEN 'context' THEN 'event'
                   ELSE 'fact'
               END,
               CASE WHEN category IN ('note', 'context', 'relationship') OR source = 'ai-extracted' THEN 1 ELSE 0 END,
               category
        FROM memories;
        """;

        private static readonly JsonSerializerOptions TagJsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private static readonly HashSet<string> StopWords =
        [
            "the", "and", "or", "for", "to", "of", "in", "on", "at", "is", "are", "was", "were", "be", "been", "it", "its",
            "this", "that", "these", "those", "with", "from", "by", "as", "an", "if", "so", "but", "not", "no", "yes",
            "what", "how", "why", "when", "where", "who", "which", "do", "does", "did", "done", "can", "could", "would", "should", "will",
            "my", "your", "you", "me", "we", "us", "our", "they", "them", "their", "he", "she", "his", "her", "him", "im", "ive", "dont",
            "hey", "hi", "hello", "ok", "okay", "yeah", "yep", "thanks", "thank", "please", "lol",
            "first", "last", "new", "old", "ever", "never", "just", "really", "very", "much", "more", "most", "some", "any", "all",
            "now", "today", "then", "again", "still", "also", "too", "here", "there", "about", "like", "thing", "things", "stuff",
            "get", "got", "make", "made", "want", "need", "know", "think", "see", "look", "go", "going", "use", "using", "good", "bad",
        ];

        private readonly SqliteConnection connection;
        private readonly object databaseLock = new();

        /// <summary>
        /// Opens an existing memory.db. Never creates one: a wrong path throws instead of starting her memory empty.
        /// </summary>
        public MemoryStore(string databasePath)
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWrite,
            }.ToString();

            connection = new SqliteConnection(connectionString);
            connection.Open();
            Execute(null, "PRAGMA journal_mode = WAL;");
            Execute(null, "PRAGMA busy_timeout = 5000;");
            EnsureMemoriesTableExists();
            EnsureSideTables();
            RebuildSearchIndex();
        }

        /// <summary>
        /// Fills in types for rows Closure hasn't seen yet and rebuilds the keyword index from scratch.
        /// Runs on startup, so rows added or deleted while the core was off are picked up.
        /// </summary>
        public void RebuildSearchIndex()
        {
            lock (databaseLock)
            {
                using var transaction = connection.BeginTransaction();
                Execute(transaction, BackfillMetaSql);
                Execute(transaction, "DELETE FROM closure_memory_meta WHERE memory_id NOT IN (SELECT id FROM memories);");
                Execute(transaction, "DELETE FROM closure_memory_search;");
                Execute(transaction, "INSERT INTO closure_memory_search (memory_id, content, tags) SELECT id, content, tags FROM memories;");
                transaction.Commit();
            }
        }

        /// <summary>
        /// Saves a new memory and returns its id. The legacy category is filled in too, so the row
        /// still makes sense to the old plugin after a rollback.
        /// </summary>
        public string Save(string content, string type, IEnumerable<string> tags, double confidence, string source, string? supersedesId = null)
        {
            lock (databaseLock)
            {
                using var transaction = connection.BeginTransaction();
                var memoryId = InsertMemory(transaction, content, type, tags, confidence, source, supersedesId);
                transaction.Commit();
                return memoryId;
            }
        }

        /// <summary>
        /// Inserts one memory with its side-table rows inside the caller's transaction and returns its id.
        /// The caller holds databaseLock.
        /// </summary>
        private string InsertMemory(SqliteTransaction transaction, string content, string type, IEnumerable<string> tags, double confidence, string source, string? supersedesId)
        {
            if (!MemoryTypes.All.Contains(type))
            {
                throw new ArgumentException($"Unknown memory type '{type}'.", nameof(type));
            }

            var trimmedContent = content.Trim();
            var storedContent = trimmedContent.Length > MaximumContentLength ? trimmedContent[..MaximumContentLength] : trimmedContent;
            var cleanedTags = tags
                .Select(tag => tag.Trim().ToLowerInvariant())
                .Where(tag => tag.Length > 0)
                .Select(tag => tag.Length > MaximumTagLength ? tag[..MaximumTagLength] : tag)
                .Distinct()
                .Take(MaximumTagsPerMemory)
                .ToList();
            var tagsJson = JsonSerializer.Serialize(cleanedTags, TagJsonOptions);
            var legacyCategory = type switch
            {
                MemoryTypes.Event => "context",
                MemoryTypes.Persona or MemoryTypes.Archive => "note",
                _ => type,
            };
            var memoryId = GenerateMemoryId();
            var nowMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            Execute(transaction, """
            INSERT INTO memories (id, content, category, tags, confidence, source, scope, project,
                                  created_at, updated_at, last_accessed_at, access_count, supersedes)
            VALUES ($id, $content, $category, $tags, $confidence, $source, 'global', NULL,
                    $now, $now, $now, 0, $supersedes);
            """,
                ("$id", memoryId),
                ("$content", storedContent),
                ("$category", legacyCategory),
                ("$tags", tagsJson),
                ("$confidence", Math.Clamp(confidence, 0.0, 1.0)),
                ("$source", source),
                ("$now", nowMilliseconds),
                ("$supersedes", supersedesId));
            Execute(transaction, "INSERT INTO closure_memory_meta (memory_id, type, needs_review) VALUES ($id, $type, 0);",
                ("$id", memoryId),
                ("$type", type));
            Execute(transaction, "INSERT INTO closure_memory_search (memory_id, content, tags) VALUES ($id, $content, $tags);",
                ("$id", memoryId),
                ("$content", storedContent),
                ("$tags", tagsJson));

            return memoryId;
        }

        /// <summary>
        /// Replaces one memory with new text in a single transaction and logs the change so it can be undone.
        /// With oldWasWrong the old memory goes to the trash (it was never true, so it shouldn't linger as history);
        /// otherwise it's archived like any superseded memory. Tags carry over; type carries over unless newType is given.
        /// </summary>
        public MemoryChange UpdateWithHistory(string memoryId, string newContent, string? newType, string reason, bool oldWasWrong, string changedBy)
        {
            lock (databaseLock)
            {
                var oldMemory = GetLiveMemory(memoryId);
                var type = newType ?? oldMemory.Type;
                var oldNeedsReview = GetNeedsReview(memoryId);

                using var transaction = connection.BeginTransaction();
                var newMemoryId = InsertMemory(transaction, newContent, type, oldMemory.Tags, 1.0, "closure-edit", memoryId);
                if (oldWasWrong)
                {
                    MoveToTrash(transaction, memoryId);
                }
                else
                {
                    Execute(transaction, "UPDATE closure_memory_meta SET type = 'archive', needs_review = 0 WHERE memory_id = $id;", ("$id", memoryId));
                }

                var storedNewContent = ReadContent(transaction, newMemoryId);
                var changeId = InsertChange(transaction, oldWasWrong ? MemoryChangeKinds.Correct : MemoryChangeKinds.Update, oldMemory, oldNeedsReview, newMemoryId, storedNewContent, reason, changedBy);
                transaction.Commit();
                return GetChange(changeId)!;
            }
        }

        /// <summary>
        /// Moves a memory to the trash and logs it, so "forget that" takes it out of everything she sees
        /// while one UNDO still brings it back exactly as it was.
        /// </summary>
        public MemoryChange ForgetWithHistory(string memoryId, string reason, string changedBy)
        {
            lock (databaseLock)
            {
                var oldMemory = GetLiveMemory(memoryId);
                var oldNeedsReview = GetNeedsReview(memoryId);

                using var transaction = connection.BeginTransaction();
                MoveToTrash(transaction, memoryId);
                var changeId = InsertChange(transaction, MemoryChangeKinds.Forget, oldMemory, oldNeedsReview, null, null, reason, changedBy);
                transaction.Commit();
                return GetChange(changeId)!;
            }
        }

        /// <summary>
        /// Merges memories into one new memory in a single transaction: the new one points at the first old one through
        /// supersedes, the old ones are archived, and each is logged so UNDO brings them all back.
        /// Throws MemoryChangeException when one of them isn't a current memory any more.
        /// </summary>
        public IReadOnlyList<MemoryChange> MergeWithHistory(IReadOnlyList<string> memoryIds, string content, string type, string reason, string changedBy)
        {
            lock (databaseLock)
            {
                var oldMemories = memoryIds.Select(GetLiveMemory).ToList();
                var oldNeedsReview = memoryIds.Select(GetNeedsReview).ToList();
                var mergedTags = oldMemories.SelectMany(memory => memory.Tags).Distinct().ToList();

                using var transaction = connection.BeginTransaction();
                var newMemoryId = InsertMemory(transaction, content, type, mergedTags, 1.0, changedBy, memoryIds[0]);
                var storedNewContent = ReadContent(transaction, newMemoryId);
                var changeIds = new List<long>();
                for (var memoryIndex = 0; memoryIndex < oldMemories.Count; memoryIndex++)
                {
                    Execute(transaction, "UPDATE closure_memory_meta SET type = 'archive', needs_review = 0 WHERE memory_id = $id;", ("$id", oldMemories[memoryIndex].Id));
                    changeIds.Add(InsertChange(transaction, MemoryChangeKinds.Merge, oldMemories[memoryIndex], oldNeedsReview[memoryIndex], newMemoryId, storedNewContent, reason, changedBy));
                }

                transaction.Commit();
                return changeIds.Select(changeId => GetChange(changeId)!).ToList();
            }
        }

        /// <summary>
        /// Archives a current memory (outdated, or contradicted by a newer one) and logs it so UNDO restores its type.
        /// </summary>
        public MemoryChange ArchiveWithHistory(string memoryId, string reason, string changedBy)
        {
            lock (databaseLock)
            {
                var oldMemory = GetLiveMemory(memoryId);
                var oldNeedsReview = GetNeedsReview(memoryId);
                using var transaction = connection.BeginTransaction();
                Execute(transaction, "UPDATE closure_memory_meta SET type = 'archive', needs_review = 0 WHERE memory_id = $id;", ("$id", memoryId));
                var changeId = InsertChange(transaction, MemoryChangeKinds.Archive, oldMemory, oldNeedsReview, null, null, reason, changedBy);
                transaction.Commit();
                return GetChange(changeId)!;
            }
        }

        /// <summary>
        /// Gives a current memory another type and logs it so UNDO restores the old one.
        /// </summary>
        public MemoryChange RetypeWithHistory(string memoryId, string newType, string reason, string changedBy)
        {
            if (!MemoryTypes.All.Contains(newType) || newType == MemoryTypes.Archive)
            {
                throw new MemoryChangeException($"\"{newType}\" isn't a type a memory can be given here.");
            }

            lock (databaseLock)
            {
                var oldMemory = GetLiveMemory(memoryId);
                var oldNeedsReview = GetNeedsReview(memoryId);
                using var transaction = connection.BeginTransaction();
                Execute(transaction, "UPDATE closure_memory_meta SET type = $type, needs_review = 0 WHERE memory_id = $id;", ("$type", newType), ("$id", memoryId));
                var changeId = InsertChange(transaction, MemoryChangeKinds.Retype, oldMemory, oldNeedsReview, null, newType, reason, changedBy);
                transaction.Commit();
                return GetChange(changeId)!;
            }
        }

        /// <summary>
        /// Puts things back the way they were before a change. An update can only be undone while its new memory
        /// is still current: if that one was changed again, the later change has to be undone first.
        /// </summary>
        public MemoryChange UndoChange(long changeId)
        {
            lock (databaseLock)
            {
                var change = GetChange(changeId) ?? throw new MemoryChangeException($"There's no memory change {changeId}.");
                if (change.UndoneAt is not null)
                {
                    throw new MemoryChangeException("That change was already undone.");
                }

                if (change.Kind is MemoryChangeKinds.Archive or MemoryChangeKinds.Retype or MemoryChangeKinds.Merge)
                {
                    UndoTidyChange(change);
                    return GetChange(changeId)!;
                }

                if (change.NewMemoryId is not null)
                {
                    var newMemoryIsCurrent = GetByIds([change.NewMemoryId]).Any(memory => memory.Type != MemoryTypes.Archive);
                    if (!newMemoryIsCurrent)
                    {
                        throw new MemoryChangeException("The memory this change wrote was changed again since. Undo the later change first.");
                    }
                }

                if (change.Kind == MemoryChangeKinds.Update && GetByIds([change.MemoryId]).Count == 0)
                {
                    throw new MemoryChangeException("The old memory was deleted since (on the dashboard or by a review), so there's nothing to go back to.");
                }

                var oldNeedsReview = ReadOldNeedsReview(changeId);
                using var transaction = connection.BeginTransaction();
                if (change.NewMemoryId is not null)
                {
                    DeleteEverywhere(transaction, change.NewMemoryId);
                }

                if (change.Kind == MemoryChangeKinds.Update)
                {
                    Execute(transaction, "UPDATE closure_memory_meta SET type = $type, needs_review = $needsReview WHERE memory_id = $id;",
                        ("$type", change.OldType),
                        ("$needsReview", oldNeedsReview ? 1 : 0),
                        ("$id", change.MemoryId));
                }
                else
                {
                    RestoreFromTrash(transaction, change.MemoryId, change.OldType, oldNeedsReview);
                }

                Execute(transaction, "UPDATE closure_memory_changes SET undone_at = $now WHERE id = $id;",
                    ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                    ("$id", changeId));
                transaction.Commit();
                return GetChange(changeId)!;
            }
        }

        /// <summary>
        /// Undoes one of the memory tidy's changes: an archive or retype gets its old type back; a merge deletes the merged
        /// memory and brings every memory that went into it back. The caller holds databaseLock.
        /// </summary>
        private void UndoTidyChange(MemoryChange change)
        {
            var changesToUndo = new List<MemoryChange> { change };
            if (change.Kind == MemoryChangeKinds.Merge)
            {
                if (change.NewMemoryId is null || !GetByIds([change.NewMemoryId]).Any(memory => memory.Type != MemoryTypes.Archive))
                {
                    throw new MemoryChangeException("The merged memory was changed again since. Undo the later change first.");
                }

                using var siblingCommand = CreateCommand(null, "SELECT " + ChangeColumns + " FROM closure_memory_changes WHERE kind = $kind AND new_memory_id = $newMemoryId AND undone_at IS NULL;",
                    ("$kind", MemoryChangeKinds.Merge),
                    ("$newMemoryId", change.NewMemoryId));
                changesToUndo = ReadAllChanges(siblingCommand);
            }

            if (changesToUndo.Any(changeToUndo => GetByIds([changeToUndo.MemoryId]).Count == 0))
            {
                throw new MemoryChangeException("A memory this change touched was deleted since, so there's nothing to go back to.");
            }

            // Read before the transaction: a command outside it can't run while it's open.
            var oldNeedsReviewByChange = changesToUndo.ToDictionary(changeToUndo => changeToUndo.Id, changeToUndo => ReadOldNeedsReview(changeToUndo.Id));
            using var transaction = connection.BeginTransaction();
            if (change.Kind == MemoryChangeKinds.Merge)
            {
                DeleteEverywhere(transaction, change.NewMemoryId!);
            }

            foreach (var changeToUndo in changesToUndo)
            {
                Execute(transaction, "UPDATE closure_memory_meta SET type = $type, needs_review = $needsReview WHERE memory_id = $id;",
                    ("$type", changeToUndo.OldType),
                    ("$needsReview", oldNeedsReviewByChange[changeToUndo.Id] ? 1 : 0),
                    ("$id", changeToUndo.MemoryId));
                Execute(transaction, "UPDATE closure_memory_changes SET undone_at = $now WHERE id = $id;",
                    ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                    ("$id", changeToUndo.Id));
            }

            transaction.Commit();
        }

        /// <summary>
        /// The newest logged changes first, for the dashboard.
        /// </summary>
        public IReadOnlyList<MemoryChange> ListChanges(int limit)
        {
            lock (databaseLock)
            {
                using var command = CreateCommand(null, "SELECT " + ChangeColumns + " FROM closure_memory_changes ORDER BY id DESC LIMIT $limit;", ("$limit", limit));
                return ReadAllChanges(command);
            }
        }

        public MemoryChange? GetChange(long changeId)
        {
            lock (databaseLock)
            {
                using var command = CreateCommand(null, "SELECT " + ChangeColumns + " FROM closure_memory_changes WHERE id = $id;", ("$id", changeId));
                return ReadAllChanges(command).FirstOrDefault();
            }
        }

        private const string ChangeColumns = "id, kind, memory_id, new_memory_id, old_content, old_type, new_content, reason, changed_by, changed_at, undone_at";

        private static List<MemoryChange> ReadAllChanges(SqliteCommand command)
        {
            using var reader = command.ExecuteReader();
            var changes = new List<MemoryChange>();
            while (reader.Read())
            {
                changes.Add(new MemoryChange(
                    Id: reader.GetInt64(0),
                    Kind: reader.GetString(1),
                    MemoryId: reader.GetString(2),
                    NewMemoryId: reader.IsDBNull(3) ? null : reader.GetString(3),
                    OldContent: reader.GetString(4),
                    OldType: reader.GetString(5),
                    NewContent: reader.IsDBNull(6) ? null : reader.GetString(6),
                    Reason: reader.GetString(7),
                    ChangedBy: reader.GetString(8),
                    ChangedAt: DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9)),
                    UndoneAt: reader.IsDBNull(10) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(10))));
            }

            return changes;
        }

        /// <summary>
        /// The memory as it is now, or an explanation of why it can't be changed: unknown id, or already archived
        /// (then the memory that replaced it is named, so she changes that one instead).
        /// </summary>
        private MemoryRecord GetLiveMemory(string memoryId)
        {
            var memory = GetByIds([memoryId]).FirstOrDefault() ?? throw new MemoryChangeException($"There's no memory with id {memoryId}. It may have been forgotten already; search_memory again for the current one.");
            if (memory.Type == MemoryTypes.Archive)
            {
                using var command = CreateCommand(null, "SELECT id FROM memories WHERE supersedes = $id ORDER BY created_at DESC LIMIT 1;", ("$id", memoryId));
                var replacementId = command.ExecuteScalar() as string;
                var pointer = replacementId is null ? "" : $" It was replaced by {replacementId}.";
                throw new MemoryChangeException($"Memory {memoryId} is archived history, not a current memory.{pointer} Change the current one instead.");
            }

            return memory;
        }

        private bool GetNeedsReview(string memoryId)
        {
            using var command = CreateCommand(null, "SELECT needs_review FROM closure_memory_meta WHERE memory_id = $id;", ("$id", memoryId));
            return Convert.ToInt64(command.ExecuteScalar() ?? 0L) != 0;
        }

        private bool ReadOldNeedsReview(long changeId)
        {
            using var command = CreateCommand(null, "SELECT old_needs_review FROM closure_memory_changes WHERE id = $id;", ("$id", changeId));
            return Convert.ToInt64(command.ExecuteScalar() ?? 0L) != 0;
        }

        private string ReadContent(SqliteTransaction transaction, string memoryId)
        {
            using var command = CreateCommand(transaction, "SELECT content FROM memories WHERE id = $id;", ("$id", memoryId));
            return (string)command.ExecuteScalar()!;
        }

        private long InsertChange(SqliteTransaction transaction, string kind, MemoryRecord oldMemory, bool oldNeedsReview, string? newMemoryId, string? newContent, string reason, string changedBy)
        {
            using var command = CreateCommand(transaction, """
            INSERT INTO closure_memory_changes (kind, memory_id, new_memory_id, old_content, old_type, old_needs_review, new_content, reason, changed_by, changed_at)
            VALUES ($kind, $memoryId, $newMemoryId, $oldContent, $oldType, $oldNeedsReview, $newContent, $reason, $changedBy, $now);
            SELECT last_insert_rowid();
            """,
                ("$kind", kind),
                ("$memoryId", oldMemory.Id),
                ("$newMemoryId", newMemoryId),
                ("$oldContent", oldMemory.Content),
                ("$oldType", oldMemory.Type),
                ("$oldNeedsReview", oldNeedsReview ? 1 : 0),
                ("$newContent", newContent),
                ("$reason", reason),
                ("$changedBy", changedBy),
                ("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            return Convert.ToInt64(command.ExecuteScalar());
        }

        /// <summary>
        /// Copies the khtsly row into closure_memory_trash unchanged (same columns, whatever they are), then removes it
        /// everywhere. The trash table is a copy of the memories table's shape, so the row goes back with every column intact.
        /// </summary>
        private void MoveToTrash(SqliteTransaction transaction, string memoryId)
        {
            Execute(transaction, "DELETE FROM closure_memory_trash WHERE id = $id;", ("$id", memoryId));
            Execute(transaction, "INSERT INTO closure_memory_trash SELECT * FROM memories WHERE id = $id;", ("$id", memoryId));
            DeleteEverywhere(transaction, memoryId);
        }

        private void RestoreFromTrash(SqliteTransaction transaction, string memoryId, string type, bool needsReview)
        {
            var restoredRows = Execute(transaction, "INSERT INTO memories SELECT * FROM closure_memory_trash WHERE id = $id;", ("$id", memoryId));
            if (restoredRows == 0)
            {
                throw new MemoryChangeException($"Memory {memoryId} isn't in the trash any more, so it can't be brought back.");
            }

            Execute(transaction, "DELETE FROM closure_memory_trash WHERE id = $id;", ("$id", memoryId));
            Execute(transaction, "INSERT OR REPLACE INTO closure_memory_meta (memory_id, type, needs_review) VALUES ($id, $type, $needsReview);",
                ("$id", memoryId),
                ("$type", type),
                ("$needsReview", needsReview ? 1 : 0));
            Execute(transaction, "INSERT INTO closure_memory_search (memory_id, content, tags) SELECT id, content, tags FROM memories WHERE id = $id;", ("$id", memoryId));
        }

        private void DeleteEverywhere(SqliteTransaction transaction, string memoryId)
        {
            Execute(transaction, "DELETE FROM memories WHERE id = $id;", ("$id", memoryId));
            Execute(transaction, "DELETE FROM closure_memory_meta WHERE memory_id = $id;", ("$id", memoryId));
            Execute(transaction, "DELETE FROM closure_memory_search WHERE memory_id = $id;", ("$id", memoryId));
        }

        /// <summary>
        /// Replaces memories with a new one: the new row's supersedes column points at the first old one, and the old ones
        /// are archived, so they stay searchable as history but are never injected again. Returns the new id.
        /// </summary>
        public string Supersede(IReadOnlyList<string> oldMemoryIds, string content, string type, IEnumerable<string> tags, string source)
        {
            var newMemoryId = Save(content, type, tags, 1.0, source, oldMemoryIds.FirstOrDefault());
            foreach (var oldMemoryId in oldMemoryIds)
            {
                SetType(oldMemoryId, MemoryTypes.Archive);
            }

            return newMemoryId;
        }

        public IReadOnlyList<MemoryRecord> GetByIds(IEnumerable<string> memoryIds)
        {
            var wantedIds = memoryIds.Distinct().ToList();
            if (wantedIds.Count == 0)
            {
                return [];
            }

            lock (databaseLock)
            {
                var parameterNames = wantedIds.Select((_, index) => "$id" + index).ToList();
                using var command = CreateCommand(null,
                    "SELECT " + MemoryColumns + " FROM memories JOIN closure_memory_meta ON closure_memory_meta.memory_id = memories.id WHERE memories.id IN (" + string.Join(", ", parameterNames) + ");",
                    wantedIds.Select((memoryId, index) => (parameterNames[index], (object?)memoryId)).ToArray());
                return ReadAllMemories(command);
            }
        }

        /// <summary>
        /// Every memory that isn't archived, grouped by type and then oldest first: the input for a cleanup review.
        /// </summary>
        public IReadOnlyList<MemoryRecord> ListForReview()
        {
            lock (databaseLock)
            {
                using var command = CreateCommand(null,
                    "SELECT " + MemoryColumns + " FROM memories JOIN closure_memory_meta ON closure_memory_meta.memory_id = memories.id WHERE closure_memory_meta.type <> 'archive' ORDER BY closure_memory_meta.type, memories.created_at;");
                return ReadAllMemories(command);
            }
        }

        /// <summary>
        /// Deletes a memory everywhere. "Forget that" means this, not marking it as old.
        /// </summary>
        public bool Delete(string memoryId)
        {
            lock (databaseLock)
            {
                using var transaction = connection.BeginTransaction();
                var deletedRows = Execute(transaction, "DELETE FROM memories WHERE id = $id;", ("$id", memoryId));
                Execute(transaction, "DELETE FROM closure_memory_meta WHERE memory_id = $id;", ("$id", memoryId));
                Execute(transaction, "DELETE FROM closure_memory_search WHERE memory_id = $id;", ("$id", memoryId));
                transaction.Commit();
                return deletedRows > 0;
            }
        }

        /// <summary>
        /// Keyword search over content and tags. Archive memories are left out unless asked for,
        /// so old system prompts never get auto-injected.
        /// </summary>
        public IReadOnlyList<MemorySearchHit> Search(string query, int limit, bool includeArchive)
        {
            var matchExpression = BuildMatchExpression(query);
            if (matchExpression is null)
            {
                return [];
            }

            lock (databaseLock)
            {
                using var command = CreateCommand(null,
                    "SELECT " + MemoryColumns + " " + """
                , bm25(closure_memory_search)
                FROM closure_memory_search
                JOIN memories ON memories.id = closure_memory_search.memory_id
                JOIN closure_memory_meta ON closure_memory_meta.memory_id = memories.id
                WHERE closure_memory_search MATCH $matchExpression
                  AND ($includeArchive = 1 OR closure_memory_meta.type <> 'archive')
                ORDER BY bm25(closure_memory_search)
                LIMIT $limit;
                """,
                    ("$matchExpression", matchExpression),
                    ("$includeArchive", includeArchive ? 1 : 0),
                    ("$limit", limit));

                using var reader = command.ExecuteReader();
                var hits = new List<MemorySearchHit>();
                while (reader.Read())
                {
                    hits.Add(new MemorySearchHit(ReadMemory(reader), -reader.GetDouble(14)));
                }

                return hits;
            }
        }

        /// <summary>
        /// The most recently created memories, newest first (Search Memory's "recent" mode).
        /// </summary>
        public IReadOnlyList<MemoryRecord> GetRecent(int limit)
        {
            lock (databaseLock)
            {
                using var command = CreateCommand(null,
                "SELECT " + MemoryColumns + " " + """
                FROM memories
                JOIN closure_memory_meta ON closure_memory_meta.memory_id = memories.id
                ORDER BY memories.created_at DESC
                LIMIT $limit;
                """,
                ("$limit", limit));

                return ReadAllMemories(command);
            }
        }

        /// <summary>
        /// Records that memories were used. Call it for deliberate searches only, not auto-inject,
        /// same as the old plugin, so injection doesn't inflate the counts.
        /// </summary>
        public void TouchAccess(IEnumerable<string> memoryIds)
        {
            var nowMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (databaseLock)
            {
                using var transaction = connection.BeginTransaction();
                foreach (var memoryId in memoryIds)
                {
                    Execute(transaction, "UPDATE memories SET last_accessed_at = $now, access_count = access_count + 1 WHERE id = $id;",
                        ("$now", nowMilliseconds),
                        ("$id", memoryId));
                }

                transaction.Commit();
            }
        }

        /// <summary>
        /// Copies the live database with SQLite's backup API (safe while in use and in WAL mode),
        /// then deletes all but the newest copiesToKeep backups.
        /// </summary>
        public string CreateBackup(string backupFolder, int copiesToKeep)
        {
            Directory.CreateDirectory(backupFolder);
            var backupPath = Path.Combine(backupFolder, $"memory-{DateTime.Now:yyyy-MM-dd_HHmmss}.db");
            var backupConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = backupPath,
                Pooling = false,
            }.ToString();

            lock (databaseLock)
            {
                using var backupConnection = new SqliteConnection(backupConnectionString);
                backupConnection.Open();
                connection.BackupDatabase(backupConnection);
            }

            var oldBackups = new DirectoryInfo(backupFolder)
                .GetFiles("memory-*.db")
                .OrderByDescending(file => file.Name)
                .Skip(copiesToKeep);
            foreach (var oldBackup in oldBackups)
            {
                oldBackup.Delete();
            }

            return backupPath;
        }

        public void Dispose()
        {
            connection.Dispose();
        }

        private void EnsureMemoriesTableExists()
        {
            using var command = CreateCommand(null, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'memories';");
            var tableCount = Convert.ToInt64(command.ExecuteScalar());
            if (tableCount == 0)
            {
                throw new InvalidOperationException("No memories table in this file. Check that the path points at the khtsly memory.db.");
            }
        }

        /// <summary>
        /// Counts memories per old category, source and review flag, to see what the old plugin left behind.
        /// </summary>
        public IReadOnlyList<MemoryBreakdownRow> GetBreakdown()
        {
            lock (databaseLock)
            {
                using var command = CreateCommand(null, """
            SELECT memories.category, memories.source, closure_memory_meta.needs_review, COUNT(*)
            FROM memories
            JOIN closure_memory_meta ON closure_memory_meta.memory_id = memories.id
            GROUP BY memories.category, memories.source, closure_memory_meta.needs_review
            ORDER BY COUNT(*) DESC;
            """);

                using var reader = command.ExecuteReader();
                var breakdownRows = new List<MemoryBreakdownRow>();
                while (reader.Read())
                {
                    breakdownRows.Add(new MemoryBreakdownRow(reader.GetString(0), reader.GetString(1), reader.GetInt64(2) != 0, reader.GetInt64(3)));
                }

                return breakdownRows;
            }
        }

        /// <summary>
        /// Every memory whose text contains the given words (case-insensitive), oldest first. For cleanup, not for her.
        /// </summary>
        public IReadOnlyList<MemoryRecord> FindContaining(string text, int limit)
        {
            lock (databaseLock)
            {
                using var command = CreateCommand(null,
                    "SELECT " + MemoryColumns + " " + """
            FROM memories
            JOIN closure_memory_meta ON closure_memory_meta.memory_id = memories.id
            WHERE memories.content LIKE '%' || $text || '%'
            ORDER BY memories.created_at
            LIMIT $limit;
            """,
                    ("$text", text),
                    ("$limit", limit));
                return ReadAllMemories(command);
            }
        }

        private void EnsureSideTables()
        {
            Execute(null, """
            CREATE TABLE IF NOT EXISTS closure_memory_meta (
                memory_id          TEXT PRIMARY KEY,
                type               TEXT NOT NULL,
                needs_review       INTEGER NOT NULL DEFAULT 0,
                imported_category  TEXT
            );
            """);
            // Every change Closure makes to an existing memory, with what's needed to undo it.
            Execute(null, """
            CREATE TABLE IF NOT EXISTS closure_memory_changes (
                id                INTEGER PRIMARY KEY AUTOINCREMENT,
                kind              TEXT NOT NULL,
                memory_id         TEXT NOT NULL,
                new_memory_id     TEXT,
                old_content       TEXT NOT NULL,
                old_type          TEXT NOT NULL,
                old_needs_review  INTEGER NOT NULL DEFAULT 0,
                new_content       TEXT,
                reason            TEXT NOT NULL,
                changed_by        TEXT NOT NULL,
                changed_at        INTEGER NOT NULL,
                undone_at         INTEGER
            );
            """);
            // Same columns as memories (copied from it, whatever they are), so a forgotten row goes back unchanged.
            Execute(null, "CREATE TABLE IF NOT EXISTS closure_memory_trash AS SELECT * FROM memories WHERE 0;");
            Execute(null, "DROP TABLE IF EXISTS closure_memory_search;");
            Execute(null, """
            CREATE VIRTUAL TABLE closure_memory_search USING fts5(
                memory_id UNINDEXED,
                content,
                tags,
                tokenize = 'porter unicode61 remove_diacritics 2'
            );
            """);
        }

        /// <summary>
        /// The meaningful words in a text: lowercase, stop words removed, no duplicates.
        /// </summary>
        public static IReadOnlyList<string> GetSearchWords(string text)
        {
            return Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}_]+")
                .Select(match => match.Value)
                .Where(word => word.Length >= 2 && !StopWords.Contains(word))
                .Distinct()
                .Take(MaximumQueryWords)
                .ToList();
        }

        private static string? BuildMatchExpression(string query)
        {
            var quotedWords = GetSearchWords(query)
                .Select(word => $"\"{word}\"")
                .ToList();
            return quotedWords.Count == 0 ? null : string.Join(" OR ", quotedWords);
        }

        private static MemoryRecord ReadMemory(SqliteDataReader reader)
        {
            return new MemoryRecord(
                Id: reader.GetString(0),
                Content: reader.GetString(1),
                LegacyCategory: reader.GetString(2),
                Tags: ParseTags(reader.GetString(3)),
                Confidence: reader.GetDouble(4),
                Source: reader.GetString(5),
                Scope: reader.GetString(6),
                Project: reader.IsDBNull(7) ? null : reader.GetString(7),
                CreatedAt: DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(8)),
                UpdatedAt: DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9)),
                LastAccessedAt: DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(10)),
                AccessCount: reader.GetInt32(11),
                Type: reader.GetString(12),
                NeedsReview: reader.GetInt64(13) != 0);
        }

        private static List<MemoryRecord> ReadAllMemories(SqliteCommand command)
        {
            using var reader = command.ExecuteReader();
            var memories = new List<MemoryRecord>();
            while (reader.Read())
            {
                memories.Add(ReadMemory(reader));
            }

            return memories;
        }

        private static IReadOnlyList<string> ParseTags(string tagsJson)
        {
            try
            {
                return JsonSerializer.Deserialize<List<string>>(tagsJson) ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }

        /// <summary>
        /// Same id format as the khtsly plugin: 12 random bytes as base64url, 16 characters.
        /// </summary>
        private static string GenerateMemoryId()
        {
            return Convert.ToBase64String(RandomNumberGenerator.GetBytes(12)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }

        private SqliteCommand CreateCommand(SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
        {
            var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Transaction = transaction;
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }

            return command;
        }

        /// <summary>
        /// Memories flagged on import because their old category didn't map cleanly to a type.
        /// </summary>
        public IReadOnlyList<MemoryRecord> GetNeedingReview()
        {
            lock (databaseLock)
            {
                using var command = CreateCommand(null,
                    "SELECT " + MemoryColumns + " " + """
            FROM memories
            JOIN closure_memory_meta ON closure_memory_meta.memory_id = memories.id
            WHERE closure_memory_meta.needs_review = 1
            ORDER BY memories.category, memories.created_at;
            """);
                return ReadAllMemories(command);
            }
        }

        /// <summary>
        /// Memories by the old plugin's category, e.g. "instruction", oldest first.
        /// </summary>
        public IReadOnlyList<MemoryRecord> GetByLegacyCategory(string category, int limit)
        {
            lock (databaseLock)
            {
                using var command = CreateCommand(null,
                    "SELECT " + MemoryColumns + " " + """
            FROM memories
            JOIN closure_memory_meta ON closure_memory_meta.memory_id = memories.id
            WHERE memories.category = $category
            ORDER BY memories.created_at
            LIMIT $limit;
            """,
                    ("$category", category),
                    ("$limit", limit));
                return ReadAllMemories(command);
            }
        }

        /// <summary>
        /// Changes a memory's type and clears its review flag. Only the side table changes;
        /// the original row stays exactly as the old plugin wrote it.
        /// </summary>
        public bool SetType(string memoryId, string type)
        {
            if (!MemoryTypes.All.Contains(type))
            {
                throw new ArgumentException($"Unknown memory type '{type}'.", nameof(type));
            }

            lock (databaseLock)
            {
                var updatedRows = Execute(null, "UPDATE closure_memory_meta SET type = $type, needs_review = 0 WHERE memory_id = $id;",
                    ("$type", type),
                    ("$id", memoryId));
                return updatedRows > 0;
            }
        }

        /// <summary>
        /// One page of memories for the dashboard. typeFilter is a memory type, "review" for flagged ones, or null for all;
        /// searchText matches content and tags, case-insensitive. sortOrder is "newest", "oldest" or "most-used".
        /// </summary>
        public MemoryPage ListMemories(string? typeFilter, string? searchText, string sortOrder, int offset, int limit)
        {
            // Only fixed SQL fragments are concatenated; everything Shapto types goes in as a parameter.
            var typeClause = typeFilter switch
            {
                null or "" or "all" => "1 = 1",
                "review" => "closure_memory_meta.needs_review = 1",
                _ => "closure_memory_meta.type = $type",
            };
            var searchClause = string.IsNullOrWhiteSpace(searchText) ? "" : " AND (memories.content LIKE '%' || $search || '%' OR memories.tags LIKE '%' || $search || '%')";
            var orderClause = sortOrder switch
            {
                "oldest" => "memories.created_at ASC",
                "most-used" => "memories.access_count DESC, memories.last_accessed_at DESC",
                _ => "memories.created_at DESC",
            };
            var fromClause = " FROM memories JOIN closure_memory_meta ON closure_memory_meta.memory_id = memories.id WHERE " + typeClause + searchClause;
            var parameters = new (string Name, object? Value)[]
            {
                ("$type", typeFilter),
                ("$search", searchText?.Trim()),
                ("$limit", limit),
                ("$offset", offset),
            };

            lock (databaseLock)
            {
                using var countCommand = CreateCommand(null, "SELECT COUNT(*)" + fromClause + ";", parameters);
                var total = Convert.ToInt64(countCommand.ExecuteScalar());
                using var pageCommand = CreateCommand(null, "SELECT " + MemoryColumns + fromClause + " ORDER BY " + orderClause + " LIMIT $limit OFFSET $offset;", parameters);
                return new MemoryPage(ReadAllMemories(pageCommand), total);
            }
        }

        public MemoryStatistics GetStatistics()
        {
            var weekAgoMilliseconds = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds();
            lock (databaseLock)
            {
                var countsByType = new Dictionary<string, long>();
                using (var typeCommand = CreateCommand(null, "SELECT closure_memory_meta.type, COUNT(*) FROM memories JOIN closure_memory_meta ON closure_memory_meta.memory_id = memories.id GROUP BY closure_memory_meta.type;"))
                using (var typeReader = typeCommand.ExecuteReader())
                {
                    while (typeReader.Read())
                    {
                        countsByType[typeReader.GetString(0)] = typeReader.GetInt64(1);
                    }
                }

                using var summaryCommand = CreateCommand(null, """
                SELECT COUNT(*),
                       COALESCE(SUM(closure_memory_meta.needs_review), 0),
                       COALESCE(SUM(CASE WHEN memories.created_at >= $weekAgo THEN 1 ELSE 0 END), 0)
                FROM memories
                JOIN closure_memory_meta ON closure_memory_meta.memory_id = memories.id;
                """,
                    ("$weekAgo", weekAgoMilliseconds));
                using var summaryReader = summaryCommand.ExecuteReader();
                summaryReader.Read();
                return new MemoryStatistics(summaryReader.GetInt64(0), countsByType, summaryReader.GetInt64(1), summaryReader.GetInt64(2));
            }
        }

        /// <summary>
        /// The highest use count of any memory, so use counts can be scaled against it.
        /// </summary>
        public long GetMaximumAccessCount()
        {
            lock (databaseLock)
            {
                using var command = CreateCommand(null, "SELECT COALESCE(MAX(access_count), 0) FROM memories;");
                return Convert.ToInt64(command.ExecuteScalar());
            }
        }

        private int Execute(SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
        {
            using var command = CreateCommand(transaction, sql, parameters);
            return command.ExecuteNonQuery();
        }
    }
}