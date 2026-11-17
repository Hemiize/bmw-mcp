using System.Diagnostics;

namespace BmwMcp.Relay;

public enum UartParity { None = 0, Even = 1, Odd = 2, Mark = 3, Space = 4 }

/// <summary>
/// The serial port of a K+DCAN cable (FTDI FT232R). Implemented by System.IO.Ports on a PC and by
/// usb-serial-for-android in the phone app. 8 data bits, 1 stop bit.
/// </summary>
public interface IUart : IDisposable
{
    string Name { get; }
    void SetParameters(int baud, UartParity parity);
    void Write(ReadOnlySpan<byte> data);
    /// <summary>Reads what is available, waiting up to <paramref name="timeoutMs"/> for the first byte. Returns 0 on timeout.</summary>
    int Read(Span<byte> buffer, int timeoutMs);
    /// <summary>Break = TX held low (dominant). Used for fast init and 5-baud address bits.</summary>
    void SetBreak(bool on);
    void PurgeRx();
    /// <summary>DTR. INPA-compatible K+DCAN cables expect it raised while the tester transmits on the K-line (like EdiabasLib's direct FTDI mode).</summary>
    void SetDtr(bool on);
    /// <summary>DSR line if the cable wires it to OBD pin 16 (battery present), else null.</summary>
    bool? Dsr { get; }
}

/// <summary>Waits with ~0.1 ms accuracy on Windows (whose Sleep granularity is often 15 ms) and Android alike.</summary>
public static class PreciseDelay
{
    public static void Wait(double ms)
    {
        if (ms <= 0) return;
        var sw = Stopwatch.StartNew();
        // Sleep in coarse steps while far away, then spin.
        while (ms - sw.Elapsed.TotalMilliseconds > 20) Thread.Sleep(10);
        var spinner = new SpinWait();
        while (sw.Elapsed.TotalMilliseconds < ms)
        {
            if (ms - sw.Elapsed.TotalMilliseconds > 2) Thread.Yield();
            else spinner.SpinOnce(-1);
        }
    }
}
