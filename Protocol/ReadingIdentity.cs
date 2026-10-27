namespace PodBridge.Protocol;

public static class ReadingIdentity
{
    // BoundDeviceAddress is populated only after IRK resolution in BluetoothMonitor.
    // A model name or matching public/random advertiser address never substitutes for it.
    public static bool SameSelectedDevice(AirPodsReading? first, AirPodsReading? second, ulong? selectedAddress)
        => selectedAddress is > 0 && first?.BoundDeviceAddress == selectedAddress && second?.BoundDeviceAddress == selectedAddress;
}
