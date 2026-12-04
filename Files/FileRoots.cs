namespace Rhodes.Core.Files;

/// <summary>
/// A folder the Files page may show. ReadOnly roots can be browsed, previewed and downloaded, but not changed.
/// </summary>
public sealed record FileRoot(string Name, string Path, bool ReadOnly);

/// <summary>
/// Thrown when a request points outside its root, at something that doesn't exist, or tries to change a read-only root.
/// The message is safe to show on the page.
/// </summary>
public sealed class FileAccessDeniedException(string message) : Exception(message);

/// <summary>
/// The Files page's allowed folders, and the one place every path from the browser is turned into a real path.
/// A path is only accepted when it resolves inside its root, and no folder or file on the way there is a link
/// that leads out of it, so "../" and symlinks can't reach the rest of the disk.
/// </summary>
public sealed class FileRoots
{
    public const string TrashFolderName = ".rhodes-trash";

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly Dictionary<string, FileRoot> rootsByName;

    public FileRoots(IEnumerable<FileRoot> roots)
    {
        rootsByName = new Dictionary<string, FileRoot>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            rootsByName.TryAdd(root.Name, root with { Path = System.IO.Path.GetFullPath(root.Path).TrimEnd(System.IO.Path.DirectorySeparatorChar) });
        }
    }

    public IReadOnlyCollection<FileRoot> All => rootsByName.Values;

    /// <summary>
    /// The roots from Files:Roots in the settings, or, when there are none, the RhodesIsland folder,
    /// Closure's workspace and the knowledge library (read-only).
    /// </summary>
    public static FileRoots FromConfiguration(IConfiguration configuration, string rhodesIslandFolder, string workspaceFolder, string knowledgeFolder)
    {
        var configuredRoots = configuration.GetSection("Files:Roots").GetChildren()
            .Select(rootSection => new FileRoot(rootSection["Name"] ?? "", rootSection["Path"] ?? "", rootSection.GetValue("ReadOnly", false)))
            .Where(root => root.Name.Length > 0 && root.Path.Length > 0)
            .ToList();
        if (configuredRoots.Count > 0)
        {
            return new FileRoots(configuredRoots);
        }

        return new FileRoots(
        [
            new FileRoot("RhodesIsland", rhodesIslandFolder, false),
            new FileRoot("Workspace", workspaceFolder, false),
            new FileRoot("Knowledge", knowledgeFolder, true),
        ]);
    }

    public FileRoot GetRoot(string? rootName)
    {
        return rootName is not null && rootsByName.TryGetValue(rootName, out var root) ? root : throw new FileAccessDeniedException("That root doesn't exist.");
    }

    /// <summary>
    /// The full path of relativePath inside the root. Throws when it would land outside the root.
    /// </summary>
    public string Resolve(FileRoot root, string? relativePath)
    {
        var cleanRelativePath = (relativePath ?? "").Replace('\\', '/').Trim('/');
        var fullPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(root.Path, cleanRelativePath)).TrimEnd(System.IO.Path.DirectorySeparatorChar);
        if (!IsInside(root.Path, fullPath))
        {
            throw new FileAccessDeniedException("That path is outside the root.");
        }

        // Walk from the root down to the target: a link anywhere on the way must still point inside the root.
        var walkedPath = root.Path;
        foreach (var pathSegment in System.IO.Path.GetRelativePath(root.Path, fullPath).Split(System.IO.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (pathSegment == ".")
            {
                continue;
            }

            walkedPath = System.IO.Path.Combine(walkedPath, pathSegment);
            if (!LinkStaysInside(root.Path, walkedPath))
            {
                throw new FileAccessDeniedException("That path goes through a link that leads outside the root.");
            }
        }

        return fullPath;
    }

    /// <summary>
    /// Like Resolve, but also refuses read-only roots and the root folder itself (it can't be renamed or deleted).
    /// </summary>
    public string ResolveForChange(FileRoot root, string? relativePath, bool allowRootFolder)
    {
        if (root.ReadOnly)
        {
            throw new FileAccessDeniedException($"{root.Name} is read-only.");
        }

        var fullPath = Resolve(root, relativePath);
        if (!allowRootFolder && string.Equals(fullPath, root.Path, PathComparison))
        {
            throw new FileAccessDeniedException("The root folder itself can't be changed.");
        }

        return fullPath;
    }

    /// <summary>
    /// The path relative to its root with forward slashes, as the page uses it.
    /// </summary>
    public static string ToRelative(FileRoot root, string fullPath)
    {
        var relativePath = System.IO.Path.GetRelativePath(root.Path, fullPath).Replace('\\', '/');
        return relativePath == "." ? "" : relativePath;
    }

    /// <summary>
    /// A single file or folder name: no separators, not "." or "..", none of the characters the system refuses.
    /// </summary>
    public static string CheckName(string? name)
    {
        var trimmedName = name?.Trim() ?? "";
        if (trimmedName.Length == 0 || trimmedName is "." or ".." || trimmedName.Contains('/') || trimmedName.Contains('\\') || trimmedName.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new FileAccessDeniedException("That name isn't allowed.");
        }

        return trimmedName;
    }

    /// <summary>
    /// False when the entry is a link whose final target lies outside the root. Plain entries and missing ones are fine.
    /// </summary>
    public static bool LinkStaysInside(string rootPath, string entryPath)
    {
        FileSystemInfo entryInfo = Directory.Exists(entryPath) ? new DirectoryInfo(entryPath) : new FileInfo(entryPath);
        if (!entryInfo.Exists || entryInfo.LinkTarget is null)
        {
            return true;
        }

        try
        {
            var finalTarget = entryInfo.ResolveLinkTarget(returnFinalTarget: true);
            return finalTarget is not null && IsInside(rootPath, System.IO.Path.GetFullPath(finalTarget.FullName).TrimEnd(System.IO.Path.DirectorySeparatorChar));
        }
        catch (IOException)
        {
            // A link loop or a broken chain.
            return false;
        }
    }

    private static bool IsInside(string rootPath, string fullPath)
    {
        return string.Equals(fullPath, rootPath, PathComparison) || fullPath.StartsWith(rootPath + System.IO.Path.DirectorySeparatorChar, PathComparison);
    }
}
