using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rhodes.Core.Approvals;
using Rhodes.Core.Chat;
using Rhodes.Core.Workspace;

namespace Rhodes.Core.Tools
{
    /// <summary>
    /// Decompiles .NET assemblies (a mod's DLL, RimWorld's Assembly-CSharp, any library) with ILSpy's command-line version,
    /// ilspycmd: list the types in a DLL, read one type as C#, or export the whole thing as a project into the workspace.
    /// Listing and reading change nothing, so they need no approval; an export writes files, so Shapto approves it.
    /// DLLs come from the workspace or from an attachment. ilspycmd is a .NET tool: dotnet tool install --global ilspycmd.
    /// </summary>
    public sealed class DecompileTool : ICoreTool, IApprovalRequired
    {
        private const int MaximumOutputCharacters = 40000;
        private const int MaximumListedTypes = 400;
        private static readonly TimeSpan DecompileTimeout = TimeSpan.FromMinutes(3);
        private static readonly HashSet<string> AssemblyExtensions = new(StringComparer.OrdinalIgnoreCase) { ".dll", ".exe", ".winmd" };

        private readonly WorkspaceFolder workspaceFolder;
        private readonly UploadStore uploadStore;

        public DecompileTool(WorkspaceFolder workspaceFolder, UploadStore uploadStore)
        {
            this.workspaceFolder = workspaceFolder;
            this.uploadStore = uploadStore;
        }

        public string Name => "decompile";

        public string Description =>
            "Decompile a .NET DLL to C# with ILSpy. Without type: lists the types in it (filter with search). With type (full name, " +
            "e.g. \"RimWorld.Pawn_HealthTracker\"): that type's C# source. export_to: decompile the whole DLL as a project into that " +
            "workspace folder (Shapto approves). The DLL is a workspace file or one Shapto attached; if it's neither, ask him for it. " +
            "For RimWorld 1.6 source, search_knowledge may already have it.";

        public JsonObject ParametersSchema => new()
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "The DLL's path in the workspace." },
                ["upload_id"] = new JsonObject { ["type"] = "string", ["description"] = "Instead of path: a DLL Shapto attached." },
                ["type"] = new JsonObject { ["type"] = "string", ["description"] = "Optional: the full name of one type to decompile, as the list shows it." },
                ["search"] = new JsonObject { ["type"] = "string", ["description"] = "Optional, when listing: only types whose name contains this (case-insensitive)." },
                ["export_to"] = new JsonObject { ["type"] = "string", ["description"] = "Optional: a new workspace folder to export the whole DLL into as a C# project, e.g. \"decompiled/SomeMod\"." },
            },
        };

        public ApprovalRequest? DescribeApproval(JsonElement arguments)
        {
            try
            {
                var exportFolder = ReadExportFolder(arguments);
                if (exportFolder is null)
                {
                    return null;
                }

                var (assemblyPath, shownName) = FindAssembly(arguments);
                var projectKey = workspaceFolder.ProjectKey(exportFolder);
                return new ApprovalRequest(ApprovalCategories.Write, $"Decompile {shownName} into {workspaceFolder.ToRelative(exportFolder)}", $"Exports {Path.GetFileName(assemblyPath)} as a C# project (one .cs file per type) into the workspace.", projectKey, "writes in " + projectKey);
            }
            catch (ToolArgumentException)
            {
                return null;
            }
        }

        public async Task<string> ExecuteAsync(JsonElement arguments, CancellationToken cancellationToken)
        {
            var (assemblyPath, shownName) = FindAssembly(arguments);
            var exportFolder = ReadExportFolder(arguments);
            var typeName = ToolArguments.GetOptionalString(arguments, "type")?.Trim();
            if (exportFolder is not null)
            {
                Directory.CreateDirectory(exportFolder);
                var exportResult = await RunIlSpyAsync(["-p", "-o", exportFolder, assemblyPath], cancellationToken);
                var fileCount = Directory.EnumerateFiles(exportFolder, "*.cs", SearchOption.AllDirectories).Count();
                return exportResult.ExitCode == 0 ? $"Exported {shownName} into {workspaceFolder.ToRelative(exportFolder)}: {fileCount:N0} .cs files. Use list_files and read_file on them." : $"Error: ilspycmd failed to export {shownName}: {LastLines(exportResult.Output)}";
            }

            if (!string.IsNullOrWhiteSpace(typeName))
            {
                var typeResult = await RunIlSpyAsync(["-t", typeName, assemblyPath], cancellationToken);
                if (typeResult.ExitCode != 0 || typeResult.Output.Trim().Length == 0)
                {
                    return $"Error: couldn't decompile {typeName} from {shownName}: {LastLines(typeResult.Output)}. Check the exact name with a list (search for part of it).";
                }

                var source = typeResult.Output.TrimEnd();
                var shownSource = source.Length > MaximumOutputCharacters ? source[..MaximumOutputCharacters] + $"\n[…cut at {MaximumOutputCharacters:N0} of {source.Length:N0} characters. For the rest, export the DLL with export_to and read_file the type's file in parts.]" : source;
                return $"{typeName} from {shownName}, decompiled by ILSpy (names and comments may differ from the original source):\n\n{shownSource}";
            }

            var listResult = await RunIlSpyAsync(["-l", "cisde", assemblyPath], cancellationToken);
            if (listResult.ExitCode != 0)
            {
                return $"Error: ilspycmd couldn't read {shownName}: {LastLines(listResult.Output)}";
            }

            var search = ToolArguments.GetOptionalString(arguments, "search")?.Trim() ?? "";
            var typeLines = listResult.Output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => search.Length == 0 || line.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (typeLines.Count == 0)
            {
                return search.Length == 0 ? $"{shownName} has no types ILSpy could list." : $"No type in {shownName} has \"{search}\" in its name.";
            }

            var shownLines = typeLines.Take(MaximumListedTypes).ToList();
            var more = typeLines.Count > MaximumListedTypes ? $"\n[…and {typeLines.Count - MaximumListedTypes:N0} more: narrow it with search]" : "";
            return $"Types in {shownName}{(search.Length == 0 ? "" : $" matching \"{search}\"")} ({typeLines.Count:N0}). Decompile one with type:\n" + string.Join('\n', shownLines) + more;
        }

        private (string AssemblyPath, string ShownName) FindAssembly(JsonElement arguments)
        {
            var uploadId = ToolArguments.GetOptionalString(arguments, "upload_id");
            if (!string.IsNullOrWhiteSpace(uploadId))
            {
                var uploadedPath = uploadStore.FindFilePath(uploadId.Trim());
                if (uploadedPath is null || !AssemblyExtensions.Contains(Path.GetExtension(uploadedPath)))
                {
                    throw new ToolArgumentException($"There's no attached DLL with upload id \"{uploadId}\".");
                }

                return (uploadedPath, Path.GetFileName(uploadedPath));
            }

            var requestedPath = ToolArguments.GetOptionalString(arguments, "path")?.Trim().Replace('\\', '/') ?? throw new ToolArgumentException("Give path (a DLL) or upload_id (an attached one).");
            var fullPath = workspaceFolder.Resolve(requestedPath);
            if (!File.Exists(fullPath))
            {
                throw new ToolArgumentException($"There's no file \"{requestedPath}\" in the workspace. Check with list_files, or ask Shapto to attach the DLL or put it in the workspace.");
            }

            if (!AssemblyExtensions.Contains(Path.GetExtension(fullPath)))
            {
                throw new ToolArgumentException($"{requestedPath} isn't a .dll or .exe.");
            }

            return (fullPath, requestedPath);
        }

        private string? ReadExportFolder(JsonElement arguments)
        {
            var exportTo = ToolArguments.GetOptionalString(arguments, "export_to");
            if (string.IsNullOrWhiteSpace(exportTo))
            {
                return null;
            }

            var exportFolder = workspaceFolder.Resolve(exportTo);
            if (exportFolder == workspaceFolder.RootPath)
            {
                throw new ToolArgumentException("Pick a new folder inside the workspace for the export, e.g. \"decompiled/SomeMod\".");
            }

            if (Directory.Exists(exportFolder) && Directory.EnumerateFileSystemEntries(exportFolder).Any())
            {
                throw new ToolArgumentException($"{workspaceFolder.ToRelative(exportFolder)} already has files in it. Export into a new, empty folder.");
            }

            return exportFolder;
        }

        private static async Task<(int? ExitCode, string Output)> RunIlSpyAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            var startInfo = new ProcessStartInfo(FindIlSpyCommand())
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            startInfo.Environment["DOTNET_NOLOGO"] = "1";
            startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            Process process;
            try
            {
                process = Process.Start(startInfo) ?? throw new Win32Exception();
            }
            catch (Win32Exception)
            {
                throw new ToolArgumentException("ilspycmd isn't installed on the laptop. Tell Shapto it needs one command: dotnet tool install --global ilspycmd");
            }

            using (process)
            {
                process.StandardInput.Close();
                var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
                var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
                using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(DecompileTimeout);
                try
                {
                    await process.WaitForExitAsync(timeoutSource.Token);
                }
                catch (OperationCanceledException)
                {
                    process.Kill(entireProcessTree: true);
                    cancellationToken.ThrowIfCancellationRequested();
                    return (null, $"ilspycmd took over {DecompileTimeout.TotalMinutes:0} min and was stopped.");
                }

                var output = await outputTask;
                var errors = await errorTask;
                return (process.ExitCode, process.ExitCode == 0 ? output : errors.Length > 0 ? errors : output);
            }
        }

        /// <summary>
        /// ilspycmd from PATH, or from ~/.dotnet/tools, where "dotnet tool install --global" puts it (often not on a
        /// service's PATH).
        /// </summary>
        private static string FindIlSpyCommand()
        {
            var executableName = OperatingSystem.IsWindows() ? "ilspycmd.exe" : "ilspycmd";
            var pathFolders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            var userToolsFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools");
            return pathFolders.Append(userToolsFolder)
                .Select(folder => Path.Combine(folder, executableName))
                .FirstOrDefault(File.Exists) ?? executableName;
        }

        private static string LastLines(string text)
        {
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Length == 0 ? "no details" : string.Join(" ", lines.TakeLast(3));
        }
    }
}
