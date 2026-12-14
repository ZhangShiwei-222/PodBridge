namespace PodBridge.Protocol;

/// Limit unsolicited requests only for a paired target with a usable identity key.
/// No keep-alive stream, disconnect, radio toggle or pairing change is needed.
public sealed class EarbudPowerPolicy
{
    private DateTimeOffset? _last;
    private bool _open,_outside,_worn,_docked;
    private DateTimeOffset _opportunity;
    public bool Docked => _docked;
    public bool Worn => _worn;
    public void Reset()
    {
        _last=null; _open=_outside=_worn=_docked=false; _opportunity=default;
    }
    public bool Observe(AirPodsReading r, DateTimeOffset now)
    {
        if(r.ReceivedAt<=_last || (now-r.ReceivedAt).TotalSeconds is >8 or < -0.5) return false;
        bool docked=r.LeftInCase==true && r.RightInCase==true;
        bool outside=r.LeftInCase==false || r.RightInCase==false;
        bool worn=AudioSessionPolicy.Worn(r);
        bool open=r.CaseOpen==true;
        bool fresh=_last==null || r.ReceivedAt-_last>TimeSpan.FromSeconds(15);
        bool trigger=(open && !_open && !outside && !_outside) || (outside && !_outside) || (worn && !_worn)
            || (fresh && (open || outside));
        if (docked && r.CaseOpen==false) { trigger=false; _opportunity=default; }
        if (trigger) _opportunity=now.AddSeconds(15);
        _last=r.ReceivedAt;
        _open=open; _outside=outside; _worn=worn; _docked=docked;
        return trigger;
    }
    public bool CanRequest(DateTimeOffset now,bool automatic,bool enabled,bool hasIdentity,bool physical)
    {
        if(!automatic || !enabled || !hasIdentity) return true;
        if (_last==null || now-_last>TimeSpan.FromSeconds(8)) return false;
        if (_docked) return physical && _open;
        return _outside && (physical || now<=_opportunity);
    }
    public bool MayRepeat(bool automatic,bool enabled,bool hasIdentity,DateTimeOffset now)
        => !automatic || !enabled || !hasIdentity || !_docked && _outside && _last!=null
            && now-_last<=TimeSpan.FromSeconds(8) && now<=_opportunity;
    // A single transient removal packet is insufficient to pause a player.
    public static bool ConfirmedIdle(AirPodsReading? reading, DateTimeOffset firstOff, DateTimeOffset now)
        => reading is { LeftInEar:false, RightInEar:false }
            && now-firstOff>=TimeSpan.FromSeconds(5)
            && reading.ReceivedAt-firstOff>=TimeSpan.FromSeconds(2)
            && (now-reading.ReceivedAt).TotalSeconds is >= -0.5 and <= 4;
    public void LostAudio(DateTimeOffset now)
    {
        if(_worn && _last!=null && now-_last<=TimeSpan.FromSeconds(8)) _opportunity=now.AddSeconds(15);
    }
}
