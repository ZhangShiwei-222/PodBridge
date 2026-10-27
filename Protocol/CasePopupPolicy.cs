namespace PodBridge.Protocol;

/// <summary>One popup per opening; tolerate address rotation, rearm after a quiet closed case.</summary>
public sealed class CasePopupPolicy
{
    private DateTimeOffset? _lastSeen, _lastPopup, _lastPacket;
    private bool? _wasOpen;
    private DateTimeOffset? _closedSince;
    private ulong? _device;
    public bool IsStablyClosed => _wasOpen == false;
    private void Advance(DateTimeOffset now)
    {
        if (_closedSince is { } closed && now >= closed.AddMilliseconds(300)) _wasOpen = false;
    }
    public string? DismissReason(DateTimeOffset now)
    {
        Advance(now);
        if (_wasOpen == false) return "lid-closed";
        return _lastSeen is { } seen && now - seen > TimeSpan.FromSeconds(8) ? "case-broadcast-expired" : null;
    }
    public void Reset() { _lastSeen = null; _lastPopup = null; _lastPacket = null; _wasOpen = null; _closedSince = null; _device = null; }
    public bool Observe(ulong device, bool? open, DateTimeOffset received, DateTimeOffset now)
    {
        if (device == 0 || now - received > TimeSpan.FromSeconds(4) || received > now.AddMilliseconds(500)) return false;
        if (_device != device) { Reset(); _device = device; }
        if (_lastPacket is not null && received <= _lastPacket) return false;
        _lastPacket = received;
        if (open is null) return false;
        Advance(received);
        bool quiet = _lastSeen is not null && received - _lastSeen > TimeSpan.FromSeconds(15);
        _lastSeen = received;
        if (open == false)
        {
            _closedSince ??= received;
            if (_wasOpen is null) _wasOpen = false;
            Advance(received);
            return false;
        }
        bool shouldShow = open == true && (_wasOpen != true || quiet)
            && (_wasOpen == false || _lastPopup is null || received - _lastPopup >= TimeSpan.FromSeconds(8));
        _closedSince = null; _wasOpen = true;
        if (shouldShow) _lastPopup = received;
        return shouldShow;
    }
}
