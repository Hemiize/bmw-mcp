using System.Collections.Concurrent;
using System.Diagnostics;
using Android.Hardware.Usb;
using BmwMcp.Relay;

namespace BmwMcp.RelayApp;

/// <summary>
/// Common part of the USB serial drivers (no root, no Java library): opens the device, claims the data interface,
/// runs a reader thread into a queue. Chip drivers add their vendor requests. Request encodings follow the Linux
/// usb-serial drivers (ftdi_sio, ch341, cp210x, pl2303, cdc-acm).
/// </summary>
public abstract class UsbSerialUart : IUart
{
    protected const int ReqVendorOut = 0x40, ReqVendorIn = 0xC0, ReqClassOut = 0x21, ReqVendorOutIface = 0x41;
    protected const int Timeout = 200;

    protected readonly UsbDeviceConnection Conn;
    protected readonly UsbDevice Device;
    private readonly List<UsbInterface> _claimed = [];
    private UsbEndpoint _in = null!, _out = null!;
    private readonly BlockingCollection<byte> _rx = new(16384);
    private Thread? _reader;
    private volatile bool _running = true;

    public string Name { get; }
    public long Overruns { get; protected set; }
    /// <summary>Set when the USB device stopped answering (unplugged).</summary>
    public volatile bool Lost;
    public virtual bool? Dsr => null;

    protected UsbSerialUart(UsbManager manager, UsbDevice device, string chip)
    {
        Device = device;
        Name = $"{chip} ({device.VendorId:X4}:{device.ProductId:X4})";
        Conn = manager.OpenDevice(device) ?? throw new IOException("Cannot open the USB device (permission missing?)");
    }

    /// <summary>Claims the interface and picks its bulk endpoints. Call from the chip driver's constructor before Init.</summary>
    protected void Claim(UsbInterface data, params UsbInterface[] extra)
    {
        foreach (var i in extra.Prepend(data))
        {
            if (!Conn.ClaimInterface(i, true)) throw new IOException($"Cannot claim USB interface {i.Id}");
            _claimed.Add(i);
        }
        UsbEndpoint? rd = null, wr = null;
        for (int k = 0; k < data.EndpointCount; k++)
        {
            var ep = data.GetEndpoint(k)!;
            if (ep.Type != UsbAddressing.XferBulk) continue;
            if (ep.Direction == UsbAddressing.In) rd ??= ep; else wr ??= ep;
        }
        _in = rd ?? throw new IOException("USB serial: bulk IN endpoint not found");
        _out = wr ?? throw new IOException("USB serial: bulk OUT endpoint not found");
    }

    /// <summary>Runs the chip driver's setup; on failure the USB connection is closed again before the error goes up.</summary>
    protected void Setup(Action init)
    {
        try { init(); }
        catch
        {
            foreach (var i in _claimed) try { Conn.ReleaseInterface(i); } catch { }
            Conn.Close();
            throw;
        }
    }

    /// <summary>Starts the reader thread. Call last in the chip driver's constructor.</summary>
    protected void StartReader()
    {
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "usb-rx", Priority = ThreadPriority.AboveNormal };
        _reader.Start();
    }

    protected void Control(int type, int request, int value, int index, byte[]? data = null)
    {
        int r = Conn.ControlTransfer((UsbAddressing)type, request, value, index, data, data?.Length ?? 0, Timeout);
        if (r < 0) throw new IOException($"USB control request 0x{request:X2} failed");
    }

    protected byte[] ControlIn(int type, int request, int value, int index, int length)
    {
        var buf = new byte[length];
        int r = Conn.ControlTransfer((UsbAddressing)type, request, value, index, buf, length, Timeout);
        if (r < 0) throw new IOException($"USB control read 0x{request:X2} failed");
        return buf;
    }

    public abstract void SetParameters(int baud, UartParity parity);
    public abstract void SetBreak(bool on);
    public abstract void SetDtr(bool on);
    /// <summary>Clears the chip's receive FIFO, if the chip has a command for it.</summary>
    protected virtual void PurgeChipRx() { }

    /// <summary>Copies the payload of one bulk-IN packet; FTDI overrides it to strip its status bytes.</summary>
    protected virtual void OnPacket(byte[] buf, int n)
    {
        for (int k = 0; k < n; k++)
            if (!_rx.TryAdd(buf[k])) Overruns++;
    }

    protected void Enqueue(byte b) { if (!_rx.TryAdd(b)) Overruns++; }

    private void ReadLoop()
    {
        var buf = new byte[Math.Max(64, _in.MaxPacketSize)];
        int failures = 0;
        var sw = new Stopwatch();
        while (_running)
        {
            int n;
            sw.Restart();
            try { n = Conn.BulkTransfer(_in, buf, buf.Length, 50); }
            catch (Exception) { if (!_running) return; n = -1; }
            if (n > 0) { failures = 0; OnPacket(buf, n); continue; }
            // -1 is also a normal timeout on chips without status packets (CH340, CP210x, PL2303).
            // An immediate -1, over and over, means the device is gone: do not spin.
            if (n < 0 && sw.ElapsedMilliseconds < 5)
            {
                if (++failures > 50) Lost = true;
                Thread.Sleep(10);
            }
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (Lost) throw new IOException("Cable unplugged");
        var buf = data.ToArray();
        int max = Math.Max(16, _out.MaxPacketSize), off = 0;
        while (off < buf.Length)
        {
            int n = Math.Min(max, buf.Length - off);
            var chunk = off == 0 && n == buf.Length ? buf : buf.AsSpan(off, n).ToArray();
            int w = Conn.BulkTransfer(_out, chunk, n, Timeout);
            if (w <= 0) throw new IOException("USB serial write failed (cable unplugged?)");
            off += w;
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
        try { PurgeChipRx(); } catch (IOException) { }
        while (_rx.TryTake(out _)) { }
    }

    public virtual void Dispose()
    {
        _running = false;
        _reader?.Join(500);
        foreach (var i in _claimed) try { Conn.ReleaseInterface(i); } catch { }
        Conn.Close();
        // _rx is not disposed: a relay thread may still be inside Read() while the service stops.
    }
}

/// <summary>Finds a supported USB serial cable and opens the right driver.</summary>
public static class UsbSerial
{
    public enum Chip { Ftdi, Ch34x, Cp210x, Pl2303, Pl2303Hxn, CdcAcm }

    // Known adapters by vendor:product. FTDI 0x0000 = counterfeit FT232R zeroed by FTDI's 2014 Windows driver.
    private static readonly Dictionary<(int, int), Chip> Known = new()
    {
        [(0x0403, 0x6001)] = Chip.Ftdi, [(0x0403, 0x6015)] = Chip.Ftdi, [(0x0403, 0x0000)] = Chip.Ftdi,
        [(0x1A86, 0x7523)] = Chip.Ch34x, [(0x1A86, 0x5523)] = Chip.Ch34x, [(0x1A86, 0x7522)] = Chip.Ch34x,
        [(0x4348, 0x5523)] = Chip.Ch34x, [(0x9986, 0x7523)] = Chip.Ch34x,
        [(0x10C4, 0xEA60)] = Chip.Cp210x, [(0x10C4, 0xEA63)] = Chip.Cp210x, [(0x10C4, 0xEA70)] = Chip.Cp210x, [(0x10C4, 0xEA71)] = Chip.Cp210x,
        [(0x067B, 0x2303)] = Chip.Pl2303,
        [(0x067B, 0x23A3)] = Chip.Pl2303Hxn, [(0x067B, 0x23B3)] = Chip.Pl2303Hxn, [(0x067B, 0x23C3)] = Chip.Pl2303Hxn,
        [(0x067B, 0x23D3)] = Chip.Pl2303Hxn, [(0x067B, 0x23E3)] = Chip.Pl2303Hxn, [(0x067B, 0x23F3)] = Chip.Pl2303Hxn,
    };

    public static Chip? Identify(UsbDevice d)
    {
        if (Known.TryGetValue((d.VendorId, d.ProductId), out var c)) return c;
        // Any other FTDI single-port chip, and any CDC-ACM serial device (CH9102, CH343, many clones).
        if (d.VendorId == 0x0403) return Chip.Ftdi;
        for (int i = 0; i < d.InterfaceCount; i++)
            if (d.GetInterface(i)!.InterfaceClass == UsbClass.Comm && (int)d.GetInterface(i)!.InterfaceSubclass == 2) return Chip.CdcAcm;
        return null;
    }

    public static (UsbDevice Device, Chip Chip)? Find(UsbManager usb)
    {
        foreach (var d in usb.DeviceList?.Values ?? [])
            if (Identify(d) is { } c) return (d, c);
        return null;
    }

    public static string Describe(UsbDevice d) => $"{d.ProductName ?? d.ManufacturerName ?? "USB device"} {d.VendorId:X4}:{d.ProductId:X4}";

    public static UsbSerialUart Open(UsbManager usb, UsbDevice d, Chip chip) => chip switch
    {
        Chip.Ftdi => new FtdiUart(usb, d),
        Chip.Ch34x => new Ch34xUart(usb, d),
        Chip.Cp210x => new Cp210xUart(usb, d),
        Chip.Pl2303 or Chip.Pl2303Hxn => new Pl2303Uart(usb, d),
        _ => new CdcAcmUart(usb, d),
    };
}
