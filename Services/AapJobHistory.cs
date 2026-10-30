using System.IO;
using System.Text.Json;
using PodBridge.Protocol;

namespace PodBridge.Services;

public sealed record AapSavedConfiguration(ulong DeviceAddress, DateTimeOffset ObservedAt,
    string? RequestedMicrophone, bool WriteSent, bool ConfigurationConfirmed,
    AapConfigurationValues Values, string ResultPath, string? TapLeft = null, string? TapRight = null,
    bool? FirstTapIsRight = null, bool TapWriteSent = false, bool TapSlotsConfirmed = false);

/// <summary>Public configuration history only. Reading history never opens a
/// radio or changes settings; requested values remain distinct from reports.</summary>
public static class AapJobHistory
{
    private static string HistoryPath => Path.Combine(SettingsStore.DataDirectory, "aap-last-configuration.json");
    private static string TapHistoryPath => Path.Combine(SettingsStore.DataDirectory, "aap-last-tap-configuration.json");
    private static string MicrophoneHistoryPath => Path.Combine(SettingsStore.DataDirectory, "aap-last-mic-configuration.json");
    public static bool IsRecoveredJob(string json)
    {
        try { return IsRecoveredJobCore(json); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { return false; }
    }
    private static bool IsRecoveredJobCore(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object) return false;
        bool True(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        bool False(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.False;
        string? Text(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (Text("transactionKind") != "PodBridge-AAP-configuration" || Text("deviceAddress") != "9C:64:8B:93:C7:84"
            || Text("adapterAddress") != "34:7D:F6:15:13:0E" || Text("stage") is not ("complete" or "stopped-restored")
            || !True("driverRestored") || !True("originalDriverVerified") || !True("safeToResumeBluetooth")
            || !True("processClosed") || !True("metadataCertificateCleanupComplete") || !True("temporaryPackageCleanupComplete")
            || !True("secureBootUnchanged") || !True("noKeysExported") || !True("noPairingAttempted")
            || !False("recoveryRequired") || !False("rebootRequested") || !False("rebootPerformed")
            || !r.TryGetProperty("secureBootAfter", out var secure) || !secure.TryGetInt32(out int state) || state != 1)
            return false;
        if (!r.TryGetProperty("afterRestore", out var after) || after.ValueKind != JsonValueKind.Object) return false;
        return after.TryGetProperty("service", out var service) && service.GetString() == "BTHUSB"
            && after.TryGetProperty("inf", out var inf) && inf.GetString() == "oem111.inf"
            && after.TryGetProperty("problemCode", out var problem) && problem.TryGetInt32(out int code) && code == 0
            && after.TryGetProperty("lowerFilters", out var filters) && filters.ValueKind == JsonValueKind.Array
            && filters.GetArrayLength() == 1 && filters[0].GetString() == "ibtusb";
    }
    public static AapSavedConfiguration ReadCompletedJob(string path)
    {
        if (new FileInfo(path).Length > 262144) throw new InvalidDataException("AAP 结果文件过大。");
        string json = File.ReadAllText(path);
        if (!IsRecoveredJob(json)) throw new InvalidDataException("AAP 作业的蓝牙、清理或安全状态未通过核验。");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var result = AapConfigurationService.ParseResult(json);
        DateTimeOffset finished = root.GetProperty("finishedAt").GetDateTimeOffset();
        bool sent = root.TryGetProperty("protocol", out var protocol) && protocol.ValueKind == JsonValueKind.Object
            && protocol.TryGetProperty("writeSent", out var write) && write.ValueKind == JsonValueKind.True;
        var saved = new AapSavedConfiguration(TransientAapRunner.ReviewedDeviceAddress, finished,
            result.RequestedMicrophone, sent, result.ConfigurationConfirmed, result.Values, Path.GetFullPath(path),
            result.RequestedTapLeft, result.RequestedTapRight, result.FirstTapIsRight, result.TapWriteSent, result.TapSlotsConfirmed);
        return saved;
    }
    public static AapSavedConfiguration AcceptCompletedJob(string path)
    {
        var saved = ReadCompletedJob(path);
        Directory.CreateDirectory(SettingsStore.DataDirectory);
        // A later failure cannot be cleared by importing an older successful job.
        TransientAapRunner.ArchiveResolvedBlock(saved.ObservedAt, path);
        string temporary = HistoryPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(saved, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, HistoryPath, true);
        if (saved.TapWriteSent)
        {
            File.WriteAllText(TapHistoryPath + ".tmp", JsonSerializer.Serialize(saved, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(TapHistoryPath + ".tmp", TapHistoryPath, true);
        }
        if (saved.WriteSent && saved.RequestedMicrophone is "auto" or "left" or "right")
        {
            File.WriteAllText(MicrophoneHistoryPath + ".tmp", JsonSerializer.Serialize(saved, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(MicrophoneHistoryPath + ".tmp", MicrophoneHistoryPath, true);
        }
        return saved;
    }
    public static AapSavedConfiguration? Load(ulong target) => LoadFrom(HistoryPath, target);
    public static AapSavedConfiguration? LoadTap(ulong target) => LoadFrom(TapHistoryPath, target);
    public static AapSavedConfiguration? LoadMicrophone(ulong target) => LoadFrom(MicrophoneHistoryPath, target);
    private static AapSavedConfiguration? LoadFrom(string path, ulong target)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 32768) return null;
            var saved = JsonSerializer.Deserialize<AapSavedConfiguration>(File.ReadAllText(path));
            if (saved is not null) saved = saved with { ResultPath = UserDataLocation.ResolveHistoricalFile(saved.ResultPath) };
            return saved?.DeviceAddress == target ? saved : null;
        }
        catch (Exception) { return null; }
    }
}
