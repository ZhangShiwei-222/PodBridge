using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace PodBridge.Services;

public sealed record TransientAapRunResult(AapConfigurationResult Configuration, string ResultPath, bool SafeToResumeBluetooth);
public sealed class AapJobNotStartedException : IOException
{ public AapJobNotStartedException(string message) : base(message) { } }

/// <summary>Explicit one-shot jobs only. Never installs or requests elevation during discovery/startup.</summary>
public static class TransientAapRunner
{
    public const ulong ReviewedDeviceAddress = 0x9C648B93C784;
    private static readonly object ToolkitGate = new();
    private static DateTimeOffset _toolkitCheckedAt;
    private static string? _cachedToolkit;
    private static string BlockPath => Path.Combine(SettingsStore.DataDirectory, "aap-hardware-block.json");
    public static string? BlockReason()
    {
        if (!File.Exists(BlockPath)) return null;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(BlockPath));
            return json.RootElement.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
                ? reason.GetString() : "AAP 硬件操作暂时停用，等待本机恢复记录核验。";
        }
        catch (Exception) { return "AAP 恢复状态尚未核实，硬件操作保持停用。"; }
    }
    public static void BlockHardware(string reason, string? resultPath)
    {
        Directory.CreateDirectory(SettingsStore.DataDirectory);
        File.WriteAllText(BlockPath, JsonSerializer.Serialize(new { reason, resultPath, recordedAt = DateTimeOffset.Now,
            automaticRetry = false }, new JsonSerializerOptions { WriteIndented = true }));
    }
    internal static void ArchiveResolvedBlock(DateTimeOffset recoveredAt, string resultPath)
    {
        if (!File.Exists(BlockPath)) return;
        using var document = JsonDocument.Parse(File.ReadAllText(BlockPath));
        if (!document.RootElement.TryGetProperty("recordedAt", out var date) || !date.TryGetDateTimeOffset(out var failedAt)
            || recoveredAt <= failedAt) throw new InvalidDataException("旧的成功记录不能解除较新的 AAP 阻塞。");
        string archived = Path.Combine(SettingsStore.DataDirectory, "aap-hardware-block-resolved-" + Guid.NewGuid().ToString("N") + ".json");
        // Preserve the complete original failure; add a separate resolution receipt.
        File.Move(BlockPath, archived);
        File.WriteAllText(archived + ".resolution.json", JsonSerializer.Serialize(new { recoveredAt, resultPath,
            historicalFailureRetained = true, automaticRetry = false }));
    }
    public static string? FindToolkit(bool refresh = false)
    {
        lock (ToolkitGate)
        {
        if (!refresh && DateTimeOffset.UtcNow - _toolkitCheckedAt < TimeSpan.FromMinutes(1)) return _cachedToolkit;
        string[] roots = { Path.Combine(AppContext.BaseDirectory, "key-tools"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "key-tools")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "key-tools")) };
        string[] required = { "Invoke-AapConfiguration.ps1", "Swap-BluetoothTransport.ps1", "configure_aap.py",
            "extract_proximity_keys.py", ".venv/Scripts/python.exe", "private/pairing-link-key.json",
            "winusb-package/metadata-manifest.json", "winusb-package/PodBridgeKeyUsb.cer", "winusb-package/PodBridgeKeyUsb.inf", "winusb-package/podbridgekeyusb.cat" };
        _cachedToolkit = roots.FirstOrDefault(root => required.All(file => File.Exists(Path.Combine(root, file))));
        _toolkitCheckedAt = DateTimeOffset.UtcNow;
        return _cachedToolkit;
        }
    }
    public static Task<TransientAapRunResult> RunAsync(ulong target, string? microphone, Action<string>? progress = null)
        => RunJobAsync(target, microphone, null, null, true, progress);
    public static Task<TransientAapRunResult> RunTapAsync(ulong target, string left, string right, bool firstIsRight, Action<string>? progress = null)
        => RunJobAsync(target, null, left, right, firstIsRight, progress);
    private static async Task<TransientAapRunResult> RunJobAsync(ulong target, string? microphone,
        string? tapLeft, string? tapRight, bool firstIsRight, Action<string>? progress)
    {
        if (target != ReviewedDeviceAddress) throw new InvalidOperationException("临时配置工具只支持本机已审阅的这副 AirPods 2。");
        if (BlockReason() is { } blocked) throw new AapJobNotStartedException(blocked);
        if (microphone is not (null or "auto" or "left" or "right")) throw new ArgumentException("麦克风选项无效。");
        bool tap = tapLeft is not null || tapRight is not null;
        if (tap && (!TapUserVerification.ValidAction(tapLeft) || !TapUserVerification.ValidAction(tapRight) || microphone is not null)) throw new ArgumentException("双击选项无效。");
        string root = FindToolkit(refresh: true) ?? throw new AapJobNotStartedException("未找到完整的本机 AAP 配置工具与受保护配对记录。");
        string directory = Path.Combine(SettingsStore.DataDirectory, "aap-jobs"); Directory.CreateDirectory(directory);
        string resultPath = Path.Combine(directory, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N") + ".json");
        progress?.Invoke("正在暂停目标耳机的媒体并释放音频连接…");
        var preparation = await AapAudioPreparation.PrepareAsync();
        string preparationPath = resultPath + ".audio.json";
        await File.WriteAllTextAsync(preparationPath, JsonSerializer.Serialize(preparation, new JsonSerializerOptions { WriteIndented = true }));
        if (!preparation.Success) throw new AapJobNotStartedException("目标耳机音频未能正常释放，未接管蓝牙：" + preparation.Error);
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = root };
        foreach (string argument in new[] { "-NoProfile", "-File", Path.Combine(root, "Invoke-AapConfiguration.ps1"),
            "-Mode", tap ? "ApplyDoubleTap" : microphone is null ? "Read" : "ApplyMicrophone", "-Microphone", microphone ?? "auto",
            "-ConfirmBluetoothInterruption", "-ResultPath", resultPath, "-AudioPreparationPath", preparationPath }) start.ArgumentList.Add(argument);
        if (tap)
        {
            foreach (string argument in new[] { "-TapLeft", tapLeft!, "-TapRight", tapRight!, "-ConfirmTapCalibration" }) start.ArgumentList.Add(argument);
            if (!firstIsRight) start.ArgumentList.Add("-FirstTapIsLeft");
        }
        progress?.Invoke("等待 Windows 管理员确认；尚未获准时不改变蓝牙。");
        using var process = Process.Start(start) ?? throw new AapJobNotStartedException("未能启动临时 AAP 配置工具。");
        // Do not kill the elevated owner on UI cancellation/exit: its finally
        // block must restore the adapter. The helper owns all bounded children.
        string? lastStage = null;
        while (!process.HasExited)
        {
            if (File.Exists(resultPath))
            {
                try
                {
                    using var stream = new FileStream(resultPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    using var partial = JsonDocument.Parse(await reader.ReadToEndAsync());
                    string? stage = partial.RootElement.TryGetProperty("stage", out var value) ? value.GetString() : null;
                    if (stage != lastStage) { lastStage = stage; progress?.Invoke(StageText(stage)); }
                }
                catch (IOException) { }
                catch (JsonException) { }
            }
            await Task.Delay(500);
        }
        await process.WaitForExitAsync();
        if (!File.Exists(resultPath)) throw new IOException("配置工具未留下结果，不能确认蓝牙状态。请检查本机工具及系统事件。");
        string json = await File.ReadAllTextAsync(resultPath);
        var result = AapConfigurationService.ParseResult(json);
        using var document = JsonDocument.Parse(json);
        bool safe = result.DriverRestored || document.RootElement.TryGetProperty("safeToResumeBluetooth", out var resume) && resume.ValueKind == JsonValueKind.True;
        if (AapJobHistory.IsRecoveredJob(json)) AapJobHistory.AcceptCompletedJob(resultPath);
        return new(result, resultPath, safe);
    }
    private static string StageText(string? stage) => stage switch
    {
        "preflight" => "正在核对配对目标、原驱动与本地工具…",
        "temporarily-switching-radio" => "正在临时接管蓝牙；耳机音频会短暂中断…",
        "configuring-aap" => "正在读取耳机配置并核对设备回报…",
        "restoring-intel-radio" => "正在恢复 Windows 蓝牙驱动和音频…",
        "complete" => "作业完成，Windows 蓝牙已恢复。",
        "recovery-required" => "恢复未确认，请保留本机结果与恢复记录。",
        _ => stage ?? "正在等待工具状态…"
    };
}
