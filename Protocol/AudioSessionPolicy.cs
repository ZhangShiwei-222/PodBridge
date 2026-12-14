namespace PodBridge.Protocol;

public sealed class AudioSessionPolicy
{
    public string? Headphones { get; private set; }
    public string? Previous { get; private set; }
    public bool Yielding { get; private set; }
    public void Reset() { Previous = Headphones = null; Yielding = false; }
    public void Disconnected(bool smart, bool worn)
    {
        Reset();
        Yielding = smart && worn;
    }
    public void ObservePresence(AirPodsReading r, bool freshOpen)
    {
        if (freshOpen || r is { LeftInCase:true, RightInCase:true }) Yielding = false;
    }
    public static bool CanChange(string? console, string? media, string expected, string target, bool restoring)
        => (console == expected || !restoring && console == target)
        && (media == expected || !restoring && media == target);
    public void Connected(string endpoint, string? previous)
    {
        if (previous == endpoint && Headphones == endpoint) return;
        Yielding = false;
        Headphones = endpoint;
        Previous = previous == endpoint ? null : previous;
    }
    public string? RestoreTarget(string? current, bool available, bool enabled)
        => enabled && available && current != null && current == Headphones ? Previous : null;
    public static bool Suspended(bool locked, DateTimeOffset? until, DateTimeOffset now)
        => locked || until > now;
    public static bool Worn(AirPodsReading? r)
        => r is { LeftInEar:true, LeftInCase:not true } or { RightInEar:true, RightInCase:not true };
    public static AirPodsReading Normalize(AirPodsReading r)
        => r.LeftInCase != true && r.RightInCase != true ? r : r with
        {
            LeftInEar = r.LeftInCase == true ? false : r.LeftInEar,
            RightInEar = r.RightInCase == true ? false : r.RightInEar
        };
}
