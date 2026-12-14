using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using Windows.Media.Control;
using Windows.Media.SpeechSynthesis;
using Windows.Storage.Streams;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace PodBridge.Services;

/// <summary>Explicit user actions only. Construction never changes audio or media state.</summary>
public sealed class WindowsIntegration : IDisposable
{
    private readonly BlockingCollection<Action> _audioQueue = new();
    private readonly Thread _audioThread;
    private readonly SemaphoreSlim _mediaGate = new(1, 1);
    private readonly SemaphoreSlim _speechGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _speechStateGate = new();
    private CancellationTokenSource? _currentSpeech;
    private long _speechGeneration;
    private NotificationSpeechOptions _speechOptions = new();
    private readonly ConcurrentDictionary<string, string> _notificationApps = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _disabledNotificationApps = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _notificationGate = new(1, 1);
    private HashSet<uint>? _seenNotificationIds;
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _lastSession;
    private string _sessionId = "";
    private volatile bool _disposed;

    public WindowsIntegration()
    {
        _audioThread = new Thread(AudioLoop) { IsBackground = true, Name = "PodBridge Audio COM" };
        _audioThread.SetApartmentState(ApartmentState.MTA);
        _audioThread.Start();
    }

    private void AudioLoop()
    {
        int hr = CoInitializeEx(IntPtr.Zero, 0);
        try
        {
            foreach (var work in _audioQueue.GetConsumingEnumerable()) work();
        }
        finally { if (hr >= 0) CoUninitialize(); }
    }

    private Task<T> AudioAsync<T>(Func<T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_disposed) return Task.FromException<T>(new ObjectDisposedException(nameof(WindowsIntegration)));
        try
        {
            _audioQueue.Add(() =>
            {
                try { if (_disposed) throw new ObjectDisposedException(nameof(WindowsIntegration)); tcs.SetResult(work()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
        }
        catch (InvalidOperationException) { tcs.TrySetException(new ObjectDisposedException(nameof(WindowsIntegration))); }
        return tcs.Task;
    }

    private async Task<GlobalSystemMediaTransportControlsSession?> CurrentSessionAsync()
    {
        ThrowIfUnavailable();
        _manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(_lifetime.Token);
        ThrowIfUnavailable();
        var session = _manager.GetCurrentSession();
        if (session is null) { _lastSession = null; _sessionId = ""; return null; }
        if (_lastSession is null || !session.Equals(_lastSession))
        {
            _lastSession = session;
            // A fresh token also distinguishes a replacement session from the same application.
            _sessionId = session.SourceAppUserModelId + ":" + Guid.NewGuid().ToString("N");
        }
        return session;
    }

    public async Task<string> GetCurrentMediaSessionIdAsync()
    {
        if (_disposed) return "";
        bool entered = false;
        try
        {
            await _mediaGate.WaitAsync(_lifetime.Token); entered = true;
            ThrowIfUnavailable();
            await CurrentSessionAsync(); ThrowIfUnavailable();
            return _sessionId;
        }
        catch { return ""; }
        finally { if (entered) _mediaGate.Release(); }
    }

    public async Task<(string SessionId, bool IsPlaying)> GetMediaStateAsync()
    {
        if (_disposed) return ("", false);
        bool entered = false;
        try
        {
            await _mediaGate.WaitAsync(_lifetime.Token); entered = true;
            ThrowIfUnavailable();
            var session = await CurrentSessionAsync();
            ThrowIfUnavailable();
            return (_sessionId, session?.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing);
        }
        catch { return ("", false); }
        finally { if (entered) _mediaGate.Release(); }
    }

    public Task<string> SendMediaAsync(string action) => SendMediaForSessionAsync(action, null);

    public async Task<string> SendMediaForSessionAsync(string action, string? expectedSessionId, Func<bool>? stillAllowed = null)
    {
        if (_disposed) return "媒体控制失败：服务已关闭。";
        if (action is not ("play" or "pause" or "toggle" or "next" or "previous"))
            return "媒体控制失败：未知操作。";
        bool entered = false;
        try
        {
            await _mediaGate.WaitAsync(_lifetime.Token); entered = true;
            ThrowIfUnavailable();
            if (stillAllowed is not null && !stillAllowed()) return "媒体控制已取消：操作上下文已改变。";
            var session = await CurrentSessionAsync();
            ThrowIfUnavailable();
            if (session is null) return "媒体控制失败：当前没有可控制的播放会话。";
            if (expectedSessionId is not null && (expectedSessionId.Length == 0 || expectedSessionId != _sessionId))
                return "媒体控制已取消：播放会话已改变。";
            if (stillAllowed is not null && !stillAllowed()) return "媒体控制已取消：操作上下文已改变。";
            ThrowIfUnavailable();
            bool ok = action switch
            {
                "play" => await session.TryPlayAsync().AsTask(_lifetime.Token),
                "pause" => await session.TryPauseAsync().AsTask(_lifetime.Token),
                "toggle" => await session.TryTogglePlayPauseAsync().AsTask(_lifetime.Token),
                "next" => await session.TrySkipNextAsync().AsTask(_lifetime.Token),
                "previous" => await session.TrySkipPreviousAsync().AsTask(_lifetime.Token),
                _ => false
            };
            ThrowIfUnavailable();
            return ok ? "媒体控制成功：播放器已接受指令。" : "媒体控制失败：播放器拒绝或不支持此指令。";
        }
        catch (OperationCanceledException) { return "媒体控制已取消：服务已关闭。"; }
        catch (Exception ex) { return "媒体控制失败：" + ex.Message; }
        finally { if (entered) _mediaGate.Release(); }
    }

    private void ThrowIfUnavailable()
    {
        _lifetime.Token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public async Task<IReadOnlyList<AudioOutput>> GetAudioOutputsAsync()
    {
        return await AudioAsync<IReadOnlyList<AudioOutput>>(() =>
        {
            IMMDeviceEnumerator? enumerator = null;
            IMMDeviceCollection? collection = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)CoreAudioNative.CreateEnumeratorObject();
                string? defaultId = DefaultId(enumerator, 1);
                Check(enumerator.EnumAudioEndpoints(0, 1, out collection));
                Check(collection.GetCount(out uint count));
                var result = new List<AudioOutput>();
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice? device = null;
                    try
                    {
                        Check(collection.Item(i, out device));
                        Check(device.GetId(out string id));
                        string name = PropertyText(device, new PropertyKey(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14)) ?? id;
                        result.Add(new AudioOutput(id, name, string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase)));
                    }
                    finally { Release(device); }
                }
                return result;
            }
            finally { Release(collection); Release(enumerator); }
        });
    }

    public Task<string?> DefaultRenderIdAsync() => AudioAsync(() =>
    {
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)CoreAudioNative.CreateEnumeratorObject();
            return DefaultId(enumerator, 1);
        }
        finally { Release(enumerator); }
    });
    public sealed record OutputResult(bool Applied, string Message, bool Superseded = false);
    public async Task<string> SetDefaultOutputAsync(string id) => (await ApplyOutputAsync(id)).Message;
    public async Task<OutputResult> ApplyOutputAsync(string id, CancellationToken token = default, string? expected = null, bool restoring = false)
    {
        if (string.IsNullOrWhiteSpace(id)) return new(false, "切换失败：请选择有效的音频输出设备。");
        try
        {
            return await AudioAsync<OutputResult>(() =>
            {
                IMMDeviceEnumerator? enumerator = null;
                IMMDevice? device = null;
                IPolicyConfig? policy = null;
                try
                {
                    enumerator = (IMMDeviceEnumerator)CoreAudioNative.CreateEnumeratorObject();
                    Check(enumerator.GetDevice(id, out device));
                    Check(device.GetState(out uint state));
                    if (state != 1) return new(false, "切换失败：音频输出设备当前不可用。");
                    // The selected id must be an active render endpoint, never a recording device.
                    if (!IsActiveRender(enumerator, id)) return new(false, "切换失败：该设备不是有效的音频输出。");
                    string? oldConsole = DefaultId(enumerator, 0);
                    string? oldMedia = DefaultId(enumerator, 1);
                    token.ThrowIfCancellationRequested();
                    if (oldConsole == id && oldMedia == id)
                        return new(true, "已确认当前默认播放设备。");
                    if (expected != null && !Protocol.AudioSessionPolicy.CanChange(oldConsole, oldMedia, expected, id, restoring))
                        return new(false, "声音输出已改变，保留当前选择。", true);
                    policy = (IPolicyConfig)new PolicyConfigClient();
                    Check(policy.SetDefaultEndpoint(id, 0));
                    try { Check(policy.SetDefaultEndpoint(id, 1)); }
                    catch (Exception ex)
                    {
                        if (oldConsole is not null) policy.SetDefaultEndpoint(oldConsole, 0);
                        if (oldMedia is not null) policy.SetDefaultEndpoint(oldMedia, 1);
                        bool restored = string.Equals(DefaultId(enumerator, 0), oldConsole, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(DefaultId(enumerator, 1), oldMedia, StringComparison.OrdinalIgnoreCase);
                        return new(false, restored ? "切换失败：已恢复原默认设备。" + ex.Message
                            : "切换未完整完成，恢复原默认设备也未通过核验，请检查 Windows 音频设置。" + ex.Message);
                    }
                    bool ok = string.Equals(DefaultId(enumerator, 0), id, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(DefaultId(enumerator, 1), id, StringComparison.OrdinalIgnoreCase);
                    if (!ok)
                    {
                        if (oldConsole is not null) policy.SetDefaultEndpoint(oldConsole, 0);
                        if (oldMedia is not null) policy.SetDefaultEndpoint(oldMedia, 1);
                    }
                    return new(ok, ok ? "切换成功：默认播放设备已更新。" : "切换失败：系统未确认默认设备变更，已尝试恢复原设置。");
                }
                finally { Release(policy); Release(device); Release(enumerator); }
            });
        }
        catch (Exception ex) { return new(false, "切换失败：此 Windows 版本的音频策略接口不可用或操作被拒绝。" + ex.Message); }
    }

    public string? GetDefaultOutputContainerId()
    {
        if (_disposed) return null;
        try { return AudioAsync(ReadDefaultContainerId).GetAwaiter().GetResult(); }
        catch { return null; }
    }

    public Task<string?> GetDefaultOutputContainerIdAsync() => AudioAsync(ReadDefaultContainerId);

    public bool HasNotificationAccess()
    {
        if (_disposed) return false;
        try { return UserNotificationListener.Current.GetAccessStatus() == UserNotificationListenerAccessStatus.Allowed; }
        catch { return false; }
    }

    public NotificationAccessInfo GetNotificationAccessInfo()
    {
        bool packaged;
        try { _ = Windows.ApplicationModel.Package.Current.Id.FullName; packaged = true; }
        catch { packaged = false; }
        bool allowed = HasNotificationAccess();
        return new(packaged, allowed, allowed ? "Windows 已允许通知访问；启用后仅朗读新通知。"
            : !packaged ? "尚未获得通知访问。便携运行可能受 Windows 权限或包身份限制，请点击权限按钮检查。"
            : "尚未获得通知访问权限，请通过权限按钮请求。");
    }

    public IReadOnlyList<InstalledSpeechVoice> GetInstalledVoices() => SpeechSynthesizer.AllVoices
        .Select(v => new InstalledSpeechVoice(v.Id, v.DisplayName, v.Language, v.Gender.ToString())).ToArray();

    public NotificationSpeechOptions GetSpeechOptions()
    {
        lock (_speechStateGate) return _speechOptions;
    }

    public void ConfigureSpeech(NotificationSpeechOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!double.IsFinite(options.SpeakingRate) || options.SpeakingRate < 0.5 || options.SpeakingRate > 6)
            throw new ArgumentOutOfRangeException(nameof(options), "语速必须为 0.5–6。");
        if (!double.IsFinite(options.Volume) || options.Volume < 0 || options.Volume > 1)
            throw new ArgumentOutOfRangeException(nameof(options), "音量必须为 0–1。");
        if (!string.IsNullOrEmpty(options.VoiceId) && !SpeechSynthesizer.AllVoices.Any(v => v.Id == options.VoiceId))
            throw new ArgumentException("所选语音未安装。", nameof(options));
        lock (_speechStateGate) _speechOptions = options;
    }

    public void SetNotificationAppEnabled(string appId, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        if (enabled) _disabledNotificationApps.TryRemove(appId, out _);
        else _disabledNotificationApps[appId] = 0;
    }

    /// <summary>Known senders only; exposes app metadata, never notification contents.</summary>
    public IReadOnlyList<NotificationSourceApp> GetNotificationApps() => _notificationApps
        .Select(p => new NotificationSourceApp(p.Key, p.Value, !_disabledNotificationApps.ContainsKey(p.Key)))
        .OrderBy(p => p.DisplayName).ToArray();

    public async Task<IReadOnlyList<NotificationSourceApp>> GetNotificationAppsAsync()
    {
        ThrowIfUnavailable();
        if (!HasNotificationAccess()) return GetNotificationApps();
        var items = await UserNotificationListener.Current.GetNotificationsAsync(NotificationKinds.Toast).AsTask(_lifetime.Token);
        RememberNotificationApps(items);
        return GetNotificationApps();
    }

    private void RememberNotificationApps(IEnumerable<UserNotification> notifications)
    {
        foreach (var item in notifications)
        {
            var app = item.AppInfo;
            if (app is not null && !string.IsNullOrWhiteSpace(app.AppUserModelId))
                _notificationApps[app.AppUserModelId] = app.DisplayInfo.DisplayName;
        }
    }

    /// <summary>Call only from an explicit permission button; never from startup or a timer.</summary>
    public async Task<string> RequestNotificationAccessAsync()
    {
        if (_disposed) return "通知权限失败：服务已关闭。";
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return "通知权限失败：界面不可用。";
        try
        {
            var status = await (await dispatcher.InvokeAsync(async () => await UserNotificationListener.Current.RequestAccessAsync()));
            if (status == UserNotificationListenerAccessStatus.Allowed)
            {
                await _notificationGate.WaitAsync();
                try { _seenNotificationIds = null; }
                finally { _notificationGate.Release(); }
                return "通知访问已允许：启用朗读后只处理新通知。";
            }
            return status == UserNotificationListenerAccessStatus.Denied
                ? "通知访问被拒绝，请在 Windows 隐私设置中检查通知访问权限。"
                : "通知访问尚未允许，通知朗读保持关闭。";
        }
        catch (Exception ex)
        {
            return "通知访问不可用：Windows 拒绝访问或当前运行身份缺少通知监听能力。" + ex.Message;
        }
    }

    public async Task ResetNotificationBaselineAsync()
    {
        await _notificationGate.WaitAsync();
        try { _seenNotificationIds = null; }
        finally { _notificationGate.Release(); }
    }

    /// <summary>No permission prompt and no persistence. First poll seeds ids without exposing historical text.</summary>
    public async Task<IReadOnlyList<string>> GetNewNotificationTextsAsync()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(WindowsIntegration));
        await _notificationGate.WaitAsync();
        try
        {
            if (!HasNotificationAccess())
            {
                _seenNotificationIds = null;
                throw new UnauthorizedAccessException("通知访问未允许或当前便携版缺少通知监听包身份，请关闭通知朗读。权限只能通过按钮主动请求。");
            }
            IReadOnlyList<UserNotification> notifications;
            try { notifications = await UserNotificationListener.Current.GetNotificationsAsync(NotificationKinds.Toast); }
            catch (Exception ex)
            {
                _seenNotificationIds = null;
                throw new InvalidOperationException("通知读取失败，请关闭通知朗读。当前 Windows/应用身份不支持此接口。", ex);
            }
            var ids = notifications.Select(n => n.Id).ToHashSet();
            RememberNotificationApps(notifications);
            if (_seenNotificationIds is null)
            {
                _seenNotificationIds = ids;
                return Array.Empty<string>();
            }
            var fresh = notifications.Where(n => !_seenNotificationIds.Contains(n.Id)
                    && n.AppInfo is not null && !_disabledNotificationApps.ContainsKey(n.AppInfo.AppUserModelId))
                .OrderByDescending(n => n.CreationTime).Take(3).OrderBy(n => n.CreationTime).ToArray();
            _seenNotificationIds = ids;
            var result = new List<string>();
            foreach (var notification in fresh)
            {
                if (_disabledNotificationApps.ContainsKey(notification.AppInfo.AppUserModelId)) continue;
                var binding = notification.Notification.Visual.GetBinding(KnownNotificationBindings.ToastGeneric);
                if (binding is null) continue;
                var parts = binding.GetTextElements().Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t));
                string body = string.Join("。", parts);
                if (string.IsNullOrWhiteSpace(body)) continue;
                string text = notification.AppInfo.DisplayInfo.DisplayName + "。" + body;
                result.Add(text.Length > 300 ? text[..300] : text);
            }
            return result;
        }
        finally { _notificationGate.Release(); }
    }

    private static string? ReadDefaultContainerId()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)CoreAudioNative.CreateEnumeratorObject();
            Check(enumerator.GetDefaultAudioEndpoint(0, 1, out device));
            return PropertyText(device, new PropertyKey(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2));
        }
        finally { Release(device); Release(enumerator); }
    }

    public async Task<string> SpeakAsync(string text)
    {
        if (_disposed) return "朗读失败：服务已关闭。";
        if (string.IsNullOrWhiteSpace(text)) return "朗读失败：没有可朗读的文字。";
        if (text.Length > 500) return "朗读失败：单次朗读请控制在 500 字以内。";
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return "朗读失败：界面播放服务不可用。";
        string? path = null;
        MediaPlayer? player = null;
        CancellationTokenSource? speechCancellation = null;
        bool entered = false;
        long generation;
        lock (_speechStateGate) generation = _speechGeneration;
        try
        {
            await _speechGate.WaitAsync(_lifetime.Token);
            entered = true;
            ThrowIfUnavailable();
            speechCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            lock (_speechStateGate)
            {
                if (generation != _speechGeneration) return "朗读已取消。";
                _currentSpeech = speechCancellation;
            }
            CancellationToken speechToken = speechCancellation.Token;
            using var synth = new SpeechSynthesizer();
            var options = GetSpeechOptions();
            var voice = SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Id == options.VoiceId)
                ?? SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase));
            if (voice is not null) synth.Voice = voice;
            synth.Options.SpeakingRate = options.SpeakingRate;
            synth.Options.AudioVolume = options.Volume;
            using var stream = await synth.SynthesizeTextToStreamAsync(text).AsTask(speechToken);
            speechToken.ThrowIfCancellationRequested();
            if (stream.Size > 16 * 1024 * 1024) return "朗读失败：生成的音频过大。";
            using var reader = new DataReader(stream.GetInputStreamAt(0));
            uint size = checked((uint)stream.Size);
            uint loaded = await reader.LoadAsync(size).AsTask(speechToken);
            speechToken.ThrowIfCancellationRequested();
            if (loaded != size) return "朗读失败：音频未完整生成。";
            byte[] data = new byte[size];
            reader.ReadBytes(data);
            path = Path.Combine(Path.GetTempPath(), "PodBridge-speech-" + Guid.NewGuid().ToString("N") + ".wav");
            await File.WriteAllBytesAsync(path, data, speechToken);
            speechToken.ThrowIfCancellationRequested();
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool finished = false;
            void Finish(string result)
            {
                if (finished) return;
                finished = true;
                try { player?.Close(); }
                catch { }
                finally { completion.TrySetResult(result); }
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(speechToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            using var registration = timeout.Token.Register(() =>
            {
                try
                {
                    if (!dispatcher.HasShutdownStarted)
                        dispatcher.BeginInvoke(new Action(() => Finish("朗读已停止：操作取消、服务关闭或播放超时。")));
                    else completion.TrySetResult("朗读已停止：界面已关闭。");
                }
                catch (InvalidOperationException) { completion.TrySetResult("朗读已停止：界面已关闭。"); }
            });
            await dispatcher.InvokeAsync(() =>
            {
                if (timeout.IsCancellationRequested) { Finish("朗读已取消。"); return; }
                player = new MediaPlayer();
                player.MediaEnded += (_, _) => Finish("朗读完成。");
                player.MediaFailed += (_, e) => Finish("朗读失败：" + e.ErrorException.Message);
                player.Open(new Uri(path));
                player.Play();
            });
            return await completion.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) { return "朗读已取消。"; }
        catch (Exception ex) { return "朗读失败：" + ex.Message; }
        finally
        {
            if (player is not null && !dispatcher.HasShutdownStarted)
            {
                try { await dispatcher.InvokeAsync(() => player.Close()); } catch { }
            }
            if (path is not null) { try { File.Delete(path); } catch (IOException) { /* Locked by a closing media engine; Windows temp cleanup can remove it later. */ } }
            lock (_speechStateGate)
            {
                if (ReferenceEquals(_currentSpeech, speechCancellation)) _currentSpeech = null;
                speechCancellation?.Dispose();
            }
            if (entered) _speechGate.Release();
        }
    }

    public void CancelSpeech()
    {
        lock (_speechStateGate)
        {
            _speechGeneration++;
            _currentSpeech?.Cancel();
        }
    }

    /// <summary>Stops only the current utterance; CancelSpeech also discards queued calls.</summary>
    public void SkipCurrentSpeech()
    {
        lock (_speechStateGate) _currentSpeech?.Cancel();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _audioQueue.CompleteAdding();
        // Do not block the UI dispatcher while speech completion is queued on it.
    }

    private static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
    private static void Release(object? value) { if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }

    private static string? DefaultId(IMMDeviceEnumerator enumerator, int role)
    {
        IMMDevice? device = null;
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(0, role, out device) < 0) return null;
            Check(device.GetId(out string id));
            return id;
        }
        finally { Release(device); }
    }

    private static bool IsActiveRender(IMMDeviceEnumerator enumerator, string id)
    {
        IMMDeviceCollection? collection = null;
        try
        {
            Check(enumerator.EnumAudioEndpoints(0, 1, out collection));
            Check(collection.GetCount(out uint count));
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                try { Check(collection.Item(i, out device)); Check(device.GetId(out string current)); if (string.Equals(id, current, StringComparison.OrdinalIgnoreCase)) return true; }
                finally { Release(device); }
            }
            return false;
        }
        finally { Release(collection); }
    }

    private static string? PropertyText(IMMDevice device, PropertyKey key)
    {
        IPropertyStore? store = null;
        PropVariant value = default;
        try
        {
            Check(device.OpenPropertyStore(0, out store));
            Check(store.GetValue(ref key, out value));
            if (value.Type == 31 && value.Pointer != IntPtr.Zero) return Marshal.PtrToStringUni(value.Pointer);
            if (value.Type == 72 && value.Pointer != IntPtr.Zero) return Marshal.PtrToStructure<Guid>(value.Pointer).ToString("B");
            return null;
        }
        finally { PropVariantClear(ref value); Release(store); }
    }

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant variant);

    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey
    {
        public Guid Format;
        public uint Id;
        public PropertyKey(Guid format, uint id) { Format = format; Id = id; }
    }
    [StructLayout(LayoutKind.Explicit, Size = 24)] private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [ComImport, Guid("a95664d2-9614-4f35-a746-de8db63617e6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr callback);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr callback);
    }
    [ComImport, Guid("0bd7a1be-7a1a-44db-8397-cc5392387b5e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }
    [ComImport, Guid("d666063f-1587-4e43-81f1-b948e807363f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint context, IntPtr activation, out IntPtr instance);
        [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }
    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    // Undocumented Windows COM policy interface: best effort, never claimed stable across Windows versions.
    // Slots must retain their native order. Only SetDefaultEndpoint is invoked; communications role is untouched.
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")] private class PolicyConfigClient { }
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, int isDefault, out IntPtr format);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, int isDefault, out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string id, ref long period);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string id, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string id, ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
    }
}
