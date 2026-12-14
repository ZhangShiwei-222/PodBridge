namespace PodBridge.Protocol;

// One physical interaction can span several Windows requests. Only feed verified BLE readings.
public sealed class ConnectionTiming
{
    public const int CloseGraceMs = 850;
    private DateTimeOffset? _started, _removed, _request, _last;
    public DateTimeOffset? ClosedAt { get; private set; }
    public void Reset() { _started = _removed = _request = _last = ClosedAt = null; }
    public bool Observe(AirPodsReading r)
    {
        var at = r.ReceivedAt;
        if (at <= _last) return false;
        bool quiet = _last.HasValue && at - _last.Value > TimeSpan.FromSeconds(15);
        _last = at;
        if (r is { CaseOpen:false, LeftInCase:true, RightInCase:true })
        {
            ClosedAt ??= at;
            return false;
        }
        bool outOfCase = r.LeftInCase == false || r.RightInCase == false;
        if (!outOfCase && r.CaseOpen != true) return false;
        ClosedAt = null;
        if (!_started.HasValue || quiet)
        { _started = at; _removed = _request = null; }
        if (!outOfCase || _removed.HasValue) return false;
        _removed = at;
        return true;
    }
    public bool ConfirmClosed(DateTimeOffset? candidate, DateTimeOffset now)
        => candidate is { } since && ClosedAt == since && now >= since.AddMilliseconds(CloseGraceMs);
    public void Requested(DateTimeOffset at) => _request ??= at;
    public string Summary(DateTimeOffset now)
    {
        long Ms(DateTimeOffset? time) => time.HasValue ? (long)(now-time.Value).TotalMilliseconds : -1;
        return $"signalMs={Ms(_started)} removalMs={Ms(_removed)} requestMs={Ms(_request)}";
    }
}
