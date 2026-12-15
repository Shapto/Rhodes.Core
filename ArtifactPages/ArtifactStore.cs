using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Rhodes.Core.ArtifactPages
{
    /// <summary>
    /// One saved version of an artifact. Note says what changed ("created", "edited", "rewritten").
    /// </summary>
    public sealed record ArtifactVersion(int Number, DateTimeOffset CreatedAt, long Bytes, string Note);

    /// <summary>
    /// A page Closure made for Shapto: a title, its kind (html or svg), the chat it was made in, and every version.
    /// </summary>
    public sealed record ArtifactRecord(string Id, string Title, string Kind, string? ConversationId, DateTimeOffset CreatedAt, List<ArtifactVersion> Versions)
    {
        public int LatestVersion => Versions.Count == 0 ? 0 : Versions[^1].Number;
    }

    /// <summary>
    /// Artifacts live in Data/artifacts/{id}/: artifact.json for the record and v{n}.html (or .svg) per version.
    /// Versions are never overwritten, so a card in an old message keeps showing the page as it was then.
    /// </summary>
    public sealed partial class ArtifactStore
    {
        public const int MaximumBytes = 2 * 1024 * 1024;
        public const int MaximumTitleCharacters = 80;

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        private readonly string artifactsFolder;
        private readonly Lock writeLock = new();

        public ArtifactStore(string artifactsFolder)
        {
            this.artifactsFolder = artifactsFolder;
            Directory.CreateDirectory(artifactsFolder);
        }

        public static bool IsValidId(string artifactId) => ArtifactIdPattern().IsMatch(artifactId);

        /// <summary>
        /// The title as stored: one line, no characters that would break the chat marker, at most MaximumTitleCharacters.
        /// </summary>
        public static string CleanTitle(string title)
        {
            var oneLine = string.Join(' ', title.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
            var safeTitle = new string(oneLine.Select(character => character is '|' or '[' or ']' ? '-' : character).ToArray());
            safeTitle = safeTitle.Length > MaximumTitleCharacters ? safeTitle[..MaximumTitleCharacters].TrimEnd() : safeTitle;
            return safeTitle.Length == 0 ? "Untitled" : safeTitle;
        }

        public ArtifactRecord Create(string title, string kind, string content, string? conversationId)
        {
            lock (writeLock)
            {
                var artifactId = Guid.NewGuid().ToString("N")[..12];
                var artifactFolder = Path.Combine(artifactsFolder, artifactId);
                Directory.CreateDirectory(artifactFolder);
                var createdAt = DateTimeOffset.Now;
                var firstVersion = WriteVersion(artifactFolder, kind, 1, content, "created", createdAt);
                var artifactRecord = new ArtifactRecord(artifactId, CleanTitle(title), kind, conversationId, createdAt, [firstVersion]);
                SaveRecord(artifactRecord);
                return artifactRecord;
            }
        }

        /// <summary>
        /// Saves content as the next version. A new title replaces the old one when given.
        /// </summary>
        public ArtifactRecord AddVersion(string artifactId, string content, string note, string? newTitle)
        {
            lock (writeLock)
            {
                var artifactRecord = Find(artifactId) ?? throw new InvalidOperationException("No artifact " + artifactId);
                var nextVersion = WriteVersion(Path.Combine(artifactsFolder, artifactId), artifactRecord.Kind, artifactRecord.LatestVersion + 1, content, note, DateTimeOffset.Now);
                var updatedRecord = artifactRecord with
                {
                    Title = string.IsNullOrWhiteSpace(newTitle) ? artifactRecord.Title : CleanTitle(newTitle),
                    Versions = [.. artifactRecord.Versions, nextVersion],
                };
                SaveRecord(updatedRecord);
                return updatedRecord;
            }
        }

        public ArtifactRecord? Find(string artifactId)
        {
            if (!IsValidId(artifactId))
            {
                return null;
            }

            var recordPath = Path.Combine(artifactsFolder, artifactId, "artifact.json");
            if (!File.Exists(recordPath))
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize<ArtifactRecord>(File.ReadAllText(recordPath), JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// The text of one version, or null if the artifact or that version isn't there.
        /// </summary>
        public string? ReadVersion(ArtifactRecord artifactRecord, int versionNumber)
        {
            var versionPath = VersionPath(Path.Combine(artifactsFolder, artifactRecord.Id), artifactRecord.Kind, versionNumber);
            return File.Exists(versionPath) ? File.ReadAllText(versionPath) : null;
        }

        /// <summary>
        /// The newest artifacts first; those from the given chat before the rest when a chat id is passed.
        /// </summary>
        public IReadOnlyList<ArtifactRecord> List(int maximumCount, string? preferredConversationId)
        {
            var artifactRecords = Directory.EnumerateDirectories(artifactsFolder)
                .Select(folderPath => Find(Path.GetFileName(folderPath)))
                .OfType<ArtifactRecord>()
                .ToList();
            return artifactRecords
                .OrderByDescending(artifactRecord => preferredConversationId is not null && artifactRecord.ConversationId == preferredConversationId)
                .ThenByDescending(artifactRecord => artifactRecord.Versions.Count == 0 ? artifactRecord.CreatedAt : artifactRecord.Versions[^1].CreatedAt)
                .Take(maximumCount)
                .ToList();
        }

        private static ArtifactVersion WriteVersion(string artifactFolder, string kind, int versionNumber, string content, string note, DateTimeOffset createdAt)
        {
            var contentBytes = new UTF8Encoding(false).GetBytes(content);
            File.WriteAllBytes(VersionPath(artifactFolder, kind, versionNumber), contentBytes);
            return new ArtifactVersion(versionNumber, createdAt, contentBytes.LongLength, note);
        }

        private static string VersionPath(string artifactFolder, string kind, int versionNumber)
        {
            var extension = kind == ArtifactKinds.Svg ? ".svg" : ".html";
            return Path.Combine(artifactFolder, "v" + versionNumber.ToString(CultureInfo.InvariantCulture) + extension);
        }

        private void SaveRecord(ArtifactRecord artifactRecord)
        {
            var recordPath = Path.Combine(artifactsFolder, artifactRecord.Id, "artifact.json");
            var temporaryPath = recordPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(artifactRecord, JsonOptions));
            File.Move(temporaryPath, recordPath, overwrite: true);
        }

        [GeneratedRegex("^[a-f0-9]{12}$")]
        private static partial Regex ArtifactIdPattern();
    }

    public static class ArtifactKinds
    {
        public const string Html = "html";
        public const string Svg = "svg";

        public static bool IsKnown(string kind) => kind is Html or Svg;
    }
}
