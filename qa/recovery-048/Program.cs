using System.IO;
using System.Text.Json;
using PodBridge.Services;

using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(45));
using var monitor = new BluetoothMonitor();
var recovery = new RecoverySupervisor();
var reports = new List<string>();
var statuses = new List<string>();
monitor.StatusChanged += message => statuses.Add(message);
var results = new Dictionary<string, bool>();
var devices = await monitor.GetPairedDevicesAsync(lifetime.Token);
var selectedId = new PodBridge.SettingsStore().Load().SelectedDeviceId;
var target = devices.Single(device => device.Id == selectedId);
var vault = new ProximityKeyStore();
results["target-key-vault-readable"] = vault.TryLoad(target.BluetoothAddress, out var keys, out _);
using (keys) monitor.SetProximityKeys(keys);
int attempts = 0;
async Task Scanner(CancellationToken token)
{
    attempts++;
    if (attempts <= 2) throw new IOException("simulated-adapter-not-ready");
    if (!monitor.IsRunning) { monitor.Stop(); await monitor.StartAsync(token); await Task.Delay(200, token); }
}
for (int retry = 0; retry < 3; retry++)
    await recovery.RunOnceAsync(Scanner, _ => Task.CompletedTask, TimeSpan.FromSeconds(7), lifetime.Token, reports.Add);
results["delayed-start-reaches-real-windows-watcher"] = attempts == 3 && monitor.IsRunning;
for (int restart = 0; restart < 3; restart++)
{
    monitor.Stop();
    await recovery.RunOnceAsync(Scanner, _ => Task.CompletedTask, TimeSpan.FromSeconds(7), lifetime.Token, reports.Add);
    results["real-watcher-restart-" + restart] = monitor.IsRunning && monitor.HasKeysFor(target.BluetoothAddress);
}
monitor.SetProximityKeys(null);
results["lost-memory-keys-detected"] = !monitor.HasKeysFor(target.BluetoothAddress);
if (vault.TryLoad(target.BluetoothAddress, out var reloaded, out _)) using (reloaded) monitor.SetProximityKeys(reloaded);
results["keys-reloaded-without-touching-pairing"] = monitor.HasKeysFor(target.BluetoothAddress);
monitor.Stop();
var result = new { success = results.Values.All(value => value), results, reports, statuses, readOnlyRadio = true,
    changesBluetoothPower = false, changesDriver = false, reboots = false };
File.WriteAllText(args[0], JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(JsonSerializer.Serialize(result));
return result.success ? 0 : 1;
