namespace PodBridge.Protocol;

/// <summary>Closed-case silence is not a reconnect trigger. Fresh open/removal bypasses offline backoff.</summary>
public sealed class ReconnectPowerPolicy
{
    private bool _closed;
    private int _failures;
    private (bool? Open, bool? Left, bool? Right)? _lastEvidence;
    public bool ClosedCase => _closed;
    public void Reset() { _closed = false; _failures = 0; _lastEvidence = null; }
    public bool Observe(AirPodsReading reading)
    {
        var evidence = (reading.CaseOpen, reading.LeftInCase, reading.RightInCase);
        if (reading is { CaseOpen: false, LeftInCase: true, RightInCase: true }) _closed = true;
        bool awake = reading.CaseOpen == true || reading.LeftInCase == false || reading.RightInCase == false;
        bool trigger = awake && (_closed || _lastEvidence != evidence);
        if (awake) _closed = false;
        _lastEvidence = evidence;
        if (trigger) _failures = 0;
        return trigger;
    }
    public void Result(bool connected) => _failures = connected ? 0 : Math.Min(6, _failures + 1);
    public bool CanTry(TimeSpan elapsed, bool freshTrigger)
        => !_closed && (freshTrigger || elapsed >= TimeSpan.FromSeconds(_failures == 0 ? 2 : Math.Min(60, 2 * (1 << _failures))));
}
