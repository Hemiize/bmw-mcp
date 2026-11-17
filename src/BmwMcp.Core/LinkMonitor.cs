namespace BmwMcp.Core;

/// <summary>
/// Keeps the recent job history to judge whether the link (Wi-Fi relay + K-line) is good enough for writes.
/// Errors are tracked per SGBD: a scan that pokes modules that are not fitted must not block writes to modules that answer.
/// </summary>
public sealed class LinkMonitor
{
    private readonly object _lock = new();
    private readonly LinkedList<Entry> _history = new();
    private const int MaxHistory = 500;

    private sealed record Entry(DateTimeOffset At, string Sgbd, bool CommError, long Ms, string Job);

    public void Record(JobResult r)
    {
        lock (_lock)
        {
            _history.AddLast(new Entry(r.At, r.Request.Sgbd.ToUpperInvariant(), r.IsCommError, r.DurationMs, r.Request.ToString()));
            while (_history.Count > MaxHistory) _history.RemoveFirst();
        }
    }

    /// <param name="sgbd">Only count jobs to this SGBD (null = all).</param>
    public LinkReport Report(int window, string? sgbd = null)
    {
        lock (_lock)
        {
            var key = sgbd?.ToUpperInvariant();
            var last = _history.Reverse().Where(e => key is null || e.Sgbd == key).Take(window).ToList();
            var times = last.Where(x => !x.CommError).Select(x => x.Ms).OrderBy(x => x).ToList();
            return new LinkReport
            {
                Scope = key ?? "all",
                Jobs = last.Count,
                CommErrors = last.Count(x => x.CommError),
                MedianMs = times.Count == 0 ? null : times[times.Count / 2],
                MaxMs = times.Count == 0 ? null : times[^1],
                LastJobAt = last.Count == 0 ? null : last[0].At,
                LastError = last.FirstOrDefault(x => x.CommError)?.Job,
            };
        }
    }
}

public sealed class LinkReport
{
    public string Scope { get; init; } = "all";
    public int Jobs { get; init; }
    public int CommErrors { get; init; }
    public long? MedianMs { get; init; }
    public long? MaxMs { get; init; }
    public DateTimeOffset? LastJobAt { get; init; }
    public string? LastError { get; init; }
}
