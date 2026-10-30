using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace PodBridge;

public partial class App : System.Windows.Application
{
    private Mutex? _instance;
    private bool _ownsInstance;
    private EventWaitHandle? _showRequest;
    private RegisteredWaitHandle? _showWait;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += HandleUiError;
        try
        {
            if (e.Args.Contains("--data-status"))
            {
                var settings = new SettingsStore().Load();
                ulong? expected = settings.SelectedDeviceId is { Length: >= 17 } id
                    && Services.ProximityKeyStore.TryParseAddress(id[^17..], out ulong target) ? target : null;
                var vault = new Services.ProximityKeyStore();
                bool readable = vault.TryLoad(expected, out var profile, out _);
                profile?.Dispose();
                string config = Path.Combine(SettingsStore.DataDirectory, "settings.json");
                await WriteCliResultAsync(RequiredArgument(e.Args, "--out"), new
                {
                    version = typeof(App).Assembly.GetName().Version!.ToString(3),
                    dataDirectory = SettingsStore.DataDirectory,
                    vaultReadable = readable, selectedTargetPresent = expected.HasValue,
                    settingsSha256 = File.Exists(config) ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(config))) : null,
                    hardwareActions = false
                });
                Shutdown(); return;
            }
            if (e.Args.Contains("--verify-package"))
            {
                string output = Path.GetFullPath(RequiredArgument(e.Args, "--out"));
                if (File.Exists(output)) throw new ArgumentException("结果文件必须使用新的独立路径。");
                var assets = new List<object>();
                foreach (string name in new[] { "GUIDE.md", "Assets/AirPods2/intro.mp4", "Assets/AirPods2/loop.mp4", "Assets/AirPods2/poster.png", "Assets/AirPods2/SOURCE.json" })
                {
                    string path = Services.BundledContent.PathFor(name);
                    assets.Add(new { name, path, bytes = new FileInfo(path).Length,
                        sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(path))) });
                }
                await WriteCliResultAsync(output, new { success = true, processPath = Environment.ProcessPath,
                    baseDirectory = AppContext.BaseDirectory, assets, hardwareActions = false });
                Shutdown(); return;
            }
            if (e.Args.Contains("--record-aap-mic-check") || e.Args.Contains("--record-aap-tap-check"))
            {
                bool mic = e.Args.Contains("--record-aap-mic-check");
                string source = Path.GetFullPath(RequiredArgument(e.Args, "--source-result"));
                string output = Path.GetFullPath(RequiredArgument(e.Args, "--out"));
                if (File.Exists(output) || output.Equals(source, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("结果文件必须使用新的独立路径。");
                var job = Services.AapJobHistory.ReadCompletedJob(source);
                if (mic)
                    await WriteCliResultAsync(output, Services.MicrophoneUserVerification.Record(job, RequiredArgument(e.Args, "--record-aap-mic-check")));
                else
                    await WriteCliResultAsync(output, Services.TapUserVerification.Record(job, job.TapLeft ?? "", job.TapRight ?? "", job.FirstTapIsRight ?? true));
                Shutdown(); return;
            }
            if (e.Args.Contains("--review-aap-result"))
            {
                string source = RequiredArgument(e.Args, "--review-aap-result");
                string output = Path.GetFullPath(RequiredArgument(e.Args, "--out"));
                if (File.Exists(output) || output.Equals(Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("结果文件必须使用新的独立路径。");
                var saved = Services.AapJobHistory.AcceptCompletedJob(source);
                await WriteCliResultAsync(output, new { success = true, transportRecovered = true,
                    configurationConfirmed = saved.ConfigurationConfirmed, writeSent = saved.WriteSent });
                Shutdown(); return;
            }
            if (e.Args.Contains("--query-radio"))
            {
                string output = Path.GetFullPath(RequiredArgument(e.Args, "--out"));
                var result = await Services.BluetoothRadioControl.QueryAsync();
                await WriteCliResultAsync(output, result);
                Shutdown(result.Success ? 0 : 1); return;
            }
            if (e.Args.Contains("--query-handsfree"))
            {
                string output = Path.GetFullPath(RequiredArgument(e.Args, "--out"));
                using var profiles = new Services.BluetoothConnectionService();
                var result = await profiles.QueryAsync(Services.TransientAapRunner.ReviewedDeviceAddress, Services.BluetoothAudioService.HandsFree);
                await WriteCliResultAsync(output, result);
                Shutdown(result.Outcome == Services.BluetoothServiceOutcome.Observed ? 0 : 1); return;
            }
            if (e.Args.Contains("--prepare-aap-audio"))
            {
                if (e.Args.Contains("--probe") || e.Args.Contains("--qa") || e.Args.Contains("--import-keys")) throw new ArgumentException("CLI 模式不能混用。");
                string preparationPath = Path.GetFullPath(RequiredArgument(e.Args, "--out"));
                if (File.Exists(preparationPath)) throw new ArgumentException("结果文件已存在。");
                Directory.CreateDirectory(Path.GetDirectoryName(preparationPath)!);
                var result = await Services.AapAudioPreparation.PrepareAsync();
                await WriteCliResultAsync(preparationPath, result);
                Shutdown(result.Success ? 0 : 1); return;
            }
            if (e.Args.Contains("--configure-experience"))
            {
                var store = new SettingsStore();
                var settings = store.Load();
                Directory.CreateDirectory(SettingsStore.DataDirectory);
                string original = Path.Combine(SettingsStore.DataDirectory, "settings.json");
                string backup = Path.Combine(SettingsStore.DataDirectory, "settings-before-experience.json");
                if (File.Exists(original) && !File.Exists(backup)) File.Copy(original, backup);
                settings.ShowPopup = true; settings.AutoConnectOnRemoval = true; settings.StartMinimized = true;
                store.Save(settings); Services.StartupRegistration.SetEnabled(true);
                await WriteCliResultAsync(OptionalArgument(e.Args, "--out") ?? Path.Combine(AppContext.BaseDirectory, "experience-setup.json"),
                    new { success = true, autoConnectOnRemoval = true, showPopup = true, startMinimized = true,
                        startWithWindows = Services.StartupRegistration.IsEnabled(), protection = "Existing current-user DPAPI keys retained" });
                Shutdown(); return;
            }
            if (e.Args.Contains("--import-keys"))
            {
                if (e.Args.Contains("--probe") || e.Args.Contains("--qa")) throw new ArgumentException("CLI 模式不能混用。");
                string importPath = RequiredArgument(e.Args, "--import-keys");
                string resultPath = OptionalArgument(e.Args, "--out") ?? Path.Combine(AppContext.BaseDirectory, "key-import-result.json");
                await new Services.ProximityKeyStore().ImportAsync(importPath);
                await WriteCliResultAsync(resultPath, new { success = true, keysStored = true,
                    protection = "Windows DPAPI CurrentUser", hardwareActions = false,
                    limits = "只保存声明目标的密钥；不会扫描或连接，使用时另行核对当前配对设备和IRK。" });
                Shutdown(); return;
            }
            if (e.Args.Contains("--probe"))
            {
                string path = OptionalArgument(e.Args, "--out") ?? Path.Combine(AppContext.BaseDirectory, "probe.json");
                string? keysPath = OptionalArgument(e.Args, "--keys");
                await DiagnosticsRunner.RunAsync(path, 7, keysPath);
                Shutdown(); return;
            }
            if (e.Args.Contains("--keys")) throw new ArgumentException("--keys 仅能与 --probe 一起使用。");
            bool qa = e.Args.Contains("--qa");
            if (!qa)
            {
                _instance = new Mutex(true, "Local\\PodBridge.UI.v1", out _ownsInstance);
                if (!_ownsInstance)
                {
                    if (e.Args.Contains("--startup")) { Shutdown(); return; }
                    try { using var signal = EventWaitHandle.OpenExisting("Local\\PodBridge.Show.v1"); signal.Set(); }
                    catch (WaitHandleCannotBeOpenedException) { MessageBox.Show("PodBridge 已在运行。请双击通知区域中的耳机图标。", "PodBridge", MessageBoxButton.OK, MessageBoxImage.Information); }
                    Shutdown(); return;
                }
                _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\PodBridge.Show.v1");
                _showWait = ThreadPool.RegisterWaitForSingleObject(_showRequest, (_, _) => Dispatcher.BeginInvoke(new Action(() =>
                { if (MainWindow is { } open) { open.Show(); open.WindowState = WindowState.Normal; open.Activate(); } })), null, Timeout.Infinite, false);
            }
            try { if (!qa && Services.StartupRegistration.IsEnabled()) Services.StartupRegistration.SetEnabled(true); }
            catch (Exception error) { System.Diagnostics.Trace.WriteLine("Startup entry migration: " + error.GetType().Name); }
            var window = new MainWindow(qa, qa && e.Args.Contains("--qa-exit"), e.Args.Contains("--developer"), e.Args.Contains("--startup"));
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            if (e.Args.Contains("--data-status") || e.Args.Contains("--verify-package") || e.Args.Contains("--record-aap-mic-check") || e.Args.Contains("--record-aap-tap-check") || e.Args.Contains("--query-radio") || e.Args.Contains("--query-handsfree") || e.Args.Contains("--review-aap-result") || e.Args.Contains("--prepare-aap-audio") || e.Args.Contains("--configure-experience") || e.Args.Contains("--import-keys") || e.Args.Contains("--probe") || e.Args.Contains("--keys"))
            {
                try
                {
                    string path = OptionalArgument(e.Args, "--out") ?? Path.Combine(AppContext.BaseDirectory, "cli-result.json");
                    if (!File.Exists(Path.GetFullPath(path)))
                        await WriteCliResultAsync(path, new { success = false, error = "CLI 操作失败；请检查参数、文件格式、文件权限与目标设备。", kind = ex.GetType().Name });
                }
                catch (Exception) { }
                Shutdown(1); return;
            }
            MessageBox.Show("启动失败：" + ex.Message, "PodBridge", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
    private static string? OptionalArgument(string[] arguments, string option)
    {
        int index = Array.IndexOf(arguments, option);
        if (index < 0) return null;
        if (arguments.Count(value => value == option) != 1 || index + 1 >= arguments.Length
            || string.IsNullOrWhiteSpace(arguments[index + 1]) || arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException("CLI 参数无效。");
        return arguments[index + 1];
    }
    private static string RequiredArgument(string[] arguments, string option) => OptionalArgument(arguments, option)
        ?? throw new ArgumentException("缺少 CLI 参数。");
    private static async Task WriteCliResultAsync(string path, object result)
    {
        string fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllTextAsync(fullPath, System.Text.Json.JsonSerializer.Serialize(result,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }
    private void HandleUiError(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        MessageBox.Show("操作未完成：" + e.Exception.Message, "PodBridge", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsInstance) _instance?.ReleaseMutex();
        _instance?.Dispose();
        _showWait?.Unregister(null); _showRequest?.Dispose();
        base.OnExit(e);
    }
}
