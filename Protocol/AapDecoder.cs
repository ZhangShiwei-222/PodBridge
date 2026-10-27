namespace PodBridge.Protocol;

/// <summary>Raw AAP component identities. 02/04 are intentionally not assigned to left/right without calibration.</summary>
public sealed record AapBatterySnapshot(
    int? Component02, int? Component04, int? CaseBattery,
    byte? Status02, byte? Status04, byte? CaseStatus,
    DateTimeOffset ReceivedAt, string ContainerId, string Source);

public static class AapDecoder
{
    public static bool TryDecodeBattery(ReadOnlySpan<byte> packet, DateTimeOffset receivedAt,
        string containerId, out AapBatterySnapshot? snapshot)
    {
        snapshot = null;
        if (packet.Length < 12 || packet.Length > 22
            || !packet[..6].SequenceEqual(new byte[] { 4, 0, 4, 0, 4, 0 })) return false;
        int count = packet[6];
        if (count is < 1 or > 3 || packet.Length != 7 + count * 5) return false;
        if (!Guid.TryParse(containerId, out var container) || container == Guid.Empty) return false;
        int? component02 = null, component04 = null, caseBattery = null;
        byte? status02 = null, status04 = null, caseStatus = null;
        int seen = 0;
        for (int i = 0; i < count; i++)
        {
            var entry = packet.Slice(7 + i * 5, 5);
            int bit = entry[0] switch { 2 => 1, 4 => 2, 8 => 4, _ => 0 };
            if (bit == 0 || (seen & bit) != 0 || entry[1] != 1 || entry[4] != 1
                || entry[2] > 100 || entry[3] is not (0 or 1 or 2 or 4)) return false;
            seen |= bit;
            switch (entry[0])
            {
                case 2: component02 = entry[2]; status02 = entry[3]; break;
                case 4: component04 = entry[2]; status04 = entry[3]; break;
                case 8: caseBattery = entry[2]; caseStatus = entry[3]; break;
            }
        }
        snapshot = new AapBatterySnapshot(component02, component04, caseBattery,
            status02, status04, caseStatus, receivedAt, container.ToString("B"), "AAP · 原始整数电量");
        return true;
    }
}
