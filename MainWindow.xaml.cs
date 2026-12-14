using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PodBridge.Protocol;
using PodBridge.Services;

namespace PodBridge;

public sealed class CandidateView : INotifyPropertyChanged
{
    public AirPodsReading Reading { get; private set; }
    public ulong Address => Reading.AdvertisementAddress;
    public string DisplayName => $"{Reading.ModelName} · {Reading.Rssi} dBm · {Address:X12}";
    public CandidateView(AirPodsReading reading) => Reading = reading;
    public void Update(AirPodsReading reading) { Reading = reading; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName))); }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly bool _qa;
    private readonly bool _exitAfterQa;
    private readonly bool _developerMode;
    private readonly bool _startInTray;
    internal bool IsDemo => _qa;
    public Visibility DeveloperVisibility => _developerMode ? Visibility.Visible : Visibility.Collapsed;
    public string SidebarStatus => _developerMode ? ScanStatus : _qa ? "演示模式" : _connecting ? "正在连接耳机…" : SelectedDevice?.IsConnected == true ? "耳机已连接" : "后台运行 · 等待耳机";
    private readonly SettingsStore _store;
    private UserSettings _settings;
    private readonly BluetoothMonitor _bluetooth = new();
    private readonly WindowsIntegration _windows = new();
    private readonly AapMonitor _aap = new();
    private readonly AutomationPolicy _automation = new();
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _reconnectTimer;
    private readonly DispatcherTimer _recoveryTimer;
    private readonly RecoverySupervisor _recovery = new();
    private bool _selectingInventory;
    private bool? _inventoryReportedReady;
    private bool _identifiedSinceScan;
    private bool _refreshingDevices, _inventoryBusy, _refreshingAudio;
    private readonly CancellationTokenSource _lifetime = new();
    private DesktopShell? _shell;
    private bool _exit, _ready, _scanning, _timerBusy;
    private DateTimeOffset _scanStarted;
    private ulong? _boundAddress;
    private string? _boundDeviceId;
    private bool? _previousCaseOpen;
    private bool? _previousConnected;
    private readonly LowBatteryPolicy _lowBattery = new();
    private int? _caseBattery;
    private DateTimeOffset? _caseAt;
    private DateTimeOffset _lastInventoryRefresh;
    private long _contextGeneration;
    private long _voiceGeneration;
    private bool _voiceBaselineReady;
    private string _preciseStatus = "精确电量未启动。需要已绑定 AAP 驱动。";
    private readonly Dictionary<byte, (int Percent, byte Status, DateTimeOffset At)> _preciseComponents = new();
    private byte? _leftComponent;
    private string? _preciseContainer;
    private string _selectedPage = "Headphones", _scanStatus = "准备扫描", _bannerText = "打开盒盖查看电量，取出耳机后自动连接。", _activityText = "就绪。", _hotkeyText;
    private PairedDevice? _selectedDevice;
    private CandidateView? _selectedCandidate;
    private AudioOutput? _selectedAudioOutput;

    public MainWindow(bool qa = false, bool exitAfterQa = false, bool developerMode = false, bool startInTray = false)
    {
        _qa = qa;
        _exitAfterQa = exitAfterQa;
        _developerMode = developerMode;
        _startInTray = startInTray;
        _store = new SettingsStore(qa);
        _settings = _store.Load(); _hotkeyText = _settings.HotkeyText;
        InitializeHotkeys();
        if (qa || !startInTray && !StartMinimized) EnsureControlCenter();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += SystemPreferenceChanged;
        _bluetooth.ReadingReceived += OnReading;
        _bluetooth.StatusChanged += status => Ui(() => { ScanStatus = status; if (!_qa) LogExperience("ble-status " + status); });
        _aap.StatusChanged += status => Ui(() => { PreciseStatus = status; RefreshLabels(); RefreshPreciseLabels(); });
        _aap.BatteryReceived += snapshot => Ui(() => ApplyPreciseReading(snapshot));
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += TimerTick;
        _reconnectTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _reconnectTimer.Tick += FastReconnectTick;
        _recoveryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _recoveryTimer.Tick += RecoveryTick;
        if (!_qa) Microsoft.Win32.SystemEvents.SessionSwitch += SessionChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged += PowerModeChanged;
        _casePopupTimer.Tick += CasePopupTick;
        Loaded += LoadedWindow;
        IsVisibleChanged += (_, _) => { if (_ready && IsVisible) { RefreshLabels(); RefreshPreciseLabels(); UpdateDashboard(); } else if (_controlCenterReady && !IsVisible) BatteryPlot.Release(); };
        Closing += WindowClosing;
        StateChanged += (_, _) => { if (!_qa && MinimizeToTray && WindowState == WindowState.Minimized) Hide(); };
    }
    private bool _controlCenterReady;
    private void EnsureControlCenter()
    {
        if (_controlCenterReady) return;
        InitializeComponent();
        _controlCenterReady = true;
        DataContext = this;
        ApplyTheme();
        if (_ready && !_qa) { LoadAapHistory(); _ = LoadVoicesAsync(); _ = RefreshAudioAsync(); }
    }
    internal void StartApplication()
    {
        if (_controlCenterReady) Show();
        else LoadedWindow(this, new RoutedEventArgs());
    }
    private void Ui(Action action)
    {
        if (_exit || Dispatcher.HasShutdownStarted) return;
        if (Dispatcher.CheckAccess()) action(); else Dispatcher.BeginInvoke(action);
    }
    private async void LoadedWindow(object sender, RoutedEventArgs args)
    {
        if (_ready) return; _ready = true;
        if (_qa)
        {
            LoadQa(); await CaptureQaAsync(); if (_exitAfterQa) ExitApp(); return;
        }
        // Start recovery BEFORE any WinRT query: cold-boot failures must not prevent future retries.
        _scanning = true; _scanStarted = DateTimeOffset.Now;
        _timer.Start(); _reconnectTimer.Start(); _recoveryTimer.Start();
        if (IsVisible && (StartMinimized || _startInTray) && !_qa) Hide();
        LogExperience("runtime-start " + VersionText);
        _locked=SessionLock.Read()??false;
        LogExperience("initial-lock="+_locked);
        StartRenderEvents();
        _ = RecoverPlayerAsync();
        var initialRecovery = RunRecoveryAsync();
        if (CheckForUpdates) _ = CheckReleaseAsync(false);
        try
        {
            _shell = new DesktopShell(this, ShowWindow, () => ShowBatteryPopup(false), ExitApp, () => _ = RunManualMediaAsync("toggle"));
            _shell.SetActionHandler("quick", ShowQuickPanel);
            _shell.ApplyHotkey(HotkeyText, out string result); ActivityText = result;
            foreach (var action in new[] { "previous", "next" })
                _shell.SetActionHandler(action, () => _ = RunManualMediaAsync(action));
            foreach (var action in new[] { "mute", "volume-up", "volume-down" })
                _shell.SetActionHandler(action, () => _ = AdjustHeadphoneVolumeAsync(action));
            ApplyTray();
        }
        catch (Exception error) { LogExperience("desktop-init-error " + error.GetType().Name); }
        try { await InitializeFeaturesAsync(); ApplyAllHotkeys(); }
        catch (Exception error) { LogExperience("optional-features-init-error " + error.GetType().Name); }
        if (_store.LoadWarning is not null) BannerText = _store.LoadWarning;
        await initialRecovery;
        if (!_exit && _controlCenterReady) await RefreshAudioAsync();
    }
    public ObservableCollection<PairedDevice> Devices { get; } = new();
    public ObservableCollection<CandidateView> Candidates { get; } = new();
    public ObservableCollection<AudioOutput> AudioOutputs { get; } = new();
    public PairedDevice? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (_refreshingDevices) return;
            bool different = _selectedDevice?.Id != value?.Id;
            if (different && _selectedDevice is not null && _ready) CaptureDevicePreferences();
            _selectedDevice = value;
            if (different)
            {
                _pendingNotice=null; _charge.Flush();
                _charge=new ChargingPolicy(!_qa && value!=null ? Path.Combine(SettingsStore.DataDirectory,$"charge-{value.BluetoothAddress:X12}.json") : null);
                ChargeStatus="等待新的充电记录"; Changed(nameof(ChargeStatus));
                _history.Flush();
                _history = !_qa && value is not null ? new BatteryHistory(Path.Combine(SettingsStore.DataDirectory, $"levels-{value.BluetoothAddress:X12}.json")) : new BatteryHistory();
                Changed(nameof(HistoryText)); UpdateDashboard();
                _nextKeyLookup = default;
                _lowBatteryWindow?.Close();
                _batteryPopup?.Close();
                LastBatteryAlert = "";
                Changed(nameof(LastBatteryAlert));
                LoadDeviceArtwork();
            }
            if (different) { HandsFreeStatus = "点击查询，查看所选耳机的 Windows 免提服务状态。"; Changed(nameof(CanManageBluetoothProfiles)); }
            if (different && value is not null) RestoreDevicePreferences(value);
            if (different && _controlCenterReady) LoadAapHistory();
            if (different) { _earbudPower.Reset(); _idlePause?.Cancel(); _seenWorn=false; _lastProcessed=null; _lastStateProbe=default; ClearAudioSession(); _connectionCancellation?.Cancel(); _manualDisconnect = false; _wakePending = false; _endpointCacheTask = null; _autoOutputApplied = false; _reconnectPower.Reset(); _timing.Reset(); _ownedMediaSession = null; _ownedMediaDevice = null; _ = _keepAlive.StopAsync(); ClearBinding(); _popupPolicy.Reset(); _previousConnected = value?.IsConnected; if (value is not null || !_selectingInventory) _settings.SelectedDeviceId = value?.Id; SaveSettings(); }
            if (different)
            {
                _aap.Stop(); _preciseComponents.Clear(); _preciseContainer = null; _leftComponent = null;
                _bluetooth.SetProximityKeys(null);
                PreciseStatus = "精确电量未启动；可使用已读取的广播密钥或 AAP 接口。";
                if (!_qa && value is not null)
                {
                    var vault = new ProximityKeyStore();
                    if (vault.TryLoad(value.BluetoothAddress, out var profile, out _) && profile is not null)
                    {
                        using (profile) _bluetooth.SetProximityKeys(profile);
                        PreciseStatus = "已加载所选耳机的广播密钥；BLE 实验解码可读取整数电量，无需启动 AAP 驱动。";
                        BannerText = "已准备好识别你的耳机。打开盒盖查看电量，取出后自动连接。";
                    }
                }
                RefreshPreciseLabels();
            }
            Changed(); RefreshLabels();
        }
    }
    public CandidateView? SelectedCandidate
    {
        get => _selectedCandidate;
        set
        {
            if (_selectedCandidate == value) return;
            bool sameIdentity = ReadingIdentity.SameSelectedDevice(_selectedCandidate?.Reading, value?.Reading, SelectedDevice?.BluetoothAddress);
            _selectedCandidate = value;
            if (!sameIdentity) ClearBinding();
            Changed(); RefreshLabels();
        }
    }
    public AudioOutput? SelectedAudioOutput { get => _selectedAudioOutput; set { _selectedAudioOutput = value; Changed(); } }
    private void ClearBinding()
    {
        ++_contextGeneration;
        _windows.CancelSpeech();
        _boundAddress = null; _boundDeviceId = null; _previousCaseOpen = null;
        _caseBattery = null; _caseAt = null; _automation.Reset(); _earVolume.Reset(); _outputRouting.Reset();
    }
    public string SelectedPage { get => _selectedPage; set { _selectedPage = value; Changed(); foreach (string property in PageProperties) Changed(property); if (_controlCenterReady) { PageScroll.ScrollToTop(); if (value=="Battery") UpdateDashboard(); else BatteryPlot.Release(); } } }
    private static readonly string[] PageProperties = { nameof(HeadphonesVisibility), nameof(BatteryVisibility), nameof(GeneralVisibility), nameof(HotkeysVisibility), nameof(PreferencesVisibility), nameof(SupportVisibility) };
    public Visibility HeadphonesVisibility => PageVisible("Headphones");
    public Visibility GeneralVisibility => PageVisible("General");
    public Visibility HotkeysVisibility => PageVisible("Hotkeys");
    public Visibility PreferencesVisibility => PageVisible("Preferences");
    public Visibility SupportVisibility => PageVisible("Support");
    private Visibility PageVisible(string page) => SelectedPage == page ? Visibility.Visible : Visibility.Collapsed;
    public string ScanStatus { get => _scanStatus; private set { _scanStatus = value; Changed(); Changed(nameof(SidebarStatus)); } }
    public string BannerText { get => _bannerText; private set { _bannerText = value; Changed(); } }
    public string ActivityText { get => _activityText; private set { _activityText = value; Changed(); } }
    public string PreciseStatus { get => _preciseStatus; private set { _preciseStatus = value; Changed(); } }
    public string Precise02Text => PreciseText(2);
    public string Precise04Text => PreciseText(4);
    public string PreciseCaseText => PreciseText(8);
    public string PreciseMappingText => _leftComponent is null ? "左右组件待实物校准：将左耳放回盒中、右耳取出，确认哪个组件显示充电，然后指定左耳。"
        : $"本次会话校准：0x{_leftComponent:X2} 为左耳，0x{(_leftComponent == 2 ? 4 : 2):X2} 为右耳。";
    private bool PreciseFresh(byte component) => !_qa && _aap.IsRunning && SameContainer(_preciseContainer, SelectedDevice?.ContainerId)
        && _preciseComponents.TryGetValue(component, out var value) && value.Status is 1 or 2 && DateTimeOffset.Now - value.At <= TimeSpan.FromMinutes(2);
    private string PreciseText(byte component)
    {
        if (!_preciseComponents.TryGetValue(component, out var value)) return "—";
        string status = value.Status switch { 1 => "充电", 2 => "使用中", 4 => "已断开", _ => "状态未知" };
        return $"{value.Percent}% · {(PreciseFresh(component) ? status : "上次已知")} · {value.At.LocalDateTime:HH:mm:ss}";
    }
    private void RefreshPreciseLabels()
    {
        if (_ready && !IsVisible && !_qa) return;
        foreach (string name in new[] { nameof(Precise02Text), nameof(Precise04Text), nameof(PreciseCaseText), nameof(PreciseMappingText) }) Changed(name);
    }
    private void ApplyPreciseReading(AapBatterySnapshot snapshot)
    {
        if (_exit || SelectedDevice is null || !SameContainer(snapshot.ContainerId, SelectedDevice.ContainerId)) return;
        _preciseContainer = snapshot.ContainerId;
        void Add(byte component, int? level, byte? state)
        {
            if (level is not null && state is not null) _preciseComponents[component] = (level.Value, state.Value, snapshot.ReceivedAt);
        }
        Add(2, snapshot.Component02, snapshot.Status02); Add(4, snapshot.Component04, snapshot.Status04); Add(8, snapshot.CaseBattery, snapshot.CaseStatus);
        PreciseStatus = "已收到 AAP 整数电量通知 · 1% 步进 · 容器已匹配";
        RefreshPreciseLabels(); RefreshLabels();
        if (!_qa && _aap.IsRunning)
            NotifyLowBattery(_lowBattery.ObserveAap(snapshot, SelectedDevice, _leftComponent, _settings, DateTimeOffset.Now));
    }
    private AirPodsReading? CurrentReading => SelectedCandidate?.Reading;
    private bool Fresh => CurrentReading is { } r && DateTimeOffset.Now - r.ReceivedAt <= TimeSpan.FromSeconds(8) && DateTimeOffset.Now >= r.ReceivedAt.AddMilliseconds(-500)
        && (r.BoundDeviceAddress is null || r.BoundDeviceAddress == SelectedDevice?.BluetoothAddress);
    private bool Identified(AirPodsReading reading) => SelectedDevice is not null && reading.BoundDeviceAddress == SelectedDevice.BluetoothAddress;
    private bool Bound => SelectedDevice is not null && CurrentReading is not null && (Identified(CurrentReading) || (_boundDeviceId == SelectedDevice.Id && _boundAddress == CurrentReading.AdvertisementAddress));
    private bool DisplayFresh => Fresh && CurrentReading is { } reading && (Identified(reading) || (_qa && Bound));
    public string DeviceName => SelectedDevice?.Name ?? "添加你的耳机";
    public string ConnectionText => SelectedDevice is null ? "尚未选择配对设备" : SelectedDevice.IsConnected ? "已连接" : "未连接";
    public string BatterySourceText => _leftComponent is not null && PreciseFresh(_leftComponent.Value) ? "AAP · 1% 步进（已实物校准）"
        : CurrentReading is null || (!Identified(CurrentReading) && !_qa) ? "等待所选耳机的身份匹配广播" : DisplayFresh ? CurrentReading.BatteryResolutionPercent == 1 ? "BLE 加密电量 · 1% 步进（实验解码）" : "BLE 广播 · 10% 步进" : "上次接收已过期";
    public string LeftBatteryText => _leftComponent is not null && PreciseFresh(_leftComponent.Value) ? Percent(_preciseComponents[_leftComponent.Value].Percent, _preciseComponents[_leftComponent.Value].Status == 1)
        : DisplayFresh ? Percent(CurrentReading?.LeftBattery, CurrentReading?.LeftCharging) : "—";
    public string RightBatteryText => _leftComponent is not null && PreciseFresh((byte)(_leftComponent == 2 ? 4 : 2)) ? Percent(_preciseComponents[(byte)(_leftComponent == 2 ? 4 : 2)].Percent, _preciseComponents[(byte)(_leftComponent == 2 ? 4 : 2)].Status == 1)
        : DisplayFresh ? Percent(CurrentReading?.RightBattery, CurrentReading?.RightCharging) : "—";
    public string CaseBatteryText => PreciseFresh(8) ? Percent(_preciseComponents[8].Percent, _preciseComponents[8].Status == 1)
        : DisplayFresh && CurrentReading?.CaseBattery is not null ? Percent(CurrentReading.CaseBattery, CurrentReading.CaseCharging)
        : _caseBattery is not null && _caseAt is not null ? $"{_caseBattery}% · 上次已知" : "—";
    private bool CaseIsHistorical => !PreciseFresh(8) && !(DisplayFresh && CurrentReading?.CaseBattery is not null)
        && _caseBattery != null && _caseAt != null;
    public string QuickCaseLabel => CaseIsHistorical ? "充电仓 · 上次" : "充电仓";
    public string QuickCaseLevel => CaseIsHistorical ? $"{_caseBattery}%" : CaseBatteryText;
    public string LastSeenText => CurrentReading is null ? "尚未收到广播。请打开盒盖并靠近电脑。" : $"更新于 {CurrentReading.ReceivedAt.LocalDateTime:HH:mm:ss} · {CurrentReading.ModelName} · {CurrentReading.Rssi} dBm";
    public string AttributionText => CurrentReading is { BatteryResolutionPercent: 1 } precise && precise.BoundDeviceAddress == SelectedDevice?.BluetoothAddress
        ? "所选耳机的身份密钥已匹配当前广播；整数电量来自加密广播，未作插值。"
        : Bound ? "已手动关联当前广播。随机地址变化后需重新选择；同型号附近设备仍可能混淆。"
        : CurrentReading is null ? "正在等待这副耳机的广播。打开盒盖并靠近电脑，无需手动选择广播。" : "当前广播尚未确认属于你的耳机；不会执行自动控制。";
    public string HotkeyText { get => _hotkeyText; set { _hotkeyText = value; Changed(); } }
    private static string Percent(int? value, bool? charging) => value is null ? "—" : $"{value}%{(charging == true ? " ⚡" : "")}";
    private bool _lastTrayFresh;
    private void RefreshLabels()
    {
        _lastTrayFresh=DisplayFresh;
        if (IsVisible || !_ready) Changed(nameof(SidebarStatus));
        if (IsVisible || _quickWindow?.IsVisible == true || !_ready)
            foreach (string property in new[] { nameof(DeviceName), nameof(ConnectionText), nameof(EstimateText), nameof(BatterySourceText), nameof(LeftBatteryText), nameof(RightBatteryText), nameof(CaseBatteryText), nameof(QuickCaseLabel), nameof(QuickCaseLevel), nameof(LastSeenText), nameof(AttributionText), nameof(CanManageBluetoothProfiles), nameof(CanManageBluetoothRadio), nameof(CanReadAapConfiguration), nameof(CanApplyAapMicrophone), nameof(AapHardwareControlsEnabled) }) Changed(property);
        _shell?.UpdateBattery(DisplayFresh ? CurrentReading?.LeftBattery : null, DisplayFresh ? CurrentReading?.RightBattery : null,
            DisplayFresh ? CurrentReading?.CaseBattery : null, DeviceName, DisplayFresh && (CurrentReading?.LeftCharging == true || CurrentReading?.RightCharging == true),
            DisplayFresh && CurrentReading?.CaseCharging == true);
        if (_batteryPopup?.IsVisible == true) _batteryPopup.Update(PopupData(false));
    }
    private void SetOption(bool old, bool value, Action set, string property)
    {
        if (old == value) return; set(); Changed(property); SaveSettings();
    }
    public bool ShowPopup { get => _settings.ShowPopup; set => SetOption(ShowPopup, value, () => _settings.ShowPopup = value, nameof(ShowPopup)); }
    private BatteryHistory _history = new();
    public string HistoryText => _history.Summary();
    public string EstimateText => DisplayFresh && CurrentReading is { } r ? _history.Estimate(r) : "等待实时电量";
    public bool TieredAlerts { get => _settings.TieredAlerts; set => SetOption(TieredAlerts,value,()=>_settings.TieredAlerts=value,nameof(TieredAlerts)); }
    public bool SkipChargingAlerts { get => _settings.SkipChargingAlerts; set => SetOption(SkipChargingAlerts,value,()=>_settings.SkipChargingAlerts=value,nameof(SkipChargingAlerts)); }
    public bool CriticalSound { get => _settings.CriticalSound; set => SetOption(CriticalSound,value,()=>_settings.CriticalSound=value,nameof(CriticalSound)); }
    public bool LowBatteryNotification { get => _settings.LowBatteryNotification; set => SetOption(LowBatteryNotification, value, () => _settings.LowBatteryNotification = value, nameof(LowBatteryNotification)); }
    public bool CaseBatteryNotification { get => _settings.CaseBatteryNotification; set => SetOption(CaseBatteryNotification, value, () => _settings.CaseBatteryNotification = value, nameof(CaseBatteryNotification)); }
    public int CaseBatteryThreshold { get => _settings.CaseBatteryThreshold; set { _settings.CaseBatteryThreshold = Math.Clamp(value, 5, 50); ApplyTray(); Changed(); SaveSettings(); } }
    public bool MinimizeToTray { get => _settings.MinimizeToTray; set => SetOption(MinimizeToTray, value, () => _settings.MinimizeToTray = value, nameof(MinimizeToTray)); }
    public bool StartMinimized { get => _settings.StartMinimized; set => SetOption(StartMinimized, value, () => _settings.StartMinimized = value, nameof(StartMinimized)); }
    public bool AutoEarDetection { get => _settings.AutoEarDetection; set { SetOption(AutoEarDetection, value, () => _settings.AutoEarDetection = value, nameof(AutoEarDetection)); ResetEarPolicies(); if (value && !Bound) ActivityText = "入耳控制等待识别你的耳机，并要求耳机是系统默认输出。"; } }
    public bool AutoPlayOnConnect { get => _settings.AutoPlayOnConnect; set => SetOption(AutoPlayOnConnect, value, () => _settings.AutoPlayOnConnect = value, nameof(AutoPlayOnConnect)); }
    public bool AutoPauseOnDisconnect { get => _settings.AutoPauseOnDisconnect; set => SetOption(AutoPauseOnDisconnect, value, () => _settings.AutoPauseOnDisconnect = value, nameof(AutoPauseOnDisconnect)); }
    public bool VoiceOver
    {
        get => _settings.VoiceOver;
        set
        {
            if (value && !_qa && !_windows.HasNotificationAccess()) { ActivityText = "请先点击申请通知访问，并按 Windows 返回的权限状态操作。"; Changed(); return; }
            if (VoiceOver == value) return;
            ++_voiceGeneration; _voiceBaselineReady = false;
            SetOption(VoiceOver, value, () => _settings.VoiceOver = value, nameof(VoiceOver));
            if (!value) _windows.CancelSpeech();
            else if (!_qa) SeedNotificationsAsync(_voiceGeneration);
        }
    }
    private async void SeedNotificationsAsync(long generation)
    {
        try { await _windows.ResetNotificationBaselineAsync(); if (!_exit && VoiceOver && generation == _voiceGeneration) _voiceBaselineReady = true; }
        catch (Exception ex) { if (!_exit && generation == _voiceGeneration) { ActivityText = "通知监听未开启：" + ex.Message; VoiceOver = false; } }
    }
    public int RssiThreshold { get => _settings.RssiThreshold; set { _settings.RssiThreshold = Math.Clamp(value, -100, -35); Changed(); SaveSettings(); } }
    public int LowBatteryThreshold { get => _settings.LowBatteryThreshold; set { _settings.LowBatteryThreshold = Math.Clamp(value, 5, 50); ApplyTray(); Changed(); SaveSettings(); } }
    private void SaveSettings() { if (!_ready || _exit) return; try { CaptureDevicePreferences(); _store.Save(_settings); } catch (Exception ex) { ActivityText = "保存失败：" + ex.Message; } }

    private AirPodsReading? _lastProcessed;
    private void OnReading(AirPodsReading reading) => Ui(() =>
    {
        if (!_scanning || reading.ReceivedAt < _scanStarted || reading.Rssi < RssiThreshold) return;
        if (!_developerMode && reading.BoundDeviceAddress!=null && Identified(reading))
        {
            if (BackgroundPolicy.Repeated(_lastProcessed,reading,RssiThreshold)) return;
            _lastProcessed=reading;
        }
        var candidate = Candidates.FirstOrDefault(c => c.Address == reading.AdvertisementAddress);
        if (candidate is null)
        {
            if (Candidates.Count >= 32)
            {
                var oldest = Candidates.Where(c => c != SelectedCandidate).OrderBy(c => c.Reading.ReceivedAt).FirstOrDefault();
                if (oldest is not null) Candidates.Remove(oldest); else return;
            }
            candidate = new CandidateView(reading); Candidates.Add(candidate);
            if (SelectedCandidate is null && _developerMode) SelectedCandidate = candidate;
        }
        else
        {
            if (reading.ReceivedAt < candidate.Reading.ReceivedAt) return;
            candidate.Update(reading);
        }
        // Follow this paired device across private-address rotations, even if a
        // different nearby advertisement was discovered first. Switching still
        // clears the user's automation binding through the normal setter.
        if (SelectedDevice is not null
            && reading.BoundDeviceAddress == SelectedDevice.BluetoothAddress)
        {
            SelectedCandidate = candidate;
            if (!_identifiedSinceScan)
            {
                _identifiedSinceScan = true;
                LogExperience("ble-target-identified " + reading.ModelName);
            }
        }
        if (candidate != SelectedCandidate) return;
        if (!Fresh) return;
        if (Identified(reading) && reading.CaseBattery is not null) { _caseBattery = reading.CaseBattery; _caseAt = reading.ReceivedAt; }
        bool opened = Bound && SelectedDevice is not null && _popupPolicy.Observe(SelectedDevice.BluetoothAddress, reading.CaseOpen, reading.ReceivedAt, DateTimeOffset.Now);
        ObserveManualDisconnect(reading);
        ObserveIdle(reading);
        _ = AutoConnectFromReadingAsync(reading, reopened: opened && Identified(reading));
        if (!_qa && _history.Observe(reading,SelectedDevice?.BluetoothAddress,DateTimeOffset.Now))
        { Changed(nameof(HistoryText)); UpdateDashboard(); }
        if (opened && ShowPopup && !_locked)
        {
            BannerText = "已识别你的 AirPods，开盖弹窗已显示。";
            ShowBatteryPopup(false);
        }
        if (Bound && reading.CaseOpen == false && _popupPolicy.IsStablyClosed) DismissCasePopup();
        _previousCaseOpen = reading.CaseOpen;
        RefreshLabels();
        if (AutoEarDetection) _ = RunEarControlAsync();
        if (!_qa)
        {
            if (!_locked) NotifyLowBattery(_lowBattery.Observe(reading, SelectedDevice?.BluetoothAddress, _settings, DateTimeOffset.Now));
            if (_charge.Observe(reading,SelectedDevice?.BluetoothAddress,_settings,DateTimeOffset.Now) is {} notice) NotifyCharge(notice);
        }
    });
    private Views.LowBatteryWindow? _lowBatteryWindow;
    public string LastBatteryAlert { get; private set; } = "";
    public string BatteryTestStatus { get; private set; } = "";
    private void NotifyLowBattery(string? levels, bool preview = false)
    {
        if (levels == null || _exit) return;
        string log = preview ? "battery-preview" : "low-battery";
        LogExperience(log + " requested " + levels);
        if (!preview)
        {
            LastBatteryAlert = $"最近提醒  {DateTime.Now:MM-dd HH:mm}  ·  {levels}";
            Changed(nameof(LastBatteryAlert));
            ActivityText = LastBatteryAlert;
            if (_lowBattery.Severity == 3 && CriticalSound) System.Media.SystemSounds.Exclamation.Play();
        }
        try
        {
            var popup = new Views.LowBatteryWindow(DeviceName, levels, preview, PopupPosition == "TopRight", preview ? 1 : _lowBattery.Severity);
            popup.ContentRendered += (_, _) =>
            {
                if (!popup.IsVisible) return;
                LogExperience(log + " rendered");
                if (preview)
                {
                    BatteryTestStatus = $"上次测试  {DateTime.Now:HH:mm:ss}  ·  已显示测试提醒";
                    Changed(nameof(BatteryTestStatus));
                }
            };
            popup.Closed += (_, _) =>
            {
                if (ReferenceEquals(_lowBatteryWindow, popup)) _lowBatteryWindow = null;
                LogExperience(log + " closed");
            };
            var previous = _lowBatteryWindow;
            popup.Show();
            _lowBatteryWindow = popup;
            previous?.Close();
        }
        catch (Exception error)
        {
            LogExperience(log + " fallback " + error.GetType().Name);
            if (preview)
            {
                BatteryTestStatus = "测试弹窗未能打开，请查看最近活动日志。";
                Changed(nameof(BatteryTestStatus));
            }
            _shell?.Notify(preview ? "低电量提醒 · 测试" : "低电量提醒", levels);
        }
    }
    private async Task StartScanAsync(CancellationToken cancellationToken = default)
    {
        EnsureSelectedKeys();
        _identifiedSinceScan = false;
        _lastProcessed=null; _scanStarted = DateTimeOffset.Now; _scanning = true;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        bounded.CancelAfter(TimeSpan.FromSeconds(6));
        await _bluetooth.StartAsync(bounded.Token).WaitAsync(bounded.Token);
    }
    private async void RecoveryTick(object? sender, EventArgs args) => await RunRecoveryAsync();
    private Task RunRecoveryAsync()
    {
        if (_qa || _exit || !_scanning || _aapConfigurationBusy || _profileBusy) return Task.CompletedTask;
        return _recovery.RunOnceAsync(async token =>
        {
            EnsureSelectedKeys();
            if (!_bluetooth.IsRunning)
            {
                LogExperience("ble-monitor-recover");
                _bluetooth.Stop();
                await StartScanAsync(token);
            }
        }, async token =>
        {
            var interval = TimeSpan.FromSeconds(BackgroundPolicy.InventorySeconds(SelectedDevice!=null,IsVisible,
                _autoOutputApplied && !_connecting,_reconnectPower.ClosedCase || _reconnectPower.Offline));
            if (DateTimeOffset.Now - _lastInventoryRefresh >= interval) await RefreshDevicesAsync(token);
        }, TimeSpan.FromSeconds(12), _lifetime.Token, LogExperience);
    }
    private void PowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs args)
    {
        if (args.Mode != Microsoft.Win32.PowerModes.Resume) return;
        Ui(() =>
        {
            if (_qa || _exit || !_scanning || _aapConfigurationBusy || _profileBusy) return;
            StartRenderEvents();
            _earbudPower.Reset(); _idlePause?.Cancel(); _seenWorn=false;
            LogExperience("runtime-resume");
            ClearAudioSession();
            _connectionCancellation?.Cancel(); _endpointCacheTask = null; _wakePending = false;
            _bluetooth.Stop(); _popupPolicy.Reset(); _reconnectPower.Reset(); _timing.Reset();
            _autoOutputApplied = false; _lastAutoConnect = default; _lastInventoryRefresh = default;
            _ = RunRecoveryAsync();
        });
    }
    private DateTimeOffset _nextKeyLookup;
    private void EnsureSelectedKeys()
    {
        if (_qa || _exit || SelectedDevice is not { } selected || _bluetooth.HasKeysFor(selected.BluetoothAddress)) return;
        if (DateTimeOffset.Now < _nextKeyLookup) return;
        _nextKeyLookup = DateTimeOffset.Now.AddSeconds(15);
        var vault = new ProximityKeyStore();
        if (vault.TryLoad(selected.BluetoothAddress, out var profile, out string reason) && profile is not null)
        {
            using (profile) _bluetooth.SetProximityKeys(profile);
            PreciseStatus = "已加载所选耳机的广播密钥，正在监听电量与盒盖状态。";
            LogExperience("ble-identity-keys-restored");
        }
        else LogExperience("ble-identity-keys-unavailable " + reason);
    }
    private async Task RefreshDevicesAsync(CancellationToken cancellationToken = default)
    {
        if (_inventoryBusy) return;
        _inventoryBusy = true;
        try
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
            bounded.CancelAfter(TimeSpan.FromSeconds(10));
            var devices = await _bluetooth.GetPairedDevicesAsync(bounded.Token).WaitAsync(bounded.Token);
            if (_exit || _aapConfigurationBusy) return;
            string? id = SelectedDevice?.Id ?? _settings.SelectedDeviceId;
            var nextSelected = PairedDeviceSelection.Resolve(devices, SelectedDevice, id);
            // ComboBox clearing must not transiently select null and cancel an
            // in-progress reconnect / discard the same device's identity keys.
            _refreshingDevices = true;
            try { Devices.Clear(); foreach (var device in devices) Devices.Add(device); if (nextSelected is not null && !Devices.Any(d => d.Id == nextSelected.Id)) Devices.Add(nextSelected); }
            finally { _refreshingDevices = false; }
            _selectingInventory = true;
            try { SelectedDevice = nextSelected; } finally { _selectingInventory = false; }
            EnsureSelectedKeys();
            _lastInventoryRefresh = DateTimeOffset.Now;
            bool ready = SelectedDevice is { } current && devices.Any(device => device.Id == current.Id);
            if (_inventoryReportedReady != ready)
            {
                _inventoryReportedReady = ready;
                LogExperience("device-inventory ready=" + ready + " identityKeys=" + (SelectedDevice is { } peer && _bluetooth.HasKeysFor(peer.BluetoothAddress)));
            }
            ActivityText = devices.Count == 0 ? "尚未找到已配对蓝牙设备。请在 Windows 中先完成配对。" : $"已读取 {devices.Count} 个配对设备。";
        }
        catch (Exception ex) { if (!_exit) { ActivityText = "设备读取失败，保留原清单：" + ex.Message; LogExperience("device-refresh-error " + ex); } }
        finally { _inventoryBusy = false; }
    }
    private async Task RefreshAudioAsync()
    {
        try
        {
            var outputs = await _windows.GetAudioOutputsAsync().WaitAsync(TimeSpan.FromSeconds(8));
            if (_exit) return;
            string? previous = SelectedAudioOutput?.Id;
            _refreshingAudio = true;
            try { AudioOutputs.Clear(); foreach (var output in outputs) AudioOutputs.Add(output); }
            finally { _refreshingAudio = false; }
            Changed(nameof(AlternateOutputId));
            SelectedAudioOutput = outputs.FirstOrDefault(o => o.Id == previous) ?? outputs.FirstOrDefault(o => o.IsDefault) ?? outputs.FirstOrDefault();
        }
        catch (Exception ex) { if (!_exit) ActivityText = "音频输出读取失败：" + ex.Message; }
    }
    private RenderWake? _renderEvents;
    private DateTimeOffset _lastStateProbe;
    private int _eventQueued;
    private void StartRenderEvents()
    {
        _renderEvents?.Dispose();
        _renderEvents=new RenderWake(() =>
        {
            if (Interlocked.Exchange(ref _eventQueued,1)!=0) return;
            Ui(async () =>
            {
                await Task.Delay(100);
                Interlocked.Exchange(ref _eventQueued,0);
                if (_exit || _aapConfigurationBusy || _profileBusy) return;
                _lastStateProbe=_lastEndpointCheck=default;
                _endpointCacheTask=null;
                if (_connecting) { _renderWake?.Pulse(); return; }
                TimerTick(null,EventArgs.Empty);
                FastReconnectTick(null,EventArgs.Empty);
            });
        });
        LogExperience("render-events active="+_renderEvents.Watching);
    }
    private int ProbeSeconds => BackgroundPolicy.EndpointSeconds(_renderEvents?.Watching==true,
        _autoOutputApplied || SelectedDevice?.IsConnected==true,IsVisible || _quickWindow?.IsVisible==true, AutoPauseOnDisconnect && _renderEvents?.Watching!=true);
    private async void TimerTick(object? sender, EventArgs args)
    {
        if (_timerBusy || _exit || _aapConfigurationBusy || _profileBusy) return; _timerBusy = true;
        try
        {
            if (IsVisible && SelectedPage=="Battery" && DateTimeOffset.Now-_dashboardAt>TimeSpan.FromMinutes(1)) UpdateDashboard();
            if (_settings.PauseConnectUntil <= DateTimeOffset.Now) PauseAuto(0);
            if (IsVisible || _casePopup || _quickWindow?.IsVisible==true || _lastTrayFresh!=DisplayFresh) RefreshLabels();
            if (_casePopup && !Fresh) DismissCasePopup("broadcast-expired");
            if (_developerMode && IsVisible) RefreshPreciseLabels();
            foreach (var candidate in Candidates.Where(c => c != SelectedCandidate && DateTimeOffset.Now - c.Reading.ReceivedAt > TimeSpan.FromSeconds(20)).ToArray()) Candidates.Remove(candidate);
            // Paired-device inventory may lag the audio connection. Read the exact
            // container's endpoints before handling playback transitions.
            if (!_locked && !_connecting && DateTimeOffset.Now-_lastStateProbe>=TimeSpan.FromSeconds(ProbeSeconds) && (SelectedDevice?.IsConnected == true || (!_reconnectPower.ClosedCase && !_reconnectPower.Offline && !_audioSession.Yielding && !_returnedOpen)) && (AutoEarDetection || AutoPauseOnDisconnect || AutoPlayOnConnect || UseConnectionVolume || KeepAudioActive) && SelectedDevice?.ContainerId is { } targetContainer)
            {
                _lastStateProbe=DateTimeOffset.Now;
                var target = SelectedDevice;
                var endpoints = await GetAudioEndpointsCachedAsync(targetContainer).WaitAsync(TimeSpan.FromSeconds(4), _lifetime.Token);
                if (!_exit && SelectedDevice?.Id == target.Id && endpoints.Count > 0 && SelectedDevice.IsConnected!=endpoints.Any(e=>e.Active))
                { _selectedDevice = target with { IsConnected = endpoints.Any(e => e.Active) }; Changed(nameof(SelectedDevice)); RefreshLabels(); }
            }
            if (!_locked && !_connecting && SelectedDevice is { } device)
            {
                bool changed = _previousConnected is not null && _previousConnected != device.IsConnected;
                if (changed)
                {
                    if (!_locked && device.IsConnected && UseConnectionVolume && device.ContainerId is not null)
                    {
                        string? endpoint = await AudioEndpointControl.FindPreferredRenderEndpointAsync(device.ContainerId);
                        if (endpoint is not null && SelectedDevice?.Id == device.Id) await AudioEndpointControl.SetVolumeAsync(endpoint, ConnectionVolume);
                    }
                    await ConnectionActionAsync(device.IsConnected);
                    if (!_locked && device.IsConnected && DisableHandsFreeOnConnect) _ = ManageHandsFreeAsync(false, automatic: true);
                }
                _previousConnected = device.IsConnected;
            }
            if (KeepAudioActive || _keepAlive.EndpointId != null) await UpdateKeepAliveAsync();
            await RefreshTrayOutputAsync();
            // Restore the owned route before ear-volume/playback decisions on reinsertion.
            if (_outputRouting.IsAway && CurrentReading is { } routingReading
                && (routingReading.LeftInEar == true || routingReading.RightInEar == true)) await RouteOnRemovalAsync();
            if (AutoEarDetection) _ = RunEarControlAsync();
            if (!_locked && AutoPauseOnDisconnect && SelectedDevice is { IsConnected: true } tracked)
            {
                string? container = await _windows.GetDefaultOutputContainerIdAsync();
                if (SameContainer(container, tracked.ContainerId))
                { var media = await _windows.GetMediaStateAsync(); _ownedMediaSession = media.SessionId; _ownedMediaDevice = tracked.Id; _ownedMediaAt = DateTimeOffset.Now; }
                else { _ownedMediaSession = null; _ownedMediaDevice = null; }
            }
            if (SwitchOutputOnRemoval) await RouteOnRemovalAsync();
            if (!_locked && VoiceOver && _voiceBaselineReady && SelectedDevice?.IsConnected == true)
            {
                var voiceDevice = SelectedDevice;
                long voice = _voiceGeneration, context = _contextGeneration;
                string? output = await _windows.GetDefaultOutputContainerIdAsync();
                if (SameContainer(output, voiceDevice.ContainerId))
                    foreach (string text in await _windows.GetNewNotificationTextsAsync())
                    {
                        if (_exit || !VoiceOver || !_voiceBaselineReady || voice != _voiceGeneration || context != _contextGeneration
                            || SelectedDevice?.Id != voiceDevice.Id || SelectedDevice.IsConnected != true) break;
                        if (!SameContainer(await _windows.GetDefaultOutputContainerIdAsync(), voiceDevice.ContainerId)) break;
                        if (_exit || !VoiceOver || voice != _voiceGeneration || context != _contextGeneration) break;
                        await _windows.SpeakAsync(text);
                    }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_exit) { ActivityText = "后台操作未完成：" + ex.Message; if (VoiceOver) VoiceOver = false; }
        }
        finally { _timerBusy = false; }
    }
    private bool _earControlBusy, _earControlPending;
    private DateTimeOffset? _lastEarSample;
    private long _lastEarContext = -1;
    private async Task RunEarControlAsync()
    {
        if (_qa || _exit || _locked) return;
        if (_earControlBusy) { _earControlPending = true; return; }
        _earControlBusy = true;
        try
        {
            do
            {
                _earControlPending = false;
                if (!AutoEarDetection || !Bound || SelectedDevice?.IsConnected != true)
                {
                    _automation.Reset(); _earVolume.Reset(); _lastEarSample = null;
                    if (AutoEarDetection) TraceEarCheck(!Bound ? "等待识别耳机" : "等待耳机连接");
                    continue;
                }
                if (!Fresh) { TraceEarCheck("等待新广播"); continue; }
                if (_lastEarSample == CurrentReading?.ReceivedAt && _lastEarContext == _contextGeneration) continue;
                _lastEarSample = CurrentReading?.ReceivedAt; _lastEarContext = _contextGeneration;
            if (AutoEarDetection && Bound && Fresh && SelectedDevice?.IsConnected == true && CurrentReading is { } reading)
            {
                var selected = SelectedDevice;
                long context = _contextGeneration;
                var state = await _windows.GetMediaStateAsync();
                if (!CanAutomateContext(context, selected, reading)) { TraceEarCheck("状态已变化，等待新样本"); continue; }
                string? container = await _windows.GetDefaultOutputContainerIdAsync();
                if (!CanAutomateContext(context, selected, reading)) { TraceEarCheck("状态已变化，等待新样本"); continue; }
                // Preserve pause/volume ownership while OUR routing feature temporarily
                // uses the configured speaker. Manual output changes still invalidate it.
                if (_outputRouting.IsAway)
                {
                    var outputs = await _windows.GetAudioOutputsAsync();
                    if (_outputRouting.OwnsOutput(outputs.FirstOrDefault(o => o.IsDefault)?.Id)) container = selected.ContainerId;
                }
                if (SameContainer(container, selected.ContainerId))
                { _ownedMediaSession = state.SessionId; _ownedMediaDevice = selected.Id; _ownedMediaAt = DateTimeOffset.Now; }
                await ApplyEarVolumeAsync(reading, selected, container, state.SessionId, context);
                string? action = _automation.Evaluate(reading, selected.ContainerId ?? "", container, state.SessionId, state.IsPlaying, DateTimeOffset.Now,
                    readingMatchesSelectedDevice: CanAutomateContext(context, selected, reading));
                TraceEarCheck(_automation.LastReason, state.SessionId, state.IsPlaying);
                if (action is not null)
                {
                    string result = await _windows.SendMediaForSessionAsync(action, state.SessionId,
                        () => CanAutomateContext(context, selected, reading) && AutoEarDetection
                            && CurrentReading?.LeftInEar == reading.LeftInEar && CurrentReading?.RightInEar == reading.RightInEar);
                    if (CanAutomateContext(context, selected, reading) && action == "pause" && result.StartsWith("媒体控制成功")) _automation.ConfirmPause(state.SessionId);
                    ActivityText = result;
                    LogExperience("ear-action " + action + " " + result);
                }
            }
            } while (_earControlPending && !_exit);
        }
        catch (Exception ex) { if (!_exit) { TraceEarCheck("检测未完成：" + ex.GetType().Name); LogExperience("ear-error " + ex); ActivityText = "入耳检测未完成：" + ex.Message; } }
        finally { _earControlBusy = false; }
    }
    private static bool SameContainer(string? a, string? b) => Guid.TryParse(a, out Guid aa) && aa != Guid.Empty && Guid.TryParse(b, out Guid bb) && aa == bb;
    // An explicit user association selects a particular live advertisement, not cryptographic device identity.
    // Never infer this association from proximity alone, persist it, or migrate it to a new random address.
    private bool CanAutomateContext(long context, PairedDevice selected, AirPodsReading reading, bool requireConnected = true)
        => !_qa && !_exit && !_locked && _scanning && context == _contextGeneration && Bound
            && SelectedDevice?.Id == selected.Id && SelectedDevice.IsConnected == selected.IsConnected
            && (!requireConnected || selected.IsConnected)
            && (Identified(reading) ? ReadingIdentity.SameSelectedDevice(reading, CurrentReading, SelectedDevice.BluetoothAddress)
                : _boundAddress == reading.AdvertisementAddress && CurrentReading?.AdvertisementAddress == reading.AdvertisementAddress)
            && DateTimeOffset.Now - reading.ReceivedAt <= TimeSpan.FromSeconds(4)
            && DateTimeOffset.Now >= reading.ReceivedAt.AddMilliseconds(-500) && reading.Rssi >= RssiThreshold;
    private async Task ConnectionActionAsync(bool connected)
    {
        _automation.Reset();
        if (!connected && AutoPauseOnDisconnect && SelectedDevice is { } disconnected
            && _ownedMediaDevice == disconnected.Id && _ownedMediaSession is { } owned
            && DateTimeOffset.Now - _ownedMediaAt <= TimeSpan.FromSeconds(20))
        {
            _ownedMediaSession = null; _ownedMediaDevice = null;
            var media = await _windows.GetMediaStateAsync();
            if (media.SessionId == owned && media.IsPlaying)
                ActivityText = await _windows.SendMediaForSessionAsync("pause", owned,
                    () => !_exit && AutoPauseOnDisconnect && SelectedDevice?.Id == disconnected.Id && SelectedDevice.IsConnected == false);
            return;
        }
        if (AutoSuspended || !Bound || !Fresh || SelectedDevice is null || CurrentReading is null) return;
        var selected = SelectedDevice; var reading = CurrentReading; long context = _contextGeneration;
        if (!SameContainer(await _windows.GetDefaultOutputContainerIdAsync(), selected.ContainerId)) return;
        if (!CanAutomateContext(context, selected, reading, false)) return;
        var state = await _windows.GetMediaStateAsync();
        if (!CanAutomateContext(context, selected, reading, false)) return;
        if (connected && AutoPlayOnConnect && !state.IsPlaying && AudioSessionPolicy.Worn(reading))
            ActivityText = await _windows.SendMediaForSessionAsync("play", state.SessionId, () => !AutoSuspended && CanAutomateContext(context, selected, reading) && AudioSessionPolicy.Worn(CurrentReading) && AutoPlayOnConnect);
        else if (!connected && AutoPauseOnDisconnect && state.IsPlaying)
            ActivityText = await _windows.SendMediaForSessionAsync("pause", state.SessionId, () => CanAutomateContext(context, selected, reading, false) && AutoPauseOnDisconnect);
    }
    private async void ActionClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement element || element.Tag is not string action) return;
        if (action is "Headphones" or "Battery" or "General" or "Hotkeys" or "Preferences" or "Support") { SelectedPage = action; return; }
        if (_qa && action is not ("preview-popup" or "exit")) { ActivityText = "演示模式只展示界面，不执行系统操作。"; return; }
        bool button = element is Button;
        if (button) element.SetCurrentValue(IsEnabledProperty, false);
        try
        {
            switch (action)
            {
                case "preview-charge": NotifyCharge(new ChargeNotice("已达到目标电量",$"左耳 {ChargeTarget}% · 右耳 {ChargeTarget}%",false),true); break;
                case "refresh-devices": await RefreshDevicesAsync(); break;
                case "start-scan": await StartScanAsync(); break;
                case "stop-scan": _scanning = false; ++_contextGeneration; _bluetooth.Stop(); _automation.Reset(); ScanStatus = "BLE 监听已停止"; break;
                case "bind-candidate":
                    if (SelectedDevice is null || SelectedCandidate is null || !Fresh) { ActivityText = "请选择配对耳机和新鲜广播后再关联。"; break; }
                    ++_contextGeneration; _boundDeviceId = SelectedDevice.Id; _boundAddress = SelectedCandidate.Address; _previousCaseOpen = CurrentReading?.CaseOpen;
                    _automation.Reset();
                    _caseBattery = CurrentReading is { } associated && Identified(associated) ? associated.CaseBattery : null; _caseAt = _caseBattery is null ? null : CurrentReading?.ReceivedAt;
                    BannerText = "当前广播已手动关联。请用开盖/摘戴确认是否对应这副耳机。"; RefreshLabels(); break;
                case "start-aap":
                    if (SelectedDevice is null) { ActivityText = "请先选择已配对耳机。"; break; }
                    await _aap.StartAsync(SelectedDevice.ContainerId ?? "", _lifetime.Token); break;
                case "stop-aap": _aap.Stop(); PreciseStatus = "精确监听已停止，保留带时间的上次已知值。"; RefreshPreciseLabels(); RefreshLabels(); break;
                case "left-02": case "left-04":
                    byte component = action == "left-02" ? (byte)2 : (byte)4;
                    if (!PreciseFresh(component)) { ActivityText = "请先接收对应组件的实时 AAP 电量，再进行实物校准。"; break; }
                    _leftComponent = component; RefreshPreciseLabels(); RefreshLabels(); break;
                case "play": case "pause": case "toggle": case "next": case "previous": await RunManualMediaAsync(action); break;
                case "refresh-audio": await RefreshAudioAsync(); ActivityText = "音频输出清单已刷新。"; break;
                case "apply-audio": ActivityText = await _windows.SetDefaultOutputAsync(SelectedAudioOutput?.Id ?? ""); await RefreshAudioAsync(); _automation.Reset(); break;
                case "speak-test": ActivityText = await _windows.SpeakAsync("PodBridge 通知朗读测试。耳机已准备就绪。"); break;
                case "request-notifications": ActivityText = await _windows.RequestNotificationAccessAsync(); await _windows.ResetNotificationBaselineAsync(); Changed(nameof(NotificationAccessStatus)); break;
                case "refresh-notification-apps": await RefreshNotificationAppsAsync(); break;
                case "skip-speech": _windows.CancelSpeech(); ActivityText = "已跳过朗读。"; break;
                case "sound-output-popup": ShowSoundOutputs(); break;
                case "cycle-output": await CycleOutputAsync(); break;
                case "disconnect-headphones": await DisconnectSelectedAsync(); break;
                case "refresh-streaming": await RefreshStreamingAsync(); break;
                case "connect-streaming": await ConnectStreamingAsync(); break;
                case "disconnect-streaming": await DisconnectStreamingAsync(); break;
                case "read-aap-configuration": await RunAapConfigurationAsync(false); break;
                case "apply-aap-microphone": await RunAapConfigurationAsync(true); break;
                case "apply-aap-double-tap": await RunAapConfigurationAsync(true, true); break;
                case "verify-aap-microphone": VerifyAapConfiguration(false); break;
                case "verify-aap-double-tap": VerifyAapConfiguration(true); break;
                case "swap-aap-double-tap": await SwapAapDoubleTapAsync(); break;
                case "query-handsfree": await ManageHandsFreeAsync(null); break;
                case "enable-handsfree": await ManageHandsFreeAsync(true); break;
                case "disable-handsfree": await ManageHandsFreeAsync(false); break;
                case "query-radio": await ManageRadioAsync("query"); break;
                case "radio-on": await ManageRadioAsync("on"); break;
                case "radio-off": await ManageRadioAsync("off"); break;
                case "choose-device-artwork": ChooseDeviceArtwork(); break;
                case "reset-device-artwork": ResetDeviceArtwork(); break;
                case "reset-settings": ResetPreferences(); break;
                case "check-release": await CheckReleaseAsync(true); break;
                case "open-guide": Open(BundledContent.PathFor("GUIDE.md")); break;
                case "open-experience-log":
                    string logPath = Path.Combine(SettingsStore.DataDirectory, "experience.log");
                    if (File.Exists(logPath)) Open(logPath); else ActivityText = "尚无体验日志。";
                    break;
                case "preview-popup": ShowBatteryPopup(true); break;
                case "preview-low-battery":
                    NotifyLowBattery("左耳 18% · 充电仓 15%", preview: true);
                    break;
                case "pair-headphones": OpenPairing(); break;
                case "connect-headphones": ActivityText = await ConnectSelectedAsync(); break;
                case "save-all-hotkeys": ApplyAllHotkeys(); break;
                case "save-hotkey":
                    string previous = _settings.HotkeyText;
                    if (_shell?.ApplyHotkey(HotkeyText, out string message) == true) { HotkeyText = HotkeyText; _settings.HotkeyText = HotkeyText; SaveSettings(); ActivityText = message; }
                    else { _shell?.ApplyHotkey(previous, out _); ActivityText = "热键无效或已占用；已尝试恢复原热键。"; }
                    break;
                case "open-bluetooth": Open("ms-settings:bluetooth"); break;
                case "open-sound": Open("ms-settings:sound"); break;
                case "open-data": Directory.CreateDirectory(SettingsStore.DataDirectory); Open(SettingsStore.DataDirectory); break;
                case "export-diagnostics":
                    string path = Path.Combine(SettingsStore.DataDirectory, "diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json");
                    ActivityText = "正在执行只读诊断…"; await DiagnosticsRunner.RunAsync(path, 4); ActivityText = "诊断已保存：" + path; break;
                case "exit": ExitApp(); break;
            }
        }
        catch (Exception ex) { if (!_exit) ActivityText = "操作失败：" + ex.Message; }
        finally
        {
            if (button && !_exit)
            {
                element.SetCurrentValue(IsEnabledProperty, true);
                System.Windows.Data.BindingOperations.GetBindingExpression(element, IsEnabledProperty)?.UpdateTarget();
            }
        }
    }
    private static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
    private async Task RunManualMediaAsync(string action)
    {
        if (_exit || _qa) return;
        ++_contextGeneration; _automation.Reset(); _earVolume.Reset(); ActivityText = await _windows.SendMediaAsync(action);
    }
    private void ShowWindow() { _quickWindow?.Close(); _soundWindow?.Close(); EnsureControlCenter(); Show(); WindowState = WindowState.Normal; Activate(); }
    private void ShowBatteryPopup(bool preview) => OpenBatteryPopup(preview);
    private void WindowClosing(object? sender, CancelEventArgs args)
    {
        if (!_exit && !_qa && MinimizeToTray) { args.Cancel = true; Hide(); return; }
        Cleanup();
    }
    private void ExitApp() { _exit = true; Close(); Cleanup(); System.Windows.Application.Current.Shutdown(); }
    private bool _cleaned;
    private void Cleanup()
    {
        if (_cleaned) return; _cleaned = true; _exit = true;
        _handoff?.Cancel();
        _charge.Flush(); _history.Flush();
        _renderEvents?.Dispose(); _renderEvents=null;
        _casePopupTimer.Stop(); _casePopupTimer.Tick -= CasePopupTick;
        _timer.Stop(); _reconnectTimer.Stop(); _recoveryTimer.Stop(); _lifetime.Cancel(); _profiles.Dispose(); _keepAlive.Dispose(); _streaming.Dispose(); _quickWindow?.Close(); _soundWindow?.Close(); _bluetooth.Dispose(); _aap.Dispose(); _shell?.Dispose(); _windows.Dispose(); _lifetime.Dispose();
        Microsoft.Win32.SystemEvents.SessionSwitch -= SessionChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= PowerModeChanged;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= SystemPreferenceChanged;
        _batteryPopup?.Close();
        _lowBatteryWindow?.Close();
        System.Windows.Application.Current.Shutdown();
    }
    private void LoadQa()
    {
        BannerText = "演示模式 · 电量为排版测试样例，不代表实际耳机读取。";
        ScanStatus = "演示模式 · 无系统副作用";
        Devices.Add(new PairedDevice("qa-device", "演示耳机 · AirPods 2", 0x1234, "AirPods 2", true, "11111111-1111-1111-1111-111111111111")); SelectedDevice = Devices[0];
        var reading = new AirPodsReading("AirPods 2", 0x200f, 0x1234, -58, 80, 70, 90, false, false, true, true, true, true, DateTimeOffset.Now);
        Candidates.Add(new CandidateView(reading)); SelectedCandidate = Candidates[0];
        _boundDeviceId = SelectedDevice.Id; _boundAddress = reading.AdvertisementAddress;
        AudioOutputs.Add(new AudioOutput("qa-output", "耳机（AirPods 2）· 演示", true)); SelectedAudioOutput = AudioOutputs[0];
        ActivityText = "排版测试样例。此模式不扫描、不注册托盘热键、不控制媒体。"; RefreshLabels();
    }
    private async Task CaptureQaAsync()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "qa", typeof(MainWindow).Assembly.GetName().Version!.ToString(3)); Directory.CreateDirectory(directory);
        int count = 0;
        foreach (string theme in new[] { "Light", "Dark" })
        foreach (int width in new[] { 1000, 800 })
        {
            _settings.Theme = theme; ApplyTheme(); Width = width;
            foreach (string page in new[] { "Headphones", "General", "Hotkeys", "Preferences", "Support" })
            {
                SelectedPage = page;
                await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.Render);
                foreach (double fraction in new[] { 0d, .25d, .5d, .75d, 1d })
                {
                    PageScroll.ScrollToVerticalOffset(PageScroll.ScrollableHeight * fraction);
                    await Dispatcher.InvokeAsync(() => UpdateLayout(), DispatcherPriority.Render); await Task.Delay(100);
                    var source = PresentationSource.FromVisual(this);
                    double sx = source?.CompositionTarget?.TransformToDevice.M11 ?? 1, sy = source?.CompositionTarget?.TransformToDevice.M22 ?? 1;
                    var image = new RenderTargetBitmap((int)Math.Ceiling(ActualWidth * sx), (int)Math.Ceiling(ActualHeight * sy), 96 * sx, 96 * sy, PixelFormats.Pbgra32);
                    image.Render(this); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
                    using var file = File.Create(Path.Combine(directory, $"{theme}-{width}-{page}-{fraction:0.00}.png")); encoder.Save(file); ++count;
                }
            }
        }
        _settings.Theme = "Light"; ApplyTheme(); Width = 1000; SelectedPage = "Headphones"; PageScroll.ScrollToTop();
        File.WriteAllText(Path.Combine(directory, "ui-qa.json"), JsonSerializer.Serialize(new { mode = "explicit-demo", widths = new[] { 800, 1000 }, themes = new[] { "Light", "Dark" }, pages = 5, screenshots = count, capturedAt = DateTimeOffset.Now, limits = "WPF 实际渲染；演示数据不是硬件读取。" }));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

