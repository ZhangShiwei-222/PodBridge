namespace PodBridge.Protocol;

public enum EarRemovalTrigger { EitherEar, BothEars }

/// <summary>Side-effect-free policy; successful pauses must be confirmed before resume is armed.</summary>
public sealed class AutomationPolicy
{
    private bool _enabled;
    private EarRemovalTrigger _removalTrigger;
    private bool? _previousReady;
    private int? _previousMask;
    private string? _observedSession, _observedDevice, _pausedSession, _pendingPauseSession;
    private DateTimeOffset? _previousReadingAt, _bothOutSince;
    public string LastReason { get; private set; } = "initial";
    public bool Enabled
    {
        get => _enabled;
        set { if (_enabled != value) Reset(); _enabled = value; }
    }
    public EarRemovalTrigger RemovalTrigger
    {
        get => _removalTrigger;
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            if (_removalTrigger != value) Reset(); _removalTrigger = value;
        }
    }
    public void Reset()
    {
        _previousReady = null; _previousMask = null; _observedSession = null; _observedDevice = null;
        _pausedSession = null; _pendingPauseSession = null;
        _previousReadingAt = null; _bothOutSince = null;
        LastReason = "reset";
    }
    public void ConfirmPause(string sessionId)
    {
        if (Enabled && !string.IsNullOrEmpty(sessionId) && sessionId == _observedSession
            && sessionId == _pendingPauseSession)
        { _pausedSession = sessionId; _pendingPauseSession = null; }
    }
    public string? Evaluate(AirPodsReading reading, string selectedContainerId, string? defaultContainerId,
        string currentSessionId, bool isPlaying, DateTimeOffset now, bool readingMatchesSelectedDevice = false)
    {
        reading = AudioSessionPolicy.Normalize(reading);
        TimeSpan age = now - reading.ReceivedAt;
        bool validIdentity = Guid.TryParse(selectedContainerId, out var selected) && selected != Guid.Empty
            && Guid.TryParse(defaultContainerId, out var output) && output == selected;
        if (!Enabled || !readingMatchesSelectedDevice || !validIdentity || string.IsNullOrEmpty(currentSessionId)
            || age < TimeSpan.FromMilliseconds(-500) || age > TimeSpan.FromSeconds(4)
            || reading.LeftInEar is null || reading.RightInEar is null)
        {
            string reason = !Enabled ? "disabled" : !readingMatchesSelectedDevice ? "identity"
                : !validIdentity ? "output" : string.IsNullOrEmpty(currentSessionId) ? "no-media-session"
                : age > TimeSpan.FromSeconds(4) ? "stale" : age < TimeSpan.FromMilliseconds(-500) ? "future" : "unknown-ear-state";
            Reset(); LastReason = reason; return null;
        }
        bool ready = RemovalTrigger == EarRemovalTrigger.BothEars
            ? reading.LeftInEar == true || reading.RightInEar == true
            : reading.LeftInEar == true && reading.RightInEar == true;
        bool bothOut = reading.LeftInEar == false && reading.RightInEar == false;
        int mask = (reading.LeftInEar == true ? 1 : 0) | (reading.RightInEar == true ? 2 : 0);
        bool changedContext = _observedSession != currentSessionId || _observedDevice != selected.ToString();
        bool resumeGap = _previousReadingAt is not null && reading.ReceivedAt - _previousReadingAt > TimeSpan.FromSeconds(4);
        bool gap = _previousReadingAt is not null && reading.ReceivedAt - _previousReadingAt > TimeSpan.FromSeconds(30);
        // A fresh removal may follow a quiet advertising interval. Keep the
        // worn baseline briefly, while revoking resume ownership after a gap.
        if (resumeGap) { _pausedSession = null; _pendingPauseSession = null; }
        if (changedContext || gap)
        {
            Reset(); _observedSession = currentSessionId; _observedDevice = selected.ToString();
            _previousReady = ready; _previousMask = mask; _previousReadingAt = reading.ReceivedAt;
            _bothOutSince = bothOut ? reading.ReceivedAt : null;
            LastReason = changedContext ? "baseline-context" : "baseline-gap";
            return null;
        }
        if (_previousReadingAt is not null && reading.ReceivedAt <= _previousReadingAt) { LastReason = "same-sample"; return null; }
        _previousReadingAt = reading.ReceivedAt;
        // Check the completed removal interval BEFORE clearing its start on reinsertion.
        if (_bothOutSince is { } removedAt && reading.ReceivedAt - removedAt > TimeSpan.FromSeconds(60))
        { _pausedSession = null; _pendingPauseSession = null; }
        if (bothOut) _bothOutSince ??= reading.ReceivedAt; else _bothOutSince = null;
        bool? previous = _previousReady; _previousReady = ready;
        int previousMask = _previousMask ?? mask; _previousMask = mask;
        bool removed = RemovalTrigger == EarRemovalTrigger.BothEars ? previous == true && !ready : (previousMask & ~mask) != 0 && (mask & ~previousMask) == 0;
        bool inserted = RemovalTrigger == EarRemovalTrigger.BothEars ? previous == false && ready : (mask & ~previousMask) != 0;
        if (removed && isPlaying)
        { _pausedSession = null; _pendingPauseSession = currentSessionId; LastReason = "pause"; return "pause"; }
        if (inserted)
        {
            _pendingPauseSession = null;
            if (!isPlaying && _pausedSession == currentSessionId)
            { _pausedSession = null; LastReason = "resume"; return "play"; }
        }
        if (isPlaying) _pausedSession = null;
        LastReason = !ready ? isPlaying ? "removed-without-worn-baseline" : "removed-paused" : isPlaying ? "worn-playing" : "worn-no-owned-pause";
        return null;
    }
}
