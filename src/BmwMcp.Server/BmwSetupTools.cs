using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using BmwMcp.Core;
using ModelContextProtocol.Server;

namespace BmwMcp.Server;

/// <summary>Job finder, car profile, health check and the per-car setup that feeds them.</summary>
[McpServerToolType]
public sealed class BmwSetupTools(DiagService diag, JobIndexService index, HealthService health, CarSettingsStore settings)
{
    private static string J(object o) => JsonSerializer.Serialize(o, BmwConfig.JsonOptions);

    private ModuleInfo? Module(string module) =>
        diag.Config.Car.Modules.FirstOrDefault(m => m.Name.Equals(module, StringComparison.OrdinalIgnoreCase) || m.Sgbd.Equals(module, StringComparison.OrdinalIgnoreCase));

    // ================================================================ job finder

    [McpServerTool(Name = "bmw_find_job", ReadOnly = true, Idempotent = true)]
    [Description("Find EDIABAS jobs by meaning in English or German, offline from the SGBD files (e.g. 'battery voltage', 'steering angle calibration', 'coding read IKE'). " +
                 "module limits the search to that module's SGBD variant (needs a car profile). Returns job, read/write class, description, arguments and matching results.")]
    public string FindJob(
        [Description("What you are looking for")] string query,
        [Description("Module name (DME, IKE...) or SGBD/variant name to search in (optional)")] string? module = null,
        [Description("Only this class: Read, ClearFaults, Actuator, ResetAdapt, Coding, Flash, UnknownWrite (optional)")] string? cls = null,
        int max = 15)
    {
        var idx = index.Get();
        string? filter = null;
        if (!string.IsNullOrWhiteSpace(module))
            filter = index.VariantOf(module, health) ?? (Module(module) is null ? module : null);
        if (!string.IsNullOrWhiteSpace(module) && filter is null)
            return J(new { error = $"Variant of {module} unknown: run bmw_profile_read first (or pass the variant name, e.g. MS43DS0)." });
        JobClass? c = Enum.TryParse<JobClass>(cls, true, out var parsed) ? parsed : null;
        var hits = idx.Search(query, filter, c, max);
        return J(new { indexed = new { sgbds = idx.Sgbds.Count, jobs = idx.JobCount, idx.BuiltAt }, searchedIn = filter ?? "all SGBDs", hits });
    }

    [McpServerTool(Name = "bmw_index_jobs")]
    [Description("Rebuild the offline job index from the SGBD files (done automatically when files change). Returns counts per SGBD.")]
    public string IndexJobs()
    {
        var idx = index.Get(rebuild: true);
        return J(new { idx.BuiltAt, sgbds = idx.Sgbds.Count, jobs = idx.JobCount, perSgbd = idx.Sgbds.Select(s => new { s.Name, jobs = s.Jobs.Count, s.Comment }) });
    }

    // ================================================================ car profile

    [McpServerTool(Name = "bmw_profile_read", ReadOnly = true)]
    [Description("Read the car profile: every module's variant, part number, hardware/software version, coding index, plus configured values (VIN, options, mileage). " +
                 "Saves it and reports what changed since the last profile (e.g. a swapped module: new part number).")]
    public async Task<string> ProfileRead(CancellationToken ct = default)
    {
        var (p, changes, problems) = await health.ReadProfileAsync(ct);
        return J(new
        {
            p.ReadAt, p.Chassis,
            modulesFitted = p.Modules.Count(m => m.Present),
            modules = p.Modules.Where(m => m.Present),
            notAnswering = p.Modules.Where(m => !m.Present).Select(m => m.Name),
            values = p.Values,
            changesSinceLastProfile = changes,
            problems,
            hint = diag.Config.Car.ProfileReads.Count == 0 ? "No profile values set up yet: use bmw_find_job (e.g. 'vin', 'mileage') and bmw_profile_add." : null,
        });
    }

    [McpServerTool(Name = "bmw_profile_add")]
    [Description("Add (or replace) a value to the car profile, e.g. VIN or mileage. The job must be a read job; it is test-read once before saving.")]
    public async Task<string> ProfileAdd(string name, string sgbd, string job, string result, string args = "", double scale = 1, string? unit = null, CancellationToken ct = default)
    {
        if (diag.Classifier.Classify(job) != JobClass.Read) return J(new { error = $"{job} is not a read job." });
        var r = await diag.ReadAsync(new JobRequest(Module(sgbd)?.Sgbd ?? sgbd, job, args, result), ct);
        if (!r.JobStatusOk || r.First(result) is null) return J(new { error = $"Test read failed: {r.ErrorCode ?? r.JobStatus} {r.Error}", result });
        settings.Update(o =>
        {
            o.ProfileReads ??= [.. diag.Config.Car.ProfileReads];
            o.ProfileReads.RemoveAll(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            o.ProfileReads.Add(new ValueRead { Name = name, Sgbd = Module(sgbd)?.Sgbd ?? sgbd, Job = job, Args = args, Result = result, Scale = scale, Unit = unit });
        });
        return J(new { status = "saved", name, testValue = r.First(result) });
    }

    // ================================================================ health

    [McpServerTool(Name = "bmw_health_check", ReadOnly = true)]
    [Description("One-call health report: every configured health value rated ok/low/high against its range (ranges depend on engine off/running), plus a fault summary of all modules.")]
    public async Task<string> HealthCheck([Description("Also scan all fault memories")] bool includeFaults = true, CancellationToken ct = default)
    {
        var rep = await health.CheckAsync(includeFaults, ct);
        return J(new
        {
            rep.At, rep.EngineState, rep.EngineRpm, rep.Ok, rep.Attention,
            checks = rep.Checks, faults = rep.FaultSummary,
            hint = diag.Config.Car.Health.Count == 0 ? "No health checks set up yet: run bmw_health_suggest, then bmw_health_add for the right jobs." : null,
        });
    }

    [McpServerTool(Name = "bmw_health_suggest", ReadOnly = true)]
    [Description("Propose jobs for the standard health items (battery and charging voltage, coolant and intake temperature, idle speed, lambda adaptation, misfire counters, VANOS, air mass) " +
                 "from the job index of this car's actual module variants. Review, test-read with bmw_run_job, then save with bmw_health_add.")]
    public string HealthSuggest(int perItem = 3)
    {
        var idx = index.Get();
        var outp = new List<object>();
        foreach (var item in HealthService.StandardItems)
        {
            var variant = index.VariantOf(item.Module, health);
            var hits = idx.Search(item.Query, variant, JobClass.Read, perItem);
            outp.Add(new { item.Name, item.Module, variant = variant ?? "unknown (run bmw_profile_read)", when = item.When, suggestedMin = item.Min, suggestedMax = item.Max, item.Unit, candidates = hits });
        }
        return J(new { configured = diag.Config.Car.Health.Select(h => h.Name), suggestions = outp });
    }

    [McpServerTool(Name = "bmw_health_add")]
    [Description("Add (or replace) a health check. The job is test-read once. when: Any, EngineOff or EngineRunning. scale converts the raw result into the unit.")]
    public async Task<string> HealthAdd(string name, string sgbd, string job, string result, string args = "", double scale = 1, string? unit = null,
        string when = "Any", double? min = null, double? max = null, string? note = null, CancellationToken ct = default)
    {
        if (diag.Classifier.Classify(job) != JobClass.Read) return J(new { error = $"{job} is not a read job." });
        if (!Enum.TryParse<EngineState>(when, true, out var w)) return J(new { error = "when must be Any, EngineOff or EngineRunning" });
        var target = Module(sgbd)?.Sgbd ?? sgbd;
        var m = await diag.ReadValueAsync(new ValueSource { Sgbd = target, Job = job, Args = args, Result = result, Scale = scale }, name, ct);
        if (m.Value is null) return J(new { error = "Test read failed: " + m.Problem });
        settings.Update(o =>
        {
            o.Health ??= [.. diag.Config.Car.Health];
            o.Health.RemoveAll(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            o.Health.Add(new HealthCheck { Name = name, When = w, Min = min, Max = max, Note = note, Read = new ValueRead { Name = name, Sgbd = target, Job = job, Args = args, Result = result, Scale = scale, Unit = unit } });
        });
        return J(new { status = "saved", name, testValue = m.Value, unit });
    }

    [McpServerTool(Name = "bmw_health_remove")]
    [Description("Remove a health check by name.")]
    public string HealthRemove(string name)
    {
        int n = 0;
        settings.Update(o =>
        {
            o.Health ??= [.. diag.Config.Car.Health];
            n = o.Health.RemoveAll(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        });
        return J(new { removed = n });
    }

    // ================================================================ safety value sources

    [McpServerTool(Name = "bmw_set_value_source")]
    [Description("Set where the safety gate reads battery voltage (kind=batteryVoltage, result scaled to mV) or engine speed (kind=engineRpm). " +
                 "Must be an ECU job (e.g. in the DME), never the interface's own voltage (UTILITY/pin 16 is not a measurement on a K+DCAN cable). " +
                 "The job is test-read and the value checked for plausibility. Ask the user before changing it.")]
    public async Task<string> SetValueSource(string kind, string sgbd, string job, string result, string args = "", double scale = 1, CancellationToken ct = default)
    {
        if (kind is not ("batteryVoltage" or "engineRpm")) return J(new { error = "kind must be batteryVoltage or engineRpm" });
        if (sgbd.Equals("UTILITY", StringComparison.OrdinalIgnoreCase) || job.Contains("KL30", StringComparison.OrdinalIgnoreCase) && sgbd.Equals("EDIC", StringComparison.OrdinalIgnoreCase))
            return J(new { error = "That reads the interface, not the car: a K+DCAN cable cannot measure voltage. Use a DME or IKE job." });
        if (diag.Classifier.Classify(job) != JobClass.Read) return J(new { error = $"{job} is not a read job." });
        var src = new ValueSource { Sgbd = Module(sgbd)?.Sgbd ?? sgbd, Job = job, Args = args, Result = result, Scale = scale };
        var m = await diag.ReadValueAsync(src, kind, ct);
        if (m.Value is not { } v) return J(new { error = "Test read failed: " + m.Problem });
        if (kind == "batteryVoltage" && v is < 9000 or > 16500)
            return J(new { error = $"Implausible battery voltage {v.ToString("0", CultureInfo.InvariantCulture)} mV after scaling (expected 9000-16500 mV). Check the scale: volts need scale=1000." });
        if (kind == "engineRpm" && v is < 0 or > 9000)
            return J(new { error = $"Implausible engine speed {v} rpm." });
        settings.Update(o => { if (kind == "batteryVoltage") o.BatteryVoltage = src; else o.EngineRpm = src; });
        return J(new { status = "saved", kind, testValue = v, unit = kind == "batteryVoltage" ? "mV" : "rpm" });
    }
}
