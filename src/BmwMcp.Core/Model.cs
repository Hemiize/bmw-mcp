using System.Text.Json.Serialization;

namespace BmwMcp.Core;

/// <summary>What a job does to the car. Everything except <see cref="Read"/> is a write.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobClass>))]
public enum JobClass
{
    Read,
    ClearFaults,
    Actuator,
    ResetAdapt,
    Coding,
    Flash,
    /// <summary>Not on any known list. Treated as a write that needs a real backup.</summary>
    UnknownWrite,
}

public sealed record JobRequest(string Sgbd, string Job, string Args = "", string? Results = null)
{
    public override string ToString() => $"{Sgbd}.{Job}({Args})";
}

public sealed class JobResult
{
    public required JobRequest Request { get; init; }
    public bool Ok { get; init; }
    /// <summary>EDIABAS error code name (e.g. IFH_0009) when the job failed.</summary>
    public string? ErrorCode { get; init; }
    public string? Error { get; init; }
    /// <summary>Resolved SGBD variant, e.g. MS43DS0 for group D_0012.</summary>
    public string? Variant { get; init; }
    /// <summary>Set when something unusual happened that the caller should see, e.g. a variant fallback.</summary>
    public string? Note { get; init; }
    /// <summary>Result sets. Set 0 is the EDIABAS system set; job results start at set 1.</summary>
    public List<Dictionary<string, object?>> Sets { get; init; } = [];
    public long DurationMs { get; init; }
    public DateTimeOffset At { get; init; } = DateTimeOffset.Now;

    /// <summary>True when the failure is a communication problem (interface/ECU did not answer), not a job-level error.</summary>
    public bool IsCommError => !Ok && ErrorCode is not null && (ErrorCode.StartsWith("IFH_", StringComparison.OrdinalIgnoreCase) || ErrorCode.StartsWith("EDIABAS_IFH", StringComparison.OrdinalIgnoreCase));

    /// <summary>JOB_STATUS of the last result set, if any.</summary>
    public string? JobStatus
    {
        get
        {
            for (int i = Sets.Count - 1; i >= 0; i--)
                if (Sets[i].TryGetValue("JOB_STATUS", out var v) && v is not null) return v.ToString();
            return null;
        }
    }

    public bool JobStatusOk => Ok && (JobStatus is null || JobStatus.Equals("OKAY", StringComparison.OrdinalIgnoreCase));

    public object? First(string name)
    {
        for (int i = 1; i < Sets.Count; i++)
            if (Sets[i].TryGetValue(name, out var v)) return v;
        return Sets.Count > 0 && Sets[0].TryGetValue(name, out var s) ? s : null;
    }
}

public interface IDiagBackend : IDisposable
{
    string Name { get; }
    string Describe();
    Task<JobResult> RunAsync(JobRequest request, CancellationToken ct = default);
    /// <summary>Voltage on OBD pin 16 as the interface reports it (mV), or null. Not a real measurement on a K+DCAN cable.</summary>
    long? InterfaceBatteryMv { get; }
    void Disconnect();
}
