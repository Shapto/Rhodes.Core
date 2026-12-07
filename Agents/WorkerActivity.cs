using System.Collections.Concurrent;

namespace Rhodes.Core.Agents;

/// <summary>
/// What each running worker turn (a job, a goal round, A's or B's team turn) is doing right now, kept in memory so
/// check_job, the background page and the log can tell "slow" from "stuck": which step it's on, what it's running,
/// and when the model last wrote anything.
/// </summary>
public sealed class WorkerActivity
{
    private readonly ConcurrentDictionary<string, Entry> entries = new();

    private sealed class Entry
    {
        public required string Text { get; set; }
        public DateTimeOffset Since { get; set; }
        public long LastOutputTicks;
    }

    public static string KeyFor(long jobId, string who) => $"job {jobId} · {who}";

    /// <summary>
    /// Sets what the turn is doing now ("step 3: read_file …").
    /// </summary>
    public void Set(string key, string text)
    {
        var entry = entries.GetOrAdd(key, _ => new Entry { Text = text, Since = DateTimeOffset.Now });
        entry.Text = text;
        entry.Since = DateTimeOffset.Now;
    }

    /// <summary>
    /// The model just wrote something for this turn.
    /// </summary>
    public void Touch(string key)
    {
        if (entries.TryGetValue(key, out var entry))
        {
            Interlocked.Exchange(ref entry.LastOutputTicks, DateTimeOffset.Now.UtcTicks);
        }
    }

    public void Clear(string key)
    {
        entries.TryRemove(key, out _);
    }

    /// <summary>
    /// One line per running turn of the job, or an empty list when none is running.
    /// </summary>
    public IReadOnlyList<string> Describe(long jobId)
    {
        var prefix = $"job {jobId} · ";
        var now = DateTimeOffset.Now;
        return entries
            .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => DescribeEntry(pair.Key[prefix.Length..], pair.Value, now))
            .ToList();
    }

    private static string DescribeEntry(string who, Entry entry, DateTimeOffset now)
    {
        var lastOutputTicks = Interlocked.Read(ref entry.LastOutputTicks);
        var outputText = lastOutputTicks == 0 ? "the model hasn't written anything yet this turn" : $"the model last wrote {DescribeAgo(now - new DateTimeOffset(lastOutputTicks, TimeSpan.Zero))}";
        return $"{who}: {entry.Text} (for {DescribeAgo(now - entry.Since).Replace(" ago", "")}; {outputText})";
    }

    private static string DescribeAgo(TimeSpan elapsed) => elapsed.TotalSeconds < 60 ? $"{Math.Max(0, (int)elapsed.TotalSeconds)} s ago" : $"{(int)elapsed.TotalMinutes} min {elapsed.Seconds} s ago";
}
