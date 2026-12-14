namespace PodBridge.Protocol;

/// <summary>Closed-case silence is not a reconnect trigger. Fresh open/removal bypasses offline backoff.</summary>
public sealed class ReconnectPowerPolicy
{
    private bool _closed;
    private int _failures;
    private DateTimeOffset? _lastAt;
    public bool Offline => _failures >= 3;
    public int DelaySeconds => _failures switch { 0 => 2, 1 => 4, 2 => 8, 3 => 30, 4 => 90, _ => 300 };
    private (bool? Open, bool? Left, bool? Right)? _lastEvidence;
    public bool ClosedCase => _closed;
    public void Reset() { _closed = false; _failures = 0; _lastEvidence = null; _lastAt = null; }
    public bool Observe(AirPodsReading reading)
    {
        if (_lastAt is { } at && reading.ReceivedAt < at) return false;
        bool returned = _lastAt.HasValue && reading.ReceivedAt - _lastAt.Value > TimeSpan.FromSeconds(15);
        _lastAt = reading.ReceivedAt;
        var evidence = (reading.CaseOpen, reading.LeftInCase, reading.RightInCase);
        if (reading is { CaseOpen: false, LeftInCase: true, RightInCase: true }) _closed = true;
        bool awake = reading.CaseOpen == true || reading.LeftInCase == false || reading.RightInCase == false;
        bool trigger = awake && (_closed || returned || _lastEvidence != evidence);
        if (awake) _closed = false;
        _lastEvidence = evidence;
        if (trigger) _failures = 0;
        return trigger;
    }
    public bool AllowBackground(bool smart) => !_closed && (!smart || !Offline);
    public void ClearFailures() => _failures = 0;
    public void Result(bool connected) => _failures = connected ? 0 : Math.Min(6, _failures + 1);
    public bool CanTry(TimeSpan elapsed, bool freshTrigger)
        => !_closed && (freshTrigger || elapsed >= TimeSpan.FromSeconds(DelaySeconds));
}
