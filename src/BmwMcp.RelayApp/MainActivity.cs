using System.Net.NetworkInformation;
using System.Net.Sockets;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Hardware.Usb;
using Android.OS;
using Android.Views;
using Android.Widget;

namespace BmwMcp.RelayApp;

[Activity(Label = "BMW Relay", MainLauncher = true, Theme = "@style/RelayTheme", LaunchMode = LaunchMode.SingleTop, Exported = true,
    ScreenOrientation = ScreenOrientation.Portrait)]
[IntentFilter([UsbManager.ActionUsbDeviceAttached])]
[MetaData(UsbManager.ActionUsbDeviceAttached, Resource = "@xml/device_filter")]
public sealed class MainActivity : Activity
{
    private const string ActionUsbPermission = "com.bmwmcp.relay.USB_PERMISSION";

    // One small palette, used everywhere.
    private static readonly Color Bg = Color.ParseColor("#0F1115"), Card = Color.ParseColor("#181B21"), Line = Color.ParseColor("#262A32"),
        Text = Color.ParseColor("#E8EAED"), Muted = Color.ParseColor("#9AA0A6"), Accent = Color.ParseColor("#1C69D4"),
        Ok = Color.ParseColor("#3DDC84"), Warn = Color.ParseColor("#F2B33D"), Err = Color.ParseColor("#F28B82");

    private TextView _statusText = null!, _cable = null!, _relay = null!, _client = null!, _comPort = null!, _traffic = null!, _log = null!;
    private View _statusDot = null!;
    private Button _button = null!, _simButton = null!;
    private readonly Handler _handler = new(Looper.MainLooper!);
    private UsbPermissionReceiver? _receiver;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(BuildUi());
        _receiver = new UsbPermissionReceiver(this);
        var filter = new IntentFilter(ActionUsbPermission);
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) RegisterReceiver(_receiver, filter, ReceiverFlags.NotExported);
        else RegisterReceiver(_receiver, filter);
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            RequestPermissions([Android.Manifest.Permission.PostNotifications], 1);
        HandleAttach(Intent);
    }

    // Android opens the app with USB_DEVICE_ATTACHED when the cable is plugged in (singleTop: OnNewIntent if it is open).
    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        HandleAttach(intent);
    }

    private void HandleAttach(Intent? intent)
    {
        if (intent?.Action != UsbManager.ActionUsbDeviceAttached) return;
        if (RelayState.ResumeOnReplug && !RelayState.Running)
        {
            RelayState.AddLog("cable plugged in again, restarting the relay");
            Toggle();
        }
        else if (!RelayState.Running) RelayState.Error = null;
    }

    protected override void OnResume()
    {
        base.OnResume();
        _handler.RemoveCallbacksAndMessages(null);
        Tick();
    }

    protected override void OnPause()
    {
        // The screen is not visible: stop refreshing (the relay itself runs in the service).
        _handler.RemoveCallbacksAndMessages(null);
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        _handler.RemoveCallbacksAndMessages(null);
        if (_receiver is not null) UnregisterReceiver(_receiver);
        base.OnDestroy();
    }

    // ------------------------------------------------------------ actions

    private void Toggle()
    {
        if (RelayState.Running)
        {
            StartService(new Intent(this, typeof(RelayService)).SetAction("stop"));
            return;
        }
        var usb = (UsbManager)GetSystemService(UsbService)!;
        var found = UsbSerial.Find(usb);
        if (found is null)
        {
            var other = usb.DeviceList?.Values.Select(UsbSerial.Describe).ToList();
            RelayState.Error = other is { Count: > 0 }
                ? $"No supported cable found. USB sees: {string.Join(", ", other)}. Supported chips: FTDI, CH340/CH341, CP210x, PL2303, CDC-ACM."
                : "No USB device found. Plug the cable in with a USB-OTG adapter (and check the adapter works, e.g. with a USB stick).";
            return;
        }
        var device = found.Value.Device;
        if (!usb.HasPermission(device))
        {
            // The USB service adds extras to this intent, so it must be mutable on Android 12+ (mutable is the default below).
            var flags = OperatingSystem.IsAndroidVersionAtLeast(31) ? PendingIntentFlags.Mutable : 0;
            var pi = PendingIntent.GetBroadcast(this, 0, new Intent(ActionUsbPermission).SetPackage(PackageName), flags);
            usb.RequestPermission(device, pi);
            return;
        }
        StartRelay();
    }

    private void StartRelay(bool simulated = false)
    {
        RelayState.Error = null;
        StartForegroundService(new Intent(this, typeof(RelayService)).PutExtra("sim", simulated));
    }

    private sealed class UsbPermissionReceiver(MainActivity activity) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.GetBooleanExtra(UsbManager.ExtraPermissionGranted, false) == true) activity.StartRelay();
            else RelayState.Error = "USB permission for the cable was denied.";
        }
    }

    // ------------------------------------------------------------ refresh

    private void Tick()
    {
        Refresh();
        _handler.PostDelayed(Tick, 500);
    }

    private void Refresh()
    {
        bool running = RelayState.Running;
        var error = RelayState.Error;
        // Screen on while the relay runs and the app is open: Android 14+ only keeps Wi-Fi in low-latency mode with the screen on.
        if (running) Window!.AddFlags(WindowManagerFlags.KeepScreenOn); else Window!.ClearFlags(WindowManagerFlags.KeepScreenOn);
        bool sim = running && RelayState.Simulated;
        SetDot(sim ? Warn : running ? Ok : error is not null ? Err : Muted);
        _statusText.Text = sim ? "Relay running · simulated car" : running ? "Relay running" : error is not null ? "Not running" : "Stopped";
        _button.Text = running ? "Stop relay" : "Start relay";
        ((GradientDrawable)_button.Background!).SetColor(running ? Line : Accent);
        _simButton.Visibility = running ? ViewStates.Gone : ViewStates.Visible;

        var ips = LocalIPv4();
        var ip = ips.FirstOrDefault() ?? "no Wi-Fi";
        _cable.Text = RelayState.CableName ?? error ?? DetectedCable() ?? "not connected";
        _cable.SetTextColor(error is not null && !running ? Err : Text);
        _relay.Text = running ? (ips.Count > 0 ? $"{string.Join(", ", ips)} : {RelayState.Port}" : "no Wi-Fi: connect the phone to the PC's network") : "-";
        _client.Text = RelayState.Server?.CurrentClient ?? (running ? "waiting for bmw-mcp" : "-");
        _comPort.Text = $"DEEPOBDWIFI:{ip}:{RelayState.Port}";

        var s = RelayState.Server?.Stats;
        var l = RelayState.Line;
        static string Cell(string label, long value) => $"{label} {value}".PadRight(17);
        _traffic.Text = s is null
            ? "-"
            : Cell("Telegrams", s.Telegrams) + $"Responses {s.ResponsesForwarded}\n" +
              Cell("5-baud inits", s.Pulses) + $"Unsupported {s.UnsupportedFrames}\n" +
              Cell("Echo errors", l?.EchoErrors ?? 0) + $"USB overruns {RelayState.Uart?.Overruns ?? 0}";
        _log.Text = string.Join("\n", RelayState.RecentLog(8));
    }

    private string? _lastDetected;
    private long _lastDetectAt;

    /// <summary>When stopped: which cable is plugged in (checked at most once a second).</summary>
    private string? DetectedCable()
    {
        if (System.Environment.TickCount64 - _lastDetectAt < 1000) return _lastDetected;
        _lastDetectAt = System.Environment.TickCount64;
        var usb = (UsbManager)GetSystemService(UsbService)!;
        _lastDetected = UsbSerial.Find(usb) is { } f ? $"{UsbSerial.Describe(f.Device)} plugged in, ready" : null;
        return _lastDetected;
    }

    /// <summary>IPv4 addresses the PC can reach: Wi-Fi first, then hotspot/Ethernet. VPN tunnels and mobile data are left out,
    /// because a PC on the home network cannot reach the relay through them.</summary>
    private static List<string> LocalIPv4()
    {
        var list = new List<(int Rank, string Ip)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var name = ni.Name.ToLowerInvariant();
                int rank = name.StartsWith("wlan") ? 0 : name.StartsWith("ap") || name.StartsWith("swlan") ? 1 : name.StartsWith("eth") ? 2 : -1;
                if (rank < 0) continue; // tun (VPN), rmnet/ccmni (mobile data), dummy, v4-...
                foreach (var a in ni.GetIPProperties().UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork) list.Add((rank, a.Address.ToString()));
            }
        }
        catch (NetworkInformationException) { }
        return list.OrderBy(x => x.Rank).Select(x => x.Ip).Distinct().ToList();
    }

    // ------------------------------------------------------------ UI

    private int Dp(float v) => (int)(v * Resources!.DisplayMetrics!.Density + 0.5f);

    private View BuildUi()
    {
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetPadding(Dp(20), Dp(28), Dp(20), Dp(24));

        root.AddView(Label("BMW Relay", 26, Text, bold: true));
        var sub = Label("Deep OBD Wi-Fi adapter for bmw-mcp", 14, Muted);
        sub.SetPadding(0, Dp(2), 0, Dp(18));
        root.AddView(sub);

        var status = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        status.SetGravity(GravityFlags.CenterVertical);
        _statusDot = new View(this) { Background = Round(Muted, 6) };
        status.AddView(_statusDot, new LinearLayout.LayoutParams(Dp(12), Dp(12)) { RightMargin = Dp(10) });
        _statusText = Label("Stopped", 17, Text, bold: true);
        status.AddView(_statusText);
        status.SetPadding(0, 0, 0, Dp(16));
        root.AddView(status);

        var conn = CardView("Connection");
        _cable = Row(conn, "Cable");
        _relay = Row(conn, "Relay address");
        _client = Row(conn, "PC");
        _comPort = Row(conn, "bmw-mcp comPort", mono: true);
        _comPort.LongClick += (_, _) =>
        {
            var cm = (ClipboardManager)GetSystemService(ClipboardService)!;
            cm.PrimaryClip = ClipData.NewPlainText("comPort", _comPort.Text);
            Toast.MakeText(this, "Copied", ToastLength.Short)!.Show();
        };
        root.AddView(conn, CardParams());

        var traffic = CardView("Traffic");
        _traffic = Label("-", 14, Text, mono: true);
        traffic.AddView(_traffic);
        root.AddView(traffic, CardParams());

        _button = new Button(this) { Text = "Start relay", Background = Round(Accent, 14), Elevation = 0 };
        _button.SetTextColor(Color.White);
        _button.SetTextSize(Android.Util.ComplexUnitType.Sp, 16);
        _button.SetAllCaps(false);
        _button.StateListAnimator = null;
        _button.Click += (_, _) => Toggle();
        root.AddView(_button, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(54)) { TopMargin = Dp(4), BottomMargin = Dp(8) });

        // Secondary action: run the relay against the built-in simulated E39 (no cable needed), to test the Wi-Fi path.
        var outline = new GradientDrawable();
        outline.SetColor(Color.Transparent);
        outline.SetStroke(Dp(1), Line);
        outline.SetCornerRadius(Dp(14));
        _simButton = new Button(this) { Text = "Test with simulated car", Background = outline, Elevation = 0 };
        _simButton.SetTextColor(Muted);
        _simButton.SetTextSize(Android.Util.ComplexUnitType.Sp, 14);
        _simButton.SetAllCaps(false);
        _simButton.StateListAnimator = null;
        _simButton.Click += (_, _) => { if (!RelayState.Running) StartRelay(simulated: true); };
        root.AddView(_simButton, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(46)) { BottomMargin = Dp(16) });

        var warn = new LinearLayout(this) { Orientation = Orientation.Vertical, Background = Round(Color.ParseColor("#2A2416"), 14) };
        warn.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
        warn.AddView(Label("Open on the network", 14, Warn, bold: true));
        var wt = Label("While the relay runs, anyone on this Wi-Fi can send commands to the car. Stop it when you are done.", 13, Text);
        wt.SetPadding(0, Dp(4), 0, 0);
        warn.AddView(wt);
        root.AddView(warn, CardParams());

        var log = CardView("Log");
        _log = Label("", 11, Muted, mono: true);
        log.AddView(_log);
        root.AddView(log, CardParams());

        var scroll = new ScrollView(this) { FillViewport = true };
        scroll.SetBackgroundColor(Bg);
        scroll.AddView(root);
        return scroll;
    }

    private LinearLayout CardView(string title)
    {
        var card = new LinearLayout(this) { Orientation = Orientation.Vertical, Background = Round(Card, 14) };
        card.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
        var t = Label(title.ToUpperInvariant(), 11, Muted, bold: true);
        t.LetterSpacing = 0.08f;
        t.SetPadding(0, 0, 0, Dp(8));
        card.AddView(t);
        return card;
    }

    private TextView Row(LinearLayout card, string label, bool mono = false)
    {
        var l = Label(label, 12, Muted);
        l.SetPadding(0, Dp(6), 0, 0);
        card.AddView(l);
        var v = Label("-", 15, Text, mono: mono);
        v.SetPadding(0, Dp(1), 0, Dp(2));
        card.AddView(v);
        return v;
    }

    private LinearLayout.LayoutParams CardParams() => new(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(12) };

    private TextView Label(string text, float sp, Color color, bool bold = false, bool mono = false)
    {
        var tv = new TextView(this) { Text = text };
        tv.SetTextColor(color);
        tv.SetTextSize(Android.Util.ComplexUnitType.Sp, sp);
        tv.Typeface = Typeface.Create(mono ? Typeface.Monospace : Typeface.SansSerif, bold ? TypefaceStyle.Bold : TypefaceStyle.Normal);
        return tv;
    }

    private GradientDrawable Round(Color c, float radiusDp)
    {
        var d = new GradientDrawable();
        d.SetColor(c);
        d.SetCornerRadius(Dp(radiusDp));
        return d;
    }

    private void SetDot(Color c) => ((GradientDrawable)_statusDot.Background!).SetColor(c);
}
