using System.Diagnostics;
using BmwMcp.Core;
using EdiabasLib;

namespace BmwMcp.Ediabas;

/// <summary>
/// Runs BMW SGBD (.prg/.grp) jobs through EdiabasLib's EDIABAS interpreter and its OBD interface.
/// With ComPort=DEEPOBDWIFI:ip:port the telegrams go to the phone relay; with COMx to a cable on this PC.
/// Not thread-safe on its own: DiagService serialises all calls.
/// </summary>
public sealed class EdiabasBackend : IDiagBackend, IJobMetadataSource
{
    // ------------------------------------------------------------ offline metadata (no car needed)

    public IEnumerable<string> ListSgbds() =>
        Directory.Exists(_s.EcuPath)
            ? Directory.EnumerateFiles(_s.EcuPath, "*.prg").Select(Path.GetFileNameWithoutExtension).OfType<string>().OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            : [];

    /// <summary>Reads job descriptions from a .prg file with EDIABAS's meta jobs; never opens the interface.</summary>
    public SgbdMeta? ReadMeta(string sgbd)
    {
        using var ed = new EdiabasNet { NoInitForVJobs = true }; // don't run INITIALISIERUNG (it talks to the interface)
        ed.EdInterfaceClass = new EdInterfaceObd { ComPort = "COM_NONE_OFFLINE" };
        ed.SetConfigProperty("EcuPath", _s.EcuPath);
        ed.ResolveSgbdFile(sgbd);
        List<Dictionary<string, object?>> Run(string job, string args)
        {
            ed.ArgString = args;
            ed.ArgBinaryStd = null;
            ed.ResultsRequests = "";
            ed.ExecuteJob(job);
            return Convert(ed.ResultSets);
        }
        return JobIndex.FromMetaJobs(sgbd, Run);
    }

    private readonly EdiabasSettings _s;
    private EdiabasNet? _ed;
    private EdInterfaceObd? _obd;
    private volatile bool _abort;

    public EdiabasBackend(EdiabasSettings settings) => _s = settings;

    /// <summary>EdiabasLib uses Windows code page 1252 for SGBD strings; .NET only has it after registering the provider.</summary>
    public static void RegisterEncodings() => System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

    static EdiabasBackend() => RegisterEncodings();

    public string Name => "ediabas";

    public string Describe() =>
        $"EdiabasLib, EcuPath={_s.EcuPath}, ComPort={_s.ComPort}, " +
        (Directory.Exists(_s.EcuPath) ? $"{Directory.EnumerateFiles(_s.EcuPath, "*.prg").Count()} .prg / {Directory.EnumerateFiles(_s.EcuPath, "*.grp").Count()} .grp files" : "ECU FOLDER MISSING");

    public long? InterfaceBatteryMv
    {
        get
        {
            try { return _obd is { Connected: true } ? _obd.BatteryVoltage : null; }
            catch { return null; }
        }
    }

    private EdiabasNet Ensure()
    {
        if (_ed is not null) return _ed;
        if (!Directory.Exists(_s.EcuPath))
            throw new InvalidOperationException($"ECU folder {_s.EcuPath} not found. Copy the BMW .prg/.grp files there or set ediabas.ecuPath.");

        var ed = new EdiabasNet { AbortJobFunc = () => _abort };
        var obd = new EdInterfaceObd { ComPort = _s.ComPort };
        ed.EdInterfaceClass = obd;
        ed.SetConfigProperty("EcuPath", _s.EcuPath);
        ed.SetConfigProperty("ObdComPort", _s.ComPort);
        if (_s.TracePath is { } tp)
        {
            Directory.CreateDirectory(tp);
            ed.SetConfigProperty("TracePath", tp);
            ed.SetConfigProperty("IfhTrace", "1");
            ed.SetConfigProperty("ApiTrace", "1");
        }
        foreach (var (k, v) in _s.Properties) ed.SetConfigProperty(k, v);
        _ed = ed;
        _obd = obd;
        return ed;
    }

    public Task<JobResult> RunAsync(JobRequest req, CancellationToken ct = default)
    {
        // EdiabasNet is synchronous; run it on a worker thread so the MCP host stays responsive.
        return Task.Run(() => Run(req, ct), ct);
    }

    private JobResult Run(JobRequest req, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        using var reg = ct.Register(() => _abort = true);
        _abort = false;
        try
        {
            var ed = Ensure();
            string? note = null;
            try { ed.ResolveSgbdFile(req.Sgbd); }
            catch (Exception ex) when (ex.Message.Contains("No variant found", StringComparison.OrdinalIgnoreCase)
                                       && _s.VariantFallback.TryGetValue(req.Sgbd, out var fallback))
            {
                // The module answered, but its ident is not in the group file's tables: use the variant confirmed for this car.
                ed.ResolveSgbdFile(fallback);
                note = $"{req.Sgbd} found no variant for this module's ident; used the configured fallback {fallback}.";
            }
            ed.ArgString = req.Args ?? "";
            ed.ArgBinaryStd = null;
            ed.ResultsRequests = req.Results ?? "";
            ed.ExecuteJob(req.Job);
            var sets = Convert(ed.ResultSets);
            return new JobResult { Request = req, Ok = true, Variant = ed.SgbdFileName is { } f ? Path.GetFileNameWithoutExtension(f) : null, Note = note, Sets = sets, DurationMs = sw.ElapsedMilliseconds };
        }
        catch (EdiabasNet.EdiabasNetException ex)
        {
            return new JobResult { Request = req, Ok = false, ErrorCode = ex.ErrorCode.ToString(), Error = EdiabasNet.GetErrorDescription(ex.ErrorCode) ?? ex.Message, DurationMs = sw.ElapsedMilliseconds };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var code = _ed?.ErrorCodeLast is { } c && c != EdiabasNet.ErrorCodes.EDIABAS_ERR_NONE ? c.ToString() : null;
            return new JobResult { Request = req, Ok = false, ErrorCode = code, Error = ex.Message, DurationMs = sw.ElapsedMilliseconds };
        }
    }

    private static List<Dictionary<string, object?>> Convert(List<Dictionary<string, EdiabasNet.ResultData>>? resultSets)
    {
        var list = new List<Dictionary<string, object?>>();
        if (resultSets is null) return list;
        foreach (var set in resultSets)
        {
            var d = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (name, rd) in set) d[name] = rd.OpData;
            list.Add(d);
        }
        return list;
    }

    public void Disconnect()
    {
        try { _ed?.EdInterfaceClass?.InterfaceDisconnect(); } catch { /* ignore */ }
    }

    public void Dispose()
    {
        Disconnect();
        _ed?.Dispose();
        _ed = null;
        _obd = null;
    }
}
