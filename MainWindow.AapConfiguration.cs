using System.ComponentModel;
using PodBridge.Protocol;
using PodBridge.Services;

namespace PodBridge;

public partial class MainWindow
{
    private bool _aapConfigurationBusy;
    private AapSavedConfiguration? _aapMicJob, _aapTapJob;
    private MicrophonePhysicalCheck? _aapMicCheck;
    private TapPhysicalCheck? _aapTapCheck;
    private string _aapConfigurationStatus = "按需读取或配置耳机。";
    private AapConfigurationValues? _aapValues;
    private string _aapLastRun = "尚未执行配置作业";
    public string AapLastRun { get => _aapLastRun; private set { _aapLastRun = value; Changed(); } }
    public Choice[] AapMicrophoneChoices { get; } = { new("auto", "自动选择"), new("left", "始终使用左侧"), new("right", "始终使用右侧") };
    public string? AapMicrophone { get => _settings.AapMicrophoneMode; set { if (value is not ("auto" or "left" or "right")) return; _settings.AapMicrophoneMode = value; Changed(); RefreshAapControls(); SaveSettings(); } }
    public Choice[] AapTapChoices { get; } = { new("next", "下一首"), new("previous", "上一首"), new("play-pause", "播放／暂停"), new("siri", "Siri"), new("off", "关闭") };
    public string AapTapLeft { get => _settings.AapTapLeft; set { if (!TapUserVerification.ValidAction(value)) return; _settings.AapTapLeft = value; Changed(); RefreshAapControls(); SaveSettings(); } }
    public string AapTapRight { get => _settings.AapTapRight; set { if (!TapUserVerification.ValidAction(value)) return; _settings.AapTapRight = value; Changed(); RefreshAapControls(); SaveSettings(); } }
    public bool CanApplyAapDoubleTap => CanReadAapConfiguration && TapUserVerification.ValidAction(AapTapLeft) && TapUserVerification.ValidAction(AapTapRight);
    public bool CanVerifyAapMicrophone => !_qa && !_aapConfigurationBusy && MicrophoneUserVerification.Matches(_aapMicJob, AapMicrophone);
    public bool CanVerifyAapDoubleTap => !_qa && !_aapConfigurationBusy && TapUserVerification.Matches(_aapTapJob, AapTapLeft, AapTapRight, _settings.AapFirstTapIsRight);
    public bool CanSwapAapDoubleTap => CanApplyAapDoubleTap && AapTapLeft != AapTapRight;
    public bool CanReadAapConfiguration => !_qa && !_aapConfigurationBusy && !_profileBusy && !BluetoothConnectionService.NativeOperationPending && !BluetoothRadioControl.OperationPending
        && SelectedDevice?.BluetoothAddress == TransientAapRunner.ReviewedDeviceAddress && TransientAapRunner.FindToolkit() is not null && TransientAapRunner.BlockReason() is null;
    public bool CanApplyAapMicrophone => CanReadAapConfiguration && AapMicrophone is "auto" or "left" or "right";
    public bool AapHardwareControlsEnabled => !_aapConfigurationBusy && !_profileBusy && !BluetoothConnectionService.NativeOperationPending && !BluetoothRadioControl.OperationPending;
    public string AapConfigurationStatus { get => _aapConfigurationStatus; private set { _aapConfigurationStatus = value; Changed(); } }
    private static string MicLabel(string? mode) => mode switch { "auto" => "自动选择", "left" => "始终左侧", "right" => "始终右侧", _ => "未知" };
    public string AapMicrophoneCurrent => _aapMicCheck is { } check ? $"上次核验：{MicLabel(check.Mode)} · iPhone {check.CheckedAt:MM-dd HH:mm}"
        : _aapValues?.Microphone is { } mode ? $"{MicLabel(mode switch { AapMicrophoneMode.Left => "left", AapMicrophoneMode.Right => "right", _ => "auto" })} · 设备回报"
        : _aapMicJob is { WriteSent: true } job ? $"已发送：{MicLabel(job.RequestedMicrophone)} · 等待核验" : "尚未读取或核验";
    private static string AapTapLabel(AapDoubleTapAction? action) => action switch
    { AapDoubleTapAction.Siri => "Siri", AapDoubleTapAction.PlayPause => "播放／暂停", AapDoubleTapAction.NextTrack => "下一首", AapDoubleTapAction.PreviousTrack => "上一首", AapDoubleTapAction.Off => "关闭", _ => "未回报" };
    public string AapDoubleTapText => _aapTapCheck is { } check
        ? $"上次实测：左耳 {TapLabel(check.LeftAction)} ／ 右耳 {TapLabel(check.RightAction)} · {check.CheckedAt:MM-dd HH:mm}"
        : _aapTapJob is { TapWriteSent: true } job ? $"上次发送：左耳 {TapLabel(job.TapLeft)} ／ 右耳 {TapLabel(job.TapRight)} · 等待实测"
        : "尚未配置双击动作。Siri 需要受支持的 Apple 设备。";
    private static string TapLabel(string? action) => AapTapLabel(AapConfiguration.TapAction(action));
    private void RefreshAapControls()
    { foreach (string property in new[] { nameof(CanReadAapConfiguration), nameof(CanApplyAapMicrophone), nameof(AapHardwareControlsEnabled), nameof(CanApplyAapDoubleTap), nameof(CanVerifyAapMicrophone), nameof(CanVerifyAapDoubleTap), nameof(CanSwapAapDoubleTap) }) Changed(property); }
    private void LoadAapHistory()
    {
        _aapValues = null;
        _aapMicJob = null; _aapTapJob = null; _aapMicCheck = null; _aapTapCheck = null;
        AapLastRun = "尚未执行配置作业";
        string? blocked = TransientAapRunner.BlockReason();
        AapConfigurationStatus = blocked ?? "按需读取或发送硬件配置，日常监听不启动此工具。";
        if (!_qa && SelectedDevice is { } selected && AapJobHistory.Load(selected.BluetoothAddress) is { } saved)
        {
            _aapValues = saved.Values;
            AapLastRun = $"最近作业 {saved.ObservedAt:MM-dd HH:mm} · Windows 蓝牙已恢复";
            AapConfigurationStatus = saved.WriteSent
                ? saved.ConfigurationConfirmed ? "上次写入已收到设备回报；切回 Windows 后的持久性尚待核验。"
                    : "上次已发送麦克风设置，但耳机未回报确认；当前生效状态未知。"
                : "AAP 通道已验证连通。只读观察未回报的设置保持未知。";
        }
        if (!_qa && SelectedDevice is { } peer)
        {
            _aapMicJob = AapJobHistory.LoadMicrophone(peer.BluetoothAddress);
            _aapTapJob = AapJobHistory.LoadTap(peer.BluetoothAddress);
            _aapMicCheck = MicrophoneUserVerification.Load(peer.BluetoothAddress, _aapMicJob);
            _aapTapCheck = TapUserVerification.Load(peer.BluetoothAddress, _aapTapJob);
            if (_aapMicCheck is not null) AapConfigurationStatus = "麦克风已在 iPhone 核验。此型号未直接回报该设置；核验记录与原始作业分别保存。";
        }
        if (blocked is not null) AapConfigurationStatus = blocked;
        Changed(nameof(AapMicrophoneCurrent)); Changed(nameof(AapDoubleTapText)); RefreshAapControls();
    }
    private void VerifyAapConfiguration(bool taps)
    {
        if (!(taps ? CanVerifyAapDoubleTap : CanVerifyAapMicrophone)) return;
        string prompt = taps ? "已分别在左耳、右耳实测双击，实际动作均与所选设置一致？" : $"已在 iPhone 的 AirPods 麦克风页核对，当前选中“{MicLabel(AapMicrophone)}”？";
        if (System.Windows.MessageBox.Show(this, prompt, "记录实测结果", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) != System.Windows.MessageBoxResult.Yes) return;
        try
        {
            if (taps) _aapTapCheck = TapUserVerification.Record(_aapTapJob!, AapTapLeft, AapTapRight, _settings.AapFirstTapIsRight);
            else _aapMicCheck = MicrophoneUserVerification.Record(_aapMicJob!, AapMicrophone!);
            Changed(nameof(AapMicrophoneCurrent)); Changed(nameof(AapDoubleTapText));
            AapConfigurationStatus = "已记录你的实测反馈，原始设备报文保持不变。";
        }
        catch (Exception ex) { AapConfigurationStatus = ex.Message; }
    }
    private async Task SwapAapDoubleTapAsync()
    {
        if (!CanSwapAapDoubleTap) return;
        _settings.AapFirstTapIsRight = !_settings.AapFirstTapIsRight; SaveSettings();
        await RunAapConfigurationAsync(true, true);
    }
    private async Task RunAapConfigurationAsync(bool apply, bool taps = false)
    {
        if (!(taps ? CanApplyAapDoubleTap : apply ? CanApplyAapMicrophone : CanReadAapConfiguration)) return;
        var selected = SelectedDevice!;
        string? microphone = apply && !taps ? AapMicrophone : null;
        string left = AapTapLeft, right = AapTapRight; bool firstIsRight = _settings.AapFirstTapIsRight;
        bool wasScanning = _scanning, wasManualDisconnect = _manualDisconnect;
        bool safeToResume = true;
        _aapConfigurationBusy = true; RefreshAapControls();
        Changed(nameof(CanManageBluetoothProfiles));
        Changed(nameof(CanManageBluetoothRadio));
        _manualDisconnect = true; _connectionCancellation?.Cancel();
        _timer.Stop(); _reconnectTimer.Stop();
        _scanning = false; _bluetooth.Stop(); _aap.Stop(); ResetEarPolicies(); _windows.CancelSpeech();
        try
        {
            await _keepAlive.StopAsync();
            // Let our previous reconnect finish before allowing the helper to
            // take the adapter. No driver changes happen during this wait.
            for (int attempt = 0; _connecting && attempt < 100; attempt++) await Task.Delay(100);
            if (_connecting) throw new InvalidOperationException("上一次连接仍在结束，请稍后重试。");
            safeToResume = false;
            TransientAapRunResult run;
            try { run = taps
                ? await TransientAapRunner.RunTapAsync(selected.BluetoothAddress, left, right, firstIsRight, status => Ui(() => AapConfigurationStatus = status))
                : await TransientAapRunner.RunAsync(selected.BluetoothAddress, microphone, status => Ui(() => AapConfigurationStatus = status)); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { safeToResume = true; AapConfigurationStatus = "管理员请求已取消，未更换驱动或写入耳机配置；正在恢复正常监听。"; return; }
            catch (Win32Exception) { safeToResume = true; throw; }
            catch (AapJobNotStartedException) { safeToResume = true; throw; }
            safeToResume = run.SafeToResumeBluetooth;
            if (!safeToResume) TransientAapRunner.BlockHardware("AAP 蓝牙接管或恢复未通过本机核验，硬件操作已停用。", run.ResultPath);
            var result = run.Configuration;
            LoadAapHistory();
            bool writeSent = taps ? result.TapWriteSent : _aapMicJob?.ResultPath == run.ResultPath && _aapMicJob.WriteSent;
            if (AapJobHistory.Load(selected.BluetoothAddress) is { } saved)
                AapLastRun = $"最近作业 {saved.ObservedAt:MM-dd HH:mm} · " + (safeToResume ? "Windows 蓝牙已恢复" : "需要查看恢复记录");
            _aapValues = result.Values;
            Changed(nameof(AapMicrophoneCurrent)); Changed(nameof(AapDoubleTapText));
            if (result.Values.Microphone is { } observed)
                AapMicrophone = observed switch { AapMicrophoneMode.Left => "left", AapMicrophoneMode.Right => "right", _ => "auto" };
            AapConfigurationStatus = result.Success
                ? apply ? result.ConfigurationConfirmed ? $"耳机已回报所选{(taps ? "双击" : "麦克风")}设置，Windows 蓝牙已恢复；重连后的持久性仍待验。" : "未收到匹配确认；不能视为已应用。"
                    : "配置读取已结束，Windows 蓝牙已恢复。未回报的项目保持未知。"
                : safeToResume && apply && writeSent ? "设置报文已发送，耳机未返回匹配确认。请实测或在 iPhone 核对后记录结果；Windows 蓝牙已恢复。"
                    : (safeToResume ? "配置作业未完成，蓝牙已恢复或未被修改。" : "蓝牙恢复未确认，已暂停自动连接，请查看恢复记录。") + " " + result.Error;
            ActivityText = AapConfigurationStatus + " 结果：" + run.ResultPath;
        }
        catch (Exception ex) { AapConfigurationStatus = "配置未完成：" + ex.Message; ActivityText = AapConfigurationStatus; }
        finally
        {
            _aapConfigurationBusy = false; RefreshAapControls();
            Changed(nameof(CanManageBluetoothProfiles));
            Changed(nameof(CanManageBluetoothRadio));
            if (!_exit && safeToResume)
            {
                _manualDisconnect = wasManualDisconnect; _autoOutputApplied = false;
                if (wasScanning) await StartScanAsync();
                await RefreshDevicesAsync(); await RefreshAudioAsync(); _timer.Start(); _reconnectTimer.Start();
            }
        }
    }
}
