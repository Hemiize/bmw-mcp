using System.Globalization;
using System.Text.Json;

namespace BmwMcp.Core;

/// <summary>
/// The only way the MCP tools reach the car. Reads go straight through; every write goes through
/// plan → approval (done by the server) → link/voltage checks → backup → write → verify.
/// </summary>
public sealed class DiagService
{
    private readonly BmwConfig _cfg;
    private readonly IDiagBackend _backend;
    private readonly SemaphoreSlim _busLock = new(1, 1);
    private readonly string _auditPath;

    public JobClassifier Classifier { get; }
    public LinkMonitor Link { get; } = new();
    public ModeManager Modes { get; }
    public BackupStore Backups { get; }
    public BmwConfig Config => _cfg;
    public IDiagBackend Backend => _backend;

    public DiagService(BmwConfig cfg, IDiagBackend backend)
    {
        _cfg = cfg;
        _backend = backend;
        Classifier = new JobClassifier(cfg.Classifier);
        Modes = new ModeManager(cfg.Safety);
        Backups = new BackupStore(cfg.DataDir);
        var logs = Path.Combine(cfg.DataDir, "logs");
        Directory.CreateDirectory(logs);
        _auditPath = Path.Combine(logs, "audit.jsonl");
    }

    // ---------------------------------------------------------------- reads

    public async Task<JobResult> ReadAsync(JobRequest req, CancellationToken ct = default)
    {
        var cls = Classifier.Classify(req.Job);
        if (cls != JobClass.Read)
            throw new InvalidOperationException($"{req.Job} is classified as {cls}, not a read. Use the write path.");
        return await RunRawAsync(req, ct);
    }

    private async Task<JobResult> RunRawAsync(JobRequest req, CancellationToken ct)
    {
        await _busLock.WaitAsync(ct);
        try
        {
            var r = await _backend.RunAsync(req, ct);
            Link.Record(r);
            return r;
        }
        finally { _busLock.Release(); }
    }

    public async Task<Measurement> ReadValueAsync(ValueSource? src, string what, CancellationToken ct)
    {
        if (src is null) return new Measurement(null, $"{what} source not configured (car.{what} in bmw-mcp.json)");
        var r = await ReadAsync(new JobRequest(src.Sgbd, src.Job, src.Args, src.Result), ct);
        if (!r.JobStatusOk) return new Measurement(null, $"{what} read failed: {r.ErrorCode ?? r.JobStatus} {r.Error}");
        var raw = r.First(src.Result);
        if (raw is null || !double.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            return new Measurement(null, $"{what}: result {src.Result} missing or not numeric");
        return new Measurement(v * src.Scale, null);
    }

    // ---------------------------------------------------------------- writes

    public int MinMvFor(JobClass cls) => cls switch
    {
        JobClass.Coding => _cfg.Safety.CodingMinMv,
        JobClass.Flash => _cfg.Safety.FlashMinMv,
        JobClass.ResetAdapt => _cfg.Safety.ResetAdaptMinMv,
        JobClass.Actuator => _cfg.Safety.ActuatorMinMv,
        JobClass.ClearFaults => _cfg.Safety.ClearFaultsMinMv,
        JobClass.UnknownWrite => _cfg.Safety.UnknownWriteMinMv,
        _ => 0,
    };

    /// <summary>Classifies the write, decides what backup it needs and runs the pre-checks. Does not touch the car beyond reads.</summary>
    public async Task<WritePlan> PlanWriteAsync(JobRequest req, string? backupJob, string? backupArgs, CancellationToken ct = default)
    {
        var cls = Classifier.Classify(req.Job);
        var plan = new WritePlan { Request = req, Class = cls };
        if (cls == JobClass.Read)
        {
            plan.Blockers.Add("This job is read-only; use bmw_run_job or a read tool.");
            return plan;
        }

        // Backup plan
        var mapped = JobClassifier.BackupReadJobFor(req.Job);
        plan.BackupJobs.Add(new JobRequest(req.Sgbd, _cfg.Car.IdentJob));
        switch (cls)
        {
            case JobClass.ClearFaults:
            case JobClass.ResetAdapt:
            case JobClass.Actuator:
                plan.BackupJobs.Add(new JobRequest(req.Sgbd, _cfg.Car.FaultReadJob));
                break;
            case JobClass.Coding:
            case JobClass.UnknownWrite:
            case JobClass.Flash:
                var bj = backupJob ?? mapped;
                if (bj is null)
                {
                    if (cls != JobClass.Flash)
                        plan.Blockers.Add($"No backup read job known for {req.Job}. Pass backup_job (a read job that captures what this write changes).");
                }
                else
                {
                    var bjReq = new JobRequest(req.Sgbd, bj, backupArgs ?? (backupJob is null ? req.Args : ""));
                    if (Classifier.Classify(bj) != JobClass.Read) plan.Blockers.Add($"Backup job {bj} is not a read job.");
                    else { plan.BackupJobs.Add(bjReq); plan.VerifyJob = bjReq; }
                }
                break;
        }

        plan.MinMv = MinMvFor(cls);
        plan.NeedsApproval = Modes.NeedsApproval(cls);
        plan.Mode = Modes.Mode;
        await PreChecksAsync(plan, ct);
        return plan;
    }

    private async Task PreChecksAsync(WritePlan plan, CancellationToken ct)
    {
        plan.CheckResults.Clear();

        // 1. Link quality from recent history
        var window = plan.Class == JobClass.Flash ? _cfg.Safety.FlashLinkWindow : _cfg.Safety.LinkWindow;
        // Probe the target module now, so the decision rests on a fresh telegram and not only on history.
        await RunRawAsync(new JobRequest(plan.Request.Sgbd, _cfg.Car.IdentJob), ct);
        var link = Link.Report(window, plan.Request.Sgbd);
        plan.Link = link;
        if (link.CommErrors > 0)
            plan.Blockers.Add($"Link to {plan.Request.Sgbd}: {link.CommErrors} communication error(s) in its last {link.Jobs} jobs (last: {link.LastError}). Fix the connection, then read from this module a few times to clear the window.");
        else if (link.MedianMs is { } med && med > _cfg.Safety.LinkMaxMedianMs)
            plan.Blockers.Add($"Link: median job time {med} ms is above {_cfg.Safety.LinkMaxMedianMs} ms.");
        else
            plan.CheckResults.Add($"link ok ({link.Jobs} recent jobs, median {link.MedianMs?.ToString() ?? "-"} ms)");

        // 2. Voltage
        if (plan.MinMv > 0)
        {
            var v = await ReadValueAsync(_cfg.Car.BatteryVoltage, "batteryVoltage", ct);
            plan.BatteryMv = v.Value;
            if (v.Value is null) plan.Blockers.Add($"Voltage: {v.Problem}. A {plan.Class} write needs at least {plan.MinMv} mV.");
            else if (v.Value < plan.MinMv) plan.Blockers.Add($"Voltage: {v.Value:0} mV is below {plan.MinMv} mV for {plan.Class}. Connect a charger.");
            else plan.CheckResults.Add($"voltage ok ({v.Value:0} mV >= {plan.MinMv} mV)");
        }

        // 3. Flash: engine must be off
        if (plan.Class == JobClass.Flash)
        {
            var rpm = await ReadValueAsync(_cfg.Car.EngineRpm, "engineRpm", ct);
            if (rpm.Value is null) plan.Blockers.Add($"Engine speed: {rpm.Problem}. Flashing needs a confirmed 0 rpm.");
            else if (rpm.Value > 0) plan.Blockers.Add($"Engine is running ({rpm.Value:0} rpm). Flashing needs the engine off, ignition on.");
            else plan.CheckResults.Add("engine off (0 rpm)");
        }
    }

    /// <summary>Runs an approved (or automatic-mode) write with all safety steps. Call only after approval was obtained.</summary>
    public async Task<WriteOutcome> ExecuteWriteAsync(WritePlan plan, string approvedBy, CancellationToken ct = default)
    {
        var outcome = new WriteOutcome { Plan = plan, ApprovedBy = approvedBy };
        if (plan.Class == JobClass.Flash && approvedBy == "automatic-mode")
            return outcome.Fail("Flashing is never allowed in automatic mode.");

        // Re-check right before writing: voltage and link may have changed since the plan.
        plan.Blockers.Clear();
        await PreChecksAsync(plan, ct);
        if (plan.Blockers.Count > 0) return outcome.Fail("Blocked: " + string.Join(" | ", plan.Blockers));

        // Backup — refuse the write if any backup read fails.
        var reads = new List<JobResult>();
        foreach (var b in plan.BackupJobs)
        {
            var r = await RunRawAsync(b, ct);
            if (!r.JobStatusOk) return outcome.Fail($"Backup read {b} failed ({r.ErrorCode ?? r.JobStatus} {r.Error}). Write not done.");
            reads.Add(r);
        }
        var backup = Backups.Save(plan.Request.Sgbd, $"before {plan.Class} {plan.Request.Job}", reads, plan.Request);
        outcome.BackupId = backup.Id;
        outcome.Before = plan.VerifyJob is null ? null : reads.FirstOrDefault(r => r.Request == plan.VerifyJob);

        // The write
        var w = await RunRawAsync(plan.Request, ct);
        outcome.Write = w;
        Audit(plan, approvedBy, w, backup.Id);
        if (!w.JobStatusOk)
        {
            outcome.Fail($"Write failed: {w.ErrorCode ?? w.JobStatus} {w.Error}");
            // Fall through to verify so the user sees the current state.
        }

        // Verify
        if (plan.Class == JobClass.ClearFaults)
        {
            var after = await RunRawAsync(new JobRequest(plan.Request.Sgbd, _cfg.Car.FaultReadJob), ct);
            outcome.After = after;
            outcome.Verify = after.JobStatusOk
                ? $"Fault memory re-read: {FaultScanner.CountFaults(after)} fault(s) present right after clearing."
                : $"Re-read failed: {after.ErrorCode ?? after.JobStatus}";
        }
        else if (plan.VerifyJob is not null)
        {
            var after = await RunRawAsync(plan.VerifyJob, ct);
            outcome.After = after;
            if (!after.JobStatusOk)
                outcome.Verify = $"VERIFY FAILED: read-back {plan.VerifyJob.Job} failed ({after.ErrorCode ?? after.JobStatus}). Backup {backup.Id} is available for bmw_restore_backup.";
            else
            {
                var changed = DiffSets(outcome.Before?.Sets, after.Sets);
                outcome.Changes = changed;
                outcome.Verify = changed.Count == 0
                    ? "Read-back identical to the backup: the write had no visible effect."
                    : $"Read-back OK, {changed.Count} value(s) changed.";
            }
        }
        else
        {
            var id = await RunRawAsync(new JobRequest(plan.Request.Sgbd, _cfg.Car.IdentJob), ct);
            outcome.After = id;
            outcome.Verify = id.JobStatusOk ? "Module still answers IDENT after the write." : $"MODULE DOES NOT ANSWER after the write ({id.ErrorCode}).";
        }

        outcome.Success = w.JobStatusOk && (outcome.Verify is null || !outcome.Verify.StartsWith("VERIFY FAILED") && !outcome.Verify.StartsWith("MODULE DOES NOT"));
        return outcome;
    }

    public static List<string> DiffSets(List<Dictionary<string, object?>>? before, List<Dictionary<string, object?>>? after)
    {
        var diffs = new List<string>();
        if (before is null || after is null) return diffs;
        for (int i = 1; i < Math.Max(before.Count, after.Count); i++)
        {
            var b = i < before.Count ? before[i] : new();
            var a = i < after.Count ? after[i] : new();
            foreach (var key in b.Keys.Union(a.Keys))
            {
                if (key is "JOB_STATUS" or "SAETZE") continue;
                var bv = b.TryGetValue(key, out var x) ? Fmt(x) : "(none)";
                var av = a.TryGetValue(key, out var y) ? Fmt(y) : "(none)";
                if (bv != av) diffs.Add($"set {i} {key}: {bv} -> {av}");
            }
        }
        return diffs;
    }

    private static string Fmt(object? v) => v switch
    {
        null => "null",
        byte[] b => Convert.ToHexString(b),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };

    private void Audit(WritePlan plan, string approvedBy, JobResult w, string backupId)
    {
        var line = JsonSerializer.Serialize(new
        {
            at = DateTimeOffset.Now,
            job = plan.Request.ToString(),
            cls = plan.Class.ToString(),
            approvedBy,
            ok = w.JobStatusOk,
            status = w.JobStatus,
            error = w.ErrorCode,
            backupId,
            voltageMv = plan.BatteryMv,
        });
        File.AppendAllText(_auditPath, line + Environment.NewLine);
    }
}

public sealed record Measurement(double? Value, string? Problem);

public sealed class WritePlan
{
    public required JobRequest Request { get; init; }
    public JobClass Class { get; init; }
    public WriteMode Mode { get; set; }
    public bool NeedsApproval { get; set; }
    public int MinMv { get; set; }
    public double? BatteryMv { get; set; }
    public LinkReport? Link { get; set; }
    public List<JobRequest> BackupJobs { get; } = [];
    public JobRequest? VerifyJob { get; set; }
    public List<string> Blockers { get; } = [];
    public List<string> CheckResults { get; } = [];
    /// <summary>ClearFaults only: wait this long after clearing and re-read, to show which faults come back. Kept in the plan so it survives the token path.</summary>
    public int RecheckSeconds { get; set; }
    /// <summary>Extra step after a successful write (e.g. strict coding verify with rollback). Kept in the plan so it survives the token path.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<WriteOutcome, CancellationToken, Task<object?>>? AfterWrite { get; set; }
    /// <summary>Human-readable preview shown in the approval question (e.g. which coding bits change).</summary>
    public string? Preview { get; set; }

    public string Describe() =>
        $"{Class} write: {Request.Sgbd}.{Request.Job}" + (string.IsNullOrEmpty(Request.Args) ? "" : $" args \"{Request.Args}\"") +
        $"\nBackup first: {string.Join(", ", BackupJobs.Select(b => b.Job))}" +
        (VerifyJob is null ? "" : $"\nVerify with: {VerifyJob.Job}") +
        (Preview is null ? "" : $"\n{Preview}") +
        (CheckResults.Count == 0 ? "" : $"\nChecks: {string.Join("; ", CheckResults)}");
}

public sealed class WriteOutcome
{
    public required WritePlan Plan { get; init; }
    public required string ApprovedBy { get; init; }
    public bool Success { get; set; }
    public string? Problem { get; set; }
    public string? BackupId { get; set; }
    public JobResult? Before { get; set; }
    public JobResult? Write { get; set; }
    public JobResult? After { get; set; }
    public string? Verify { get; set; }
    public List<string> Changes { get; set; } = [];

    public WriteOutcome Fail(string why)
    {
        Problem = Problem is null ? why : Problem + " | " + why;
        Success = false;
        return this;
    }
}
