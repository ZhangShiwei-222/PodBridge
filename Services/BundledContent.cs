using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;

namespace PodBridge.Services;

/// <summary>MediaPlayer needs file URLs. Resolve normal loose content, or materialize
/// only the allowlisted embedded assets in the current user's versioned cache.</summary>
public static class BundledContent
{
    private static readonly ConcurrentDictionary<string, Lazy<string>> Cache = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    { "GUIDE.md", "Assets/AirPods2/intro.mp4", "Assets/AirPods2/loop.mp4", "Assets/AirPods2/poster.png", "Assets/AirPods2/SOURCE.json" };
    public static string PathFor(string relative)
    {
        if (!Allowed.Contains(relative)) throw new ArgumentException("未知的内置资源。", nameof(relative));
        string loose = Path.Combine(AppContext.BaseDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
        if (relative != "GUIDE.md" && File.Exists(loose)) return loose;
        return Cache.GetOrAdd(relative, key => new Lazy<string>(() => Extract(key))).Value;
    }
    private static string Extract(string relative)
    {
        string file = Path.GetFileName(relative);
        using var source = typeof(BundledContent).Assembly.GetManifestResourceStream("PodBridge.Bundled." + file)
            ?? throw new FileNotFoundException("内置资源缺失。", file);
        using var buffer = new MemoryStream(); source.CopyTo(buffer);
        byte[] data = buffer.ToArray(); byte[] hash = SHA256.HashData(data);
        string directory = Path.Combine(SettingsStore.DataDirectory, "bundled-content", Convert.ToHexString(hash)[..24]);
        Directory.CreateDirectory(directory); string target = Path.Combine(directory, file);
        bool Matches() => File.Exists(target) && new FileInfo(target).Length == data.Length
            && SHA256.HashData(File.ReadAllBytes(target)).AsSpan().SequenceEqual(hash);
        if (Matches()) return target;
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temporary, data);
            try { File.Move(temporary, target, true); }
            catch (IOException) when (Matches()) { } // Another process extracted the identical asset.
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return target;
    }
}
