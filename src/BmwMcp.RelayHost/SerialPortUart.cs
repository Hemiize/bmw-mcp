using System.IO.Ports;
using BmwMcp.Relay;

namespace BmwMcp.RelayHost;

/// <summary>K+DCAN cable on a PC COM port (FTDI VCP driver). Set the FTDI latency timer to 1 ms in Device Manager for 5-baud modules.</summary>
public sealed class SerialPortUart : IUart
{
    private readonly SerialPort _port;

    public SerialPortUart(string portName)
    {
        _port = new SerialPort(portName, 9600, System.IO.Ports.Parity.Even, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            DtrEnable = false,
            RtsEnable = false,
            ReadBufferSize = 4096,
        };
        _port.Open();
    }

    public string Name => $"{_port.PortName} (serial)";
    public bool? Dsr => _port.DsrHolding;

    public void SetParameters(int baud, UartParity parity)
    {
        _port.BaudRate = baud;
        _port.Parity = parity switch
        {
            UartParity.Even => System.IO.Ports.Parity.Even,
            UartParity.Odd => System.IO.Ports.Parity.Odd,
            UartParity.Mark => System.IO.Ports.Parity.Mark,
            UartParity.Space => System.IO.Ports.Parity.Space,
            _ => System.IO.Ports.Parity.None,
        };
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        var a = data.ToArray();
        _port.Write(a, 0, a.Length);
    }

    public int Read(Span<byte> buffer, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (_port.BytesToRead == 0)
        {
            if (Environment.TickCount64 >= deadline) return 0;
            Thread.Sleep(1);
        }
        var tmp = new byte[Math.Min(buffer.Length, _port.BytesToRead)];
        int n = _port.Read(tmp, 0, tmp.Length);
        tmp.AsSpan(0, n).CopyTo(buffer);
        return n;
    }

    public void SetBreak(bool on) => _port.BreakState = on;
    public void PurgeRx() => _port.DiscardInBuffer();
    public void SetDtr(bool on) => _port.DtrEnable = on;
    public void Dispose() => _port.Dispose();
}
