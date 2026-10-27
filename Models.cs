using System;

namespace PodBridge;

public sealed record PairedDevice(string Id, string Name, ulong BluetoothAddress, string ModelHint, bool IsConnected, string? ContainerId = null);

public sealed record AirPodsReading(
    string ModelName, ushort ModelId, ulong AdvertisementAddress, short Rssi,
    int? LeftBattery, int? RightBattery, int? CaseBattery,
    bool LeftCharging, bool RightCharging, bool CaseCharging,
    bool? LeftInEar, bool? RightInEar, bool? CaseOpen,
    DateTimeOffset ReceivedAt,
    int BatteryResolutionPercent = 10, string BatterySource = "BLE明文", ulong? BoundDeviceAddress = null,
    bool? LeftInCase = null, bool? RightInCase = null, byte? PublicStatus = null);

public sealed record AudioOutput(string Id, string Name, bool IsDefault);
