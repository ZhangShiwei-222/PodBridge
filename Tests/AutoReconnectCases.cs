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
        check(backoff.Observe(lid), "first open");
        for(int i=0;i<8;i++) backoff.Result(false);
        check(backoff.AllowBackground(false) && !backoff.AllowBackground(true),"smart yields while offline");
        check(!backoff.CanTry(TimeSpan.FromMinutes(4),false) && backoff.CanTry(TimeSpan.FromMinutes(5),false),"bounded offline traffic");
        check(!backoff.Observe(lid with { ReceivedAt=now.AddSeconds(1) }),"continuous open does not reset");
        check(backoff.Observe(lid with { ReceivedAt=now.AddSeconds(46) }) && backoff.CanTry(TimeSpan.Zero,true),"same lid evidence after silence bypasses delay");
        check(backoff.AllowBackground(true),"new opening wakes smart mode");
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
