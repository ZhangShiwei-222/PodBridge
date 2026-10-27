using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;

namespace PodBridge.Views;

/// <summary>Classic discovery and Windows pairing for an explicitly selected physical headset.</summary>
public sealed class PairingWindow : Window
{
    private readonly ObservableCollection<PairCandidate> _devices = new();
    private readonly ListBox _list;
    private readonly TextBlock _status;
    private readonly Button _pair;
    private DeviceWatcher? _watcher;
    private bool _closed, _busy;
    public sealed record PairCandidate(string Id, string Name, DeviceInformation Information);
    public event Action? Paired;
    public PairingWindow()
    {
        Icon = Services.AppArtwork.Icon;
        Title = "配对 AirPods"; Width = 460; Height = 470; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var stack = new StackPanel { Margin = new Thickness(24) };
        stack.Children.Add(new TextBlock { Text = "连接你的 AirPods", FontSize = 24, FontWeight = FontWeights.SemiBold });
        stack.Children.Add(new TextBlock { Text = "首次配对：耳机放入盒中并打开盒盖，长按盒背按钮直到指示灯闪白。选择下方设备，再点击配对。已配对的耳机无需重复此步骤。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 16) });
        _list = new ListBox { Height = 200, ItemsSource = _devices, DisplayMemberPath = "Name" };
        System.Windows.Automation.AutomationProperties.SetName(_list, "附近可配对的蓝牙耳机");
        stack.Children.Add(_list);
        _status = new TextBlock { Text = "正在查找处于配对模式的设备…", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 12) };
        stack.Children.Add(_status);
        _pair = new Button { Content = "配对所选耳机", MinHeight = 38 };
        _pair.Click += PairClicked; stack.Children.Add(_pair); Content = stack;
        Loaded += (_, _) => StartDiscovery();
        Closed += (_, _) => { _closed = true; StopDiscovery(); };
    }
    private void StartDiscovery()
    {
        try
        {
            _watcher = DeviceInformation.CreateWatcher(BluetoothDevice.GetDeviceSelectorFromPairingState(false), null, DeviceInformationKind.AssociationEndpoint);
            _watcher.Added += Added; _watcher.Removed += Removed; _watcher.Updated += Updated;
            _watcher.Start();
        }
        catch (Exception ex) { _status.Text = "发现设备失败：" + ex.Message; }
    }
    private void Added(DeviceWatcher sender, DeviceInformation info) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (_closed || info.Pairing.IsPaired || string.IsNullOrWhiteSpace(info.Name)) return;
        if (!_devices.Any(d => d.Id == info.Id)) _devices.Add(new(info.Id, info.Name, info));
    }));
    private void Removed(DeviceWatcher sender, DeviceInformationUpdate update) => Dispatcher.BeginInvoke(new Action(() =>
    { if (_closed) return; var item = _devices.FirstOrDefault(d => d.Id == update.Id); if (item is not null) _devices.Remove(item); }));
    private void Updated(DeviceWatcher sender, DeviceInformationUpdate update) => Dispatcher.BeginInvoke(new Action(() =>
    { if (_closed) return; _devices.FirstOrDefault(d => d.Id == update.Id)?.Information.Update(update); }));
    private async void PairClicked(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        if (_list.SelectedItem is not PairCandidate candidate) { _status.Text = "请先选择要配对的耳机。"; return; }
        _busy = true; _pair.IsEnabled = false; _status.Text = "正在配对，请留意 Windows 确认窗口…";
        var custom = candidate.Information.Pairing.Custom;
        // The user has explicitly selected this exact device and pressed Pair.
        // Accept only its Just Works ceremony; never guess or auto-submit a PIN.
        void Confirm(DeviceInformationCustomPairing pairing, DevicePairingRequestedEventArgs request)
        {
            if (!_closed && request.PairingKind == DevicePairingKinds.ConfirmOnly) request.Accept();
        }
        try
        {
            custom.PairingRequested += Confirm;
            var result = await custom.PairAsync(DevicePairingKinds.ConfirmOnly, DevicePairingProtectionLevel.Default);
            if (_closed) return;
            if (result.Status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired)
            { _status.Text = "已配对。正在刷新耳机连接状态。"; Paired?.Invoke(); }
            else _status.Text = "配对未完成：" + result.Status + "。请确认指示灯闪白，并重试。";
        }
        catch (Exception ex) { if (!_closed) _status.Text = "配对失败：" + ex.Message; }
        finally { custom.PairingRequested -= Confirm; _busy = false; if (!_closed) _pair.IsEnabled = true; }
    }
    private void StopDiscovery()
    {
        if (_watcher is null) return;
        _watcher.Added -= Added; _watcher.Removed -= Removed; _watcher.Updated -= Updated;
        if (_watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) _watcher.Stop();
        _watcher = null;
    }
}
