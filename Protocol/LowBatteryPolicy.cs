namespace PodBridge.Protocol;

// Keep independent latches across BLE address rotations and audio reconnects.
public sealed class LowBatteryPolicy
{
    private sealed class DeviceState
    {
        public int Left, Right, Case;
    }

    public int Severity { get; private set; }
    private readonly Dictionary<ulong, DeviceState> _devices = new();

    public string? Observe(AirPodsReading reading, ulong? selected, UserSettings settings, DateTimeOffset now)
    {
        if (selected is not > 0 || reading.BoundDeviceAddress != selected) return null;
        return ObserveLevels(selected.Value, reading.LeftBattery, reading.RightBattery, reading.CaseBattery,
            reading.ReceivedAt, settings, now, reading.LeftCharging, reading.RightCharging, reading.CaseCharging);
    }

    public string? ObserveAap(AapBatterySnapshot snapshot, PairedDevice device, byte? leftComponent,
        UserSettings settings, DateTimeOffset now)
    {
        if (!Guid.TryParse(device.ContainerId, out var target) || target == Guid.Empty
            || !Guid.TryParse(snapshot.ContainerId, out var source) || target != source) return null;
        int? first = snapshot.Status02 is 1 or 2 ? snapshot.Component02 : null;
        int? second = snapshot.Status04 is 1 or 2 ? snapshot.Component04 : null;
        return ObserveLevels(device.BluetoothAddress,
            leftComponent switch { 2 => first, 4 => second, _ => null },
            leftComponent switch { 2 => second, 4 => first, _ => null },
            snapshot.CaseStatus is 1 or 2 ? snapshot.CaseBattery : null, snapshot.ReceivedAt, settings, now,
            (leftComponent == 2 ? snapshot.Status02 : snapshot.Status04) == 1,
            (leftComponent == 2 ? snapshot.Status04 : snapshot.Status02) == 1, snapshot.CaseStatus == 1);
    }

    private string? ObserveLevels(ulong address, int? left, int? right, int? box, DateTimeOffset at,
        UserSettings settings, DateTimeOffset now, bool leftCharging, bool rightCharging, bool caseCharging)
    {
        Severity = 0;
        if (address == 0 || now - at > TimeSpan.FromSeconds(8) || at - now > TimeSpan.FromMilliseconds(500)) return null;
        if (!_devices.TryGetValue(address, out var state)) _devices[address] = state = new();
        List<string>? alerts = null;
        void Check(string name, int? level, bool enabled, int threshold, bool inclusive, bool charging, ref int sent)
        {
            if (!enabled) { sent = 0; return; }
            if (level is not (>= 0 and <= 100)) return;
            // A small margin keeps 19/20% fluctuations from repeatedly alerting.
            if (level >= threshold + 3) sent = 0;
            if ((charging && settings.SkipChargingAlerts) || (inclusive ? level > threshold : level >= threshold)) return;
            int tier = inclusive && settings.TieredAlerts ? level <= 5 ? 3 : level <= 10 ? 2 : 1 : 1;
            if (sent >= tier) return;
            Severity = Math.Max(Severity,tier);
            (alerts ??= new()).Add($"{name} {level}%");
            sent = tier;
        }
        Check("左耳", left, settings.LowBatteryNotification, settings.LowBatteryThreshold, true, leftCharging, ref state.Left);
        Check("右耳", right, settings.LowBatteryNotification, settings.LowBatteryThreshold, true, rightCharging, ref state.Right);
        Check("充电仓", box, settings.CaseBatteryNotification, settings.CaseBatteryThreshold, false, caseCharging, ref state.Case);
        return alerts is null ? null : string.Join(" · ", alerts);
    }
}
