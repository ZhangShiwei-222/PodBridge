using PodBridge.Protocol;
using PodBridge.Services;
namespace PodBridge.Tests;
public static class UpgradeCases
{
    public static void Run(Action<bool,string> check)
    {
        check(BackgroundPolicy.EndpointSeconds(true,true,false,false)==12,"idle endpoint fallback");
        check(BackgroundPolicy.EndpointSeconds(false,true,false,false)==3,"watcher failure fallback");
        check(BackgroundPolicy.EndpointSeconds(true,false,true,false)==1,"connection fast path");
        check(BackgroundPolicy.InventorySeconds(true,false,true,true)==90,"quiet closed inventory");
        check(BackgroundPolicy.InventorySeconds(false,false,false,false)==3,"cold boot discovers target");
        var packet=new AirPodsReading("test",1,15,-55,50,50,25,false,false,false,false,false,true,DateTimeOffset.Now);
        check(BackgroundPolicy.Repeated(packet,packet with {ReceivedAt=packet.ReceivedAt.AddMilliseconds(120)},-80),"ignore duplicate packet");
        check(!BackgroundPolicy.Repeated(packet,packet with {CaseOpen=false},-80),"never suppress closing");
        check(!BackgroundPolicy.Repeated(packet,packet with {LeftInEar=true},-80),"never suppress wear");
        check(!BackgroundPolicy.Repeated(packet,packet with {LeftBattery=49},-80),"never suppress levels");
        check(!BackgroundPolicy.Repeated(packet,packet with {ReceivedAt=packet.ReceivedAt.AddSeconds(1)},-80),"heartbeat");
        var power=new EarbudPowerPolicy();
        var now=packet.ReceivedAt;
        check(!power.CanRequest(now,true,true,true,false),"silent boot waits");
        check(power.CanRequest(now,true,true,false,false),"unkeyed retains paired retry");
        check(power.CanRequest(now,false,true,true,false),"manual override");
        var open=packet with {LeftInCase=true,RightInCase=true,CaseOpen=true};
        check(power.Observe(open,now) && power.CanRequest(now,true,true,true,true),"fast initial preconnect");
        check(!power.MayRepeat(true,true,true,now.AddSeconds(3)),"no repeat in box");
        check(!power.CanRequest(now,true,true,true,false),"no polling in box");
        var outLeft=open with {LeftInCase=false,ReceivedAt=now.AddSeconds(1)};
        check(power.Observe(outLeft,outLeft.ReceivedAt) && power.MayRepeat(true,true,true,outLeft.ReceivedAt),"one removed");
        var worn=outLeft with {LeftInEar=true,ReceivedAt=now.AddSeconds(2)};
        check(power.Observe(worn,worn.ReceivedAt),"wear wakes");
        check(!power.CanRequest(now.AddSeconds(12),true,true,true,false),"no stale request");
        power.Observe(worn with {ReceivedAt=now.AddSeconds(11)},now.AddSeconds(11));
        power.Observe(worn with {ReceivedAt=now.AddSeconds(19)},now.AddSeconds(19));
        check(!power.CanRequest(now.AddSeconds(19),true,true,true,false),"bounded wake window");
        power.LostAudio(now.AddSeconds(19));
        check(power.CanRequest(now.AddSeconds(19),true,true,true,false),"recent worn disconnect retries");
        power.Observe(open with {CaseOpen=false,ReceivedAt=now.AddSeconds(20)},now.AddSeconds(20));
        check(!power.CanRequest(now.AddSeconds(20),true,true,true,true),"closed suppresses");
        power.Reset();
        check(Enumerable.Range(1,5).All(i=>!power.CanRequest(now.AddSeconds(60*i),true,true,true,false)),"unlock quiet for five attempts");
        check(power.Observe(open,now) && !power.Observe(open,now),"open is not repeated");
        var off=outLeft with {LeftInEar=false, RightInEar=false, ReceivedAt=now.AddSeconds(4)};
        check(!EarbudPowerPolicy.ConfirmedIdle(off,now,now.AddSeconds(4)),"short break");
        check(!EarbudPowerPolicy.ConfirmedIdle(off with {ReceivedAt=now},now,now.AddSeconds(5)),"single idle packet");
        check(!EarbudPowerPolicy.ConfirmedIdle(off with {RightInEar=true},now,now.AddSeconds(5)),"right still worn");
        check(!EarbudPowerPolicy.ConfirmedIdle(off with {LeftInEar=true},now,now.AddSeconds(5)),"left worn again");
        check(!EarbudPowerPolicy.ConfirmedIdle(off with {LeftInEar=null},now,now.AddSeconds(5)),"uncertain removal");
        check(EarbudPowerPolicy.ConfirmedIdle(off,now,now.AddSeconds(5)),"confirmed idle after five seconds");
        var profile=new UserSettings { KeepAudioActive=true };
        HeadphonePreferences.Capture(profile).Apply(profile);
        check(!profile.EarbudSaver && profile.KeepAudioActive,"respect explicit keep alive");
        check(new UserSettings().EarbudSaver && !new UserSettings().PauseWhileIdle,"conservative defaults");
        var history=new BatteryHistory();
        var start=DateTimeOffset.Now.AddHours(-2);
        for(int i=0;i<=30;i++){
            var t=start.AddMinutes(i);
            history.Observe(packet with {ReceivedAt=t,LeftInCase=false,RightInCase=false,LeftInEar=true,RightInEar=i<20,
                BatteryResolutionPercent=1,BoundDeviceAddress=22,LeftBattery=90-i/3,RightBattery=83-i/2},22,t);
        }
        var stats=history.Stats(start,start.AddHours(1));
        check(stats.Usage==30 && stats.LeftWear==30 && stats.RightWear==20,"simultaneous wearing not doubled");
        check(stats.LeftRate==20,"weekly left consumption");
        check(stats.LeftLife=="5 小时 0 分","full-life estimate");
        check(history.Stats(start.AddMinutes(10),start.AddMinutes(15)).Usage==5,"clip intervals");
        check(history.Stats(start,start.AddMinutes(14)).LeftRate==null,"few samples no trend");
        var later=start.AddHours(1);
        history.Observe(packet with {ReceivedAt=later,BoundDeviceAddress=22,LeftInEar=true},22,later);
        check(history.Stats(start,later).Usage==30,"no credit for missing observations");
        check(BatteryHistory.Compare(stats,stats).Contains("接近上周"),"trend comparison");
        var a=new BrowserOutput.Browser(1,"chrome",100);
        var b=new BrowserOutput.Browser(2,"applemusic",200);
        var policy=new HandoffPolicy();
        var old=new[]{a,b};
        var silent=Array.Empty<BrowserOutput.Browser>();
        check(policy.Observe(old,silent).Length==0,"no first-sample edit");
        check(policy.Observe(old,new[]{b}).Length==0,"per process observation");
        check(policy.Observe(old,new[]{b}).Single()==a,"target only stranded stream");
        check(policy.Observe(old,silent).Length==0,"only one refresh");
        policy.Observe(old,silent);
        check(policy.Observe(old,silent).Single()==b,"late playback");
        var multi=new HandoffPolicy();
        multi.Observe(old,silent); multi.Observe(old,silent);
        check(multi.Observe(old,silent).Length==2,"two stranded players handled independently");
        check(multi.Observe(old,silent).Length==0,"do not force repeatedly");
        var transient=new HandoffPolicy();
        transient.Observe(old,silent); transient.Observe(old,silent);
        transient.Observe(silent,silent);
        check(transient.Observe(old,silent).Length==0,"nonconsecutive peaks do not count");
        check(BrowserOutput.OwnsRoute(a,a,"endpoint","ENDPOINT"),"owned output");
        check(!BrowserOutput.OwnsRoute(a,a with {Started=101},"endpoint","endpoint"),"pid reuse");
        check(!BrowserOutput.OwnsRoute(a,a,"endpoint","speaker"),"manual change");
        check(!BrowserOutput.Supported("unknown"),"unrelated process skipped");
        foreach(var app in new[]{"msedge","cloudmusic","qqmusic","bilibili","potplayermini64"}) check(BrowserOutput.Supported(app),"supported player");
    }
}
