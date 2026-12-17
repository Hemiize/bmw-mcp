using System.Net;
using BmwMcp.Relay;
using BmwMcp.Relay.Sim;
using BmwMcp.RelayHost;

// bmw-relay: the Deep OBD adapter emulator on a PC.
//   bmw-relay --sim [--port 35000] [--bind 127.0.0.1] [--sim-ident 12=<hex>]   simulated E39, for offline tests
//   bmw-relay --com COM4 [--port 35000] [--bind 0.0.0.0]   real K+DCAN cable on this PC (bench tests)
// The phone app runs the same BmwMcp.Relay code with the cable on USB-OTG.
string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
var port = int.Parse(Arg("--port") ?? "35000");
var bind = IPAddress.Parse(Arg("--bind") ?? "127.0.0.1");

IUart uart = args.Contains("--sim") ? new SimE39Uart()
    : Arg("--com") is { } com ? new SerialPortUart(com)
    : throw new ArgumentException("Use --sim or --com COMx");
// --sim-ident 12=<hex>[,80=<hex>]: replace a simulated module's DS2 ident payload (bytes after A0), e.g. to test group-file variant picking.
if (uart is SimE39Uart sim && Arg("--sim-ident") is { } ids)
    foreach (var kv in ids.Split(','))
    {
        var parts = kv.Split('=');
        sim.Ds2Ecus[Convert.ToByte(parts[0], 16)] = Convert.FromHexString(parts[1]);
    }

if (!IPAddress.IsLoopback(bind))
    Console.WriteLine("WARNING: listening on the network without authentication. Anyone on this network can send commands to the car.");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
var server = new RelayServer(new KLine(uart), new IPEndPoint(bind, port), new AdapterOptions { Log = m => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {m}") });
var stats = Task.Run(async () =>
{
    while (!cts.IsCancellationRequested)
    {
        await Task.Delay(10_000, cts.Token).ContinueWith(_ => { });
        var s = server.Stats;
        Console.WriteLine($"{DateTime.Now:HH:mm:ss} telegrams={s.Telegrams} responses={s.ResponsesForwarded} pulses={s.Pulses} unsupported={s.UnsupportedFrames} client={server.CurrentClient ?? "-"}");
    }
});
await server.RunAsync(cts.Token);
uart.Dispose();
