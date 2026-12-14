namespace PodBridge.Protocol;

public sealed partial class BatteryHistory
{
    public sealed record Statistics(double Usage,double LeftWear,double RightWear,double? LeftRate,double? RightRate)
    {
        public static string Duration(double? minutes)
        {
            if (minutes is not >0) return "—";
            int n=(int)Math.Round(minutes.Value);
            return n>=60 ? $"{n/60} 小时 {n%60} 分" : n>0 ? $"{n} 分钟" : "不足 1 分钟";
        }
        public string Total => Duration(Usage);
        public string Left => Duration(LeftWear);
        public string Right => Duration(RightWear);
        public string LeftSpeed => Speed(LeftRate);
        public string RightSpeed => Speed(RightRate);
        public string LeftLife => Duration(6000/LeftRate);
        public string RightLife => Duration(6000/RightRate);
        private static string Speed(double? rate) => rate==null ? "采集中" : $"{rate:0.0}% / 小时";
        public string Difference => LeftRate is double l && RightRate is double r
            ? Math.Abs(l-r)<1 ? "左右耳耗电接近" : $"{(l>r?"左":"右")}耳每小时多耗约 {Math.Abs(l-r):0.0} 个百分点"
            : "连续佩戴且电量下降后可比较左右耳";
    }

    public Statistics Stats(DateTimeOffset start, DateTimeOffset end)
    {
        double usage=0,l=0,r=0;
        for(int i=1;i<_points.Count;i++)
        {
            var a=_points[i-1]; var b=_points[i];
            if (a.At>=end) break;
            if (b.At<=start || b.At-a.At>TimeSpan.FromMinutes(3)) continue;
            double span=((b.At>end?end:b.At)-(a.At<start?start:a.At)).TotalMinutes;
            if (span<=0) continue;
            bool left=a.LWorn==true && b.LWorn!=null;
            bool right=a.RWorn==true && b.RWorn!=null;
            if (left || right) usage+=span;
            if (left) l+=span;
            if (right) r+=span;
        }
        return new(usage,l,r,Rate(true),Rate(false));
        double? Rate(bool left)
        {
            Point? first=null, last=null;
            double minutes=0,drop=0;
            int Level(Point v)=>(left?v.Left:v.Right)!.Value;
            void Finish()
            {
                if(first!=null && last!=null)
                {
                    var span=(last.At-first.At).TotalMinutes;
                    int diff=Level(first)-Level(last);
                    if(span>=15 && diff>=5 && span/diff is >=.3 and <=10)
                    { minutes+=span; drop+=diff; }
                }
                first=last=null;
            }
            foreach(var p in _points)
            {
                if(p.At<start) continue;
                if(p.At>end) break;
                if (!(left?p.LDrain:p.RDrain) || (left?p.LWorn:p.RWorn)!=true || (left?p.Left:p.Right) is not (>=0 and <=100))
                { Finish(); continue; }
                if(last!=null && (p.At-last.At>TimeSpan.FromMinutes(3) || Level(p)>Level(last))) Finish();
                first??=p; last=p;
            }
            Finish();
            return minutes>0 ? 60*drop/minutes : null;
        }
    }
    public static string Compare(Statistics recent, Statistics before)
    {
        string Side(double? a,double? b)
        {
            if (a==null || b==null) return "采集中";
            double change=(b.Value/a.Value-1)*100;
            return Math.Abs(change)<1 ? "接近上周" : $"{(change>0?"增加":"减少")} {Math.Abs(change):0}%";
        }
        return $"左耳  {Side(recent.LeftRate,before.LeftRate)}      右耳  {Side(recent.RightRate,before.RightRate)}";
    }
}
