namespace PodBridge.Protocol;

public sealed record OutputRouteDecision(string From, string To, bool Restore, long Token);

/// <summary>Owns only confirmed automatic switches; a manual output change revokes restoration.</summary>
public sealed class OutputRoutingPolicy
{
    private bool? _wasOut;
    private DateTimeOffset? _at;
    private string? _home, _alternate;
    private bool _away;
    private OutputRouteDecision? _pending;
    private long _token;
    public bool IsAway => _away;
    public bool OwnsOutput(string? outputId) => _away && outputId == _alternate;
    public void Reset() { _wasOut = null; _at = null; _home = _alternate = null; _away = false; _pending = null; ++_token; }
    public bool Confirm(OutputRouteDecision decision)
    {
        if (_pending != decision) return false;
        _pending = null; _away = !decision.Restore; return true;
    }
    public OutputRouteDecision? Observe(AirPodsReading reading, bool identified, string headphoneEndpoint,
        string currentOutput, string alternate, DateTimeOffset now)
    {
        reading = AudioSessionPolicy.Normalize(reading);
        TimeSpan age = now - reading.ReceivedAt;
        if (!identified || age > TimeSpan.FromSeconds(4) || age < TimeSpan.FromMilliseconds(-500)
            || reading.LeftInEar is null || reading.RightInEar is null || string.IsNullOrEmpty(headphoneEndpoint)
            || string.IsNullOrEmpty(alternate) || headphoneEndpoint == alternate || string.IsNullOrEmpty(currentOutput))
        { Reset(); return null; }
        bool outNow = reading.LeftInEar == false && reading.RightInEar == false;
        bool invalidated = _home != headphoneEndpoint || _alternate != alternate
            || _away && currentOutput != alternate || _at is { } previous && reading.ReceivedAt - previous > TimeSpan.FromSeconds(4);
        if (invalidated || _wasOut is null)
        { Reset(); _home = headphoneEndpoint; _alternate = alternate; _wasOut = outNow; _at = reading.ReceivedAt; return null; }
        if (_at is { } at && reading.ReceivedAt <= at) return null;
        bool previouslyOut = _wasOut.Value; _wasOut = outNow; _at = reading.ReceivedAt;
        if (!previouslyOut && outNow && !_away && currentOutput == headphoneEndpoint)
            return _pending = new(currentOutput, alternate, false, ++_token);
        if (previouslyOut && !outNow && _away && currentOutput == alternate)
            return _pending = new(currentOutput, headphoneEndpoint, true, ++_token);
        return null;
    }
}
