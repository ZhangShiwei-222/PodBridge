using PodBridge.Protocol;
using PodBridge.Services;

namespace PodBridge.Tests;

public static class AapConfigurationCases
{
    public static void Run(Action<bool, string> check)
    {
        TapConfigurationCases.Run(check);
        var micJob = new AapSavedConfiguration(TransientAapRunner.ReviewedDeviceAddress, DateTimeOffset.Now,
            "auto", true, false, new(null, null, null, null, null), "unused-public-result.json");
        check(MicrophoneUserVerification.Matches(micJob, "auto"), "iPhone observation can verify a sent mode without inventing a device echo");
        check(!MicrophoneUserVerification.Matches(micJob, "left"), "iPhone check must match the original requested mode");
        check(!MicrophoneUserVerification.Matches(micJob with { WriteSent = false }, "auto"), "iPhone check requires an actual send");
        check(!MicrophoneUserVerification.Matches(null, "auto") && !MicrophoneUserVerification.Matches(micJob, "unknown"), "Missing or invalid microphone jobs cannot be verified");
        bool staleCheckRejected = false;
        try { MicrophoneUserVerification.Record(micJob with { ObservedAt = DateTimeOffset.Now.AddDays(-2) }, "auto"); }
        catch (System.IO.InvalidDataException) { staleCheckRejected = true; }
        check(staleCheckRejected, "Stale physical checks are rejected before any file or state writes");
        bool wrongDeviceRejected = false;
        try { MicrophoneUserVerification.Record(micJob with { DeviceAddress = 1 }, "auto"); }
        catch (System.IO.InvalidDataException) { wrongDeviceRejected = true; }
        check(wrongDeviceRejected, "External microphone observations cannot attach another device to this reviewed job");
        check(Convert.ToHexString(AapConfiguration.BuildMicrophoneMode(AapMicrophoneMode.Automatic)) == "0400040009000100000000", "AAP mic auto fixture");
        check(Convert.ToHexString(AapConfiguration.BuildMicrophoneMode(AapMicrophoneMode.Right)) == "0400040009000101000000", "AAP mic right fixture");
        check(Convert.ToHexString(AapConfiguration.BuildMicrophoneMode(AapMicrophoneMode.Left)) == "0400040009000102000000", "AAP mic left fixture");
        bool invalid = false;
        try { AapConfiguration.BuildMicrophoneMode((AapMicrophoneMode)3); } catch (ArgumentOutOfRangeException) { invalid = true; }
        check(invalid, "AAP rejects unknown microphone value before transport");
        check(AapConfiguration.TryParseControl(Convert.FromHexString("0400040009000102000000"), out var report)
            && AapConfiguration.Microphone(report) == AapMicrophoneMode.Left, "AAP exact mic report decoded");
        check(!AapConfiguration.TryParseControl(Convert.FromHexString("0400040031000102000000"), out _), "AAP key opcodes not interpreted as public control");
        check(!AapConfiguration.TryParseControl(Convert.FromHexString("0400040009000102010000"), out _), "AAP malformed microphone reserved bytes rejected");
        check(!AapConfiguration.TryParseControl(Convert.FromHexString("04000400090001020000"), out _), "AAP truncated configuration rejected");
        check(AapConfiguration.TapAction(127) == AapDoubleTapAction.Off && AapConfiguration.TapAction(0) is null, "AAP off value remains distinct from unknown");
        string Good(bool restored, string mic = "left", string observed = "2") => "{\"success\":true,\"driverRestored\":" + (restored ? "true" : "false")
            + ",\"configurationConfirmed\":true,\"stage\":\"complete\",\"protocol\":{\"success\":true,\"operation\":\"set-microphone\",\"confirmed\":true,\"microphone\":\"" + mic
            + "\",\"after\":{\"microphone\":[" + observed + ",0,0,0],\"doubleTapSlots\":[2,3,0,0]}}}";
        var result = AapConfigurationService.ParseResult(Good(true));
        check(result.Success && result.ConfigurationConfirmed && result.Values.Microphone == AapMicrophoneMode.Left, "AAP confirmed report requires restored transport and matching values");
        check(result.Values.FirstTapSlot == AapDoubleTapAction.PlayPause && result.Values.SecondTapSlot == AapDoubleTapAction.NextTrack, "AAP dual slots decoded without inventing side order");
        check(!AapConfigurationService.ParseResult(Good(false)).ConfigurationConfirmed, "AAP restored radio required before completion");
        check(!AapConfigurationService.ParseResult(Good(true, "right")).ConfigurationConfirmed, "AAP requested/observed mismatch not confirmed");
        check(!AapConfigurationService.ParseResult(Good(true, "right")).Success, "AAP apply cannot succeed without confirmed requested value");
        check(!AapConfigurationService.ParseResult(Good(true).Replace("\"confirmed\":true", "\"confirmed\":false")).Success, "AAP outer success flag cannot bypass missing device confirmation");
        var read = AapConfigurationService.ParseResult("{\"success\":true,\"driverRestored\":true,\"stage\":\"complete\",\"configurationConfirmed\":false,\"protocol\":{\"success\":true,\"operation\":\"read-only\",\"confirmed\":false,\"after\":{\"microphone\":[0,0,0,0]}}}");
        check(read.Success && !read.ConfigurationConfirmed && read.Values.Microphone == AapMicrophoneMode.Automatic, "AAP read success does not require configuration-write confirmation");
        check(!AapConfigurationService.ParseResult("{}").Success, "AAP empty result never succeeds");
        check(!result.PersistenceAfterReconnectVerified, "AAP echo does not imply persistence after Windows reconnect");
        const string recovered = """
            {"transactionKind":"PodBridge-AAP-configuration","deviceAddress":"9C:64:8B:93:C7:84","adapterAddress":"34:7D:F6:15:13:0E",
             "stage":"stopped-restored","driverRestored":true,"originalDriverVerified":true,"safeToResumeBluetooth":true,
             "processClosed":true,"metadataCertificateCleanupComplete":true,"temporaryPackageCleanupComplete":true,
             "secureBootUnchanged":true,"noKeysExported":true,"noPairingAttempted":true,"recoveryRequired":false,
             "rebootRequested":false,"rebootPerformed":false,"secureBootAfter":1,
             "afterRestore":{"service":"BTHUSB","inf":"oem111.inf","problemCode":0,"lowerFilters":["ibtusb"]}}
            """;
        check(AapJobHistory.IsRecoveredJob(recovered), "Configuration can be unconfirmed while transport recovery is verified");
        foreach (string flag in new[] { "driverRestored", "originalDriverVerified", "processClosed", "metadataCertificateCleanupComplete", "temporaryPackageCleanupComplete", "secureBootUnchanged" })
            check(!AapJobHistory.IsRecoveredJob(recovered.Replace('"' + flag + "\":true", '"' + flag + "\":false")), "Unverified " + flag + " cannot clear hardware block");
        check(!AapJobHistory.IsRecoveredJob(recovered.Replace("\"rebootRequested\":false", "\"rebootRequested\":true")), "Reboot flag prevents unblocking");
        check(!AapJobHistory.IsRecoveredJob(recovered.Replace("9C:64:8B:93:C7:84", "00:00:00:00:00:01")), "Other peer cannot resolve this device failure");
        check(!AapJobHistory.IsRecoveredJob(recovered.Replace("ibtusb", "other")), "Wrong filter cannot resolve hardware block");
        check(!AapJobHistory.IsRecoveredJob(recovered.Replace("\"secureBootAfter\":1", "\"secureBootAfter\":\"1\"")), "Malformed typed recovery record rejected");
        check(!AapJobHistory.IsRecoveredJob("[]") && !AapJobHistory.IsRecoveredJob("broken"), "Malformed recovery JSON fails closed");
    }
}
