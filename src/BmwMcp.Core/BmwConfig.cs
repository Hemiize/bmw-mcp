using System.Text.Json;
using System.Text.Json.Serialization;

namespace BmwMcp.Core;

public sealed class BmwConfig
{
    /// <summary>"ediabas" (real EdiabasLib) or "mock" (built-in simulated E39, no BMW files needed).</summary>
    public string Backend { get; set; } = "mock";

    public EdiabasSettings Ediabas { get; set; } = new();
    public string DataDir { get; set; } = "data";
    /// <summary>Markdown note in the Obsidian vault with fixes confirmed on this car. Read by the fault loop, appended by bmw_note_fix.</summary>
    public string? VaultCarNote { get; set; }

    public CarSettings Car { get; set; } = new();
    /// <summary>How a backup can be written back: which read result feeds which write job. Real E39 mappings are filled in with the coding engine.</summary>
    public List<RestoreMapping> RestoreMappings { get; set; } = [new() { ReadJob = "C_S_LESEN", Result = "CODIER_DATEN", WriteJob = "C_S_AUFTRAG" }];
    public SafetySettings Safety { get; set; } = new();
    public ClassifierSettings Classifier { get; set; } = new();

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new HexBytesConverter() },
    };

    /// <summary>Binary EDIABAS results are shown and stored as hex, not base64.</summary>
    public sealed class HexBytesConverter : JsonConverter<byte[]>
    {
        public override byte[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => Convert.FromHexString(reader.GetString() ?? "");
        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options) => writer.WriteStringValue(Convert.ToHexString(value));
    }

    public static BmwConfig Load(string path)
    {
        var cfg = File.Exists(path)
            ? JsonSerializer.Deserialize<BmwConfig>(File.ReadAllText(path), JsonOptions) ?? new BmwConfig()
            : new BmwConfig();
        var baseDir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        if (!Path.IsPathRooted(cfg.DataDir)) cfg.DataDir = Path.GetFullPath(Path.Combine(baseDir, cfg.DataDir));
        if (cfg.Ediabas.TracePath is { } tp && !Path.IsPathRooted(tp)) cfg.Ediabas.TracePath = Path.GetFullPath(Path.Combine(baseDir, tp));
        if (cfg.Car.Modules.Count == 0) cfg.Car.Modules = CarSettings.DefaultE39Modules();
        cfg.Car.Coding = new Dictionary<string, CodingSpec>(cfg.Car.Coding, StringComparer.OrdinalIgnoreCase);
        cfg.Ediabas.VariantFallback = new Dictionary<string, string>(cfg.Ediabas.VariantFallback, StringComparer.OrdinalIgnoreCase);
        return cfg;
    }
}

public sealed class EdiabasSettings
{
    /// <summary>Folder with the BMW .prg/.grp files (from BMW Standard Tools, supplied by the user).</summary>
    public string EcuPath { get; set; } = @"C:\EDIABAS\Ecu";
    /// <summary>EdiabasLib OBD port string. Phone relay: DEEPOBDWIFI:&lt;phone-ip&gt;:35000. Direct cable on the PC: COMx.</summary>
    public string ComPort { get; set; } = "DEEPOBDWIFI:192.168.2.50:35000";
    /// <summary>Optional EdiabasLib config properties (key → value), e.g. ObdAddRecTimeout, IfhTrace.</summary>
    public Dictionary<string, string> Properties { get; set; } = new();
    public string? TracePath { get; set; }
    /// <summary>Group file → variant to use when the group file finds no variant for the module's ident
    /// (e.g. "D_0012": "MS410DS3"). Only for variants confirmed on this car.</summary>
    public Dictionary<string, string> VariantFallback { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class CarSettings
{
    public string Chassis { get; set; } = "E39";
    public string? Notes { get; set; }
    public List<ModuleInfo> Modules { get; set; } = [];

    /// <summary>Where the server reads battery voltage from (an ECU job). Must be filled in before any write that needs a voltage check.</summary>
    public ValueSource? BatteryVoltage { get; set; }
    /// <summary>Where the server reads engine speed from. Flashing requires 0 rpm.</summary>
    public ValueSource? EngineRpm { get; set; }

    /// <summary>Health check values (set up per car with bmw_health_add).</summary>
    public List<HealthCheck> Health { get; set; } = [];
    /// <summary>Extra profile values such as VIN, factory option list, mileage (set up with bmw_profile_add).</summary>
    public List<ValueRead> ProfileReads { get; set; } = [];
    /// <summary>Coding read/write jobs per module name (set up with bmw_coding_setup).</summary>
    public Dictionary<string, CodingSpec> Coding { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string IdentJob { get; set; } = "IDENT";
    public string FaultReadJob { get; set; } = "FS_LESEN";
    public string FaultClearJob { get; set; } = "FS_LOESCHEN";

    /// <summary>E39 K-line modules by DS2 address. Group files D_00xx resolve to the installed variant. Verify on the first real session.</summary>
    public static List<ModuleInfo> DefaultE39Modules() =>
    [
        new("GM", "D_0000", "General module / ZKE (central locking, windows, wipers)"),
        new("SHD", "D_0008", "Sunroof"),
        new("DME", "D_0012", "Engine control (DME)"),
        new("EGS", "D_0032", "Automatic transmission"),
        new("EWS", "D_0044", "Immobiliser (EWS)"),
        new("ABS", "D_0056", "ABS / ASC / DSC"),
        new("LWS", "D_0057", "Steering angle sensor"),
        new("IHKA", "D_005B", "Climate control"),
        new("PDC", "D_0060", "Park distance control"),
        new("RAD", "D_0068", "Radio"),
        new("RDC", "D_0070", "Tyre pressure control"),
        new("SM", "D_0072", "Seat memory"),
        new("NAV", "D_007F", "Navigation"),
        new("IKE", "D_0080", "Instrument cluster"),
        new("LWR", "D_009A", "Headlight range adjustment"),
        new("MRS", "D_00A4", "Airbag (MRS)"),
        new("LCM", "D_00D0", "Light control module"),
        new("RLS", "D_00E8", "Rain/light sensor"),
    ];
}

public sealed class RestoreMapping
{
    public required string ReadJob { get; set; }
    /// <summary>Binary result in the read job's set 1, passed to the write job as a hex string.</summary>
    public required string Result { get; set; }
    public required string WriteJob { get; set; }
}

public sealed record ModuleInfo(string Name, string Sgbd, string Description);

public sealed class ValueSource
{
    public required string Sgbd { get; set; }
    public required string Job { get; set; }
    public string Args { get; set; } = "";
    /// <summary>Result name, e.g. STAT_UBATT_WERT.</summary>
    public required string Result { get; set; }
    /// <summary>Multiply the raw result by this to get mV (volt values: 1000) or rpm (1).</summary>
    public double Scale { get; set; } = 1;
}

public sealed class SafetySettings
{
    public int CodingMinMv { get; set; } = 12500;
    public int FlashMinMv { get; set; } = 13200;
    public int ResetAdaptMinMv { get; set; } = 12000;
    public int ActuatorMinMv { get; set; } = 11500;
    public int ClearFaultsMinMv { get; set; } = 0;
    public int UnknownWriteMinMv { get; set; } = 12500;

    /// <summary>Writes are refused if a communication error happened within this many recent jobs.</summary>
    public int LinkWindow { get; set; } = 10;
    /// <summary>Writes are refused if the median job time in the window is above this.</summary>
    public int LinkMaxMedianMs { get; set; } = 1500;
    /// <summary>Flashing is refused if there was any communication error within this many jobs.</summary>
    public int FlashLinkWindow { get; set; } = 30;

    public int ConfirmTokenMinutes { get; set; } = 5;
    public int AutomaticModeMaxMinutes { get; set; } = 60;
    /// <summary>Use MCP elicitation (Claude Code shows the question to the user directly) when the client supports it.</summary>
    public bool UseElicitation { get; set; } = true;
}

public sealed class ClassifierSettings
{
    /// <summary>Extra job name patterns (wildcards * and ?) that are read-only.</summary>
    public List<string> ExtraReadOnly { get; set; } = [];
    /// <summary>Per-pattern overrides, e.g. { "STEUERN_SELBSTTEST": "Actuator" }.</summary>
    public Dictionary<string, JobClass> Overrides { get; set; } = new();
}
