namespace BmwMcp.Core;

/// <summary>Keeps the job index in data/job-index.json and rebuilds it when the SGBD files change.</summary>
public sealed class JobIndexService(DiagService diag)
{
    private readonly object _lock = new();
    private JobIndex? _index;
    private string Path_ => Path.Combine(diag.Config.DataDir, "job-index.json");

    public IJobMetadataSource? Source => diag.Backend as IJobMetadataSource;

    /// <summary>Changes whenever SGBD files are added, removed or replaced.</summary>
    private string Fingerprint()
    {
        if (diag.Backend.Name == "mock") return "mock-1";
        var dir = diag.Config.Ediabas.EcuPath;
        if (!Directory.Exists(dir)) return "none";
        var files = new DirectoryInfo(dir).GetFiles("*.prg");
        return $"{files.Length}:{(files.Length == 0 ? 0 : files.Max(f => f.LastWriteTimeUtc.Ticks))}:{files.Sum(f => f.Length)}";
    }

    public JobIndex Get(bool rebuild = false)
    {
        lock (_lock)
        {
            var fp = Fingerprint();
            if (!rebuild && _index is not null && _index.Source == fp) return _index;
            if (!rebuild && JobIndex.Load(Path_) is { } loaded && loaded.Source == fp) return _index = loaded;
            var src = Source ?? throw new InvalidOperationException($"Backend {diag.Backend.Name} cannot read SGBD metadata.");
            var idx = JobIndex.Build(src, diag.Classifier);
            idx.Source = fp;
            idx.Save(Path_);
            return _index = idx;
        }
    }

    /// <summary>The SGBD variant of a module (from the car profile), for searching inside that module's jobs only.</summary>
    public string? VariantOf(string module, HealthService health)
    {
        var p = health.LoadProfile();
        return p?.Modules.FirstOrDefault(m => m.Name.Equals(module, StringComparison.OrdinalIgnoreCase) || m.Sgbd.Equals(module, StringComparison.OrdinalIgnoreCase))?.Variant;
    }
}
