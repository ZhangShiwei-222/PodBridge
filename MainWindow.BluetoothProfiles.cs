using PodBridge.Services;

namespace PodBridge;

public partial class MainWindow
{
    private readonly BluetoothConnectionService _profiles = new();
    private bool _profileBusy;
    private string _handsFreeStatus = "点击查询，查看所选耳机的 Windows 免提服务状态。";
    public string HandsFreeStatus { get => _handsFreeStatus; private set { _handsFreeStatus = value; Changed(); } }
    public bool CanManageBluetoothProfiles => !_qa && !_aapConfigurationBusy && !_profileBusy
        && !BluetoothConnectionService.NativeOperationPending && !BluetoothRadioControl.OperationPending && SelectedDevice?.BluetoothAddress is > 0;
    private string _radioStatus = "电源控制会影响此适配器上的所有蓝牙连接。";
    private bool _radioPausedAutoConnect, _manualBeforeRadioOff;
    public string RadioStatus { get => _radioStatus; private set { _radioStatus = value; Changed(); } }
    public bool CanManageBluetoothRadio => !_qa && !_aapConfigurationBusy && !_profileBusy
        && !BluetoothConnectionService.NativeOperationPending && !BluetoothRadioControl.OperationPending;
    private async Task ManageRadioAsync(string action)
    {
        if (!CanManageBluetoothRadio) return;
        _profileBusy = true; RefreshProfileControls();
        try
        {
            var result = action == "query" ? await BluetoothRadioControl.QueryAsync()
                : await BluetoothRadioControl.SetAsync(action switch { "on" => true, "off" => false, _ => null });
            RadioStatus = result.Message;
            ActivityText = RadioStatus;
            if (result.Success && action != "query")
            {
                if (result.State == "Off")
                {
                    if (!_radioPausedAutoConnect) _manualBeforeRadioOff = _manualDisconnect;
                    _radioPausedAutoConnect = true; _manualDisconnect = true;
                    _connectionCancellation?.Cancel(); _bluetooth.Stop(); _scanning = false;
                    await _keepAlive.StopAsync();
                }
                else if (result.State == "On")
                {
                    if (_radioPausedAutoConnect) _manualDisconnect = _manualBeforeRadioOff;
                    _radioPausedAutoConnect = false;
                    await StartScanAsync();
                }
            }
            if (result.Success && result.Changed) { _autoOutputApplied = false; ResetEarPolicies(); await RefreshDevicesAsync(); }
        }
        finally { _profileBusy = false; RefreshProfileControls(); }
    }
    public bool DisableHandsFreeOnConnect
    {
        get => _settings.DisableHandsFreeOnConnect;
        set => SetOption(DisableHandsFreeOnConnect, value, () => _settings.DisableHandsFreeOnConnect = value, nameof(DisableHandsFreeOnConnect));
    }
    private void RefreshProfileControls()
    { Changed(nameof(CanManageBluetoothProfiles)); Changed(nameof(CanManageBluetoothRadio)); RefreshAapControls(); }
    private async Task ManageHandsFreeAsync(bool? enabled, bool automatic = false)
    {
        if (!CanManageBluetoothProfiles || SelectedDevice is not { } selected) return;
        if (automatic && (!DisableHandsFreeOnConnect || !selected.IsConnected)) return;
        _profileBusy = true; RefreshProfileControls();
        HandsFreeStatus = enabled is null ? "正在查询免提服务…" : enabled.Value ? "正在启用免提服务…" : "正在禁用免提服务…";
        try
        {
            var result = enabled is null
                ? await _profiles.QueryAsync(selected.BluetoothAddress, BluetoothAudioService.HandsFree, _lifetime.Token)
                : await _profiles.SetServiceEnabledAsync(selected.BluetoothAddress, BluetoothAudioService.HandsFree, enabled.Value, _lifetime.Token);
            if (SelectedDevice?.BluetoothAddress != selected.BluetoothAddress || _exit) return;
            string observed = result.ServiceEnabled switch { true => "已启用 · 可用于耳机通话", false => "已禁用 · 耳机麦克风不可用", _ => "尚未确认" };
            HandsFreeStatus = result.Outcome is BluetoothServiceOutcome.Observed or BluetoothServiceOutcome.Applied or BluetoothServiceOutcome.AlreadySet
                ? observed : observed + "。" + result.Message;
            ActivityText = "免提服务：" + HandsFreeStatus;
            LogExperience($"handsfree automatic={automatic} requested={enabled} outcome={result.Outcome} observed={result.ServiceEnabled} native={result.NativeError}");
        }
        catch (Exception ex) { if (!_exit) HandsFreeStatus = "免提服务操作未完成：" + ex.GetType().Name; }
        finally { _profileBusy = false; RefreshProfileControls(); }
    }
}
