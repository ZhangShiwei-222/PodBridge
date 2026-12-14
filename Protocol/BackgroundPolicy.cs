namespace PodBridge.Protocol;
public static class BackgroundPolicy
{
    public static int EndpointSeconds(bool watching,bool stable,bool visible,bool urgent)
        => urgent || !stable ? 1 : !watching ? 3 : visible ? 4 : 12;
    public static int InventorySeconds(bool selected,bool visible,bool stable,bool dormant)
        => !selected ? 3 : visible ? 15 : dormant ? 90 : stable ? 60 : 15;
    public static bool Repeated(AirPodsReading? last, AirPodsReading current, int threshold)
        => last!=null && last.AdvertisementAddress==current.AdvertisementAddress
        && last.BoundDeviceAddress==current.BoundDeviceAddress && last.ModelId==current.ModelId
        && last.LeftBattery==current.LeftBattery && last.RightBattery==current.RightBattery
        && last.CaseBattery==current.CaseBattery && last.CaseOpen==current.CaseOpen
        && last.LeftInCase==current.LeftInCase && last.RightInCase==current.RightInCase
        && last.LeftInEar==current.LeftInEar && last.RightInEar==current.RightInEar
        && last.LeftCharging==current.LeftCharging && last.RightCharging==current.RightCharging
        && last.CaseCharging==current.CaseCharging && last.BatteryResolutionPercent==current.BatteryResolutionPercent
        && (last.Rssi>=threshold)==(current.Rssi>=threshold)
        && current.ReceivedAt>=last.ReceivedAt && current.ReceivedAt-last.ReceivedAt<TimeSpan.FromMilliseconds(900);
}
