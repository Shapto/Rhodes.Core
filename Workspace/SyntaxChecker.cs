using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Rhodes.Core.Workspace;

/// <summary>
/// A quick syntax check right after write_file or edit_file, so a broken file is caught in the same step instead of at the
/// next build (or in RimWorld's log). XML (Defs, patches, .csproj) and JSON are parsed in-process; Python, shell scripts and
/// JavaScript go to python3, bash -n and node --check when those are installed, with a short timeout. Returns null when the
/// file is fine, its kind isn't checked, or no checker is available: a clean edit adds nothing to her context.
/// After alex's post-edit syntax tier (Apache-2.0).
/// </summary>
public static class SyntaxChecker
{
    private const long MaximumFileBytes = 2 * 1024 * 1024;
    private const int MaximumMessageCharacters = 400;
    private static readonly TimeSpan CheckerTimeout = TimeSpan.FromSeconds(4);

    private static readonly HashSet<string> XmlExtensions = new(StringComparer.OrdinalIgnoreCase) { ".xml", ".csproj", ".props", ".targets", ".xaml", ".axaml", ".config", ".resx", ".svg" };
    private static readonly HashSet<string> JsonExtensions = new(StringComparer.OrdinalIgnoreCase) { ".json", ".jsonc" };

    public static async Task<string?> CheckAsync(string filePath, CancellationToken cancellationToken)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists || fileInfo.Length > MaximumFileBytes)
        {
            return null;
        }

        var extension = fileInfo.Extension;
        if (XmlExtensions.Contains(extension))
        {
            return CheckXml(await File.ReadAllTextAsync(filePath, cancellationToken));
        }

        if (JsonExtensions.Contains(extension))
        {
            return CheckJson(await File.ReadAllTextAsync(filePath, cancellationToken));
        }

        return extension.ToLowerInvariant() switch
        {
            ".py" => await RunCheckerAsync("python3", ["-B", "-c", "import sys\ntry:\n compile(open(sys.argv[1], 'rb').read(), sys.argv[1], 'exec')\nexcept SyntaxError as error:\n print(f'line {error.lineno}: {error.msg}', file=sys.stderr)\n sys.exit(1)", filePath], cancellationToken),
            ".sh" or ".bash" => await RunCheckerAsync("bash", ["-n", filePath], cancellationToken),
            ".js" or ".mjs" or ".cjs" => await RunCheckerAsync("node", ["--check", filePath], cancellationToken),
            _ => null,
        };
    }

    /// <summary>
    /// The line the tool result gets when the check found something, or "" when it didn't.
    /// </summary>
    public static string DescribeProblem(string? problem, string shownPath)
    {
        return problem is null ? "" : $"\n[Syntax check: {shownPath} doesn't parse: {problem}. Fix this before anything else.]";
    }

    private static string? CheckXml(string text)
    {
        try
        {
            XDocument.Parse(text, LoadOptions.SetLineInfo);
            return null;
        }
        catch (XmlException exception)
        {
            return Shorten(exception.Message);
        }
    }

    private static string? CheckJson(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return null;
        }
        catch (JsonException exception)
        {
            return Shorten(exception.Message);
        }
    }

    private static async Task<string?> RunCheckerAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(program)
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

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new Win32Exception();
        }
        catch (Win32Exception)
        {
            // The checker isn't installed: no check rather than a false alarm.
            return null;
        }

        using (process)
        {
            process.StandardInput.Close();
            var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(CheckerTimeout);
            try
            {
                await process.WaitForExitAsync(timeoutSource.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                process.Kill(entireProcessTree: true);
                return null;
            }

            if (process.ExitCode == 0)
            {
                return null;
            }

            var errorText = (await errorTask).Trim();
            var outputText = (await outputTask).Trim();
            var message = errorText.Length > 0 ? errorText : outputText;
            return message.Length == 0 ? null : Shorten(message.Replace(Path.GetDirectoryName(arguments[^1]) + Path.DirectorySeparatorChar, ""));
        }
    }

    /// <summary>
    /// Keeps the end of a long message: tracebacks put the actual parse error last.
    /// </summary>
    private static string Shorten(string message)
    {
        var oneLine = message.ReplaceLineEndings(" ").Trim();
        return oneLine.Length <= MaximumMessageCharacters ? oneLine : "…" + oneLine[^MaximumMessageCharacters..];
    }
}
