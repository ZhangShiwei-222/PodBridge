using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using PodBridge.Protocol;

namespace PodBridge.Services;

public sealed record TapPhysicalCheck(ulong DeviceAddress, string ResultPath, string ResultSha256,
    string LeftAction, string RightAction, bool FirstTapIsRight, DateTimeOffset CheckedAt,
    string Source = "explicit-user-physical-test");

/// <summary>Physical feedback is separate from device echoes and wire-slot order.
/// This record says what the user tested, not what the device currently reports.</summary>
public static class TapUserVerification
{
    private static string CurrentPath => Path.Combine(SettingsStore.DataDirectory, "aap-tap-physical-check.json");
    public static bool ValidAction(string? value) => AapConfiguration.TapAction(value).HasValue;
    public static bool Matches(AapSavedConfiguration? job, string left, string right, bool firstIsRight)
        => job is { TapWriteSent: true, FirstTapIsRight: not null } && ValidAction(left) && ValidAction(right)
        && job.TapLeft == left && job.TapRight == right && job.FirstTapIsRight == firstIsRight;
    public static TapPhysicalCheck Record(AapSavedConfiguration job, string left, string right, bool firstIsRight)
    {
        if (job.DeviceAddress != TransientAapRunner.ReviewedDeviceAddress || !Matches(job, left, right, firstIsRight) || DateTimeOffset.Now - job.ObservedAt > TimeSpan.FromHours(24)
            || job.ObservedAt > DateTimeOffset.Now.AddMinutes(1)) throw new InvalidDataException("需要先发送当前双击设置，再进行实测确认。");
        if (new FileInfo(job.ResultPath).Length > 262144) throw new InvalidDataException("配置结果过大。");
        byte[] bytes = File.ReadAllBytes(job.ResultPath);
        string json = System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        if (!AapJobHistory.IsRecoveredJob(json)) throw new InvalidDataException("原作业的蓝牙恢复尚未确认。");
        var original = AapConfigurationService.ParseResult(json);
        if (!original.TapWriteSent || original.RequestedTapLeft != left || original.RequestedTapRight != right || original.FirstTapIsRight != firstIsRight)
            throw new InvalidDataException("原始作业与当前目标设置不一致。");
        var check = new TapPhysicalCheck(job.DeviceAddress, job.ResultPath, Convert.ToHexString(SHA256.HashData(bytes)), left, right, firstIsRight, DateTimeOffset.Now);
        string text = JsonSerializer.Serialize(check, new JsonSerializerOptions { WriteIndented = true });
        string directory = Path.Combine(SettingsStore.DataDirectory, "aap-verifications"); Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json"), text);
        File.WriteAllText(CurrentPath + ".tmp", text); File.Move(CurrentPath + ".tmp", CurrentPath, true);
        return check;
    }
    public static TapPhysicalCheck? Load(ulong target, AapSavedConfiguration? job)
    {
        try
        {
            if (!File.Exists(CurrentPath) || new FileInfo(CurrentPath).Length > 32768) return null;
            var check = JsonSerializer.Deserialize<TapPhysicalCheck>(File.ReadAllText(CurrentPath));
            if (check is not null) check = check with { ResultPath = UserDataLocation.ResolveHistoricalFile(check.ResultPath) };
            return check?.DeviceAddress == target && check.Source == "explicit-user-physical-test" && job?.ResultPath == check.ResultPath
                && Matches(job, check.LeftAction, check.RightAction, check.FirstTapIsRight)
                && new FileInfo(job.ResultPath).Length <= 262144
                && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(job.ResultPath))) == check.ResultSha256 ? check : null;
        }
        catch (Exception) { return null; }
    }
}
