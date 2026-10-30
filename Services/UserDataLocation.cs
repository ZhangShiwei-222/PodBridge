using System.IO;
using System.Text.Json;

namespace PodBridge.Services;

/// <summary>Store outside MSIX-virtualized AppData so Explorer and development hosts share one user vault.</summary>
public static class UserDataLocation
{
    private static readonly Lazy<string> Location = new(() => Initialize(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".podbridge"), LegacyLocations()));
    public static string DirectoryPath => Location.Value;

    private static IEnumerable<string> LegacyLocations()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(local, "PodBridge");
        string packages = Path.Combine(local, "Packages");
        string[] installed;
        try { installed = Directory.GetDirectories(packages); } catch { yield break; }
        foreach (string package in installed)
        {
            string candidate = Path.Combine(package, "LocalCache", "Local", "PodBridge");
            if (Directory.Exists(candidate)) yield return candidate;
        }
    }

    public static string Initialize(string destination, IEnumerable<string> legacyLocations)
    {
        string root = Path.GetFullPath(destination);
        Directory.CreateDirectory(root);
        string marker = Path.Combine(root, "data-location-v1.json");
        if (File.Exists(marker)) return root;
        var sources = legacyLocations.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(source => !source.Equals(root, StringComparison.OrdinalIgnoreCase) && Directory.Exists(source))
            .Select(source => new { path = source, validKey = ValidVault(source), settings = File.Exists(Path.Combine(source, "settings.json")) })
            .OrderByDescending(source => source.validKey).ThenByDescending(source => source.settings).ToArray();
        if (sources.FirstOrDefault() is { } source)
        {
            // Never overwrite user data already present at the canonical location; preserve every legacy file.
            foreach (string file in Directory.GetFiles(source.path))
                if (Path.GetExtension(file) is ".json" or ".log" || Path.GetFileName(file) == "proximity-keys.bin")
                    CopyMissing(file, Path.Combine(root, Path.GetFileName(file)));
            foreach (string directory in new[] { "aap-jobs", "aap-verifications", "artwork" })
                CopyDirectory(Path.Combine(source.path, directory), Path.Combine(root, directory));
            File.WriteAllText(marker, JsonSerializer.Serialize(new { version = 1, legacyDirectory = source.path,
                protectedVaultMigrated = source.validKey, originalsPreserved = true }));
        }
        else File.WriteAllText(marker, "{\"version\":1,\"originalsPreserved\":true}");
        return root;
    }

    private static bool ValidVault(string directory)
    {
        try
        {
            var store = new ProximityKeyStore(Path.Combine(directory, "proximity-keys.bin"));
            bool valid = store.TryLoad(null, out var profile, out _);
            profile?.Dispose(); return valid;
        }
        catch { return false; }
    }
    private static void CopyDirectory(string source, string target)
    {
        if (!Directory.Exists(source) || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) return;
        Directory.CreateDirectory(target);
        foreach (string file in Directory.GetFiles(source)) CopyMissing(file, Path.Combine(target, Path.GetFileName(file)));
        foreach (string directory in Directory.GetDirectories(source)) CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
    }
    private static void CopyMissing(string source, string target)
    {
        if (File.Exists(target) || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) return;
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(source, temporary);
            try { File.Move(temporary, target); }
            catch (IOException) when (File.Exists(target)) { }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static string ResolveHistoricalFile(string path)
    {
        string normalized = path.Replace('/', Path.DirectorySeparatorChar);
        string boundary = Path.DirectorySeparatorChar + "PodBridge" + Path.DirectorySeparatorChar;
        int offset = normalized.LastIndexOf(boundary, StringComparison.OrdinalIgnoreCase);
        if (offset < 0) return path;
        string relative = normalized[(offset + boundary.Length)..];
        if (!(relative.StartsWith("aap-jobs" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || relative.StartsWith("aap-verifications" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) return path;
        string mapped = Path.GetFullPath(Path.Combine(DirectoryPath, relative));
        return mapped.StartsWith(DirectoryPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(mapped) ? mapped : path;
    }
}
