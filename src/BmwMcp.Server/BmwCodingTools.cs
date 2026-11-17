using System.ComponentModel;
using System.Text.Json;
using BmwMcp.Core;
using ModelContextProtocol.Server;

namespace BmwMcp.Server;

/// <summary>
/// Module coding: read and decode, change a feature by name, compare with the first (baseline) snapshot, learn features
/// from a diff, clone coding to a swapped module. Every write goes through the safety gate plus a byte-exact verify
/// with automatic rollback. Factory coding from NCS data is not available yet (needs the NCS E39 data files).
/// </summary>
[McpServerToolType]
public sealed class BmwCodingTools(DiagService diag, CodingService coding, CarSettingsStore settings)
{
    private static string J(object o) => JsonSerializer.Serialize(o, BmwConfig.JsonOptions);

    private static string Err(Exception ex) => J(new { error = ex.Message });

    [McpServerTool(Name = "bmw_coding_setup")]
    [Description("Tell the server which jobs read and write a module's coding (find them with bmw_find_job 'coding read'/'coding write' in that module). " +
                 "The read job is test-read once and must return binary coding data in 'result'. writeArgs: {hex} is replaced by the coding bytes.")]
    public async Task<string> Setup(string module, string readJob, string result, string writeJob, string readArgs = "", string writeArgs = "{hex}", CancellationToken ct = default)
    {
        try
        {
            var m = coding.Module(module);
            if (diag.Classifier.Classify(readJob) != JobClass.Read) return J(new { error = $"{readJob} is not a read job." });
            var r = await diag.ReadAsync(new JobRequest(m.Sgbd, readJob, readArgs), ct);
            var bytes = CodingService.BytesOf(r.First(result));
            if (!r.JobStatusOk || bytes is null) return J(new { error = $"Test read did not return binary {result}: {r.ErrorCode ?? r.JobStatus}" });
            settings.Update(o =>
            {
                o.Coding ??= new(StringComparer.OrdinalIgnoreCase);
                o.Coding[m.Name] = new CodingSpec { ReadJob = readJob, ReadArgs = readArgs, Result = result, WriteJob = writeJob, WriteArgs = writeArgs };
            });
            return J(new { status = "saved", module = m.Name, codingBytes = bytes.Length, writeClass = diag.Classifier.Classify(writeJob) });
        }
        catch (Exception ex) { return Err(ex); }
    }

    [McpServerTool(Name = "bmw_coding_read", ReadOnly = true)]
    [Description("Read a module's coding, save it as a snapshot (the first snapshot of a module is its baseline) and decode every known feature.")]
    public async Task<string> Read(string module, string? note = null, CancellationToken ct = default)
    {
        try
        {
            var s = await coding.ReadAsync(module, note, ct);
            var baseline = coding.Baseline(s.Module);
            return J(new
            {
                snapshot = s.Id, s.Module, s.Variant, s.PartNumber, s.CodingIndex, bytes = s.Hex.Length / 2, hex = s.Hex, isBaseline = s.Baseline,
                features = coding.Decode(s),
                changedSinceBaseline = baseline is null || baseline.Id == s.Id ? [] : coding.Compare(baseline, s),
            });
        }
        catch (Exception ex) { return Err(ex); }
    }

    [McpServerTool(Name = "bmw_coding_features", ReadOnly = true, Idempotent = true)]
    [Description("List or search known coding features (name, module, values, factory value, risk, source, verified).")]
    public string Features(string? query = null, string? module = null) =>
        J(coding.SearchFeatures(query, module).Select(f => new { f.Id, f.Name, f.Module, f.Variant, values = f.Values.Keys, f.Factory, f.Risk, f.Source, f.Verified, f.Description }));

    [McpServerTool(Name = "bmw_coding_set", Destructive = true)]
    [Description("Change one coding feature by name (e.g. module IKE, feature 'seatbelt chime', value 'off'). Shows exactly which bits change, then goes through the safety gate " +
                 "(approval, link, voltage >= 12.5 V, backup). After writing, the coding is read back and must match byte for byte, otherwise the original coding is written back automatically.")]
    public async Task<string> Set(McpServer server, string module, string feature, string value, CancellationToken ct = default)
    {
        try
        {
            var current = await coding.ReadAsync(module, "before bmw_coding_set", ct);
            var f = coding.FindFeature(current.Module, feature) ?? throw new ArgumentException($"No feature '{feature}' known for {current.Module}. See bmw_coding_features.");
            if (f.Variant is not null && !f.Variant.Equals(current.Variant, StringComparison.OrdinalIgnoreCase))
                return J(new { error = $"{f.Name} is defined for variant {f.Variant}, this module is {current.Variant}." });
            var before = current.Bytes();
            var now = CodingService.CurrentValue(f, before);
            if (string.Equals(now, value, StringComparison.OrdinalIgnoreCase)) return J(new { status = "unchanged", feature = f.Name, value = now });
            var after = CodingService.Apply(f, before, value);
            var plan = await coding.PlanWriteAsync(current.Module, before, after,
                $"Set {f.Name}: {now ?? "unknown"} -> {value}" + (f.Verified ? "" : " (feature not yet verified on this car)") + $", risk {f.Risk}", ct);
            return await WriteFlow.RunAsync(diag, server, plan, ct);
        }
        catch (Exception ex) { return Err(ex); }
    }

    [McpServerTool(Name = "bmw_coding_write_bits", Destructive = true)]
    [Description("Low-level: set bits in one coding byte (newByte = (old & ~mask) | (value & mask)). Same gate, verify and rollback as bmw_coding_set. " +
                 "Use for experiments that bmw_coding_learn then turns into a named feature.")]
    public async Task<string> WriteBits(McpServer server, string module, int byteIndex, string mask, string value, CancellationToken ct = default)
    {
        try
        {
            int mk = Convert.ToInt32(mask.Replace("0x", "", StringComparison.OrdinalIgnoreCase), 16);
            int v = Convert.ToInt32(value.Replace("0x", "", StringComparison.OrdinalIgnoreCase), 16);
            var current = await coding.ReadAsync(module, "before bmw_coding_write_bits", ct);
            var before = current.Bytes();
            if (byteIndex < 0 || byteIndex >= before.Length) return J(new { error = $"byteIndex must be 0..{before.Length - 1}" });
            var after = (byte[])before.Clone();
            after[byteIndex] = (byte)((after[byteIndex] & ~mk) | (v & mk));
            if (after[byteIndex] == before[byteIndex]) return J(new { status = "unchanged" });
            var plan = await coding.PlanWriteAsync(current.Module, before, after, $"Raw bit change in {current.Module} byte {byteIndex}", ct);
            return await WriteFlow.RunAsync(diag, server, plan, ct);
        }
        catch (Exception ex) { return Err(ex); }
    }

    [McpServerTool(Name = "bmw_coding_compare", ReadOnly = true)]
    [Description("Compare two coding snapshots of a module bit by bit (default: baseline vs newest), naming the features the changed bits belong to.")]
    public string Compare(string module, string? from = null, string? to = null)
    {
        try
        {
            var m = coding.Module(module);
            var a = from is null ? coding.Baseline(m.Name) : coding.Snapshot(from);
            var b = to is null ? coding.Snapshots(m.Name).FirstOrDefault() : coding.Snapshot(to);
            if (a is null || b is null) return J(new { error = "Snapshot not found; run bmw_coding_read first." });
            return J(new { from = a.Id, to = b.Id, changes = coding.Compare(a, b), note = "Factory comparison (NCS vehicle order) needs the NCS E39 data; this compares snapshots." });
        }
        catch (Exception ex) { return Err(ex); }
    }

    [McpServerTool(Name = "bmw_coding_snapshots", ReadOnly = true, Idempotent = true)]
    [Description("List saved coding snapshots of a module (newest first).")]
    public string Snapshots(string? module = null, int max = 20) =>
        J(coding.Snapshots(module).Take(max).Select(s => new { s.Id, s.Module, s.Variant, s.CodingIndex, s.PartNumber, s.ReadAt, s.Baseline, s.Note, s.Hex }));

    [McpServerTool(Name = "bmw_coding_learn")]
    [Description("Create a named coding feature from the bits that differ between two snapshots of one module (e.g. before and after changing the setting with bmw_coding_write_bits or another tool). " +
                 "It starts unverified; confirm it with bmw_coding_verify_feature once the car behaves as named.")]
    public string Learn(string name, string beforeSnapshot, string afterSnapshot, string beforeValue = "off", string afterValue = "on", string? description = null, string risk = "medium")
    {
        try
        {
            var a = coding.Snapshot(beforeSnapshot) ?? throw new ArgumentException("beforeSnapshot not found");
            var b = coding.Snapshot(afterSnapshot) ?? throw new ArgumentException("afterSnapshot not found");
            var f = coding.Learn(name, description, a, b, beforeValue, afterValue, risk);
            return J(new { status = "learned", f.Id, f.Name, f.Module, f.Variant, f.Fields, values = f.Values, f.Verified });
        }
        catch (Exception ex) { return Err(ex); }
    }

    [McpServerTool(Name = "bmw_coding_verify_feature")]
    [Description("Mark a coding feature as verified on this car, after the user confirmed the change does what its name says.")]
    public string VerifyFeature(string module, string feature)
    {
        var f = coding.FindFeature(module, feature);
        if (f is null) return J(new { error = "feature not found" });
        f.Verified = true;
        coding.SaveFeature(f);
        return J(new { status = "verified", f.Id, f.Name });
    }

    [McpServerTool(Name = "bmw_coding_clone", Destructive = true)]
    [Description("Recode a replaced module with the coding of the old one (a snapshot taken before the swap). Only allowed when variant, coding index and length match; " +
                 "otherwise the new module needs NCS-based recoding. Same gate, verify and rollback as bmw_coding_set.")]
    public async Task<string> Clone(McpServer server, string module, string fromSnapshot, CancellationToken ct = default)
    {
        try
        {
            var src = coding.Snapshot(fromSnapshot) ?? throw new ArgumentException("fromSnapshot not found");
            var current = await coding.ReadAsync(module, "before bmw_coding_clone", ct);
            var (ok, reason) = coding.CheckClone(src, current);
            if (!ok) return J(new { status = "refused", reason });
            if (src.Hex == current.Hex) return J(new { status = "unchanged", reason = "coding already identical" });
            var plan = await coding.PlanWriteAsync(current.Module, current.Bytes(), src.Bytes(), $"Clone coding from {src.Id} (part {src.PartNumber}) to the module now fitted (part {current.PartNumber}); {reason}", ct);
            return await WriteFlow.RunAsync(diag, server, plan, ct);
        }
        catch (Exception ex) { return Err(ex); }
    }
}
