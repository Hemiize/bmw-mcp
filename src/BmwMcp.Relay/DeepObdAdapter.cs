using System.Threading.Channels;

namespace BmwMcp.Relay;

public sealed class AdapterOptions
{
    /// <summary>Reported adapter type / firmware version. 0x0010 / 0x000F unlock every K-line feature in EdiabasLib.</summary>
    public ushort AdapterType { get; init; } = 0x0010;
    public ushort AdapterVersion { get; init; } = 0x000F;
    public byte[] Serial { get; init; } = "BMWRELAY"u8.ToArray();
    /// <summary>Battery voltage reported to EdiabasLib in 0.1 V. The cable cannot measure it; the server reads real voltage from an ECU.</summary>
    public Func<byte> VoltageTenths { get; init; } = () => 120;
    public Action<string>? Log { get; init; }
    /// <summary>Log every frame in both directions.</summary>
    public bool Verbose { get; set; }
}

public sealed class AdapterStats
{
    public long Telegrams, Pulses, InternalCommands, UnsupportedFrames, ResponsesForwarded, AutoBaudFailures;
    public DateTimeOffset? LastTelegramAt;
}

/// <summary>
/// Software Deep OBD adapter for one TCP connection: speaks the adapter protocol to EdiabasLib and drives the
/// K-line locally, so every timing-critical step (echo, fast init, 5-baud, W4 key-byte reply) happens on this side
/// of the network. See docs/deepobd-protocol.md.
/// </summary>
public sealed class DeepObdAdapter(Stream pc, KLine line, AdapterOptions? options = null, AdapterStats? stats = null)
{
    private const byte F_PARITY_MASK = 0x07, F_USE_LLINE = 0x08, F_SEND_PULSE = 0x10, F_NO_ECHO = 0x20, F_FAST_INIT = 0x40, F_USE_KLINE = 0x80;
    private readonly AdapterOptions _opt = options ?? new AdapterOptions();
    // Not SingleReader: the single-reader variant cannot report Count, which Forward() needs.
    private readonly Channel<byte[]> _frames = Channel.CreateUnbounded<byte[]>();
    private readonly object _writeLock = new();
    private byte _canMode;
    private byte _escapeMode;
    public AdapterStats Stats { get; } = stats ?? new AdapterStats();

    public async Task RunAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reader = Task.Run(() => ReadPcAsync(cts.Token), cts.Token);
        var worker = Task.Factory.StartNew(() => Work(cts.Token), cts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await Task.WhenAny(reader, worker);
        cts.Cancel();
        _frames.Writer.TryComplete();
        try { await Task.WhenAll(reader, worker); } catch (OperationCanceledException) { } catch (IOException) { }
    }

    private async Task ReadPcAsync(CancellationToken ct)
    {
        var parser = new FrameParser();
        var buf = new byte[2048];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = await pc.ReadAsync(buf, ct);
                if (n == 0) break;
                foreach (var f in parser.Feed(buf.AsSpan(0, n))) await _frames.Writer.WriteAsync(f, ct);
            }
        }
        finally { _frames.Writer.TryComplete(); }
    }

    private void Work(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            byte[] f;
            try
            {
                if (!_frames.Reader.WaitToReadAsync(ct).AsTask().GetAwaiter().GetResult()) return;
                if (!_frames.Reader.TryRead(out f!)) continue;
            }
            catch (OperationCanceledException) { return; }
            catch (ChannelClosedException) { return; }
            try { Handle(f, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException and not IOException)
            {
                // One bad telegram must not kill the session; EdiabasLib will time out and retry.
                _opt.Log?.Invoke($"error handling {Convert.ToHexString(f)}: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private void ToPc(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return;
        if (_opt.Verbose) _opt.Log?.Invoke($"<PC {Convert.ToHexString(data)}");
        lock (_writeLock)
        {
            pc.Write(data);
            pc.Flush();
        }
    }

    private void Handle(byte[] f, CancellationToken ct)
    {
        if (_opt.Verbose) _opt.Log?.Invoke($"PC> {Convert.ToHexString(f)}");
        if (f[0] != 0x00 && f.Length >= 5 && f[1] == 0xF1 && f[2] == 0xF1)
        {
            Stats.InternalCommands++;
            HandleInternal(f);
            return;
        }
        if (f.Length == 5 && f[0] == 0x81 && f[1] == 0 && f[2] == 0)
        {
            var reply = new byte[] { 0x81, 0x00, 0x00, (byte)~_canMode, 0 };
            reply[4] = FrameParser.Sum(reply.AsSpan(0, 4));
            ToPc([.. f, .. reply]);
            return;
        }
        if (f[0] == 0x00 && (f[1] == 0x00 || f[1] == 0x02))
        {
            HandleKLine(f, ct);
            return;
        }
        if (f[0] == 0x00)
        {
            // CAN telegrams (VAG TP2.0/ISO-TP): not on an E39. Ignore; EdiabasLib times out.
            Stats.UnsupportedFrames++;
            return;
        }
        // Plain BMW-FAST at 115200 (D-CAN or 115200 K-line): echo it so EdiabasLib does not loop reconnecting, send nothing more.
        Stats.UnsupportedFrames++;
        _opt.Log?.Invoke($"BMW-FAST 115200 frame not supported on E39 K-line relay: {Convert.ToHexString(f)}");
        ToPc(f);
    }

    private void HandleInternal(byte[] f)
    {
        byte cmd = f[3];
        byte[]? reply = (cmd & 0x7F) switch
        {
            0x02 => Reply(cmd, (cmd & 0x80) == 0 && f.Length >= 6 ? (_canMode = f[4]) : _canMode),
            0x06 => EscapeReply(f, cmd),
            0x7D => Reply(cmd, (byte)(_opt.AdapterType >> 8), (byte)_opt.AdapterType, (byte)(_opt.AdapterVersion >> 8), (byte)_opt.AdapterVersion),
            0x7B => Reply(cmd, _opt.Serial.Concat(new byte[8]).Take(8).ToArray()),
            0x7C => Reply(cmd, _opt.VoltageTenths()),
            0x7E => Reply(cmd, 0x81),             // ignition on (bit 7 = valid mark)
            0x7A => Reply(cmd, 0x00, 0x00),       // K-line, clamp status not available
            _ => null,                              // unknown: echo only
        };
        if (cmd == 0xFF && f.Length >= 5 && f[4] == 0xFF) reply = null; // reset: no reply
        ToPc(reply is null ? f : [.. f, .. reply]);
    }

    private byte[] EscapeReply(byte[] f, byte cmd)
    {
        // 84 F1 F1 06 (mode^55) (code^55) (mask^55) cs. Escaping is never needed on TCP; report mode 0.
        if ((f[3] & 0x80) == 0 && f.Length >= 8)
        {
            byte mode = (byte)(f[4] ^ 0x55);
            if (f[4] == 0 || f[5] == 0 || f[6] == 0) mode = 0;
            _escapeMode = 0; // we accept the request but stay 8-bit clean
            _ = mode;
        }
        return Reply(cmd, (byte)(_escapeMode ^ 0x55), 0xFF ^ 0x55, 0x80 ^ 0x55);
    }

    private static byte[] Reply(byte cmd, params byte[] data)
    {
        var r = new byte[3 + 1 + data.Length + 1];
        r[0] = (byte)(0x80 | (1 + data.Length));
        r[1] = 0xF1;
        r[2] = 0xF1;
        r[3] = cmd;
        data.CopyTo(r, 4);
        r[^1] = FrameParser.Sum(r.AsSpan(0, r.Length - 1));
        return r;
    }

    private void HandleKLine(byte[] f, CancellationToken ct)
    {
        int baudField, flags1, flags2 = 0, interbyte, payloadOffset, payloadLen;
        if (f[1] == 0x02)
        {
            baudField = (f[2] << 8) | f[3];
            flags1 = f[4];
            flags2 = f[5];
            interbyte = f[6];
            payloadLen = (f[8] << 8) | f[9];
            payloadOffset = 10;
        }
        else
        {
            baudField = (f[2] << 8) | f[3];
            flags1 = f[4];
            interbyte = f[5];
            payloadLen = (f[6] << 8) | f[7];
            payloadOffset = 8;
        }
        var payload = f.AsSpan(payloadOffset, payloadLen).ToArray();
        var parity = (UartParity)Math.Min(flags1 & F_PARITY_MASK, 4);
        bool auto = baudField == 1;
        int baud = baudField * 2;

        if (baudField == 0)
        {
            Stats.UnsupportedFrames++;
            _opt.Log?.Invoke("115200 BMW-FAST K-line telegram not supported (no E39 module uses it)");
            return;
        }

        if ((flags1 & F_SEND_PULSE) != 0)
        {
            Stats.Pulses++;
            HandlePulse(payload, auto, baud, parity, flags2, ct);
            return;
        }

        Stats.Telegrams++;
        Stats.LastTelegramAt = DateTimeOffset.Now;
        if (!auto) line.Configure(baud, parity);
        if ((flags1 & F_NO_ECHO) == 0) ToPc(payload);
        bool kLine = (flags1 & F_USE_LLINE) == 0 || (flags1 & F_USE_KLINE) != 0;
        line.Send(payload, interbyte, (flags1 & F_FAST_INIT) != 0, kLine);
        Forward(new TelegramAssembler(TelegramAssembler.Detect(payload, line.Parity)), ct);
    }

    private void HandlePulse(byte[] p, bool auto, int baud, UartParity parity, int flags2, CancellationToken ct)
    {
        if (p.Length < 3) return;
        int width = p[0], nbits = p[1], nbytes = (nbits + 7) / 8;
        if (p.Length < 2 + nbytes + 1) return;
        int autoDelay = p[2 + nbytes];
        if (nbits == 0)
        {
            // Settings update: apply UART parameters and keep receiving.
            if (!auto) line.Configure(baud, parity);
            Forward(new TelegramAssembler(TelegramAssembler.Mode.Raw), ct);
            return;
        }
        if (!auto) line.Configure(baud, parity);
        else line.Configure(9600, UartParity.None);
        line.SendPulse(p.AsSpan(2, nbytes), nbits, width, ct);
        if (!auto)
        {
            Forward(new TelegramAssembler(TelegramAssembler.Mode.Raw), ct);
            return;
        }
        AutoBaud(autoDelay, ct);
    }

    /// <summary>After a 5-baud address: detect the ECU baud from its 0x55 sync byte, report it, forward key bytes, answer ~KB2 locally (W4).</summary>
    private void AutoBaud(int autoDelayMs, CancellationToken ct)
    {
        var one = new byte[1];
        if (!ReadExact(one, 2000, ct))
        {
            Stats.AutoBaudFailures++;
            return;
        }
        int detected = one[0] == 0x55 ? 9600 : (one[0] & 0x87) == 0x85 ? 10400 : 0;
        int half = detected / 2;
        ToPc([(byte)(half >> 8), (byte)half]);
        if (detected == 0) { Stats.AutoBaudFailures++; return; }
        line.Configure(detected, UartParity.None);
        var kb = new byte[2];
        if (!ReadExact(kb, 500, ct)) { Stats.AutoBaudFailures++; return; }
        if (autoDelayMs > 0)
        {
            PreciseDelay.Wait(autoDelayMs);
            line.Send([(byte)~kb[1]], 0, false);
        }
        ToPc(kb);
        Forward(new TelegramAssembler(TelegramAssembler.Mode.Raw), ct);
    }

    private bool ReadExact(byte[] buf, int timeoutMs, CancellationToken ct)
    {
        int got = 0;
        var deadline = Environment.TickCount64 + timeoutMs;
        while (got < buf.Length && Environment.TickCount64 < deadline && !ct.IsCancellationRequested)
            got += line.Read(buf.AsSpan(got), (int)Math.Max(1, Math.Min(20, deadline - Environment.TickCount64)));
        return got == buf.Length;
    }

    /// <summary>Forward ECU bytes, one telegram per TCP write, until the PC sends its next frame (like the firmware) or 60 s pass.</summary>
    private void Forward(TelegramAssembler asm, CancellationToken ct)
    {
        var buf = new byte[512];
        var idleSince = Environment.TickCount64;
        while (!ct.IsCancellationRequested)
        {
            if (_frames.Reader.Count > 0) break;
            int n = line.Read(buf, 5);
            if (n > 0)
            {
                idleSince = Environment.TickCount64;
                foreach (var t in asm.Feed(buf.AsSpan(0, n))) { ToPc(t); Stats.ResponsesForwarded++; }
            }
            else
            {
                if (asm.Tick() is { } partial) { ToPc(partial); Stats.ResponsesForwarded++; }
                if (Environment.TickCount64 - idleSince > 60_000) break;
            }
        }
        // A partial telegram left when the PC's next frame arrives: the PC has moved on and would read it as the start
        // of the next answer, so drop it.
        if (asm.Tick() is { } rest) _opt.Log?.Invoke($"dropped {rest.Length} late byte(s): {Convert.ToHexString(rest)}");
    }
}
