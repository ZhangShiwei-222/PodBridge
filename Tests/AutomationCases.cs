using PodBridge.Protocol;

namespace PodBridge.Tests;

public static class AutomationCases
{
    public static void Run(Action<bool, string> check)
    {
        var policy = new AutomationPolicy();
        var now = DateTimeOffset.UtcNow;
        string device = "{92fe27c1-963e-4c70-86de-f98c968724cb}";
        AirPodsReading Reading(bool? left, bool? right, int seconds) => new("Test", 0, 1, -50,
            80, 80, 80, false, false, false, left, right, false, now.AddSeconds(seconds));
        string? Eval(bool? left, bool? right, int seconds, bool playing = true, string session = "app:a", bool matched = true) =>
            policy.Evaluate(Reading(left, right, seconds), device, device, session, playing, now.AddSeconds(seconds), matched);
        check(!policy.Enabled && Eval(true, true, 0) is null, "自动控制默认关闭");
        policy.Enabled = true;
        check(Eval(true, true, 0) is null, "第一帧仅建立基线");
        check(Eval(false, true, 1) == "pause", "已匹配设备摘下一只耳机产生暂停");
        check(Eval(true, true, 2, false) is null, "未确认暂停成功不恢复播放");
        Eval(false, true, 3);
        policy.ConfirmPause("app:a");
        check(Eval(true, true, 4, false) == "play", "同会话且暂停成功后佩戴恢复播放");
        Eval(false, true, 5);
        policy.ConfirmPause("app:a");
        check(Eval(true, true, 6, false, "app:b") is null, "切换会话后不恢复另一个播放器");
        policy.Reset();
        Eval(true, true, 10);
        Eval(false, true, 11);
        policy.ConfirmPause("app:a");
        check(Eval(true, true, 17, false) is null, "广播中断后不使用旧暂停归属");
        policy.Reset();
        Eval(true, true, 20);
        check(Eval(false, true, 21, matched: false) is null, "广播未与所选设备可信匹配时不控制");
        check(policy.Evaluate(Reading(false, true, 22), device, Guid.NewGuid().ToString(), "app:a", true, now.AddSeconds(22), true) is null,
            "默认音频端点与所选设备不一致时不控制");
        check(policy.Evaluate(Reading(false, true, 22), device, device, "app:a", true, now.AddSeconds(27), true) is null,
            "超过四秒的旧状态拒绝自动控制");
        check(Eval(null, true, 30) is null, "未知入耳状态拒绝自动控制");
        policy.Reset();
        Eval(true, true, 40);
        check(Eval(false, true, 40) is null, "重复时间戳不产生动作");
        check(policy.Evaluate(Reading(false, true, 44), device, device, "app:a", true, now.AddSeconds(40), true) is null,
            "明显未来时间戳拒绝自动控制");
        check(Eval(true, true, 45) is null, "无效状态后重新建立基线");
        policy.Reset();
        Eval(true, false, 50);
        check(Eval(false, false, 51) == "pause", "仅戴左耳后摘下同样暂停");
        policy.ConfirmPause("app:a");
        check(Eval(true, false, 52, false) == "play", "仅戴左耳重新戴入可恢复本程序暂停的会话");
        policy.Reset();
        Eval(false, true, 60);
        check(Eval(false, false, 61) == "pause", "仅戴右耳后摘下同样暂停");
        policy.ConfirmPause("app:a");
        check(Eval(false, true, 62, false) == "play", "仅戴右耳重新戴入可恢复");
        policy.Reset();
        Eval(true, true, 70);
        check(Eval(false, true, 80) == "pause", "十秒安静广播间隔后新鲜摘耳状态仍触发暂停");
        policy.Reset();
        Eval(true, true, 90);
        check(Eval(false, true, 125) is null, "超过三十秒的佩戴基线不能触发暂停");
        policy.Reset();
        Eval(true,false,130);
        check(Eval(false,true,131)==null,"单耳直接换边不中断播放");
        check(Eval(false,false,132)=="pause","换边后摘下最后一只暂停");
        policy.Reset();
        var one = Reading(true,null,140) with { RightInCase=true };
        policy.Evaluate(one,device,device,"app:a",true,one.ReceivedAt,true);
        check(policy.Evaluate(one with {LeftInEar=false,ReceivedAt=one.ReceivedAt.AddSeconds(1)},device,device,"app:a",true,one.ReceivedAt.AddSeconds(1),true)=="pause","单耳在仓且入耳状态未知时另一只摘下能暂停");
        policy.Enabled = false;
        check(Eval(false, true, 46) is null, "关闭设置立即终止自动控制");
    }
}
