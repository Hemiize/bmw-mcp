using System.Globalization;
using System.Text.Json;

namespace BmwMcp.Core;

/// <summary>Car profile (what is fitted, which versions, VIN/options/mileage) and the one-call health check.</summary>
public sealed class HealthService(DiagService diag)
{
    // ------------------------------------------------------------------ profile

    public sealed class CarProfile
    {
        public DateTimeOffset ReadAt { get; set; }
        public string Chassis { get; set; } = "";
        public List<ProfileModule> Modules { get; set; } = [];
        public Dictionary<string, object?> Values { get; set; } = new();
    }

    public sealed record ProfileModule(string Name, string Sgbd, bool Present, string? Variant, string? PartNumber, string? Hardware, string? Software, string? CodingIndex, string? Supplier);

    public sealed record ProfileChange(string Module, string What, string? Before, string? After);

    private string ProfilePath => Path.Combine(diag.Config.DataDir, "car-profile.json");

    public CarProfile? LoadProfile() =>
        File.Exists(ProfilePath) ? JsonSerializer.Deserialize<CarProfile>(File.ReadAllText(ProfilePath), BmwConfig.JsonOptions) : null;

    public async Task<(CarProfile Profile, List<ProfileChange> Changes, List<string> Problems)> ReadProfileAsync(CancellationToken ct)
    {
        var cfg = diag.Config.Car;
        var p = new CarProfile { ReadAt = DateTimeOffset.Now, Chassis = cfg.Chassis };
        var problems = new List<string>();
        foreach (var m in cfg.Modules)
        {
            var r = await diag.ReadAsync(new JobRequest(m.Sgbd, cfg.IdentJob), ct);
            if (!r.JobStatusOk) { p.Modules.Add(new ProfileModule(m.Name, m.Sgbd, false, null, null, null, null, null, null)); continue; }
            string? S(string key) => r.First(key)?.ToString();
            p.Modules.Add(new ProfileModule(m.Name, m.Sgbd, true, r.Variant, S("ID_BMW_NR"), S("ID_HW_NR"), S("ID_SW_NR"), S("ID_COD_INDEX"), S("ID_LIEF_TEXT")));
        }
        foreach (var v in cfg.ProfileReads)
        {
            var r = await diag.ReadAsync(new JobRequest(v.Sgbd, v.Job, v.Args, v.Result), ct);
            if (!r.JobStatusOk) { problems.Add($"{v.Name}: {v.Sgbd}.{v.Job} failed ({r.ErrorCode ?? r.JobStatus})"); continue; }
            var raw = r.First(v.Result);
            p.Values[v.Name] = raw is IConvertible && v.Scale != 1 && double.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                ? d * v.Scale
                : raw is byte[] b ? Convert.ToHexString(b) : raw;
        }

        var before = LoadProfile();
        var changes = new List<ProfileChange>();
        if (before is not null)
        {
            foreach (var m in p.Modules)
            {
                var o = before.Modules.FirstOrDefault(x => x.Sgbd.Equals(m.Sgbd, StringComparison.OrdinalIgnoreCase));
                if (o is null) continue;
                if (o.Present != m.Present) changes.Add(new(m.Name, "present", o.Present.ToString(), m.Present.ToString()));
                if (!m.Present || !o.Present) continue;
                if (o.PartNumber != m.PartNumber) changes.Add(new(m.Name, "part number (module swapped?)", o.PartNumber, m.PartNumber));
                if (o.Software != m.Software) changes.Add(new(m.Name, "software", o.Software, m.Software));
                if (o.CodingIndex != m.CodingIndex) changes.Add(new(m.Name, "coding index", o.CodingIndex, m.CodingIndex));
                if (o.Variant != m.Variant) changes.Add(new(m.Name, "variant", o.Variant, m.Variant));
            }
            foreach (var (k, v) in p.Values)
                if (before.Values.TryGetValue(k, out var ov) && Convert.ToString(ov, CultureInfo.InvariantCulture) != Convert.ToString(v, CultureInfo.InvariantCulture))
                    changes.Add(new("car", k, Convert.ToString(ov, CultureInfo.InvariantCulture), Convert.ToString(v, CultureInfo.InvariantCulture)));
            // Keep the previous profile as history.
            File.Copy(ProfilePath, Path.Combine(diag.Config.DataDir, $"car-profile_{before.ReadAt:yyyyMMdd-HHmmss}.json"), overwrite: true);
        }
        Directory.CreateDirectory(diag.Config.DataDir);
        File.WriteAllText(ProfilePath, JsonSerializer.Serialize(p, BmwConfig.JsonOptions));
        return (p, changes, problems);
    }

    // ------------------------------------------------------------------ health check

    public sealed record HealthResult(string Name, string Rating, double? Value, string? Unit, double? Min, double? Max, string? Detail);

    public sealed class HealthReport
    {
        public DateTimeOffset At { get; set; }
        public string EngineState { get; set; } = "unknown";
        public double? EngineRpm { get; set; }
        public List<HealthResult> Checks { get; set; } = [];
        public List<object> FaultSummary { get; set; } = [];
        public int Ok => Checks.Count(c => c.Rating == "ok");
        public int Attention => Checks.Count(c => c.Rating is "low" or "high");
    }

    public async Task<HealthReport> CheckAsync(bool includeFaults, CancellationToken ct)
    {
        var cfg = diag.Config.Car;
        var rep = new HealthReport { At = DateTimeOffset.Now };
        var rpm = await diag.ReadValueAsync(cfg.EngineRpm, "engineRpm", ct);
        rep.EngineRpm = rpm.Value;
        EngineState? state = rpm.Value is null ? null : rpm.Value > 300 ? EngineState.EngineRunning : EngineState.EngineOff;
        rep.EngineState = state?.ToString() ?? "unknown (car.engineRpm not configured or not readable)";

        foreach (var h in cfg.Health)
        {
            if (h.When != EngineState.Any && state is { } s && s != h.When)
            {
                rep.Checks.Add(new(h.Name, "skipped", null, h.Read.Unit, h.Min, h.Max, $"only checked with {h.When}"));
                continue;
            }
            var src = new ValueSource { Sgbd = h.Read.Sgbd, Job = h.Read.Job, Args = h.Read.Args, Result = h.Read.Result, Scale = h.Read.Scale };
            var m = await diag.ReadValueAsync(src, h.Name, ct);
            if (m.Value is not { } v) { rep.Checks.Add(new(h.Name, "unknown", null, h.Read.Unit, h.Min, h.Max, m.Problem)); continue; }
            var rating = h.Min is { } lo && v < lo ? "low" : h.Max is { } hi && v > hi ? "high" : "ok";
            var detail = h.When != EngineState.Any && state is null ? $"engine state unknown; range is meant for {h.When}" : h.Note;
            rep.Checks.Add(new(h.Name, rating, Math.Round(v, 3), h.Read.Unit, h.Min, h.Max, detail));
        }

        if (includeFaults)
        {
            var scan = await new FaultScanner(diag).ScanAsync(cfg.Modules, ct);
            rep.FaultSummary = scan.Modules.Where(m => m.Present && m.Faults.Count > 0)
                .Select(m => (object)new { module = m.Module.Name, count = m.Faults.Count, faults = m.Faults.Select(f => $"{f.Code} {f.Text}") }).ToList();
        }
        return rep;
    }

    /// <summary>Standard health items and the words the job finder uses to propose jobs for them.</summary>
    public static readonly (string Name, string Module, string Query, EngineState When, double? Min, double? Max, string Unit)[] StandardItems =
    [
        ("Battery voltage, engine off", "DME", "battery voltage", EngineState.EngineOff, 12.2, 13.0, "V"),
        ("Charging voltage, engine running", "DME", "battery voltage", EngineState.EngineRunning, 13.5, 14.8, "V"),
        ("Coolant temperature", "DME", "coolant temperature", EngineState.Any, null, 110, "degC"),
        ("Intake air temperature", "DME", "intake air temperature", EngineState.Any, null, 70, "degC"),
        ("Idle speed", "DME", "idle speed rpm", EngineState.EngineRunning, 600, 900, "1/min"),
        ("Lambda / fuel trim adaptation", "DME", "lambda adaptation", EngineState.Any, null, null, ""),
        ("Misfire counters", "DME", "misfire counter", EngineState.Any, null, null, ""),
        ("Camshaft (VANOS) position", "DME", "camshaft vanos", EngineState.EngineRunning, null, null, ""),
        ("Air mass", "DME", "air mass", EngineState.EngineRunning, null, null, "kg/h"),
    ];
}
