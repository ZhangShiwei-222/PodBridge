using PodBridge.Protocol;
namespace PodBridge.Tests;

public static class CasePopupLifecycleCases
{
    public static void Run(Action<bool,string> check)
    {
        var p = new CasePopupPolicy();
        var t = new DateTimeOffset(2026,10,27,0,0,0,TimeSpan.Zero);
        check(p.Observe(1,true,t,t), "Initial open shows a card");
        p.Observe(1,false,t.AddSeconds(1),t.AddSeconds(1));
        check(p.DismissReason(t.AddSeconds(1.15)) is null, "Close blip has a brief debounce");
        check(p.DismissReason(t.AddSeconds(1.4)) == "lid-closed", "Single close followed by silence closes without another advertisement");
        check(p.Observe(1,true,t.AddSeconds(1.5),t.AddSeconds(1.5)), "Confirmed close permits immediate reopening inside old eight-second cooldown");
        p.Observe(1,false,t.AddSeconds(2),t.AddSeconds(2));
        check(!p.Observe(1,true,t.AddSeconds(2.1),t.AddSeconds(2.1)), "Brief false close does not create a second opening");
        check(p.DismissReason(t.AddSeconds(2.8)) is null, "New open cancels unconfirmed close");
        p.Observe(1,null,t.AddSeconds(3),t.AddSeconds(3));
        check(!p.Observe(1,false,t.AddSeconds(2.9),t.AddSeconds(3)), "Older close cannot override newer earbud-only traffic");
        check(p.DismissReason(t.AddSeconds(3.5)) is null, "Out-of-order close does not arm delayed dismissal");
        p.Observe(1,null,t.AddSeconds(9),t.AddSeconds(9));
        check(p.DismissReason(t.AddSeconds(10.2)) == "case-broadcast-expired", "Unknown lid traffic cannot keep old case-open evidence fresh forever");
        p.Reset();
        check(p.DismissReason(t.AddHours(1)) is null, "Reset does not inherit another window's close");
        check(!p.Observe(0,true,t,t), "Unidentified device cannot arm case lifecycle");
        check(!p.Observe(1,true,t,t.AddSeconds(5)), "Old opening cannot arm a popup");
        check(!p.Observe(1,true,t.AddSeconds(2),t), "Future opening cannot arm a popup");
        check(p.Observe(1,true,t,t), "Rejected observations leave valid initial opening usable");
        p.Observe(1,false,t.AddSeconds(1),t.AddSeconds(1));
        check(p.Observe(2,true,t.AddSeconds(1.1),t.AddSeconds(1.1)), "Different paired device resets pending close");
        check(p.DismissReason(t.AddSeconds(1.8)) is null, "Previous device close cannot dismiss new device popup");
    }
}
