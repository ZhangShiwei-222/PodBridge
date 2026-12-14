using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace PodBridge.Views;

/// A transient tray flyout. It has no audio device picker and never enumerates endpoints.
public sealed class QuickPanelWindow : Window
{
    private readonly DispatcherTimer _outside = new() { Interval = TimeSpan.FromMilliseconds(24) };
    private bool _closed, _pressed;
    public bool DismissedOutside { get; private set; }
    public QuickPanelWindow(MainWindow model, bool dark)
    {
        Title = "PodBridge · 快捷控制";
        DataContext = model;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 14;
        UseLayoutRounding = true;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        AllowsTransparency = true;
        Topmost = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = 364;
        SizeToContent = SizeToContent.Height;
        var work = SystemParameters.WorkArea;
        MaxHeight = Math.Max(120,work.Height-28);
        Left = work.Right - Width - 14;
        Top = work.Bottom - 265;
        SizeChanged += (_,_) => Top = work.Bottom - ActualHeight - 14;

        Brush Ink(string light, string night)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : light));
            brush.Freeze();
            return brush;
        }
        Foreground = Ink("#1D2830","#F3F5F6");
        var muted = Ink("#52616B","#B4C1C9");
        var card = Ink("#FFFFFF","#34373B");
        var outline = Ink("#DCE2E7","#44494D");
        var accent = Ink("#415D6C","#A9DAE5");
        var root = new StackPanel { Margin=new Thickness(18,16,18,16) };
        Content = new Border
        {
            Background=Ink("#F4F6F8","#232528"), CornerRadius=new CornerRadius(17),
            BorderThickness=new Thickness(1), BorderBrush=outline,
            Child=new ScrollViewer { Content=root, VerticalScrollBarVisibility=ScrollBarVisibility.Auto }
        };
        TextBlock Bound(string name,int size,bool bold=false)
        {
            var text = new TextBlock { FontSize=size, Foreground=bold ? Foreground : muted,
                FontWeight=bold ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming=TextTrimming.CharacterEllipsis };
            text.SetBinding(TextBlock.TextProperty,name);
            return text;
        }
        Button Command(string title,bool primary=false)
        {
            var button = new Button { Content=title, Height=33, Cursor=Cursors.Hand, Padding=new Thickness(11,0,11,0),
                Background=primary ? accent : card, BorderBrush=primary ? accent : outline,
                Foreground=primary ? Ink("#FFFFFF","#142D35") : Foreground };
            var frame=new FrameworkElementFactory(typeof(Border));
            frame.SetValue(Border.CornerRadiusProperty,new CornerRadius(8));
            frame.SetValue(Border.BorderThicknessProperty,new Thickness(1));
            frame.SetValue(Border.BackgroundProperty,new TemplateBindingExtension(Control.BackgroundProperty));
            frame.SetValue(Border.BorderBrushProperty,new TemplateBindingExtension(Control.BorderBrushProperty));
            frame.SetValue(Border.PaddingProperty,new TemplateBindingExtension(Control.PaddingProperty));
            var label=new FrameworkElementFactory(typeof(ContentPresenter));
            label.SetValue(HorizontalAlignmentProperty,HorizontalAlignment.Center);
            label.SetValue(VerticalAlignmentProperty,VerticalAlignment.Center);
            frame.AppendChild(label);
            var style = new ControlTemplate(typeof(Button)){ VisualTree=frame };
            foreach(var pair in new[]{(IsMouseOverProperty,true,.85),(Button.IsPressedProperty,true,.68),(IsEnabledProperty,false,.52)})
            {
                var trigger=new Trigger { Property=pair.Item1,Value=pair.Item2 };
                trigger.Setters.Add(new Setter(OpacityProperty,pair.Item3));
                style.Triggers.Add(trigger);
            }
            button.Template=style;
            return button;
        }
        var header=new DockPanel();
        var settings=Command("控制中心");
        settings.MinWidth=84;
        settings.Click+=(_,_)=>model.OpenControlCenter();
        DockPanel.SetDock(settings,Dock.Right);
        header.Children.Add(settings);
        var titles=new StackPanel{Margin=new Thickness(2,0,8,0)};
        var name=Bound(nameof(MainWindow.DeviceName),18,true);
        name.SetBinding(ToolTipProperty,nameof(MainWindow.DeviceName));
        titles.Children.Add(name);
        titles.Children.Add(Bound(nameof(MainWindow.ConnectionText),12));
        header.Children.Add(titles);
        root.Children.Add(header);
        var row=new UniformGrid{ Columns=3,Margin=new Thickness(-3,14,-3,13) };
        foreach(var (title,level) in new[]{("左耳",nameof(MainWindow.LeftBatteryText)),
            ("右耳",nameof(MainWindow.RightBatteryText)),("充电仓",nameof(MainWindow.QuickCaseLevel))})
        {
            var cell=new StackPanel{Margin=new Thickness(10,8,6,9)};
            cell.Children.Add(title=="充电仓" ? Bound(nameof(MainWindow.QuickCaseLabel),12) :
                new TextBlock{ Text=title,FontSize=12,Foreground=muted });
            var value=Bound(level,19,true);
            value.SetBinding(ToolTipProperty,title=="充电仓" ? nameof(MainWindow.CaseBatteryText) : level);
            cell.Children.Add(value);
            row.Children.Add(new Border{ Background=card, Margin=new Thickness(3,0,3,0),
                CornerRadius=new CornerRadius(10), Child=cell });
        }
        root.Children.Add(row);
        var buttons=new UniformGrid{ Columns=2, Margin=new Thickness(-3,0,-3,12) };
        var message=new TextBlock{ FontSize=12, Foreground=muted, TextWrapping=TextWrapping.Wrap,
            Margin=new Thickness(0,8,0,0),Visibility=Visibility.Collapsed };
        foreach(bool disconnect in new[]{false,true})
        {
            var button=Command(disconnect?"断开":"连接耳机",!disconnect);
            button.Margin=new Thickness(3,0,3,0);
            button.Click+=async (_,_)=>{
                buttons.IsEnabled=false;
                string result;
                try { result=await model.QuickConnectionAsync(disconnect); }
                catch(Exception ex){ result=ex.Message; }
                if (_closed) return;
                buttons.IsEnabled=true;
                message.Text=result;
                message.Visibility=Visibility.Visible;
            };
            buttons.Children.Add(button);
        }
        root.Children.Add(buttons);
        var ear=new CheckBox{ Content="自动入耳检测",Foreground=Foreground,VerticalContentAlignment=VerticalAlignment.Center };
        ear.SetBinding(ToggleButton.IsCheckedProperty,nameof(MainWindow.AutoEarDetection));
        root.Children.Add(ear);
        root.Children.Add(message);

        PreviewKeyDown+=(_,e)=>{ if(e.Key==Key.Escape) { e.Handled=true; Close(); } };
        Deactivated+=(_,_)=>Dispatcher.BeginInvoke(new Action(()=>{ if(!IsActive) DismissOutside(); }));
        // A tray-launched window is not always granted foreground activation.
        // Only while open, also detect pointer presses on non-activating surfaces.
        Loaded+=(_,_)=>{ _pressed=Pressed(); _outside.Start(); };
        _outside.Tick+=PointerTick;
        Closed+=(_,_)=>{ _closed=true; _outside.Stop(); _outside.Tick-=PointerTick; };
    }
    private void DismissOutside()
    {
        if (_closed || !IsVisible) return;
        DismissedOutside=true;
        Close();
    }
    private void PointerTick(object? sender,EventArgs args)
    {
        bool down=Pressed();
        bool click=down && !_pressed;
        _pressed=down;
        if (!click || _closed || !GetCursorPos(out var pt) || !GetWindowRect(new WindowInteropHelper(this).Handle,out var rect)) return;
        HandlePress(pt.X,pt.Y,rect.Left,rect.Top,rect.Right,rect.Bottom);
    }
    private void HandlePress(int x,int y,int left,int top,int right,int bottom)
    {
        if (x<left || x>=right || y<top || y>=bottom) DismissOutside();
    }
    private static bool Pressed() => GetAsyncKeyState(1)<0 || GetAsyncKeyState(2)<0 || GetAsyncKeyState(4)<0;
    [StructLayout(LayoutKind.Sequential)] private struct ScreenPoint { public int X,Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Bounds { public int Left,Top,Right,Bottom; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out ScreenPoint point);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle,out Bounds bounds);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
}
