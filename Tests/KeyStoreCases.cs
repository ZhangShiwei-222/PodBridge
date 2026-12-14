using System.IO;
using System.Text;
using System.Text.Json;
using PodBridge.Services;

namespace PodBridge.Tests;

public static class KeyStoreCases
{
    public static void Run(Action<bool, string> check)
    {
        const ulong deviceAddress = 0x001122334455, adapterAddress = 0xAABBCCDD1020;
        const string identity = "9B7D390AA610103405ADC857A33402EC";
        const string encryption = "000102030405060708090A0B0C0D0E0F";
        string Json(string irk = identity, string key = encryption, string device = "00:11:22:33:44:55",
            string source = "authenticated-aap") => JsonSerializer.Serialize(new
            {
                version = 1, deviceAddress = device, adapterAddress = "AA:BB:CC:DD:10:20",
                identityKey = irk, encryptionKey = key, source,
                receivedAt = new DateTimeOffset(2026, 9, 9, 17, 10, 0, TimeSpan.Zero)
            });
        bool Parse(string value, ulong? expected, out ProximityKeyProfile? profile) =>
            ProximityKeyStore.TryParse(Encoding.UTF8.GetBytes(value), expected, out profile, out _);

        check(Parse(Json(), deviceAddress, out var parsed) && parsed is not null,
            "Private key JSON accepts the exact target and nonzero16byte key pair");
        using var valid = parsed!;
        check(valid.DeviceAddress == deviceAddress && valid.AdapterAddress == adapterAddress
            && valid.Source == "authenticated-aap" && valid.IdentityKey.SequenceEqual(Convert.FromHexString(identity))
            && valid.EncryptionKey.SequenceEqual(Convert.FromHexString(encryption)),
            "Key parser preserves AAP octet order, both classic addresses and source");
        check(!valid.ToString().Contains(identity, StringComparison.Ordinal)
            && !valid.ToString().Contains(encryption, StringComparison.Ordinal), "Key profile ToString cannot reveal keys");
        string safeJson = JsonSerializer.Serialize(valid);
        check(!safeJson.Contains(identity, StringComparison.Ordinal) && !safeJson.Contains(encryption, StringComparison.Ordinal)
            && !safeJson.Contains("IdentityKey", StringComparison.Ordinal), "Accidental profile JSON serialization omits key properties");
        check(!Parse(Json(), deviceAddress ^ 1, out var wrongTarget) && wrongTarget is null,
            "A key profile cannot load for a different paired classic address");
        foreach (string badKey in new[] { "", new string('0', 32), new string('F', 30), new string('A', 34), new string('Z', 32) })
        {
            check(!Parse(Json(irk: badKey), deviceAddress, out _), "Malformed/all-zero identity key rejected");
            check(!Parse(Json(key: badKey), deviceAddress, out _), "Malformed/all-zero encryption key rejected");
        }
        foreach (string address in new[] { "00:00:00:00:00:00", "FF:FF:FF:FF:FF:FF", "001122334455", "00-11-22-33-44-55", "GG:11:22:33:44:55" })
            check(!Parse(Json(device: address), null, out _), "Malformed/null/broadcast classic target rejected");
        check(!Parse(Json(source: "user-guessed-key"), null, out _), "Unexpected provenance tag rejected rather than presented as extracted");
        check(!Parse(Json().Replace("\"version\":1", "\"version\":2", StringComparison.Ordinal), null, out _), "Unknown key schema version rejected");
        check(!Parse(Json()[..^1] + ",\"version\":1}", null, out _), "Duplicate key fields rejected atomically");
        check(!Parse(Json()[..^1] + ",\"extra\":\"ignored-secret\"}", null, out _), "Unknown key fields rejected");
        check(!ProximityKeyStore.TryParse(new byte[ProximityKeyStore.MaximumJsonBytes + 1], null, out _, out _),
            "Over8192byte key files rejected before parsing");
        check(!Parse("{\"identityKey\":\"do-not-echo-this-secret\"}", null, out _), "Missing required fields rejected");
        ProximityKeyStore.TryParse(Encoding.UTF8.GetBytes("{\"identityKey\":\"do-not-echo-this-secret\"}"), null, out _, out string error);
        check(!error.Contains("do-not-echo", StringComparison.Ordinal), "Parser errors never echo JSON or key material");
        check(ProximityKeyStore.FormatAddress(deviceAddress) == "00:11:22:33:44:55"
            && ProximityKeyStore.TryParseAddress("aa:bb:cc:dd:10:20", out ulong lowerAddress) && lowerAddress == adapterAddress,
            "Classic-address byte order and lowercase normalization are explicit");
        using (var clone = valid.Clone())
        {
            clone.Dispose();
            check(clone.IdentityKey.ToArray().All(value => value == 0) && clone.EncryptionKey.ToArray().All(value => value == 0),
                "Dispose zeroes both owned key arrays");
            check(valid.IdentityKey.SequenceEqual(Convert.FromHexString(identity)), "Disposing a profile clone leaves the owner intact");
        }
        using (var monitor = new BluetoothMonitor())
        {
            monitor.SetProximityKeys(valid);
            check(monitor.HasKeysFor(deviceAddress) && !monitor.HasKeysFor(deviceAddress ^ 1), "Recovery requires keys for the exact saved target");
            check(monitor.GetProximityStatistics() is { KeysLoaded: true, PreciseReadings: 0, IdentityMatchedAdvertisements: 0 },
                "Installing in-memory keys does not scan or invent precision observations");
            monitor.SetProximityKeys(null);
            check(!monitor.HasKeysFor(deviceAddress) && !monitor.IsRunning, "Cleared keys and inactive scanner are detectable independently");
            check(!monitor.GetProximityStatistics().KeysLoaded, "Clearing the monitor drops its private key copy");
        }

        // The DPAPI test uses a fresh task-owned temp directory, never the real user vault.
        string tempBase = Path.GetFullPath(Path.GetTempPath());
        string root = Path.GetFullPath(Path.Combine(tempBase, "PodBridge.KeyStoreTests." + Guid.NewGuid().ToString("N")));
        if (!root.StartsWith(Path.Combine(tempBase, "PodBridge.KeyStoreTests."), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected key-store test target.");
        Directory.CreateDirectory(root);
        try
        {
            var store = new ProximityKeyStore(Path.Combine(root, "keys.bin"));
            check(!store.TryLoad(deviceAddress, out _, out _), "A missing vault does not create/load keys");
            store.Save(valid);
            byte[] ciphertext = File.ReadAllBytes(store.StorePath);
            check(!Encoding.UTF8.GetString(ciphertext).Contains(identity, StringComparison.Ordinal)
                && !Encoding.UTF8.GetString(ciphertext).Contains(encryption, StringComparison.Ordinal),
                "Current-user DPAPI vault does not store cleartext hex keys");
            check(store.TryLoad(deviceAddress, out var loaded, out _) && loaded is not null
                && loaded.IdentityKey.SequenceEqual(valid.IdentityKey) && loaded.EncryptionKey.SequenceEqual(valid.EncryptionKey),
                "DPAPI roundtrip preserves both keys for the exact target");
            loaded?.Dispose();
            check(!store.TryLoad(deviceAddress ^ 1, out _, out _), "DPAPI decrypt does not bypass exact target matching");
            byte[] damaged = (byte[])ciphertext.Clone(); damaged[^1] ^= 1; File.WriteAllBytes(store.StorePath, damaged);
            check(!store.TryLoad(deviceAddress, out _, out _), "Corrupted DPAPI ciphertext rejected");
            File.WriteAllBytes(store.StorePath, new byte[32769]);
            check(!store.TryLoad(deviceAddress, out _, out _), "Oversized DPAPI vault rejected before unprotect");
            string input = Path.Combine(root, "input.json");
            File.WriteAllText(input, Json(), new UTF8Encoding(false));
            store.ImportAsync(input, deviceAddress).GetAwaiter().GetResult();
            check(store.TryLoad(deviceAddress, out var imported, out _) && imported is not null,
                "Bounded private JSON import stores only the DPAPI-protected profile");
            imported?.Dispose();
            var multi=new ProximityKeyStore(Path.Combine(root,"proximity-keys.bin"));
            multi.Save(valid);
            File.WriteAllText(input,Json(device:"00:11:22:33:44:56"));
            multi.ImportAsync(input,deviceAddress+1).GetAwaiter().GetResult();
            check(multi.TryLoad(deviceAddress,out var original,out _),"legacy target retained after second import");
            original?.Dispose();
            check(multi.TryLoad(deviceAddress+1,out var additional,out _),"second exact device available");
            additional?.Dispose();
            check(!multi.TryLoad(deviceAddress+2,out _,out _),"third device not inferred");
            File.WriteAllBytes(input, new byte[8193]);
            bool largeRejected = false;
            try { using var ignored = ProximityKeyStore.ReadJsonFileAsync(input).GetAwaiter().GetResult(); }
            catch (InvalidDataException) { largeRejected = true; }
            check(largeRejected, "Streaming file import enforces8192byte limit even if file grows");
        }
        finally
        {
            string resolved = Path.GetFullPath(root);
            if (!resolved.StartsWith(Path.Combine(tempBase, "PodBridge.KeyStoreTests."), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Refusing unexpected recursive test cleanup target.");
            Directory.Delete(resolved, true);
        }
    }
}
