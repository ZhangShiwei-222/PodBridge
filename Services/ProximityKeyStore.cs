using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PodBridge.Services;

/// <summary>One explicitly targeted key profile. ToString and JSON never expose key material.</summary>
public sealed class ProximityKeyProfile : IDisposable
{
    private readonly object _gate = new();
    private readonly byte[] _identityKey;
    private readonly byte[] _encryptionKey;
    private bool _disposed;
    public ulong DeviceAddress { get; }
    public ulong AdapterAddress { get; }
    public string Source { get; }
    public DateTimeOffset ReceivedAt { get; }
    [JsonIgnore] public ReadOnlySpan<byte> IdentityKey => _identityKey;
    [JsonIgnore] public ReadOnlySpan<byte> EncryptionKey => _encryptionKey;

    internal ProximityKeyProfile(ulong deviceAddress, ulong adapterAddress, byte[] identityKey,
        byte[] encryptionKey, string source, DateTimeOffset receivedAt)
    {
        DeviceAddress = deviceAddress; AdapterAddress = adapterAddress;
        _identityKey = identityKey; _encryptionKey = encryptionKey;
        Source = source; ReceivedAt = receivedAt;
    }
    public ProximityKeyProfile Clone()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new ProximityKeyProfile(DeviceAddress, AdapterAddress, (byte[])_identityKey.Clone(),
                (byte[])_encryptionKey.Clone(), Source, ReceivedAt);
        }
    }
    public override string ToString() => "ProximityKeyProfile (private key material omitted)";
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            CryptographicOperations.ZeroMemory(_identityKey);
            CryptographicOperations.ZeroMemory(_encryptionKey);
        }
    }
}

/// <summary>
/// Current-user DPAPI storage for one target's AAP-derived proximity keys. The JSON source label
/// is descriptive, not proof of authenticated extraction. Runtime matching additionally requires
/// the exact paired classic device, an IRK-resolved advertisement, and coarse-battery agreement.
/// Importing keys does not scan, pair, connect, install drivers, or change system policy.
/// </summary>
public sealed class ProximityKeyStore
{
    public const int MaximumJsonBytes = 8192;
    private const int MaximumVaultBytes = 32768;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("PodBridge proximity keys v1");
    private static readonly HashSet<string> AllowedProperties = new(StringComparer.Ordinal)
        { "version", "deviceAddress", "adapterAddress", "identityKey", "encryptionKey", "source", "receivedAt" };
    public string StorePath { get; }
    public ProximityKeyStore(string? storePath = null) => StorePath = Path.GetFullPath(storePath
        ?? Path.Combine(SettingsStore.DataDirectory, "proximity-keys.bin"));

    public static bool TryParse(ReadOnlySpan<byte> json, ulong? expectedDeviceAddress,
        out ProximityKeyProfile? profile, out string error)
    {
        profile = null; error = "密钥 JSON 无效；未加载任何密钥。";
        if (json.Length is < 1 or > MaximumJsonBytes) { error = "密钥 JSON 必须为 1–8192 字节。"; return false; }
        byte[] copy = json.ToArray(); byte[]? identity = null, encryption = null;
        try
        {
            using var document = JsonDocument.Parse(copy, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
                if (!AllowedProperties.Contains(property.Name) || !found.Add(property.Name)) return false;
            if (found.Count != AllowedProperties.Count || !root.GetProperty("version").TryGetInt32(out int version) || version != 1)
                return false;
            if (!ReadString(root, "deviceAddress", out string? deviceText)
                || !ReadString(root, "adapterAddress", out string? adapterText)
                || !TryParseAddress(deviceText, out ulong device) || !TryParseAddress(adapterText, out ulong adapter)) return false;
            if (expectedDeviceAddress is { } expected && expected != device)
            { error = "密钥目标与所选配对耳机的经典蓝牙地址不匹配。"; return false; }
            if (!ReadString(root, "source", out string? source) || source != "authenticated-aap")
            { error = "密钥文件来源标识不受支持；需要 authenticated-aap 提取格式。"; return false; }
            if (!ReadString(root, "receivedAt", out string? timeText)
                || !DateTimeOffset.TryParse(timeText, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var receivedAt)
                || receivedAt.Year < 2000 || receivedAt > DateTimeOffset.UtcNow.AddMinutes(5)) return false;
            if (!ReadString(root, "identityKey", out string? identityText)
                || !ReadString(root, "encryptionKey", out string? encryptionText)
                || !TryKey(identityText, out identity) || !TryKey(encryptionText, out encryption))
            { error = "两种密钥均须为非全零的 16 字节十六进制值。"; return false; }
            profile = new ProximityKeyProfile(device, adapter, identity!, encryption!, source!, receivedAt);
            identity = encryption = null; error = ""; return true;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
            if (identity is not null) CryptographicOperations.ZeroMemory(identity);
            if (encryption is not null) CryptographicOperations.ZeroMemory(encryption);
        }
    }

    public static async Task<ProximityKeyProfile> ReadJsonFileAsync(string path, ulong? expectedDeviceAddress = null,
        CancellationToken cancellationToken = default)
    {
        byte[] bytes = new byte[MaximumJsonBytes + 1]; int used = 0;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            while (used < bytes.Length)
            {
                int read = await file.ReadAsync(bytes.AsMemory(used), cancellationToken);
                if (read == 0) break;
                used += read;
            }
            if (!TryParse(bytes.AsSpan(0, used), expectedDeviceAddress, out var profile, out string error) || profile is null)
                throw new InvalidDataException(error);
            return profile;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public async Task ImportAsync(string jsonPath, ulong? expectedDeviceAddress = null, CancellationToken cancellationToken = default)
    {
        using var profile = await ReadJsonFileAsync(jsonPath, expectedDeviceAddress, cancellationToken);
        // Keep the existing vault for compatibility. Newly imported devices get
        // independent current-user vaults, always validated against the selected address.
        if (Path.GetFileName(StorePath) == "proximity-keys.bin")
            new ProximityKeyStore(DevicePath(profile.DeviceAddress)).Save(profile);
        else Save(profile);
    }

    public void Save(ProximityKeyProfile profile)
    {
        using var owned = profile.Clone();
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, deviceAddress = FormatAddress(owned.DeviceAddress), adapterAddress = FormatAddress(owned.AdapterAddress),
            identityKey = Convert.ToHexString(owned.IdentityKey), encryptionKey = Convert.ToHexString(owned.EncryptionKey),
            source = owned.Source, receivedAt = owned.ReceivedAt
        });
        byte[]? encrypted = null;
        string temporary = StorePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            File.WriteAllBytes(temporary, encrypted);
            File.Move(temporary, StorePath, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private string DevicePath(ulong address) => Path.Combine(Path.GetDirectoryName(StorePath)!, $"proximity-{address:X12}.bin");
    public bool TryLoad(ulong? expectedDeviceAddress, out ProximityKeyProfile? profile, out string error)
    {
        if (expectedDeviceAddress is ulong address && Path.GetFileName(StorePath) == "proximity-keys.bin"
            && File.Exists(DevicePath(address)))
            return new ProximityKeyStore(DevicePath(address)).TryLoad(address,out profile,out error);
        profile = null; error = "没有可用的本用户密钥。";
        byte[]? encrypted = null, plain = null;
        try
        {
            using var file = new FileStream(StorePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is < 1 or > MaximumVaultBytes) return false;
            encrypted = new byte[(int)file.Length]; file.ReadExactly(encrypted);
            plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            return TryParse(plain, expectedDeviceAddress, out profile, out error);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (CryptographicException) { error = "密钥存储无法由当前 Windows 用户解密，或文件已损坏。"; return false; }
        catch (IOException) { error = "无法读取本用户密钥存储。"; return false; }
        catch (UnauthorizedAccessException) { error = "当前用户无法访问密钥存储。"; return false; }
        finally
        {
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static string FormatAddress(ulong address) => string.Join(":", Enumerable.Range(0, 6)
        .Select(index => ((address >> ((5 - index) * 8)) & 0xFF).ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));
    public static bool TryParseAddress(string? text, out ulong address)
    {
        address = 0;
        if (text is null || text.Length != 17) return false;
        for (int index = 0; index < 6; index++)
        {
            if ((index != 0 && text[index * 3 - 1] != ':')
                || !byte.TryParse(text.AsSpan(index * 3, 2), System.Globalization.NumberStyles.AllowHexSpecifier,
                    System.Globalization.CultureInfo.InvariantCulture, out byte value)) return false;
            address = (address << 8) | value;
        }
        return address is > 0 and < 0xFFFFFFFFFFFFUL;
    }
    private static bool ReadString(JsonElement root, string name, out string? value)
    {
        value = null;
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String) return false;
        value = element.GetString(); return value is not null;
    }
    private static bool TryKey(string? text, out byte[]? key)
    {
        key = null;
        if (text is null || text.Length != 32) return false;
        try
        {
            key = Convert.FromHexString(text);
            if (key.All(value => value == 0)) { CryptographicOperations.ZeroMemory(key); key = null; return false; }
            return true;
        }
        catch (FormatException) { return false; }
    }
}
