using System.Net;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Hardware.Usb;
using Android.Net.Wifi;
using Android.OS;
using BmwMcp.Relay;

namespace BmwMcp.RelayApp;

/// <summary>Runs the Deep OBD relay in the foreground so the phone keeps it alive with the screen off.</summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeConnectedDevice)]
public sealed class RelayService : Service
{
    private const string Channel = "relay";
    private const int NotificationId = 39;
    private CancellationTokenSource? _cts;
    private PowerManager.WakeLock? _wake;
    private WifiManager.WifiLock? _wifi;
    private IUart? _uart;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == "stop") { StopRelay(); StopSelf(); return StartCommandResult.NotSticky; }
        if (RelayState.Running) return StartCommandResult.Sticky;

        CreateChannel();
        var notification = new Notification.Builder(this, Channel)
            .SetContentTitle("BMW Relay running")
            .SetContentText($"Deep OBD relay on port {RelayState.Port}. Anyone on this Wi-Fi can reach the car.")
            .SetSmallIcon(Resource.Drawable.ic_relay)
            .SetOngoing(true)
            .Build();
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            StartForeground(NotificationId, notification, ForegroundService.TypeConnectedDevice);
        else
            StartForeground(NotificationId, notification);

        try
        {
            IUart uart;
            if (intent?.GetBooleanExtra("sim", false) == true)
            {
                // Test mode: the same relay, answered by the simulated E39 instead of the cable.
                uart = new BmwMcp.Relay.Sim.SimE39Uart();
                RelayState.Simulated = true;
            }
            else
            {
                var usb = (UsbManager)GetSystemService(UsbService)!;
                var device = usb.DeviceList?.Values.FirstOrDefault(d => d.VendorId == FtdiUart.VendorId && FtdiUart.ProductIds.Contains(d.ProductId))
                             ?? throw new InvalidOperationException("No FTDI K+DCAN cable found on USB-OTG");
                if (!usb.HasPermission(device)) throw new InvalidOperationException("USB permission for the cable not granted");
                var ftdi = new FtdiUart(usb, device);
                RelayState.Uart = ftdi;
                RelayState.Simulated = false;
                uart = ftdi;
            }
            var line = new KLine(uart);
            RelayState.Line = line;
            RelayState.CableName = uart.Name;
            _uart = uart;
            RelayState.Error = null;

            _wake = ((PowerManager)GetSystemService(PowerService)!).NewWakeLock(WakeLockFlags.Partial, "bmwrelay:relay")!;
            _wake.Acquire();
            var wm = (WifiManager)ApplicationContext!.GetSystemService(WifiService)!;
#pragma warning disable CA1422 // high-perf lock is deprecated but still keeps Wi-Fi from dozing on Android 11-13
            _wifi = wm.CreateWifiLock(OperatingSystem.IsAndroidVersionAtLeast(29) ? Android.Net.WifiMode.FullLowLatency : Android.Net.WifiMode.FullHighPerf, "bmwrelay:wifi")!;
#pragma warning restore CA1422
            _wifi.Acquire();

            _cts = new CancellationTokenSource();
            var server = new RelayServer(line, new IPEndPoint(IPAddress.Any, RelayState.Port), new AdapterOptions { Log = RelayState.AddLog });
            RelayState.Server = server;
            RelayState.Running = true;
            _ = Task.Run(async () =>
            {
                try { await server.RunAsync(_cts.Token); }
                catch (Exception ex) { RelayState.Error = ex.Message; RelayState.AddLog("relay stopped: " + ex.Message); }
                finally { RelayState.Running = false; }
            });
        }
        catch (Exception ex)
        {
            RelayState.Error = ex.Message;
            RelayState.AddLog(ex.Message);
            StopRelay();
            StopSelf();
        }
        return StartCommandResult.Sticky;
    }

    private void StopRelay()
    {
        _cts?.Cancel();
        _cts = null;
        RelayState.Running = false;
        RelayState.Server = null;
        RelayState.Line = null;
        _uart?.Dispose();
        _uart = null;
        RelayState.Uart = null;
        RelayState.Simulated = false;
        RelayState.CableName = null;
        if (_wake?.IsHeld == true) _wake.Release();
        if (_wifi?.IsHeld == true) _wifi.Release();
        StopForeground(StopForegroundFlags.Remove);
    }

    public override void OnDestroy()
    {
        StopRelay();
        base.OnDestroy();
    }

    private void CreateChannel()
    {
        var nm = (NotificationManager)GetSystemService(NotificationService)!;
        nm.CreateNotificationChannel(new NotificationChannel(Channel, "Relay", NotificationImportance.Low));
    }
}
