using Android.Hardware.Usb;
using BmwMcp.Relay;

namespace BmwMcp.RelayApp;

/// <summary>
/// FTDI FT232R / FT230X (genuine and clone K+DCAN cables). Vendor requests follow libftdi / Linux ftdi_sio.
/// Every bulk-IN packet starts with two status bytes (modem status, line status) that are stripped here.
/// </summary>
public sealed class FtdiUart : UsbSerialUart
{
    private const int SioReset = 0, SioModemCtrl = 1, SioFlowCtrl = 2, SioBaud = 3, SioData = 4, SioLatency = 9;
    private const int Index = 1;     // interface A
    private int _dataValue;          // SIO_SET_DATA value without the break bit
    private volatile byte _modemStatus;

    public FtdiUart(UsbManager manager, UsbDevice device) : base(manager, device, "FTDI")
    {
        Setup(() =>
        {
            Claim(device.GetInterface(0)!);
            Ftdi(SioReset, 0);                 // reset
            Ftdi(SioReset, 1);                 // purge TX (value 1 is the TX FIFO despite old libftdi naming)
            Ftdi(SioReset, 2);                 // purge RX
            Ftdi(SioFlowCtrl, 0);              // no flow control
            Ftdi(SioLatency, 1);               // 1 ms latency: needed for the 5-baud W4 key-byte reply
            SetDtr(false);
            Ftdi(SioModemCtrl, 0x0200);        // RTS low
            SetParameters(9600, UartParity.Even);
            StartReader();
        });
    }

    public override bool? Dsr => (_modemStatus & 0x20) != 0;

    private void Ftdi(int request, int value, int index = Index) => Control(ReqVendorOut, request, value, index);

    public override void SetParameters(int baud, UartParity parity)
    {
        var (value, index) = FtdiProtocol.BaudDivisor(baud);
        Ftdi(SioBaud, value, index);
        _dataValue = FtdiProtocol.DataValue(parity);
        Ftdi(SioData, _dataValue);
    }

    public override void SetBreak(bool on) => Ftdi(SioData, _dataValue | (on ? 0x4000 : 0)); // bit 14 = break
    public override void SetDtr(bool on) => Ftdi(SioModemCtrl, 0x0100 | (on ? 1 : 0));
    protected override void PurgeChipRx() => Ftdi(SioReset, 2); // RX FIFO (libftdi >= 1.5 SIO_TCIFLUSH, usb-serial-for-android)

    protected override void OnPacket(byte[] buf, int n)
    {
        // Each USB packet (64 bytes on full-speed chips) starts with 2 status bytes.
        for (int o = 0; o + 2 <= n; o += 64)
        {
            _modemStatus = buf[o];
            if ((buf[o + 1] & 0x02) != 0) Overruns++; // line status: overrun
            int end = Math.Min(n, o + 64);
            for (int k = o + 2; k < end; k++) Enqueue(buf[k]);
        }
    }
}

/// <summary>WCH CH340 / CH341 (cheap clone cables). Register writes follow Linux ch341 / usb-serial-for-android.</summary>
public sealed class Ch34xUart : UsbSerialUart
{
    private const int LcrEnableRx = 0x80, LcrEnableTx = 0x40, LcrParEven = 0x10, LcrEnablePar = 0x08, LcrCs8 = 0x03;
    private bool _dtr;

    public Ch34xUart(UsbManager manager, UsbDevice device) : base(manager, device, "CH340")
    {
        Setup(() =>
        {
            Claim(device.GetInterface(0)!);
            ControlIn(ReqVendorIn, 0x5F, 0, 0, 2);                         // read version
            Control(ReqVendorOut, 0xA1, 0, 0);                              // serial init
            SetBaud(9600);
            Control(ReqVendorOut, 0x9A, 0x2518, LcrEnableRx | LcrEnableTx | LcrCs8);
            Control(ReqVendorOut, 0xA1, 0x501F, 0xD90A);
            Control(ReqVendorOut, 0x9A, 0x2727, 0x0000);                // no hardware flow control
            SetParameters(9600, UartParity.Even);
            WriteLines();
            StartReader();
        });
    }

    private void SetBaud(int baud)
    {
        long factor = 1532620800L / baud;
        int divisor = 3;
        while (factor > 0xFFF0 && divisor > 0) { factor >>= 3; divisor--; }
        if (factor > 0xFFF0) throw new IOException($"CH340 cannot do {baud} baud");
        factor = 0x10000 - factor;
        divisor |= 0x80; // otherwise the CH341A waits for a full buffer before sending
        Control(ReqVendorOut, 0x9A, 0x1312, (int)((factor & 0xFF00) | (uint)divisor));
        Control(ReqVendorOut, 0x9A, 0x0F2C, (int)(factor & 0xFF));
    }

    public override void SetParameters(int baud, UartParity parity)
    {
        SetBaud(baud);
        int lcr = LcrEnableRx | LcrEnableTx | LcrCs8 | parity switch
        {
            UartParity.Even => LcrEnablePar | LcrParEven,
            UartParity.Odd => LcrEnablePar,
            UartParity.Mark => LcrEnablePar | 0x20,
            UartParity.Space => LcrEnablePar | 0x30,
            _ => 0,
        };
        Control(ReqVendorOut, 0x9A, 0x2518, lcr);
    }

    public override void SetBreak(bool on)
    {
        var r = ControlIn(ReqVendorIn, 0x95, 0x1805, 0, 2);
        if (on) { r[0] &= 0xFE; r[1] &= 0xBF; } else { r[0] |= 0x01; r[1] |= 0x40; }
        Control(ReqVendorOut, 0x9A, 0x1805, (r[1] << 8) | r[0]);
    }

    public override void SetDtr(bool on) { _dtr = on; WriteLines(); }
    private void WriteLines() => Control(ReqVendorOut, 0xA4, ~(_dtr ? 0x20 : 0) & 0xFFFF, 0); // RTS stays low
}

/// <summary>Silicon Labs CP210x. Requests follow Linux cp210x (AN571).</summary>
public sealed class Cp210xUart : UsbSerialUart
{
    private const int IfcEnable = 0x00, SetLineCtl = 0x03, SetBreakReq = 0x05, SetMhs = 0x07, Purge = 0x12, SetBaudRate = 0x1E;
    private int _iface;

    public Cp210xUart(UsbManager manager, UsbDevice device) : base(manager, device, "CP210x")
    {
        Setup(() =>
        {
            var i = device.GetInterface(0)!;
            _iface = i.Id;
            Claim(i);
            Req(IfcEnable, 1);
            Req(SetMhs, 0x0300);                 // DTR and RTS low (mask bits 8+9 set, values 0)
            Req(0x13, 0, new byte[16]);          // SET_FLOW: no flow control
            SetParameters(9600, UartParity.Even);
            StartReader();
        });
    }

    private void Req(int request, int value, byte[]? data = null) => Control(ReqVendorOutIface, request, value, _iface, data);

    public override void SetParameters(int baud, UartParity parity)
    {
        Req(SetBaudRate, 0, BitConverter.GetBytes(baud));
        int p = parity switch { UartParity.Odd => 1, UartParity.Even => 2, UartParity.Mark => 3, UartParity.Space => 4, _ => 0 };
        Req(SetLineCtl, 0x0800 | (p << 4));  // 8 data bits, parity, 1 stop bit
    }

    public override void SetBreak(bool on) => Req(SetBreakReq, on ? 1 : 0);
    public override void SetDtr(bool on) => Req(SetMhs, 0x0100 | (on ? 1 : 0));
    protected override void PurgeChipRx() => Req(Purge, 0x000A);
    public override void Dispose()
    {
        try { Req(IfcEnable, 0); } catch { }
        base.Dispose();
    }
}

/// <summary>Prolific PL2303 (legacy/01, HX, TA/TB, HXN/G). Follows usb-serial-for-android ProlificSerialDriver and Linux pl2303.</summary>
public sealed class Pl2303Uart : UsbSerialUart
{
    private enum Kind { Type01, T, Hx, Hxn }
    private static readonly int[] StandardBaud = [75, 150, 300, 600, 1200, 1800, 2400, 3600, 4800, 7200, 9600, 14400, 19200, 28800, 38400,
        57600, 115200, 230400, 460800, 614400, 921600, 1228800, 2457600, 3000000, 6000000];
    private Kind _kind;
    private bool _dtr;

    public Pl2303Uart(UsbManager manager, UsbDevice device) : base(manager, device, "PL2303")
    {
        Setup(() =>
        {
            Claim(device.GetInterface(0)!);
            var d = Conn.GetRawDescriptors();
            if (d is null || d.Length < 14) throw new IOException("PL2303: no device descriptor");
            int usbVersion = (d[3] << 8) | d[2], deviceVersion = (d[13] << 8) | d[12];
            _kind = device.DeviceClass == UsbClass.Comm || d[7] != 64 ? Kind.Type01
                : usbVersion == 0x200 ? ((deviceVersion == 0x300 || deviceVersion == 0x500) && HxStatusOk() ? Kind.T : Kind.Hxn)
                : Kind.Hx;
            if (_kind != Kind.Hxn)
            {
                VIn(0x8484); VOut(0x0404, 0); VIn(0x8484); VIn(0x8383); VIn(0x8484);
                VOut(0x0404, 1); VIn(0x8484); VIn(0x8383);
                VOut(0, 1); VOut(1, 0); VOut(2, _kind == Kind.Type01 ? 0x24 : 0x44);
            }
            Purge(true, true);
            if (_kind == Kind.Hxn) VOut(0x0A, 0xFF); else VOut(0, 0);   // no flow control
            SetParameters(9600, UartParity.Even);
            WriteLines();
            StartReader();
        });
    }

    private bool HxStatusOk()
    {
        try { ControlIn(ReqVendorIn, 0x01, 0x8080, 0, 1); return true; } catch (IOException) { return false; }
    }

    private void VIn(int value) => ControlIn(ReqVendorIn, _kind == Kind.Hxn ? 0x81 : 0x01, value, 0, 1);
    private void VOut(int value, int index) => Control(ReqVendorOut, _kind == Kind.Hxn ? 0x80 : 0x01, value, index);

    private void Purge(bool rx, bool tx)
    {
        if (_kind == Kind.Hxn) { int idx = (tx ? 1 : 0) | (rx ? 2 : 0); if (idx != 0) VOut(0x07, idx); return; }
        if (tx) VOut(0x08, 0);
        if (rx) VOut(0x09, 0);
    }

    private uint BaudValue(int baud)
    {
        if (_kind == Kind.Hxn || Array.IndexOf(StandardBaud, baud) >= 0) return (uint)baud;
        // Non-standard rates (10400 for KWP2000) need the divisor encoding.
        int mantissa = 384_000_000 / baud, exponent = 0;
        if (_kind == Kind.T)
        {
            while (mantissa >= 2048) { mantissa >>= 1; exponent++; }
            return 0x80000000u | (uint)(mantissa + ((exponent & ~1) << 12) + ((exponent & 1) << 16));
        }
        while (mantissa >= 512) { mantissa >>= 2; exponent++; }
        return 0x80000000u | (uint)(mantissa + (exponent << 9));
    }

    public override void SetParameters(int baud, UartParity parity)
    {
        var lc = new byte[7];
        BitConverter.GetBytes(BaudValue(baud)).CopyTo(lc, 0);
        lc[4] = 0;                                   // 1 stop bit
        lc[5] = (byte)(parity switch { UartParity.Odd => 1, UartParity.Even => 2, UartParity.Mark => 3, UartParity.Space => 4, _ => 0 });
        lc[6] = 8;
        Control(ReqClassOut, 0x20, 0, 0, lc);        // SET_LINE_CODING
        Purge(true, true);
    }

    public override void SetBreak(bool on) => Control(ReqClassOut, 0x23, on ? 0xFFFF : 0, 0);
    public override void SetDtr(bool on) { _dtr = on; WriteLines(); }
    private void WriteLines() => Control(ReqClassOut, 0x22, _dtr ? 1 : 0, 0);
    protected override void PurgeChipRx() => Purge(true, false);
}

/// <summary>Standard USB CDC-ACM serial (CH9102, CH343 and other clones that use the class driver).</summary>
public sealed class CdcAcmUart : UsbSerialUart
{
    private int _ctrl;
    private bool _dtr;

    public CdcAcmUart(UsbManager manager, UsbDevice device) : base(manager, device, "CDC-ACM")
    {
        Setup(() =>
        {
            UsbInterface? comm = null, data = null;
            for (int k = 0; k < device.InterfaceCount; k++)
            {
                var i = device.GetInterface(k)!;
                if (i.InterfaceClass == UsbClass.Comm && (int)i.InterfaceSubclass == 2) comm ??= i; // ACM, not ECM/NCM networking
                else if (i.InterfaceClass == UsbClass.CdcData) data ??= i;
            }
            if (comm is null || data is null) throw new IOException("CDC-ACM interfaces not found");
            _ctrl = comm.Id;
            Claim(data, comm);
            SetParameters(9600, UartParity.Even);
            WriteLines();
            StartReader();
        });
    }

    public override void SetParameters(int baud, UartParity parity)
    {
        var lc = new byte[7];
        BitConverter.GetBytes(baud).CopyTo(lc, 0);
        lc[5] = (byte)(parity switch { UartParity.Odd => 1, UartParity.Even => 2, UartParity.Mark => 3, UartParity.Space => 4, _ => 0 });
        lc[6] = 8;
        Control(ReqClassOut, 0x20, 0, _ctrl, lc);    // SET_LINE_CODING
    }

    public override void SetBreak(bool on) => Control(ReqClassOut, 0x23, on ? 0xFFFF : 0, _ctrl);
    public override void SetDtr(bool on) { _dtr = on; WriteLines(); }
    private void WriteLines() => Control(ReqClassOut, 0x22, _dtr ? 1 : 0, _ctrl);
}
