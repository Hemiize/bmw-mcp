using System.Text.Json;

namespace BmwMcp.Core;

/// <summary>A value read from an ECU job, for the car profile and health check.</summary>
public sealed class ValueRead
{
    public required string Name { get; set; }
    public required string Sgbd { get; set; }
    public required string Job { get; set; }
    public string Args { get; set; } = "";
    public required string Result { get; set; }
    public double Scale { get; set; } = 1;
    public string? Unit { get; set; }
}

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<EngineState>))]
public enum EngineState { Any, EngineOff, EngineRunning }

public sealed class HealthCheck
{
    public required string Name { get; set; }
    public required ValueRead Read { get; set; }
    /// <summary>Only rated when the engine is in this state (needs car.engineRpm).</summary>
    public EngineState When { get; set; } = EngineState.Any;
    public double? Min { get; set; }
    public double? Max { get; set; }
    public string? Note { get; set; }
}

/// <summary>How to read and write one module's coding data.</summary>
public sealed class CodingSpec
{
    public required string ReadJob { get; set; }
    public string ReadArgs { get; set; } = "";
    /// <summary>Binary result of the read job holding the coding bytes.</summary>
    public required string Result { get; set; }
    public required string WriteJob { get; set; }
    /// <summary>Write job arguments; {hex} is replaced by the coding bytes as hex.</summary>
    public string WriteArgs { get; set; } = "{hex}";
}

/// <summary>
/// Car-specific settings learned with the setup tools (voltage/rpm sources, health checks, profile reads, coding jobs).
/// Stored in data/car-settings.json and laid over bmw-mcp.json, so the hand-written config keeps its comments.
/// </summary>
public sealed class CarSettingsStore
{
    private readonly string _path;
    private readonly BmwConfig _cfg;
    private readonly object _lock = new();

    public sealed class Overlay
    {
        public ValueSource? BatteryVoltage { get; set; }
        public ValueSource? EngineRpm { get; set; }
        public List<HealthCheck>? Health { get; set; }
        public List<ValueRead>? ProfileReads { get; set; }
        public Dictionary<string, CodingSpec>? Coding { get; set; }
    }

    public Overlay Current { get; private set; } = new();

    public CarSettingsStore(BmwConfig cfg)
    {
        _cfg = cfg;
        _path = Path.Combine(cfg.DataDir, "car-settings.json");
        if (File.Exists(_path)) Current = JsonSerializer.Deserialize<Overlay>(File.ReadAllText(_path), BmwConfig.JsonOptions) ?? new();
        Apply();
    }

    private void Apply()
    {
        var c = _cfg.Car;
        if (Current.BatteryVoltage is not null) c.BatteryVoltage = Current.BatteryVoltage;
        if (Current.EngineRpm is not null) c.EngineRpm = Current.EngineRpm;
        if (Current.Health is not null) c.Health = Current.Health;
        if (Current.ProfileReads is not null) c.ProfileReads = Current.ProfileReads;
        if (Current.Coding is not null)
            foreach (var (k, v) in Current.Coding) c.Coding[k] = v;
    }

    public void Update(Action<Overlay> change)
    {
        lock (_lock)
        {
            change(Current);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(Current, BmwConfig.JsonOptions));
            Apply();
        }
    }
}
