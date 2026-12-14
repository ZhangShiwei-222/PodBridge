namespace PodBridge.Protocol;

public enum EarVolumeAction { Lower, Restore }
public sealed record EarVolumeDecision(EarVolumeAction Action, double TargetVolume, double OriginalVolume,
    string EndpointId, string SessionId, string ContainerId, long RequestId);

/// <summary>Pure decisions only. Volume is a scalar 0..1. Caller must revalidate context and current
/// endpoint volume immediately before applying a decision, then confirm a successful lower.
/// Invalid/stale identity or user volume edits revoke ownership rather than restoring over them.</summary>
public sealed class EarVolumePolicy
{
    private bool _enabled;
    private EarRemovalTrigger _trigger;
    private double _loweredVolume = .20;
    private string? _session, _endpoint, _container;
    private bool? _previousReady;
    private int? _previousMask;
    private DateTimeOffset? _readingAt;
    private EarVolumeDecision? _pendingLower, _ownedLower;
    private double? _appliedVolume;
    private long _nextRequest;
    public const double VolumeTolerance = .005;
    public bool Enabled { get => _enabled; set { if (_enabled != value) Reset(); _enabled = value; } }
    public EarRemovalTrigger RemovalTrigger
    {
        get => _trigger;
        set { if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value)); if (_trigger != value) Reset(); _trigger = value; }
    }
    public double LoweredVolume
    {
        get => _loweredVolume;
        set { if (!ValidVolume(value)) throw new ArgumentOutOfRangeException(nameof(value)); if (_loweredVolume != value) Reset(); _loweredVolume = value; }
    }
    public void Reset()
    {
        _session = _endpoint = _container = null; _previousReady = null; _previousMask = null; _readingAt = null;
        _pendingLower = _ownedLower = null; _appliedVolume = null;
        // Never reuse a token across resets; an asynchronous completion can arrive late.
        ++_nextRequest;
    }
    public bool ConfirmLower(EarVolumeDecision decision, double appliedVolume)
    {
        if (!Enabled || decision.Action != EarVolumeAction.Lower || _pendingLower != decision
            || _previousReady != false || !ValidVolume(appliedVolume)
            || Math.Abs(appliedVolume - decision.TargetVolume) > VolumeTolerance) return false;
        _ownedLower = decision; _appliedVolume = appliedVolume; _pendingLower = null;
        return true;
    }
    public EarVolumeDecision? Evaluate(AirPodsReading reading, string selectedContainerId, string? defaultContainerId,
        string currentSessionId, string endpointId, double currentVolume, DateTimeOffset now, bool readingMatchesSelectedDevice = false)
    {
        reading = AudioSessionPolicy.Normalize(reading);
        TimeSpan age = now - reading.ReceivedAt;
        bool identity = Guid.TryParse(selectedContainerId, out Guid selected) && selected != Guid.Empty
            && Guid.TryParse(defaultContainerId, out Guid output) && output == selected;
        if (!Enabled || !identity || !readingMatchesSelectedDevice || string.IsNullOrWhiteSpace(currentSessionId)
            || string.IsNullOrWhiteSpace(endpointId) || !ValidVolume(currentVolume)
            || age < TimeSpan.FromMilliseconds(-500) || age > TimeSpan.FromSeconds(4)
            || reading.LeftInEar is null || reading.RightInEar is null)
        { Reset(); return null; }
        bool ready = RemovalTrigger == EarRemovalTrigger.BothEars
            ? reading.LeftInEar == true || reading.RightInEar == true
            : reading.LeftInEar == true && reading.RightInEar == true;
        bool contextChanged = _session != currentSessionId || _endpoint != endpointId || _container != selected.ToString();
        int mask = (reading.LeftInEar == true ? 1 : 0) | (reading.RightInEar == true ? 2 : 0);
        bool gap = _readingAt is { } previousAt && reading.ReceivedAt - previousAt > TimeSpan.FromSeconds(4);
        if (contextChanged || gap)
        {
            Reset(); _session = currentSessionId; _endpoint = endpointId; _container = selected.ToString();
            _previousReady = ready; _previousMask = mask; _readingAt = reading.ReceivedAt; return null;
        }
        // Check current volume even for a repeated BLE sample: the user can edit volume between ads.
        if (_appliedVolume is { } ours && Math.Abs(currentVolume - ours) > VolumeTolerance)
        { _ownedLower = null; _appliedVolume = null; }
        if (_pendingLower is { } pending && Math.Abs(currentVolume - pending.OriginalVolume) > VolumeTolerance)
            _pendingLower = null;
        if (_readingAt is { } last && reading.ReceivedAt <= last) return null;
        _readingAt = reading.ReceivedAt;
        bool? previous = _previousReady; _previousReady = ready;
        int previousMask = _previousMask ?? mask; _previousMask = mask;
        bool removed = RemovalTrigger == EarRemovalTrigger.BothEars ? previous == true && !ready : (previousMask & ~mask) != 0 && (mask & ~previousMask) == 0;
        bool inserted = RemovalTrigger == EarRemovalTrigger.BothEars ? previous == false && ready : (mask & ~previousMask) != 0;
        if (removed)
        {
            _pendingLower = null;
            if (currentVolume <= LoweredVolume + VolumeTolerance) return null;
            return _pendingLower = new(EarVolumeAction.Lower, LoweredVolume, currentVolume,
                endpointId, currentSessionId, selected.ToString(), ++_nextRequest);
        }
        if (inserted)
        {
            _pendingLower = null;
            var owned = _ownedLower; double? applied = _appliedVolume;
            _ownedLower = null; _appliedVolume = null;
            if (owned is not null && applied is not null && Math.Abs(currentVolume - applied.Value) <= VolumeTolerance)
                return new(EarVolumeAction.Restore, owned.OriginalVolume, applied.Value,
                    endpointId, currentSessionId, selected.ToString(), ++_nextRequest);
        }
        return null;
    }
    public static bool CanApply(EarVolumeDecision decision, string endpointId, string sessionId,
        string? currentContainerId, double currentVolume)
        => ValidVolume(currentVolume) && endpointId == decision.EndpointId && sessionId == decision.SessionId
        && Guid.TryParse(currentContainerId, out var actual) && actual != Guid.Empty
        && Guid.TryParse(decision.ContainerId, out var expected) && actual == expected
        && Math.Abs(currentVolume - decision.OriginalVolume) <= VolumeTolerance;
    private static bool ValidVolume(double value) => double.IsFinite(value) && value >= 0 && value <= 1;
}
