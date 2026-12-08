using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Rhodes.Core.Workspace;

/// <summary>
/// What the agents last saw of each workspace file: a hash of its text when read_file read it or write_file or edit_file wrote it.
/// write_file uses it to refuse replacing a file nobody has read, or one that changed since (Shapto editing it in Rider,
/// a command reformatting it): writing her older copy over it would silently undo that. edit_file doesn't need it, since
/// its old_text has to match what's in the file now. Kept in memory only: after a restart she reads a file once before
/// replacing it. After hermes-agent's stale-overwrite guard (MIT).
/// </summary>
public static class FileReadLedger
{
    private static readonly ConcurrentDictionary<string, string> seenHashes = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>
    /// Notes the file's text as an agent saw or wrote it.
    /// </summary>
    public static void Record(string fullPath, string fileText)
    {
        seenHashes[Path.GetFullPath(fullPath)] = Hash(fileText);
    }

    /// <summary>
    /// Why replacing this existing file would overwrite something unseen, in words for her; null when it's safe
    /// (the file doesn't exist, or it's exactly what was last read or written).
    /// </summary>
    public static string? DescribeStaleOverwrite(string fullPath, string shownPath)
    {
        if (!File.Exists(fullPath))
        {
            return null;
        }

        if (!seenHashes.TryGetValue(Path.GetFullPath(fullPath), out var seenHash))
        {
            return $"{shownPath} already exists and you haven't read it, so replacing it could throw away what's in it. read_file it first (or use edit_file to change part of it).";
        }

        string currentText;
        try
        {
            currentText = File.ReadAllText(fullPath);
        }
        catch (IOException)
        {
            return null;
        }

        return Hash(currentText) == seenHash ? null : $"{shownPath} changed since you last read it (Shapto may have edited it, or a command changed it). Replacing it now would undo that. read_file it again and work from what's there now (edit_file is the safer way to change part of it).";
    }

    private static string Hash(string text)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"))));
    }
}
