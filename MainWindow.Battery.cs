using PodBridge.Protocol;
using System.Windows;
namespace PodBridge;

public partial class MainWindow
{
    private ChargingPolicy _charge=new();
    private ChargeNotice? _pendingNotice;
    private DateTimeOffset _noticeAt;
    public bool CheckCharging { get=>_settings.CheckCharging; set=>SetOption(CheckCharging,value,()=>_settings.CheckCharging=value,nameof(CheckCharging)); }
    public bool NotifyCharged { get=>_settings.NotifyCharged; set=>SetOption(NotifyCharged,value,()=>_settings.NotifyCharged=value,nameof(NotifyCharged)); }
    public bool NotifyDrainDifference { get=>_settings.NotifyDrainDifference; set=>SetOption(NotifyDrainDifference,value,()=>_settings.NotifyDrainDifference=value,nameof(NotifyDrainDifference)); }
    public int ChargeTarget
    {
        get=>_settings.ChargeTarget;
        set { _settings.ChargeTarget=Math.Clamp(value,80,100); Changed(); SaveSettings(); }
    }
    public string ChargeStatus {get;private set;}="等待新的充电记录";
    private void NotifyCharge(ChargeNotice notice,bool preview=false)
    {
        if (_exit || _qa) return;
        if (!preview)
        {
            ChargeStatus=$"{DateTime.Now:MM-dd HH:mm}   {notice.Title} · {notice.Text}";
            Changed(nameof(ChargeStatus)); ActivityText=ChargeStatus;
            if (_locked) { _pendingNotice=notice; _noticeAt=DateTimeOffset.Now; return; }
            if (_lowBatteryWindow?.IsVisible==true)
            {
                _pendingNotice=notice; _noticeAt=DateTimeOffset.Now;
                var current=_lowBatteryWindow;
                current.Closed+=(_,_)=>Dispatcher.BeginInvoke(new Action(()=>
                {
                    if (_exit || _locked || _pendingNotice==null || _lowBatteryWindow!=null) return;
                    var next=_pendingNotice; _pendingNotice=null; NotifyCharge(next);
                }));
                return;
            }
        }
        try
        {
            var popup=new Views.LowBatteryWindow(DeviceName,notice.Text,preview,PopupPosition=="TopRight",notice:notice);
            popup.Closed+=(_,_)=>{ if(ReferenceEquals(_lowBatteryWindow,popup)) _lowBatteryWindow=null; };
            var previous=_lowBatteryWindow;
            popup.Show(); _lowBatteryWindow=popup; previous?.Close();
            LogExperience(preview?"charge-preview":"charge-notice "+notice.Title);
        }
        catch(Exception ex){ LogExperience("charge-notice-error "+ex.GetType().Name); _shell?.Notify(notice.Title,notice.Text); }
    }
    public Visibility BatteryVisibility=>PageVisible("Battery");
    public Choice[] BatteryRanges {get;}={new("3","近 3 小时"),new("24","近 24 小时"),new("168","近 7 天")};
    private string _range="3";
    public string BatteryRange
    {
        get=>_range;
        set { if(value is not ("3" or "24" or "168") || value==_range) return; _range=value; Changed(); UpdateDashboard(); }
    }
    public BatteryHistory.Statistics Today {get;private set;}=new(0,0,0,null,null);
    public BatteryHistory.Statistics Week {get;private set;}=new(0,0,0,null,null);
    public string LifeTrend {get;private set;}="";
    public string LatestPoint {get;private set;}="";
    public string WeekTotal => "近 7 天累计佩戴  "+Week.Total;
    private DateTimeOffset _dashboardAt;
    private void UpdateDashboard()
    {
        if (!_controlCenterReady || SelectedPage!="Battery" || !IsVisible && !_qa) return;
        var now=_dashboardAt=DateTimeOffset.Now;
        Today=_history.Stats(new DateTimeOffset(now.LocalDateTime.Date),now);
        Week=_history.Stats(now.AddDays(-7),now);
        var previous=_history.Stats(now.AddDays(-14),now.AddDays(-7));
        LifeTrend=BatteryHistory.Compare(Week,previous);
        LatestPoint=_history.Points.LastOrDefault() is {} p ? $"最近记录  {p.At.LocalDateTime:MM-dd HH:mm}" : "还没有电量记录";
        foreach(string name in new[]{nameof(Today),nameof(Week),nameof(LifeTrend),nameof(LatestPoint),nameof(WeekTotal)}) Changed(name);
        BatteryPlot.ShowHistory(_history.Points,now,int.Parse(BatteryRange));
    }
}
