using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.StaticFiles;
using Rhodes.Core.ArtifactPages;

namespace Rhodes.Core.Files;

/// <summary>
/// A change on the Files page. Path is relative to the root; Name is the new folder's or the new file name.
/// </summary>
public sealed record FileChangeRequest(string Root, string? Path, string? Name);

/// <summary>
/// The Files page: browse the allowed roots, preview text and images, download files and zipped folders,
/// upload, make folders, rename, and delete (which moves things to the root's .rhodes-trash folder instead).
/// Every path goes through FileRoots, and everything is behind the access token like the rest of the core.
/// </summary>
public static class FileEndpoints
{
    // How much text one preview call returns. Bigger files show their end first (logs), with "load earlier" for the rest.
    private const int PreviewChunkBytes = 256 * 1024;
    private const int BinaryCheckBytes = 8 * 1024;
    private const long UploadLimitBytes = 4L * 1024 * 1024 * 1024;

    private static readonly FileExtensionContentTypeProvider ContentTypes = new();
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".svg" };

    public static void Map(WebApplication app)
    {
        app.MapGet("/files/roots", (FileRoots fileRoots) => fileRoots.All.Select(root => new { root.Name, root.ReadOnly, Exists = Directory.Exists(root.Path) }));
        app.MapGet("/files/list", (string root, string? path, FileRoots fileRoots) => Guard(() => List(fileRoots, root, path)));
        app.MapGet("/files/preview", (string root, string path, long? end, FileRoots fileRoots) => Guard(() => Preview(fileRoots, root, path, end)));
        app.MapGet("/files/raw", (string root, string path, bool? download, FileRoots fileRoots, HttpContext httpContext) => Guard(() =>
        {
            SandboxIfPage(httpContext, path);
            return Raw(fileRoots, root, path, download == true);
        }));
        app.MapGet("/files/zip", (string root, string? path, FileRoots fileRoots) => Guard(() => Zip(fileRoots, root, path)));
        app.MapPost("/files/folder", (FileChangeRequest changeRequest, FileRoots fileRoots) => Guard(() => CreateFolder(fileRoots, changeRequest)));
        app.MapPost("/files/rename", (FileChangeRequest changeRequest, FileRoots fileRoots) => Guard(() => Rename(fileRoots, changeRequest)));
        app.MapPost("/files/delete", (FileChangeRequest changeRequest, FileRoots fileRoots) => Guard(() => MoveToTrash(fileRoots, changeRequest)));
        app.MapPost("/files/upload", async (HttpContext httpContext, FileRoots fileRoots, CancellationToken cancellationToken) =>
            await GuardAsync(() => UploadAsync(httpContext, fileRoots, cancellationToken)))
            .DisableAntiforgery()
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(UploadLimitBytes))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestFormLimitsAttribute { MultipartBodyLengthLimit = UploadLimitBytes });
    }

    private static IResult List(FileRoots fileRoots, string rootName, string? relativePath)
    {
        var root = fileRoots.GetRoot(rootName);
        var folderPath = fileRoots.Resolve(root, relativePath);
        if (!Directory.Exists(folderPath))
        {
            throw new FileAccessDeniedException("That folder doesn't exist.");
        }

        var entries = new DirectoryInfo(folderPath).EnumerateFileSystemInfos()
            .Select(entryInfo => new
            {
                entryInfo.Name,
                IsFolder = entryInfo is DirectoryInfo,
                Size = entryInfo is FileInfo fileInfo && entryInfo.Exists ? fileInfo.Length : (long?)null,
                ModifiedAt = entryInfo.Exists ? new DateTimeOffset(entryInfo.LastWriteTime) : (DateTimeOffset?)null,
                IsLink = entryInfo.LinkTarget is not null,
                LeadsOutside = !FileRoots.LinkStaysInside(root.Path, entryInfo.FullName),
            })
            .OrderByDescending(entry => entry.IsFolder)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return Results.Ok(new { Root = root.Name, root.ReadOnly, Path = FileRoots.ToRelative(root, folderPath), Entries = entries });
    }

    /// <summary>
    /// A piece of a file for the preview pane: the whole thing when it's small, otherwise the chunk ending at "end"
    /// (the end of the file when not given). Images and binary files only get their kind and size.
    /// </summary>
    private static IResult Preview(FileRoots fileRoots, string rootName, string relativePath, long? endByte)
    {
        var root = fileRoots.GetRoot(rootName);
        var filePath = fileRoots.Resolve(root, relativePath);
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists)
        {
            throw new FileAccessDeniedException("That file doesn't exist.");
        }

        if (ImageExtensions.Contains(fileInfo.Extension))
        {
            return Results.Ok(new { Kind = "image", TotalBytes = fileInfo.Length });
        }

        using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var checkBuffer = new byte[(int)Math.Min(BinaryCheckBytes, fileInfo.Length)];
        fileStream.ReadExactly(checkBuffer);
        if (Array.IndexOf(checkBuffer, (byte)0) >= 0)
        {
            return Results.Ok(new { Kind = "binary", TotalBytes = fileInfo.Length });
        }

        var chunkEnd = Math.Clamp(endByte ?? fileInfo.Length, 0, fileInfo.Length);
        var chunkStart = Math.Max(0, chunkEnd - PreviewChunkBytes);
        var chunkBuffer = new byte[chunkEnd - chunkStart];
        fileStream.Position = chunkStart;
        fileStream.ReadExactly(chunkBuffer);

        // A chunk that starts mid-file may start in the middle of a UTF-8 character; skip to the next whole one.
        var skippedBytes = 0;
        while (chunkStart > 0 && skippedBytes < chunkBuffer.Length && skippedBytes < 3 && (chunkBuffer[skippedBytes] & 0b1100_0000) == 0b1000_0000)
        {
            skippedBytes++;
        }

        var chunkText = Encoding.UTF8.GetString(chunkBuffer, skippedBytes, chunkBuffer.Length - skippedBytes);
        return Results.Ok(new { Kind = "text", TotalBytes = fileInfo.Length, StartByte = chunkStart + skippedBytes, EndByte = chunkEnd, Text = chunkText });
    }

    private static IResult Raw(FileRoots fileRoots, string rootName, string relativePath, bool asDownload)
    {
        var root = fileRoots.GetRoot(rootName);
        var filePath = fileRoots.Resolve(root, relativePath);
        if (!File.Exists(filePath))
        {
            throw new FileAccessDeniedException("That file doesn't exist.");
        }

        var contentType = ContentTypes.TryGetContentType(filePath, out var knownContentType) ? knownContentType : "application/octet-stream";
        // SVG shown inline could run scripts on this page's origin, so it only ever downloads.
        var forceDownload = asDownload || contentType == "image/svg+xml";
        return Results.File(filePath, contentType, forceDownload ? Path.GetFileName(filePath) : null, enableRangeProcessing: true);
    }

    /// <summary>
    /// An HTML page opened from the Files page runs sandboxed like an artifact, so its scripts can't act as Shapto on Rhodes.
    /// </summary>
    private static void SandboxIfPage(HttpContext httpContext, string filePath)
    {
        var extension = Path.GetExtension(filePath);
        if (extension.Equals(".html", StringComparison.OrdinalIgnoreCase) || extension.Equals(".htm", StringComparison.OrdinalIgnoreCase) || extension.Equals(".xhtml", StringComparison.OrdinalIgnoreCase))
        {
            httpContext.Response.Headers.ContentSecurityPolicy = ArtifactEndpoints.SandboxPolicy;
        }
    }

    /// <summary>
    /// The folder as a zip. Built in a temporary file (the zip writer needs to write synchronously), which is deleted
    /// once it's been sent. Trash folders and links that lead outside the root are left out.
    /// </summary>
    private static IResult Zip(FileRoots fileRoots, string rootName, string? relativePath)
    {
        var root = fileRoots.GetRoot(rootName);
        var folderPath = fileRoots.Resolve(root, relativePath);
        if (!Directory.Exists(folderPath))
        {
            throw new FileAccessDeniedException("That folder doesn't exist.");
        }

        var temporaryZipPath = Path.Combine(Path.GetTempPath(), $"rhodes-zip-{Guid.NewGuid():N}.zip");
        using (var zipArchive = ZipFile.Open(temporaryZipPath, ZipArchiveMode.Create))
        {
            AddFolderToZip(zipArchive, root.Path, folderPath, "");
        }

        var zipStream = new FileStream(temporaryZipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.DeleteOnClose);
        var folderName = folderPath == root.Path ? root.Name : Path.GetFileName(folderPath);
        return Results.File(zipStream, "application/zip", folderName + ".zip");
    }

    private static void AddFolderToZip(ZipArchive zipArchive, string rootPath, string folderPath, string entryPrefix)
    {
        foreach (var entryInfo in new DirectoryInfo(folderPath).EnumerateFileSystemInfos())
        {
            if (entryInfo.Name == FileRoots.TrashFolderName || !FileRoots.LinkStaysInside(rootPath, entryInfo.FullName))
            {
                continue;
            }

            var entryName = entryPrefix + entryInfo.Name;
            if (entryInfo is DirectoryInfo)
            {
                zipArchive.CreateEntry(entryName + "/");
                AddFolderToZip(zipArchive, rootPath, entryInfo.FullName, entryName + "/");
            }
            else
            {
                try
                {
                    zipArchive.CreateEntryFromFile(entryInfo.FullName, entryName, CompressionLevel.Fastest);
                }
                catch (IOException)
                {
                    // A file another program has locked; the rest of the zip still goes out.
                }
            }
        }
    }

    private static IResult CreateFolder(FileRoots fileRoots, FileChangeRequest changeRequest)
    {
        var root = fileRoots.GetRoot(changeRequest.Root);
        var parentPath = fileRoots.ResolveForChange(root, changeRequest.Path, allowRootFolder: true);
        var newFolderPath = Path.Combine(parentPath, FileRoots.CheckName(changeRequest.Name));
        if (Path.Exists(newFolderPath))
        {
            throw new FileAccessDeniedException("Something with that name is already there.");
        }

        Directory.CreateDirectory(newFolderPath);
        return Results.Ok();
    }

    private static IResult Rename(FileRoots fileRoots, FileChangeRequest changeRequest)
    {
        var root = fileRoots.GetRoot(changeRequest.Root);
        var currentPath = fileRoots.ResolveForChange(root, changeRequest.Path, allowRootFolder: false);
        var newPath = Path.Combine(Path.GetDirectoryName(currentPath)!, FileRoots.CheckName(changeRequest.Name));
        if (!Path.Exists(currentPath))
        {
            throw new FileAccessDeniedException("That doesn't exist anymore.");
        }

        if (Path.Exists(newPath))
        {
            throw new FileAccessDeniedException("Something with that name is already there.");
        }

        if (Directory.Exists(currentPath))
        {
            Directory.Move(currentPath, newPath);
        }
        else
        {
            File.Move(currentPath, newPath);
        }

        return Results.Ok();
    }

    /// <summary>
    /// Moves the file or folder into the root's .rhodes-trash folder, with the time in front of its name.
    /// Emptying the trash is left to Dolphin, on purpose.
    /// </summary>
    private static IResult MoveToTrash(FileRoots fileRoots, FileChangeRequest changeRequest)
    {
        var root = fileRoots.GetRoot(changeRequest.Root);
        var currentPath = fileRoots.ResolveForChange(root, changeRequest.Path, allowRootFolder: false);
        var trashFolderPath = Path.Combine(root.Path, FileRoots.TrashFolderName);
        if (string.Equals(currentPath, trashFolderPath, StringComparison.Ordinal))
        {
            throw new FileAccessDeniedException("The trash folder can't go in the trash. Empty it in Dolphin.");
        }

        Directory.CreateDirectory(trashFolderPath);
        var trashedPath = Path.Combine(trashFolderPath, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Path.GetFileName(currentPath)}");
        if (Directory.Exists(currentPath))
        {
            Directory.Move(currentPath, trashedPath);
        }
        else if (File.Exists(currentPath) || new FileInfo(currentPath).LinkTarget is not null)
        {
            File.Move(currentPath, trashedPath);
        }
        else
        {
            throw new FileAccessDeniedException("That doesn't exist anymore.");
        }

        return Results.Ok();
    }

    /// <summary>
    /// Saves the uploaded files into the folder. A name that's already taken gets " (2)", " (3)"… instead of overwriting.
    /// </summary>
    private static async Task<IResult> UploadAsync(HttpContext httpContext, FileRoots fileRoots, CancellationToken cancellationToken)
    {
        var uploadForm = await httpContext.Request.ReadFormAsync(cancellationToken);
        var root = fileRoots.GetRoot(uploadForm["root"]);
        var folderPath = fileRoots.ResolveForChange(root, uploadForm["path"], allowRootFolder: true);
        if (!Directory.Exists(folderPath))
        {
            throw new FileAccessDeniedException("That folder doesn't exist.");
        }

        var savedNames = new List<string>();
        foreach (var uploadedFile in uploadForm.Files)
        {
            var targetPath = FindFreePath(Path.Combine(folderPath, FileRoots.CheckName(Path.GetFileName(uploadedFile.FileName))));
            await using var targetStream = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write);
            await uploadedFile.CopyToAsync(targetStream, cancellationToken);
            savedNames.Add(Path.GetFileName(targetPath));
        }

        return Results.Ok(savedNames);
    }

    private static string FindFreePath(string wantedPath)
    {
        if (!Path.Exists(wantedPath))
        {
            return wantedPath;
        }

        var folderPath = Path.GetDirectoryName(wantedPath)!;
        var baseName = Path.GetFileNameWithoutExtension(wantedPath);
        var extension = Path.GetExtension(wantedPath);
        for (var copyNumber = 2; ; copyNumber++)
        {
            var candidatePath = Path.Combine(folderPath, $"{baseName} ({copyNumber}){extension}");
            if (!Path.Exists(candidatePath))
            {
                return candidatePath;
            }
        }
    }

    private static IResult Guard(Func<IResult> action)
    {
        try
        {
            return action();
        }
        catch (FileAccessDeniedException exception)
        {
            return Results.BadRequest(exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static async Task<IResult> GuardAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (FileAccessDeniedException exception)
        {
            return Results.BadRequest(exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or BadHttpRequestException)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}
