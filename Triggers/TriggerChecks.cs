using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Rhodes.Core.Tools;

namespace Rhodes.Core.Triggers;

/// <summary>
/// Small helpers the checks share: quoting for haven's shell, running a local program, and matching log lines.
/// </summary>
internal static class TriggerCheckHelpers
{
    public const int MaximumReadBytes = 1024 * 1024;

    /// <summary>
    /// Wraps text in single quotes for a POSIX shell, so a path or name can't break out of the command.
    /// </summary>
    public static string ShellQuote(string text)
    {
        return "'" + text.Replace("'", "'\\''") + "'";
    }

    /// <summary>
    /// Runs a program on the laptop with separate stdout and stderr, extra environment variables, and a timeout.
    /// </summary>
    public static async Task<(int? ExitCode, string Output, string Errors)> RunLocalAsync(string fileName, IEnumerable<string> arguments, string workingFolder, IReadOnlyDictionary<string, string> environment, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingFolder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (variableName, variableValue) in environment)
        {
            startInfo.Environment[variableName] = variableValue;
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        process.StandardInput.Close();
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorsTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already finished.
            }

            cancellationToken.ThrowIfCancellationRequested();
            return (null, "", $"timed out after {timeout.TotalSeconds:0} s");
        }

        return (process.ExitCode, await outputTask, await errorsTask);
    }

    /// <summary>
    /// The lines of text that match the pattern, newest last. A broken pattern throws with a readable message.
    /// </summary>
    public static IReadOnlyList<string> FindMatchingLines(string text, string pattern)
    {
        Regex matcher;
        try
        {
            matcher = new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException($"The pattern isn't a valid regex: {exception.Message}");
        }

        return text.Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => line.Length > 0 && matcher.IsMatch(line))
            .ToList();
    }

    public static string DescribeMatches(IReadOnlyList<string> matchingLines, string where, int maximumLines)
    {
        var shownLines = matchingLines.TakeLast(maximumLines).Select(line => line.Length > 300 ? line[..300] + "…" : line);
        var header = matchingLines.Count == 1 ? $"1 new matching line in {where}:" : $"{matchingLines.Count} new matching lines in {where}" + (matchingLines.Count > maximumLines ? $" (the last {maximumLines}):" : ":");
        return header + "\n" + string.Join("\n", shownLines);
    }
}

/// <summary>
/// A number on haven over a threshold: disk use, memory use, GPU or CPU temperature, load, or whether haven answers at all.
/// </summary>
public sealed class HavenMetricCheck : ITriggerCheck
{
    private readonly HavenConnection havenConnection;

    public HavenMetricCheck(HavenConnection havenConnection)
    {
        this.havenConnection = havenConnection;
    }

    public string Kind => "haven_metric";

    public string Title => "haven: number over a limit";

    public string Description => "Fires once when a reading on haven goes over the limit, and again only after it has been back under it. \"reachable\" fires when haven doesn't answer over ssh.";

    public int DefaultIntervalMinutes => 15;

    public IReadOnlyList<TriggerField> Fields =>
    [
        new("metric", "Reading", "select", "disk", "What to watch.", ["disk", "memory", "gpu_temperature", "cpu_temperature", "load", "reachable"]),
        new("mount", "Disk (for disk)", "text", "", "A mount point like /DATA or /mnt/SSDStorage. Empty means every disk."),
        new("above", "Limit", "number", "90", "Percent for disk and memory, °C for temperatures, the 1-minute load for load. Not used for reachable."),
    ];

    public async Task<TriggerCheckResult> RunAsync(TriggerDefinition trigger, CancellationToken cancellationToken)
    {
        var metric = trigger.GetSetting("metric", "disk");
        var limit = trigger.GetNumberSetting("above", 90);
        var command = metric switch
        {
            "disk" => "df -P -x tmpfs -x devtmpfs -x squashfs -x overlay -x efivarfs 2>/dev/null",
            "memory" => "free -m",
            "gpu_temperature" => "nvidia-smi --query-gpu=temperature.gpu --format=csv,noheader,nounits",
            "cpu_temperature" => "for sensorFolder in /sys/class/hwmon/hwmon*; do [ \"$(cat $sensorFolder/name 2>/dev/null)\" = k10temp ] && cat $sensorFolder/temp1_input; done",
            "load" => "cat /proc/loadavg",
            "reachable" => "true",
            _ => throw new InvalidOperationException($"Unknown reading \"{metric}\"."),
        };

        var result = await havenConnection.RunAsync(command, TimeSpan.FromSeconds(30), cancellationToken);
        if (result.Unreachable || result.TimedOut)
        {
            var reason = result.TimedOut ? "ssh timed out" : result.Output.Trim();
            return metric == "reachable" ? TriggerCheckResult.Bad($"haven doesn't answer over ssh: {reason}", null) : TriggerCheckResult.Failed($"haven didn't answer: {reason}", null);
        }

        if (result.ExitCode is not 0)
        {
            return TriggerCheckResult.Failed($"the command failed on haven (exit {result.ExitCode}): {result.Output.Trim()}", null);
        }

        return metric switch
        {
            "disk" => CheckDisks(result.Output, trigger.GetSetting("mount"), limit),
            "memory" => CheckMemory(result.Output, limit),
            "gpu_temperature" => CheckSingleNumber(result.Output, limit, "the GPU is at {0} °C", 1),
            "cpu_temperature" => CheckSingleNumber(result.Output, limit, "the CPU is at {0} °C", 1000),
            "load" => CheckSingleNumber(result.Output.Split(' ').FirstOrDefault() ?? "", limit, "the 1-minute load is {0}", 1),
            _ => TriggerCheckResult.Ok("haven answers over ssh", null),
        };
    }

    private static TriggerCheckResult CheckDisks(string dfOutput, string mountFilter, double limit)
    {
        var disks = dfOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(columns => columns.Length >= 6 && columns[4].EndsWith('%'))
            .Select(columns => (Mount: string.Join(' ', columns[5..]), UsedPercent: double.Parse(columns[4].TrimEnd('%'), CultureInfo.InvariantCulture)))
            .Where(disk => mountFilter.Length == 0 || disk.Mount == mountFilter)
            .ToList();
        if (disks.Count == 0)
        {
            return TriggerCheckResult.Failed(mountFilter.Length == 0 ? "df listed no disks" : $"haven has no disk mounted at {mountFilter} (is the drive missing?)", null);
        }

        var fullDisks = disks.Where(disk => disk.UsedPercent >= limit).ToList();
        var summary = string.Join(", ", disks.Select(disk => $"{disk.Mount} {disk.UsedPercent:0}%"));
        return fullDisks.Count > 0 ? TriggerCheckResult.Bad($"{string.Join(", ", fullDisks.Select(disk => $"{disk.Mount} is {disk.UsedPercent:0}% full"))} (limit {limit:0}%). All disks: {summary}", null) : TriggerCheckResult.Ok(summary, null);
    }

    private static TriggerCheckResult CheckMemory(string freeOutput, double limit)
    {
        var memoryLine = freeOutput.Split('\n').FirstOrDefault(line => line.StartsWith("Mem:", StringComparison.Ordinal));
        var columns = memoryLine?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (columns is null || columns.Length < 7)
        {
            return TriggerCheckResult.Failed("couldn't read free's output", null);
        }

        var totalMegabytes = double.Parse(columns[1], CultureInfo.InvariantCulture);
        var availableMegabytes = double.Parse(columns[6], CultureInfo.InvariantCulture);
        var usedPercent = (totalMegabytes - availableMegabytes) / totalMegabytes * 100;
        var text = $"memory is {usedPercent:0}% used ({(totalMegabytes - availableMegabytes) / 1024:0.0} of {totalMegabytes / 1024:0.0} GB)";
        return usedPercent >= limit ? TriggerCheckResult.Bad(text + $" (limit {limit:0}%)", null) : TriggerCheckResult.Ok(text, null);
    }

    private static TriggerCheckResult CheckSingleNumber(string output, double limit, string textFormat, double divisor)
    {
        var readings = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => double.TryParse(line, NumberStyles.Float, CultureInfo.InvariantCulture, out var reading) ? reading / divisor : (double?)null)
            .Where(reading => reading is not null)
            .Select(reading => reading!.Value)
            .ToList();
        if (readings.Count == 0)
        {
            return TriggerCheckResult.Failed($"haven gave no reading (\"{output.Trim()}\")", null);
        }

        var highest = readings.Max();
        var text = string.Format(CultureInfo.InvariantCulture, textFormat, highest.ToString("0.#", CultureInfo.InvariantCulture));
        return highest >= limit ? TriggerCheckResult.Bad(text + $" (limit {limit:0.#})", null) : TriggerCheckResult.Ok(text, null);
    }
}

/// <summary>
/// haven's Docker containers: named ones that aren't running, any container that stopped, and restarts (a container
/// that crashed and came back while the laptop slept still shows as a higher restart count).
/// </summary>
public sealed class HavenContainerCheck : ITriggerCheck
{
    private readonly HavenConnection havenConnection;

    public HavenContainerCheck(HavenConnection havenConnection)
    {
        this.havenConnection = havenConnection;
    }

    public string Kind => "haven_container";

    public string Title => "haven: container stopped or restarted";

    public string Description => "With names: fires when one of them isn't running (once, until it's back). With *: fires when any container that was running stops. Both fire when a container restarted. A stop with a quiet exit code (by default 0 and 143: stopped on purpose, e.g. in CasaOS) doesn't fire.";

    public int DefaultIntervalMinutes => 10;

    public IReadOnlyList<TriggerField> Fields =>
    [
        new("containers", "Containers", "text", "*", "Names separated by commas (as haven_containers list shows them), or * for every container that's running now."),
        new("quiet_exit_codes", "Quiet exit codes", "text", "0,143", "Exit codes that mean it was stopped on purpose, so they don't fire: 0 is a clean exit, 143 a normal docker stop. Crashes (1, 139…) and out-of-memory kills always fire. Empty to report every stop."),
    ];

    // "Exited (137) 2 minutes ago" → 137.
    private static readonly Regex ExitCodePattern = new(@"^Exited \((-?\d+)\)", RegexOptions.Compiled);

    private sealed record ContainerCursor(List<string> Running, Dictionary<string, int> Restarts);

    public async Task<TriggerCheckResult> RunAsync(TriggerDefinition trigger, CancellationToken cancellationToken)
    {
        var docker = havenConnection.DockerCommand;
        var command = docker + " ps -a --format '{{.Names}}|{{.State}}|{{.Status}}'; echo '---'; " + docker + " inspect --format '{{.Name}}|{{.RestartCount}}|{{.State.OOMKilled}}' $(" + docker + " ps -aq)";
        var result = await havenConnection.RunAsync(command, TimeSpan.FromSeconds(30), cancellationToken);
        if (result.Unreachable || result.TimedOut || result.ExitCode is not 0)
        {
            return TriggerCheckResult.Failed($"couldn't list haven's containers: {result.Output.Trim()}", trigger.Cursor);
        }

        var outputParts = result.Output.Split("---", 2);
        var containers = outputParts[0].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('|'))
            .Where(columns => columns.Length >= 3)
            .ToDictionary(columns => columns[0], columns => (State: columns[1], Status: columns[2]));
        var inspectColumns = (outputParts.Length > 1 ? outputParts[1] : "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('|'))
            .Where(columns => columns.Length >= 2 && int.TryParse(columns[1], out _))
            .ToList();
        var restarts = inspectColumns.ToDictionary(columns => columns[0].TrimStart('/'), columns => int.Parse(columns[1]));
        var outOfMemoryNames = inspectColumns
            .Where(columns => columns.Length >= 3 && columns[2] == "true")
            .Select(columns => columns[0].TrimStart('/'))
            .ToHashSet();
        var quietExitCodes = trigger.GetSetting("quiet_exit_codes", "0,143").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();

        // Stopped on purpose: exited with a quiet code and not killed for memory. Those don't fire.
        bool StoppedOnPurpose(string name)
        {
            return containers.TryGetValue(name, out var container) && !outOfMemoryNames.Contains(name) && ExitCodePattern.Match(container.Status) is { Success: true } exitMatch && quietExitCodes.Contains(exitMatch.Groups[1].Value);
        }

        string DescribeStop(string name, string verb)
        {
            return containers.TryGetValue(name, out var container) ? $"{name} {verb} ({container.Status}{(outOfMemoryNames.Contains(name) ? ", killed for running out of memory" : "")})" : $"{name} is gone";
        }

        var previous = ReadCursor(trigger.Cursor);
        var runningNow = containers.Where(container => container.Value.State == "running").Select(container => container.Key).ToList();
        var newCursor = JsonSerializer.Serialize(new ContainerCursor(runningNow, restarts));

        var restartedNames = previous is null ? [] : restarts.Where(restart => previous.Restarts.TryGetValue(restart.Key, out var previousCount) && restart.Value > previousCount).Select(restart => $"{restart.Key} restarted {restart.Value - previous.Restarts[restart.Key]}×").ToList();
        var watchSetting = trigger.GetSetting("containers", "*");
        List<string> problems;
        bool isEvent;
        if (watchSetting == "*")
        {
            // Every container that was running last time and isn't now. Next check it's no longer in the running list,
            // so a container stopped on purpose is reported once, not forever.
            problems = previous is null ? [] : previous.Running.Where(name => !runningNow.Contains(name) && !StoppedOnPurpose(name)).Select(name => DescribeStop(name, "stopped")).ToList();
            isEvent = true;
        }
        else
        {
            var watchedNames = watchSetting.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            problems = watchedNames.Where(name => !runningNow.Contains(name) && !StoppedOnPurpose(name)).Select(name => containers.ContainsKey(name) ? DescribeStop(name, "isn't running") : $"there's no container named {name}").ToList();
            restartedNames = restartedNames.Where(restartLine => watchedNames.Any(name => restartLine.StartsWith(name + " ", StringComparison.Ordinal))).ToList();
            isEvent = false;
        }

        var findings = problems.Concat(restartedNames).ToList();
        if (findings.Count == 0)
        {
            // Only the ones that were running last check, so each deliberate stop is mentioned once, not forever.
            var quietStops = (previous?.Running ?? []).Where(name => !runningNow.Contains(name) && StoppedOnPurpose(name)).ToList();
            var quietNote = quietStops.Count > 0 ? $" (stopped on purpose: {string.Join(", ", quietStops)})" : "";
            return TriggerCheckResult.Ok($"{runningNow.Count} of {containers.Count} containers running{quietNote}", newCursor);
        }

        return TriggerCheckResult.Bad(string.Join("; ", findings), newCursor, isEvent || restartedNames.Count > 0);
    }

    private static ContainerCursor? ReadCursor(string? cursorText)
    {
        if (string.IsNullOrWhiteSpace(cursorText))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ContainerCursor>(cursorText);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// New lines matching a pattern in a log: a file on the laptop, a file on haven, or a haven container's log.
/// The first check only notes where the log ends, so old lines never fire.
/// </summary>
public sealed class LogWatchCheck : ITriggerCheck
{
    private readonly HavenConnection havenConnection;

    public LogWatchCheck(HavenConnection havenConnection)
    {
        this.havenConnection = havenConnection;
    }

    public string Kind => "log_watch";

    public string Title => "log: new matching lines";

    public string Description => "Fires when lines matching the pattern were added since the last check. A log that was rotated or cleared starts over from the top.";

    public int DefaultIntervalMinutes => 10;

    public IReadOnlyList<TriggerField> Fields =>
    [
        new("source", "Where", "select", "haven_container", "A file on this laptop, a file on haven, or a haven container's log.", ["laptop_file", "haven_file", "haven_container"]),
        new("path", "File or container", "text", "", "A full path like /home/sinclair/RhodesIsland/Logs/core.log, or a container name."),
        new("pattern", "Pattern (regex)", "text", "(?i)\\b(error|exception|fatal|crash)", "Lines matching this count. (?i) at the start ignores case."),
        new("maximum_lines", "Lines to pass on", "number", "20", "At most this many of the newest matching lines go into the card or the wake."),
    ];

    public async Task<TriggerCheckResult> RunAsync(TriggerDefinition trigger, CancellationToken cancellationToken)
    {
        var source = trigger.GetSetting("source", "haven_container");
        var path = trigger.GetSetting("path");
        var pattern = trigger.GetSetting("pattern", "(?i)\\b(error|exception|fatal|crash)");
        var maximumLines = (int)trigger.GetNumberSetting("maximum_lines", 20);
        if (path.Length == 0)
        {
            return TriggerCheckResult.Failed("no file or container set", trigger.Cursor);
        }

        var (newText, newCursor, error) = source switch
        {
            "laptop_file" => await ReadLaptopFileAsync(path, trigger.Cursor, cancellationToken),
            "haven_file" => await ReadHavenFileAsync(path, trigger.Cursor, cancellationToken),
            "haven_container" => await ReadContainerLogAsync(path, trigger.Cursor, cancellationToken),
            _ => ("", trigger.Cursor, $"unknown source \"{source}\""),
        };
        if (error is not null)
        {
            return TriggerCheckResult.Failed(error, trigger.Cursor);
        }

        var matchingLines = TriggerCheckHelpers.FindMatchingLines(newText, pattern);
        return matchingLines.Count == 0 ? TriggerCheckResult.Ok("no new matching lines", newCursor) : TriggerCheckResult.Bad(TriggerCheckHelpers.DescribeMatches(matchingLines, path, maximumLines), newCursor, isEvent: true);
    }

    private static async Task<(string Text, string? Cursor, string? Error)> ReadLaptopFileAsync(string path, string? cursor, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return ("", cursor, $"{path} doesn't exist on the laptop");
        }

        await using var fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var fileLength = fileStream.Length;
        if (!long.TryParse(cursor, out var offset))
        {
            return ("", fileLength.ToString(CultureInfo.InvariantCulture), null);
        }

        offset = fileLength < offset ? 0 : Math.Max(offset, fileLength - TriggerCheckHelpers.MaximumReadBytes);
        fileStream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[fileLength - offset];
        await fileStream.ReadExactlyAsync(buffer, cancellationToken);
        return (Encoding.UTF8.GetString(buffer), fileLength.ToString(CultureInfo.InvariantCulture), null);
    }

    private async Task<(string Text, string? Cursor, string? Error)> ReadHavenFileAsync(string path, string? cursor, CancellationToken cancellationToken)
    {
        var quotedPath = TriggerCheckHelpers.ShellQuote(path);
        long.TryParse(cursor, out var offset);
        // First line: the file's size now; the rest: everything after the old offset (or nothing on the first check).
        var command = $"size=$(stat -c %s {quotedPath}) || exit 3; echo $size; " +
            (cursor is null ? "" : $"start={offset}; [ $size -lt $start ] && start=0; [ $((size - start)) -gt {TriggerCheckHelpers.MaximumReadBytes} ] && start=$((size - {TriggerCheckHelpers.MaximumReadBytes})); tail -c +$((start + 1)) {quotedPath}");
        var result = await havenConnection.RunAsync(command, TimeSpan.FromSeconds(45), cancellationToken);
        if (result.Unreachable || result.TimedOut || result.ExitCode is not 0)
        {
            return ("", cursor, result.ExitCode == 3 ? $"{path} doesn't exist on haven" : $"couldn't read {path} on haven: {result.Output.Trim()}");
        }

        var firstLineEnd = result.Output.IndexOf('\n');
        var sizeText = (firstLineEnd < 0 ? result.Output : result.Output[..firstLineEnd]).Trim();
        return (firstLineEnd < 0 || cursor is null ? "" : result.Output[(firstLineEnd + 1)..], sizeText, null);
    }

    private async Task<(string Text, string? Cursor, string? Error)> ReadContainerLogAsync(string containerName, string? cursor, CancellationToken cancellationToken)
    {
        // The cursor is the unix time of the last check; docker logs --since picks up from there, sleep or not.
        var checkStartedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        if (cursor is null)
        {
            return ("", checkStartedAt, null);
        }

        var command = $"{havenConnection.DockerCommand} logs --since {TriggerCheckHelpers.ShellQuote(cursor)} {TriggerCheckHelpers.ShellQuote(containerName)} 2>&1 | tail -n 5000";
        var result = await havenConnection.RunAsync(command, TimeSpan.FromSeconds(45), cancellationToken);
        if (result.Unreachable || result.TimedOut)
        {
            return ("", cursor, "haven didn't answer");
        }

        if (result.Output.Contains("No such container", StringComparison.Ordinal))
        {
            return ("", cursor, $"haven has no container named {containerName}");
        }

        return (result.Output, checkStartedAt, null);
    }
}

/// <summary>
/// A branch on a git remote (GitHub, haven's Forgejo) moved: someone pushed. Runs git ls-remote on the laptop.
/// </summary>
public sealed class GitRemoteCheck : ITriggerCheck
{
    public string Kind => "git_remote";

    public string Title => "git: new commits pushed";

    public string Description => "Fires when the branch points at a different commit than last time. Uses the laptop's git and its credentials; nothing is cloned.";

    public int DefaultIntervalMinutes => 15;

    public IReadOnlyList<TriggerField> Fields =>
    [
        new("url", "Repository URL", "text", "", "e.g. https://github.com/Shapto/Rhodes.Core or a Forgejo URL on haven."),
        new("branch", "Branch", "text", "", "Empty means the default branch (HEAD)."),
    ];

    public async Task<TriggerCheckResult> RunAsync(TriggerDefinition trigger, CancellationToken cancellationToken)
    {
        var url = trigger.GetSetting("url");
        var branch = trigger.GetSetting("branch");
        if (url.Length == 0)
        {
            return TriggerCheckResult.Failed("no repository URL set", trigger.Cursor);
        }

        var reference = branch.Length == 0 ? "HEAD" : "refs/heads/" + branch;
        var environment = new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0" };
        var (exitCode, output, errors) = await TriggerCheckHelpers.RunLocalAsync("git", ["ls-remote", "--", url, reference], Path.GetTempPath(), environment, TimeSpan.FromSeconds(30), cancellationToken);
        if (exitCode is not 0)
        {
            return TriggerCheckResult.Failed($"git ls-remote failed: {errors.Trim()}", trigger.Cursor);
        }

        var commitHash = output.Split('\t', 2)[0].Trim();
        if (commitHash.Length == 0)
        {
            return TriggerCheckResult.Failed($"the remote has no {(branch.Length == 0 ? "default branch" : "branch " + branch)}", trigger.Cursor);
        }

        var branchName = branch.Length == 0 ? "the default branch" : branch;
        if (trigger.Cursor is null || trigger.Cursor == commitHash)
        {
            return TriggerCheckResult.Ok($"{branchName} is at {commitHash[..Math.Min(8, commitHash.Length)]}", commitHash);
        }

        return TriggerCheckResult.Bad($"{branchName} of {url} moved from {trigger.Cursor[..Math.Min(8, trigger.Cursor.Length)]} to {commitHash[..Math.Min(8, commitHash.Length)]}", commitHash, isEvent: true);
    }
}

/// <summary>
/// A web address that's down, or whose page changed.
/// </summary>
public sealed class HttpCheck : ITriggerCheck
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(20) };

    public string Kind => "http";

    public string Title => "web: down or changed";

    public string Description => "\"down\" fires once when the address stops answering with the expected status. \"change\" fires each time the page's content changes.";

    public int DefaultIntervalMinutes => 30;

    public IReadOnlyList<TriggerField> Fields =>
    [
        new("url", "Address", "text", "", "e.g. http://192.168.1.180:3000 (Forgejo) or a release page."),
        new("watch", "Watch for", "select", "down", "", ["down", "change"]),
        new("expect_status", "Expected status (for down)", "number", "200", ""),
    ];

    public async Task<TriggerCheckResult> RunAsync(TriggerDefinition trigger, CancellationToken cancellationToken)
    {
        var url = trigger.GetSetting("url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https"))
        {
            return TriggerCheckResult.Failed("the address isn't a full http(s) URL", trigger.Cursor);
        }

        var watchForChange = trigger.GetSetting("watch", "down") == "change";
        var expectedStatus = (int)trigger.GetNumberSetting("expect_status", 200);
        try
        {
            using var response = await Client.GetAsync(address, cancellationToken);
            if (!watchForChange)
            {
                var statusCode = (int)response.StatusCode;
                return statusCode == expectedStatus ? TriggerCheckResult.Ok($"answered {statusCode}", null) : TriggerCheckResult.Bad($"{url} answered {statusCode} instead of {expectedStatus}", null);
            }

            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            var contentHash = Convert.ToHexString(SHA256.HashData(body));
            if (trigger.Cursor is null || trigger.Cursor == contentHash)
            {
                return TriggerCheckResult.Ok($"unchanged ({body.Length:N0} bytes)", contentHash);
            }

            return TriggerCheckResult.Bad($"{url} changed since the last check", contentHash, isEvent: true);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            var reason = exception is TaskCanceledException ? "no answer within 20 s" : exception.Message;
            return watchForChange ? TriggerCheckResult.Failed(reason, trigger.Cursor) : TriggerCheckResult.Bad($"{url} doesn't answer: {reason}", null);
        }
    }
}

/// <summary>
/// Shapto's own check: a script in Data/triggers, so a new kind of trigger needs no rebuild. It prints one JSON line,
/// e.g. {"fire": true, "text": "what happened", "cursor": "remember this"}; see the README in that folder.
/// </summary>
public sealed class ScriptCheck : ITriggerCheck
{
    private readonly string scriptsFolder;

    public ScriptCheck(string scriptsFolder)
    {
        this.scriptsFolder = scriptsFolder;
    }

    public string Kind => "script";

    public string Title => "script: your own check";

    public string Description => "Runs a script from Data/triggers on the laptop. It prints a JSON line like {\"fire\": true, \"text\": \"…\"}. Add \"event\": true to fire every time instead of only when it turns bad.";

    public int DefaultIntervalMinutes => 30;

    public IReadOnlyList<TriggerField> Fields =>
    [
        new("file", "Script", "text", "", "A file name in Data/triggers, e.g. check-backups.sh. .sh runs with bash, .py with python3."),
        new("timeout_seconds", "Timeout (s)", "number", "60", ""),
    ];

    public async Task<TriggerCheckResult> RunAsync(TriggerDefinition trigger, CancellationToken cancellationToken)
    {
        var fileName = trigger.GetSetting("file");
        if (fileName.Length == 0 || fileName != Path.GetFileName(fileName) || fileName.StartsWith('.'))
        {
            return TriggerCheckResult.Failed("set a script file name from Data/triggers (no folders)", trigger.Cursor);
        }

        var scriptPath = Path.Combine(scriptsFolder, fileName);
        if (!File.Exists(scriptPath))
        {
            return TriggerCheckResult.Failed($"Data/triggers/{fileName} doesn't exist", trigger.Cursor);
        }

        var (program, arguments) = Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".sh" => ("bash", new[] { scriptPath }),
            ".py" => ("python3", new[] { scriptPath }),
            _ => (scriptPath, Array.Empty<string>()),
        };
        var environment = new Dictionary<string, string>
        {
            ["TRIGGER_NAME"] = trigger.Name,
            ["TRIGGER_CURSOR"] = trigger.Cursor ?? "",
            ["TRIGGER_LAST_STATE"] = trigger.LastState ?? "",
            ["TRIGGER_SETTINGS"] = trigger.Settings.ToJsonString(),
        };
        var timeout = TimeSpan.FromSeconds(Math.Clamp(trigger.GetNumberSetting("timeout_seconds", 60), 5, 600));
        var (exitCode, output, errors) = await TriggerCheckHelpers.RunLocalAsync(program, arguments, scriptsFolder, environment, timeout, cancellationToken);
        if (exitCode is not 0)
        {
            return TriggerCheckResult.Failed($"the script exited with {(exitCode is null ? "a timeout" : exitCode.ToString())}: {Tail(errors.Length > 0 ? errors : output)}", trigger.Cursor);
        }

        var lastLine = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        JsonObject? report;
        try
        {
            report = JsonNode.Parse(lastLine) as JsonObject;
        }
        catch (JsonException)
        {
            report = null;
        }

        if (report is null)
        {
            return TriggerCheckResult.Failed($"the script's last line isn't a JSON object: {Tail(lastLine)}", trigger.Cursor);
        }

        var fires = report["fire"] is JsonValue fireValue && fireValue.TryGetValue<bool>(out var fire) ? fire : report["state"] is JsonValue stateValue && stateValue.TryGetValue<string>(out var stateText) && stateText == "bad";
        var text = report["text"] is JsonValue textValue && textValue.TryGetValue<string>(out var reportText) ? reportText : fires ? "the script fired" : "ok";
        var newCursor = report.ContainsKey("cursor") ? report["cursor"] is JsonValue cursorValue && cursorValue.TryGetValue<string>(out var cursorText) ? cursorText : report["cursor"]?.ToJsonString() : trigger.Cursor;
        var isEvent = report["event"] is JsonValue eventValue && eventValue.TryGetValue<bool>(out var eventFlag) && eventFlag;
        return fires ? TriggerCheckResult.Bad(text, newCursor, isEvent) : TriggerCheckResult.Ok(text, newCursor);
    }

    private static string Tail(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length > 400 ? "…" + trimmed[^400..] : trimmed;
    }
}

/// <summary>
/// No check at all: fires on its schedule, for chores ("every night, look over the day's chats for loose ends").
/// With a time it fires once a day after that time, catching up when the laptop wakes if it slept through it.
/// </summary>
/// <summary>
/// Closure writes in her journal: she looks back over recent chats, jobs and her earlier entries and writes what she's been
/// thinking. Always fires, like a schedule; usually started by hand (WRITE ONE NOW on the home page, or WAKE NOW here).
/// </summary>
public sealed class JournalCheck : ITriggerCheck
{
    public const string JournalKind = "journal";

    public string Kind => JournalKind;

    public string Title => "journal: Closure writes an entry";

    public string Description => "She looks back over recent chats, jobs and her earlier entries and writes one journal entry. Fires every interval, or once a day after the time below; leave it disabled to only write when you start it. The prompt can give her something to write about.";

    public int DefaultIntervalMinutes => 1440;

    public IReadOnlyList<TriggerField> Fields =>
    [
        new("time", "Daily at (HH:mm)", "text", "", "Optional. When set, the interval is ignored and she writes once a day after this time."),
    ];

    public Task<TriggerCheckResult> RunAsync(TriggerDefinition trigger, CancellationToken cancellationToken)
    {
        return Task.FromResult(TriggerCheckResult.Bad("time to write in the journal", null, isEvent: true));
    }
}

/// <summary>
/// Fires one time, at a set local date and time, then stays quiet. If the laptop was asleep at that time, it fires on the
/// first check after it wakes. The cursor remembers that it fired; changing "at" on the page resets it (TriggerStore.Update).
/// </summary>
public sealed class OnceCheck : ITriggerCheck
{
    public const string OnceKind = "once";
    public const string TimeFormat = "yyyy-MM-dd HH:mm";
    private const string FiredCursor = "fired";

    public string Kind => OnceKind;

    public string Title => "once: at a set date and time";

    public string Description => "Fires one time, at the date and time below (the laptop's local time), then stays quiet. If the laptop was asleep then, it fires when it wakes. Good for reminders: the note is what you get.";

    public int DefaultIntervalMinutes => 1;

    public IReadOnlyList<TriggerField> Fields =>
    [
        new("at", "At (yyyy-MM-dd HH:mm)", "text", "", "Local time, e.g. 2026-12-10 17:20."),
        new("note", "Note", "textarea", "", "What it says when it fires: the card's text, or what Closure is told she was woken for."),
    ];

    public Task<TriggerCheckResult> RunAsync(TriggerDefinition trigger, CancellationToken cancellationToken)
    {
        if (trigger.Cursor == FiredCursor)
        {
            return Task.FromResult(TriggerCheckResult.Ok("already fired", FiredCursor));
        }

        if (ParseTime(trigger.GetSetting("at")) is not { } fireAt)
        {
            return Task.FromResult(TriggerCheckResult.Failed($"\"at\" isn't a time like {DateTime.Now.AddDays(1).ToString(TimeFormat, CultureInfo.InvariantCulture)}", null));
        }

        if (DateTimeOffset.Now < fireAt)
        {
            return Task.FromResult(TriggerCheckResult.Ok($"waiting until {fireAt.ToString(TimeFormat, CultureInfo.InvariantCulture)}", null));
        }

        var note = trigger.GetSetting("note", $"it's {fireAt.ToString(TimeFormat, CultureInfo.InvariantCulture)}: time for \"{trigger.Name}\"");
        return Task.FromResult(TriggerCheckResult.Bad(note, FiredCursor, isEvent: true));
    }

    /// <summary>
    /// A local "yyyy-MM-dd HH:mm" time, or null when the text isn't one.
    /// </summary>
    public static DateTimeOffset? ParseTime(string text)
    {
        return DateTime.TryParseExact(text.Trim(), TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var localTime) ? new DateTimeOffset(localTime) : null;
    }
}

public sealed class ScheduleCheck : ITriggerCheck
{
    public string Kind => "schedule";

    public string Title => "schedule: a regular chore";

    public string Description => "Always fires: every interval, or once a day after the time below. Use the prompt to say what she should do.";

    public int DefaultIntervalMinutes => 1440;

    public IReadOnlyList<TriggerField> Fields =>
    [
        new("time", "Daily at (HH:mm)", "text", "", "Optional. When set, the interval is ignored and it fires once a day after this time."),
    ];

    public Task<TriggerCheckResult> RunAsync(TriggerDefinition trigger, CancellationToken cancellationToken)
    {
        return Task.FromResult(TriggerCheckResult.Bad($"it's time for \"{trigger.Name}\"", null, isEvent: true));
    }

    /// <summary>
    /// Today's run time for a daily schedule, or null when it runs on its interval instead.
    /// </summary>
    public static DateTimeOffset? GetTodaysTime(TriggerDefinition trigger, DateTimeOffset now)
    {
        return TimeOnly.TryParseExact(trigger.GetSetting("time"), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timeOfDay) ? new DateTimeOffset(now.Date + timeOfDay.ToTimeSpan(), now.Offset) : null;
    }
}

/// <summary>
/// The memory tidy: on its schedule, Closure goes through her memories and merges duplicates, archives what's outdated and
/// fixes wrong types herself, without asking (each change can be undone on the memory panel). Deletes wait for Shapto unless
/// the setting allows them. The check itself only says it's time; TriggerService runs the tidy (MemoryReviewer.TidyAsync)
/// and leaves a card with what changed.
/// </summary>
public sealed class MemoryTidyCheck : ITriggerCheck
{
    public const string MemoryTidyKind = "memory_tidy";

    public string Kind => MemoryTidyKind;

    public string Title => "memory tidy: Closure cleans up her memory";

    public string Description => "She merges duplicate memories, archives outdated ones and fixes wrong types on her own; you can undo any change on the memory panel. Fires every interval, or once a day after the time below. A card says what she changed.";

    public int DefaultIntervalMinutes => 1440;

    public IReadOnlyList<TriggerField> Fields =>
    [
        new("time", "Daily at (HH:mm)", "text", "", "Optional. When set, the interval is ignored and it runs once a day after this time."),
        new("maximum_changes", "Most changes per run", "number", "20", "She stops after this many merges, archives and retypes."),
        new("deletes", "Deleting false memories", "select", "ask", "ask: deletes wait for you on the memory panel. auto: she deletes them herself (they go to the trash, and UNDO brings them back).", ["ask", "auto"]),
    ];

    public Task<TriggerCheckResult> RunAsync(TriggerDefinition trigger, CancellationToken cancellationToken)
    {
        return Task.FromResult(TriggerCheckResult.Bad("time to tidy her memory", null, isEvent: true));
    }
}
