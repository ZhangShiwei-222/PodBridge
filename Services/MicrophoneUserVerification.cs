using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace PodBridge.Services;

public sealed record MicrophonePhysicalCheck(ulong DeviceAddress, string ResultPath, string ResultSha256,
    string Mode, DateTimeOffset CheckedAt, string Source = "explicit-user-iphone-settings");

/// <summary>An external observation, never a substituted AAP device acknowledgement.</summary>
public static class MicrophoneUserVerification
{
    private static string CurrentPath => Path.Combine(SettingsStore.DataDirectory, "aap-mic-physical-check.json");
    public static bool Matches(AapSavedConfiguration? job, string? mode)
        => job is { WriteSent: true } && mode is "auto" or "left" or "right" && job.RequestedMicrophone == mode;
    public static MicrophonePhysicalCheck Record(AapSavedConfiguration job, string mode)
    {
        if (job.DeviceAddress != TransientAapRunner.ReviewedDeviceAddress || !Matches(job, mode) || DateTimeOffset.Now - job.ObservedAt > TimeSpan.FromHours(24)
            || job.ObservedAt > DateTimeOffset.Now.AddMinutes(1)) throw new InvalidDataException("需要先发送当前麦克风设置，再在 iPhone 核对。");
        if (new FileInfo(job.ResultPath).Length > 262144) throw new InvalidDataException("配置结果过大。");
        byte[] bytes = File.ReadAllBytes(job.ResultPath);
        string json = System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        var original = AapConfigurationService.ParseResult(json);
        if (!AapJobHistory.IsRecoveredJob(json) || original.RequestedMicrophone != mode)
            throw new InvalidDataException("原作业或蓝牙恢复尚未核验。");
        using var doc = JsonDocument.Parse(json);
        var protocol = doc.RootElement.GetProperty("protocol");
        if (!protocol.TryGetProperty("microphoneWriteSent", out var sent) || sent.ValueKind != JsonValueKind.True
            || !protocol.TryGetProperty("writeSent", out var write) || write.ValueKind != JsonValueKind.True)
            throw new InvalidDataException("原作业没有发送麦克风设置。");
        var check = new MicrophonePhysicalCheck(job.DeviceAddress, job.ResultPath, Convert.ToHexString(SHA256.HashData(bytes)), mode, DateTimeOffset.Now);
        string text = JsonSerializer.Serialize(check, new JsonSerializerOptions { WriteIndented = true });
        string directory = Path.Combine(SettingsStore.DataDirectory, "aap-verifications"); Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json"), text);
        File.WriteAllText(CurrentPath + ".tmp", text); File.Move(CurrentPath + ".tmp", CurrentPath, true);
        return check;
    }
    public static MicrophonePhysicalCheck? Load(ulong target, AapSavedConfiguration? job)
    {
        try
        {
            if (!File.Exists(CurrentPath) || new FileInfo(CurrentPath).Length > 32768) return null;
            var check = JsonSerializer.Deserialize<MicrophonePhysicalCheck>(File.ReadAllText(CurrentPath));
            if (check is not null) check = check with { ResultPath = UserDataLocation.ResolveHistoricalFile(check.ResultPath) };
            return check?.DeviceAddress == target && check.Source == "explicit-user-iphone-settings" && job?.ResultPath == check.ResultPath
                && Matches(job, check.Mode) && new FileInfo(job.ResultPath).Length <= 262144
                && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(job.ResultPath))) == check.ResultSha256 ? check : null;
        }
        catch (Exception) { return null; }
    }
}
