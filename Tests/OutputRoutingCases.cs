using PodBridge.Protocol;
namespace PodBridge.Tests;
public static class OutputRoutingCases
{
    public static void Run(Action<bool, string> check)
    {
        var policy = new OutputRoutingPolicy(); var now = DateTimeOffset.UtcNow;
        AirPodsReading Reading(int t, bool l, bool r) => new("test", 0, 1, -50, 80, 80, 80,
            false, false, false, l, r, null, now.AddSeconds(t));
        OutputRouteDecision? Observe(int t, bool l, bool r, string current = "ears", bool matched = true)
            => policy.Observe(Reading(t, l, r), matched, "ears", current, "speaker", now.AddSeconds(t));
        check(Observe(0, true, true) is null, "Output: initial state is only baseline");
        check(Observe(1, false, true) is null, "Output: one ear removal keeps headphone output");
        var decision = Observe(2, false, false);
        check(decision is { From: "ears", To: "speaker", Restore: false }, "Output: both out selects configured speaker");
        check(Observe(3, true, true, "speaker") is null, "Output: unconfirmed switch cannot restore");
        policy.Reset(); Observe(10, true, true); decision = Observe(11, false, false); policy.Confirm(decision!);
        check(Observe(12, true, false, "speaker") is { To: "ears", Restore: true }, "Output: confirmed switch restores on one ear insertion");
        policy.Reset(); Observe(20, true, true); decision = Observe(21, false, false); policy.Confirm(decision!);
        check(Observe(22, true, false, "other-speaker") is null, "Output: user output choice prevents restore");
        policy.Reset(); Observe(30, true, true); decision = Observe(31, false, false); policy.Confirm(decision!);
        check(Observe(38, true, false, "speaker") is null, "Output: stale gap prevents restore");
        policy.Reset(); Observe(40, true, true); decision = Observe(41, false, false); policy.Reset();
        check(!policy.Confirm(decision!), "Output: late result after reset cannot gain ownership");
        check(Observe(42, false, false, matched:false) is null, "Output: unknown device cannot route");
        check(Observe(43, false, false) is null, "Output: initial removed state does not unexpectedly route");
    }
}
