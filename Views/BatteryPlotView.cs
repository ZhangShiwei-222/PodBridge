using System.Windows;
using System.Windows.Media;
using System.Globalization;
using PodBridge.Protocol;
namespace PodBridge.Views;

public sealed class BatteryPlotView : FrameworkElement
{
    private BatteryHistory.Point[] _points=Array.Empty<BatteryHistory.Point>();
    private DateTimeOffset _end;
    private int _hours=3;
    public void ShowHistory(IReadOnlyList<BatteryHistory.Point> points,DateTimeOffset end,int hours)
    {
        _end=end; _hours=hours;
        _points=points.Where(p=>p.At>=end.AddHours(-hours) && p.At<=end).ToArray();
        InvalidateVisual();
    }
    public void Release() { _points=Array.Empty<BatteryHistory.Point>(); InvalidateVisual(); }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var start=_end.AddHours(-_hours);
        double w=ActualWidth-58,h=ActualHeight-41;
        if(w<100 || h<40) return;
        Brush muted=TryFindResource("Muted") as Brush ?? Brushes.Gray;
        var grid=new Pen(TryFindResource("Line") as Brush ?? Brushes.LightGray,1);
        double dpi=VisualTreeHelper.GetDpi(this).PixelsPerDip;
        void Label(string value,double x,double y,double anchor=0)
        {
            var t=new FormattedText(value,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,
                new Typeface("Microsoft YaHei UI"),11,muted,dpi);
            dc.DrawText(t,new Point(x-t.Width*anchor,y));
        }
        for(int i=0;i<=4;i++)
        {
            double y=11+i*h/4;
            dc.DrawLine(grid,new(40,y),new(40+w,y));
            Label((100-25*i)+"%",33,y-8,1);
            Label(start.AddHours(i*_hours/4d).LocalDateTime.ToString(_hours>24?"MM-dd":"HH:mm"),40+i*w/4,y:11+h+9,anchor:i==0?0:i==4?1:0.5);
        }
        if (_points.Length==0) { Label("此时段暂无记录，打开耳机盒后再查看",40+w/2,h/2,.5);return; }
        void Series(Func<BatteryHistory.Point,int?> read,string hex, bool dashed=false)
        {
            var brush=new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            var pen=new Pen(brush,2.2){StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round};
            if(dashed) pen.DashStyle=DashStyles.Dash;
            Point? last=null;
            DateTimeOffset lastAt=default;
            Point? marker=null;
            foreach(var sample in _points)
            {
                if(read(sample) is not int level || level<0 || level>100) {last=null;continue;}
                var pos=new Point(40+w*(sample.At-start).TotalHours/_hours,11+h*(1-level/100d));
                if(last.HasValue && sample.At-lastAt<=TimeSpan.FromMinutes(3)) dc.DrawLine(pen,last.Value,pos);
                else dc.DrawEllipse(brush,null,pos,2.3,2.3);
                marker=last=pos; lastAt=sample.At;
            }
            if(marker.HasValue) dc.DrawEllipse(brush,null,marker.Value,3,3);
        }
        Series(p=>p.Case,"#CA8631",true);
        Series(p=>p.Left,"#119991");
        Series(p=>p.Right,"#6980D9",true);
    }
}
