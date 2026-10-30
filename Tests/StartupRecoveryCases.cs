using System.Threading;
using System.Threading.Tasks;
using PodBridge.Protocol;
using PodBridge.Services;

namespace PodBridge.Tests;

public static class StartupRecoveryCases
{
    public static void Run(Action<bool, string> check) => RunAsync(check).GetAwaiter().GetResult();
    private static async Task RunAsync(Action<bool, string> check)
    {
        var target = new PairedDevice("target", "AirPods 2", 123, "", true);
        var other = new PairedDevice("other", "AirPods Pro 3", 456, "", true);
        var keyboard = new PairedDevice("keyboard", "Keyboard", 789, "", true);
        check(PairedDeviceSelection.Resolve(Array.Empty<PairedDevice>(), null, "target") is null, "Empty boot inventory cannot choose a device");
        check(PairedDeviceSelection.Resolve(new[] { other, keyboard }, null, "target") is null, "Partial boot inventory cannot replace saved AirPods with Pro 3 or keyboard");
        check(PairedDeviceSelection.Resolve(new[] { other, target }, null, "target") == target, "Saved target is restored after delayed enumeration");
        check(PairedDeviceSelection.Resolve(Array.Empty<PairedDevice>(), target, "target") is { Id: "target", IsConnected: false }, "Temporary disappearance retains target identity while marking it disconnected");
        check(PairedDeviceSelection.Resolve(new[] { keyboard }, null, null) is null, "First discovery never selects arbitrary Bluetooth peripherals");

        var reports = new List<string>(); var recovery = new RecoverySupervisor();
        int scanAttempts = 0, inventoryAttempts = 0; bool available = false;
        for (int boot = 0; boot < 5; boot++)
        {
            available = boot >= 3;
            await recovery.RunOnceAsync(_ => { scanAttempts++; if (!available) throw new InvalidOperationException("adapter not ready"); return Task.CompletedTask; },
                _ => { inventoryAttempts++; return Task.CompletedTask; }, TimeSpan.FromSeconds(1), CancellationToken.None, reports.Add);
        }
        check(scanAttempts == 5 && inventoryAttempts == 5 && reports.Count == 3, "Delayed adapter failures retry without blocking inventory or exhausting recovery");

        var stuckInventory = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int healthyScanRuns = 0;
        for (int retry = 0; retry < 2; retry++)
            await recovery.RunOnceAsync(_ => { healthyScanRuns++; return Task.CompletedTask; }, _ => stuckInventory.Task,
                TimeSpan.FromMilliseconds(40), CancellationToken.None, reports.Add);
        check(healthyScanRuns == 2 && reports.FindAll(text => text == "recovery-timeout inventory").Count == 2, "Unresponsive inventory cannot stall scanner or future recovery ticks");
        stuckInventory.SetResult(true);

        var stuckScan = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int healthyInventoryRuns = 0;
        await recovery.RunOnceAsync(_ => stuckScan.Task, _ => { healthyInventoryRuns++; return Task.CompletedTask; },
            TimeSpan.FromMilliseconds(40), CancellationToken.None, reports.Add);
        check(healthyInventoryRuns == 1 && reports.Contains("recovery-timeout scanner"), "Unresponsive scanner cannot stall discovery and reaches its deadline");
        stuckScan.SetResult(true);

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int entries = 0;
        var first = recovery.RunOnceAsync(_ => { entries++; return gate.Task; }, _ => Task.CompletedTask,
            TimeSpan.FromSeconds(2), CancellationToken.None, reports.Add);
        await recovery.RunOnceAsync(_ => { entries++; return Task.CompletedTask; }, _ => Task.CompletedTask,
            TimeSpan.FromSeconds(1), CancellationToken.None, reports.Add);
        check(entries == 1, "Overlapping watchdog ticks cannot open duplicate listeners");
        gate.SetResult(true); await first;
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await recovery.RunOnceAsync(_ => { entries++; return Task.CompletedTask; }, _ => Task.CompletedTask,
            TimeSpan.FromSeconds(1), canceled.Token, reports.Add);
        check(entries == 1, "Application exit prevents recovery from restarting the listener");
    }
}
