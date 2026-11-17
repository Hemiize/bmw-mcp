using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BmwMcp.Core;

/// <summary>Identifies modules and reads their fault memories; looks up confirmed fixes in the vault car note.</summary>
public sealed class FaultScanner(DiagService diag)
{
    public async Task<ScanReport> ScanAsync(IEnumerable<ModuleInfo> modules, CancellationToken ct)
    {
        var cfg = diag.Config.Car;
        var report = new ScanReport { StartedAt = DateTimeOffset.Now };
        foreach (var m in modules)
        {
            ct.ThrowIfCancellationRequested();
            var ms = new ModuleScan { Module = m };
            var ident = await diag.ReadAsync(new JobRequest(m.Sgbd, cfg.IdentJob), ct);
            ms.Variant = ident.Variant;
            if (!ident.JobStatusOk)
            {
                ms.Present = false;
                ms.Problem = ident.ErrorCode ?? ident.JobStatus ?? ident.Error;
                report.Modules.Add(ms);
                continue;
            }
            ms.Present = true;
            ms.Ident = Flatten(ident);
            var fs = await diag.ReadAsync(new JobRequest(m.Sgbd, cfg.FaultReadJob), ct);
            if (!fs.JobStatusOk)
                ms.Problem = $"fault read failed: {fs.ErrorCode ?? fs.JobStatus}";
            else
                ms.Faults = ExtractFaults(fs);
            report.Modules.Add(ms);
        }
        report.FinishedAt = DateTimeOffset.Now;
        report.VaultMatches = FindVaultMatches(report);
        return report;
    }

    public static int CountFaults(JobResult fs) => ExtractFaults(fs).Count;

    /// <summary>
    /// Fault sets from FS_LESEN. BMW SGBDs return one set per fault with F_ORT_NR (code), F_ORT_TEXT (text),
    /// F_HFK (frequency), F_ART*_TEXT (type), F_UW*_TEXT/WERT (freeze frame). Unknown layouts are kept as raw sets.
    /// </summary>
    public static List<FaultEntry> ExtractFaults(JobResult fs)
    {
        var list = new List<FaultEntry>();
        for (int i = 1; i < fs.Sets.Count; i++)
        {
            var s = fs.Sets[i];
            if (!s.ContainsKey("F_ORT_NR") && !s.ContainsKey("F_ORT_TEXT")) continue;
            var e = new FaultEntry
            {
                Code = s.TryGetValue("F_ORT_NR", out var nr) ? FormatCode(nr) : null,
                Text = s.TryGetValue("F_ORT_TEXT", out var t) ? t?.ToString() : null,
                Count = s.TryGetValue("F_HFK", out var h) ? h?.ToString() : null,
            };
            foreach (var (k, v) in s)
            {
                if (k.StartsWith("F_ART", StringComparison.Ordinal) && k.EndsWith("_TEXT", StringComparison.Ordinal) && v is string st && st.Length > 0 && st != "--")
                    e.Types.Add(st);
                else if (k.StartsWith("F_UW", StringComparison.Ordinal))
                    e.FreezeFrame[k] = v is byte[] b ? Convert.ToHexString(b) : v;
            }
            list.Add(e);
        }
        return list;
    }

    private static string? FormatCode(object? nr) => nr switch
    {
        null => null,
        long l => $"{l} (0x{l:X})",
        int i => $"{i} (0x{i:X})",
        _ => nr.ToString(),
    };

    public static Dictionary<string, object?> Flatten(JobResult r)
    {
        var d = new Dictionary<string, object?>();
        for (int i = 1; i < r.Sets.Count; i++)
            foreach (var (k, v) in r.Sets[i])
                if (k != "JOB_STATUS") d.TryAdd(k, v is byte[] b ? Convert.ToHexString(b) : v);
        return d;
    }

    /// <summary>Paragraphs of the vault car note that mention a fault code or a distinctive word of a fault text.</summary>
    public List<string> FindVaultMatches(ScanReport report)
    {
        var path = diag.Config.VaultCarNote;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return [];
        var paragraphs = Regex.Split(File.ReadAllText(path), @"\r?\n\s*\r?\n").Where(p => p.Trim().Length > 0).ToList();
        var hits = new List<string>();
        foreach (var f in report.Modules.SelectMany(m => m.Faults.Select(f => (m.Module.Name, f))))
        {
            var needles = new List<string>();
            if (f.f.Code is { } c) needles.AddRange(Regex.Matches(c, @"0x[0-9A-F]+|\d+").Select(x => x.Value));
            foreach (var p in paragraphs)
            {
                bool moduleHit = p.Contains(f.Name, StringComparison.OrdinalIgnoreCase);
                bool codeHit = needles.Any(n => Regex.IsMatch(p, $@"(?<![0-9A-Za-z]){Regex.Escape(n)}(?![0-9A-Za-z])", RegexOptions.IgnoreCase));
                if (moduleHit && codeHit && !hits.Contains(p.Trim())) hits.Add(p.Trim());
            }
        }
        return hits;
    }
}

public sealed class ScanReport
{
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset FinishedAt { get; set; }
    public List<ModuleScan> Modules { get; } = [];
    public List<string> VaultMatches { get; set; } = [];
    public int TotalFaults => Modules.Sum(m => m.Faults.Count);
}

public sealed class ModuleScan
{
    public required ModuleInfo Module { get; init; }
    public bool Present { get; set; }
    public string? Variant { get; set; }
    public string? Problem { get; set; }
    public Dictionary<string, object?>? Ident { get; set; }
    public List<FaultEntry> Faults { get; set; } = [];
}

public sealed class FaultEntry
{
    public string? Code { get; set; }
    public string? Text { get; set; }
    public string? Count { get; set; }
    public List<string> Types { get; } = [];
    public Dictionary<string, object?> FreezeFrame { get; } = new();
}

/// <summary>Reads values repeatedly and writes a CSV log. Read jobs only.</summary>
public sealed class LiveLogger(DiagService diag)
{
    public sealed record Item(string Sgbd, string Job, string Args, string Result);

    public async Task<LiveLogResult> RunAsync(IReadOnlyList<Item> items, int intervalMs, int durationS, CancellationToken ct)
    {
        foreach (var i in items)
            if (diag.Classifier.Classify(i.Job) != JobClass.Read)
                throw new InvalidOperationException($"{i.Job} is not a read job; live logging only runs read jobs.");

        var dir = Path.Combine(diag.Config.DataDir, "logs");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"live_{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        var cols = items.Select(i => $"{i.Sgbd}.{i.Result}").ToList();
        var stats = cols.ToDictionary(c => c, _ => new List<double>());
        var sb = new StringBuilder("time_ms;" + string.Join(';', cols) + "\n");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int rows = 0, errors = 0;
        var end = TimeSpan.FromSeconds(Math.Clamp(durationS, 1, 3600));
        while (sw.Elapsed < end && !ct.IsCancellationRequested)
        {
            var t0 = sw.ElapsedMilliseconds;
            var cells = new List<string>();
            for (int k = 0; k < items.Count; k++)
            {
                var it = items[k];
                var r = await diag.ReadAsync(new JobRequest(it.Sgbd, it.Job, it.Args, it.Result), ct);
                var v = r.JobStatusOk ? r.First(it.Result) : null;
                if (v is null) { errors++; cells.Add(""); continue; }
                var s = Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
                cells.Add(s.Replace(';', ','));
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) stats[cols[k]].Add(d);
            }
            sb.Append(t0).Append(';').AppendJoin(';', cells).Append('\n');
            rows++;
            var wait = intervalMs - (int)(sw.ElapsedMilliseconds - t0);
            if (wait > 0) await Task.Delay(wait, ct);
        }
        await File.WriteAllTextAsync(path, sb.ToString(), ct);
        return new LiveLogResult(path, rows, errors, stats.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Count == 0 ? null : new SeriesStats(kv.Value.Min(), kv.Value.Max(), kv.Value.Average(), kv.Value[^1])));
    }
}

public sealed record LiveLogResult(string CsvPath, int Rows, int ReadErrors, Dictionary<string, SeriesStats?> Stats);
public sealed record SeriesStats(double Min, double Max, double Avg, double Last);
