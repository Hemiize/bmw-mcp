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
    private UsbDevice? _device;
    private DetachReceiver? _detach;
    private readonly Handler _main = new(Looper.MainLooper!);
    private Task? _serverTask;
    /// <summary>The previous cable connection, still closing in the background.</summary>
    private static Task _closing = Task.CompletedTask;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == "stop") { StopRelay(); StopSelf(); return StartCommandResult.NotSticky; }
        if (RelayState.Running) return StartCommandResult.NotSticky;
        // No intent = Android restarted the service after killing the app. USB permission is gone with the old process,
        // so do not come back half-alive: the user starts the relay again from the app.
        if (intent is null) { StopSelf(); return StartCommandResult.NotSticky; }

        CreateChannel();
        var notification = new Notification.Builder(this, Channel)
            .SetContentTitle("BMW Relay running")
            .SetContentText($"Deep OBD relay on port {RelayState.Port}. Anyone on this Wi-Fi can reach the car.")
            .SetSmallIcon(Resource.Drawable.ic_relay)
            .SetOngoing(true)
            .SetContentIntent(PendingIntent.GetActivity(this, 0, new Intent(this, typeof(MainActivity)), PendingIntentFlags.Immutable))
            .Build();
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                StartForeground(NotificationId, notification, ForegroundService.TypeConnectedDevice);
            else
                StartForeground(NotificationId, notification);
        }
        catch (Exception ex)
        {
            // Android 12+ refuses foreground starts from the background in some states; never crash on it.
            RelayState.Error = "Android did not allow the relay to start: " + ex.Message;
            RelayState.AddLog(RelayState.Error);
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        try
        {
            IUart uart;
            if (intent.GetBooleanExtra("sim", false))
            {
                // Test mode: the same relay, answered by the simulated E39 instead of the cable.
                uart = new BmwMcp.Relay.Sim.SimE39Uart();
                RelayState.Simulated = true;
            }
            else
            {
                // A quick Stop → Start: the old connection must be released before the interface can be claimed again.
                _closing.Wait(TimeSpan.FromSeconds(4));
                var usb = (UsbManager)GetSystemService(UsbService)!;
                var found = UsbSerial.Find(usb) ?? throw new InvalidOperationException("No USB serial cable found on USB-OTG");
                if (!usb.HasPermission(found.Device)) throw new InvalidOperationException("USB permission for the cable not granted");
                var serial = UsbSerial.Open(usb, found.Device, found.Chip);
                _device = found.Device;
                RelayState.Uart = serial;
                RelayState.Simulated = false;
                uart = serial;
                WatchUnplug();
            }
            _uart = uart;
            var line = new KLine(uart);
            RelayState.Line = line;
            RelayState.CableName = uart.Name;
            RelayState.Error = null;
            RelayState.ResumeOnReplug = false;

            _wake = ((PowerManager)GetSystemService(PowerService)!).NewWakeLock(WakeLockFlags.Partial, "bmwrelay:relay")!;
            _wake.Acquire();
            var wm = (WifiManager)ApplicationContext!.GetSystemService(WifiService)!;
#pragma warning disable CA1422 // high-perf works with the screen off up to Android 13; from 14 on only low-latency exists (screen on)
            _wifi = wm.CreateWifiLock(OperatingSystem.IsAndroidVersionAtLeast(34) ? Android.Net.WifiMode.FullLowLatency : Android.Net.WifiMode.FullHighPerf, "bmwrelay:wifi")!;
#pragma warning restore CA1422
            _wifi.Acquire();

            var cts = _cts = new CancellationTokenSource();
            var server = new RelayServer(line, new IPEndPoint(IPAddress.Any, RelayState.Port), new AdapterOptions { Log = RelayState.AddLog });
            RelayState.Server = server;
            RelayState.Running = true;
            _serverTask = Task.Run(async () =>
            {
                string? error = null;
                try { await server.RunAsync(cts.Token); }
                catch (Exception ex) when (!cts.IsCancellationRequested) { error = ex.Message; }
                catch (Exception) { /* stopping */ }
                if (cts.IsCancellationRequested) return;
                // The server ended on its own (port busy, network gone...): stop the service too, so no
                // notification, wake lock or Wi-Fi lock is left behind.
                _main.Post(() =>
                {
                    if (_cts != cts) return;
                    RelayState.Error = "Relay stopped: " + (error ?? "server ended");
                    RelayState.AddLog(RelayState.Error);
                    StopRelay();
                    StopSelf();
                });
            });
            if (uart is UsbSerialUart us) WatchLost(us, cts);
        }
        catch (Exception ex)
        {
            RelayState.Error = ex.Message;
            RelayState.AddLog(ex.Message);
            StopRelay();
            StopSelf();
        }
        return StartCommandResult.NotSticky;
    }

    private void WatchUnplug()
    {
        _detach = new DetachReceiver(this);
        var filter = new IntentFilter(UsbManager.ActionUsbDeviceDetached);
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) RegisterReceiver(_detach, filter, ReceiverFlags.NotExported);
        else RegisterReceiver(_detach, filter);
    }

    /// <summary>Backup for a missed detach broadcast: the driver notices a dead device by itself.</summary>
    private void WatchLost(UsbSerialUart uart, CancellationTokenSource cts)
    {
        void Check()
        {
            if (_cts != cts) return;
            if (uart.Lost) { CableGone(); return; }
            _main.PostDelayed(Check, 1000);
        }
        _main.PostDelayed(Check, 1000);
    }

    private void CableGone()
    {
        if (!RelayState.Running || RelayState.Simulated) return;
        RelayState.Error = "Cable unplugged. Plug it back in: the relay starts again by itself.";
        RelayState.AddLog("cable unplugged, relay stopped");
        RelayState.ResumeOnReplug = true;
        StopRelay();
        StopSelf();
    }

    private sealed class DetachReceiver(RelayService service) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            var gone = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? intent?.GetParcelableExtra(UsbManager.ExtraDevice, Java.Lang.Class.FromType(typeof(UsbDevice))) as UsbDevice
#pragma warning disable CA1422
                : intent?.GetParcelableExtra(UsbManager.ExtraDevice) as UsbDevice;
#pragma warning restore CA1422
            if (gone is null || service._device is null || gone.DeviceName == service._device.DeviceName) service.CableGone();
        }
    }

    private void StopRelay()
    {
        _cts?.Cancel();
        _cts = null;
        // Close the cable only after the relay session has finished its current K-line step (at most a few seconds),
        // so no USB transfer is running while the connection closes.
        var server = _serverTask;
        var uart = _uart;
        _serverTask = null;
        _uart = null;
        if (uart is not null)
            _closing = Task.Run(async () =>
            {
                try { if (server is not null) await server.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
                uart.Dispose();
            });
        RelayState.Running = false;
        RelayState.Server = null;
        RelayState.Line = null;
        if (_detach is not null) { try { UnregisterReceiver(_detach); } catch { } _detach = null; }
        _device = null;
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
