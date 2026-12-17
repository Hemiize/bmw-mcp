using System.Collections.Concurrent;
using System.Diagnostics;

namespace BmwMcp.Relay.Sim;

/// <summary>
/// A fake K+DCAN cable plugged into a fake E39, at UART level: every written byte is looped back (like the
/// real single-wire K-line), ECUs answer DS2 (9600 8E1), KWP2000 BMW with fast init (10400 8N1) and one
/// 5-baud KWP2000 module. Wrong baud or parity garbles bytes like real hardware would. Data is invented.
/// </summary>
public sealed class SimE39Uart : IUart
{
    private readonly BlockingCollection<byte> _rx = new();
    private readonly List<byte> _req = [];
    private readonly object _lock = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int _baud = 9600;
    private UartParity _parity = UartParity.Even;
    private bool _break;
    private double _breakSince;
    private readonly List<(double At, bool Low)> _edges = [];
    private bool _kwpSessionFastInit;
    private bool _captureIsFastInit;
    private Timer? _fiveBaudTimer;
    private byte? _expectInvKb2;
    private double _invKb2Deadline;
    private int _fiveBaudAddr;

    public string Name => "simulated E39 (K+DCAN loop-back)";
    public bool? Dsr => true;
    public long FastInits { get; private set; }
    public long FiveBaudInits { get; private set; }
    public long W4Answered { get; private set; }

    /// <summary>DS2 modules: address → ident payload (after the A0 status byte).</summary>
    public Dictionary<byte, byte[]> Ds2Ecus { get; } = new()
    {
        [0x12] = Convert.FromHexString("37353139333038303131"),  // "7519308011"-ish part number bytes
        [0x80] = Convert.FromHexString("36393036383735"),
        [0xD0] = Convert.FromHexString("36393139373334"),
        [0x56] = Convert.FromHexString("36373536333032"),
    };
    /// <summary>KWP2000 BMW (fast init) modules by address.</summary>
    public HashSet<byte> KwpEcus { get; } = [0x32];
    /// <summary>5-baud module (KWP2000 key bytes E9 8F) answering at 10400.</summary>
    public byte FiveBaudEcu { get; set; } = 0x40;

    public void SetParameters(int baud, UartParity parity)
    {
        lock (_lock) { _baud = baud; _parity = parity; }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (_baud == 9600 && _parity == UartParity.Even) { Ds2BytesSent += data.Length; if (Dtr) Ds2BytesWithDtr += data.Length; }
        var copy = data.ToArray();
        lock (_lock)
        {
            foreach (var b in copy)
            {
                _rx.Add(b); // loop-back echo
                if (_expectInvKb2 is { } inv)
                {
                    _expectInvKb2 = null;
                    if (b == inv && _clock.Elapsed.TotalMilliseconds <= _invKb2Deadline)
                    {
                        W4Answered++;
                        Respond([(byte)~_fiveBaudAddr], 30, 10400, UartParity.None);
                    }
                    continue;
                }
                _req.Add(b);
            }
            TryHandleRequest();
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

    public void SetBreak(bool on)
    {
        lock (_lock)
        {
            var now = _clock.Elapsed.TotalMilliseconds;
            if (on == _break) return;
            if (!on)
            {
                var low = now - _breakSince;
                if (low is > 20 and < 35) { FastInits++; _kwpSessionFastInit = true; _req.Clear(); }
                if (_edges.Count == 1 && low < 50) _captureIsFastInit = true;
            }
            else _breakSince = now;
            _break = on;
            if (on && (_edges.Count == 0 || _captureIsFastInit))
            {
                _edges.Clear();
                _captureIsFastInit = false;
            }
            if (on && _edges.Count == 0)
            {
                // First falling edge: maybe a 5-baud address (10 bits x 200 ms). Decode once it must be over.
                var start = now;
                _fiveBaudTimer?.Dispose();
                _fiveBaudTimer = new Timer(_ => DecodeFiveBaud(start), null, 2100, Timeout.Infinite);
            }
            _edges.Add((now, on));
        }
    }

    private void DecodeFiveBaud(double start)
    {
        lock (_lock)
        {
            bool LevelLowAt(double t)
            {
                bool low = false;
                foreach (var e in _edges) { if (e.At <= t) low = e.Low; else break; }
                return low;
            }
            if (_edges.Count == 0 || !LevelLowAt(start + 100)) { _edges.Clear(); return; } // no start bit → it was a fast init
            int addr = 0;
            for (int i = 0; i < 8; i++)
                if (!LevelLowAt(start + 200 * (i + 1) + 100)) addr |= 1 << i;
            bool stopHigh = !LevelLowAt(start + 1900);
            _edges.Clear();
            if (!stopHigh || addr != FiveBaudEcu) return;
            FiveBaudInits++;
            _fiveBaudAddr = addr;
            // W1 ~60 ms: sync 0x55 at 10400, then W2/W3 key bytes E9 8F.
            Respond([0x55], 60, 10400, UartParity.None);
            var kbAt = 60 + 20;
            Task.Delay(kbAt + 15).ContinueWith(_ =>
            {
                lock (_lock)
                {
                    _rx.Add(0xE9);
                    _rx.Add(0x8F);
                    _expectInvKb2 = 0x70; // ~0x8F
                    _invKb2Deadline = _clock.Elapsed.TotalMilliseconds + 50;
                }
            });
        }
    }

    public bool Dtr { get; private set; }
    /// <summary>DS2 (9600 8E1) bytes the tester sent while DTR was high; EdiabasLib never does that with a K+DCAN cable.</summary>
    public long Ds2BytesWithDtr { get; private set; }
    public long Ds2BytesSent { get; private set; }
    public void SetDtr(bool on) => Dtr = on;

    public void PurgeRx()
    {
        while (_rx.TryTake(out _)) { }
    }

    private void TryHandleRequest()
    {
        var r = _req;
        if (r.Count < 3) return;
        // DS2: [addr][len][data..][xor], 9600 8E1
        if (r[1] == r.Count && _baud == 9600 && _parity == UartParity.Even)
        {
            var t = r.ToArray();
            _req.Clear();
            if (Xor(t.AsSpan(0, t.Length - 1)) != t[^1]) return;
            if (!Ds2Ecus.TryGetValue(t[0], out var ident)) return; // not fitted: silence
            byte[] data = t.Length >= 4 && t[2] == 0x00 ? [0xA0, .. ident] : [0xA0];
            var resp = new byte[2 + data.Length + 1];
            resp[0] = t[0];
            resp[1] = (byte)resp.Length;
            data.CopyTo(resp, 2);
            resp[^1] = Xor(resp.AsSpan(0, resp.Length - 1));
            Respond(resp, 20, 9600, UartParity.Even);
            return;
        }
        // KWP2000 BMW: [80|len][target][source][data..][sum], 10400 8N1, after fast init
        if ((r[0] & 0xC0) == 0x80 && (r[0] & 0x3F) is int len and > 0 && r.Count == 3 + len + 1)
        {
            var t = r.ToArray();
            _req.Clear();
            if (_baud != 10400 || _parity != UartParity.None) return;
            if (Sum(t.AsSpan(0, t.Length - 1)) != t[^1] || !KwpEcus.Contains(t[1]) || !_kwpSessionFastInit) return;
            byte sid = t[3];
            if (sid == 0x81) Respond(Kwp(t[1], 0xC1, 0xEF, 0x8F), 25, 10400, UartParity.None);
            else if (sid == 0x1A)
            {
                Respond(Kwp(t[1], 0x7F, 0x1A, 0x78), 25, 10400, UartParity.None);       // response pending
                Respond(Kwp(t[1], 0x5A, t[4], 0x01, 0x02), 180, 10400, UartParity.None); // then the answer
            }
            else Respond(Kwp(t[1], 0x7F, sid, 0x11), 25, 10400, UartParity.None);
            return;
        }
        if (r.Count > 64) _req.Clear();
    }

    private static byte[] Kwp(byte ecu, params byte[] data)
    {
        var t = new byte[3 + data.Length + 1];
        t[0] = (byte)(0x80 | data.Length);
        t[1] = 0xF1;
        t[2] = ecu;
        data.CopyTo(t, 3);
        t[^1] = Sum(t.AsSpan(0, t.Length - 1));
        return t;
    }

    /// <summary>Queue ECU bytes after <paramref name="delayMs"/>. Wrong reader baud/parity garbles them.</summary>
    private void Respond(byte[] bytes, int delayMs, int ecuBaud, UartParity ecuParity)
    {
        Task.Delay(delayMs).ContinueWith(_ =>
        {
            lock (_lock)
            {
                bool mismatch = _baud != ecuBaud || _parity != ecuParity;
                foreach (var b in bytes)
                {
                    if (!mismatch) _rx.Add(b);
                    else if (b == 0x55 && ecuBaud == 10400 && _baud == 9600) _rx.Add(0xD5); // classic sync misread
                    else _rx.Add((byte)(b ^ 0x5A)); // garbage
                }
            }
        });
    }

    private static byte Xor(ReadOnlySpan<byte> d) { byte x = 0; foreach (var b in d) x ^= b; return x; }
    private static byte Sum(ReadOnlySpan<byte> d) { byte x = 0; foreach (var b in d) x += b; return x; }

    public void Dispose() { _fiveBaudTimer?.Dispose(); _rx.Dispose(); }
}
