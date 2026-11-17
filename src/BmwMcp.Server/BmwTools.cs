using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BmwMcp.Core;
using ModelContextProtocol.Server;

namespace BmwMcp.Server;

[McpServerToolType]
public sealed class BmwTools(DiagService diag, ConfigInfo configInfo)
{
    private static readonly JsonSerializerOptions Json = BmwConfig.JsonOptions;
    private static string J(object o) => JsonSerializer.Serialize(o, Json);

    // ================================================================ status

    [McpServerTool(Name = "bmw_status", ReadOnly = true, Idempotent = true)]
    [Description("Server state: backend (mock or real EDIABAS), interface/relay, write mode (Confirmed/Automatic), link quality, configuration problems that block writes. Call this first.")]
    public string Status()
    {
        var c = diag.Config;
        var warnings = new List<string>();
        if (c.Car.BatteryVoltage is null) warnings.Add("car.batteryVoltage not configured: writes that need a voltage check are blocked. Find the DME battery voltage job in a read-only session and set it.");
        if (c.Car.EngineRpm is null) warnings.Add("car.engineRpm not configured: flashing is blocked.");
        if (c.Backend == "ediabas" && !Directory.Exists(c.Ediabas.EcuPath)) warnings.Add($"ECU folder {c.Ediabas.EcuPath} missing: copy the BMW .prg/.grp files there.");
        if (string.IsNullOrWhiteSpace(c.VaultCarNote)) warnings.Add("vaultCarNote not set: confirmed fixes cannot be looked up or saved.");
        return J(new
        {
            backend = diag.Backend.Name,
            backendInfo = diag.Backend.Describe(),
            config = configInfo.Path,
            dataDir = c.DataDir,
            chassis = c.Car.Chassis,
            mode = diag.Modes.Mode,
            automaticUntil = diag.Modes.AutomaticUntil,
            automaticReason = diag.Modes.AutomaticReason,
            interfacePin16Mv = diag.Backend.InterfaceBatteryMv,
            link = diag.Link.Report(diag.Config.Safety.LinkWindow),
            safety = c.Safety,
            warnings,
            notImplementedYet = new[]
            {
                "NCS coding engine (feature by name, recode after swap, compare to factory): needs the NCS Expert data files for E39.",
                "Multi-step flashing procedure (WinKFP-style): only single Flash-class jobs go through the safety gate.",
            },
        });
    }

    [McpServerTool(Name = "bmw_list_modules", ReadOnly = true, Idempotent = true)]
    [Description("Configured modules of the car (name, SGBD/group file, description).")]
    public string ListModules() => J(diag.Config.Car.Modules);

    // ================================================================ reads

    [McpServerTool(Name = "bmw_identify", ReadOnly = true)]
    [Description("Identify modules (IDENT): part number, hardware/software version, coding index, supplier, resolved SGBD variant. Empty module = all configured modules.")]
    public async Task<string> Identify(
        [Description("Module name (e.g. DME, IKE) or SGBD (e.g. D_0012). Empty for all.")] string? module = null,
        CancellationToken ct = default)
    {
        var list = new List<object>();
        foreach (var m in ResolveModules(module))
        {
            var r = await diag.ReadAsync(new JobRequest(m.Sgbd, diag.Config.Car.IdentJob), ct);
            list.Add(new { module = m.Name, m.Sgbd, present = r.JobStatusOk, variant = r.Variant, ident = r.JobStatusOk ? FaultScanner.Flatten(r) : null, error = r.ErrorCode, errorText = r.Error });
        }
        return J(list);
    }

    [McpServerTool(Name = "bmw_read_faults", ReadOnly = true)]
    [Description("Read fault memory (FS_LESEN) with codes, texts, frequency and freeze-frame values. Empty module = all.")]
    public async Task<string> ReadFaults(
        [Description("Module name or SGBD. Empty for all.")] string? module = null,
        CancellationToken ct = default)
    {
        var list = new List<object>();
        foreach (var m in ResolveModules(module))
        {
            var r = await diag.ReadAsync(new JobRequest(m.Sgbd, diag.Config.Car.FaultReadJob), ct);
            list.Add(new { module = m.Name, m.Sgbd, ok = r.JobStatusOk, variant = r.Variant, faults = r.JobStatusOk ? FaultScanner.ExtractFaults(r) : null, error = r.ErrorCode, errorText = r.Error });
        }
        return J(list);
    }

    [McpServerTool(Name = "bmw_fault_scan", ReadOnly = true)]
    [Description("Step 1 of the fault loop: identify every module, read all fault memories with freeze frames, and pull matching confirmed fixes from the vault car note. " +
                 "Then explain likely causes per fault, propose actions (clear + recheck, actuator test, reset/adaptation, recoding), and run them only through the write tools.")]
    public async Task<string> FaultScan(
        [Description("Comma-separated module names to limit the scan. Empty for all.")] string? modules = null,
        CancellationToken ct = default)
    {
        var sel = string.IsNullOrWhiteSpace(modules)
            ? diag.Config.Car.Modules
            : modules.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).SelectMany(ResolveModules).ToList();
        var rep = await new FaultScanner(diag).ScanAsync(sel, ct);
        return J(new
        {
            rep.StartedAt, rep.FinishedAt, rep.TotalFaults,
            modulesAnswering = rep.Modules.Count(m => m.Present),
            notAnswering = rep.Modules.Where(m => !m.Present).Select(m => new { m.Module.Name, m.Module.Sgbd, m.Problem }),
            withFaults = rep.Modules.Where(m => m.Faults.Count > 0).Select(m => new { m.Module.Name, m.Module.Sgbd, m.Variant, m.Faults }),
            faultFree = rep.Modules.Where(m => m.Present && m.Faults.Count == 0 && m.Problem is null).Select(m => m.Module.Name),
            readProblems = rep.Modules.Where(m => m.Present && m.Problem is not null).Select(m => new { m.Module.Name, m.Problem }),
            vaultConfirmedFixes = rep.VaultMatches,
            hint = "Modules not answering may simply not be fitted. To check which faults are current: bmw_clear_faults with recheck_seconds, and remember some faults only return under driving conditions.",
        });
    }

    [McpServerTool(Name = "bmw_list_jobs", ReadOnly = true)]
    [Description("List all jobs of an SGBD (_JOBS) with the server's read/write class for each.")]
    public async Task<string> ListJobs([Description("Module name or SGBD")] string module, CancellationToken ct = default)
    {
        var m = ResolveModules(module).First();
        var r = await diag.ReadAsync(new JobRequest(m.Sgbd, "_JOBS"), ct);
        if (!r.JobStatusOk) return J(new { error = r.ErrorCode, r.Error });
        var jobs = r.Sets.Skip(1).Select(s => s.TryGetValue("JOBNAME", out var n) ? n?.ToString() : null).Where(n => n is not null)
            .Select(n => new { job = n, cls = diag.Classifier.Classify(n!) });
        return J(new { module = m.Name, m.Sgbd, variant = r.Variant, jobs });
    }

    [McpServerTool(Name = "bmw_job_info", ReadOnly = true)]
    [Description("Arguments, results and comments of one SGBD job (_ARGUMENTS, _RESULTS, _JOBCOMMENTS). Use before running an unfamiliar job.")]
    public async Task<string> JobInfo([Description("Module name or SGBD")] string module, [Description("Job name")] string job, CancellationToken ct = default)
    {
        var m = ResolveModules(module).First();
        var outp = new Dictionary<string, object?> { ["class"] = diag.Classifier.Classify(job) };
        foreach (var meta in new[] { "_JOBCOMMENTS", "_ARGUMENTS", "_RESULTS" })
        {
            var r = await diag.ReadAsync(new JobRequest(m.Sgbd, meta, job), ct);
            outp[meta] = r.JobStatusOk ? r.Sets.Skip(1).ToList() : new { error = r.ErrorCode, r.Error };
        }
        return J(outp);
    }

    [McpServerTool(Name = "bmw_live_log", ReadOnly = true)]
    [Description("Read live values repeatedly (read jobs only) and save them to CSV; returns min/max/avg/last per value. Example items: [{\"sgbd\":\"D_0012\",\"job\":\"STATUS_KUEHLMITTELTEMPERATUR\",\"args\":\"\",\"result\":\"STAT_KUEHLMITTELTEMPERATUR_WERT\"}]")]
    public async Task<string> LiveLog(
        [Description("JSON array of {sgbd, job, args, result}")] string items,
        [Description("Interval between samples in ms (min 100)")] int intervalMs = 500,
        [Description("Duration in seconds (max 3600)")] int durationS = 10,
        CancellationToken ct = default)
    {
        var list = JsonSerializer.Deserialize<List<LiveLogger.Item>>(items, Json) ?? [];
        if (list.Count == 0) return J(new { error = "no items" });
        var res = await new LiveLogger(diag).RunAsync(list, Math.Max(100, intervalMs), durationS, ct);
        return J(res);
    }

    // ================================================================ generic job (read free, write gated)

    [McpServerTool(Name = "bmw_run_job", Destructive = true)]
    [Description("Run any EDIABAS job (like Tool32). Read jobs run at once. Every other job (clear, actuator, reset/adaptation, coding, flash, unknown) goes through the safety gate: " +
                 "user approval (unless automatic mode; flashing always asks), link check, voltage check, backup, write, verify. Unknown jobs count as writes and need backup_job.")]
    public async Task<string> RunJob(
        McpServer server,
        [Description("Module name or SGBD (group file like D_0012 or variant like MS43DS0)")] string sgbd,
        [Description("Job name, e.g. STATUS_UBATT")] string job,
        [Description("Job arguments separated by ';' (EDIABAS ArgString)")] string args = "",
        [Description("Optional ';'-separated result names to return (empty = all)")] string? results = null,
        [Description("For writes: read job that captures what this write changes (backup + verify). Default: derived from the job name when possible.")] string? backupJob = null,
        [Description("Arguments for backup_job (default: same as args when backup_job is derived)")] string? backupArgs = null,
        CancellationToken ct = default)
    {
        var target = ResolveSgbd(sgbd);
        var req = new JobRequest(target, job, args ?? "", string.IsNullOrWhiteSpace(results) ? null : results);
        var cls = diag.Classifier.Classify(job);
        if (cls == JobClass.Read)
        {
            var r = await diag.ReadAsync(req, ct);
            return J(new { cls, ok = r.JobStatusOk, jobStatus = r.JobStatus, variant = r.Variant, sets = r.Sets, error = r.ErrorCode, errorText = r.Error, ms = r.DurationMs });
        }
        return await WriteAsync(server, req, null, backupJob, backupArgs, ct);
    }

    // ================================================================ write tools

    [McpServerTool(Name = "bmw_clear_faults", Destructive = true)]
    [Description("Step 3 of the fault loop: clear a module's fault memory through the safety gate (fault memory is saved first), then optionally wait and re-read to show which faults came back.")]
    public async Task<string> ClearFaults(
        McpServer server,
        [Description("Module name or SGBD")] string module,
        [Description("Seconds to wait before re-reading (0-120). Ignition on, engine as needed for the fault to show.")] int recheckSeconds = 10,
        CancellationToken ct = default)
    {
        var m = ResolveModules(module).First();
        return await WriteAsync(server, new JobRequest(m.Sgbd, diag.Config.Car.FaultClearJob), JobClass.ClearFaults, null, null, ct,
            recheckSeconds: Math.Clamp(recheckSeconds, 0, 120));
    }

    [McpServerTool(Name = "bmw_actuator_test", Destructive = true)]
    [Description("Run an actuator job (STEUERN_*, e.g. fuel pump, lamps, gauges test) through the safety gate. Use bmw_list_jobs / bmw_job_info to find the job and its arguments.")]
    public Task<string> ActuatorTest(McpServer server,
        [Description("Module name or SGBD")] string module, [Description("Actuator job")] string job,
        [Description("Arguments ';'-separated")] string args = "", CancellationToken ct = default)
        => WriteAsync(server, new JobRequest(ResolveSgbd(module), job, args), JobClass.Actuator, null, null, ct);

    [McpServerTool(Name = "bmw_service_reset", Destructive = true)]
    [Description("Run a service reset or adaptation job (oil/inspection SIA reset, adaptation reset, idle/throttle relearn) through the safety gate.")]
    public Task<string> ServiceReset(McpServer server,
        [Description("Module name or SGBD")] string module, [Description("Reset/adaptation job")] string job,
        [Description("Arguments ';'-separated")] string args = "", CancellationToken ct = default)
        => WriteAsync(server, new JobRequest(ResolveSgbd(module), job, args), JobClass.ResetAdapt, null, null, ct);

    [McpServerTool(Name = "bmw_confirm", Destructive = true)]
    [Description("Only when a tool returned status confirmation_required (client without elicitation): run the pending action after the USER approved it in chat. " +
                 "Never call this on your own judgement; quote the user's approving words in user_reply.")]
    public async Task<string> Confirm(
        [Description("Token from the confirmation_required response")] string token,
        [Description("The user's approving reply, quoted")] string userReply,
        CancellationToken ct = default)
    {
        var p = diag.Modes.TakePending(token);
        if (p is null) return J(new { status = "error", error = "Unknown or expired token. Run the tool again." });
        if (p.Plan is null)
        {
            var until = diag.Modes.EnableAutomatic(p.AutoMinutes ?? 30, p.AutoReason ?? "");
            return J(new { status = "automatic", until, note = "Writes now run without asking until then (flashing still asks). Call bmw_set_confirmed_mode to end early." });
        }
        var outcome = await diag.ExecuteWriteAsync(p.Plan, $"user (chat): {Trim(userReply, 200)}", ct);
        return J(new { result = Present(outcome), recheck = await AfterWriteAsync(outcome, ct) });
    }

    [McpServerTool(Name = "bmw_request_automatic_mode")]
    [Description("Ask the user to allow automatic mode: writes then run without asking for a limited time (still with link/voltage/backup/verify checks; flashing always asks).")]
    public async Task<string> RequestAutomaticMode(McpServer server,
        [Description("Minutes (1-60)")] int minutes,
        [Description("Why, shown to the user")] string reason,
        CancellationToken ct = default)
    {
        minutes = Math.Clamp(minutes, 1, diag.Config.Safety.AutomaticModeMaxMinutes);
        var msg = $"Claude asks to switch the BMW server to AUTOMATIC mode for {minutes} min.\nReason: {reason}\n" +
                  "Writes (clearing faults, actuator tests, resets, coding) would then run without asking you. Safety checks stay on; flashing still asks.";
        switch (await Approval.AskAsync(server, diag.Config.Safety, msg, ct))
        {
            case Approval.Answer.Approved:
                return J(new { status = "automatic", until = diag.Modes.EnableAutomatic(minutes, reason) });
            case Approval.Answer.Declined:
                return J(new { status = "declined", note = "The user declined. Stay in confirmed mode." });
            default:
                var p = diag.Modes.AddPendingMode(minutes, reason);
                return J(new { status = "confirmation_required", token = p.Token, expires = p.Expires, askUser = msg, then = "If the user says yes, call bmw_confirm with this token and their words." });
        }
    }

    [McpServerTool(Name = "bmw_set_confirmed_mode", Idempotent = true)]
    [Description("End automatic mode now: every write asks the user again.")]
    public string SetConfirmedMode()
    {
        diag.Modes.SetConfirmed();
        return J(new { status = "confirmed" });
    }

    // ================================================================ backups and notes

    [McpServerTool(Name = "bmw_list_backups", ReadOnly = true)]
    [Description("List saved backups (taken automatically before every write), newest first.")]
    public string ListBackups([Description("Module/SGBD filter")] string? module = null, int max = 30) =>
        J(diag.Backups.List(module is null ? null : ResolveSgbd(module), max).Select(b => new { b.Id, b.Sgbd, b.Reason, b.ForWrite, b.CreatedAt, jobs = b.Reads.Select(r => r.Job) }));

    [McpServerTool(Name = "bmw_show_backup", ReadOnly = true)]
    [Description("Show the full content of one backup.")]
    public string ShowBackup(string id) => diag.Backups.Get(id) is { } b ? J(b) : J(new { error = "not found" });

    [McpServerTool(Name = "bmw_restore_backup", Destructive = true)]
    [Description("Write a backup back to the module (only for data with a known restore mapping, e.g. coding). Goes through the full safety gate, which takes a fresh backup first.")]
    public async Task<string> RestoreBackup(McpServer server, [Description("Backup id")] string id, CancellationToken ct = default)
    {
        var b = diag.Backups.Get(id);
        if (b is null) return J(new { error = "backup not found" });
        foreach (var map in diag.Config.RestoreMappings)
        {
            var read = b.Reads.FirstOrDefault(r => r.Job.Equals(map.ReadJob, StringComparison.OrdinalIgnoreCase));
            if (read is null || read.Sets.Count < 2 || !read.Sets[1].TryGetValue(map.Result, out var v) || v is null) continue;
            var hex = v switch
            {
                byte[] bytes => Convert.ToHexString(bytes),
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString() ?? "",
                _ => v.ToString() ?? "",
            };
            return await WriteAsync(server, new JobRequest(b.Sgbd, map.WriteJob, hex), JobClass.Coding, map.ReadJob, read.Args, ct);
        }
        return J(new { error = "No restore mapping matches this backup's contents.", jobs = b.Reads.Select(r => r.Job) });
    }

    [McpServerTool(Name = "bmw_note_fix")]
    [Description("Save a fix to the vault car note once it is CONFIRMED on the car (fault cleared and did not return). Only with the user's agreement. The fault scan reads these notes back.")]
    public string NoteFix(
        [Description("Module name, e.g. DME")] string module,
        [Description("Fault code as read, e.g. 42 (0x2A)")] string faultCode,
        [Description("Fault text as read")] string faultText,
        [Description("What fixed it (part, repair, coding change)")] string fix,
        [Description("How it was confirmed, e.g. cleared, drove 20 km, did not return")] string confirmedBy)
    {
        var path = diag.Config.VaultCarNote;
        if (string.IsNullOrWhiteSpace(path)) return J(new { error = "vaultCarNote not configured" });
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
            File.WriteAllText(path, $"---\ncreated: {DateTime.Now:yyyy-MM-dd}\ntags:\n  - bmw\n  - e39\n  - car-diagnosis\n---\n# {diag.Config.Car.Chassis} Fault Fixes\n\nFixes confirmed on the car, written by bmw-mcp's `bmw_note_fix` tool and read back by its fault scan. One paragraph per fix.\n\n## Confirmed fixes\n");
        var entry = new StringBuilder()
            .Append($"\n### {DateTime.Now:yyyy-MM-dd} · {Clean(module)} · {Clean(faultCode)} {Clean(faultText)}\n")
            .Append($"- Fault: {Clean(module)} code {Clean(faultCode)}, \"{Clean(faultText)}\"\n")
            .Append($"- Fix: {Clean(fix)}\n")
            .Append($"- Confirmed: {Clean(confirmedBy)}\n");
        File.AppendAllText(path, entry.ToString());
        return J(new { status = "saved", path });
    }

    // ================================================================ helpers

    private async Task<string> WriteAsync(McpServer server, JobRequest req, JobClass? expected, string? backupJob, string? backupArgs, CancellationToken ct,
        int recheckSeconds = 0)
    {
        var plan = await diag.PlanWriteAsync(req, backupJob, backupArgs, ct);
        plan.RecheckSeconds = recheckSeconds;
        if (expected is { } e && plan.Class != e)
            return J(new { status = "refused", error = $"{req.Job} is classified {plan.Class}, not {e}. Use bmw_run_job if this is intended.", cls = plan.Class });
        if (plan.Blockers.Count > 0)
            return J(new { status = "blocked", blockers = plan.Blockers, cls = plan.Class, plan = plan.Describe() });

        string approvedBy;
        if (!plan.NeedsApproval) approvedBy = "automatic-mode";
        else
        {
            var msg = $"BMW write on the car - approve?\n{plan.Describe()}";
            switch (await Approval.AskAsync(server, diag.Config.Safety, msg, ct))
            {
                case Approval.Answer.Approved: approvedBy = "user (elicitation)"; break;
                case Approval.Answer.Declined: return J(new { status = "declined", note = "The user declined this write." });
                default:
                    var p = diag.Modes.AddPending(plan);
                    return J(new
                    {
                        status = "confirmation_required", token = p.Token, expires = p.Expires, cls = plan.Class, askUser = msg,
                        then = "Show askUser to the user. Only if they approve, call bmw_confirm with the token and their words.",
                    });
            }
        }

        var outcome = await diag.ExecuteWriteAsync(plan, approvedBy, ct);
        return J(new { result = Present(outcome), recheck = await AfterWriteAsync(outcome, ct) });
    }

    /// <summary>Runs after every write, whichever way it was approved.</summary>
    private Task<object?> AfterWriteAsync(WriteOutcome outcome, CancellationToken ct) =>
        outcome.Success && outcome.Plan.Class == JobClass.ClearFaults && outcome.Plan.RecheckSeconds > 0
            ? RecheckAsync(outcome, outcome.Plan.RecheckSeconds, ct)
            : Task.FromResult<object?>(null);

    private async Task<object?> RecheckAsync(WriteOutcome outcome, int seconds, CancellationToken ct)
    {
        var backup = outcome.BackupId is { } id ? diag.Backups.Get(id) : null;
        var beforeRead = backup?.Reads.FirstOrDefault(r => r.Job.Equals(diag.Config.Car.FaultReadJob, StringComparison.OrdinalIgnoreCase));
        var before = beforeRead is null ? [] : FaultScanner.ExtractFaults(new JobResult { Request = outcome.Plan.Request, Ok = true, Sets = beforeRead.Sets });
        await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
        var now = await diag.ReadAsync(new JobRequest(outcome.Plan.Request.Sgbd, diag.Config.Car.FaultReadJob), ct);
        if (!now.JobStatusOk) return new { error = now.ErrorCode, now.Error };
        var after = FaultScanner.ExtractFaults(now);
        return new
        {
            waitedSeconds = seconds,
            cameBack = after.Where(a => before.Any(b => b.Code == a.Code)),
            stayedAway = before.Where(b => after.All(a => a.Code != b.Code)),
            newFaults = after.Where(a => before.All(b => b.Code != a.Code)),
            note = "Faults that stayed away may still need driving conditions to reappear.",
        };
    }

    private static object Present(WriteOutcome o) => new
    {
        status = o.Success ? "done" : "failed",
        cls = o.Plan.Class,
        job = o.Plan.Request.ToString(),
        o.ApprovedBy,
        o.Problem,
        o.BackupId,
        writeStatus = o.Write?.JobStatus,
        writeError = o.Write?.ErrorCode,
        o.Verify,
        o.Changes,
        checks = o.Plan.CheckResults,
        voltageMv = o.Plan.BatteryMv,
    };

    private IEnumerable<ModuleInfo> ResolveModules(string? module)
    {
        if (string.IsNullOrWhiteSpace(module)) return diag.Config.Car.Modules;
        var m = diag.Config.Car.Modules.FirstOrDefault(x => x.Name.Equals(module.Trim(), StringComparison.OrdinalIgnoreCase) || x.Sgbd.Equals(module.Trim(), StringComparison.OrdinalIgnoreCase));
        return [m ?? new ModuleInfo(module.Trim().ToUpperInvariant(), module.Trim(), "(not in config)")];
    }

    private string ResolveSgbd(string module) => ResolveModules(module).First().Sgbd;

    private static string Clean(string s) => s.Replace('\r', ' ').Replace('\n', ' ').Trim();
    private static string Trim(string s, int n) => s.Length <= n ? s : s[..n] + "...";
}
