using BmwMcp.Relay;

namespace BmwMcp.RelayApp;

/// <summary>State shared between the foreground service and the screen.</summary>
public static class RelayState
{
    public const int Port = 35000;
    public static volatile bool Running;
    /// <summary>Test mode: the simulated E39 answers instead of the cable.</summary>
    public static volatile bool Simulated;
    public static volatile string? CableName;
    public static volatile string? Error;
    /// <summary>The relay stopped because the cable was unplugged: start it again when the cable comes back.</summary>
    public static volatile bool ResumeOnReplug;
    public static RelayServer? Server;
    public static KLine? Line;
    public static UsbSerialUart? Uart;
    public static readonly List<string> Log = [];

    public static void AddLog(string line)
    {
        lock (Log)
        {
            Log.Add($"{DateTime.Now:HH:mm:ss} {line}");
            if (Log.Count > 200) Log.RemoveAt(0);
        }
        Android.Util.Log.Info("BmwRelay", line);
    }

    public static string[] RecentLog(int n)
    {
        lock (Log) return Log.TakeLast(n).ToArray();
    }
}
