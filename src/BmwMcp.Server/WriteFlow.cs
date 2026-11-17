using System.Text.Json;
using BmwMcp.Core;
using ModelContextProtocol.Server;

namespace BmwMcp.Server;

/// <summary>Approval → execute → after-write steps, shared by every tool that writes to the car.</summary>
public static class WriteFlow
{
    private static string J(object o) => JsonSerializer.Serialize(o, BmwConfig.JsonOptions);

    public static async Task<string> RunAsync(DiagService diag, McpServer server, WritePlan plan, CancellationToken ct)
    {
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
        return await ExecuteAsync(diag, plan, approvedBy, ct);
    }

    public static async Task<string> ExecuteAsync(DiagService diag, WritePlan plan, string approvedBy, CancellationToken ct)
    {
        var outcome = await diag.ExecuteWriteAsync(plan, approvedBy, ct);
        return J(new { result = Present(outcome), after = await AfterWriteAsync(diag, outcome, ct) });
    }

    /// <summary>Runs after every successful write, whichever way it was approved.</summary>
    private static async Task<object?> AfterWriteAsync(DiagService diag, WriteOutcome outcome, CancellationToken ct)
    {
        if (!outcome.Success) return null;
        if (outcome.Plan.AfterWrite is { } hook) return await hook(outcome, ct);
        if (outcome.Plan.Class == JobClass.ClearFaults && outcome.Plan.RecheckSeconds > 0) return await RecheckAsync(diag, outcome, outcome.Plan.RecheckSeconds, ct);
        return null;
    }

    private static async Task<object?> RecheckAsync(DiagService diag, WriteOutcome outcome, int seconds, CancellationToken ct)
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

    public static object Present(WriteOutcome o) => new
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
}
