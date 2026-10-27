using System.Security.Cryptography;
using PodBridge.Protocol;

namespace PodBridge.Tests;

public static class EncryptedBleCases
{
    public static void Run(Action<bool, string> check)
    {
        byte[] key = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
        byte[] irk = Convert.FromHexString("9B7D390AA610103405ADC857A33402EC");
        const ulong address = 0x7081940DFBAA;
        var at = new DateTimeOffset(2026, 9, 9, 17, 10, 0, TimeSpan.Zero);
        byte[] Prefix(bool left = true) => new byte[] { 7, 0x19, 1, 0x27, 0x20, left ? (byte)0x64 : (byte)0x44, 0x99, 0x36, 8, 0, 0 };
        byte[] Seal(string plaintext, bool left = true)
        {
            using Aes aes = Aes.Create(); aes.Key = key;
            byte[] cipher = aes.EncryptEcb(Convert.FromHexString(plaintext), PaddingMode.None);
            return Prefix(left).Concat(cipher).ToArray();
        }
        bool Decode(byte[] packet, out EncryptedAirPodsBatteryReading? reading) =>
            EncryptedAirPodsDecoder.TryDecode(packet, key, address, -57, at, out reading);

        // FIPS 197 Appendix C.1: known cipher and expected plaintext, independent of test sealing.
        byte[] fips = Prefix().Concat(Convert.FromHexString("69C4E0D86A7B0430D8CDB78070B4C55A")).ToArray();
        check(Decode(fips, out var fipsReading) && fipsReading?.LeftBattery == 17
            && fipsReading.RightBattery == 34 && fipsReading.CaseBattery == 51,
            "AES128 single-block decryption matches independent FIPS197 known-answer vector");

        // Published 2026-09 plaintext from stuffz/airpods, resealed under a PUBLIC fixture key.
        // The cleartext header is assembled. This is protocol-fixture coverage, not local hardware evidence.
        byte[] packet = Seal("00DEDDBD4C96FFAABBCC0010F62F2079");
        check(Decode(packet, out var parsed) && parsed?.LeftBattery == 94 && parsed.RightBattery == 93
            && parsed.CaseBattery == 61 && parsed.LeftCharging && parsed.RightCharging && parsed.CaseCharging,
            "Published encrypted-block layout yields 94/93/61 rather than coarse90/90/60");
        check(parsed?.IdentityResolved == false && !parsed.PayloadAuthenticated && !parsed.ModelCompatibilityValidated
            && parsed.ModelId == 0x2027 && parsed.ReceivedAt == at && parsed.AdvertisementAddress == address,
            "Unidentified decode retains model/time/address and never asserts authenticated hardware compatibility");
        check(parsed?.CoarseBatteryAgreement == true, "Separate diagnostic coarse-nibble agreement");

        byte[] swapped = Seal("00DDDEBD4C96FFAABBCC00106ABEC7E0", false);
        check(Decode(swapped, out var swap) && swap?.LeftBattery == 94 && swap.RightBattery == 93,
            "Primary broadcaster flag preserves physical left/right for the paired fixture");
        check(Decode(Seal("045E5DFF4C96FF00000001102E53BF13"), out var absent)
            && absent?.CaseBattery is null && absent?.CaseCharging == false,
            "Whole FF byte is absent, never127percent or charging");
        check(Decode(Seal("000064FF000000000000000000000000"), out var limits)
            && limits?.LeftBattery == 0 && limits.RightBattery == 100 && limits.CaseBattery is null,
            "Exact zero and100 percentages remain valid");
        check(Decode(Seal("0080E4FF000000000000000000000000"), out var chargingLimits)
            && chargingLimits?.LeftBattery == 0 && chargingLimits.LeftCharging
            && chargingLimits.RightBattery == 100 && chargingLimits.RightCharging,
            "Charging bit is independent of legitimate zero/100 battery");
        foreach (byte invalid in Enumerable.Range(101, 27).Select(n => (byte)n))
        {
            foreach (int component in new[] { 1, 2, 3 })
            {
                byte[] plain = Convert.FromHexString("005E5D3D4C96FF00000001102E53BF13");
                plain[component] = invalid;
                check(!Decode(Seal(Convert.ToHexString(plain)), out var rejected) && rejected is null,
                    "Invalid uncharged7bit percentage atomically rejected: " + component + "/" + invalid);
                if (invalid != 127) // FF is the intentional absent marker.
                {
                    plain[component] = (byte)(invalid | 0x80);
                    check(!Decode(Seal(Convert.ToHexString(plain)), out rejected) && rejected is null,
                        "Invalid charged7bit percentage atomically rejected: " + component + "/" + invalid);
                }
            }
        }

        check(EncryptedAirPodsDecoder.AddressMatchesIdentity(address, irk),
            "BLE Core ah() vector resolves Windows numeric address in AAP IRK byte order");
        check(!EncryptedAirPodsDecoder.AddressMatchesIdentity(address ^ 1, irk), "IRK rejects altered24bit address hash");
        check(!EncryptedAirPodsDecoder.AddressMatchesIdentity(0xF081940DFBAA, irk)
            && !EncryptedAirPodsDecoder.AddressMatchesIdentity(0x3081940DFBAA, irk)
            && !EncryptedAirPodsDecoder.AddressMatchesIdentity(0x1007081940DFBAA, irk),
            "IRK rejects static/nonresolvable and out-of48bit addresses");
        check(!EncryptedAirPodsDecoder.AddressMatchesIdentity(address, irk.Reverse().ToArray()),
            "Wrong IRK octet convention is not silently accepted");
        check(EncryptedAirPodsDecoder.TryDecodeIdentified(packet, key, irk, address, -57, at, out var identified)
            && identified?.IdentityResolved == true && !identified.PayloadAuthenticated,
            "IRK-resolved advertiser remains distinct from payload authentication");
        byte[] wrongIrk = new byte[16];
        check(!EncryptedAirPodsDecoder.TryDecodeIdentified(packet, key, wrongIrk, address, -57, at, out var foreign)
            && foreign is null, "Foreign advertiser cannot become identified merely because its payload parses");
        // This counterexample is intentional: a wrong key really can yield three valid-looking
        // percentages. Preserve that limit instead of claiming percentage checks authenticate AES.
        check(EncryptedAirPodsDecoder.TryDecode(packet, new byte[16], address, -57, at, out var wrongKey)
            && wrongKey is { IdentityResolved: false, PayloadAuthenticated: false, CoarseBatteryAgreement: false },
            "Known wrong-key counterexample stays unidentified/unauthenticated and disagrees with coarse data");
        for (int length = 0; length < 32; length++)
        {
            if (length == 27) continue;
            byte[] malformed = packet.Take(length).Concat(new byte[Math.Max(0, length - packet.Length)]).ToArray();
            check(!Decode(malformed, out _), "Exact27byte manufacturer shape required: " + length);
        }
        foreach (int length in new[] { 0, 1, 15, 17, 32 })
        {
            check(!EncryptedAirPodsDecoder.TryDecode(packet, new byte[length], address, -57, at, out _),
                "Missing/invalid AES key never publishes precision: " + length);
            check(!EncryptedAirPodsDecoder.AddressMatchesIdentity(address, new byte[length]),
                "Invalid IRK size rejected: " + length);
        }
        byte[] badHeader = (byte[])packet.Clone(); badHeader[1] = 0x11;
        check(!Decode(badHeader, out _), "Case19byte format cannot be misinterpreted as pods27byte format");
        byte[] unknownModel = (byte[])packet.Clone(); unknownModel[3] = unknownModel[4] = 0xFF;
        check(!Decode(unknownModel, out _), "Unrecognized model layout refused");
    }
}
