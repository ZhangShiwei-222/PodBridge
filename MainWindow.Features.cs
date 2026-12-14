using System.Collections.ObjectModel;
using System.Windows;
using PodBridge.Protocol;
using PodBridge.Services;
using PodBridge.Views;

namespace PodBridge;

public partial class MainWindow
{
    public string VersionText => "版本 " + (typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "未知");
    private void CaptureDevicePreferences()
    {
        if (SelectedDevice?.BluetoothAddress is > 0)
            _settings.DeviceProfiles[SelectedDevice.BluetoothAddress.ToString("X12")] = HeadphonePreferences.Capture(_settings);
    }
    private void RestoreDevicePreferences(PairedDevice device)
    {
        string key = device.BluetoothAddress.ToString("X12");
        if (_settings.DeviceProfiles.TryGetValue(key, out var preferences) && preferences is not null) preferences.Apply(_settings);
        else if (_settings.DeviceProfiles.Count > 0) new HeadphonePreferences().Apply(_settings);
        // First migration retains the existing user's global choices for their selected device.
        ResetEarPolicies();
        foreach (string property in new[] { nameof(ConnectionMode), nameof(ConnectionHelp), nameof(RestorePreviousOutput), nameof(AutoConnectOnRemoval), nameof(AutoEarDetection), nameof(AutoPlayOnConnect),
            nameof(AutoPauseOnDisconnect), nameof(UseConnectionVolume), nameof(ConnectionVolume), nameof(EarDetectionMode),
            nameof(EarRemovalTrigger), nameof(LoweredVolume), nameof(KeepAudioActive), nameof(EarbudSaver), nameof(PauseWhileIdle), nameof(KeepAliveStatus), nameof(DisableHandsFreeOnConnect), nameof(SwitchOutputOnRemoval), nameof(AlternateOutputId), nameof(AapMicrophone), nameof(AapTapLeft), nameof(AapTapRight) }) Changed(property);
    }
    private void ResetPreferences()
    {
        if (System.Windows.MessageBox.Show(this, "恢复应用设置和热键？已配对耳机、精确电量密钥及 Windows 开机启动注册会保留。", "恢复默认设置",
            MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        string path = System.IO.Path.Combine(SettingsStore.DataDirectory, "settings.json");
        if (System.IO.File.Exists(path)) System.IO.File.Copy(path, path + "." + DateTime.Now.ToString("yyyyMMdd-HHmmssfff") + ".bak");
        _windows.CancelSpeech(); ++_voiceGeneration; _voiceBaselineReady = false;
        foreach (string app in _settings.DisabledNotificationApps) _windows.SetNotificationAppEnabled(app, true);
        _settings = new UserSettings { SelectedDeviceId = SelectedDevice?.Id };
        _shell?.SetPause(null); ClearAudioSession();
        _hotkeyText = _settings.HotkeyText;
        ResetEarPolicies(); _ = _keepAlive.StopAsync(); ApplySpeechOptions();
        HotkeyRows.Clear(); InitializeHotkeys(); ApplyAllHotkeys(); ApplyTheme();
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(null));
        SaveSettings(); ActivityText = "默认设置已恢复；原设置已备份。耳机配对和精确电量密钥已保留。";
    }
    private readonly EarVolumePolicy _earVolume = new();
    private string _earDetectionStatus = "等待摘戴状态";
    private string? _lastEarTrace;
    public string EarDetectionStatus { get => _earDetectionStatus; private set { if (_earDetectionStatus == value) return; _earDetectionStatus = value; Changed(); } }
    private void TraceEarCheck(string reason, string? session = null, bool? playing = null)
    {
        var r = DisplayFresh ? CurrentReading : null;
        string Side(bool? value) => value is null ? "未知" : value.Value ? "戴入" : "摘下";
        string label = reason switch
        {
            "baseline-context" or "baseline-gap" => "正在建立佩戴基线",
            "same-sample" => "等待摘戴变化", "pause" => "已识别摘下，正在暂停", "resume" => "已识别戴入，正在恢复",
            "worn-playing" => "正常播放中", "worn-no-owned-pause" => "等待摘下耳机", "output" => "耳机需为当前声音输出",
            "no-media-session" => "未找到可控制的播放器", "removed-without-worn-baseline" => "等待摘戴状态变化",
            "removed-paused" => "播放器已暂停", "disabled" => "播放暂停模式未启用", _ => reason
        };
        EarDetectionStatus = $"左耳：{Side(r?.LeftInEar)} · 右耳：{Side(r?.RightInEar)} · {label}";
        string trace = $"L={r?.LeftInEar} R={r?.RightInEar} flags={r?.PublicStatus:X2} bound={Bound} fresh={Fresh} connected={SelectedDevice?.IsConnected} ctx={_contextGeneration} session={session?.GetHashCode():X8} playing={playing} reason={reason}";
        if (trace == _lastEarTrace) return;
        _lastEarTrace = trace; LogExperience("ear-check " + trace);
    }
    private readonly OutputRoutingPolicy _outputRouting = new();
    public bool SwitchOutputOnRemoval { get => _settings.SwitchOutputOnRemoval; set { SetOption(SwitchOutputOnRemoval, value, () => _settings.SwitchOutputOnRemoval = value, nameof(SwitchOutputOnRemoval)); _outputRouting.Reset(); } }
    public string? AlternateOutputId { get => _settings.AlternateOutputId; set { if (_refreshingAudio || string.IsNullOrEmpty(value)) return; _settings.AlternateOutputId = value; _outputRouting.Reset(); Changed(); SaveSettings(); } }
    private async Task RouteOnRemovalAsync()
    {
        if (AutoSuspended || !SwitchOutputOnRemoval || SelectedDevice is not { IsConnected: true, ContainerId: not null } selected
            || CurrentReading is not { } reading || !Bound || !Fresh || string.IsNullOrEmpty(AlternateOutputId))
        { _outputRouting.Reset(); return; }
        long context = _contextGeneration;
        string? endpoint = await AudioEndpointControl.FindPreferredRenderEndpointAsync(selected.ContainerId);
        var outputs = await _windows.GetAudioOutputsAsync();
        string? current = outputs.FirstOrDefault(o => o.IsDefault)?.Id;
        if (endpoint is null || current is null || !outputs.Any(o => o.Id == AlternateOutputId)
            || !CanAutomateContext(context, selected, reading)) { _outputRouting.Reset(); return; }
        var decision = _outputRouting.Observe(reading, true, endpoint, current, AlternateOutputId, DateTimeOffset.Now);
        if (decision is null) return;
        var check = await _windows.GetAudioOutputsAsync();
        if (!CanAutomateContext(context, selected, reading) || !SwitchOutputOnRemoval
            || check.FirstOrDefault(o => o.IsDefault)?.Id != decision.From || !check.Any(o => o.Id == decision.To))
        { _outputRouting.Reset(); return; }
        string result = await _windows.SetDefaultOutputAsync(decision.To);
        var after = await _windows.GetAudioOutputsAsync();
        if (!_exit && context == _contextGeneration && after.FirstOrDefault(o => o.IsDefault)?.Id == decision.To)
            _outputRouting.Confirm(decision);
        else _outputRouting.Reset();
        ActivityText = result;
    }
    private readonly AudioKeepAlive _keepAlive = new();
    private readonly AudioStreamingService _streaming = new();
    private SoundOutputWindow? _soundWindow;
    private QuickPanelWindow? _quickWindow;
    private long _quickDismissedAt = -1000;
    private bool _manualDisconnect;
    private bool _disconnectSawClosed;
    private string? _ownedMediaSession;
    private string? _ownedMediaDevice;
    private DateTimeOffset _ownedMediaAt;
    private DateTimeOffset _keepAliveRetryAt;
    public Choice[] EarModeChoices { get; } = { new("Pause", "暂停 / 恢复播放"), new("Volume", "降低 / 恢复音量"), new("Both", "暂停播放并降低音量") };
    public Choice[] EarTriggerChoices { get; } = { new("EitherEar", "摘下一只耳机"), new("BothEars", "摘下最后一只耳机") };
    public string EarDetectionMode { get => _settings.EarDetectionMode; set { _settings.EarDetectionMode = value; ResetEarPolicies(); Changed(); SaveSettings(); } }
    public string EarRemovalTrigger { get => _settings.EarRemovalTrigger; set { _settings.EarRemovalTrigger = value; ResetEarPolicies(); Changed(); SaveSettings(); } }
    public int LoweredVolume { get => _settings.LoweredVolume; set { _settings.LoweredVolume = Math.Clamp(value, 0, 100); ResetEarPolicies(); Changed(); SaveSettings(); } }
    private readonly EarbudPowerPolicy _earbudPower=new();
    private bool SaverBound => EarbudSaver && SelectedDevice is {} paired && _bluetooth.HasKeysFor(paired.BluetoothAddress);
    public bool EarbudSaver
    {
        get=>_settings.EarbudSaver;
        set
        {
            if(EarbudSaver==value) return;
            _settings.EarbudSaver=value;
            if(value)
            {
                _settings.KeepAudioActive=false; _ = _keepAlive.StopAsync();
                if (_autoInFlight && !Fresh) _connectionCancellation?.Cancel();
            }
            Changed(); Changed(nameof(KeepAudioActive)); Changed(nameof(KeepAliveStatus)); SaveSettings();
        }
    }
    public bool PauseWhileIdle { get=>_settings.PauseWhileIdle; set { SetOption(PauseWhileIdle,value,()=>_settings.PauseWhileIdle=value,nameof(PauseWhileIdle)); if(!value) { _idlePause?.Cancel(); _seenWorn=false; } } }
    public bool KeepAudioActive
    {
        get=>_settings.KeepAudioActive;
        set
        {
            if(KeepAudioActive==value) return;
            _settings.KeepAudioActive=value;
            if (value) _settings.EarbudSaver=false; else _ = _keepAlive.StopAsync();
            Changed(); Changed(nameof(EarbudSaver)); Changed(nameof(KeepAliveStatus)); SaveSettings();
        }
    }
    public string KeepAliveStatus => EarbudSaver ? "耳机省电已开启，静音保活关闭。" :
        _keepAlive.IsRunning ? "静音保活正在运行" : _keepAlive.LastError ?? "静音保活未运行";
    private CancellationTokenSource? _idlePause;
    private bool _seenWorn;
    private void ObserveIdle(AirPodsReading r)
    {
        if(!PauseWhileIdle || _qa || _locked || _manualDisconnect || !Identified(r) || SelectedDevice?.IsConnected!=true)
        { _seenWorn=false; _idlePause?.Cancel(); return; }
        if(AudioSessionPolicy.Worn(r))
        { _seenWorn=true; _idlePause?.Cancel(); return; }
        if (r.LeftInEar!=false || r.RightInEar!=false) { _idlePause?.Cancel();return; }
        if(!_seenWorn || _idlePause!=null) return;
        _seenWorn=false;
        _=PauseIdleAsync(SelectedDevice,r.ReceivedAt);
    }
    private async Task PauseIdleAsync(PairedDevice device,DateTimeOffset firstOff)
    {
        using var guard=_idlePause=CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        long context=_contextGeneration;
        bool Valid()=>!guard.IsCancellationRequested && PauseWhileIdle && !_manualDisconnect && !_locked && !_exit
            && context==_contextGeneration && SelectedDevice?.Id==device.Id && SelectedDevice.IsConnected && Fresh
            && CurrentReading is {LeftInEar:false,RightInEar:false} r && Identified(r);
        try
        {
            var before=await _windows.GetMediaStateAsync();
            if (!before.IsPlaying || !Valid() || !SameContainer(await _windows.GetDefaultOutputContainerIdAsync(),device.ContainerId)) return;
            await Task.Delay(5000,guard.Token);
            bool StillIdle()=>Valid() && EarbudPowerPolicy.ConfirmedIdle(CurrentReading,firstOff,DateTimeOffset.Now);
            if(!StillIdle()) return;
            var after=await _windows.GetMediaStateAsync();
            if(!after.IsPlaying || before.SessionId!=after.SessionId || !SameContainer(await _windows.GetDefaultOutputContainerIdAsync(),device.ContainerId)) return;
            ActivityText=await _windows.SendMediaForSessionAsync("pause",before.SessionId,StillIdle);
        }
        catch(OperationCanceledException) { }
        catch(Exception ex) { if(!_exit) LogExperience("idle-pause "+ex.GetType().Name); }
        finally { if(ReferenceEquals(_idlePause,guard)) _idlePause=null; }
    }
    public bool ShowTrayBattery { get => _settings.ShowTrayBattery; set { _settings.ShowTrayBattery = value; ApplyTray(); Changed(); SaveSettings(); } }
    private void ResetEarPolicies()
    {
        ++_contextGeneration; _automation.Reset(); _earVolume.Reset(); _outputRouting.Reset();
        var trigger = EarRemovalTrigger == "BothEars" ? Protocol.EarRemovalTrigger.BothEars : Protocol.EarRemovalTrigger.EitherEar;
        _automation.RemovalTrigger = trigger; _earVolume.RemovalTrigger = trigger;
        _automation.Enabled = AutoEarDetection && EarDetectionMode is "Pause" or "Both";
        _earVolume.Enabled = AutoEarDetection && EarDetectionMode is "Volume" or "Both";
        _earVolume.LoweredVolume = LoweredVolume / 100d;
    }
    private bool _voicesRequested;
    private async Task LoadVoicesAsync()
    {
        if (_voicesRequested || _exit) return;
        _voicesRequested = true;
        try
        {
            var voices = await Task.Run(_windows.GetInstalledVoices).WaitAsync(TimeSpan.FromSeconds(3), _lifetime.Token);
            if (_exit) return;
            foreach (var voice in voices) Voices.Add(voice);
            if (!Voices.Any(v => v.Id == _settings.SpeechVoiceId)) _settings.SpeechVoiceId = null;
        }
        catch (Exception error) { LogExperience("voices-init-unavailable " + error.GetType().Name); }
        if (_exit) return;
        Changed(nameof(SpeechVoiceId));
        ApplySpeechOptions();
    }
    private Task InitializeFeaturesAsync()
    {
        if (TransientAapRunner.BlockReason() is { } blocked) AapConfigurationStatus = blocked;
        else if (!_qa && TransientAapRunner.FindToolkit() is null) AapConfigurationStatus = "此目录没有完整的本机 AAP 工具或受保护配对记录，硬件配置不可用；日常电量和摘戴不受影响。";
        ResetEarPolicies();
        if (_controlCenterReady || VoiceOver) _ = LoadVoicesAsync();
        ApplySpeechOptions();
        foreach (string id in _settings.DisabledNotificationApps) _windows.SetNotificationAppEnabled(id, false);
        _streaming.StatusChanged += status => Ui(() => { _streamStatus = status; Changed(nameof(StreamStatus)); });
        if (VoiceOver && _windows.HasNotificationAccess()) SeedNotificationsAsync(++_voiceGeneration);
        else _settings.VoiceOver = false;
        Changed(nameof(VoiceOver)); Changed(nameof(NotificationAccessStatus));
        _shell?.SetActionHandler("pause15", () => PauseAuto(15));
        _shell?.SetActionHandler("pause60", () => PauseAuto(60));
        _shell?.SetActionHandler("resume-auto", () => PauseAuto(0));
        _shell?.SetPause(_settings.PauseConnectUntil);
        _shell?.SetActionHandler("connect", () => _ = ManualConnectAsync());
        _shell?.SetActionHandler("disconnect", () => _ = DisconnectSelectedAsync());
        _shell?.SetActionHandler("output", ShowSoundOutputs);
        _shell?.SetActionHandler("cycle-output", () => _ = CycleOutputAsync());
        _shell?.SetActionHandler("skip-speech", _windows.CancelSpeech);
        _shell?.SetActionHandler("stream-connect", () => _ = ConnectStreamingAsync());
        _shell?.SetActionHandler("stream-disconnect", () => _ = DisconnectStreamingAsync());
        _shell?.SetActionHandler("bluetooth-on", () => _ = ManageRadioAsync("on"));
        _shell?.SetActionHandler("bluetooth-off", () => _ = ManageRadioAsync("off"));
        _shell?.SetActionHandler("bluetooth-toggle", () => _ = ManageRadioAsync("toggle"));
        return Task.CompletedTask;
    }
    private async Task ApplyEarVolumeAsync(AirPodsReading reading, PairedDevice selected, string? container,
        string session, long context)
    {
        if (!_earVolume.Enabled) return;
        string? endpoint = await AudioEndpointControl.FindPreferredRenderEndpointAsync(selected.ContainerId ?? "");
        if (endpoint is null || !CanAutomateContext(context, selected, reading)) { _earVolume.Reset(); return; }
        var volume = await AudioEndpointControl.ReadAsync(endpoint);
        string volumeSession = string.IsNullOrEmpty(session) ? "endpoint:" + endpoint : session;
        var decision = _earVolume.Evaluate(reading, selected.ContainerId ?? "", container, volumeSession, endpoint,
            volume.VolumePercent / 100d, DateTimeOffset.Now, CanAutomateContext(context, selected, reading));
        if (decision is null) return;
        var latest = await AudioEndpointControl.ReadAsync(endpoint);
        string? actualContainer = await _windows.GetDefaultOutputContainerIdAsync();
        var media = await _windows.GetMediaStateAsync();
        string actualSession = string.IsNullOrEmpty(media.SessionId) ? "endpoint:" + endpoint : media.SessionId;
        if (!CanAutomateContext(context, selected, reading) || !EarVolumePolicy.CanApply(decision, endpoint,
            actualSession, actualContainer, latest.VolumePercent / 100d)) { _earVolume.Reset(); return; }
        int target = (int)Math.Round(decision.TargetVolume * 100);
        await AudioEndpointControl.SetVolumeAsync(endpoint, target);
        if (CanAutomateContext(context, selected, reading) && decision.Action == EarVolumeAction.Lower)
            _earVolume.ConfirmLower(decision, target / 100d);
        ActivityText = decision.Action == EarVolumeAction.Lower ? "摘耳：已降低耳机音量。" : "佩戴：已恢复耳机音量。";
    }
    private async Task UpdateKeepAliveAsync()
    {
        if (EarbudSaver || _locked || _manualDisconnect || _returnedOpen || _reconnectPower.ClosedCase || !KeepAudioActive || SelectedDevice?.IsConnected != true || SelectedDevice.ContainerId is null)
        { if (_keepAlive.EndpointId is not null) await _keepAlive.StopAsync(); Changed(nameof(KeepAliveStatus)); return; }
        if (_keepAlive.IsRunning || DateTimeOffset.Now < _keepAliveRetryAt) return;
        var selected = SelectedDevice;
        string? endpoint = await AudioEndpointControl.FindPreferredRenderEndpointAsync(selected.ContainerId);
        if (_exit || EarbudSaver || _locked || _manualDisconnect || _returnedOpen || _reconnectPower.ClosedCase || !KeepAudioActive || selected.Id != SelectedDevice?.Id) return;
        if (endpoint is null) { await _keepAlive.StopAsync(); return; }
        try { await _keepAlive.StartAsync(endpoint, _lifetime.Token); }
        catch (Exception ex) { _keepAliveRetryAt = DateTimeOffset.Now.AddSeconds(15); ActivityText = "保活未启动：" + ex.Message; }
        Changed(nameof(KeepAliveStatus));
    }
    private void ObserveManualDisconnect(AirPodsReading reading)
    {
        if (!_manualDisconnect || !Identified(reading)) return;
        if (reading.CaseOpen == false) _disconnectSawClosed = true;
        if (_disconnectSawClosed && reading.CaseOpen == true) { _manualDisconnect = false; _disconnectSawClosed = false; }
    }
    private async Task ManualConnectAsync() { _manualDisconnect = false; ActivityText = await ConnectSelectedAsync(); }
    private async Task DisconnectSelectedAsync()
    {
        var selected = SelectedDevice;
        if (selected?.ContainerId is null || _qa) return;
        ClearAudioSession();
        _manualDisconnect = true; _disconnectSawClosed = false; _autoOutputApplied = false;
        _connectionCancellation?.Cancel(); ResetEarPolicies(); _windows.CancelSpeech();
        await _keepAlive.StopAsync();
        try
        {
            var result = await BluetoothAudioReconnect.RequestAsync(selected.ContainerId, connect: false, _lifetime.Token);
            if (result.AcceptedFilters == 0) { ActivityText = "Windows 未接受耳机断开请求。可点击连接恢复自动重连。"; return; }
            for (int i = 0; i < 10; i++)
            {
                await Task.Delay(300, _lifetime.Token);
                if (!(await BluetoothAudioReconnect.EnumerateAsync(selected.ContainerId)).Any(e => e.Active))
                { ActivityText = "耳机已断开；下次合盖再开或点击连接时恢复自动连接。"; await RefreshDevicesAsync(); return; }
            }
            ActivityText = "已请求断开，等待 Windows 确认。自动重连已暂缓。";
        }
        catch (Exception ex) { if (!_exit) ActivityText = "断开未完成：" + ex.Message; }
    }
    private void ShowQuickPanel()
    {
        if (_exit) return;
        if (_quickWindow?.IsVisible == true) { _quickWindow.Close(); return; }
        // Explorer can deactivate the flyout on mouse-down before NotifyIcon delivers mouse-up.
        if (Environment.TickCount64 - _quickDismissedAt < 275) return;
        var panel = _quickWindow = new QuickPanelWindow(this, IsDarkTheme());
        panel.Closed += (_, _) =>
        {
            if (panel.DismissedOutside) _quickDismissedAt = Environment.TickCount64;
            if (ReferenceEquals(panel, _quickWindow)) _quickWindow = null;
        };
        if (_qa) { panel.ShowActivated = false; panel.Opacity = 0; }
        panel.Show();
        if (!_qa) panel.Activate();
    }
    internal async Task<string> QuickConnectionAsync(bool disconnect)
    {
        if (_qa || _aapConfigurationBusy || _profileBusy) return "当前无法操作耳机。";
        if (disconnect) await DisconnectSelectedAsync(); else await ManualConnectAsync();
        return ActivityText;
    }
    internal void OpenControlCenter() => ShowWindow();
    private void ShowSoundOutputs()
    {
        if (_qa) return;
        _quickWindow?.Close();
        if (_soundWindow?.IsVisible == true) { _soundWindow.Activate(); return; }
        _soundWindow = new SoundOutputWindow(_windows, IsDarkTheme());
        _soundWindow.Closed += (_, _) => _soundWindow = null;
        _soundWindow.Show();
    }
    private async Task CycleOutputAsync()
    {
        var outputs = await _windows.GetAudioOutputsAsync();
        if (outputs.Count == 0) { ActivityText = "没有可用音频输出。"; return; }
        int current = outputs.ToList().FindIndex(o => o.IsDefault);
        ActivityText = await _windows.SetDefaultOutputAsync(outputs[(current + 1) % outputs.Count].Id);
        ResetEarPolicies(); await RefreshAudioAsync();
    }
    public ObservableCollection<InstalledSpeechVoice> Voices { get; } = new();
    public ObservableCollection<NotificationSourceApp> NotificationApps { get; } = new();
    public string NotificationAccessStatus => _qa ? "演示模式不访问通知。" : _windows.GetNotificationAccessInfo().Status;
    public string? SpeechVoiceId { get => _settings.SpeechVoiceId; set { if (string.IsNullOrEmpty(value)) return; _settings.SpeechVoiceId = value; ApplySpeechOptions(); Changed(); SaveSettings(); } }
    public double SpeechRate { get => _settings.SpeechRate; set { _settings.SpeechRate = Math.Clamp(value, .5, 6); ApplySpeechOptions(); Changed(); SaveSettings(); } }
    public int SpeechVolume { get => _settings.SpeechVolume; set { _settings.SpeechVolume = Math.Clamp(value, 0, 100); ApplySpeechOptions(); Changed(); SaveSettings(); } }
    private void ApplySpeechOptions() => _windows.ConfigureSpeech(new(SpeechVoiceId, SpeechRate, SpeechVolume / 100d));
    private async Task RefreshNotificationAppsAsync()
    {
        NotificationApps.Clear();
        foreach (var app in await _windows.GetNotificationAppsAsync()) NotificationApps.Add(app);
        Changed(nameof(NotificationAccessStatus));
        if (NotificationApps.Count == 0) ActivityText = "尚无可筛选的通知来源。授权后让应用发送一条通知，再刷新。";
    }
    private void NotificationAppChanged(object sender, RoutedEventArgs args)
    {
        if (sender is not System.Windows.Controls.CheckBox { DataContext: NotificationSourceApp app } checkbox || !_ready) return;
        bool enabled = checkbox.IsChecked == true;
        _windows.SetNotificationAppEnabled(app.Id, enabled);
        _settings.DisabledNotificationApps.RemoveAll(id => id == app.Id);
        if (!enabled) _settings.DisabledNotificationApps.Add(app.Id);
        SaveSettings();
    }
    public ObservableCollection<AudioStreamingDevice> StreamingDevices { get; } = new();
    public AudioStreamingDevice? SelectedStreamingDevice { get; set; }
    private string _streamStatus = "先将手机与电脑配对，再刷新音频来源。";
    public string StreamStatus => _streamStatus;
    private async Task ConnectStreamingAsync()
    {
        if (SelectedStreamingDevice is null) { ActivityText = "请在通用设置中刷新并选择串流来源。"; return; }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            await _streaming.ConnectAsync(SelectedStreamingDevice.Id, timeout.Token);
        }
        catch (Exception ex) { if (!_exit) ActivityText = "串流连接未完成：" + ex.Message; }
    }
    private async Task DisconnectStreamingAsync()
    {
        try { await _streaming.DisconnectAsync(); }
        catch (Exception ex) { if (!_exit) ActivityText = "串流断开未完成：" + ex.Message; }
    }
    private async Task RefreshStreamingAsync()
    {
        var devices = await _streaming.DiscoverAsync(_lifetime.Token);
        StreamingDevices.Clear(); foreach (var device in devices) StreamingDevices.Add(device);
        SelectedStreamingDevice = StreamingDevices.FirstOrDefault(); Changed(nameof(SelectedStreamingDevice));
        _streamStatus = devices.Count == 0 ? "未找到可串流的设备。请先在 Windows 蓝牙设置中配对手机。" : "请选择音频来源并连接，在手机上播放音频。";
        Changed(nameof(StreamStatus));
    }
}
