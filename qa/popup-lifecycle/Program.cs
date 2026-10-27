using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PodBridge.Views;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if(args.Length!=1 || File.Exists(Path.GetFullPath(args[0]))) throw new ArgumentException("Use a new result file.");
        var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
        app.Startup+=async (_,_)=>
        {
            var results=new List<object>(); int failed=0;
            async Task Case(string name, Func<Task<bool>> test)
            {
                try { bool passed=await test(); results.Add(new{name,passed}); if(!passed)failed++; }
                catch(Exception ex){failed++;results.Add(new{name,passed=false,error=ex.ToString()});}
            }
            await Case("close-during-pending-connection",async()=>
            {
                var gate=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var window=Create(0,()=>gate.Task);window.Show();await Task.Delay(30);
                FindButton(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(50);window.Dismiss();await Task.Delay(60);
                bool closed=!window.IsVisible;gate.SetResult("Finished");await Task.Delay(80);
                bool stayedClosed=!window.IsVisible;window.Close();return closed&&stayedClosed;
            });
            await Case("timeout-survives-pending-connection-and-updates",async()=>
            {
                var gate=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var window=Create(1,()=>gate.Task);window.Show();await Task.Delay(30);
                FindButton(window)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for(int i=0;i<15;i++){await Task.Delay(100);if(window.IsVisible)window.Update(Snapshot());}
                bool closed=!window.IsVisible;gate.SetResult("Finished");await Task.Delay(60);window.Close();return closed;
            });
            await Case("repeated-dismiss-completes-fade",async()=>
            {
                var window=new BatteryPopupWindow(Snapshot(),new PopupOptions(DurationSeconds:0,Animate:true)){Opacity=0};
                window.Show();await Task.Delay(40);window.Dismiss();window.Dismiss();await Task.Delay(450);
                bool closed=!window.IsVisible;window.Close();return closed;
            });
            await Case("rapid-reopen-preserves-new-window",async()=>
            {
                var main=new PodBridge.MainWindow(true,false);
                Invoke(main,"OpenBatteryPopup",false);
                var old=Current(main)!;old.Opacity=0;
                Invoke(main,"DismissCasePopup","test-close");
                Invoke(main,"OpenBatteryPopup",false);
                var reopened=Current(main);if(reopened is not null)reopened.Opacity=0;
                await Task.Delay(450);
                bool correct=reopened is not null&&!ReferenceEquals(old,reopened)&&ReferenceEquals(Current(main),reopened)&&reopened.IsVisible;
                reopened?.Close();old.Close();return correct;
            });
            await Case("real-case-card-has-bounded-lifetime-without-close-advertisement",async()=>
            {
                var main=new PodBridge.MainWindow(true,false){PopupDuration=2};
                Invoke(main,"OpenBatteryPopup",false);var popup=Current(main)!;popup.Opacity=0;
                await Task.Delay(2600);bool closed=!popup.IsVisible;popup.Close();return closed;
            });
            await File.WriteAllTextAsync(Path.GetFullPath(args[0]),JsonSerializer.Serialize(new{assembly=typeof(BatteryPopupWindow).Assembly.Location,version=typeof(BatteryPopupWindow).Assembly.GetName().Version?.ToString(),results,hardwareActions=false},new JsonSerializerOptions{WriteIndented=true}));
            Console.WriteLine(JsonSerializer.Serialize(new{results,failed,hardwareActions=false}));app.Shutdown(failed==0?0:1);
        };
        return app.Run();
    }
    private static PopupSnapshot Snapshot()=>new("Lifecycle test","Synthetic test","80%","80%","80%");
    private static object? Invoke(object target,string name,params object[] args)=>target.GetType().GetMethod(name,System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(target,args);
    private static BatteryPopupWindow? Current(PodBridge.MainWindow main)=>(BatteryPopupWindow?)typeof(PodBridge.MainWindow).GetField("_batteryPopup",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(main);
    private static BatteryPopupWindow Create(double duration,Func<Task<string>> action)=>new(Snapshot(),new PopupOptions(DurationSeconds:duration,Animate:false),actionLabel:"Connect test",action:action){Opacity=0};
    private static Button? FindButton(DependencyObject parent)
    {
        if(parent is Button b)return b;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)if(FindButton(VisualTreeHelper.GetChild(parent,i)) is { } found)return found;
        return null;
    }
}
