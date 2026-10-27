using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Security.Cryptography;
using PodBridge.Services;

// Read-only interop concurrency check against the actual published assembly.
// No volume, endpoint, media, profile, permission, pairing or driver changes.
using var integration = new WindowsIntegration();
const string container = "41666807-2dc0-50c4-88aa-7327596b4274";
var errors = new ConcurrentDictionary<string, int>();
int completed = 0;
async Task Check(Func<Task> read)
{
    try { await read().WaitAsync(TimeSpan.FromSeconds(8)); Interlocked.Increment(ref completed); }
    catch (Exception e) { errors.AddOrUpdate(e.GetType().Name, 1, (_, n) => n + 1); }
}
var timer = Stopwatch.StartNew();
await Task.WhenAll(Enumerable.Range(0, 40).SelectMany(iteration => new Task[]
{
    Check(async () => { _ = await integration.GetDefaultOutputContainerIdAsync(); }),
    Check(async () => { _ = (await integration.GetAudioOutputsAsync()).Count; }),
    Check(async () => { _ = await AudioEndpointControl.FindRenderEndpointAsync(container) is null ? 0 : 1; }),
    Check(async () => { _ = (await BluetoothAudioReconnect.EnumerateAsync(container)).Count; })
}));
timer.Stop();
var result = new { attempted = 160, completed, errors, elapsedSeconds = timer.Elapsed.TotalSeconds,
    assemblyVersion = typeof(WindowsIntegration).Assembly.GetName().Version?.ToString(),
    assemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(WindowsIntegration).Assembly.Location))), hardwareChanges = false };
string json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
if (args.Length == 1) File.WriteAllText(Path.GetFullPath(args[0]), json);
Console.WriteLine(json);
return errors.IsEmpty ? 0 : 1;
