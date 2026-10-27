using PodBridge.Protocol;

namespace PodBridge.Tests;

public static class DecoderCases
{
    public static void Run(Action<bool, string> check)
    {
        var at = new DateTimeOffset(2026, 10, 13, 0, 0, 0, TimeSpan.Zero);
        byte[] Packet() => new byte[] {
            0x07, 0x19, 0x01, 0x14, 0x20, 0x2a, 0x76, 0x08, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
        for (int length = 0; length < 27; length++)
            check(!AirPodsDecoder.TryDecode(new byte[length], 1, -60, at, out var invalid) && invalid is null,
                $"Reject short payload length {length}");
        check(!AirPodsDecoder.TryDecode(new byte[28], 1, -60, at, out _), "Reject oversized payload");
        var packet = Packet();
        packet[0] = 0x08;
        check(!AirPodsDecoder.TryDecode(packet, 1, -60, at, out _), "Reject other Continuity types");
        packet = Packet(); packet[1] = 0x18;
        check(!AirPodsDecoder.TryDecode(packet, 1, -60, at, out _), "Reject length header mismatch");
        packet = Packet();
        check(AirPodsDecoder.TryDecode(packet, 0x1234, -57, at, out var left) && left is not null &&
            left.ModelId == 0x2014 && left.LeftBattery == 60 && left.RightBattery == 70 &&
            left.CaseBattery == 80 && left.LeftInEar == true && left.RightInEar == true &&
            left.CaseOpen == null && left.AdvertisementAddress == 0x1234 && left.Rssi == -57 &&
            left.ReceivedAt == at, "Left broadcaster, model endianness and metadata");
        packet[5] = 0x02; packet[8] = 0x08;
        check(AirPodsDecoder.TryDecode(packet, 1, -60, at, out var right) && right is not null &&
            right.RightBattery == 60 && right.LeftBattery == 70 && right.RightInEar == true &&
            right.LeftInEar == false && right.CaseOpen == null, "Right broadcaster and closed lid");
        packet = Packet(); packet[5] = 0x24;
        check(AirPodsDecoder.TryDecode(packet, 1, -60, at, out var inCase) && inCase is
            { LeftInCase: true, RightInCase: true, CaseOpen: true }, "Both in case gives reliable open lid; no removal trigger");
        packet[8] = 8;
        check(AirPodsDecoder.TryDecode(packet, 1, -60, at, out inCase) && inCase?.CaseOpen == false,
            "In-case closed lid is reliable");
        packet[5] = 0x40;
        check(AirPodsDecoder.TryDecode(packet, 1, -60, at, out var oneOut) && oneOut is
            { LeftInCase: false, RightInCase: true }, "Right advertiser in case maps left removal");
        packet[5] = 0x10;
        check(AirPodsDecoder.TryDecode(packet, 1, -60, at, out var staleLid) && staleLid is
            { LeftInCase: true, RightInCase: false, CaseOpen: null }, "Out-of-case advertiser cannot drive lid popup");
        bool exhaustiveValid = true;
        packet = Packet(); packet[5] = 0x72;
        check(AirPodsDecoder.TryDecode(packet, 1, -60, at, out var casedLeft) && casedLeft is
            { LeftInCase: true, RightInCase: false, LeftInEar: false, RightInEar: true }, "左侧广播耳在盒内时入耳位反向映射到右耳");
        packet[5] = 0x52;
        check(AirPodsDecoder.TryDecode(packet, 1, -60, at, out var casedRight) && casedRight is
            { LeftInCase: false, RightInCase: true, LeftInEar: true, RightInEar: false }, "右侧广播耳在盒内时入耳位反向映射到左耳");
        int combinations = 0;
        // 256 battery-byte values × 256 case/charging-byte values × two broadcasters.
        for (int batteries = 0; batteries <= 255; batteries++)
        for (int caseAndCharge = 0; caseAndCharge <= 255; caseAndCharge++)
        for (int side = 0; side < 2; side++)
        {
            packet = Packet(); packet[5] = (byte)(0x0a | (side == 1 ? 0x20 : 0));
            packet[6] = (byte)batteries; packet[7] = (byte)caseAndCharge;
            bool ok = AirPodsDecoder.TryDecode(packet, 1, -60, at, out var reading);
            int? P(int nibble) => nibble < 11 ? nibble * 10 : null;
            bool cc = (caseAndCharge & 0x10) != 0, oc = (caseAndCharge & 0x20) != 0;
            exhaustiveValid &= ok && reading is not null &&
                reading.LeftBattery == P(side == 1 ? batteries & 15 : batteries >> 4) &&
                reading.RightBattery == P(side == 1 ? batteries >> 4 : batteries & 15) &&
                reading.CaseBattery == P(caseAndCharge & 15) &&
                reading.LeftCharging == (side == 1 ? cc : oc) &&
                reading.RightCharging == (side == 1 ? oc : cc) &&
                reading.CaseCharging == ((caseAndCharge & 0x40) != 0) &&
                reading.LeftInEar == !(side == 1 ? cc : oc) &&
                reading.RightInEar == !(side == 1 ? oc : cc);
            combinations++;
        }
        check(exhaustiveValid && combinations == 131072,
            "All 131072 battery/charging/side combinations preserve unknowns and suppress charging in-ear bits");
        packet = Packet(); packet[3] = 0xcd; packet[4] = 0xab;
        check(AirPodsDecoder.TryDecode(packet, 1, -60, at, out var unknown) &&
            unknown?.ModelName == "Apple 耳机（0xABCD）", "Unknown model retains ID without inventing support");
        var random = new Random(731);
        bool fuzzValid = true;
        for (int iteration = 0; iteration < 5000; iteration++)
        {
            var bytes = new byte[random.Next(0, 128)]; random.NextBytes(bytes);
            bool accepted = AirPodsDecoder.TryDecode(bytes, 1, -60, at, out var reading);
            fuzzValid &= accepted == (bytes.Length == 27 && bytes[0] == 7 && bytes[1] == 25);
            if (accepted && reading is not null)
                fuzzValid &= new[] { reading.LeftBattery, reading.RightBattery, reading.CaseBattery }
                    .All(value => value is null || (value >= 0 && value <= 100 && value % 10 == 0));
        }
        check(fuzzValid, "5000 deterministic fuzz inputs remain bounded");
    }
}
