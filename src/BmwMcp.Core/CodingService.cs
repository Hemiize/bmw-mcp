using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BmwMcp.Core;

/// <summary>One group of coding bits, e.g. byte 5 mask 0x01.</summary>
public sealed record CodingField(int Byte, int Mask);

/// <summary>A named coding option ("comfort closing") mapped to bits in a module's coding data.</summary>
public sealed class CodingFeature
{
    public required string Id { get; set; }
    public required string Name { get; set; }
    public List<string> Aliases { get; set; } = [];
    public required string Module { get; set; }
    /// <summary>Only valid for this SGBD variant (null = any variant of the module).</summary>
    public string? Variant { get; set; }
    public required List<CodingField> Fields { get; set; }
    /// <summary>Value name → bits per field (already masked).</summary>
    public required Dictionary<string, int[]> Values { get; set; }
    public string? Factory { get; set; }
    public string? Description { get; set; }
    /// <summary>low / medium / high.</summary>
    public string Risk { get; set; } = "medium";
    /// <summary>learned (from a diff), ncs (from NCS data), manual, mock.</summary>
    public string Source { get; set; } = "manual";
    /// <summary>Confirmed on the car (the change did what the name says).</summary>
    public bool Verified { get; set; }
}

public sealed class CodingSnapshot
{
    public required string Id { get; set; }
    public required string Module { get; set; }
    public required string Sgbd { get; set; }
    public string? Variant { get; set; }
    public string? PartNumber { get; set; }
    public string? CodingIndex { get; set; }
    public required string Hex { get; set; }
    public DateTimeOffset ReadAt { get; set; }
    public string? Note { get; set; }
    public bool Baseline { get; set; }
    public byte[] Bytes() => Convert.FromHexString(Hex);
}

/// <summary>
/// Module coding at block level: read and decode, set a feature by name, compare snapshots, learn features from a diff,
/// clone coding to a swapped module. Writes go through <see cref="DiagService"/>'s safety gate plus a strict
/// byte-exact verify with automatic rollback. NCS data parsing (factory coding from the vehicle order) is a later layer.
/// </summary>
public sealed class CodingService
{
    private readonly DiagService _diag;
    private readonly string _snapDir, _featuresPath;
    private readonly List<CodingFeature> _builtIn;

    public CodingService(DiagService diag, IEnumerable<CodingFeature>? builtInFeatures = null)
    {
        _diag = diag;
        _snapDir = Path.Combine(diag.Config.DataDir, "coding", "snapshots");
        _featuresPath = Path.Combine(diag.Config.DataDir, "coding", "features.json");
        Directory.CreateDirectory(_snapDir);
        _builtIn = builtInFeatures?.ToList() ?? [];
    }

    // ------------------------------------------------------------------ setup

    public ModuleInfo Module(string module) =>
        _diag.Config.Car.Modules.FirstOrDefault(m => m.Name.Equals(module, StringComparison.OrdinalIgnoreCase) || m.Sgbd.Equals(module, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"Unknown module {module}");

    public CodingSpec Spec(ModuleInfo m) =>
        _diag.Config.Car.Coding.TryGetValue(m.Name, out var s) ? s
        : throw new InvalidOperationException($"No coding jobs set up for {m.Name}. Use bmw_coding_setup (bmw_find_job \"coding read {m.Name}\" helps).");

    // ------------------------------------------------------------------ features

    public List<CodingFeature> Features()
    {
        var learned = File.Exists(_featuresPath) ? JsonSerializer.Deserialize<List<CodingFeature>>(File.ReadAllText(_featuresPath), BmwConfig.JsonOptions) ?? [] : [];
        return [.. _builtIn.Where(b => learned.All(l => l.Id != b.Id)), .. learned];
    }

    public void SaveFeature(CodingFeature f)
    {
        var learned = File.Exists(_featuresPath) ? JsonSerializer.Deserialize<List<CodingFeature>>(File.ReadAllText(_featuresPath), BmwConfig.JsonOptions) ?? [] : [];
        learned.RemoveAll(x => x.Id == f.Id);
        learned.Add(f);
        Directory.CreateDirectory(Path.GetDirectoryName(_featuresPath)!);
        File.WriteAllText(_featuresPath, JsonSerializer.Serialize(learned, BmwConfig.JsonOptions));
    }

    /// <summary>By id, exact name/alias, or a name/alias containing every word given ("seatbelt chime" finds "Seatbelt warning chime").</summary>
    public CodingFeature? FindFeature(string module, string nameOrId)
    {
        var n = JobIndex.Normalize(nameOrId).Trim();
        var words = n.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var mine = Features().Where(f => f.Module.Equals(module, StringComparison.OrdinalIgnoreCase)).ToList();
        IEnumerable<string> Names(CodingFeature f) => f.Aliases.Prepend(f.Name).Select(JobIndex.Normalize);
        return mine.FirstOrDefault(f => f.Id.Equals(nameOrId, StringComparison.OrdinalIgnoreCase) || Names(f).Any(x => x == n))
            ?? mine.FirstOrDefault(f => Names(f).Any(x => words.All(x.Contains)));
    }

    public List<CodingFeature> SearchFeatures(string? query, string? module)
    {
        var all = Features().Where(f => module is null || f.Module.Equals(module, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(query)) return all.ToList();
        var groups = JobIndex.ExpandQuery(query);
        return all.Where(f =>
        {
            var text = JobIndex.Normalize($"{f.Name} {string.Join(' ', f.Aliases)} {f.Description}");
            return groups.Any(g => g.Any(text.Contains));
        }).ToList();
    }

    /// <summary>Which value a feature currently has; null if the bits match no known value.</summary>
    public static string? CurrentValue(CodingFeature f, byte[] data)
    {
        if (f.Fields.Any(x => x.Byte >= data.Length)) return null;
        foreach (var (name, bits) in f.Values)
            if (f.Fields.Select((fld, i) => (data[fld.Byte] & fld.Mask) == (bits[i] & fld.Mask)).All(b => b)) return name;
        return null;
    }

    public static byte[] Apply(CodingFeature f, byte[] data, string value)
    {
        if (!f.Values.TryGetValue(value, out var bits))
        {
            var key = f.Values.Keys.FirstOrDefault(k => k.Equals(value, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"{f.Name} has no value '{value}'. Known: {string.Join(", ", f.Values.Keys)}");
            bits = f.Values[key];
        }
        var outp = (byte[])data.Clone();
        for (int i = 0; i < f.Fields.Count; i++)
        {
            var fld = f.Fields[i];
            outp[fld.Byte] = (byte)((outp[fld.Byte] & ~fld.Mask) | (bits[i] & fld.Mask));
        }
        return outp;
    }

    public sealed record FeatureState(string Id, string Name, string? Value, string? Factory, string Risk, bool Verified, string Source);

    public List<FeatureState> Decode(CodingSnapshot s)
    {
        var data = s.Bytes();
        return Features().Where(f => f.Module.Equals(s.Module, StringComparison.OrdinalIgnoreCase) && (f.Variant is null || f.Variant.Equals(s.Variant, StringComparison.OrdinalIgnoreCase)))
            .Select(f => new FeatureState(f.Id, f.Name, CurrentValue(f, data) ?? "unknown bits", f.Factory, f.Risk, f.Verified, f.Source)).ToList();
    }

    // ------------------------------------------------------------------ snapshots

    public static byte[]? BytesOf(object? v) => v switch
    {
        byte[] b => b,
        string s when s.Length % 2 == 0 && s.All(Uri.IsHexDigit) => Convert.FromHexString(s),
        _ => null,
    };

    public async Task<CodingSnapshot> ReadAsync(string module, string? note, CancellationToken ct)
    {
        var m = Module(module);
        var spec = Spec(m);
        var r = await _diag.ReadAsync(new JobRequest(m.Sgbd, spec.ReadJob, spec.ReadArgs), ct);
        if (!r.JobStatusOk) throw new InvalidOperationException($"{m.Sgbd}.{spec.ReadJob} failed: {r.ErrorCode ?? r.JobStatus} {r.Error}");
        var bytes = BytesOf(r.First(spec.Result)) ?? throw new InvalidOperationException($"{spec.Result} missing or not binary in {spec.ReadJob}");
        var ident = await _diag.ReadAsync(new JobRequest(m.Sgbd, _diag.Config.Car.IdentJob), ct);
        var snap = new CodingSnapshot
        {
            Id = $"{DateTime.Now:yyyyMMdd-HHmmss-fff}_{m.Name}",
            Module = m.Name,
            Sgbd = m.Sgbd,
            Variant = r.Variant,
            PartNumber = ident.First("ID_BMW_NR")?.ToString(),
            CodingIndex = ident.First("ID_COD_INDEX")?.ToString(),
            Hex = Convert.ToHexString(bytes),
            ReadAt = DateTimeOffset.Now,
            Note = note,
            Baseline = !Snapshots(m.Name).Any(),
        };
        File.WriteAllText(Path.Combine(_snapDir, snap.Id + ".json"), JsonSerializer.Serialize(snap, BmwConfig.JsonOptions));
        return snap;
    }

    /// <summary>Saves the coding read back after a write, with the module details of its latest snapshot.</summary>
    private CodingSnapshot? SaveSnapshotLike(string module, byte[] bytes, string note)
    {
        var last = Snapshots(module).FirstOrDefault();
        if (last is null) return null;
        var snap = new CodingSnapshot
        {
            Id = $"{DateTime.Now:yyyyMMdd-HHmmss-fff}_{module}",
            Module = module, Sgbd = last.Sgbd, Variant = last.Variant, PartNumber = last.PartNumber, CodingIndex = last.CodingIndex,
            Hex = Convert.ToHexString(bytes), ReadAt = DateTimeOffset.Now, Note = note,
        };
        File.WriteAllText(Path.Combine(_snapDir, snap.Id + ".json"), JsonSerializer.Serialize(snap, BmwConfig.JsonOptions));
        return snap;
    }

    public IEnumerable<CodingSnapshot> Snapshots(string? module = null) =>
        Directory.EnumerateFiles(_snapDir, "*.json").OrderByDescending(f => f)
            .Select(f => JsonSerializer.Deserialize<CodingSnapshot>(File.ReadAllText(f), BmwConfig.JsonOptions)!)
            .Where(s => module is null || s.Module.Equals(module, StringComparison.OrdinalIgnoreCase));

    public CodingSnapshot? Snapshot(string id) => Snapshots().FirstOrDefault(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public CodingSnapshot? Baseline(string module) => Snapshots(module).LastOrDefault(s => s.Baseline) ?? Snapshots(module).LastOrDefault();

    public sealed record BitChange(int Byte, int Mask, string Before, string After, string? Feature);

    public List<BitChange> Compare(CodingSnapshot a, CodingSnapshot b)
    {
        var x = a.Bytes();
        var y = b.Bytes();
        var feats = Features().Where(f => f.Module.Equals(a.Module, StringComparison.OrdinalIgnoreCase)).ToList();
        var outp = new List<BitChange>();
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            int bx = i < x.Length ? x[i] : -1, by = i < y.Length ? y[i] : -1;
            if (bx == by) continue;
            int mask = bx < 0 || by < 0 ? 0xFF : bx ^ by;
            var feat = feats.FirstOrDefault(f => f.Fields.Any(fl => fl.Byte == i && (fl.Mask & mask) != 0))?.Name;
            outp.Add(new BitChange(i, mask, bx < 0 ? "--" : bx.ToString("X2"), by < 0 ? "--" : by.ToString("X2"), feat));
        }
        return outp;
    }

    /// <summary>Records a feature from the bits that differ between two snapshots of the same module.</summary>
    public CodingFeature Learn(string name, string? description, CodingSnapshot before, CodingSnapshot after, string beforeValue, string afterValue, string risk)
    {
        if (!before.Module.Equals(after.Module, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Snapshots are from different modules.");
        var a = before.Bytes();
        var b = after.Bytes();
        if (a.Length != b.Length) throw new ArgumentException("Snapshots have different coding lengths.");
        var fields = new List<CodingField>();
        var va = new List<int>();
        var vb = new List<int>();
        for (int i = 0; i < a.Length; i++)
        {
            int mask = a[i] ^ b[i];
            if (mask == 0) continue;
            fields.Add(new CodingField(i, mask));
            va.Add(a[i] & mask);
            vb.Add(b[i] & mask);
        }
        if (fields.Count == 0) throw new ArgumentException("The snapshots are identical: nothing to learn.");
        var f = new CodingFeature
        {
            Id = $"{before.Module.ToLowerInvariant()}_{string.Concat(JobIndex.Normalize(name).Where(char.IsLetterOrDigit))}",
            Name = name,
            Module = before.Module,
            Variant = before.Variant,
            Fields = fields,
            Values = new Dictionary<string, int[]> { [beforeValue] = va.ToArray(), [afterValue] = vb.ToArray() },
            Factory = before.Baseline ? beforeValue : null,
            Description = description,
            Risk = risk,
            Source = "learned",
            Verified = false,
        };
        SaveFeature(f);
        return f;
    }

    // ------------------------------------------------------------------ writes

    /// <summary>Plans writing <paramref name="newBytes"/> to a module, with strict verify and automatic rollback attached.</summary>
    public async Task<WritePlan> PlanWriteAsync(string module, byte[] oldBytes, byte[] newBytes, string what, CancellationToken ct)
    {
        var m = Module(module);
        var spec = Spec(m);
        var args = spec.WriteArgs.Replace("{hex}", Convert.ToHexString(newBytes));
        var plan = await _diag.PlanWriteAsync(new JobRequest(m.Sgbd, spec.WriteJob, args), spec.ReadJob, spec.ReadArgs, ct);
        var bits = DescribeChange(oldBytes, newBytes);
        plan.Preview = $"{what}\nCoding change: {bits}";
        plan.AfterWrite = (outcome, token) => VerifyOrRollbackAsync(m, spec, oldBytes, newBytes, outcome, token);
        return plan;
    }

    private static string DescribeChange(byte[] a, byte[] b)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            if (i < a.Length && i < b.Length && a[i] == b[i]) continue;
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(CultureInfo.InvariantCulture, $"byte {i}: {(i < a.Length ? a[i].ToString("X2") : "--")} -> {(i < b.Length ? b[i].ToString("X2") : "--")}");
        }
        return sb.Length == 0 ? "none" : sb.ToString();
    }

    private async Task<object?> VerifyOrRollbackAsync(ModuleInfo m, CodingSpec spec, byte[] oldBytes, byte[] expected, WriteOutcome outcome, CancellationToken ct)
    {
        var after = BytesOf(outcome.After?.First(spec.Result));
        if (after is not null && after.AsSpan().SequenceEqual(expected))
        {
            var snap = SaveSnapshotLike(m.Name, after, $"after write ({outcome.Plan.Request.Job})");
            return new { codingVerify = "exact match: the module now holds exactly the intended coding", snapshot = snap?.Id };
        }

        // Mismatch: put the original coding back, through the same checks (no new approval: it restores the approved state).
        var rollback = await _diag.PlanWriteAsync(new JobRequest(m.Sgbd, spec.WriteJob, spec.WriteArgs.Replace("{hex}", Convert.ToHexString(oldBytes))), spec.ReadJob, spec.ReadArgs, ct);
        if (rollback.Blockers.Count > 0)
            return new { codingVerify = "MISMATCH", got = after is null ? null : Convert.ToHexString(after), expected = Convert.ToHexString(expected), rollback = "BLOCKED: " + string.Join(" | ", rollback.Blockers), backupId = outcome.BackupId };
        var ro = await _diag.ExecuteWriteAsync(rollback, "auto-rollback after coding verify mismatch", ct);
        var restored = BytesOf(ro.After?.First(spec.Result));
        if (restored is not null) SaveSnapshotLike(m.Name, restored, "after automatic rollback");
        return new
        {
            codingVerify = "MISMATCH",
            got = after is null ? null : Convert.ToHexString(after),
            expected = Convert.ToHexString(expected),
            rollback = restored is not null && restored.AsSpan().SequenceEqual(oldBytes) ? "original coding restored and verified" : "ROLLBACK FAILED: use bmw_restore_backup " + outcome.BackupId,
        };
    }

    /// <summary>Recode a swapped module with the coding of the old one (snapshot or backup), if variant and coding index match.</summary>
    public (bool Ok, string Reason) CheckClone(CodingSnapshot source, CodingSnapshot target)
    {
        if (!source.Module.Equals(target.Module, StringComparison.OrdinalIgnoreCase)) return (false, "different modules");
        if (!string.Equals(source.Variant, target.Variant, StringComparison.OrdinalIgnoreCase)) return (false, $"variant differs ({source.Variant} vs {target.Variant}): coding layout may differ, needs NCS-based recoding");
        if (!string.Equals(source.CodingIndex, target.CodingIndex, StringComparison.OrdinalIgnoreCase)) return (false, $"coding index differs ({source.CodingIndex} vs {target.CodingIndex}): needs NCS-based recoding");
        if (source.Hex.Length != target.Hex.Length) return (false, "coding length differs");
        return (true, "same variant, coding index and length");
    }
}
