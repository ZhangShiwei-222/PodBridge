using System.Text.Json;
using PodBridge.Protocol;

namespace PodBridge.Tests;

public static class LowBatteryCases
{
    public static void Run(Action<bool, string> check)
    {
        var now = DateTimeOffset.UtcNow;
        var policy = new LowBatteryPolicy();
        var options = JsonSerializer.Deserialize<UserSettings>("{\"LowBatteryThreshold\":20}")!;
        check(options.CaseBatteryNotification && options.CaseBatteryThreshold == 20, "Upgrade enables case alerts below 20");
        var sample = new AirPodsReading("AirPods 2", 0x200f, 9, -52, null, null, 19,
            false, false, false, null, null, true, now, 1, BoundDeviceAddress: 42);
        string? Read(AirPodsReading r) => policy.Observe(r, 42, options, now);
        check(Read(sample with { BoundDeviceAddress = null }) == null, "Unidentified BLE ignored");
        check(Read(sample with { BoundDeviceAddress = 23 }) == null, "Foreign BLE ignored");
        check(Read(sample with { ReceivedAt = now.AddSeconds(-10) }) == null, "Expired level ignored");
        check(Read(sample with { ReceivedAt = now.AddSeconds(2) }) == null, "Future level ignored");
        check(Read(sample with { CaseBattery = 20 }) == null, "Case threshold is exclusive");
        check(Read(sample) == "充电仓 19%", "Case alone alerts below 20%");
        check(Read(sample with { CaseBattery = null }) == null, "No alert from cached case");
        check(Read(sample with { AdvertisementAddress = 99 }) == null, "Address changes do not repeat alerts");
        check(Read(sample with { CaseBattery = 20 }) == null && Read(sample) == null, "No alert from threshold jitter");
        check(Read(sample with { LeftBattery = 20 }) == "左耳 20%", "Ear threshold inclusive");
        check(Read(sample with { LeftBattery = 18, RightBattery = 16 }) == "右耳 16%", "Other ear still eligible");
        check(Read(sample with { CaseBattery = 23, LeftBattery = 98, RightBattery = 91 }) == null, "Recovery silent");
        var all = sample with { LeftBattery = 10, RightBattery = 15, CaseBattery = 0 };
        check(Read(all) == "左耳 10% · 右耳 15% · 充电仓 0%", "Coalesce three components including empty case");
        check(Enumerable.Range(0, 30).All(_ => Read(all) == null), "Repeated samples silent");
        check(policy.Observe(all with { BoundDeviceAddress = 43 }, 43, options, now) != null && Read(all) == null, "Devices independent");
        options.CaseBatteryNotification = false;
        options.LowBatteryNotification = false;
        check(Read(all) == null, "Disabled alerts");
        options.CaseBatteryNotification = true;
        options.CaseBatteryThreshold = 15;
        check(Read(all with { CaseBattery = 15 }) == null && Read(all with { CaseBattery = 14 }) == "充电仓 14%", "Custom case threshold independent");
        options.LowBatteryNotification = true;
        options.LowBatteryThreshold = 10;
        check(Read(all) == "左耳 10%", "Custom ear threshold independent");
        check(Read(all with { LeftBattery = 101, RightBattery = -1, CaseBattery = 255 }) == null && Read(all) == null, "Invalid levels neither alert nor reset");
        var stages = new LowBatteryPolicy();
        var prefs = new UserSettings();
        string? Level(int n,bool charging=false) => stages.Observe(sample with { LeftBattery=n, LeftCharging=charging, CaseBattery=null },42,prefs,now);
        check(Level(20)!=null && stages.Severity==1 && Level(15)==null,"first warning");
        check(Level(10)!=null && stages.Severity==2 && Level(8)==null,"second warning");
        check(Level(5,true)==null && Level(5)!=null && stages.Severity==3 && Level(1)==null,"critical after unplug");
        var history=new BatteryHistory();
        var live=sample with { LeftInCase=false, RightInCase=false };
        check(!history.Observe(live,43,now),"no foreign battery samples");
        for(int i=0;i<=20;i++) history.Observe(live with { ReceivedAt=now.AddMinutes(i),LeftBattery=90-i, RightBattery=80-i/2 },42,now.AddMinutes(i));
        check(history.Minutes(true)==70 && history.Minutes(false)==140,"independent discharge estimates");
        history.Observe(live with {ReceivedAt=now.AddMinutes(21),LeftCharging=true,LeftBattery=70},42,now.AddMinutes(21));
        check(history.Minutes(true)==null,"charging interrupts estimate");
        var device = new PairedDevice("fake", "Example", 42, "AirPods 2", true, Guid.NewGuid().ToString());
        var aap = new AapBatterySnapshot(5, 6, 7, 2, 2, 2, now, device.ContainerId!, "test");
        policy = new LowBatteryPolicy();
        check(policy.ObserveAap(aap with { ContainerId = Guid.NewGuid().ToString() }, device, 2, options, now) == null, "Foreign AAP ignored");
        check(policy.ObserveAap(aap with { CaseStatus = 4 }, device, null, options, now) == null, "Disconnected and uncalibrated components ignored");
        check(policy.ObserveAap(aap, device, 4, options, now) == "左耳 6% · 右耳 5% · 充电仓 7%", "AAP uses calibrated mapping");
        check(Read(all) == null, "BLE and AAP share latches");
    }
}
