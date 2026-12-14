using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.IO;
using System.Reflection;
using PodBridge;
using PodBridge.Views;
using PodBridge.Services;
internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if(args.Contains("--update-check"))
        {
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var item=ReleaseUpdate.LatestAsync(deadline.Token).GetAwaiter().GetResult();
            Console.WriteLine(item?.Version.ToString() ?? "update-current");
            var test=ReleaseUpdate.LatestPublicAsync(new Version(0,4,9),deadline.Token).GetAwaiter().GetResult();
            Console.WriteLine(test?.Version.ToString() ?? "public-current");
            return;
        }
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        var main=new MainWindow(true);
        typeof(MainWindow).GetMethod("LoadQa", BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(main,null);
        void Render(Window w,string name,int width,int height)
        {
            var root=(FrameworkElement)w.Content;
            root.Width=width;root.Height=height;
            w.Dispatcher.Invoke(()=>{},DispatcherPriority.DataBind);
            root.Measure(new Size(width,height));root.Arrange(new Rect(0,0,width,height));root.UpdateLayout();
            void LoadArt(DependencyObject item)
            {
                if(item is AirPodsArtwork art) art.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                for(int i=0;i<VisualTreeHelper.GetChildrenCount(item);i++) LoadArt(VisualTreeHelper.GetChild(item,i));
            }
            LoadArt(root); root.UpdateLayout();
            var bitmap=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
            var visual=new DrawingVisual();
            using(var dc=visual.RenderOpen()){
                dc.DrawRectangle(w.Background,null,new Rect(0,0,width,height));
                dc.DrawRectangle(new VisualBrush(root),null,new Rect(0,0,width,height));
            }
            bitmap.Render(visual);
            var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(bitmap));
            using var f=File.Create(Path.Combine(args[0],name+".png"));enc.Save(f);
        }
        var series=(PodBridge.Protocol.BatteryHistory)typeof(MainWindow).GetField("_history",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(main)!;
        for(int i=0;i<=165;i++)
        {
            if(i>70 && i<90) continue;
            var time=DateTimeOffset.Now.AddMinutes(i-165);
            series.Observe(main.SelectedCandidate!.Reading with { ReceivedAt=time,BoundDeviceAddress=0x1234, LeftInCase=false,RightInCase=false,
                BatteryResolutionPercent=1,LeftBattery=98-i/3,RightBattery=91-i/4,CaseBattery=i%30==0?70-i/10:null },0x1234,time);
        }
        using var integration=new WindowsIntegration();
        foreach(var dark in new[]{true,false})
        {
            main.Theme=dark?"Dark":"Light";
            var quick=new QuickPanelWindow(main,dark);
            Render(quick,"quick-"+main.Theme,364,232);
            if(main.LeftBatteryText!="80%" ||main.RightBatteryText!="70%")throw new Exception("Battery binding");
            foreach(var page in new[]{"Headphones","Battery","General","Support"}) {
                main.SelectedPage=page;Render(main,page+"-"+main.Theme,dark?800:1000,740);
            }
        }
        typeof(MainWindow).GetField("_caseBattery",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(main,26);
        typeof(MainWindow).GetField("_caseAt",BindingFlags.NonPublic|BindingFlags.Instance)!.SetValue(main,DateTimeOffset.Now.AddMinutes(-10));
        main.SelectedCandidate!.Update(main.SelectedCandidate.Reading with {CaseBattery=null,LeftBattery=97,RightBattery=null,ReceivedAt=DateTimeOffset.Now});
        var lastCase=new QuickPanelWindow(main,false);
        Render(lastCase,"quick-last-known",364,232);
        if(main.QuickCaseLevel!="26%" || main.QuickCaseLabel!="充电仓 · 上次") throw new Exception("last-known case label");
        main.SelectedPage="Battery";
        Render(main,"Battery-Full",1000,1190);
        var warning=new LowBatteryWindow("演示耳机","右耳仍为 36%，请检查是否放好",false,false,notice:new PodBridge.Protocol.ChargeNotice("耳机可能未充上电","",true));
        Render(warning,"charge-check",368,118);
        var charged=new LowBatteryWindow("演示耳机","左耳 100% · 右耳 100%",true,false,notice:new PodBridge.Protocol.ChargeNotice("充电完成","",false));
        Render(charged,"charge-complete",368,118);
        foreach(string range in new[]{"24","168","3"})
        {
            main.BatteryRange=range;
            Render(main,"range-"+range,800,740);
            if(main.BatteryRange!=range) throw new Exception("Range selection");
        }
        var empty=new MainWindow(true);
        empty.SelectedPage="Battery";
        Render(empty,"empty",800,740);
        if(empty.Today.Usage!=0 || empty.Week.LeftRate!=null) throw new Exception("No sample fallback");
        foreach(string mode in new[]{"Manual","Smart","PC"})
        {
            main.ConnectionMode=mode;
            if(main.ConnectionMode!=mode || main.AutoConnectOnRemoval!=(mode!="Manual"))throw new Exception("connection mode");
        }
        if(integration.ApplyOutputAsync("").GetAwaiter().GetResult().Applied)throw new Exception("invalid output success");
        var popup=new BatteryPopupWindow(new PopupSnapshot("AirPods 2","演示","19%","75%","55% ⚡"),new PopupOptions(Animate:false),actionLabel:"连接",action:()=>Task.FromResult("QA"));
        Render(popup,"popup",360,477);
        Console.WriteLine("WPF demo renders completed without loading Bluetooth or changing settings");
        app.Shutdown();
    }
}
