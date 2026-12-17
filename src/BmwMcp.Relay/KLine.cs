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
        // Same DTR level EdiabasLib uses with a K+DCAN cable on a COM/FTDI port (an "echo" adapter):
        // DS2 (8E1) keeps DTR low for the whole session; KWP2000 / BMW-FAST (8N1) hold it high.
        // It is never toggled per telegram (EdInterfaceObd: ParSendSetDtr = !HasAdapterEcho = false).
        uart.SetDtr(parity == UartParity.None);
    }

    /// <summary>Time for one character on the wire (start + 8 data + parity + stop).</summary>
    public double ByteMs => (_parity == UartParity.None ? 10.0 : 11.0) * 1000.0 / _baud;

    /// <param name="kLine">K-line or L-line request; with the 7+8 bridge both use the one line, so it does not change anything.</param>
    public void Send(ReadOnlySpan<byte> data, int interbyteMs, bool fastInit, bool kLine = true)
    {
        uart.PurgeRx();
        _pending.Clear();
        SendCore(data, interbyteMs, fastInit);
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

    private readonly Queue<byte> _pending = new();
    public long StaleBytes { get; private set; }

    /// <summary>
    /// Removes our own transmission from the receive stream. Late bytes in front of it (the tail of a reply the PC already
    /// gave up on) are dropped; ECU bytes that arrived in the same USB packet right after the echo are kept for <see cref="Read"/>.
    /// </summary>
    private void StripEcho(ReadOnlySpan<byte> sent, int interbyteMs)
    {
        var got = new List<byte>(sent.Length + 16);
        var chunk = new byte[64];
        var deadline = Environment.TickCount64 + (long)(sent.Length * (ByteMs + interbyteMs)) + 200;
        int at = -1;
        while (Environment.TickCount64 < deadline)
        {
            int n = uart.Read(chunk, 20);
            for (int i = 0; i < n; i++) got.Add(chunk[i]);
            if (got.Count >= sent.Length && (at = IndexOf(got, sent)) >= 0) break;
        }
        int drop;
        if (at >= 0) { drop = at + sent.Length; StaleBytes += at; }
        else { drop = Math.Min(sent.Length, got.Count); EchoErrors++; } // echo missing or garbled: old behaviour
        for (int i = drop; i < got.Count; i++) _pending.Enqueue(got[i]);
    }

    private static int IndexOf(List<byte> hay, ReadOnlySpan<byte> needle)
    {
        for (int i = 0; i + needle.Length <= hay.Count; i++)
        {
            int j = 0;
            while (j < needle.Length && hay[i + j] == needle[j]) j++;
            if (j == needle.Length) return i;
        }
        return -1;
    }

    /// <summary>Bit pattern on the line (5-baud address): bit 1 = idle/high, 0 = dominant/low. LSB first.</summary>
    public void SendPulse(ReadOnlySpan<byte> bits, int nbits, int widthMs, CancellationToken ct = default)
    {
        _pending.Clear();
        for (int i = 0; i < nbits; i++)
        {
            if (ct.IsCancellationRequested) break; // a new PC connection must not wait ~2 s for a 5-baud address
            bool high = (bits[i / 8] & (1 << (i % 8))) != 0;
            uart.SetBreak(!high);
            PreciseDelay.Wait(widthMs);
        }
        uart.SetBreak(false);
        uart.PurgeRx();
    }

    public int Read(Span<byte> buffer, int timeoutMs)
    {
        if (_pending.Count > 0)
        {
            int p = 0;
            while (p < buffer.Length && _pending.Count > 0) buffer[p++] = _pending.Dequeue();
            BytesReceived += p;
            return p;
        }
        int n = uart.Read(buffer, timeoutMs);
        BytesReceived += n;
        return n;
    }
}
