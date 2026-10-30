using System.IO;
using System.Text;
using PodBridge.Services;

namespace PodBridge.Tests;

public static class UserDataLocationCases
{
    public static void Run(Action<bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "PodBridge.DataMigration." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string empty = Path.Combine(root, "explorer-view"), full = Path.Combine(root, "host-view"), canonical = Path.Combine(root, "profile", ".podbridge");
            Directory.CreateDirectory(empty); Directory.CreateDirectory(full);
            File.WriteAllText(Path.Combine(empty, "settings.json"), "{\"SelectedDeviceId\":null}");
            string settings = "{\"SelectedDeviceId\":\"saved-target\",\"ShowPopup\":true}";
            File.WriteAllText(Path.Combine(full, "settings.json"), settings);
            string sample = "{\"version\":1,\"deviceAddress\":\"00:11:22:33:44:55\",\"adapterAddress\":\"AA:BB:CC:DD:10:20\",\"identityKey\":\"000102030405060708090A0B0C0D0E0F\",\"encryptionKey\":\"101112131415161718191A1B1C1D1E1F\",\"source\":\"authenticated-aap\",\"receivedAt\":\"2026-01-01T00:00:00Z\"}";
            check(ProximityKeyStore.TryParse(Encoding.UTF8.GetBytes(sample), null, out var profile, out _), "Synthetic migration profile is valid");
            using (profile) new ProximityKeyStore(Path.Combine(full, "proximity-keys.bin")).Save(profile!);
            byte[] protectedOriginal = File.ReadAllBytes(Path.Combine(full, "proximity-keys.bin"));
            string jobs = Path.Combine(full, "aap-jobs"); Directory.CreateDirectory(jobs); File.WriteAllText(Path.Combine(jobs, "receipt.json"), "{\"unchanged\":true}");
            string path = UserDataLocation.Initialize(canonical, new[] { empty, full });
            check(path == canonical && File.ReadAllText(Path.Combine(path, "settings.json")) == settings, "Migration prefers key-bearing host data over an empty Explorer profile");
            check(File.ReadAllBytes(Path.Combine(path, "proximity-keys.bin")).SequenceEqual(protectedOriginal), "Migration copies DPAPI ciphertext exactly without exporting clear keys");
            check(new ProximityKeyStore(Path.Combine(path, "proximity-keys.bin")).TryLoad(0x001122334455, out var reloaded, out _), "Copied vault remains decryptable for its exact target");
            reloaded?.Dispose();
            check(File.Exists(Path.Combine(full, "proximity-keys.bin")) && File.Exists(Path.Combine(empty, "settings.json")), "Both legacy contexts remain intact for rollback");
            check(File.ReadAllText(Path.Combine(path, "aap-jobs", "receipt.json")) == "{\"unchanged\":true}", "Original configuration receipts survive migration byte-for-byte");
            string repeated = UserDataLocation.Initialize(canonical, new[] { empty });
            check(repeated == path && File.ReadAllText(Path.Combine(path, "settings.json")) == settings, "Explorer restart reuses canonical data instead of overwriting it with its empty view");
            File.WriteAllText(Path.Combine(path, "settings.json"), "user-changed");
            UserDataLocation.Initialize(canonical, new[] { full });
            check(File.ReadAllText(Path.Combine(path, "settings.json")) == "user-changed", "Later launches never overwrite current settings with legacy copies");
        }
        finally
        {
            string resolved = Path.GetFullPath(root);
            if (!resolved.StartsWith(Path.Combine(Path.GetTempPath(), "PodBridge.DataMigration."), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected test cleanup path");
            Directory.Delete(resolved, true);
        }
    }
}
