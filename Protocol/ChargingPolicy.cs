using System.IO;
using System.Text.Json;
namespace PodBridge.Protocol;

public sealed record ChargeNotice(string Title,string Text,bool Warning);
public sealed class ChargingPolicy
{
    public sealed class Cycle
    {
        public DateTimeOffset Start {get;set;}
        public int Initial {get;set;}
        public bool Charging {get;set;}
        public bool Sent {get;set;}
        public bool Warned {get;set;}
    }
    private readonly string? _file;
    private Cycle?[] _cycles=new Cycle?[3];
    private readonly DateTimeOffset?[] _suspect=new DateTimeOffset?[2];
    private DateTimeOffset _last;
    private DateTimeOffset? _wearStart;
    private int _leftBase,_rightBase;
    private bool _differenceSent;
    private bool _dirty;
    private DateTimeOffset _lastSave;
    public ChargingPolicy(string? file=null)
    {
        _file=file;
        if(file==null || !File.Exists(file)) return;
        try
        {
            if(new FileInfo(file).Length<=4096 && JsonSerializer.Deserialize<Cycle?[]>(File.ReadAllBytes(file)) is {Length:3} cycles)
                _cycles=cycles;
        }
        catch(Exception e) when(e is IOException or JsonException or UnauthorizedAccessException) { }
    }
    public void Flush()
    {
        if(!_dirty || _file==null) return;
        try
        {
            File.WriteAllBytes(_file+".tmp",JsonSerializer.SerializeToUtf8Bytes(_cycles));
            File.Move(_file+".tmp",_file,true); _dirty=false;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) { }
    }
    public ChargeNotice? Observe(AirPodsReading r,ulong? selected,UserSettings options,DateTimeOffset now)
    {
        var t=r.ReceivedAt;
        if(selected is not >0 || r.BoundDeviceAddress!=selected || t<=_last || r.BatteryResolutionPercent!=1
            || (now-t).TotalSeconds is >8 or < -0.5) return null;
        bool gap=t-_last>TimeSpan.FromMinutes(3);
        _last=t;
        int target=Math.Clamp(options.ChargeTarget,80,100);
        List<string>? complete=null,warning=null;
        void Check(int index,string name,int? level,bool? docked,bool charging,bool peerCharged)
        {
            var c=_cycles[index];
            if (c!=null && (t<c.Start || t-c.Start>TimeSpan.FromHours(18)))
            { c=_cycles[index]=null; _dirty=true; }
            if(index<2 && (charging || docked!=true || gap || level==null || r.CaseBattery is not >=20)) _suspect[index]=null;
            if (level is not (>=0 and <=100) || docked==null) return;
            int value=level.Value;
            if (c!=null && value>=target && c.Initial<target && !c.Sent && (c.Charging || value-c.Initial>=3))
            {
                c.Sent=true; _dirty=true;
                if(options.NotifyCharged) (complete??=new()).Add($"{name} {value}%");
            }
            if(docked!=true)
            {
                if(c!=null) { _cycles[index]=null; _dirty=true; }
                return;
            }
            if(c==null || c.Sent && value<=target-5 && charging)
            {
                c=_cycles[index]=new Cycle{Start=t,Initial=value,Charging=charging}; _dirty=true;
            }
            if(charging && !c.Charging) { c.Charging=true; _dirty=true; }
            if(index==2 || c.Warned || !options.CheckCharging || charging || value>=80 || r.CaseBattery is not >=20 || !peerCharged || value>c.Initial+1)
            {
                if (index<2) _suspect[index]=null;
                return;
            }
            _suspect[index]??=t;
            if(t-c.Start<TimeSpan.FromMinutes(10) || t-_suspect[index]!.Value<TimeSpan.FromSeconds(2)) return;
            c.Warned=true; _dirty=true;
            (warning??=new()).Add($"{name}仍为 {value}%，请检查是否放好");
        }
        Check(0,"左耳",r.LeftBattery,r.LeftInCase,r.LeftCharging,r.RightInCase==true && (r.RightCharging || r.RightBattery>=95));
        Check(1,"右耳",r.RightBattery,r.RightInCase,r.RightCharging,r.LeftInCase==true && (r.LeftCharging || r.LeftBattery>=95));
        Check(2,"充电仓",r.CaseBattery,r.CaseCharging,r.CaseCharging,false);
        if(gap) _wearStart=null;
        if(r.LeftInEar!=true || r.RightInEar!=true || r.LeftInCase!=false || r.RightInCase!=false ||
            r.LeftCharging || r.RightCharging || r.LeftBattery==null || r.RightBattery==null)
        { _wearStart=null; if(r.LeftInCase==true && r.RightInCase==true) _differenceSent=false; }
        else
        {
            if(_wearStart==null)
            { _wearStart=t; _leftBase=r.LeftBattery.Value; _rightBase=r.RightBattery.Value; }
            int l=_leftBase-r.LeftBattery.Value, right=_rightBase-r.RightBattery.Value;
            if(options.NotifyDrainDifference && !_differenceSent && t-_wearStart>=TimeSpan.FromMinutes(30)
                && l>=0 && right>=0 && Math.Abs(l-right)>=15)
            {
                _differenceSent=true;
                (warning??=new()).Add($"同时佩戴期间，{(l>right?"左":"右")}耳多耗了 {Math.Abs(l-right)} 个百分点");
            }
        }
        if(_dirty && (complete!=null || warning!=null || t-_lastSave>=TimeSpan.FromSeconds(15)))
        { Flush(); _lastSave=t; }
        if(warning!=null) return new(_differenceSent && _wearStart!=null?"左右耳耗电差异较大":"耳机可能未充上电",string.Join(" · ",warning),true);
        return complete==null?null:new(target==100?"充电完成":"已达到目标电量",string.Join(" · ",complete),false);
    }
}
