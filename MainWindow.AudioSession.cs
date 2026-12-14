using Microsoft.Win32;
using PodBridge.Services;
using PodBridge.Protocol;

namespace PodBridge;

public partial class MainWindow
{
    private readonly AudioSessionPolicy _audioSession = new();
    private bool _locked, _sawOutside, _returnedOpen;
    private CancellationTokenSource? _returnDelay;
    private bool AutoSuspended => AudioSessionPolicy.Suspended(_locked, _settings.PauseConnectUntil, DateTimeOffset.Now);
    public bool RestorePreviousOutput
    {
        get => _settings.RestorePreviousOutput;
        set
        {
            SetOption(RestorePreviousOutput, value, () => _settings.RestorePreviousOutput = value, nameof(RestorePreviousOutput));
            if (!value) _audioSession.Reset();
        }
    }
    private void ClearAudioSession()
    {
        _handoff?.Cancel();
        _returnDelay?.Cancel();
        _returnDelay = null;
        _audioSession.Reset();
        _sawOutside = _returnedOpen = false;
    }
    private void SessionChanged(object sender, SessionSwitchEventArgs args)
    {
        if (args.Reason is not (SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock)) return;
        Ui(() =>
        {
            if (_qa || _exit) return;
            _locked = args.Reason == SessionSwitchReason.SessionLock;
            if (_locked) { _idlePause?.Cancel(); _seenWorn=false; _ = _keepAlive.StopAsync(); SuspendAutomaticActions(); DismissCasePopup("locked"); }
            else
            {
                _earbudPower.Reset(); _lastProcessed=null; _lastInventoryRefresh=default; _lastStateProbe=default; _lastEndpointCheck=default;
                _popupPolicy.Reset();
                _ = RunRecoveryAsync();
                ResumeAutomaticActions();
                if(_pendingNotice is {} notice)
                {
                    _pendingNotice=null;
                    if(DateTimeOffset.Now-_noticeAt<TimeSpan.FromMinutes(20)) NotifyCharge(notice);
                }
            }
            LogExperience(_locked ? "session-locked" : "session-unlocked");
        });
    }
    private void PauseAuto(int minutes)
    {
        _settings.PauseConnectUntil = minutes == 0 ? null : DateTimeOffset.Now.AddMinutes(minutes);
        _shell?.SetPause(_settings.PauseConnectUntil);
        if (minutes > 0) SuspendAutomaticActions(); else ResumeAutomaticActions();
        Changed(nameof(ConnectionHelp)); SaveSettings();
        ActivityText = ConnectionHelp;
        LogExperience("pause-auto minutes=" + minutes);
    }
    private void SuspendAutomaticActions()
    {
        if (_autoInFlight) _connectionCancellation?.Cancel();
        _wakePending = false;
        ClearAudioSession();
        ResetEarPolicies();
        Changed(nameof(ConnectionHelp));
    }
    private void ResumeAutomaticActions()
    {
        Changed(nameof(ConnectionHelp));
        if (AutoSuspended || !AutoConnectOnRemoval || _manualDisconnect) return;
        _reconnectPower.ClearFailures(); _lastAutoConnect = default;
        _endpointCacheTask = null;
        FastReconnectTick(null, EventArgs.Empty);
    }
    // The initial open with both buds docked is a pre-connect, not a return.
    private void TrackDocking(AirPodsReading r)
    {
        if (r.LeftInCase == false || r.RightInCase == false)
        {
            _returnDelay?.Cancel(); _returnDelay = null;
            _sawOutside = true; _returnedOpen = false;
        }
        else if (_sawOutside && _returnDelay == null && r is { LeftInCase:true, RightInCase:true, CaseOpen:true })
            _ = WaitForDockingAsync();
    }
    private async Task WaitForDockingAsync()
    {
        using var delay = _returnDelay = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        try
        {
            await Task.Delay(1100, delay.Token);
            if (!_sawOutside || _exit || AutoSuspended || !Fresh || CurrentReading is not { LeftInCase:true, RightInCase:true } r || !Identified(r)) return;
            _sawOutside = false; _returnedOpen = true;
            _timing.Reset();
            _handoff?.Cancel();
            if (_autoInFlight) _connectionCancellation?.Cancel();
            _autoOutputApplied = false; _wakePending = false;
            await RestoreAudioAsync();
        }
        catch (OperationCanceledException) { }
        finally { if (ReferenceEquals(_returnDelay, delay)) _returnDelay = null; }
    }
    private async Task RestoreAudioAsync()
    {
        var endpoint = _audioSession.Headphones;
        var previous = _audioSession.Previous;
        if (previous == null || endpoint == null || _exit || _qa || !RestorePreviousOutput || AutoSuspended || _manualDisconnect) return;
        var device = SelectedDevice?.Id;
        try
        {
            var outputs = await _windows.GetAudioOutputsAsync();
            if (_exit || AutoSuspended || !RestorePreviousOutput || device != SelectedDevice?.Id || _manualDisconnect
                || !_returnedOpen && !_reconnectPower.ClosedCase) return;
            if (_audioSession.Headphones != endpoint || _audioSession.Previous != previous) return;
            string? target = _audioSession.RestoreTarget(outputs.FirstOrDefault(o => o.IsDefault)?.Id, outputs.Any(o => o.Id == previous), RestorePreviousOutput);
            _audioSession.Reset();
            if (target == null)
            { LogExperience("return-output unchanged"); return; }
            var result = await _windows.ApplyOutputAsync(target, _lifetime.Token, expected:endpoint, restoring:true);
            LogExperience("return-output verified=" + result.Applied);
            if (result.Applied) ActivityText = "已恢复连接耳机前的声音输出。";
        }
        catch (Exception ex) { if (!_exit) LogExperience("return-output " + ex.GetType().Name); }
    }

    private async Task RecoverPlayerAsync()
    {
        try
        {
            string status=await BrowserOutput.RecoverAsync();
            if(status=="none" || _exit) return;
            LogExperience("player-recovery "+status);
            if(status!="restored") ActivityText="上次播放器切换未能自动核验。可在 Windows 音量混合器检查应用的输出设置。";
        }
        catch(Exception ex) { if(!_exit) LogExperience("player-recovery "+ex.GetType().Name); }
    }
    private CancellationTokenSource? _handoff;
    public bool FollowBrowserAudio
    {
        get => _settings.FollowBrowserAudio;
        set
        {
            SetOption(FollowBrowserAudio, value, () => _settings.FollowBrowserAudio = value, nameof(FollowBrowserAudio));
            if (!value) _handoff?.Cancel();
        }
    }
    private async Task VerifyHandoffAsync(string device, string endpoint, string? previous)
    {
        _handoff?.Cancel();
        if (!FollowBrowserAudio || _exit || AutoSuspended || _qa || !OperatingSystem.IsWindowsVersionAtLeast(10,0,22000)) return;
        using var watch = _handoff = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = watch.Token;
        watch.CancelAfter(TimeSpan.FromSeconds(38));
        bool observed=false, attempted=false;
        var policy = new HandoffPolicy();
        string? old=previous==endpoint ? null : previous;
        bool Current() => !token.IsCancellationRequested && !_exit && !AutoSuspended && !_manualDisconnect
            && !_returnedOpen && !_reconnectPower.ClosedCase && SelectedDevice?.Id==device;
        try
        {
            int burst=0;
            for (int i=0;i<36;i++)
            {
                await Task.Delay(i<7 || burst>0 ? 180 : i<14 ? 500 : 1800,token);
                if (!Current() || await _windows.DefaultRenderIdAsync()!=endpoint) return;
                bool signal=await AudioEndpointControl.HasSignalAsync(endpoint);
                var audible=signal ? await BrowserOutput.ActiveAsync(endpoint,true) : Array.Empty<BrowserOutput.Browser>();
                if (!observed && audible.Length>0)
                {
                    observed=true;
                    LogExperience($"player-signal refreshed={attempted} " + _timing.Summary(DateTimeOffset.Now));
                }
                if(old==null && (i<4 || i%3==0))
                {
                    var candidates=new List<string>();
                    foreach(var output in await _windows.GetAudioOutputsAsync())
                        if(output.Id!=endpoint && (await BrowserOutput.ActiveAsync(output.Id,true)).Length>0) candidates.Add(output.Id);
                    if(candidates.Count==1) old=candidates[0];
                }
                if (old==null) { if(observed && i>=6) return; continue; }
                var playing=await BrowserOutput.ActiveAsync(old,true);
                var stuck=policy.Observe(playing, audible);
                if (playing.Length>0 && burst==0) burst=3;
                if (burst>0) burst--;
                if (observed && playing.Length==0 && i>=6) return;
                foreach(var player in stuck)
                {
                    if(!Current() || await _windows.DefaultRenderIdAsync()!=endpoint) return;
                    try
                    {
                        if(!await BrowserOutput.FollowsDefaultAsync(player)) { LogExperience("player-output pinned-preserved"); continue; }
                    }
                    catch (Exception ex) { LogExperience("player-output unavailable "+ex.GetType().Name); continue; }
                    var volume=await AudioEndpointControl.ReadAsync(endpoint);
                    if (volume.Muted || volume.VolumePercent==0) return;
                    if (!Current() || !(await BrowserOutput.ActiveAsync(old,true)).Contains(player)
                        || (await BrowserOutput.ActiveAsync(endpoint,true)).Contains(player)) continue;
                    attempted=true;
                    bool reset=await BrowserOutput.RefreshAsync(player,endpoint,token);
                    LogExperience("player-output preference-restored=" + reset);
                    if(!reset) { await RecoverPlayerAsync(); return; }
                }
            }
            if (Current() && attempted && !observed) ActivityText="已切换默认输出，尚未检测到播放器在耳机出声。";
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (attempted && !_exit) await RecoverPlayerAsync();
            if (Current()) LogExperience($"audio-signal unavailable {error.GetType().Name} {error.HResult:X8}");
        }
        finally { if (ReferenceEquals(_handoff,watch)) _handoff=null; }
    }
}
