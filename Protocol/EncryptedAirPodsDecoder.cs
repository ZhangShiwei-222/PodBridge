using System.Security.Cryptography;

namespace PodBridge.Protocol;

/// <summary>
/// An experimental interpretation of the single encrypted block in a 27-byte pods advertisement.
/// Published battery-layout evidence currently covers AirPods Pro 3, not this user's AirPods 2.
/// Address resolution identifies an advertiser; it does not authenticate the encrypted payload.
/// </summary>
public sealed record EncryptedAirPodsBatteryReading(
    ushort ModelId, ulong AdvertisementAddress, short Rssi,
    int? LeftBattery, int? RightBattery, int? CaseBattery,
    bool LeftCharging, bool RightCharging, bool CaseCharging,
    DateTimeOffset ReceivedAt, bool IdentityResolved, bool CoarseBatteryAgreement)
{
    public string ModelName => AirPodsDecoder.ModelName(ModelId);
    public string Source => "BLE encrypted block · experimental 1% interpretation";
    public bool PayloadAuthenticated => false;
    public bool ModelCompatibilityValidated => false;
}

/// <summary>
/// Independent AES-128/ECB interpretation of public proximity-protocol facts. No keys are retained.
/// Offsets exclude the manufacturer company ID, exactly as WinRT ManufacturerData.Data does.
/// AES has no MAC here: a plausible decode (even with coarse-battery agreement) is not authentication.
/// Call TryDecodeIdentified for an IRK-resolved RPA; TryDecode alone must never identify a device.
/// </summary>
public static class EncryptedAirPodsDecoder
{
    public static bool TryDecode(ReadOnlySpan<byte> manufacturerData, ReadOnlySpan<byte> encryptionKey,
        ulong advertisementAddress, short rssi, DateTimeOffset receivedAt,
        out EncryptedAirPodsBatteryReading? reading) =>
        TryDecodeCore(manufacturerData, encryptionKey, advertisementAddress, rssi, receivedAt, false, out reading);

    public static bool TryDecodeIdentified(ReadOnlySpan<byte> manufacturerData, ReadOnlySpan<byte> encryptionKey,
        ReadOnlySpan<byte> identityResolvingKey, ulong advertisementAddress, short rssi, DateTimeOffset receivedAt,
        out EncryptedAirPodsBatteryReading? reading)
    {
        reading = null;
        if (!AddressMatchesIdentity(advertisementAddress, identityResolvingKey)) return false;
        return TryDecodeCore(manufacturerData, encryptionKey, advertisementAddress, rssi, receivedAt, true, out reading);
    }

    /// <summary>
    /// BLE ah() for a resolvable private address. The ulong uses Windows' BluetoothAddress numeric
    /// convention: 0x7081940DFBAA displays as 70:81:94:0D:FB:AA. The IRK is supplied in AAP key-file
    /// byte order (Bluetooth little-endian octet order), not the reversed conventional AES hex form.
    /// The public Core Specification vector is covered by tests. The 24-bit match is not a MAC.
    /// Random-static/public/non-resolvable addresses must not be treated as IRK-resolved identities.
    /// </summary>
    public static bool AddressMatchesIdentity(ulong advertisementAddress, ReadOnlySpan<byte> identityResolvingKey)
    {
        if (identityResolvingKey.Length != 16 || advertisementAddress > 0xFFFFFFFFFFFFUL
            || ((advertisementAddress >> 46) & 3) != 1) return false;
        uint random = (uint)(advertisementAddress >> 24);
        uint randomBits = random & 0x3FFFFF;
        if (randomBits == 0 || randomBits == 0x3FFFFF) return false;

        Span<byte> input = stackalloc byte[16]; input.Clear();
        Span<byte> encrypted = stackalloc byte[16];
        byte[] canonicalKey = new byte[16];
        for (int index = 0; index < 16; index++) canonicalKey[index] = identityResolvingKey[15 - index];
        input[13] = (byte)(random >> 16); input[14] = (byte)(random >> 8); input[15] = (byte)random;
        try
        {
            using Aes aes = Aes.Create(); aes.Key = canonicalKey;
            if (aes.EncryptEcb(input, encrypted, PaddingMode.None) != 16) return false;
            uint expectedHash = ((uint)encrypted[13] << 16) | ((uint)encrypted[14] << 8) | encrypted[15];
            return expectedHash == (advertisementAddress & 0xFFFFFFUL);
        }
        catch (CryptographicException) { return false; }
        finally
        {
            CryptographicOperations.ZeroMemory(canonicalKey);
            CryptographicOperations.ZeroMemory(input);
            CryptographicOperations.ZeroMemory(encrypted);
        }
    }

    private static bool TryDecodeCore(ReadOnlySpan<byte> data, ReadOnlySpan<byte> encryptionKey,
        ulong address, short rssi, DateTimeOffset at, bool identityResolved,
        out EncryptedAirPodsBatteryReading? reading)
    {
        reading = null;
        if (data.Length != 27 || data[0] != 0x07 || data[1] != 0x19 || encryptionKey.Length != 16
            || address > 0xFFFFFFFFFFFFUL) return false;
        ushort model = (ushort)(data[3] | (data[4] << 8));
        if (!KnownProximityModel(model)) return false;
        Span<byte> plaintext = stackalloc byte[16];
        byte[] keyCopy = encryptionKey.ToArray();
        try
        {
            using Aes aes = Aes.Create(); aes.Key = keyCopy;
            if (aes.DecryptEcb(data.Slice(11, 16), plaintext, PaddingMode.None) != 16) return false;
            if (!TryLevel(plaintext[1], out int? primary, out bool primaryCharging)
                || !TryLevel(plaintext[2], out int? other, out bool otherCharging)
                || !TryLevel(plaintext[3], out int? caseLevel, out bool caseCharging)) return false;
            bool leftPrimary = (data[5] & 0x20) != 0;
            bool coarseAgreement = Agrees(data[6] & 0x0F, primary)
                && Agrees(data[6] >> 4, other) && Agrees(data[7] & 0x0F, caseLevel);
            reading = new EncryptedAirPodsBatteryReading(model, address, rssi,
                leftPrimary ? primary : other, leftPrimary ? other : primary, caseLevel,
                leftPrimary ? primaryCharging : otherCharging,
                leftPrimary ? otherCharging : primaryCharging, caseCharging,
                at, identityResolved, coarseAgreement);
            return true;
        }
        catch (CryptographicException) { return false; }
        finally
        {
            CryptographicOperations.ZeroMemory(keyCopy);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static bool TryLevel(byte value, out int? level, out bool charging)
    {
        level = null; charging = false;
        if (value == 0xFF) return true;
        int percent = value & 0x7F;
        if (percent > 100) return false;
        level = percent; charging = (value & 0x80) != 0; return true;
    }

    // A diagnostic consistency observation, never an identity/authentication check. Some devices
    // may round differently or publish stale cleartext; disagreement is retained rather than hidden.
    private static bool Agrees(int nibble, int? level) => nibble <= 10
        ? level is { } percent && percent / 10 == nibble
        : level is null;

    private static bool KnownProximityModel(ushort model) => model is
        0x2002 or 0x200F or 0x2013 or 0x200E or 0x2014 or 0x2024 or 0x2019 or 0x201B
        or 0x2027 or 0x200A or 0x201F or 0x2012;
}
