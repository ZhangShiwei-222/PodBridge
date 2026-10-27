using System.IO;
using System.Text.Json;
using PodBridge.Protocol;

namespace PodBridge.Services;

public sealed record AapConfigurationValues(AapMicrophoneMode? Microphone, AapDoubleTapAction? BasicTap,
    AapDoubleTapAction? FirstTapSlot, AapDoubleTapAction? SecondTapSlot, bool? EarDetection);
public sealed record AapConfigurationResult(bool Success, bool DriverRestored, bool ConfigurationConfirmed,
    string Stage, AapConfigurationValues Values, string? Error, string? RequestedMicrophone,
    bool PersistenceAfterReconnectVerified = false, string? RequestedTapLeft = null, string? RequestedTapRight = null,
    bool? FirstTapIsRight = null, bool TapWriteSent = false, bool TapSlotsConfirmed = false);

/// <summary>Parses the one-shot tool's result. It neither opens a device nor starts a process.
/// An echoed setting is distinct from transport restoration and from persistence after reconnect.</summary>
public static class AapConfigurationService
{
    public static AapConfigurationResult ReadResult(string path) => ParseResult(File.ReadAllText(path));
    public static AapConfigurationResult ParseResult(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("AAP 事务结果格式无效。");
        bool Flag(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
        string? Text(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        byte? Slot(JsonElement after, string name, int index)
        {
            if (!after.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 4) return null;
            return value[index].ValueKind == JsonValueKind.Number && value[index].TryGetByte(out byte result) ? result : null;
        }
        AapMicrophoneMode? microphone = null;
        AapDoubleTapAction? basic = null, first = null, second = null;
        bool? ear = null;
        string? requested = null;
        bool reportedConfirmation = false;
        bool protocolSuccess = false;
        string? operation = null;
        string? tapLeft = null, tapRight = null;
        bool? firstIsRight = null;
        bool tapSent = false, tapReportConfirmed = false, sideMappingVerified = false;
        if (root.TryGetProperty("protocol", out var protocol) && protocol.ValueKind == JsonValueKind.Object)
        {
            operation = Text(protocol, "operation");
            protocolSuccess = Flag(protocol, "success") && operation is "read-only" or "set-microphone" or "set-double-tap";
            requested = Text(protocol, "microphone");
            reportedConfirmation = Flag(protocol, "confirmed");
            tapLeft = Text(protocol, "tapLeft"); tapRight = Text(protocol, "tapRight");
            if (protocol.TryGetProperty("firstTapIsRight", out var order) && order.ValueKind is JsonValueKind.True or JsonValueKind.False) firstIsRight = order.GetBoolean();
            tapSent = operation == "set-double-tap" && Flag(protocol, "doubleTapWriteSent") && Flag(protocol, "writeSent");
            tapReportConfirmed = Flag(protocol, "doubleTapSlotsConfirmed");
            sideMappingVerified = Flag(protocol, "doubleTapSideMappingVerified");
            if (protocol.TryGetProperty("after", out var after) && after.ValueKind == JsonValueKind.Object)
            {
                byte? mic = Slot(after, "microphone", 0);
                if (mic is <= 2 && Slot(after, "microphone", 1) == 0 && Slot(after, "microphone", 2) == 0 && Slot(after, "microphone", 3) == 0)
                    microphone = (AapMicrophoneMode)mic.Value;
                if (Slot(after, "basicDoubleTap", 0) is { } b) basic = AapConfiguration.TapAction(b);
                if (Slot(after, "doubleTapSlots", 2) == 0 && Slot(after, "doubleTapSlots", 3) == 0)
                {
                    if (Slot(after, "doubleTapSlots", 0) is { } f) first = AapConfiguration.TapAction(f);
                    if (Slot(after, "doubleTapSlots", 1) is { } s) second = AapConfiguration.TapAction(s);
                }
                ear = Slot(after, "earDetection", 0) switch { 1 => true, 2 => false, _ => null };
            }
        }
        string stage = Text(root, "stage") ?? "unknown";
        bool restored = Flag(root, "driverRestored"), success = Flag(root, "success") && restored && protocolSuccess && stage == "complete";
        bool requestedMatches = requested switch
        { "auto" => microphone == AapMicrophoneMode.Automatic, "left" => microphone == AapMicrophoneMode.Left, "right" => microphone == AapMicrophoneMode.Right, _ => false };
        bool confirmed = success && Flag(root, "configurationConfirmed") && reportedConfirmation && requestedMatches;
        if (operation == "set-microphone" && !confirmed) success = false;
        bool rawTapsConfirmed = success && tapSent && Flag(root, "configurationConfirmed") && reportedConfirmation && tapReportConfirmed
            && firstIsRight.HasValue && AapConfiguration.TapAction(tapLeft) is { } left && AapConfiguration.TapAction(tapRight) is { } right
            && first == (firstIsRight.Value ? right : left) && second == (firstIsRight.Value ? left : right);
        if (operation == "set-double-tap")
        {
            // Equal actions do not depend on the unknown side order. An echo of
            // unequal slots alone cannot confirm the intended left/right actions.
            confirmed = rawTapsConfirmed && (tapLeft == tapRight || sideMappingVerified);
            success = confirmed;
        }
        return new(success, restored, confirmed, stage,
            new(microphone, basic, first, second, ear), Text(root, "error") ?? Text(root, "restoreError"), requested,
            RequestedTapLeft: tapLeft, RequestedTapRight: tapRight, FirstTapIsRight: firstIsRight,
            TapWriteSent: tapSent, TapSlotsConfirmed: rawTapsConfirmed);
    }
}
