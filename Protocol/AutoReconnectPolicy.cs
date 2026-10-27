namespace PodBridge.Protocol;

/// <summary>Presence ads accelerate connection; missing ads must not disable an authorized paired-device retry.</summary>
public static class AutoReconnectPolicy
{
    public static bool CanStart(bool enabled, bool busy, bool outputApplied, bool hasTarget,
        bool backgroundFallback, bool identifiedFresh, bool? caseOpen, bool? leftInCase, bool? rightInCase,
        TimeSpan sinceAttempt)
    {
        if (!enabled || busy || outputApplied || !hasTarget || sinceAttempt < TimeSpan.FromSeconds(2)) return false;
        if (identifiedFresh && caseOpen == false && leftInCase == true && rightInCase == true) return false;
        return backgroundFallback || identifiedFresh && (caseOpen == true || leftInCase == false || rightInCase == false);
    }
}
