namespace BmwMcp.Relay;

/// <summary>Splits the PC→adapter byte stream into frames, like the Deep OBD firmware (docs/deepobd-protocol.md §0, §3).</summary>
public sealed class FrameParser
{
    private readonly List<byte> _buf = [];
    private long _firstByteAt;
    public long DroppedFrames { get; private set; }

    /// <summary>Total frame length once enough header bytes are present, else null.</summary>
    public static int? FrameLength(IReadOnlyList<byte> b)
    {
        if (b.Count < 1) return null;
        if (b[0] == 0x00)
        {
            if (b.Count < 2) return null;
            switch (b[1])
            {
                case 0x00: return b.Count < 8 ? null : 8 + ((b[6] << 8) | b[7]) + 1;
                case 0x02: return b.Count < 10 ? null : 10 + ((b[8] << 8) | b[9]) + 1;
                case 0x01: return b.Count < 10 ? null : 10 + ((b[8] << 8) | b[9]) + 1;
                case 0x03: return b.Count < 13 ? null : 13 + ((b[11] << 8) | b[12]) + 1;
                default: return -1;
            }
        }
        if (b.Count >= 3 && b[0] == 0x81 && b[1] == 0x00 && b[2] == 0x00) return 5;
        // BMW-FAST framing (also used for F1 F1 internal commands)
        int len = b[0] & 0x3F;
        if (len != 0) return 3 + len + 1;
        if (b.Count < 4) return null;
        if (b[3] != 0) return 4 + b[3] + 1;
        if (b.Count < 6) return null;
        return 6 + ((b[4] << 8) | b[5]) + 1;
    }

    public static byte Sum(ReadOnlySpan<byte> data)
    {
        byte s = 0;
        foreach (var x in data) s += x;
        return s;
    }

    /// <summary>Feed received bytes; returns complete, checksum-valid frames.</summary>
    public List<byte[]> Feed(ReadOnlySpan<byte> data)
    {
        var now = Environment.TickCount64;
        if (_buf.Count > 0 && now - _firstByteAt > 1000) { _buf.Clear(); DroppedFrames++; }
        var frames = new List<byte[]>();
        foreach (var x in data)
        {
            if (_buf.Count == 0) _firstByteAt = now;
            _buf.Add(x);
            while (true)
            {
                var len = FrameLength(_buf);
                if (len is null) break;
                if (len < 0 || len > 1100) { _buf.Clear(); DroppedFrames++; break; }
                if (_buf.Count < len) break;
                var f = _buf.GetRange(0, len.Value).ToArray();
                _buf.RemoveRange(0, len.Value);
                if (Sum(f.AsSpan(0, f.Length - 1)) == f[^1]) frames.Add(f);
                else DroppedFrames++;
                if (_buf.Count == 0) break;
                _firstByteAt = now;
            }
        }
        return frames;
    }
}

/// <summary>
/// Groups ECU bytes into whole telegrams so each goes to the PC in one TCP write
/// (EdiabasLib on Windows reads a telegram's rest with a single socket read).
/// </summary>
public sealed class TelegramAssembler
{
    public enum Mode { Raw, Ds2, Kwp, KwpStar }

    private readonly List<byte> _buf = [];
    private long _lastByteAt;
    public Mode Current { get; }
    public int RawGapMs { get; init; } = 25;
    public int StuckMs { get; init; } = 300;

    public TelegramAssembler(Mode mode) => Current = mode;

    /// <summary>Guess the response format from the request and the line settings.</summary>
    public static Mode Detect(ReadOnlySpan<byte> request, UartParity parity)
    {
        if (request.Length >= 3 && request[1] == request.Length && parity != UartParity.None) return Mode.Ds2;
        if (request.Length >= 4 && (request[0] & 0xC0) == 0x80 && parity == UartParity.None) return Mode.Kwp;
        if (request.Length >= 5 && parity != UartParity.None && request[3] + 5 == request.Length) return Mode.KwpStar;
        return Mode.Raw;
    }

    private int? Expected()
    {
        var b = _buf;
        switch (Current)
        {
            case Mode.Ds2:
                if (b.Count < 2) return null;
                return b[1] >= 3 ? b[1] : -1;
            case Mode.Kwp:
                if (b.Count < 1) return null;
                if ((b[0] & 0xC0) != 0x80) return -1;
                int l = b[0] & 0x3F;
                if (l != 0) return 3 + l + 1;
                if (b.Count < 4) return null;
                if (b[3] != 0) return 4 + b[3] + 1;
                if (b.Count < 6) return null;
                return 6 + ((b[4] << 8) | b[5]) + 1;
            case Mode.KwpStar:
                if (b.Count < 4) return null;
                return b[3] + 5;
            default:
                return -1;
        }
    }

    public List<byte[]> Feed(ReadOnlySpan<byte> data)
    {
        _lastByteAt = Environment.TickCount64;
        var outp = new List<byte[]>();
        foreach (var x in data)
        {
            _buf.Add(x);
            var exp = Expected();
            if (exp is int e && e > 0 && _buf.Count >= e)
            {
                outp.Add(_buf.GetRange(0, e).ToArray());
                _buf.RemoveRange(0, e);
            }
        }
        return outp;
    }

    /// <summary>Flush a partial telegram after a gap (raw mode) or when it is clearly stuck.</summary>
    public byte[]? Tick()
    {
        if (_buf.Count == 0) return null;
        var gap = Environment.TickCount64 - _lastByteAt;
        var exp = Expected();
        bool raw = exp is < 0;
        if ((raw && gap >= RawGapMs) || gap >= StuckMs)
        {
            var f = _buf.ToArray();
            _buf.Clear();
            return f;
        }
        return null;
    }
}
