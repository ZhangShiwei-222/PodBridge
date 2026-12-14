using PodBridge.Protocol;
namespace PodBridge.Tests;
public static class ChargeCases
{
    public static void Run(Action<bool,string> check)
    {
        var settings=new UserSettings();
        var policy=new ChargingPolicy();
        var start=DateTimeOffset.Now;
        var seed=new AirPodsReading("demo",1,1,-50,35,85,65,false,true,false,false,false,true,start,1,
            BoundDeviceAddress:123,LeftInCase:true,RightInCase:true);
        ChargeNotice? Read(AirPodsReading r,double seconds)
        {
            var time=start.AddSeconds(seconds);
            return policy.Observe(r with {ReceivedAt=time},123,settings,time);
        }
        check(Read(seed,0)==null,"before charge");
        check(Read(seed,610)==null,"single sample not enough");
        check(Read(seed,613)?.Warning==true,"charging anomaly after repeated evidence");
        check(Read(seed,620)==null,"no repeated anomaly");
        policy=new();
        Read(seed,0);
        check(Read(seed with {LeftCharging=true},611)==null,"charging ear not flagged");
        check(Read(seed with {LeftBattery=45},615)==null,"gain not flagged");
        check(Read(seed with {LeftBattery=100,RightBattery=100},680)?.Text=="左耳 100% · 右耳 100%","combined completion");
        check(Read(seed with {LeftBattery=100,RightBattery=100},690)==null,"charge latch");
        policy=new();
        var low=seed with {CaseBattery=8};
        Read(low,0); Read(low,610);
        check(Read(low,620)==null,"weak case not a contact issue");
        policy=new();
        check(Read(seed with {BoundDeviceAddress=321},0)==null,"foreign ear ignored");
        check(Read(seed with {BatteryResolutionPercent=10},1)==null,"coarse sample ignored");
        check(Read(seed with {LeftBattery=100,RightBattery=100},2)==null,"no baseline no alert");
        policy=new();
        settings.ChargeTarget=85;
        Read(seed with {CaseCharging=true},0);
        check(Read(seed with {CaseBattery=85},100)?.Text=="充电仓 85%","case threshold when reopened");
        settings.NotifyCharged=false;
        check(Read(seed with {LeftBattery=90},110)==null,"user disabled");
        policy=new();
        var worn=seed with {LeftInEar=true,RightInEar=true,LeftInCase=false,RightInCase=false,RightCharging=false,LeftBattery=99,RightBattery=75};
        for(int i=0;i<30;i++) check(Read(worn with {LeftBattery=99-i},60*i)==null,"no short difference warning");
        check(Read(worn with {LeftBattery=69,RightBattery=70},1800)?.Warning==true,"differential drain");
        check(Read(worn with {LeftBattery=68,RightBattery=70},1860)==null,"deduplicate drain");
        var file=System.IO.Path.Combine(System.IO.Path.GetTempPath(),Guid.NewGuid().ToString("N")+".json");
        try
        {
            var timestamp=DateTimeOffset.Now.AddHours(-1);
            var legacy=new[]{new {At=timestamp,Left=80,Right=95,Case=10,LDrain=true,RDrain=true}};
            System.IO.File.WriteAllText(file,System.Text.Json.JsonSerializer.Serialize(legacy));
            var h=new BatteryHistory(file);
            check(h.Points.Count==1 && h.Points[0].Left==80 && h.Points[0].LWorn==null,"existing history compatible");
            check(h.Stats(timestamp,DateTimeOffset.Now).Usage==0,"old discharge never inferred as wear");
            h.Observe(worn with {ReceivedAt=timestamp.AddMinutes(1)},123,timestamp.AddMinutes(1));h.Flush();
            check(new BatteryHistory(file).Points.Count==2,"old and new samples retained");
            System.IO.File.Delete(file);
            policy=new(file); settings.NotifyCharged=true;
            Read(seed,0); policy.Flush();
            policy=new(file);
            check(Read(seed with {LeftBattery=95},600)?.Text=="左耳 95%","recover pending charge");
            policy=new(file);
            check(Read(seed with {LeftBattery=95},650)==null,"restart no duplicate");
        }
        finally { System.IO.File.Delete(file); }
    }
}
