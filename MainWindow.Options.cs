using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using PodBridge.Services;
using PodBridge.Views;

namespace PodBridge;

public sealed record Choice(string Value, string Label);

public partial class MainWindow
{
    public sealed class HotkeyRow
    {
        public string Action { get; set; } = "";
        public string Label { get; set; } = "";
        public string Gesture { get; set; } = "";
    }
    public System.Collections.ObjectModel.ObservableCollection<HotkeyRow> HotkeyRows { get; } = new();
    public Choice[] TrayChoices { get; } = { new("Average", "双耳平均电量"), new("Minimum", "双耳最低电量"), new("Left", "左耳"), new("Right", "右耳"), new("Case", "充电盒"), new("Icon", "耳机图标"), new("Graphic", "双耳图形电量"), new("Split", "左右耳分行数字") };
    public Choice[] TrayColorChoices { get; } = { new("Auto", "跟随应用主题"), new("#FFFFFF", "白色"), new("#111111", "黑色"), new("#3DBAD0", "青色"), new("#448AFF", "蓝色") };
    public string TrayColor { get => _settings.TrayColor; set { _settings.TrayColor = value; ApplyTray(); Changed(); SaveSettings(); } }
    public int TrayFontSize { get => _settings.TrayFontSize; set { _settings.TrayFontSize = Math.Clamp(value, 12, 32); ApplyTray(); Changed(); SaveSettings(); } }
    public string TrayMode { get => _settings.TrayMode; set { _settings.TrayMode = value; Changed(); ApplyTray(); SaveSettings(); } }
    public bool DimTrayWhenInactive { get => _settings.DimTrayWhenInactive; set { _settings.DimTrayWhenInactive = value; Changed(); if (!value) _shell?.SetDimmed(false); SaveSettings(); } }
    private async Task RefreshTrayOutputAsync()
    {
        if (!DimTrayWhenInactive || _qa || _shell is null) return;
        var selected = SelectedDevice;
        if (selected?.ContainerId is null) { _shell.SetDimmed(false); return; }
        string? actual = await _windows.GetDefaultOutputContainerIdAsync();
        if (!_exit && SelectedDevice?.Id == selected.Id && DimTrayWhenInactive)
            _shell.SetDimmed(actual is not null && !SameContainer(actual, selected.ContainerId));
    }
    private void ApplyTray()
    {
        Enum.TryParse<TrayBatteryDisplay>(ShowTrayBattery ? TrayMode : "Icon", out var mode);
        _shell?.ConfigureTray(mode, TrayColor == "Auto" ? IsDarkTheme() ? "#D6F5F8" : "#526774" : TrayColor, TrayFontSize,
            mode == TrayBatteryDisplay.Case ? CaseBatteryThreshold : LowBatteryThreshold);
    }
    private void InitializeHotkeys()
    {
        foreach (var item in new[] { ("toggle", "播放 / 暂停"), ("previous", "上一首"), ("next", "下一首"), ("popup", "显示电量弹窗"), ("show", "打开设置"), ("mute", "静音 / 恢复"), ("volume-up", "音量增加"), ("volume-down", "音量减小"), ("connect", "连接耳机"), ("disconnect", "断开耳机"), ("output", "打开声音输出浮窗"), ("cycle-output", "循环切换音频输出"), ("skip-speech", "跳过通知朗读"), ("stream-connect", "连接所选串流来源"), ("stream-disconnect", "断开音频串流") })
            HotkeyRows.Add(new HotkeyRow { Action = item.Item1, Label = item.Item2, Gesture = _settings.Hotkeys.GetValueOrDefault(item.Item1, item.Item1 == "toggle" ? _settings.HotkeyText : "") });
        foreach (var item in new[] { ("bluetooth-on", "开启蓝牙"), ("bluetooth-off", "关闭蓝牙"), ("bluetooth-toggle", "切换蓝牙开关") })
            HotkeyRows.Add(new HotkeyRow { Action = item.Item1, Label = item.Item2, Gesture = _settings.Hotkeys.GetValueOrDefault(item.Item1, "") });
    }
    private void ApplyAllHotkeys()
    {
        var bindings = HotkeyRows.ToDictionary(row => row.Action, row => row.Gesture ?? "");
        if (_shell?.ApplyHotkeys(bindings, out var message) == true)
        { _settings.Hotkeys = bindings; _settings.HotkeyText = bindings["toggle"]; SaveSettings(); ActivityText = "全局热键已保存。"; }
        else ActivityText = "热键未更改：请检查格式、重复按键或其他程序占用。";
    }
    private BatteryPopupWindow? _batteryPopup;
    private bool _casePopup;
    private readonly System.Windows.Threading.DispatcherTimer _casePopupTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private void CasePopupTick(object? sender, EventArgs args)
    {
        if (!_casePopup || _exit) { _casePopupTimer.Stop(); return; }
        if (_popupPolicy.DismissReason(DateTimeOffset.Now) is { } reason) DismissCasePopup(reason);
    }
    private void DismissCasePopup(string reason = "lid-closed")
    {
        if (!_casePopup) return;
        _batteryPopup?.Dismiss();
        _casePopup = false;
        _casePopupTimer.Stop();
        LogExperience("popup-dismiss " + reason);
    }
    private readonly PodBridge.Protocol.CasePopupPolicy _popupPolicy = new();
    private PairingWindow? _pairingWindow;
    private bool _connecting;
    private DateTimeOffset _lastAutoConnect;
    private bool _autoOutputApplied, _autoInFlight, _wakePending;
    private DateTimeOffset _lastEndpointCheck;
    private sealed record ConnectionResult(bool Applied, string Message)
    {
        public static implicit operator ConnectionResult(string error) => new(false, error);
    }
    private string? _autoConnectDevice;
    private bool _reconnectTickBusy;
    private readonly PodBridge.Protocol.ReconnectPowerPolicy _reconnectPower = new();
    private string? _endpointCacheContainer;
    private DateTimeOffset _endpointCacheAt;
    private Task<IReadOnlyList<BluetoothAudioEndpoint>>? _endpointCacheTask;
    private Task<IReadOnlyList<BluetoothAudioEndpoint>> GetAudioEndpointsCachedAsync(string container)
    {
        if (_endpointCacheTask is not null && _endpointCacheContainer == container
            && DateTimeOffset.Now - _endpointCacheAt < TimeSpan.FromMilliseconds(750)) return _endpointCacheTask;
        _endpointCacheContainer = container; _endpointCacheAt = DateTimeOffset.Now;
        return _endpointCacheTask = BluetoothAudioReconnect.EnumerateAsync(container);
    }
    private async void FastReconnectTick(object? sender, EventArgs args)
    {
        if (_qa || _exit || _aapConfigurationBusy || _manualDisconnect || !AutoConnectOnRemoval || _connecting || _reconnectTickBusy || SelectedDevice?.ContainerId is null) return;
        _reconnectTickBusy = true;
        try
        {
            var selected = SelectedDevice;
            if (!_reconnectPower.AllowBackground(_settings.SmartConnect)) return;
            if (!_autoOutputApplied && !_reconnectPower.CanTry(DateTimeOffset.Now - _lastAutoConnect, false)) return;
            if (_autoOutputApplied && DateTimeOffset.Now - _lastEndpointCheck < TimeSpan.FromSeconds(3)) return;
            _lastEndpointCheck = DateTimeOffset.Now;
            if (Fresh && CurrentReading is { CaseOpen: false, LeftInCase: true, RightInCase: true } && Identified(CurrentReading)) return;
            var endpoints = await GetAudioEndpointsCachedAsync(selected.ContainerId).WaitAsync(TimeSpan.FromSeconds(4));
            if (_exit || SelectedDevice?.Id != selected.Id || !AutoConnectOnRemoval || _connecting || _manualDisconnect) return;
            if (endpoints.Any(e => e.Active) && _autoOutputApplied) return;
            if (!endpoints.Any(e => e.Active)) _autoOutputApplied = false;
            await AutoConnectFromReadingAsync(CurrentReading, backgroundFallback: true);
        }
        catch (Exception ex) { if (!_exit) LogExperience("auto-connect-check " + ex.GetType().Name); }
        finally { _reconnectTickBusy = false; }
    }
    public Choice[] ConnectionChoices { get; } = { new("PC","电脑优先"), new("Smart","智能连接"), new("Manual","手动连接") };
    public string ConnectionMode
    {
        get => !AutoConnectOnRemoval ? "Manual" : _settings.SmartConnect ? "Smart" : "PC";
        set
        {
            if (value is not ("PC" or "Smart" or "Manual") || value == ConnectionMode) return;
            if (_autoInFlight) _connectionCancellation?.Cancel();
            _settings.SmartConnect = value=="Smart";
            _settings.AutoConnectOnRemoval = value!="Manual";
            _lastAutoConnect = default;
            _reconnectPower.ClearFailures();
            if (Fresh && CurrentReading is {} r && Identified(r)) _reconnectPower.Observe(r);
            Changed(); Changed(nameof(AutoConnectOnRemoval)); Changed(nameof(ConnectionHelp)); SaveSettings();
        }
    }
    public string ConnectionHelp => ConnectionMode switch
    {
        "Manual" => "仅显示电量与开盖弹窗，点击连接时才接入电脑。",
        "Smart" => "连续失败三次后暂停，重新开盖或取出耳机时再连接，减少与手机争用。",
        _ => "开盖或取出耳机时自动连接并切换声音输出。离线时降低重试频率。"
    };
    public bool AutoConnectOnRemoval { get => _settings.AutoConnectOnRemoval; set => ConnectionMode = value ? "PC" : "Manual"; }
    private async Task AutoConnectFromReadingAsync(AirPodsReading? reading, bool backgroundFallback = false, bool reopened = false)
    {
        if (_autoConnectDevice != SelectedDevice?.Id) { _autoConnectDevice = SelectedDevice?.Id; _autoOutputApplied = false; _lastAutoConnect = default; _reconnectPower.Reset(); }
        bool identified = reading is not null && Identified(reading) && Fresh;
        bool physicalTrigger = identified && (_reconnectPower.Observe(reading!) || reopened);
        if (identified && reading is { LeftInCase: true, RightInCase: true, CaseOpen: false })
        {
            _wakePending = false;
            if (_autoInFlight) _connectionCancellation?.Cancel();
            _autoOutputApplied = false;
            return;
        }
        if (physicalTrigger && _autoInFlight) { _wakePending = true; return; }
        if (physicalTrigger && (reopened || SelectedDevice?.IsConnected != true || _reconnectPower.Offline)) _autoOutputApplied = false;
        if (!physicalTrigger && !_reconnectPower.AllowBackground(_settings.SmartConnect)) return;
        if (!_reconnectPower.CanTry(DateTimeOffset.Now - _lastAutoConnect, physicalTrigger)) return;
        if (physicalTrigger) _lastAutoConnect = default;
        if (_qa || _exit || _aapConfigurationBusy || _profileBusy || _manualDisconnect || !PodBridge.Protocol.AutoReconnectPolicy.CanStart(AutoConnectOnRemoval, _connecting, _autoOutputApplied,
            SelectedDevice?.ContainerId is not null, backgroundFallback, identified, reading?.CaseOpen,
            reading?.LeftInCase, reading?.RightInCase, DateTimeOffset.Now - _lastAutoConnect)) return;
        string? target = SelectedDevice?.Id;
        _lastAutoConnect = DateTimeOffset.Now;
        LogExperience(backgroundFallback ? "auto-connect-background" : reading?.CaseOpen == true ? "auto-connect-case-open" : "auto-connect-earbud-removed");
        ActivityText = "正在自动连接你的 AirPods…";
        _autoInFlight = true;
        ConnectionResult result;
        try { result = await ConnectSelectedAsync(automatic: true, passive: backgroundFallback && !physicalTrigger && !identified); }
        finally { _autoInFlight = false; }
        bool pending = _wakePending;
        _wakePending = false;
        if (_exit || SelectedDevice?.Id != target || _manualDisconnect || !AutoConnectOnRemoval) return;
        _autoOutputApplied = result.Applied && !_reconnectPower.ClosedCase;
        _reconnectPower.Result(_autoOutputApplied);
        ActivityText = _settings.SmartConnect && _reconnectPower.Offline
            ? "智能连接已暂停，重新开盖、取出耳机或点击连接即可重试。" : result.Message;
        LogExperience("auto-connect-result " + result.Message);
        if (!_autoOutputApplied && pending && Fresh && CurrentReading is { } latest && Identified(latest))
        {
            await AutoConnectFromReadingAsync(latest, reopened: true);
            return;
        }
        // With both AirPods out, their broadcaster cannot report a reliable lid.
        // Complete the connection card after success instead of leaving it stuck.
        if (_autoOutputApplied && reading is { LeftInCase: false, RightInCase: false })
        {
            var popup = _batteryPopup;
            await Task.Delay(1800);
            if (!_exit && _casePopup && ReferenceEquals(popup, _batteryPopup)) DismissCasePopup("connection-complete");
        }
    }
    private CancellationTokenSource? _connectionCancellation;
    private async Task<string> ConnectSelectedAsync()
    {
        var target = SelectedDevice?.Id;
        var result = await ConnectSelectedAsync(false);
        if (result.Applied && SelectedDevice?.Id == target) _reconnectPower.Result(true);
        return result.Message;
    }
    private async Task<ConnectionResult> ConnectSelectedAsync(bool automatic, bool passive = false)
    {
        if (_qa) return "演示模式不连接设备。";
        if (_connecting) return "正在连接，请稍候。";
        var selected = SelectedDevice;
        if (selected is null) { ShowWindow(); OpenPairing(); return "请在配对窗口选择你的耳机。"; }
        if (string.IsNullOrWhiteSpace(selected.ContainerId)) return "尚未取得耳机音频设备信息，请刷新后重试。";
        if (automatic && (!AutoConnectOnRemoval || _manualDisconnect)) return "自动连接已暂缓。";
        if (!automatic) _manualDisconnect = false;
        _connecting = true;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _connectionCancellation = cancellation; cancellation.CancelAfter(TimeSpan.FromSeconds(35));
        try
        {
            var endpoints = await BluetoothAudioReconnect.EnumerateAsync(selected.ContainerId).WaitAsync(TimeSpan.FromSeconds(8));
            bool wasActive = endpoints.Any(e => e.Active);
            if (!wasActive)
            {
                if (_exit || SelectedDevice?.Id != selected.Id) return "所选耳机已改变，未发送连接请求。";
                var request = await BluetoothAudioReconnect.RequestAsync(selected.ContainerId, cancellationToken: cancellation.Token).WaitAsync(TimeSpan.FromSeconds(12));
                LogExperience($"connect-request matched={request.MatchedFilters} accepted={request.AcceptedFilters} errors={string.Join(',', request.Errors)}");
                if (request.AcceptedFilters == 0) return request.MatchedFilters == 0 ? "未找到这副耳机的音频端点；首次使用请先配对。" : "Windows 未接受连接请求：" + string.Join(", ", request.Errors);
            }
            for (int attempt = 0; attempt < 12; attempt++)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (_exit || SelectedDevice?.Id != selected.Id || automatic && (!AutoConnectOnRemoval || _manualDisconnect)) return "已停止等待：连接条件已改变。";
                endpoints = await BluetoothAudioReconnect.EnumerateAsync(selected.ContainerId).WaitAsync(TimeSpan.FromSeconds(5));
                var active = endpoints.FirstOrDefault(e => e.Active);
                if (active is not null)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (_exit || SelectedDevice?.Id != selected.Id) return "所选耳机已改变，未切换输出。";
                    var output = await _windows.ApplyOutputAsync(active.Id, cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (_exit || SelectedDevice?.Id != selected.Id) return "所选设备已改变。";
                    if (!output.Applied) return "耳机已连接，但声音输出未切换。" + output.Message;
                    string result = output.Message;
                    _endpointCacheTask = null;
                    _autoOutputApplied = true;
                    if (!wasActive && UseConnectionVolume && !_exit && SelectedDevice?.Id == selected.Id)
                    {
                        try { await AudioEndpointControl.SetVolumeAsync(active.Id, ConnectionVolume).WaitAsync(TimeSpan.FromSeconds(3), cancellation.Token); }
                        catch (Exception ex) { result += " 默认音量未应用：" + ex.Message; }
                    }
                    LogExperience("audio-connected-active-endpoint wasActive=" + wasActive + " elapsedMs=" + elapsed.ElapsedMilliseconds);
                    _ = RefreshDevicesAsync(); _ = RefreshAudioAsync();
                    ActivityText = result;
                    return new(true, "耳机音频已连接。" + result);
                }
                if ((!passive || _wakePending) && attempt is 3 or 8)
                {
                    var retry = await BluetoothAudioReconnect.RequestAsync(selected.ContainerId, cancellationToken: cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5));
                    LogExperience($"connect-retry accepted={retry.AcceptedFilters} elapsedMs={elapsed.ElapsedMilliseconds}");
                }
                await Task.Delay(attempt < 3 ? 250 : 500, cancellation.Token);
            }
            return automatic ? "已发送连接请求，尚未接通；稍后将自动重试。" : "已发送连接请求，尚未接通。";
        }
        catch (TimeoutException) { return "Windows 连接请求尚未完成，请稍后重试。"; }
        catch (OperationCanceledException) { return "连接等待已取消。"; }
        catch (Exception ex) { return "连接未完成：" + ex.Message; }
        finally { cancellation.Cancel(); _connectionCancellation = null; _connecting = false; }
    }
    private void LogExperience(string message)
    {
        if (_qa) return;
        try
        {
            System.IO.Directory.CreateDirectory(SettingsStore.DataDirectory);
            string path = System.IO.Path.Combine(SettingsStore.DataDirectory, "experience.log");
            if (System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length > 128 * 1024) System.IO.File.WriteAllText(path, "");
            System.IO.File.AppendAllText(path, DateTimeOffset.Now.ToString("O") + " " + message + Environment.NewLine);
        }
        catch (System.IO.IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    private void OpenPairing()
    {
        if (_qa) return;
        if (_pairingWindow?.IsVisible == true) { _pairingWindow.Activate(); return; }
        _pairingWindow = new PairingWindow { Owner = this };
        _pairingWindow.Paired += async () => await RefreshDevicesAsync();
        _pairingWindow.Closed += (_, _) => _pairingWindow = null;
        _pairingWindow.Show();
    }
    private async Task AdjustHeadphoneVolumeAsync(string action)
    {
        if (_qa || _exit || SelectedDevice?.IsConnected != true || SelectedDevice.ContainerId is null) return;
        var selected = SelectedDevice;
        try
        {
            string? endpoint = await AudioEndpointControl.FindPreferredRenderEndpointAsync(selected.ContainerId);
            if (endpoint is null) { ActivityText = "未找到唯一的耳机音频输出。"; return; }
            var state = await AudioEndpointControl.ReadAsync(endpoint);
            if (_exit || SelectedDevice?.Id != selected.Id) return;
            if (action == "mute") await AudioEndpointControl.SetMuteAsync(endpoint, !state.Muted);
            else await AudioEndpointControl.SetVolumeAsync(endpoint, Math.Clamp(state.VolumePercent + (action == "volume-up" ? 5 : -5), 0, 100));
            ActivityText = "耳机音量已更新。";
        }
        catch (Exception ex) { ActivityText = "耳机音量未更改：" + ex.Message; }
    }
    public Choice[] ThemeChoices { get; } = { new("System", "跟随系统主题"), new("Light", "浅色"), new("Dark", "深色") };
    public Choice[] PositionChoices { get; } = { new("BottomRight", "右下角"), new("BottomLeft", "左下角"), new("TopRight", "右上角"), new("TopLeft", "左上角"), new("TopCenter", "顶部中央"), new("BottomCenter", "底部中央"), new("Center", "屏幕中央") };
    public Choice[] SizeChoices { get; } = { new("Small", "小"), new("Medium", "中"), new("Large", "大") };
    public string Theme { get => _settings.Theme; set { _settings.Theme = value; Changed(); ApplyTheme(); SaveSettings(); } }
    public string PopupPosition { get => _settings.PopupPosition; set { _settings.PopupPosition = value; Changed(); SaveSettings(); } }
    public string PopupSize { get => _settings.PopupSize; set { _settings.PopupSize = value; Changed(); SaveSettings(); } }
    public int PopupDuration { get => _settings.PopupDuration; set { _settings.PopupDuration = Math.Clamp(value, 2, 30); Changed(); SaveSettings(); } }
    public bool Animations { get => _settings.Animations; set => SetOption(Animations, value, () => _settings.Animations = value, nameof(Animations)); }
    public bool StartWithWindows
    {
        get { try { return !_qa && StartupRegistration.IsEnabled(); } catch { return false; } }
        set { if (_qa) return; try { StartupRegistration.SetEnabled(value); Changed(); ActivityText = value ? "已启用当前用户开机启动。" : "已关闭开机启动。"; } catch (Exception ex) { ActivityText = "启动设置未更改：" + ex.Message; Changed(); } }
    }
    public bool UseConnectionVolume { get => _settings.UseConnectionVolume; set => SetOption(UseConnectionVolume, value, () => _settings.UseConnectionVolume = value, nameof(UseConnectionVolume)); }
    public int ConnectionVolume { get => _settings.ConnectionVolume; set { _settings.ConnectionVolume = Math.Clamp(value, 0, 100); Changed(); SaveSettings(); } }
    private bool IsDarkTheme()
    {
        if (Theme != "System") return Theme == "Dark";
        try { using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"); return key?.GetValue("AppsUseLightTheme") is int number && number == 0; }
        catch { return false; }
    }
    private void SystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs args) => Ui(() => { if (Theme == "System") ApplyTheme(); });
    private void ApplyTheme()
    {
        bool dark = IsDarkTheme();
        void Brush(string name, string light, string night) => Resources[name] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : light));
        Brush("WindowBackground", "#F3F6F8", "#202020"); Brush("SidebarBackground", "#EDF2F5", "#252525");
        Brush("Surface", "#FFFFFF", "#2D2D2D"); Brush("Text", "#20292F", "#F4F4F4");
        Brush("Muted", "#56636D", "#C0C0C0"); Brush("Line", "#DCE2E7", "#484848");
        Brush("Accent", "#526774", "#9EDBE2"); Brush("Selection", "#DFE7EB", "#3B4A4D");
        Brush("AccentText", "#FFFFFF", "#17262B");
        Brush("SelectionText", "#20292F", "#F4F4F4");
        ApplyTray();
    }
    private PopupSnapshot PopupData(bool preview) => new(DeviceName,
        _developerMode ? BatterySourceText : preview ? "弹窗预览" : _connecting ? "正在连接…" : SelectedDevice?.IsConnected == true ? "已连接" : "未连接",
        LeftBatteryText, RightBatteryText, CaseBatteryText, CaseOpen: !_popupPolicy.IsStablyClosed, IsPreview: preview, Artwork: DeviceArtwork);
    private void OpenBatteryPopup(bool preview)
    {
        if (_batteryPopup is { IsVisible: true, IsDismissing: false } existing)
        {
            _casePopup |= !preview;
            existing.Update(PopupData(!_casePopup));
            if (_casePopup) _casePopupTimer.Start();
            return;
        }
        Enum.TryParse<PodBridge.Views.PopupPosition>(PopupPosition, out var position);
        Enum.TryParse<PodBridge.Views.PopupSize>(PopupSize, out var size);
        var popup = new BatteryPopupWindow(PopupData(preview), new PopupOptions(Position: position,
            Theme: IsDarkTheme() ? PopupTheme.Dark : PopupTheme.Light, Size: size, DurationSeconds: PopupDuration, Animate: Animations), this,
            actionLabel: SelectedDevice is null ? "配对耳机" : SelectedDevice.IsConnected ? "使用耳机播放" : "连接", action: ConnectSelectedAsync);
        _batteryPopup = popup;
        _casePopup = !preview;
        popup.Closed += (_, _) =>
        {
            // An old fade-out must not clear a newer reopening's window reference.
            if (!ReferenceEquals(_batteryPopup, popup)) return;
            _batteryPopup = null; _casePopup = false; _casePopupTimer.Stop();
        };
        popup.Show();
        if (_casePopup) _casePopupTimer.Start();
        LogExperience(preview ? "popup-preview" : "popup-open-case");
    }
}
