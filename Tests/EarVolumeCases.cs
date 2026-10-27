using PodBridge.Protocol;

namespace PodBridge.Tests;

public static class EarVolumeCases
{
    public static void Run(Action<bool, string> check)
    {
        string container = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        var policy = new EarVolumePolicy { Enabled = true, LoweredVolume = .2 };
        AirPodsReading Reading(int t, bool left, bool right) => new("AirPods 2", 0x200f, 1, -50,
            80, 80, 80, false, false, false, left, right, null, now.AddSeconds(t));
        EarVolumeDecision? Eval(int t, bool left, bool right, double volume = .7, string endpoint = "ears", string session = "music")
            => policy.Evaluate(Reading(t, left, right), container, container, session, endpoint, volume, now.AddSeconds(t), true);
        check(Eval(0, true, true) is null, "Volume: initial sample establishes baseline");
        var lower = Eval(1, false, true);
        check(lower is { Action: EarVolumeAction.Lower, TargetVolume: .2, OriginalVolume: .7 }, "Volume: removal lowers exact endpoint");
        check(EarVolumePolicy.CanApply(lower!, "ears", "music", container, .7), "Volume: matching preflight accepted");
        check(!EarVolumePolicy.CanApply(lower!, "speaker", "music", container, .7), "Volume: different endpoint refused");
        check(!EarVolumePolicy.CanApply(lower!, "ears", "other", container, .7), "Volume: different session refused");
        check(!EarVolumePolicy.CanApply(lower!, "ears", "music", container, .4), "Volume: user volume edit refused");
        check(Eval(2, true, true, .2) is null, "Volume: unconfirmed lower cannot restore");
        lower = Eval(3, false, true);
        check(policy.ConfirmLower(lower!, .2), "Volume: successful lower grants restoration ownership");
        check(Eval(4, true, true, .2) is { Action: EarVolumeAction.Restore, TargetVolume: .7 }, "Volume: reinsertion restores original");
        lower = Eval(5, false, true); policy.ConfirmLower(lower!, .2);
        check(Eval(6, true, true, .35) is null, "Volume: manual volume edit revokes restoration");
        lower = Eval(7, false, true); policy.ConfirmLower(lower!, .2);
        check(Eval(8, true, true, .2, "other") is null, "Volume: output change revokes restoration");
        policy.Reset(); Eval(10, true, true);
        lower = Eval(11, false, true); policy.ConfirmLower(lower!, .2);
        check(Eval(17, true, true, .2) is null, "Volume: stale gap revokes restoration");
        policy.Reset(); Eval(20, true, true);
        lower = Eval(21, false, true); policy.Reset();
        check(!policy.ConfirmLower(lower!, .2), "Volume: late async completion after reset refused");
        policy.RemovalTrigger = EarRemovalTrigger.BothEars;
        Eval(30, true, true);
        check(Eval(31, false, true) is null, "Volume: both-ear trigger ignores single removal");
        lower = Eval(32, false, false); check(lower is not null, "Volume: both-ear removal lowers");
        policy.ConfirmLower(lower!, .2);
        check(Eval(33, true, false, .2) is { Action: EarVolumeAction.Restore }, "Volume: either reinsertion restores with both-ear trigger");
        policy.Reset(); Eval(40, true, true, .1);
        check(Eval(41, false, false, .1) is null, "Volume: never raise already quiet endpoint on removal");

        policy.Reset(); policy.RemovalTrigger = EarRemovalTrigger.EitherEar;
        Eval(50, true, false);
        lower = Eval(51, false, false);
        check(lower is { Action: EarVolumeAction.Lower }, "Volume: single worn ear removal lowers");
        policy.ConfirmLower(lower!, .2);
        check(Eval(52, true, false, .2) is { Action: EarVolumeAction.Restore }, "Volume: single ear reinsertion restores");
        var playback = new AutomationPolicy { Enabled = true, RemovalTrigger = EarRemovalTrigger.BothEars };
        string? Media(int t, bool l, bool r, bool playing) => playback.Evaluate(Reading(t, l, r), container,
            container, "music", playing, now.AddSeconds(t), true);
        Media(0, true, true, true);
        check(Media(1, false, true, true) is null, "Both-ear pause ignores one-ear removal");
        check(Media(2, false, false, true) == "pause", "Both-ear removal pauses"); playback.ConfirmPause("music");
        for (int t = 3; t <= 63; t++) Media(t, false, false, false);
        check(Media(64, true, false, false) is null, "More than 60 seconds both out never resumes");
        playback.Reset(); Media(70, true, true, true); Media(71, false, false, true); playback.ConfirmPause("music");
        check(Media(72, true, false, false) == "play", "Both-ear mode resumes after one ear inserted promptly");
    }
}
