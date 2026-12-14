using PodBridge.Protocol;
namespace PodBridge.Tests;
public static class AutoReconnectCases
{
    public static void Run(Action<bool, string> check)
    {
        bool Decide(bool fallback = true, bool fresh = false, bool? lid = null, bool? left = null, bool? right = null,
            bool enabled = true, bool busy = false, bool applied = false, bool target = true, double elapsed = 3)
            => AutoReconnectPolicy.CanStart(enabled, busy, applied, target, fallback, fresh, lid, left, right, TimeSpan.FromSeconds(elapsed));
        var backoff = new ReconnectPowerPolicy();
        var now = DateTimeOffset.UtcNow;
        var lid = new AirPodsReading("Test", 1, 2, -45, null, null, null, false,false,false,null,null,true,now, LeftInCase:true, RightInCase:true);
        var timing = new ConnectionTiming();
        timing.Observe(lid); timing.Requested(now.AddMilliseconds(70));
        var transient = now.AddMilliseconds(5206);
        timing.Observe(lid with { CaseOpen=false, ReceivedAt=transient });
        check(!timing.ConfirmClosed(transient,transient.AddMilliseconds(184)), "short false close ignored");
        check(timing.Observe(lid with { CaseOpen=false, LeftInCase=false, ReceivedAt=transient.AddMilliseconds(185) }), "removal after transient close wakes existing reconnect");
        check(!timing.ConfirmClosed(transient,transient.AddSeconds(1)), "old timeout cannot cancel a removal");
        timing.Requested(now.AddSeconds(8));
        check(timing.Summary(now.AddMilliseconds(14765))=="signalMs=14765 removalMs=9374 requestMs=14695","end to end across retries");
        timing.Observe(lid with { CaseOpen=false, ReceivedAt=now.AddSeconds(16) });
        check(timing.ConfirmClosed(now.AddSeconds(16),now.AddSeconds(17)), "both docked and quiet");
        using(var wake = new Services.RenderWake())
        {
            wake.Pulse(); wake.Pulse();
            check(wake.WaitAsync(200,default).Result,"coalesced endpoint signal");
        }
        check(backoff.Observe(lid), "first open");
        for(int i=0;i<8;i++) backoff.Result(false);
        check(backoff.AllowBackground(false) && !backoff.AllowBackground(true),"smart yields while offline");
        check(!backoff.CanTry(TimeSpan.FromMinutes(4),false) && backoff.CanTry(TimeSpan.FromMinutes(5),false),"bounded offline traffic");
        check(!backoff.Observe(lid with { ReceivedAt=now.AddSeconds(1) }),"continuous open does not reset");
        check(backoff.Observe(lid with { ReceivedAt=now.AddSeconds(46) }) && backoff.CanTry(TimeSpan.Zero,true),"same lid evidence after silence bypasses delay");
        check(backoff.AllowBackground(true),"new opening wakes smart mode");
        var audio = new AudioSessionPolicy();
        check(!AudioSessionPolicy.Worn(lid with {LeftInEar=true}), "docked sensor cannot trigger autoplay");
        check(AudioSessionPolicy.Worn(lid with {LeftInEar=true,LeftInCase=false}), "one left can play");
        check(AudioSessionPolicy.Worn(lid with {RightInEar=true,RightInCase=false}), "one right can play");
        check(AudioSessionPolicy.Normalize(lid).RightInEar==false,"docked peer with missing ear state is out");
        check(AudioSessionPolicy.Suspended(true,null,now),"lock blocks automatic connections");
        check(AudioSessionPolicy.Suspended(false,now.AddMinutes(15),now),"timed pause survives unlock");
        check(!AudioSessionPolicy.Suspended(false,now.AddMinutes(60),now.AddMinutes(60)),"hour pause expires");
        check(AudioSessionPolicy.CanChange("pc","pc","pc","buds",false),"route with matching baseline");
        check(!AudioSessionPolicy.CanChange("pc","monitor","pc","buds",false),"manual change during attach wins");
        check(!AudioSessionPolicy.CanChange("other","buds","buds","pc",true),"different console role blocks restore");
        audio.Connected("buds","pc"); audio.Connected("buds","buds");
        check(audio.RestoreTarget("buds",true,true)=="pc","duplicate confirmation preserves original");
        check(audio.RestoreTarget("buds",false,true)==null,"missing speaker ignored");
        check(audio.RestoreTarget("monitor",true,true)==null,"manual route wins");
        check(audio.RestoreTarget("buds",true,false)==null,"restore opt out");
        audio.Reset();
        check(audio.RestoreTarget("buds",true,true)==null,"no stale session");
        audio.Disconnected(true,true);
        audio.ObservePresence(lid with { LeftInCase=false,RightInCase=false,CaseOpen=false },false);
        check(audio.Yielding,"smart mode yields while wearing after loss of PC audio");
        audio.ObservePresence(lid,true);
        check(!audio.Yielding,"fresh case open permits reconnection");
        audio.Disconnected(false,true);
        check(!audio.Yielding,"PC preference remains aggressive");
        audio.Disconnected(true,false);
        check(!audio.Yielding,"unknown wear does not imply a phone");
        var prefsForRestore=new UserSettings();
        var profile=new UserSettings { RestorePreviousOutput=false };
        HeadphonePreferences.Capture(profile).Apply(prefsForRestore);
        check(!prefsForRestore.RestorePreviousOutput,"per-device output restoration preference");
        check(Services.BrowserOutput.CanRefresh(true,true,true,true,1,false),"only one browser stranded on previous endpoint");
        check(!Services.BrowserOutput.CanRefresh(true,true,true,false,1,false),"preserve browser pin");
        check(!Services.BrowserOutput.CanRefresh(true,false,true,true,1,false),"headphones already playing");
        check(!Services.BrowserOutput.CanRefresh(true,true,true,true,2,false),"do not choose between browsers");
        check(!Services.BrowserOutput.CanRefresh(false,true,true,true,1,false),"respect changed default");
        check(!Services.BrowserOutput.CanRefresh(true,true,false,true,1,false),"silence is not evidence of a stuck stream");
        check(!Services.BrowserOutput.CanRefresh(true,true,true,true,1,true),"no repeated rerouting");
        timing.Reset();
        check(timing.Observe(lid with { LeftInCase=false, CaseOpen=null, ReceivedAt=now.AddMinutes(4) }) && timing.Summary(now.AddMinutes(4))=="signalMs=0 removalMs=0 requestMs=-1","fresh timer after dock without close advertisement");
        var prefs=new UserSettings {SmartConnect=true};
        var smart=HeadphonePreferences.Capture(prefs);
        new HeadphonePreferences { AutoConnect=false }.Apply(prefs);
        check(!prefs.SmartConnect && !prefs.AutoConnectOnRemoval,"manual profile independent");
        smart.Apply(prefs);
        check(prefs.SmartConnect && prefs.AutoConnectOnRemoval,"restoring smart profile");
        check(!backoff.Observe(lid with { CaseOpen=false }) && !backoff.ClosedCase, "late close ignored");
        int attempts=0, next=0;
        var idle=new ReconnectPowerPolicy();
        for(int seconds=0; seconds<2700; seconds++)
        {
            if(seconds<next) continue;
            idle.Result(false); attempts++;
            next=seconds+Math.Max(6,idle.DelaySeconds);
        }
        check(attempts<=14,"45 minute offline replay bounds attempts");
        check(idle.Observe(lid) && idle.CanTry(TimeSpan.Zero,true),"fresh signal after 45 minute silence");
        check(Decide(), "Missing all BLE ads still retries explicitly selected paired target");
        check(Decide(false, true, true, true, true), "Open lid preconnects before earbud removal");
        check(!Decide(true, true, false, true, true), "Known shut case with both earbuds suppresses retries");
        check(Decide(false, true, null, false, true), "One earbud removal immediately requests connection");
        check(!Decide(fallback: false), "Unidentified ad cannot trigger advertisement-based connect");
        check(!Decide(enabled: false), "Disabled auto-connect never retries");
        check(!Decide(busy: true), "In-flight request is never overlapped");
        check(!Decide(applied: true), "Connected session does not repeatedly steal output");
        check(!Decide(target: false), "Missing selected paired target never connects");
        check(!Decide(elapsed: 1), "Retry delay prevents a request storm");
        check(Decide(fresh: false, lid: false, left: true, right: true), "Stale closed-case status cannot permanently block reconnect");
    }
}
