using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BmwMcp.Core;
using BmwMcp.Core.Mock;

// Offline self-test: safety pipeline against the mock E39, then the real MCP server over stdio.
// Usage: BmwMcp.SelfTest [path-to-bmw-mcp.exe]
int failed = 0, passed = 0;
void Check(bool ok, string what)
{
    if (ok) { passed++; Console.WriteLine($"  PASS  {what}"); }
    else { failed++; Console.WriteLine($"  FAIL  {what}"); }
}

var tmp = Path.Combine(Path.GetTempPath(), "bmwmcp-selftest-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(tmp);
BmwConfig NewCfg()
{
    var c = new BmwConfig { Backend = "mock", DataDir = tmp, VaultCarNote = Path.Combine(tmp, "car.md") };
    c.Car.Modules = CarSettings.DefaultE39Modules();
    c.Car.BatteryVoltage = new ValueSource { Sgbd = "D_0012", Job = "STATUS_UBATT", Result = "STAT_UBATT_WERT", Scale = 1000 };
    c.Car.EngineRpm = new ValueSource { Sgbd = "D_0012", Job = "STATUS_MOTORDREHZAHL", Result = "STAT_MOTORDREHZAHL_WERT" };
    return c;
}

Console.WriteLine("== Job classifier");
var cl = new JobClassifier();
foreach (var (job, exp) in new[]
{
    ("IDENT", JobClass.Read), ("FS_LESEN", JobClass.Read), ("STATUS_ADAPTION_LESEN", JobClass.Read), ("STATUS_UBATT", JobClass.Read),
    ("C_S_LESEN", JobClass.Read), ("_JOBS", JobClass.Read), ("FS_LOESCHEN", JobClass.ClearFaults), ("STEUERN_EKP", JobClass.Actuator),
    ("ADAPTION_LOESCHEN", JobClass.ResetAdapt), ("SIA_RUECKSETZEN", JobClass.ResetAdapt), ("C_S_AUFTRAG", JobClass.Coding),
    ("SPEICHER_SCHREIBEN", JobClass.Coding), ("FLASH_PROGRAMMIEREN", JobClass.Flash), ("DIAGNOSE_MODE", JobClass.Flash),
    ("_ZIF_GEHEIM", JobClass.UnknownWrite), ("XYZ", JobClass.UnknownWrite),
})
    Check(cl.Classify(job) == exp, $"{job} -> {exp} (got {cl.Classify(job)})");

Console.WriteLine("== Fault scan (mock)");
{
    var d = new DiagService(NewCfg(), new MockE39Backend());
    var rep = await new FaultScanner(d).ScanAsync(d.Config.Car.Modules, default);
    Check(rep.Modules.Count(m => m.Present) == 10, $"10 mock modules answer (got {rep.Modules.Count(m => m.Present)})");
    Check(rep.TotalFaults == 5, $"5 faults found (got {rep.TotalFaults})");
    Check(rep.Modules.First(m => m.Module.Name == "DME").Faults.Any(f => f.Code == "42 (0x2A)"), "DME lambda heater fault 0x2A present");
    Check(d.Link.Report(10, "D_0012").CommErrors == 0, "absent modules do not poison DME link window");
}

Console.WriteLine("== Clear faults, confirmed mode");
{
    var d = new DiagService(NewCfg(), new MockE39Backend());
    var plan = await d.PlanWriteAsync(new JobRequest("D_0012", "FS_LOESCHEN"), null, null);
    Check(plan.Class == JobClass.ClearFaults && plan.NeedsApproval, "clear needs approval in confirmed mode");
    Check(plan.Blockers.Count == 0, "no blockers: " + string.Join("|", plan.Blockers));
    var o = await d.ExecuteWriteAsync(plan, "selftest");
    Check(o.Success, "clear succeeded: " + o.Problem);
    Check(o.BackupId is not null && d.Backups.Get(o.BackupId) is { Reads.Count: 2 }, "backup with IDENT + FS_LESEN saved");
    var fromDisk = d.Backups.Get(o.BackupId!)!.Reads.First(r => r.Job == "FS_LESEN");
    var diskFaults = FaultScanner.ExtractFaults(new JobResult { Request = new JobRequest("D_0012", "FS_LESEN"), Ok = true, Sets = fromDisk.Sets });
    Check(diskFaults.Any(f => f.Code == "42 (0x2A)"), "fault codes read back from a backup file keep their integer type: " + string.Join(", ", diskFaults.Select(f => f.Code)));
    Check(o.Verify?.Contains("0 fault") == true, "verify re-read shows 0 faults right after clearing: " + o.Verify);
    var again = await d.ReadAsync(new JobRequest("D_0012", "FS_LESEN"));
    Check(FaultScanner.CountFaults(again) == 1, "persistent DME fault comes back, sporadic one stays away");
    Check(File.ReadAllLines(Path.Combine(tmp, "logs", "audit.jsonl")).Length >= 1, "write logged to audit.jsonl");
}

Console.WriteLine("== Voltage gate");
{
    Environment.SetEnvironmentVariable("BMWMCP_MOCK_UBATT", "12.1");
    var d = new DiagService(NewCfg(), new MockE39Backend());
    var coding = await d.PlanWriteAsync(new JobRequest("D_0080", "C_S_AUFTRAG", "0102A0FF0011"), null, null);
    Check(coding.Blockers.Any(b => b.StartsWith("Voltage")), "coding blocked at 12.1 V");
    var clear = await d.PlanWriteAsync(new JobRequest("D_0080", "FS_LOESCHEN"), null, null);
    Check(clear.Blockers.Count == 0, "clearing faults allowed at 12.1 V");
    Environment.SetEnvironmentVariable("BMWMCP_MOCK_UBATT", null);
    var noSrc = NewCfg(); noSrc.Car.BatteryVoltage = null;
    var d2 = new DiagService(noSrc, new MockE39Backend());
    var p2 = await d2.PlanWriteAsync(new JobRequest("D_0012", "STEUERN_EKP"), null, null);
    Check(p2.Blockers.Any(b => b.Contains("not configured")), "actuator blocked when voltage source is not configured");
}

Console.WriteLine("== Link gate");
{
    Environment.SetEnvironmentVariable("BMWMCP_MOCK_LINKFAIL", "D_0080");
    var d = new DiagService(NewCfg(), new MockE39Backend());
    var p = await d.PlanWriteAsync(new JobRequest("D_0080", "FS_LOESCHEN"), null, null);
    Check(p.Blockers.Any(b => b.StartsWith("Link")), "write to non-answering IKE blocked by link check");
    var p2 = await d.PlanWriteAsync(new JobRequest("D_0012", "FS_LOESCHEN"), null, null);
    Check(p2.Blockers.Count == 0, "write to answering DME still allowed");
    Environment.SetEnvironmentVariable("BMWMCP_MOCK_LINKFAIL", null);
}

Console.WriteLine("== Coding write, verify, restore");
{
    var d = new DiagService(NewCfg(), new MockE39Backend());
    var p = await d.PlanWriteAsync(new JobRequest("D_0080", "C_S_AUFTRAG", "0102A0FF0011"), null, null);
    Check(p.VerifyJob?.Job == "C_S_LESEN", "backup/verify job derived: C_S_LESEN");
    var o = await d.ExecuteWriteAsync(p, "selftest");
    Check(o.Success && o.Changes.Count == 1, $"coding written and one value changed ({string.Join(", ", o.Changes)})");
    var b = d.Backups.Get(o.BackupId!)!;
    var hex = b.Reads.First(r => r.Job == "C_S_LESEN").Sets[1]["CODIER_DATEN"] as string;
    Check(hex == "0102A0FF0010", $"backup stores coding as hex ({hex})");
    var rp = await d.PlanWriteAsync(new JobRequest("D_0080", "C_S_AUFTRAG", hex!), null, null);
    var ro = await d.ExecuteWriteAsync(rp, "selftest");
    var now = await d.ReadAsync(new JobRequest("D_0080", "C_S_LESEN"));
    Check(ro.Success && now.First("CODIER_DATEN") is byte[] nb && Convert.ToHexString(nb) == "0102A0FF0010", "restore puts the original coding back");
    var bad = await d.ExecuteWriteAsync(await d.PlanWriteAsync(new JobRequest("D_0080", "C_S_AUFTRAG", "ZZ"), null, null), "selftest");
    Check(!bad.Success && bad.BackupId is not null, "failed write still had a backup and reports failure");
}

Console.WriteLine("== Modes and flashing");
{
    var d = new DiagService(NewCfg(), new MockE39Backend());
    d.Modes.EnableAutomatic(5, "test");
    var p = await d.PlanWriteAsync(new JobRequest("D_0012", "FS_LOESCHEN"), null, null);
    Check(!p.NeedsApproval, "automatic mode: clear runs without approval");
    var f = await d.PlanWriteAsync(new JobRequest("D_0012", "FLASH_PROGRAMMIEREN"), null, null);
    Check(f.NeedsApproval, "automatic mode: flashing still needs approval");
    var fo = await d.ExecuteWriteAsync(f, "automatic-mode");
    Check(!fo.Success && fo.Problem!.Contains("never allowed"), "flash with automatic-mode approval refused");
    Environment.SetEnvironmentVariable("BMWMCP_MOCK_RPM", "800");
    var f2 = await d.PlanWriteAsync(new JobRequest("D_0012", "FLASH_PROGRAMMIEREN"), null, null);
    Check(f2.Blockers.Any(b => b.Contains("Engine is running")), "flash blocked with engine running");
    Environment.SetEnvironmentVariable("BMWMCP_MOCK_RPM", null);
    var u = await d.PlanWriteAsync(new JobRequest("D_0012", "XYZ"), null, null);
    Check(u.Blockers.Any(b => b.Contains("backup_job")), "unknown write without backup_job blocked");
    d.Modes.SetConfirmed();
    Check(d.Modes.Mode == WriteMode.Confirmed, "back to confirmed mode");
}

BmwConfig MockCfg()
{
    var c = NewCfg();
    c.DataDir = Path.Combine(tmp, "d-" + Guid.NewGuid().ToString("N")[..6]);
    MockE39Backend.ApplyMockSetup(c.Car);
    return c;
}

Console.WriteLine("== Job finder");
{
    var d = new DiagService(MockCfg(), new MockE39Backend());
    var idx = new JobIndexService(d).Get();
    Check(idx.Sgbds.Count == 10 && idx.JobCount > 40, $"index built offline: {idx.Sgbds.Count} SGBDs, {idx.JobCount} jobs");
    string Top(string q, string? sgbd = null) => idx.Search(q, sgbd, max: 1).FirstOrDefault() is { } h ? $"{h.Sgbd}.{h.Job}" : "none";
    Check(Top("battery voltage") == "MS43DS0.STATUS_UBATT", $"'battery voltage' -> {Top("battery voltage")}");
    Check(Top("coolant temperature") == "MS43DS0.STATUS_KUEHLMITTELTEMPERATUR", $"'coolant temperature' -> {Top("coolant temperature")}");
    Check(Top("mileage") == "IKE_E39.STATUS_KM", $"'mileage' -> {Top("mileage")}");
    Check(Top("vin") == "IKE_E39.FGNR_LESEN", $"'vin' -> {Top("vin")}");
    Check(Top("coding read", "LCM_II") == "LCM_II.C_S_LESEN", $"'coding read' in LCM_II -> {Top("coding read", "LCM_II")}");
    Check(Top("Kühlmittel") == "MS43DS0.STATUS_KUEHLMITTELTEMPERATUR", "German with umlaut ('Kühlmittel') finds the same job");
    Check(idx.Search("fuel pump", classFilter: JobClass.Actuator).FirstOrDefault()?.Job == "STEUERN_EKP", "'fuel pump' actuators -> STEUERN_EKP");
}

Console.WriteLine("== Car profile and health check");
{
    var cfg = MockCfg();
    var d = new DiagService(cfg, new MockE39Backend());
    var h = new HealthService(d);
    var (p, changes, problems) = await h.ReadProfileAsync(default);
    Check(p.Modules.Count(m => m.Present) == 10 && p.Values["VIN"]?.ToString() == "WBADM00000MOCK0001" && problems.Count == 0, $"profile: 10 modules, VIN {p.Values["VIN"]}, mileage {p.Values["Mileage (km)"]}");
    var (_, changes2, _) = await h.ReadProfileAsync(default);
    Check(changes.Count == 0 && changes2.Count == 0, "second profile read: no changes reported");
    var rep = await h.CheckAsync(includeFaults: true, default);
    Check(rep.EngineState == "EngineOff" && rep.Checks.Single(c => c.Name.StartsWith("Battery")).Rating == "ok", "health: engine off, battery 12.6 V ok");
    Check(rep.Checks.Single(c => c.Name.StartsWith("Charging")).Rating == "skipped", "charging voltage skipped while engine is off");
    Check(rep.FaultSummary.Count == 4, $"fault summary covers the 4 modules with faults ({rep.FaultSummary.Count})");
    Environment.SetEnvironmentVariable("BMWMCP_MOCK_UBATT", "11.8");
    var low = await h.CheckAsync(false, default);
    Check(low.Checks.Single(c => c.Name.StartsWith("Battery")).Rating == "low", "battery 11.8 V rated low");
    Environment.SetEnvironmentVariable("BMWMCP_MOCK_UBATT", null);
    var store = new CarSettingsStore(cfg);
    store.Update(o => o.Health = []);
    var empty = await h.CheckAsync(false, default);
    Check(empty.Checks.Count == 0 && File.Exists(Path.Combine(cfg.DataDir, "car-settings.json")), "car settings overlay saved and applied");
}

Console.WriteLine("== Coding");
{
    var cfg = MockCfg();
    var d = new DiagService(cfg, new MockE39Backend());
    var coding = new CodingService(d, MockE39Backend.MockFeatures());
    var base0 = await coding.ReadAsync("IKE", null, default);
    Check(base0.Baseline && base0.Hex == "0102A0FF0010", $"first IKE read is the baseline ({base0.Hex})");
    var dec = coding.Decode(base0);
    Check(dec.Single(x => x.Id == "ike_beltchime").Value == "off" && dec.Single(x => x.Id == "ike_tempunit").Value == "celsius", "decode: belt chime off, temperature in celsius");
    var f = coding.FindFeature("IKE", "belt chime")!;
    var plan = await coding.PlanWriteAsync("IKE", base0.Bytes(), CodingService.Apply(f, base0.Bytes(), "on"), "test", default);
    Check(plan.Class == JobClass.Coding && plan.Preview!.Contains("byte 5: 10 -> 11") && plan.Blockers.Count == 0, "plan shows exactly the changed byte: " + plan.Preview!.Split('\n')[1]);
    var o = await d.ExecuteWriteAsync(plan, "selftest");
    var after = await plan.AfterWrite!(o, default);
    Check(o.Success && JsonSerializer.Serialize(after).Contains("exact match"), "coding written and verified byte for byte");
    var now = await coding.ReadAsync("IKE", null, default);
    Check(CodingService.CurrentValue(f, now.Bytes()) == "on", "belt chime now on");
    var cmp = coding.Compare(coding.Baseline("IKE")!, now);
    Check(cmp.Count == 1 && cmp[0].Byte == 5 && cmp[0].Feature == f.Name, "compare with baseline names the changed feature");

    Environment.SetEnvironmentVariable("BMWMCP_MOCK_CODING_GLITCH", "1");
    var lcm0 = await coding.ReadAsync("LCM", null, default);
    var drl = coding.FindFeature("LCM", "drl")!;
    var p2 = await coding.PlanWriteAsync("LCM", lcm0.Bytes(), CodingService.Apply(drl, lcm0.Bytes(), "off"), "test", default);
    var o2 = await d.ExecuteWriteAsync(p2, "selftest");
    var rb = JsonSerializer.Serialize(await p2.AfterWrite!(o2, default));
    Environment.SetEnvironmentVariable("BMWMCP_MOCK_CODING_GLITCH", null);
    var lcm1 = await coding.ReadAsync("LCM", null, default);
    Check(rb.Contains("MISMATCH") && rb.Contains("original coding restored") && lcm1.Hex == lcm0.Hex, "glitched write detected and original LCM coding restored automatically");

    var gm0 = await coding.ReadAsync("GM", "before", default);
    var bytes = gm0.Bytes(); bytes[4] ^= 0x04;
    var p3 = await coding.PlanWriteAsync("GM", gm0.Bytes(), bytes, "experiment", default);
    var o3 = await d.ExecuteWriteAsync(p3, "selftest");
    await p3.AfterWrite!(o3, default);
    var gm1 = await coding.ReadAsync("GM", "after", default);
    var learned = coding.Learn("Test option", "from a diff", gm0, gm1, "off", "on", "low");
    Check(learned.Fields.Count == 1 && learned.Fields[0] == new CodingField(4, 0x04) && coding.FindFeature("GM", "test option") is { Verified: false }, "feature learned from a diff (byte 4, mask 04), unverified");

    var (okClone, why) = coding.CheckClone(base0, now);
    var other = new CodingSnapshot { Id = "x", Module = "IKE", Sgbd = "D_0080", Variant = "IKE_E46", CodingIndex = "05", Hex = now.Hex };
    Check(okClone && !coding.CheckClone(other, now).Ok, $"clone allowed for same variant/index ({why}), refused for another variant");
}

// ------------------------------------------------------------------ MCP over stdio
var exe = args.FirstOrDefault();
if (exe is not null)
{
    Console.WriteLine("== MCP server over stdio");
    var cfgPath = Path.Combine(tmp, "bmw-mcp.json");
    File.WriteAllText(cfgPath, JsonSerializer.Serialize(new { backend = "mock", dataDir = Path.Combine(tmp, "mcp-data"), vaultCarNote = Path.Combine(tmp, "vault-car.md") }));
    var psi = new ProcessStartInfo(exe, ["--config", cfgPath]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    using var proc = Process.Start(psi)!;
    var stderr = new System.Text.StringBuilder();
    proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderr) stderr.AppendLine(e.Data); };
    proc.BeginErrorReadLine();
    int id = 0;
    async Task<JsonNode?> Rpc(string method, object? prms)
    {
        var myId = ++id;
        await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = myId, method, @params = prms }));
        await proc.StandardInput.FlushAsync();
        while (true)
        {
            var line = await proc.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60));
            if (line is null) return null;
            var n = JsonNode.Parse(line);
            if (n?["id"]?.GetValue<int>() == myId) return n;
        }
    }
    async Task<JsonNode?> Call(string tool, object a)
    {
        var r = await Rpc("tools/call", new { name = tool, arguments = a });
        var text = r?["result"]?["content"]?[0]?["text"]?.GetValue<string>();
        if (text is null) return r;
        try { return JsonNode.Parse(text); } catch (JsonException) { return JsonValue.Create("NON-JSON: " + text); }
    }

    var init = await Rpc("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "selftest", version = "1" } });
    Check(init?["result"]?["serverInfo"]?["name"]?.GetValue<string>() == "bmw-mcp", "initialize -> serverInfo bmw-mcp");
    await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "notifications/initialized" }));
    var tools = await Rpc("tools/list", new { });
    var names = tools?["result"]?["tools"]?.AsArray().Select(t => t?["name"]?.GetValue<string>()).ToList() ?? [];
    Check(names.Count >= 18, $"{names.Count} tools listed: {string.Join(", ", names)}");
    var st = await Call("bmw_status", new { });
    Check(st?["backend"]?.GetValue<string>() == "mock" && st?["mode"]?.GetValue<string>() == "Confirmed", "bmw_status: mock backend, Confirmed mode");
    var scan = await Call("bmw_fault_scan", new { });
    Check(scan?["totalFaults"]?.GetValue<int>() == 5, "bmw_fault_scan finds 5 faults");
    var clr = await Call("bmw_clear_faults", new { module = "ABS", recheckSeconds = 1 });
    Check(clr?["status"]?.GetValue<string>() == "confirmation_required", "clear without elicitation -> confirmation_required token");
    var token = clr?["token"]?.GetValue<string>() ?? "";
    var conf = await Call("bmw_confirm", new { token, userReply = "yes, clear ABS" });
    Check(conf?["result"]?["status"]?.GetValue<string>() == "done", "bmw_confirm runs the write: " + conf?["result"]?.ToJsonString());
    Check(conf?["after"]?["cameBack"]?.AsArray().Count == 1, "recheck runs after a token-approved clear: persistent ABS fault came back: " + conf?["after"]?.ToJsonString());
    var reuse = await Call("bmw_confirm", new { token, userReply = "again" });
    Check(reuse?["status"]?.GetValue<string>() == "error", "token cannot be used twice");
    var rj = await Call("bmw_run_job", new { sgbd = "DME", job = "STATUS_UBATT" });
    Check(rj?["ok"]?.GetValue<bool>() == true, "bmw_run_job read STATUS_UBATT runs at once");
    var note = await Call("bmw_note_fix", new { module = "DME", faultCode = "42 (0x2A)", faultText = "Lambda probe heater bank 1 before cat", fix = "Replaced pre-cat O2 sensor bank 1", confirmedBy = "cleared, drove 30 km, did not return" });
    Check(note?["status"]?.GetValue<string>() == "saved", "bmw_note_fix writes the vault note");
    var scan2 = await Call("bmw_fault_scan", new { modules = "DME" });
    Check(scan2?["vaultConfirmedFixes"]?.AsArray().Count == 1, "fault scan returns the matching confirmed fix");
    var fj = await Call("bmw_find_job", new { query = "battery voltage" });
    Check(fj?["hits"]?[0]?["job"]?.GetValue<string>() == "STATUS_UBATT", "bmw_find_job 'battery voltage' -> STATUS_UBATT");
    var prof = await Call("bmw_profile_read", new { });
    Check(prof?["modulesFitted"]?.GetValue<int>() == 10, "bmw_profile_read: 10 modules");
    var fjm = await Call("bmw_find_job", new { query = "coding read", module = "IKE" });
    Check(fjm?["searchedIn"]?.GetValue<string>() == "IKE_E39" && fjm?["hits"]?[0]?["job"]?.GetValue<string>() == "C_S_LESEN", "bmw_find_job with module searches that module's variant");
    var hc = await Call("bmw_health_check", new { includeFaults = false });
    Check(hc?["ok"]?.GetValue<int>() == 2 && hc?["engineState"]?.GetValue<string>() == "EngineOff", "bmw_health_check: 2 ok, engine off");
    var hs = await Call("bmw_health_suggest", new { });
    Check(hs?["suggestions"]?[0]?["candidates"]?[0]?["job"]?.GetValue<string>() == "STATUS_UBATT", "bmw_health_suggest proposes STATUS_UBATT for battery voltage");
    var vs = await Call("bmw_set_value_source", new { kind = "batteryVoltage", sgbd = "UTILITY", job = "STATUS_UBATT", result = "STAT_UBATT_WERT", scale = 1000 });
    Check(vs?["error"]?.GetValue<string>()?.Contains("interface") == true, "voltage source on UTILITY (interface pin 16) refused");
    var cr = await Call("bmw_coding_read", new { module = "IKE" });
    Check(cr?["isBaseline"]?.GetValue<bool>() == true && cr?["features"]?.AsArray().Count == 2, "bmw_coding_read: baseline snapshot with 2 decoded features");
    var cs = await Call("bmw_coding_set", new { module = "IKE", feature = "seatbelt chime", value = "on" });
    Check(cs?["status"]?.GetValue<string>() == "confirmation_required" && cs?["askUser"]?.GetValue<string>()?.Contains("byte 5: 10 -> 11") == true, "bmw_coding_set asks with the exact bit change: " + cs?.ToJsonString());
    var cc = await Call("bmw_confirm", new { token = cs?["token"]?.GetValue<string>(), userReply = "yes, belt chime on" });
    Check(cc?["result"]?["status"]?.GetValue<string>() == "done" && cc?["after"]?["codingVerify"]?.GetValue<string>()?.StartsWith("exact match") == true, "token-approved coding write verified byte for byte");
    var cmpT = await Call("bmw_coding_compare", new { module = "IKE" });
    Check(cmpT?["changes"]?.AsArray().Count == 1, "bmw_coding_compare: one change since baseline");
    proc.StandardInput.Close();
    if (!proc.WaitForExit(10000)) proc.Kill();
    lock (stderr) if (failed > 0) Console.WriteLine("server stderr:\n" + stderr);
}

Console.WriteLine($"\n{passed} passed, {failed} failed");
try { Directory.Delete(tmp, true); } catch { }
return failed == 0 ? 0 : 1;
