using PodBridge.Protocol;
namespace PodBridge.Tests;
public static class AutoReconnectCases
{
    public static void Run(Action<bool, string> check)
    {
        bool Decide(bool fallback = true, bool fresh = false, bool? lid = null, bool? left = null, bool? right = null,
            bool enabled = true, bool busy = false, bool applied = false, bool target = true, double elapsed = 3)
            => AutoReconnectPolicy.CanStart(enabled, busy, applied, target, fallback, fresh, lid, left, right, TimeSpan.FromSeconds(elapsed));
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
