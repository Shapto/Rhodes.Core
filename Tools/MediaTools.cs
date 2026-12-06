using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Rhodes.Core.Approvals;
using Rhodes.Core.Chat;
using Rhodes.Core.Media;
using Rhodes.Core.Workspace;

namespace Rhodes.Core.Tools
{
    /// <summary>
    /// The markers a tool result carries for things that aren't text: "[[rhodes-images:id,id]]" for stills the model should
    /// see (ChatLoop sends them as images) and "[[rhodes-file:id|name|bytes]]" for a file sent to Shapto (the chat page shows a
    /// download card, ShapBot attaches it). They stay in the stored result, so the page can show them again after a reload.
    /// </summary>
    public static partial class ToolMarkers
    {
        public static string Images(IEnumerable<string> imageIds) => $"[[rhodes-images:{string.Join(',', imageIds)}]]";

        public static string File(OutboxRecord outboxRecord) => $"[[rhodes-file:{outboxRecord.Id}|{outboxRecord.FileName}|{outboxRecord.Bytes}]]";

        public static IReadOnlyList<string> TakeImages(string toolResult)
        {
            return ImagesPattern().Matches(toolResult)
                .SelectMany(match => match.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries))
                .ToList();
        }

        public static IReadOnlyList<OutboxRecord> TakeFiles(string toolResult)
        {
            return FilePattern().Matches(toolResult)
                .Select(match => new OutboxRecord(match.Groups[1].Value, match.Groups[2].Value, long.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture)))
                .ToList();
        }

        [GeneratedRegex(@"\[\[rhodes-images:([a-f0-9,]+)\]\]")]
        private static partial Regex ImagesPattern();

        [GeneratedRegex(@"\[\[rhodes-file:([a-f0-9]{12})\|([^|\]]+)\|(\d+)\]\]")]
        private static partial Regex FilePattern();
    }

    /// <summary>
    /// A file Closure sent to Shapto.
    /// </summary>
    public sealed record OutboxRecord(string Id, string FileName, long Bytes);

    /// <summary>
    /// Files Closure sends to Shapto, kept in Data/outbox/{id}/{file name} so the chat page and ShapBot can download them
    /// (GET /outbox/{id}). A copy, not a link: the workspace file can change or go away afterwards and the sent one stays.
    /// </summary>
    public sealed partial class OutboxStore
    {
        public const long MaximumBytes = 2L * 1024 * 1024 * 1024;

        private readonly string outboxFolder;

        public OutboxStore(string outboxFolder)
        {
            this.outboxFolder = outboxFolder;
            Directory.CreateDirectory(outboxFolder);
        }

        /// <summary>
        /// A new, empty outbox entry: its id and the full path its file should be written to.
        /// </summary>
        public (string Id, string FilePath) Reserve(string fileName)
        {
            var outboxId = Guid.NewGuid().ToString("N")[..12];
            var entryFolder = Path.Combine(outboxFolder, outboxId);
            Directory.CreateDirectory(entryFolder);
            return (outboxId, Path.Combine(entryFolder, Path.GetFileName(fileName)));
        }

        public void Remove(string outboxId)
        {
            var entryFolder = Path.Combine(outboxFolder, outboxId);
            if (Directory.Exists(entryFolder))
            {
                Directory.Delete(entryFolder, recursive: true);
            }
        }

        /// <summary>
        /// The sent file's path, or null if the id is malformed or nothing is there.
        /// </summary>
        public string? Find(string outboxId)
        {
            if (!OutboxIdPattern().IsMatch(outboxId))
            {
                return null;
            }

            var entryFolder = Path.Combine(outboxFolder, outboxId);
            return Directory.Exists(entryFolder) ? Directory.EnumerateFiles(entryFolder).FirstOrDefault() : null;
        }

        [GeneratedRegex("^[a-f0-9]{12}$")]
        private static partial Regex OutboxIdPattern();
    }

    /// <summary>
    /// Zips workspace files and folders. Folders go in whole, without build output and .git (the same ones list_files skips).
    /// </summary>
    public static class WorkspaceZipper
    {
        /// <summary>
        /// Writes the zip and returns how many files went in. Entry names are relative to each path's parent folder,
        /// so zipping "Gungnir" gives "Gungnir/Source/...".
        /// </summary>
        public static int Write(WorkspaceFolder workspaceFolder, IReadOnlyList<string> fullPaths, string zipPath, CancellationToken cancellationToken, string? alsoSkippedPath = null)
        {
            var fileCount = 0;
            using var zipStream = File.Create(zipPath);
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Create);
            var usedEntryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var fullPath in fullPaths)
            {
                var parentFolder = Path.GetDirectoryName(fullPath)!;
                var filePaths = File.Exists(fullPath) ? [fullPath] : EnumerateFiles(fullPath);
                foreach (var filePath in filePaths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var fullFilePath = Path.GetFullPath(filePath);
                    if (fullFilePath == Path.GetFullPath(zipPath) || (alsoSkippedPath is not null && fullFilePath == Path.GetFullPath(alsoSkippedPath)))
                    {
                        continue;
                    }

                    var entryName = Path.GetRelativePath(parentFolder, filePath).Replace('\\', '/');
                    if (usedEntryNames.Add(entryName))
                    {
                        archive.CreateEntryFromFile(filePath, entryName, CompressionLevel.Optimal);
                        fileCount++;
                    }
                }
            }

            return fileCount;
        }

        /// <summary>
        /// The workspace paths in a tool call, resolved and checked to exist.
        /// </summary>
        public static List<string> ResolveExisting(WorkspaceFolder workspaceFolder, IReadOnlyList<string> relativePaths)
        {
            if (relativePaths.Count == 0)
            {
                throw new ToolArgumentException("Give paths: the workspace files or folders, e.g. [\"Gungnir/Source\", \"notes.md\"].");
            }

            var fullPaths = new List<string>();
            foreach (var relativePath in relativePaths)
            {
                var fullPath = workspaceFolder.Resolve(relativePath);
                if (fullPath == workspaceFolder.RootPath)
                {
                    throw new ToolArgumentException("Not the whole workspace: name the project folders or files.");
                }

                if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
                {
                    throw new ToolArgumentException($"There's no \"{relativePath}\" in the workspace. list_files shows what's there.");
                }

                fullPaths.Add(fullPath);
            }

            return fullPaths;
        }

        public static long TotalBytes(IEnumerable<string> fullPaths)
        {
            return fullPaths
                .SelectMany(fullPath => File.Exists(fullPath) ? [fullPath] : EnumerateFiles(fullPath))
                .Sum(filePath => new FileInfo(filePath).Length);
        }

        public static string DescribeSize(long bytes) => bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
            < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
            _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB",
        };

        private static IEnumerable<string> EnumerateFiles(string folderPath)
        {
            foreach (var filePath in Directory.EnumerateFiles(folderPath))
            {
                if (new FileInfo(filePath).LinkTarget is null)
                {
                    yield return filePath;
                }
            }

            foreach (var subfolderPath in Directory.EnumerateDirectories(folderPath))
            {
                var subfolder = new DirectoryInfo(subfolderPath);
                if (WorkspaceFolder.IsSkippedFolder(subfolder.Name) || subfolder.LinkTarget is not null)
                {
                    continue;
                }

                foreach (var filePath in EnumerateFiles(subfolderPath))
                {
                    yield return filePath;
                }
            }
        }
    }

    /// <summary>
    /// Makes a .zip in the workspace from workspace files and folders. It writes a file, so Shapto approves it like write_file.
    /// </summary>
    public sealed class CreateZipTool : ICoreTool, IApprovalRequired
    {
        private readonly WorkspaceFolder workspaceFolder;

        public CreateZipTool(WorkspaceFolder workspaceFolder)
        {
            this.workspaceFolder = workspaceFolder;
        }

        public string Name => "create_zip";

        public string Description =>
            "Zip workspace files and folders into a .zip in the workspace (build output and .git are left out). " +
            "Only for keeping a zip there; to give Shapto files, use send_files, which zips by itself. Shapto approves it.";

        public JsonObject ParametersSchema => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["paths"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Workspace files and folders to put in, e.g. [\"Gungnir/Source\", \"Gungnir/About\"]." },
                ["destination"] = new JsonObject { ["type"] = "string", ["description"] = "Where the zip goes in the workspace, ending in .zip, e.g. \"Gungnir/Gungnir-1.0.zip\"." },
            },
            ["required"] = new JsonArray("paths", "destination"),
        };

        public ApprovalRequest? DescribeApproval(JsonElement arguments)
        {
            try
            {
                var (fullPaths, zipPath) = Prepare(arguments);
                var projectKey = workspaceFolder.ProjectKey(zipPath);
                var detail = string.Join("\n", fullPaths.Select(fullPath => "+ " + workspaceFolder.ToRelative(fullPath) + (Directory.Exists(fullPath) ? "/" : "")));
                return new ApprovalRequest(ApprovalCategories.Write, (File.Exists(zipPath) ? "Replace " : "Create ") + workspaceFolder.ToRelative(zipPath), detail, projectKey, "writes in " + projectKey);
            }
            catch (ToolArgumentException)
            {
                return null;
            }
        }

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            var (fullPaths, zipPath) = Prepare(arguments);
            Directory.CreateDirectory(Path.GetDirectoryName(zipPath)!);
            var temporaryPath = zipPath + ".partial";
            try
            {
                var fileCount = WorkspaceZipper.Write(workspaceFolder, fullPaths, temporaryPath, cancellationToken, alsoSkippedPath: zipPath);
                File.Move(temporaryPath, zipPath, overwrite: true);
                return Task.FromResult($"Made {workspaceFolder.ToRelative(zipPath)}: {fileCount} files, {WorkspaceZipper.DescribeSize(new FileInfo(zipPath).Length)}.");
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }

        private (List<string> FullPaths, string ZipPath) Prepare(JsonElement arguments)
        {
            var fullPaths = WorkspaceZipper.ResolveExisting(workspaceFolder, ToolArguments.GetOptionalStringList(arguments, "paths"));
            var zipPath = workspaceFolder.Resolve(ToolArguments.GetRequiredString(arguments, "destination"));
            if (!zipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                throw new ToolArgumentException("destination has to end in .zip.");
            }

            if (Directory.Exists(zipPath))
            {
                throw new ToolArgumentException("destination is a folder; give a file name ending in .zip.");
            }

            return (fullPaths, zipPath);
        }
    }

    /// <summary>
    /// Gives Shapto workspace files in the chat: one file goes as it is; several, or a folder, go as one zip.
    /// It only copies out of the workspace into the outbox, so it needs no approval.
    /// </summary>
    public sealed class SendFilesTool : ICoreTool
    {
        private readonly WorkspaceFolder workspaceFolder;
        private readonly OutboxStore outboxStore;

        public SendFilesTool(WorkspaceFolder workspaceFolder, OutboxStore outboxStore)
        {
            this.workspaceFolder = workspaceFolder;
            this.outboxStore = outboxStore;
        }

        public string Name => "send_files";

        public string Description =>
            "Send Shapto workspace files in this chat as a download (on Discord, as an attachment). One file is sent as it is; " +
            "several files or a folder are zipped into one .zip first (build output and .git left out). Use it when he asks for a file " +
            "or when handing over finished work; don't paste a whole file's text into your reply instead.";

        public JsonObject ParametersSchema => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["paths"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Workspace files or folders, e.g. [\"Gungnir/Gungnir-1.0.zip\"] or [\"Gungnir/Source\", \"Gungnir/About\"]." },
                ["zip_name"] = new JsonObject { ["type"] = "string", ["description"] = "Name for the zip when several files or a folder are sent, e.g. \"Gungnir-source.zip\". Leave out for a name from the first path." },
            },
            ["required"] = new JsonArray("paths"),
        };

        public Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            var fullPaths = WorkspaceZipper.ResolveExisting(workspaceFolder, ToolArguments.GetOptionalStringList(arguments, "paths"));
            var totalBytes = WorkspaceZipper.TotalBytes(fullPaths);
            if (totalBytes > OutboxStore.MaximumBytes)
            {
                throw new ToolArgumentException($"That's {WorkspaceZipper.DescribeSize(totalBytes)}, over the {WorkspaceZipper.DescribeSize(OutboxStore.MaximumBytes)} limit. Send less, or leave out big generated files.");
            }

            var sendsSingleFile = fullPaths.Count == 1 && File.Exists(fullPaths[0]);
            var fileName = sendsSingleFile ? Path.GetFileName(fullPaths[0]) : BuildZipName(ToolArguments.GetOptionalString(arguments, "zip_name"), fullPaths[0]);
            var (outboxId, outboxPath) = outboxStore.Reserve(fileName);
            try
            {
                var fileCount = 1;
                if (sendsSingleFile)
                {
                    File.Copy(fullPaths[0], outboxPath);
                }
                else
                {
                    fileCount = WorkspaceZipper.Write(workspaceFolder, fullPaths, outboxPath, cancellationToken);
                    if (fileCount == 0)
                    {
                        throw new ToolArgumentException("There are no files in that (only skipped folders like bin, obj or .git), so nothing was sent.");
                    }
                }

                var outboxRecord = new OutboxRecord(outboxId, Path.GetFileName(outboxPath), new FileInfo(outboxPath).Length);
                var contents = sendsSingleFile ? "" : $" ({fileCount} files from {string.Join(", ", fullPaths.Select(workspaceFolder.ToRelative))})";
                return Task.FromResult($"Sent {outboxRecord.FileName}{contents}, {WorkspaceZipper.DescribeSize(outboxRecord.Bytes)}, to Shapto: it shows in the chat as a download. You don't need to repeat its contents.\n{ToolMarkers.File(outboxRecord)}");
            }
            catch
            {
                outboxStore.Remove(outboxId);
                throw;
            }
        }

        private static string BuildZipName(string? requestedName, string firstPath)
        {
            var baseName = string.IsNullOrWhiteSpace(requestedName) ? Path.GetFileName(firstPath) : Path.GetFileName(requestedName.Trim());
            var invalidCharacters = Path.GetInvalidFileNameChars();
            var safeName = new string(baseName.Select(character => invalidCharacters.Contains(character) || character is '|' or ']' ? '_' : character).ToArray());
            safeName = safeName.Length == 0 ? "files" : safeName;
            return safeName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? safeName : safeName + ".zip";
        }
    }

    /// <summary>
    /// A closer look at a video: stills from a stretch of it (or the whole thing), its details and, if a transcribe command is
    /// set up, what's said. Works on workspace videos and on videos Shapto attached (by upload id).
    /// </summary>
    public sealed class ReadVideoTool : ICoreTool
    {
        private const int MaximumFrames = 8;
        private const int MaximumTranscriptCharacters = 8000;

        private readonly WorkspaceFolder workspaceFolder;
        private readonly UploadStore uploadStore;
        private readonly ModelManager modelManager;

        public ReadVideoTool(WorkspaceFolder workspaceFolder, UploadStore uploadStore, ModelManager modelManager)
        {
            this.workspaceFolder = workspaceFolder;
            this.uploadStore = uploadStore;
            this.modelManager = modelManager;
        }

        public string Name => "read_video";

        public string Description =>
            "Look at a video: its length, size and sound, plus up to 8 stills spread over the stretch you pick (you see them with the result). " +
            "Narrow start/end to look closer at a moment. Give path for a workspace video, or upload_id for one Shapto attached. " +
            "transcript: true adds what's said, if a transcriber is set up (slow on long videos).";

        public JsonObject ParametersSchema => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "A video in the workspace, e.g. \"clips/run.mp4\"." },
                ["upload_id"] = new JsonObject { ["type"] = "string", ["description"] = "The upload id of a video Shapto attached, as its note gives it." },
                ["start"] = new JsonObject { ["type"] = "string", ["description"] = "Where the stretch starts, as seconds or m:ss, e.g. \"1:20\". Default: the beginning." },
                ["end"] = new JsonObject { ["type"] = "string", ["description"] = "Where it ends, as seconds or m:ss. Default: the end." },
                ["frames"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = MaximumFrames, ["description"] = "How many stills. Default 6; each costs about 1,000 tokens of context." },
                ["transcript"] = new JsonObject { ["type"] = "boolean", ["description"] = "Also transcribe the sound. Default false." },
            },
        };

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            var (videoPath, shownName) = FindVideo(arguments);
            VideoInfo videoInfo;
            try
            {
                videoInfo = await VideoReader.ProbeAsync(videoPath, cancellationToken);
            }
            catch (VideoReadException exception)
            {
                return $"Error: couldn't read {shownName}: {exception.Message}";
            }

            var startSeconds = Math.Clamp(ParseTime(ToolArguments.GetOptionalString(arguments, "start"), "start") ?? 0, 0, videoInfo.DurationSeconds);
            var endSeconds = Math.Clamp(ParseTime(ToolArguments.GetOptionalString(arguments, "end"), "end") ?? videoInfo.DurationSeconds, 0, videoInfo.DurationSeconds);
            if (endSeconds <= startSeconds)
            {
                throw new ToolArgumentException($"end has to come after start; the video is {VideoInfo.FormatTime(videoInfo.DurationSeconds)} long.");
            }

            var frameCount = ToolArguments.GetOptionalInteger(arguments, "frames", 6, 1, MaximumFrames);
            var frameTimes = VideoReader.SpreadTimes(startSeconds, endSeconds, frameCount);
            var canSee = modelManager.VisionEnabled;
            var frameIds = new List<string>();
            try
            {
                if (canSee)
                {
                    foreach (var frame in await VideoReader.ExtractFramesAsync(videoPath, frameTimes, cancellationToken))
                    {
                        var frameRecord = await uploadStore.SaveImageAsync($"{Path.GetFileNameWithoutExtension(shownName)} at {VideoInfo.FormatTime(frame.Seconds).Replace(':', '-')}.jpg", frame.JpegBytes, cancellationToken);
                        frameIds.Add(frameRecord.Id);
                    }
                }
            }
            catch (VideoReadException exception)
            {
                return $"Error: couldn't take stills from {shownName}: {exception.Message}";
            }

            string? transcript = null;
            if (arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("transcript", out var transcriptElement) && transcriptElement.ValueKind == JsonValueKind.True)
            {
                try
                {
                    transcript = await VideoReader.TranscribeAsync(videoPath, videoInfo, cancellationToken) ?? (videoInfo.HasAudio ? "(no transcriber is set up: Media:TranscribeCommand in appsettings)" : "(the video has no sound)");
                }
                catch (VideoReadException exception)
                {
                    transcript = $"(transcribing failed: {exception.Message})";
                }

                transcript = transcript.Length > MaximumTranscriptCharacters ? transcript[..MaximumTranscriptCharacters] + "\n[…transcript cut here]" : transcript;
            }

            var builder = new StringBuilder();
            var stretch = startSeconds == 0 && endSeconds == videoInfo.DurationSeconds ? "the whole video" : $"{VideoInfo.FormatTime(startSeconds)}–{VideoInfo.FormatTime(endSeconds)}";
            builder.Append(VideoReader.DescribeForModel(shownName, videoInfo, canSee ? frameTimes : [], transcript, canSee));
            builder.Append(canSee ? "" : "\nThe model you run on can't see images, so no stills were taken: go by the details (and transcript), and don't guess what's on screen.");
            builder.Append($"\nStretch looked at: {stretch}.");
            if (frameIds.Count > 0)
            {
                builder.Append('\n').Append(ToolMarkers.Images(frameIds));
            }

            return builder.ToString();
        }

        private (string VideoPath, string ShownName) FindVideo(JsonElement arguments)
        {
            var uploadId = ToolArguments.GetOptionalString(arguments, "upload_id");
            if (!string.IsNullOrWhiteSpace(uploadId))
            {
                var uploadedPath = uploadStore.FindFilePath(uploadId.Trim());
                if (uploadedPath is null || !VideoReader.IsVideo(uploadedPath))
                {
                    throw new ToolArgumentException($"There's no attached video with upload id \"{uploadId}\".");
                }

                return (uploadedPath, Path.GetFileName(uploadedPath));
            }

            var relativePath = ToolArguments.GetOptionalString(arguments, "path") ?? throw new ToolArgumentException("Give path (a workspace video) or upload_id (an attached one).");
            var fullPath = workspaceFolder.Resolve(relativePath);
            if (!File.Exists(fullPath))
            {
                throw new ToolArgumentException($"There's no file \"{relativePath}\" in the workspace.");
            }

            return (fullPath, workspaceFolder.ToRelative(fullPath));
        }

        private static double? ParseTime(string? text, string argumentName)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var parts = text.Trim().Split(':');
            var seconds = 0.0;
            foreach (var part in parts)
            {
                if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var partValue) || partValue < 0)
                {
                    throw new ToolArgumentException($"{argumentName} should be seconds (\"95\") or m:ss (\"1:35\"), not \"{text}\".");
                }

                seconds = seconds * 60 + partValue;
            }

            return seconds;
        }
    }
}
