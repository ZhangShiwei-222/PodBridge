namespace PodBridge.Protocol;

/// <summary>
/// Independently implemented decoder for the public Apple Continuity proximity packet.
/// Offsets begin after the manufacturer company ID, at WinRT ManufacturerData.Data.
/// The encrypted tail is neither retained nor interpreted.
/// </summary>
public static class AirPodsDecoder
{
    public static bool TryDecode(ReadOnlySpan<byte> data, ulong address, short rssi,
        DateTimeOffset at, out AirPodsReading? reading)
    {
        reading = null;
        // This decoder deliberately accepts only the known, fixed 27-byte packet format.
        if (data.Length != 27 || data[0] != 0x07 || data[1] != 0x19)
            return false;

        ushort modelId = (ushort)(data[3] | (data[4] << 8));
        bool broadcastLeft = (data[5] & 0x20) != 0;
        bool bothInCase = (data[5] & 0x04) != 0;
        bool currentInCase = bothInCase || (data[5] & 0x40) != 0;
        bool otherInCase = bothInCase || (!currentInCase && (data[5] & 0x10) != 0);
        int? currentBattery = Percentage(data[6] & 0x0f);
        int? otherBattery = Percentage(data[6] >> 4);
        bool currentCharging = (data[7] & 0x10) != 0;
        bool otherCharging = (data[7] & 0x20) != 0;
        // Ear-state sides reverse again when the advertising pod is in the
        // case; battery/charging nibbles retain their primary-pod mapping.
        bool earSidesFlipped = !broadcastLeft ^ ((data[5] & 0x40) != 0);
        bool leftInEar = !bothInCase && !(broadcastLeft ? currentInCase : otherInCase)
            && !(broadcastLeft ? currentCharging : otherCharging)
            && (data[5] & (earSidesFlipped ? 0x08 : 0x02)) != 0;
        bool rightInEar = !bothInCase && !(broadcastLeft ? otherInCase : currentInCase)
            && !(broadcastLeft ? otherCharging : currentCharging)
            && (data[5] & (earSidesFlipped ? 0x02 : 0x08)) != 0;
        reading = new AirPodsReading(
            ModelName(modelId), modelId, address, rssi,
            broadcastLeft ? currentBattery : otherBattery,
            broadcastLeft ? otherBattery : currentBattery,
            Percentage(data[7] & 0x0f),
            broadcastLeft ? currentCharging : otherCharging,
            broadcastLeft ? otherCharging : currentCharging,
            (data[7] & 0x40) != 0,
            leftInEar, rightInEar,
            currentInCase || bothInCase ? (data[8] & 0x08) == 0 : null, at,
            LeftInCase: broadcastLeft ? currentInCase : otherInCase,
            RightInCase: broadcastLeft ? otherInCase : currentInCase, PublicStatus: data[5]);
        return true;
    }

    private static int? Percentage(int nibble) => nibble <= 10 ? nibble * 10 : null;

    public static string ModelName(ushort id) => id switch
    {
        0x2002 => "AirPods 1",
        0x200f => "AirPods 2",
        0x2013 => "AirPods 3",
        0x200e => "AirPods Pro",
        0x2014 => "AirPods Pro 2",
        0x2024 => "AirPods Pro 2 USB-C",
        0x2019 => "AirPods 4",
        0x201b => "AirPods 4 ANC",
        0x2027 => "AirPods Pro 3",
        0x200a => "AirPods Max",
        0x201f => "AirPods Max USB-C",
        0x2012 => "Beats Fit Pro",
        _ => $"Apple 耳机（0x{id:X4}）"
    };
}
