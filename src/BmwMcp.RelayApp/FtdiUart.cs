using System.Collections.Concurrent;
using Android.Hardware.Usb;
using BmwMcp.Relay;

namespace BmwMcp.RelayApp;

/// <summary>
/// Minimal driver for the FT232R chip in a K+DCAN cable, over Android's USB host API (no root, no Java library).
/// Vendor requests follow libftdi / the Linux ftdi_sio driver. Bulk-IN packets start with two status bytes
/// (modem status, line status) that are stripped here.
/// </summary>
public sealed class FtdiUart : IUart
{
    public const int VendorId = 0x0403;
    public static readonly int[] ProductIds = [0x6001, 0x6015]; // FT232R / FT230X family

    private const int ReqOut = 0x40; // vendor, host-to-device
    private const int SioReset = 0, SioModemCtrl = 1, SioFlowCtrl = 2, SioBaud = 3, SioData = 4, SioLatency = 9;
    private const int Index = 1;     // interface A
    private const int Timeout = 200;

    private readonly UsbDeviceConnection _conn;
    private readonly UsbInterface _intf;
    private readonly UsbEndpoint _in, _out;
    private readonly BlockingCollection<byte> _rx = new(16384);
    private readonly Thread _reader;
    private volatile bool _running = true;
    private int _dataValue;    // SIO_SET_DATA value without the break bit
    private volatile byte _modemStatus;
    private bool _dtr, _rts;

    public string Name { get; }
    public long Overruns { get; private set; }

    public FtdiUart(UsbManager manager, UsbDevice device)
    {
        Name = $"{device.ProductName ?? "FTDI"} ({device.VendorId:X4}:{device.ProductId:X4})";
        _conn = manager.OpenDevice(device) ?? throw new IOException("Cannot open the USB device (permission missing?)");
        _intf = device.GetInterface(0);
        if (!_conn.ClaimInterface(_intf, true)) throw new IOException("Cannot claim the FTDI interface");
        UsbEndpoint? i = null, o = null;
        for (int k = 0; k < _intf.EndpointCount; k++)
        {
            var ep = _intf.GetEndpoint(k)!;
            if (ep.Type != UsbAddressing.XferBulk) continue;
            if (ep.Direction == UsbAddressing.In) i = ep; else o = ep;
        }
        _in = i ?? throw new IOException("FTDI bulk IN endpoint not found");
        _out = o ?? throw new IOException("FTDI bulk OUT endpoint not found");

        Control(SioReset, 0);                 // reset
        Control(SioReset, 1);                 // purge RX
        Control(SioReset, 2);                 // purge TX
        Control(SioFlowCtrl, 0);              // no flow control
        Control(SioLatency, 1);               // 1 ms latency: needed for the 5-baud W4 key-byte reply
        SetDtr(false);
        SetRts(false);
        SetParameters(9600, UartParity.Even);

        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "ftdi-rx", Priority = ThreadPriority.AboveNormal };
        _reader.Start();
    }

    public bool? Dsr => (_modemStatus & 0x20) != 0;

    private void Control(int request, int value, int index = Index)
    {
        int r = _conn.ControlTransfer((UsbAddressing)ReqOut, request, value, index, null, 0, Timeout);
        if (r < 0) throw new IOException($"FTDI control request {request} failed");
    }

    public void SetParameters(int baud, UartParity parity)
    {
        var (value, index) = FtdiProtocol.BaudDivisor(baud);
        Control(SioBaud, value, index);
        _dataValue = FtdiProtocol.DataValue(parity);
        Control(SioData, _dataValue);
    }

    public void SetBreak(bool on) => Control(SioData, _dataValue | (on ? 0x4000 : 0)); // bit 14 = break

    public void SetDtr(bool on) { _dtr = on; Control(SioModemCtrl, 0x0100 | (on ? 1 : 0)); }
    private void SetRts(bool on) { _rts = on; Control(SioModemCtrl, 0x0200 | (on ? 2 : 0)); }

    public void Write(ReadOnlySpan<byte> data)
    {
        var buf = data.ToArray();
        int off = 0;
        while (off < buf.Length)
        {
            int n = Math.Min(64, buf.Length - off);
            var chunk = off == 0 && n == buf.Length ? buf : buf.AsSpan(off, n).ToArray();
            int w = _conn.BulkTransfer(_out, chunk, n, Timeout);
            if (w <= 0) throw new IOException("FTDI write failed");
            off += w;
        }
    }

    private void ReadLoop()
    {
        var buf = new byte[64];
        while (_running)
        {
            int n;
            try { n = _conn.BulkTransfer(_in, buf, buf.Length, 50); }
            catch (Exception) { if (!_running) return; Thread.Sleep(5); continue; }
            if (n < 2) continue;                  // timeout, or status-only packet
            _modemStatus = buf[0];
            if ((buf[1] & 0x02) != 0) Overruns++; // line status: overrun
            for (int k = 2; k < n; k++)
                if (!_rx.TryAdd(buf[k])) Overruns++;
        }
    }

    public int Read(Span<byte> buffer, int timeoutMs)
    {
        if (!_rx.TryTake(out var first, timeoutMs)) return 0;
        buffer[0] = first;
        int n = 1;
        while (n < buffer.Length && _rx.TryTake(out var b)) buffer[n++] = b;
        return n;
    }

    public void PurgeRx()
    {
        try { Control(SioReset, 1); } catch (IOException) { }
        while (_rx.TryTake(out _)) { }
    }

    public void Dispose()
    {
        _running = false;
        _reader.Join(500);
        try { _conn.ReleaseInterface(_intf); } catch { }
        _conn.Close();
        _rx.Dispose();
    }
}
