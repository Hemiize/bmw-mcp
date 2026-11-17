using System.Diagnostics;

namespace BmwMcp.Core.Mock;

/// <summary>
/// A simulated E39 at job level, for testing the server without a car or BMW .prg files.
/// Values and texts are made up; variants and job names only resemble real SGBDs. Every result carries MOCK=1.
/// Environment variables for tests: BMWMCP_MOCK_UBATT (volts, default 12.6), BMWMCP_MOCK_RPM (default 0),
/// BMWMCP_MOCK_LINKFAIL (SGBD that times out, e.g. D_0080).
/// </summary>
public sealed class MockE39Backend : IDiagBackend, IJobMetadataSource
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
            var ecu = Resolve(req.Sgbd);
            if (ecu is null || string.Equals(linkFail, req.Sgbd, StringComparison.OrdinalIgnoreCase))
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
case "FGNR_LESEN" when ecu.Variant == "IKE_E39":
                    sets.Add(Ok(new() { ["FGNR"] = "WBADM00000MOCK0001" }));
                    break;
                case "STATUS_KM" when ecu.Variant == "IKE_E39":
                    sets.Add(Ok(new() { ["STAT_KM_WERT"] = 187654L, ["STAT_KM_EINH"] = "km" }));
                    break;
                case "C_S_LESEN" when ecu.Coding is not null:
                    sets.Add(Ok(new() { ["CODIER_DATEN"] = ecu.Coding.ToArray() }));
                    break;
                case "C_S_AUFTRAG" when ecu.Coding is not null:
                    byte[] data;
                    try { data = Convert.FromHexString(req.Args.Trim()); }
                    catch (FormatException) { return Task.FromResult(Error(req, "EDIABAS_BIP_0010", "Argument is not hex coding data", sw)); }
                    if (data.Length != ecu.Coding.Length) return Task.FromResult(Error(req, "EDIABAS_BIP_0010", $"Coding data must be {ecu.Coding.Length} bytes", sw));
                if (Environment.GetEnvironmentVariable("BMWMCP_MOCK_CODING_GLITCH") == "1" && !ecu.Glitched)
                    {
                        ecu.Glitched = true;
                        data = (byte[])data.Clone();
                        data[0] ^= 0xFF; // the module stores something else than what was sent
                    }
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

    private MockEcu? Resolve(string sgbd) =>
        _ecus.TryGetValue(sgbd, out var e) ? e : _ecus.Values.FirstOrDefault(x => x.Variant.Equals(sgbd, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------ offline metadata (job finder)

    private static readonly Dictionary<string, (string Comment, string[] Results)> JobDocs = new()
    {
        ["IDENT"] = ("Identdaten lesen", ["ID_BMW_NR", "ID_HW_NR", "ID_SW_NR", "ID_COD_INDEX", "ID_LIEF_TEXT"]),
        ["FS_LESEN"] = ("Fehlerspeicher lesen (alle Fehler / Ort und Art)", ["F_ORT_NR", "F_ORT_TEXT", "F_HFK", "F_ART1_TEXT"]),
        ["FS_LOESCHEN"] = ("Fehlerspeicher loeschen", []),
        ["STATUS_UBATT"] = ("Batteriespannung (Klemme 30) lesen", ["STAT_UBATT_WERT", "STAT_UBATT_EINH"]),
        ["STATUS_MOTORDREHZAHL"] = ("Motordrehzahl lesen", ["STAT_MOTORDREHZAHL_WERT", "STAT_MOTORDREHZAHL_EINH"]),
        ["STATUS_KUEHLMITTELTEMPERATUR"] = ("Kuehlmitteltemperatur lesen", ["STAT_KUEHLMITTELTEMPERATUR_WERT", "STAT_KUEHLMITTELTEMPERATUR_EINH"]),
        ["STEUERN_EKP"] = ("Elektrische Kraftstoffpumpe ansteuern", []),
        ["FGNR_LESEN"] = ("Fahrgestellnummer lesen", ["FGNR"]),
        ["STATUS_KM"] = ("Kilometerstand lesen", ["STAT_KM_WERT", "STAT_KM_EINH"]),
        ["C_S_LESEN"] = ("Codierdaten lesen", ["CODIER_DATEN"]),
        ["C_S_AUFTRAG"] = ("Codierdaten schreiben", []),
        ["_JOBS"] = ("Liste aller Jobs", ["JOBNAME"]),
    };

    public IEnumerable<string> ListSgbds() => _ecus.Values.Select(e => e.Variant);

    public SgbdMeta? ReadMeta(string sgbd)
    {
        var e = Resolve(sgbd);
        if (e is null) return null;
        var jobs = e.Jobs().Select(j => JobDocs.TryGetValue(j, out var d)
            ? new JobMeta(j, [d.Comment], [], d.Results.Select(r => new ParamMeta(r, "string", [])).ToList())
            : new JobMeta(j, [], [], [])).ToList();
        return new SgbdMeta(e.Variant, $"MOCK {e.Variant}", "bmw-mcp mock", "1.0", jobs);
    }

    /// <summary>Car settings that only make sense for the mock car (real cars learn these with the setup tools).</summary>
    public static void ApplyMockSetup(CarSettings car)
    {
        car.BatteryVoltage ??= new ValueSource { Sgbd = "D_0012", Job = "STATUS_UBATT", Result = "STAT_UBATT_WERT", Scale = 1000 };
        car.EngineRpm ??= new ValueSource { Sgbd = "D_0012", Job = "STATUS_MOTORDREHZAHL", Result = "STAT_MOTORDREHZAHL_WERT" };
        if (car.Health.Count == 0)
            car.Health =
            [
                new() { Name = "Battery voltage, engine off", When = EngineState.EngineOff, Min = 12.2, Max = 13.0, Read = new() { Name = "ubatt", Sgbd = "D_0012", Job = "STATUS_UBATT", Result = "STAT_UBATT_WERT", Unit = "V" } },
                new() { Name = "Charging voltage, engine running", When = EngineState.EngineRunning, Min = 13.5, Max = 14.8, Read = new() { Name = "ubatt", Sgbd = "D_0012", Job = "STATUS_UBATT", Result = "STAT_UBATT_WERT", Unit = "V" } },
                new() { Name = "Coolant temperature", Max = 110, Read = new() { Name = "coolant", Sgbd = "D_0012", Job = "STATUS_KUEHLMITTELTEMPERATUR", Result = "STAT_KUEHLMITTELTEMPERATUR_WERT", Unit = "degC" } },
            ];
        if (car.ProfileReads.Count == 0)
            car.ProfileReads =
            [
                new() { Name = "VIN", Sgbd = "D_0080", Job = "FGNR_LESEN", Result = "FGNR" },
                new() { Name = "Mileage (km)", Sgbd = "D_0080", Job = "STATUS_KM", Result = "STAT_KM_WERT", Unit = "km" },
            ];
        foreach (var m in new[] { "IKE", "LCM", "GM" })
            car.Coding.TryAdd(m, new CodingSpec { ReadJob = "C_S_LESEN", Result = "CODIER_DATEN", WriteJob = "C_S_AUFTRAG" });
    }

    /// <summary>Invented coding features for the mock modules, to exercise the coding tools.</summary>
    public static IEnumerable<CodingFeature> MockFeatures() =>
    [
        new() { Id = "ike_tempunit", Name = "Outside temperature unit", Aliases = ["temperature unit", "celsius"], Module = "IKE", Fields = [new(2, 0x80)],
                Values = new() { ["celsius"] = [0x80], ["fahrenheit"] = [0x00] }, Factory = "celsius", Risk = "low", Source = "mock", Description = "MOCK: unit of the outside temperature display" },
        new() { Id = "ike_beltchime", Name = "Seatbelt warning chime", Aliases = ["belt chime", "gurtwarnung"], Module = "IKE", Fields = [new(5, 0x01)],
                Values = new() { ["on"] = [0x01], ["off"] = [0x00] }, Factory = "off", Risk = "low", Source = "mock", Description = "MOCK: chime when driving unbuckled" },
        new() { Id = "lcm_drl", Name = "Daytime running lights", Aliases = ["drl", "tagfahrlicht"], Module = "LCM", Fields = [new(3, 0x02)],
                Values = new() { ["on"] = [0x02], ["off"] = [0x00] }, Factory = "on", Risk = "medium", Source = "mock", Description = "MOCK: low beam on with ignition" },
        new() { Id = "gm_comfortclose", Name = "Comfort closing with key", Aliases = ["comfort close", "komfortschliessen"], Module = "GM", Fields = [new(1, 0x10)],
                Values = new() { ["on"] = [0x10], ["off"] = [0x00] }, Factory = "on", Risk = "low", Source = "mock", Description = "MOCK: windows and sunroof close while the key is held in the door lock" },
    ];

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
        public bool Glitched { get; set; }
        public int ReadsSinceClear { get; set; } = 99;
        private bool _cleared;

        public void Clear() { _cleared = true; ReadsSinceClear = 0; foreach (var f in faults) f.Count = 1; }

        /// <summary>After clearing, persistent faults come back from the second read on; sporadic ones stay away.</summary>
        public IEnumerable<MockFault> Active(Random _) => faults.Where(f => !_cleared || (f.Persistent && ReadsSinceClear >= 2));

        public IEnumerable<string> Jobs()
        {
            var j = new List<string> { "IDENT", "FS_LESEN", "FS_LOESCHEN", "_JOBS" };
            if (variant.StartsWith("MS43")) j.AddRange(["STATUS_UBATT", "STATUS_MOTORDREHZAHL", "STATUS_KUEHLMITTELTEMPERATUR", "STEUERN_EKP"]);
            if (variant == "IKE_E39") j.AddRange(["FGNR_LESEN", "STATUS_KM"]);
            if (Coding is not null) j.AddRange(["C_S_LESEN", "C_S_AUFTRAG"]);
            return j;
        }
    }
}
