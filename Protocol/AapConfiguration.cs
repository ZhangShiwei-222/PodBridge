namespace PodBridge.Protocol;

public enum AapMicrophoneMode : byte { Automatic = 0, Right = 1, Left = 2 }
public enum AapDoubleTapAction : byte { Siri = 1, PlayPause = 2, NextTrack = 3, PreviousTrack = 4, Off = 127 }
public sealed record AapControlReport(byte ControlId, byte Value1, byte Value2, byte Value3, byte Value4);

/// <summary>Independent encoding of verified public AACP control facts.
/// Mic=0x01 (00 auto/01 right/02 left). Legacy tap reports 0x04/0x0C
/// are read-only here: assigning the two 0x0C slots to left/right is not verified.</summary>
public static class AapConfiguration
{
    public static AapDoubleTapAction? TapAction(string? value) => value switch
    { "siri" => AapDoubleTapAction.Siri, "play-pause" => AapDoubleTapAction.PlayPause, "next" => AapDoubleTapAction.NextTrack,
      "previous" => AapDoubleTapAction.PreviousTrack, "off" => AapDoubleTapAction.Off, _ => null };
    public static byte[] BuildDoubleTapSlots(AapDoubleTapAction first, AapDoubleTapAction second)
    {
        if (!Enum.IsDefined(first) || !Enum.IsDefined(second)) throw new ArgumentOutOfRangeException(nameof(first));
        // Experimental legacy two-slot encoding; this method does not assign sides.
        return new byte[] { 4, 0, 4, 0, 9, 0, 12, (byte)first, (byte)second, 0, 0 };
    }
    public static byte[] BuildMicrophoneMode(AapMicrophoneMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        return new byte[] { 4, 0, 4, 0, 9, 0, 1, (byte)mode, 0, 0, 0 };
    }
    public static bool TryParseControl(ReadOnlySpan<byte> packet, out AapControlReport? report)
    {
        report = null;
        if (packet.Length != 11 || !packet[..6].SequenceEqual(new byte[] { 4, 0, 4, 0, 9, 0 })) return false;
        byte id = packet[6];
        if (id is not (1 or 4 or 10 or 12)) return false;
        if (id == 1 && (packet[7] > 2 || packet[8] != 0 || packet[9] != 0 || packet[10] != 0)) return false;
        report = new(id, packet[7], packet[8], packet[9], packet[10]); return true;
    }
    public static AapMicrophoneMode? Microphone(AapControlReport? report)
        => report is { ControlId: 1, Value1: <= 2, Value2: 0, Value3: 0, Value4: 0 } ? (AapMicrophoneMode)report.Value1 : null;
    public static AapDoubleTapAction? TapAction(byte value)
        => Enum.IsDefined((AapDoubleTapAction)value) ? (AapDoubleTapAction)value : null;
}
