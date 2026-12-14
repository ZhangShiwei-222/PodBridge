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
            var model=new PodBridge.MainWindow(true,false);
            QuickPanelWindow TestPanel(bool dark)
            {
                var panel=new QuickPanelWindow(model,dark){Opacity=0,ShowActivated=false};
                // Deterministic test presses must not race real input on the interactive desktop.
                panel.Loaded+=(_,_)=>((System.Windows.Threading.DispatcherTimer)typeof(QuickPanelWindow)
                    .GetField("_outside",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(panel)!).Stop();
                return panel;
            }
            await Case("quick-compact-without-speaker-controls",async()=>
            {
                var panel=TestPanel(false);
                panel.Show(); await Task.Delay(120);
                bool ok=panel.IsVisible && panel.ActualHeight is >185 and <270
                    && !Children(panel).Any(c=>c is Slider or ComboBox || c is TextBlock {Text:"声音输出"})
                    && Children(panel).OfType<Button>().Count()==3 && Children(panel).OfType<CheckBox>().Count()==1;
                panel.Close();return ok;
            });
            await Case("quick-click-inside-then-outside-without-activation",async()=>
            {
                var panel=TestPanel(true);
                panel.Show();await Task.Delay(80);
                Invoke(panel,"HandlePress",110,50,100,0,464,231);
                bool stayed=panel.IsVisible;
                Invoke(panel,"HandlePress",99,50,100,0,464,231);
                await Task.Delay(40);
                if(!stayed || panel.IsVisible || !panel.DismissedOutside) throw new Exception($"inside={stayed} visible={panel.IsVisible} outside={panel.DismissedOutside}");
                return true;
            });
            await Case("quick-tray-toggle",async()=>
            {
                var main=new PodBridge.MainWindow(true);
                Invoke(main,"ShowQuickPanel");
                var instance=typeof(PodBridge.MainWindow).GetField("_quickWindow",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
                var first=(QuickPanelWindow)instance.GetValue(main)!;
                if (!first.IsVisible) return false;
                Invoke(main,"ShowQuickPanel");
                if (first.IsVisible || instance.GetValue(main)!=null) return false;
                Invoke(main,"ShowQuickPanel");
                var second=(QuickPanelWindow)instance.GetValue(main)!;
                Invoke(second,"HandlePress",400,100,0,0,364,232);
                Invoke(main,"ShowQuickPanel");
                if (instance.GetValue(main)!=null) return false;
                await Task.Delay(320);
                Invoke(main,"ShowQuickPanel");
                var third=(QuickPanelWindow?)instance.GetValue(main);
                bool reopened=third?.IsVisible==true;
                third?.Close();
                return reopened;
            });
            await Case("quick-escape",async()=>
            {
                var panel=TestPanel(false);
                panel.Show();await Task.Delay(60);
                var key=new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(panel)!,0,System.Windows.Input.Key.Escape)
                    {RoutedEvent=System.Windows.Input.Keyboard.PreviewKeyDownEvent};
                panel.RaiseEvent(key);
                return key.Handled && !panel.IsVisible;
            });
            await Case("quick-deactivation",async()=>
            {
                var panel=TestPanel(true);
                panel.Show();await Task.Delay(80);
                typeof(Window).GetMethod("OnDeactivated",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(panel,new object[]{EventArgs.Empty});
                await Task.Delay(80);
                return panel.DismissedOutside && !panel.IsVisible;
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
    private static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
        {
            var child=VisualTreeHelper.GetChild(parent,i);
            yield return child;
            foreach(var nested in Children(child)) yield return nested;
        }
    }
    private static Button? FindButton(DependencyObject parent)
    {
        if(parent is Button b)return b;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)if(FindButton(VisualTreeHelper.GetChild(parent,i)) is { } found)return found;
        return null;
    }
}
