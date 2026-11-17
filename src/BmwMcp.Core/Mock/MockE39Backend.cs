using System.Diagnostics;

namespace BmwMcp.Core.Mock;

/// <summary>
/// A simulated E39 at job level, for testing the server without a car or BMW .prg files.
/// Values and texts are made up; variants and job names only resemble real SGBDs. Every result carries MOCK=1.
/// Environment variables for tests: BMWMCP_MOCK_UBATT (volts, default 12.6), BMWMCP_MOCK_RPM (default 0),
/// BMWMCP_MOCK_LINKFAIL (SGBD that times out, e.g. D_0080).
/// </summary>
public sealed class MockE39Backend : IDiagBackend
{
    private readonly object _lock = new();
    private readonly Dictionary<string, MockEcu> _ecus;
    private readonly Random _rnd = new(39);

    public string Name => "mock";
    public string Describe() => "Simulated E39 (no car, no BMW files). Data is invented.";
    public long? InterfaceBatteryMv => 12000;

    public MockE39Backend()
    {
        _ecus = new(StringComparer.OrdinalIgnoreCase)
        {
            ["D_0012"] = new("MS43DS0", "7 519 308", "Siemens",
                [new(0x2A, "Lambda probe heater bank 1 before cat", Persistent: true), new(0x5C, "Camshaft sensor intake (VANOS)", Persistent: false)]),
            ["D_0032"] = new("GS20", "7 527 856", "ZF", []),
            ["D_0044"] = new("EWS3", "6 905 469", "Siemens", []),
            ["D_0056"] = new("DSC_MK60", "6 756 302", "Teves",
                [new(0x5F, "Wheel speed sensor rear left", Persistent: true)]),
            ["D_005B"] = new("IHKA_E39", "8 385 557", "Behr", []),
            ["D_0068"] = new("RADIO_E39", "6 902 682", "Becker", []),
            ["D_0080"] = new("IKE_E39", "6 906 875", "VDO",
                [new(0x0C, "Outside temperature sensor", Persistent: false)], coding: Convert.FromHexString("0102A0FF0010")),
            ["D_00A4"] = new("MRS4", "6 927 834", "Temic", []),
            ["D_00D0"] = new("LCM_II", "6 919 734", "Hella",
                [new(0x31, "Brake light left defective", Persistent: true)], coding: Convert.FromHexString("C0000F2200008800")),
            ["D_0000"] = new("ZKE5", "6 924 401", "Siemens", [], coding: Convert.FromHexString("4410000000")),
        };
    }

    public Task<JobResult> RunAsync(JobRequest req, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        lock (_lock)
        {
            Thread.Sleep(15 + _rnd.Next(20)); // a little bus time
            var linkFail = Environment.GetEnvironmentVariable("BMWMCP_MOCK_LINKFAIL");
            if (!_ecus.TryGetValue(req.Sgbd, out var ecu) || string.Equals(linkFail, req.Sgbd, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(Error(req, "IFH_0009", "No response from control unit (module not fitted or no communication)", sw));

            var sets = new List<Dictionary<string, object?>> { new() { ["VARIANTE"] = ecu.Variant, ["JOBNAME"] = req.Job, ["MOCK"] = 1L } };
            var job = req.Job.ToUpperInvariant();
            switch (job)
            {
                case "IDENT":
                    ecu.ReadsSinceClear++;
                    sets.Add(Ok(new()
                    {
                        ["ID_BMW_NR"] = ecu.PartNo, ["ID_HW_NR"] = "11", ["ID_SW_NR"] = "21", ["ID_COD_INDEX"] = "05",
                        ["ID_LIEF_TEXT"] = ecu.Supplier, ["ID_DATUM_KW"] = "17", ["ID_DATUM_JAHR"] = "2000",
                    }));
                    break;
                case "FS_LESEN":
                    ecu.ReadsSinceClear++;
                    foreach (var f in ecu.Active(_rnd))
                        sets.Add(new()
                        {
                            ["F_ORT_NR"] = (long)f.Code, ["F_ORT_TEXT"] = f.Text, ["F_HFK"] = (long)f.Count,
                            ["F_ART1_TEXT"] = f.Persistent ? "fault present" : "sporadic", ["F_UW1_TEXT"] = "Engine speed",
                            ["F_UW1_WERT"] = (double)(f.Persistent ? 760 : 2310), ["F_UW1_EINH"] = "1/min",
                        });
                    sets.Add(Ok(new()));
                    break;
                case "FS_LOESCHEN":
                    ecu.Clear();
                    sets.Add(Ok(new()));
                    break;
                case "STATUS_UBATT" when req.Sgbd.Equals("D_0012", StringComparison.OrdinalIgnoreCase):
                    var ub = double.TryParse(Environment.GetEnvironmentVariable("BMWMCP_MOCK_UBATT"), System.Globalization.CultureInfo.InvariantCulture, out var u) ? u : 12.6;
                    sets.Add(Ok(new() { ["STAT_UBATT_WERT"] = ub, ["STAT_UBATT_EINH"] = "V" }));
                    break;
                case "STATUS_MOTORDREHZAHL" when req.Sgbd.Equals("D_0012", StringComparison.OrdinalIgnoreCase):
                    var rpm = double.TryParse(Environment.GetEnvironmentVariable("BMWMCP_MOCK_RPM"), out var rr) ? rr : 0;
                    sets.Add(Ok(new() { ["STAT_MOTORDREHZAHL_WERT"] = rpm, ["STAT_MOTORDREHZAHL_EINH"] = "1/min" }));
                    break;
                case "STATUS_KUEHLMITTELTEMPERATUR" when req.Sgbd.Equals("D_0012", StringComparison.OrdinalIgnoreCase):
                    sets.Add(Ok(new() { ["STAT_KUEHLMITTELTEMPERATUR_WERT"] = 88.0 + _rnd.NextDouble() * 4, ["STAT_KUEHLMITTELTEMPERATUR_EINH"] = "degC" }));
                    break;
                case "C_S_LESEN" when ecu.Coding is not null:
                    sets.Add(Ok(new() { ["CODIER_DATEN"] = ecu.Coding.ToArray() }));
                    break;
                case "C_S_AUFTRAG" when ecu.Coding is not null:
                    byte[] data;
                    try { data = Convert.FromHexString(req.Args.Trim()); }
                    catch (FormatException) { return Task.FromResult(Error(req, "EDIABAS_BIP_0010", "Argument is not hex coding data", sw)); }
                    if (data.Length != ecu.Coding.Length) return Task.FromResult(Error(req, "EDIABAS_BIP_0010", $"Coding data must be {ecu.Coding.Length} bytes", sw));
                    ecu.Coding = data;
                    sets.Add(Ok(new()));
                    break;
                case var s when s.StartsWith("STEUERN_"):
                    sets.Add(Ok(new() { ["STEUERN_INFO"] = $"mock actuator {s} run" }));
                    break;
                case "_JOBS":
                    foreach (var j in ecu.Jobs()) sets.Add(new() { ["JOBNAME"] = j });
                    sets.Add(Ok(new()));
                    break;
                default:
                    return Task.FromResult(Error(req, "EDIABAS_SYS_0008", $"Job {req.Job} not found in {ecu.Variant} (mock)", sw));
            }
            return Task.FromResult(new JobResult { Request = req, Ok = true, Variant = ecu.Variant, Sets = sets, DurationMs = sw.ElapsedMilliseconds });
        }
    }

    private static Dictionary<string, object?> Ok(Dictionary<string, object?> d)
    {
        d["JOB_STATUS"] = "OKAY";
        return d;
    }

    private static JobResult Error(JobRequest req, string code, string msg, Stopwatch sw) =>
        new() { Request = req, Ok = false, ErrorCode = code, Error = msg, DurationMs = sw.ElapsedMilliseconds + (code.StartsWith("IFH") ? 1000 : 0) };

    public void Disconnect() { }
    public void Dispose() { }

    private sealed record MockFault(int Code, string Text, bool Persistent)
    {
        public int Count { get; set; } = 3;
    }

    private sealed class MockEcu(string variant, string partNo, string supplier, List<MockFault> faults, byte[]? coding = null)
    {
        public string Variant => variant;
        public string PartNo => partNo;
        public string Supplier => supplier;
        public byte[]? Coding { get; set; } = coding;
        public int ReadsSinceClear { get; set; } = 99;
        private bool _cleared;

        public void Clear() { _cleared = true; ReadsSinceClear = 0; foreach (var f in faults) f.Count = 1; }

        /// <summary>After clearing, persistent faults come back from the second read on; sporadic ones stay away.</summary>
        public IEnumerable<MockFault> Active(Random _) => faults.Where(f => !_cleared || (f.Persistent && ReadsSinceClear >= 2));

        public IEnumerable<string> Jobs()
        {
            var j = new List<string> { "IDENT", "FS_LESEN", "FS_LOESCHEN", "_JOBS" };
            if (variant.StartsWith("MS43")) j.AddRange(["STATUS_UBATT", "STATUS_MOTORDREHZAHL", "STATUS_KUEHLMITTELTEMPERATUR", "STEUERN_EKP"]);
            if (Coding is not null) j.AddRange(["C_S_LESEN", "C_S_AUFTRAG"]);
            return j;
        }
    }
}
