using System.Text.Json;
using System.Text.Json.Nodes;
using PodBridge.Protocol;
using PodBridge.Services;

namespace PodBridge.Tests;

public static class TapConfigurationCases
{
    public static void Run(Action<bool, string> check)
    {
        const string equal = """
            {"success":true,"driverRestored":true,"stage":"complete","configurationConfirmed":true,
             "protocol":{"success":true,"operation":"set-double-tap","confirmed":true,"writeSent":true,
              "doubleTapWriteSent":true,"doubleTapSlotsConfirmed":true,"doubleTapSideMappingVerified":false,
              "tapLeft":"next","tapRight":"next","firstTapIsRight":true,"after":{"doubleTapSlots":[3,3,0,0]}}}
            """;
        string Changed(string source, string name, JsonNode? value, bool protocol = true)
        {
            var node = JsonNode.Parse(source)!;
            (protocol ? node["protocol"]! : node)[name] = value;
            return node.ToJsonString();
        }
        string Slots(string source, params int[] values)
        {
            var node = JsonNode.Parse(source)!;
            node["protocol"]!["after"]!["doubleTapSlots"] = JsonSerializer.SerializeToNode(values);
            return node.ToJsonString();
        }
        var confirmedEqual = AapConfigurationService.ParseResult(equal);
        check(confirmedEqual.Success && confirmedEqual.ConfigurationConfirmed && confirmedEqual.TapSlotsConfirmed
            && confirmedEqual.TapWriteSent, "Equal tap actions can be confirmed without claiming wire-slot side order");
        string asymmetric = Slots(Changed(equal, "tapLeft", JsonValue.Create("previous")), 3, 4, 0, 0);
        var uncalibrated = AapConfigurationService.ParseResult(asymmetric);
        check(uncalibrated.TapSlotsConfirmed && !uncalibrated.ConfigurationConfirmed && !uncalibrated.Success,
            "Asymmetric echoed slots remain unconfirmed until intended side mapping is verified");
        check(AapConfigurationService.ParseResult(Changed(asymmetric, "doubleTapSideMappingVerified", JsonValue.Create(true))).ConfigurationConfirmed,
            "Verified first-right mapping matches requested asymmetric sides");
        string firstLeft = Slots(Changed(asymmetric, "firstTapIsRight", JsonValue.Create(false)), 4, 3, 0, 0);
        check(AapConfigurationService.ParseResult(Changed(firstLeft, "doubleTapSideMappingVerified", JsonValue.Create(true))).ConfigurationConfirmed,
            "Verified first-left mapping matches requested asymmetric sides");
        foreach (string flag in new[] { "success", "confirmed", "writeSent", "doubleTapWriteSent", "doubleTapSlotsConfirmed" })
        {
            var result = AapConfigurationService.ParseResult(Changed(equal, flag, JsonValue.Create(false)));
            check(!result.Success && !result.ConfigurationConfirmed, "Tap apply rejects missing protocol " + flag);
            var missing = JsonNode.Parse(equal)!;
            missing["protocol"]!.AsObject().Remove(flag);
            check(!AapConfigurationService.ParseResult(missing.ToJsonString()).ConfigurationConfirmed,
                "Tap apply requires explicit protocol " + flag + " rather than assuming it when absent");
        }
        foreach (string flag in new[] { "success", "driverRestored", "configurationConfirmed" })
            check(!AapConfigurationService.ParseResult(Changed(equal, flag, JsonValue.Create(false), false)).ConfigurationConfirmed,
                "Tap confirmation requires outer " + flag);
        check(!AapConfigurationService.ParseResult(Changed(equal, "stage", JsonValue.Create("stopped-restored"), false)).ConfigurationConfirmed,
            "Recovered transport alone does not establish a confirmed tap apply");
        check(!AapConfigurationService.ParseResult(Changed(equal, "firstTapIsRight", null)).TapSlotsConfirmed,
            "Missing slot mapping cannot accidentally use a default order");
        check(!AapConfigurationService.ParseResult(Changed(equal, "tapLeft", JsonValue.Create("unsupported"))).ConfigurationConfirmed,
            "Unknown requested tap action cannot be confirmed by an echo");
        check(!AapConfigurationService.ParseResult(Slots(equal, 3, 4, 0, 0)).TapSlotsConfirmed,
            "Wrong echoed action does not confirm the requested equal actions");
        foreach (int[] malformed in new[] { new[] { 3, 3, 1, 0 }, new[] { 3, 3, 0, 1 }, new[] { 3, 3, 0 }, new[] { 3, 3, 0, 0, 0 }, new[] { 255, 3, 0, 0 } })
            check(!AapConfigurationService.ParseResult(Slots(equal, malformed)).TapSlotsConfirmed,
                "Malformed or unsupported tap report cannot establish configuration confirmation");

        var job = new AapSavedConfiguration(123, DateTimeOffset.Now, null, true, false,
            new(null, null, null, null, null), "unused-public-test-result.json", "next", "previous", true, true, false);
        check(TapUserVerification.Matches(job, "next", "previous", true), "Physical test may verify a sent configuration lacking native echoes");
        check(!TapUserVerification.Matches(job with { TapWriteSent = false }, "next", "previous", true), "Physical feedback cannot confirm an unsent tap configuration");
        check(!TapUserVerification.Matches(job, "previous", "next", true), "Physical feedback cannot attach to reversed desired sides");
        check(!TapUserVerification.Matches(job, "next", "previous", false), "Physical feedback cannot attach to a different slot mapping");
        check(!TapUserVerification.Matches(job with { FirstTapIsRight = null }, "next", "previous", true), "Physical feedback requires an explicit originating slot mapping");
        check(!TapUserVerification.Matches(null, "next", "next", true), "Physical feedback requires an originating configuration job");

        var settings = new UserSettings { AapMicrophoneMode = "left", AapTapLeft = "next", AapTapRight = "previous", AapFirstTapIsRight = false };
        var leftProfile = HeadphonePreferences.Capture(settings);
        new HeadphonePreferences { AapMicrophoneMode = "right", AapTapLeft = "off", AapTapRight = "siri", AapFirstTapIsRight = true }.Apply(settings);
        check(settings.AapMicrophoneMode == "right" && settings.AapTapLeft == "off" && settings.AapTapRight == "siri" && settings.AapFirstTapIsRight,
            "Second device independently applies microphone and both tap actions");
        leftProfile.Apply(settings);
        check(settings.AapMicrophoneMode == "left" && settings.AapTapLeft == "next" && settings.AapTapRight == "previous" && !settings.AapFirstTapIsRight,
            "First device retains its independent microphone, tap actions and slot mapping after switching devices");
        new HeadphonePreferences { AapMicrophoneMode = "invalid", AapTapLeft = "triple", AapTapRight = "unknown" }.Apply(settings);
        check(settings.AapMicrophoneMode == "auto" && settings.AapTapLeft == "next" && settings.AapTapRight == "next",
            "Malformed persisted preferences fall back to supported microphone and tap choices");
        new HeadphonePreferences { AapTapLeft = "play-pause", AapTapRight = "off" }.Apply(settings);
        check(settings.AapTapLeft == "play-pause" && settings.AapTapRight == "off", "Valid persisted play-pause and off choices survive sanitization");
    }
}
