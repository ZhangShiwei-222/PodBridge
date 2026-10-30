namespace PodBridge.Protocol;

public static class PairedDeviceSelection
{
    public static PairedDevice? Resolve(IReadOnlyList<PairedDevice> devices, PairedDevice? current, string? preferred)
    {
        string? target = preferred ?? current?.Id;
        // A temporary empty/partial boot inventory cannot replace the user's target with a nearby device.
        if (!string.IsNullOrEmpty(target)) return devices.FirstOrDefault(device => device.Id == target)
            ?? (current?.Id == target ? current with { IsConnected = false } : null);
        return devices.FirstOrDefault(device => device.Name.Contains("AirPods", StringComparison.OrdinalIgnoreCase));
    }
}
