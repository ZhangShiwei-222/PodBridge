using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using PodBridge;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        const string registryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        using var runKey = Registry.CurrentUser.CreateSubKey(registryPath);
        object? original = runKey.GetValue("PodBridge");
        var originalKind = original is null ? RegistryValueKind.String : runKey.GetValueKind("PodBridge");
        var checks = new Dictionary<string, bool>();
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new MainWindow(); // Do not Show: no Loaded handlers or Bluetooth operations.
        if (args.Contains("--diagnose-init"))
        {
            try
            {
                var probe = JsonDocument.Parse(File.ReadAllText(args[0]));
                var peer = probe.RootElement.GetProperty("pairedDevices")[0];
                var device = JsonSerializer.Deserialize<PairedDevice>(peer.GetRawText())!;
                window.SelectedDevice = device;
                var monitor = (PodBridge.Services.BluetoothMonitor)typeof(MainWindow).GetField("_bluetooth", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(window)!;
                monitor.SetProximityKeys(null);
                typeof(MainWindow).GetMethod("EnsureSelectedKeys", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(window, null);
                bool recovered = monitor.HasKeysFor(device.BluetoothAddress);
                Console.WriteLine(JsonSerializer.Serialize(new { success = recovered, monitor.IsRunning, keysRecovered = recovered, window.PreciseStatus }));
                if (!recovered) return 1;
            }
            catch (Exception error) { Console.WriteLine(error.ToString()); }
            app.Shutdown(); return 0;
        }
        try
        {
            var switches = Descendants(window).OfType<CheckBox>().ToArray();
            var quick = switches.Single(control => AutomationProperties.GetName(control) == "开机自启动快捷开关");
            var preferences = switches.Single(control => AutomationProperties.GetName(control) == "开机自启动");
            void Flush() => window.Dispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
            window.StartWithWindows = true; Flush();
            checks["both-controls-reflect-enabled"] = quick.IsChecked == true && preferences.IsChecked == true;
            quick.IsChecked = false; Flush();
            checks["quick-toggle-removes-startup"] = runKey.GetValue("PodBridge") is null && preferences.IsChecked == false;
            preferences.IsChecked = true; Flush();
            checks["preferences-toggle-updates-quick"] = quick.IsChecked == true && PodBridge.Services.StartupRegistration.IsEnabled();
            quick.IsChecked = false; Flush(); quick.IsChecked = true; Flush();
            checks["quick-toggle-registers-current-executable"] = (string?)runKey.GetValue("PodBridge") == "\"" + Environment.ProcessPath + "\" --startup";

            var root = (FrameworkElement)window.Content;
            root.Width = 1000; root.Height = 740;
            root.Measure(new System.Windows.Size(1000, 740)); root.Arrange(new Rect(0, 0, 1000, 740)); root.UpdateLayout();
            var bitmap = new RenderTargetBitmap(1000, 740, 96, 96, PixelFormats.Pbgra32);
            var composed = new DrawingVisual();
            using (var drawing = composed.RenderOpen())
            {
                drawing.DrawRectangle(window.Background, null, new Rect(0, 0, 1000, 740));
                drawing.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, 1000, 740));
            }
            bitmap.Render(composed);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var png = File.Create(Path.Combine(args[0], "startup-option.png")); encoder.Save(png);

            window.SelectedDevice = new PairedDevice("isolated-test-device", "Test AirPods 2", 0x1234, "AirPods 2", false);
            var pro = new AirPodsReading("AirPods Pro 3", 0x2027, 0x9999, -50, 70, null, 60, false, false, false, true, false, null, DateTimeOffset.Now);
            void Select(AirPodsReading reading) { window.SelectedCandidate = new CandidateView(reading); Flush(); }
            bool Unknown() => window.LeftBatteryText == "—" && window.RightBatteryText == "—" && window.CaseBatteryText == "—";
            Select(pro);
            checks["nearby-pro3-cannot-populate-airpods2-battery"] = Unknown() && window.BatterySourceText.Contains("等待所选耳机");
            Select(pro with { ModelName = "AirPods 2", ModelId = 0x200f, AdvertisementAddress = 0x1234 });
            checks["matching-model-and-advertiser-are-not-identity"] = Unknown();
            Select(pro with { BoundDeviceAddress = 0x5678 });
            checks["other-identified-device-remains-unknown"] = Unknown();
            var own = pro with { ModelName = "AirPods 2", ModelId = 0x200f, BoundDeviceAddress = 0x1234, LeftBattery = 99, RightBattery = 98, CaseBattery = 75, BatteryResolutionPercent = 1 };
            Select(own);
            checks["identified-target-retains-real-battery"] = window.LeftBatteryText == "99%" && window.RightBatteryText == "98%" && window.CaseBatteryText == "75%";
            Select(own with { AdvertisementAddress = 0x7777 });
            checks["identified-address-rotation-retains-battery"] = window.LeftBatteryText == "99%";
            Select(own with { ReceivedAt = DateTimeOffset.Now.AddSeconds(-10) });
            checks["expired-broadcast-cannot-populate-battery"] = Unknown();
            Select(own with { ReceivedAt = DateTimeOffset.Now.AddSeconds(2) });
            checks["future-broadcast-cannot-populate-battery"] = Unknown();
        }
        finally
        {
            if (original is null) runKey.DeleteValue("PodBridge", false); else runKey.SetValue("PodBridge", original, originalKind);
        }
        checks["original-startup-restored"] = Equals(runKey.GetValue("PodBridge"), original);
        File.WriteAllText(Path.Combine(args[0], "functional-check.json"), JsonSerializer.Serialize(new { checks, bluetoothOperations = false }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(checks));
        app.Shutdown();
        return checks.Values.All(value => value) ? 0 : 1;
    }
    static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        yield return node;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach (var descendant in Descendants(child)) yield return descendant;
    }
}
