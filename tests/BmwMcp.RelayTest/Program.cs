using System.Net;
using System.Net.Sockets;
using BmwMcp.Relay;
using BmwMcp.Relay.Sim;
using EdiabasLib;

// Chain test: EdiabasLib (DEEPOBDWIFI) -> TCP -> DeepObdAdapter -> KLine -> simulated E39 UART.
int passed = 0, failed = 0;
void Check(bool ok, string what) { if (ok) passed++; else failed++; Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}"); }
string Hex(ReadOnlySpan<byte> b) => Convert.ToHexString(b);

// --remote <ip>:<port>: test a relay running elsewhere (the phone app in "simulated car" mode) over the real network.
var remoteIdx = Array.IndexOf(args, "--remote");
if (remoteIdx >= 0)
{
    System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
    var target = args[remoteIdx + 1];
    Console.WriteLine($"== EdiabasLib DEEPOBDWIFI client -> {target} (phone relay, simulated E39)");
    bool Tx(EdInterfaceObd o, byte[] req, out byte[]? resp)
    {
        try { var r = o.TransmitData(req, out var a); resp = a; return r; }
        catch (EdiabasNet.EdiabasNetException ex) { resp = null; Console.WriteLine($"    ediabas: {ex.ErrorCode}"); return false; }
    }
    using var red = new EdiabasNet();
    var robd = new EdInterfaceObd { ComPort = $"DEEPOBDWIFI:{target}" };
    red.EdInterfaceClass = robd;
    var sw0 = System.Diagnostics.Stopwatch.StartNew();
    Check(robd.InterfaceConnect(), $"connect + adapter handshake over Wi-Fi ({sw0.ElapsedMilliseconds} ms)");
    robd.CommParameter = [0x0006, 9600, 0, 0, 0, 500, 20, 100, 0];
    Check(Tx(robd, [0x12, 0x04, 0x00], out var a1) && a1?[0] == 0x12 && a1[2] == 0xA0, $"DS2 ident DME -> {(a1 is null ? "null" : Hex(a1))}");
    Check(Tx(robd, [0x80, 0x04, 0x00], out var a2) && a2?[0] == 0x80, $"DS2 ident IKE -> {(a2 is null ? "null" : Hex(a2))}");
    Check(!Tx(robd, [0x44, 0x04, 0x00], out _), "module not fitted -> no response");
    Check(Tx(robd, [0x56, 0x04, 0x00], out var a3) && a3?[0] == 0x56, "next telegram after a timeout works");
    var times = new List<long>();
    int ok = 0;
    for (int i = 0; i < 100; i++)
    {
        var t0 = System.Diagnostics.Stopwatch.StartNew();
        if (Tx(robd, [0x12, 0x04, 0x00], out _)) ok++;
        times.Add(t0.ElapsedMilliseconds);
    }
    times.Sort();
    Check(ok == 100, $"100 DS2 telegrams over Wi-Fi: {ok}/100 ok, median {times[50]} ms, 95th {times[95]} ms, max {times[^1]} ms");
    robd.InterfaceDisconnect();
    Console.WriteLine($"\n{passed} passed, {failed} failed");
    return failed == 0 ? 0 : 1;
}

const int Port = 35123;
var sim = new SimE39Uart();
var line = new KLine(sim);
using var cts = new CancellationTokenSource();
var opts = new AdapterOptions { Serial = "EMUL0001"u8.ToArray(), VoltageTenths = () => 124, Log = m => Console.WriteLine("    relay: " + m) };
var server = new RelayServer(line, new IPEndPoint(IPAddress.Loopback, Port), opts);
var serverTask = server.RunAsync(cts.Token);
await Task.Delay(200);

static byte[] Frame(byte[] head, byte[] payload)
{
    var f = new byte[head.Length + payload.Length + 1];
    head.CopyTo(f, 0);
    payload.CopyTo(f, head.Length);
    f[^1] = FrameParser.Sum(f.AsSpan(0, f.Length - 1));
    return f;
}
static byte[] KFrame(int baud, byte flags1, byte flags2, byte interbyte, byte[] payload) =>
    Frame([0x00, 0x02, (byte)((baud / 2) >> 8), (byte)(baud / 2), flags1, flags2, interbyte, 0x3C, (byte)(payload.Length >> 8), (byte)payload.Length], payload);
static byte[] WithSum(params byte[] b) => [.. b, FrameParser.Sum(b)];
static byte[] WithXor(params byte[] b) { byte x = 0; foreach (var v in b) x ^= v; return [.. b, x]; }

Console.WriteLine("== Raw protocol against the spec's test vectors");
using (var tcp = new TcpClient { NoDelay = true })
{
    await tcp.ConnectAsync(IPAddress.Loopback, Port);
    var s = tcp.GetStream();
    // Pump the socket into a queue: cancelling a socket read on Windows aborts the connection.
    var rx = new System.Collections.Concurrent.BlockingCollection<byte>();
    _ = Task.Run(async () => { var b = new byte[512]; try { while (true) { int n = await s.ReadAsync(b); if (n == 0) break; foreach (var x in b[..n]) rx.Add(x); } } catch { } });
    async Task<byte[]> Exchange(byte[] send, int expectLen, int timeoutMs = 3000)
    {
        if (send.Length > 0) await s.WriteAsync(send);
        var outp = new List<byte>();
        var deadline = Environment.TickCount64 + timeoutMs;
        while (outp.Count < expectLen && rx.TryTake(out var x, (int)Math.Max(0, deadline - Environment.TickCount64))) outp.Add(x);
        return [.. outp];
    }
    Task<byte[]> ReadFor(int ms)
    {
        var outp = new List<byte>();
        var deadline = Environment.TickCount64 + ms;
        while (rx.TryTake(out var x, (int)Math.Max(0, deadline - Environment.TickCount64))) outp.Add(x);
        return Task.FromResult<byte[]>([.. outp]);
    }

    var vectors = new (string Send, string Expect)[]
    {
        ("82F1F18201E7", "82F1F18201E7" + "82F1F18200E6"),
        ("82F1F18200E6", "82F1F18200E6" + "82F1F18200E6"),
        ("82F1F1FEFE60", "82F1F1FEFE60" + "82F1F1FE81E3"),
        ("84F1F10655AAD540", "84F1F10655AAD540" + "84F1F10655AAD540"),
        ("82F1F1FDFD5E", "82F1F1FDFD5E" + "85F1F1FD0010000F83"),
        ("82F1F1FBFB5A", "82F1F1FBFB5A" + "89F1F1FB454D554C303030315A"),
        ("82F1F1FCFC5C", "82F1F1FCFC5C" + "82F1F1FC7CDC"),
        ("82F1F1FAFA58", "82F1F1FAFA58" + "83F1F1FA00005F"),
    };
    foreach (var (send, expect) in vectors)
    {
        var got = await Exchange(Convert.FromHexString(send), expect.Length / 2);
        Check(Hex(got) == expect, $"{send} -> {Hex(got)}");
    }

    // DS2 ident to DME 0x12 at 9600 8E1, built exactly like the spec example
    var ds2 = KFrame(9600, 0x21, 0, 0, WithXor(0x12, 0x04, 0x00));
    Check(Hex(ds2) == "000212C02100003C0004120400" + "16" + "61", $"DS2 frame matches spec vector ({Hex(ds2)})");
    var resp = await Exchange(ds2, 2, 1500);
    var rest = resp.Length == 2 ? await Exchange([], resp[1] - 2, 1500) : [];
    var full = resp.Concat(rest).ToArray();
    Check(full.Length >= 4 && full[0] == 0x12 && full[2] == 0xA0 && full.Length == full[1], $"DS2 DME ident answer {Hex(full)}");
    Check(line.EchoErrors == 0, "K-line loop-back echo stripped (no echo errors)");

    var absent = await Exchange(KFrame(9600, 0x21, 0, 0, WithXor(0x44, 0x04, 0x00)), 1, 600);
    Check(absent.Length == 0, "DS2 to a module that is not fitted: no bytes forwarded");

    // KWP2000 BMW with fast init to EGS 0x32
    var start = await Exchange(KFrame(10400, 0x60, 0, 0, WithSum(0x81, 0x32, 0xF1, 0x81)), 7, 1500);
    Check(Hex(start) == Hex(WithSum(0x83, 0xF1, 0x32, 0xC1, 0xEF, 0x8F)) && sim.FastInits == 1, $"KWP2000 fast init + StartCommunication -> {Hex(start)}");
    var pending = await Exchange(KFrame(10400, 0x20, 0, 0, WithSum(0x82, 0x32, 0xF1, 0x1A, 0x80)), 7, 1500);
    var final = await Exchange([], 8, 1500);
    Check(Hex(pending) == Hex(WithSum(0x83, 0xF1, 0x32, 0x7F, 0x1A, 0x78)), $"KWP2000 response pending 7F 1A 78 ({Hex(pending)})");
    Check(Hex(final) == Hex(WithSum(0x84, 0xF1, 0x32, 0x5A, 0x80, 0x01, 0x02)), $"then final answer as its own telegram ({Hex(final)})");

    // 5-baud auto-baud init of module 0x40 (spec vector), W4 = 10 ms
    var fb = Frame([0x00, 0x02, 0x00, 0x01, 0x38, 0x01, 0x00, 0x3C, 0x00, 0x05], [0xC8, 0x0A, 0x80, 0x02, 0x0A]);
    Check(Hex(fb) == "000200013801003C0005C80A80020ADB", $"5-baud frame matches spec vector ({Hex(fb)})");
    await s.WriteAsync(fb);
    var fiveBaud = await ReadFor(3500);
    Check(Hex(fiveBaud) == "1450E98FBF", $"5-baud: baud 10400 reported, key bytes E9 8F, ~addr BF ({Hex(fiveBaud)})");
    Check(sim.FiveBaudInits == 1 && sim.W4Answered == 1, "relay answered ~KB2 locally within W4");

    // Unsupported frames are handled cleanly
    var can = Frame([0x00, 0x01, 0x00, 0x01, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01], [0x10]);
    var canResp = await Exchange(can, 1, 500);
    Check(canResp.Length == 0, "CAN frame ignored");
    var fast115 = WithSum(0x82, 0x12, 0xF1, 0x1A, 0x80);
    var echo = await Exchange(fast115, fast115.Length, 1000);
    Check(Hex(echo) == Hex(fast115), "plain BMW-FAST 115200 frame echoed only");
}

Console.WriteLine("== EdiabasLib DEEPOBDWIFI client through the relay");
{
    System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
    opts.Verbose = args.Contains("-v");
    bool Tx(EdInterfaceObd o, byte[] req, out byte[]? resp) { try { var r = o.TransmitData(req, out var a); resp = a; return r; } catch (EdiabasNet.EdiabasNetException ex) { resp = null; Console.WriteLine($"    ediabas: {ex.ErrorCode}"); return false; } }
    using var ed = new EdiabasNet();
    var obd = new EdInterfaceObd { ComPort = $"DEEPOBDWIFI:127.0.0.1:{Port}" };
    ed.EdInterfaceClass = obd;
    var connected = obd.InterfaceConnect();
    Check(connected, "EdiabasLib connects and accepts the emulated adapter (handshake)");
    // EdiabasLib appends the DS2 XOR byte itself; the length byte already counts it.
    // DS2 concept: [0]=0x0006, [1]=baud, [5]=timeout std, [6]=regen time, [7]=telegram end timeout, [8]=interbyte
    obd.CommParameter = [0x0006, 9600, 0, 0, 0, 500, 20, 100, 0];
    var ok = Tx(obd, [0x12, 0x04, 0x00], out var answer);
    Check(ok && answer is { Length: > 3 } && answer[0] == 0x12 && answer[2] == 0xA0, $"EdiabasLib DS2 ident DME -> {(answer is null ? "null" : Hex(answer))}");
    var ok2 = Tx(obd, [0x80, 0x04, 0x00], out var ike);
    Check(ok2 && ike is { Length: > 3 } && ike[0] == 0x80, $"EdiabasLib DS2 ident IKE -> {(ike is null ? "null" : Hex(ike))}");
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var ok3 = Tx(obd, [0x44, 0x04, 0x00], out _);
    Check(!ok3, $"EdiabasLib: module not fitted -> no response error ({ed.ErrorCodeLast}) after {sw.ElapsedMilliseconds} ms");
    var ok4 = Tx(obd, [0x56, 0x04, 0x00], out var abs);
    Check(ok4 && abs?[0] == 0x56, "next telegram after a timeout works (no reconnect loop)");
    int good = 0;
    sw.Restart();
    for (int i = 0; i < 50; i++) if (Tx(obd, [0x12, 0x04, 0x00], out _)) good++;
    Check(good == 50, $"50 back-to-back DS2 telegrams: {good}/50 ok, {sw.ElapsedMilliseconds / 50.0:0.0} ms each");
    obd.InterfaceDisconnect();
}

Console.WriteLine("== FT232R register encodings (used by the Android USB driver)");
Check(FtdiProtocol.BaudDivisor(9600) == (0x4138, 0), $"9600 baud divisor 0x4138 (got 0x{FtdiProtocol.BaudDivisor(9600).Value:X4})");
Check(FtdiProtocol.BaudDivisor(10400) == (0x4120, 0), $"10400 baud divisor 0x4120 (got 0x{FtdiProtocol.BaudDivisor(10400).Value:X4})");
Check(FtdiProtocol.BaudDivisor(115200) == (0x001A, 0), $"115200 baud divisor 0x001A (got 0x{FtdiProtocol.BaudDivisor(115200).Value:X4})");
Check(Math.Abs(FtdiProtocol.ActualBaud(10400) - 10400) / 10400 < 0.005, $"10400 baud error < 0.5% (actual {FtdiProtocol.ActualBaud(10400):0.0})");
Check(FtdiProtocol.DataValue(UartParity.Even) == 0x0208 && FtdiProtocol.DataValue(UartParity.None, true) == 0x4008, "8E1 = 0x0208, 8N1+break = 0x4008");
Check(sim.Ds2BytesSent > 0 && sim.Ds2BytesWithDtr == 0, $"DTR low for every DS2 byte, as EdiabasLib drives a K+DCAN cable ({sim.Ds2BytesSent} DS2 bytes, {sim.Ds2BytesWithDtr} with DTR high)");

Console.WriteLine("== Echo alignment (stale bytes, reply in the same USB packet)");
{
    // A late byte from an earlier reply sits in front of the echo; the ECU reply follows in the same packet.
    var fake = new ScriptedUart();
    var kl = new KLine(fake);
    byte[] req = [0x12, 0x04, 0x00, 0x16];
    fake.OnWrite = sent => fake.Feed([0x55, .. sent, 0x12, 0x05, 0xA0, 0x01, 0xB6]);
    kl.Send(req, 0, false);
    var got = new byte[16];
    int n = kl.Read(got, 50);
    Check(n == 5 && Hex(got.AsSpan(0, n).ToArray()) == "1205A001B6", $"reply after echo kept, stale byte dropped (got {Hex(got.AsSpan(0, n).ToArray())})");
    Check(kl.StaleBytes == 1 && kl.EchoErrors == 0, $"stale byte counted ({kl.StaleBytes}), no echo error ({kl.EchoErrors})");
    // No echo at all: old behaviour (drop as many bytes as were sent, count an echo error).
    fake.OnWrite = _ => { };
    kl.Send(req, 0, false);
    Check(kl.EchoErrors == 1, "missing echo counted as echo error");
}

cts.Cancel();try { await serverTask; } catch { }
Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

sealed class ScriptedUart : IUart
{
    private readonly System.Collections.Concurrent.BlockingCollection<byte> _rx = new();
    public Action<byte[]>? OnWrite;
    public void Feed(byte[] b) { foreach (var x in b) _rx.Add(x); }
    public string Name => "scripted";
    public bool? Dsr => null;
    public void SetParameters(int baud, UartParity parity) { }
    public void Write(ReadOnlySpan<byte> data) => OnWrite?.Invoke(data.ToArray());
    public int Read(Span<byte> buffer, int timeoutMs)
    {
        if (!_rx.TryTake(out var first, timeoutMs)) return 0;
        buffer[0] = first; int n = 1;
        while (n < buffer.Length && _rx.TryTake(out var b)) buffer[n++] = b;
        return n;
    }
    public void SetBreak(bool on) { }
    public void PurgeRx() { }
    public void SetDtr(bool on) { }
    public void Dispose() { }
}
