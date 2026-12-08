using System.Text;
using System.Text.Json;

namespace Rhodes.Core.Tools
{
    /// <summary>
    /// Shapto's notes for a folder of the workspace: an AGENTS.md (or CLAUDE.md) in it, or in any folder above it up to the
    /// workspace root. The first time a tool call touches a folder, the notes she hasn't seen yet are added to that call's
    /// result, so rules for a project (a mod's naming scheme, how sounds are set up, how to build it) arrive exactly when she
    /// starts working there. Nothing goes in the system prompt, so the cache isn't affected. A note shows again once the
    /// result that carried it has been collapsed or summarized away. After hermes-agent's subdirectory hints (MIT).
    /// </summary>
    public static class FolderNotes
    {
        private const int MaximumNoteCharacters = 4000;
        private static readonly string[] NoteFileNames = ["AGENTS.md", "CLAUDE.md"];
        private static readonly HashSet<string> PathToolNames = ["list_files", "read_file", "write_file", "edit_file", "delete_file", "run_command", "view_image", "read_video", "send_files", "create_zip"];

        private static string? workspaceRoot;

        public static void Configure(string rootPath)
        {
            workspaceRoot = Path.GetFullPath(rootPath);
        }

        /// <summary>
        /// The marker a note's block starts with; also how a note already in front of her is recognized.
        /// </summary>
        public static string MarkerFor(string notePath) => $"[Folder notes from {notePath}";

        /// <summary>
        /// The notes for the folders this call touched that she can't already see (isVisible gets a note's marker), as a
        /// block to append to its result; "" when there are none.
        /// </summary>
        public static string FindNewNotes(string toolName, string argumentsText, Func<string, bool> isVisible)
        {
            if (workspaceRoot is null || !PathToolNames.Contains(toolName))
            {
                return "";
            }

            var builder = new StringBuilder();
            foreach (var noteFile in FindNoteFiles(ReadTouchedPaths(toolName, argumentsText)))
            {
                var shownPath = Path.GetRelativePath(workspaceRoot, noteFile).Replace('\\', '/');
                var marker = MarkerFor(shownPath);
                if (isVisible(marker) || builder.ToString().Contains(marker, StringComparison.Ordinal))
                {
                    continue;
                }

                string noteText;
                try
                {
                    noteText = File.ReadAllText(noteFile).Trim();
                }
                catch (IOException)
                {
                    continue;
                }

                if (noteText.Length == 0)
                {
                    continue;
                }

                noteText = noteText.Length > MaximumNoteCharacters ? noteText[..MaximumNoteCharacters] + "\n[…the rest of the notes: read_file " + shownPath + "]" : noteText;
                builder.Append("\n\n").Append(marker).Append(": Shapto's rules for work in this folder. Follow them.]\n").Append(noteText);
            }

            return builder.ToString();
        }

        private static IEnumerable<string> ReadTouchedPaths(string toolName, string argumentsText)
        {
            JsonElement arguments;
            try
            {
                using var argumentsDocument = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsText) ? "{}" : argumentsText);
                arguments = argumentsDocument.RootElement.Clone();
            }
            catch (JsonException)
            {
                yield break;
            }

            if (arguments.ValueKind != JsonValueKind.Object)
            {
                yield break;
            }

            foreach (var argumentName in new[] { "path", "folder" })
            {
                if (arguments.TryGetProperty(argumentName, out var pathElement) && pathElement.ValueKind == JsonValueKind.String)
                {
                    yield return pathElement.GetString()!;
                }
            }

            if (arguments.TryGetProperty("paths", out var pathsElement) && pathsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var pathItem in pathsElement.EnumerateArray().Where(pathItem => pathItem.ValueKind == JsonValueKind.String))
                {
                    yield return pathItem.GetString()!;
                }
            }

            // list_files and run_command with no path or folder work at the workspace root.
            if (toolName is "list_files" or "run_command" && !arguments.TryGetProperty("path", out _) && !arguments.TryGetProperty("folder", out _))
            {
                yield return "";
            }
        }

        /// <summary>
        /// Note files from the workspace root down to each touched path's folder, root first, each once.
        /// Paths outside the workspace are ignored.
        /// </summary>
        private static List<string> FindNoteFiles(IEnumerable<string> touchedPaths)
        {
            var noteFiles = new List<string>();
            foreach (var touchedPath in touchedPaths)
            {
                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(Path.Combine(workspaceRoot!, touchedPath.Replace('\\', Path.DirectorySeparatorChar).TrimStart('/', '\\')));
                }
                catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    continue;
                }

                if (!IsInsideWorkspace(fullPath))
                {
                    continue;
                }

                var folder = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
                var foldersFromRoot = new List<string>();
                while (folder is not null && IsInsideWorkspace(folder))
                {
                    foldersFromRoot.Insert(0, folder);
                    if (folder.TrimEnd(Path.DirectorySeparatorChar) == workspaceRoot!.TrimEnd(Path.DirectorySeparatorChar))
                    {
                        break;
                    }

                    folder = Path.GetDirectoryName(folder);
                }

                foreach (var candidateFolder in foldersFromRoot.Where(Directory.Exists))
                {
                    var noteFile = NoteFileNames.Select(noteFileName => Path.Combine(candidateFolder, noteFileName)).FirstOrDefault(File.Exists);
                    if (noteFile is not null && !noteFiles.Contains(noteFile))
                    {
                        noteFiles.Add(noteFile);
                    }
                }
            }

            return noteFiles;
        }

        private static bool IsInsideWorkspace(string fullPath)
        {
            var root = workspaceRoot!.TrimEnd(Path.DirectorySeparatorChar);
            return fullPath.TrimEnd(Path.DirectorySeparatorChar) == root || fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
    }
}
