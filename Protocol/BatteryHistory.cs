using System.IO;
using System.Text.Json;
namespace PodBridge.Protocol;

public sealed partial class BatteryHistory
{
    public sealed record Point(DateTimeOffset At,int? Left,int? Right,int? Case,bool LDrain,bool RDrain,bool? LWorn=null,bool? RWorn=null);
    private readonly List<Point> _points = new();
    private readonly string? _path;
    private DateTimeOffset _saved;
    private bool _dirty;
    public IReadOnlyList<Point> Points => _points;
    public void Flush()
    {
        if (_path==null || !_dirty) return;
        try
        {
            using (var stream=File.Create(_path+".tmp")) JsonSerializer.Serialize(stream,_points);
            File.Move(_path+".tmp",_path,true);
            _dirty=false;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) { }
    }
    public BatteryHistory(string? path = null)
    {
        _path=path;
        if (path == null) return;
        try
        {
            if (new FileInfo(path) is { Exists:true, Length:<8000000 })
                _points.AddRange((JsonSerializer.Deserialize<Point[]>(File.ReadAllBytes(path)) ?? Array.Empty<Point>())
                    .Where(p=>p!=null && p.At<=DateTimeOffset.Now && p.At>DateTimeOffset.Now.AddDays(-14)).OrderBy(p=>p.At).TakeLast(24000));
        }
        catch(Exception e) when(e is IOException or JsonException or UnauthorizedAccessException) { }
    }
    public bool Observe(AirPodsReading r,ulong? selected,DateTimeOffset now)
    {
        if (selected is not >0 || r.BoundDeviceAddress!=selected || (now-r.ReceivedAt).TotalSeconds is >8 or < -0.5
            || (r.LeftBattery ?? r.RightBattery ?? r.CaseBattery) is null) return false;
        var exact = r.BatteryResolutionPercent==1;
        var p = new Point(r.ReceivedAt,r.LeftBattery,r.RightBattery,r.CaseBattery,
            exact && !r.LeftCharging && r.LeftInCase==false, exact && !r.RightCharging && r.RightInCase==false,
            r.LeftInCase==true || r.LeftCharging ? false : r.LeftInEar,
            r.RightInCase==true || r.RightCharging ? false : r.RightInEar);
        if (_points.LastOrDefault() is { } last && (p.At<=last.At ||
            (p.At-last.At).TotalMinutes<1 && p.LDrain==last.LDrain && p.RDrain==last.RDrain && p.Case==last.Case && p.LWorn==last.LWorn && p.RWorn==last.RWorn)) return false;
        if(_points.Count>0 && p.At-_points[^1].At<TimeSpan.FromSeconds(4))
        {
            if(_points.Count>1 && p.At-_points[^2].At<TimeSpan.FromSeconds(30)) _points.RemoveAt(_points.Count-1);
        }
        _points.Add(p);
        int skip=0;
        var first=now.AddDays(-14);
        while(skip<_points.Count && _points[skip].At<first) skip++;
        skip=Math.Max(skip,_points.Count-24000);
        if(skip>0) _points.RemoveRange(0,skip);
        _dirty=true;
        if (_path!=null && now-_saved>=TimeSpan.FromMinutes(3)) { Flush(); _saved=now; }
        return true;
    }
    public int? Minutes(bool left)
    {
        if (_points.LastOrDefault() is not {} current) return null;
        int? Level(Point p)=>left?p.Left:p.Right;
        if (Level(current) is not int end) return null;
        var first=current;
        for(int i=_points.Count-1;i>=0;i--)
        {
            var p=_points[i];
            if (!(left?p.LDrain:p.RDrain) || Level(p) is not int n || n < Level(first)
                || (first.At-p.At).TotalMinutes>3 || (current.At-p.At).TotalMinutes>90) break;
            first=p;
        }
        if (!(left?current.LDrain:current.RDrain)) return null;
        int drop=Level(first)!.Value-end;
        double elapsed=(current.At-first.At).TotalMinutes;
        if (drop<5 || elapsed<15 || elapsed/drop is <0.3 or >10) return null;
        return (int)Math.Round(end*elapsed/drop);
    }
    public string Estimate(AirPodsReading r)
    {
        string Side(bool left,bool charging,int? value,bool? inCase)
        {
            if (charging) return "充电中";
            if (value==null || inCase!=false || r.BatteryResolutionPercent!=1) return "—";
            if (Minutes(left) is not int m) return "采集中";
            return m<60 ? $"约 {m} 分钟" : $"约 {m/60} 小时 {m%60} 分钟";
        }
        return $"左耳  {Side(true,r.LeftCharging,r.LeftBattery,r.LeftInCase)}     右耳  {Side(false,r.RightCharging,r.RightBattery,r.RightInCase)}";
    }
    public string Summary()
    {
        string P(int? level)=>level.HasValue ? level+"%" : "—";
        return _points.Count==0 ? "尚无记录" : string.Join(Environment.NewLine,_points.TakeLast(6).Reverse()
            .Select(p=>$"{p.At.LocalDateTime:MM-dd HH:mm}     左耳 {P(p.Left)}     右耳 {P(p.Right)}     充电仓 {P(p.Case)}"));
    }
}
