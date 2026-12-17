using System.Net;
using System.Net.Sockets;

namespace BmwMcp.Relay;

/// <summary>
/// TCP server that EdiabasLib connects to with ComPort=DEEPOBDWIFI:&lt;ip&gt;:&lt;port&gt;. One client at a time;
/// a new connection replaces the old one (EdiabasLib reconnects after stream errors).
/// Open on the LAN by design (no authentication): anyone on the network can talk to the car while it runs.
/// </summary>
public sealed class RelayServer(KLine line, IPEndPoint endpoint, AdapterOptions? options = null)
{
    public AdapterStats Stats { get; } = new();
    public string? CurrentClient { get; private set; }
    public long Connections { get; private set; }

    public async Task RunAsync(CancellationToken ct)
    {
        var listener = new TcpListener(endpoint);
        // A quick stop/start must not fail with "address in use" while old connections linger in TIME_WAIT.
        listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Start();
        options?.Log?.Invoke($"Deep OBD relay listening on {endpoint}, line {line.Uart.Name}");
        CancellationTokenSource? current = null;
        Task? running = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                client.NoDelay = true;
                // Notice a PC that vanished (sleep, left the Wi-Fi) within ~20 s instead of never.
                try
                {
                    client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                    client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
                    client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 3);
                    client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
                }
                catch (SocketException) { }
                if (current is not null)
                {
                    current.Cancel();
                    try { if (running is not null) await running; } catch { /* old session ends */ }
                }
                Connections++;
                CurrentClient = client.Client.RemoteEndPoint?.ToString();
                options?.Log?.Invoke($"client connected: {CurrentClient}");
                current = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var token = current.Token;
                running = Task.Run(async () =>
                {
                    using (client)
                    {
                        var stream = client.GetStream();
                        await new DeepObdAdapter(stream, line, options, Stats).RunAsync(token);
                    }
                    options?.Log?.Invoke($"client disconnected: {CurrentClient}");
                    CurrentClient = null;
                }, token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            current?.Cancel();
            listener.Stop();
            // Let the session finish its current K-line step before the caller closes the cable.
            try { if (running is not null) await running.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        }
    }
}
