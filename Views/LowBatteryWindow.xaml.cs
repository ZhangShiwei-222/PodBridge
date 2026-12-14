using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace PodBridge.Views;

public partial class LowBatteryWindow : Window
{
    private readonly DispatcherTimer _timeout = new() { Interval = TimeSpan.FromSeconds(12) };
    public bool IsPreview { get; }
    public LowBatteryWindow(string device, string levels, bool preview, bool bottom, int severity = 1, Protocol.ChargeNotice? notice = null)
    {
        InitializeComponent();
        IsPreview = preview;
        Heading.Text = preview ? "低电量提醒 · 测试" : "低电量提醒";
        if (!preview && severity == 3) Heading.Text = "耳机电量即将耗尽";
        if (preview || severity < 3) Levels.Foreground = severity == 2 ? System.Windows.Media.Brushes.Orange : System.Windows.Media.Brushes.WhiteSmoke;
        Levels.Text = levels;
        Detail.Text = preview ? "示例电量，仅用于测试提醒。" : device + " · 请及时充电";
        if (notice!=null)
        {
            Title="PodBridge · "+notice.Title;
            Heading.Text=notice.Title+(preview?" · 测试":"");
            Detail.Text=preview?"示例电量，仅用于测试提醒。":device;
            var accent=notice.Warning?System.Windows.Media.Brushes.Orange:System.Windows.Media.Brushes.MediumAquamarine;
            BatteryShell.BorderBrush=BatteryLevel.Background=BatteryTip.Background=accent;
            BatteryLevel.Width=notice.Warning?8:20;
        }
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, area.Width - 32);
        Left = area.Right - Width - 16;
        Top = area.Top + 16;
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            const int exStyle = -20, noActivate = 0x08000000, toolWindow = 0x80;
            SetWindowLongPtr(handle, exStyle, GetWindowLongPtr(handle, exStyle) | noActivate | toolWindow);
        };
        Loaded += (_, _) =>
        {
            if (bottom) Top = Math.Max(area.Top, area.Bottom - ActualHeight - 16);
            _timeout.Start();
        };
        _timeout.Tick += (_, _) => Close();
        Closed += (_, _) => _timeout.Stop();
    }

    private void Dismiss(object sender, RoutedEventArgs args) => Close();
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
}
