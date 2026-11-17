namespace BmwMcp.Relay;

/// <summary>
/// K-line on top of a K+DCAN cable's UART. The cable loops every transmitted byte back to RX (single-wire bus),
/// so <see cref="Send"/> reads and strips that echo before any ECU byte is forwarded.
/// With the cable's pin 7+8 bridge on, "K" and "L" requests both use this one line.
/// </summary>
public sealed class KLine(IUart uart)
{
    private int _baud = 9600;
    private UartParity _parity = UartParity.Even;

    public IUart Uart => uart;
    public int Baud => _baud;
    public UartParity Parity => _parity;
    public long EchoErrors { get; private set; }
    public long BytesSent { get; private set; }
    public long BytesReceived { get; private set; }

    public void Configure(int baud, UartParity parity)
    {
        if (baud == _baud && parity == _parity) return;
        _baud = baud;
        _parity = parity;
        uart.SetParameters(baud, parity);
    }

    /// <summary>Time for one character on the wire (start + 8 data + parity + stop).</summary>
    public double ByteMs => (_parity == UartParity.None ? 10.0 : 11.0) * 1000.0 / _baud;

    /// <param name="kLine">True for K-line transmissions: DTR is raised until the last byte has looped back.</param>
    public void Send(ReadOnlySpan<byte> data, int interbyteMs, bool fastInit, bool kLine = true)
    {
        uart.PurgeRx();
        if (kLine) uart.SetDtr(true);
        try { SendCore(data, interbyteMs, fastInit); }
        finally { if (kLine) uart.SetDtr(false); }
    }

    private void SendCore(ReadOnlySpan<byte> data, int interbyteMs, bool fastInit)
    {
        if (fastInit)
        {
            uart.SetBreak(true);
            PreciseDelay.Wait(25);
            uart.SetBreak(false);
            PreciseDelay.Wait(25);
            uart.PurgeRx(); // a break can produce a 0x00 framing-error byte
        }
        if (interbyteMs <= 0)
        {
            uart.Write(data);
        }
        else
        {
            for (int i = 0; i < data.Length; i++)
            {
                if (i > 0) PreciseDelay.Wait(interbyteMs);
                uart.Write(data.Slice(i, 1));
            }
        }
        BytesSent += data.Length;
        StripEcho(data, interbyteMs);
    }

    private void StripEcho(ReadOnlySpan<byte> sent, int interbyteMs)
    {
        var echo = new byte[sent.Length];
        int got = 0;
        var deadline = Environment.TickCount64 + (long)(sent.Length * (ByteMs + interbyteMs)) + 200;
        while (got < echo.Length && Environment.TickCount64 < deadline)
        {
            int n = uart.Read(echo.AsSpan(got), 20);
            got += n;
        }
        if (got != sent.Length || !echo.AsSpan().SequenceEqual(sent)) EchoErrors++;
    }

    /// <summary>Bit pattern on the line (5-baud address): bit 1 = idle/high, 0 = dominant/low. LSB first.</summary>
    public void SendPulse(ReadOnlySpan<byte> bits, int nbits, int widthMs)
    {
        for (int i = 0; i < nbits; i++)
        {
            bool high = (bits[i / 8] & (1 << (i % 8))) != 0;
            uart.SetBreak(!high);
            PreciseDelay.Wait(widthMs);
        }
        uart.SetBreak(false);
        uart.PurgeRx();
    }

    public int Read(Span<byte> buffer, int timeoutMs)
    {
        int n = uart.Read(buffer, timeoutMs);
        BytesReceived += n;
        return n;
    }
}
