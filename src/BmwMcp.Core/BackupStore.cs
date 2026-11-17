using System.Text.Json;

namespace BmwMcp.Core;

/// <summary>Saves module state (coding, fault memory, ident) as JSON before writes. Files are never deleted by the server.</summary>
public sealed class BackupStore
{
    private readonly string _dir;

    public BackupStore(string dataDir)
    {
        _dir = Path.Combine(dataDir, "backups");
        Directory.CreateDirectory(_dir);
    }

    public string Directory_ => _dir;

    public BackupRecord Save(string sgbd, string reason, IReadOnlyList<JobResult> reads, JobRequest? forWrite = null)
    {
        var id = $"{DateTime.Now:yyyyMMdd-HHmmss-fff}_{Sanitize(sgbd)}";
        var rec = new BackupRecord
        {
            Id = id,
            Sgbd = sgbd,
            Reason = reason,
            ForWrite = forWrite?.ToString(),
            CreatedAt = DateTimeOffset.Now,
            Reads = reads.Select(r => new BackupRead(r.Request.Job, r.Request.Args, r.Variant, r.Sets)).ToList(),
        };
        var path = Path.Combine(_dir, id + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(rec, BmwConfig.JsonOptions));
        // Read back to make sure the file is really on disk and parseable before a write goes ahead.
        _ = JsonSerializer.Deserialize<BackupRecord>(File.ReadAllText(path), BmwConfig.JsonOptions) ?? throw new IOException("Backup file unreadable");
        rec.Path = path;
        return rec;
    }

    public IEnumerable<BackupRecord> List(string? sgbd = null, int max = 50) =>
        Directory.EnumerateFiles(_dir, "*.json")
            .OrderByDescending(f => f)
            .Select(Load)
            .Where(b => b is not null && (sgbd is null || b.Sgbd.Equals(sgbd, StringComparison.OrdinalIgnoreCase)))
            .Take(max)!;

    public BackupRecord? Get(string id) => Load(Path.Combine(_dir, Sanitize(id) + ".json"));

    private static BackupRecord? Load(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var b = JsonSerializer.Deserialize<BackupRecord>(File.ReadAllText(path), BmwConfig.JsonOptions);
            if (b is null) return null;
            b.Path = path;
            // object values come back as JsonElement; turn them into the same primitives a live job returns
            // (binary results stay as their hex string).
            foreach (var read in b.Reads)
                foreach (var set in read.Sets)
                    foreach (var key in set.Keys.ToList())
                        set[key] = set[key] is JsonElement je ? Primitive(je) : set[key];
            return b;
        }
        catch (JsonException) { return null; }
    }

    private static object? Primitive(JsonElement e) => e.ValueKind switch
    {
        // Cast to object: "cond ? long : double" would silently turn every integer into a double.
        JsonValueKind.Number => e.TryGetInt64(out var l) ? (object)l : e.GetDouble(),
        JsonValueKind.String => e.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => e.GetRawText(),
    };

    private static string Sanitize(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
}

public sealed class BackupRecord
{
    public required string Id { get; set; }
    public required string Sgbd { get; set; }
    public required string Reason { get; set; }
    public string? ForWrite { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public List<BackupRead> Reads { get; set; } = [];
    [System.Text.Json.Serialization.JsonIgnore] public string? Path { get; set; }
}

public sealed record BackupRead(string Job, string Args, string? Variant, List<Dictionary<string, object?>> Sets);
