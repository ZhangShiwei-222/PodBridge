using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PodBridge.Views;

public enum PopupPosition { TopLeft, TopCenter, TopRight, Center, BottomLeft, BottomCenter, BottomRight }
public enum PopupTheme { System, Light, Dark }
public enum PopupSize { Small, Medium, Large }
public sealed record PopupOptions(PopupPosition Position = PopupPosition.BottomRight,
    PopupTheme Theme = PopupTheme.System, PopupSize Size = PopupSize.Medium,
    double DurationSeconds = 6, bool Animate = true);

/// <summary>Texts must come from the caller's freshness/identity-checked data, never fabricated here.</summary>
public sealed record PopupSnapshot(string DeviceName, string Source, string LeftText,
    string RightText, string CaseText, bool CaseOpen = true, bool IsPreview = false, ImageSource? Artwork = null);

/// <summary>Non-activating, per-monitor positioned battery card with original vector artwork.</summary>
public sealed class BatteryPopupWindow : Window
{
    private readonly PopupOptions _options;
    private readonly AirPodsArtwork _artwork;
    private readonly TextBlock _name, _source;
    private readonly Border[] _bars = new Border[3];
    private readonly TextBlock[] _values = new TextBlock[3];
    private readonly DispatcherTimer _timer = new();
    private readonly TranslateTransform _slide = new();
    private readonly bool _animate;
    private bool _closing, _closed, _actionRunning;
    public bool IsDismissing => _closing || _closed;
    private bool? _lastCaseOpen;
    private readonly Button? _actionButton;
    private readonly TextBlock? _actionStatus;
    private readonly Window? _anchor;
    public BatteryPopupWindow(PopupSnapshot snapshot, PopupOptions? options = null, Window? anchor = null,
        string? actionLabel = null, Func<Task<string>>? action = null)
    {
        _options = options ?? new PopupOptions(); _anchor = anchor;
        _animate = _options.Animate && SystemParameters.ClientAreaAnimation;
        // Apple's auxiliary HEVC alpha plane is not supported by Windows playback.
        // Preserve the product rendering on the asset's black matte.
        bool dark = true;
        double factor = _options.Size switch { PopupSize.Small => .84, PopupSize.Large => 1.2, _ => 1 };
        bool hasAction = action is not null && !string.IsNullOrWhiteSpace(actionLabel);
        double cardHeight = hasAction ? 477 : 395;
        Width = 360 * factor; Height = cardHeight * factor;
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; AllowsTransparency = true;
        Background = Brushes.Transparent; ShowInTaskbar = false; ShowActivated = false; Topmost = true;
        Title = "PodBridge · 耳机电量"; UseLayoutRounding = true;
        var foreground = new SolidColorBrush(dark ? Color.FromRgb(244, 245, 247) : Color.FromRgb(32, 34, 38));
        var secondary = new SolidColorBrush(dark ? Color.FromRgb(170, 176, 185) : Color.FromRgb(100, 106, 115));
        var stack = new StackPanel { Margin = new Thickness(22, 19, 22, 16) };
        _name = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = foreground,
            TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        stack.Children.Add(_name);
        _artwork = new AirPodsArtwork { Width = 280, Height = 196, Margin = new Thickness(0,12,0,12), DarkTheme = dark, OpenProgress = _animate ? 0 : 1 };
        stack.Children.Add(_artwork);
        var columns = new UniformGrid { Columns = 3, Margin = new Thickness(0, -3, 0, 0) };
        string[] labels = { "左耳", "右耳", "充电盒" };
        for (int i = 0; i < 3; i++)
        {
            var column = new StackPanel { Margin = new Thickness(2,0,2,0) };
            column.Children.Add(new TextBlock { Text = labels[i], FontSize = 12, TextAlignment = TextAlignment.Center, Foreground = secondary });
            _values[i] = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = foreground,
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
            column.Children.Add(_values[i]);
            _bars[i] = new Border { Height=4, Width=0, HorizontalAlignment=HorizontalAlignment.Left, CornerRadius=new CornerRadius(2) };
            column.Children.Add(new Border { Width=72, Height=4, CornerRadius=new CornerRadius(2), Background=Brushes.DimGray,
                Margin=new Thickness(0,7,0,0), Child=_bars[i] });
            columns.Children.Add(column);
        }
        stack.Children.Add(columns);
        _source = new TextBlock { Foreground = secondary, FontSize = 12, TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap, MaxHeight = 31, Margin = new Thickness(0, 15, 0, 0) };
        stack.Children.Add(_source);
        if (hasAction)
        {
            _actionButton = new Button { Content = actionLabel, FontSize = 14, MinHeight = 36,
                Margin = new Thickness(14, 14, 14, 0), Padding = new Thickness(16, 7, 16, 7),
                Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromRgb(0, 102, 204)),
                BorderThickness = new Thickness(0), Focusable = false };
            System.Windows.Automation.AutomationProperties.SetName(_actionButton, actionLabel!);
            _actionStatus = new TextBlock { Foreground = secondary, FontSize = 11, TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap, MaxHeight = 32, Margin = new Thickness(0, 8, 0, 0) };
            _actionButton.Click += async (_, e) =>
            {
                e.Handled = true;
                if (_actionRunning || _closing || _closed) return;
                _actionRunning = true;
                if (snapshot.IsPreview) _timer.Stop();
                _actionButton.IsEnabled = false;
                _actionButton.Content = "正在处理…"; _actionStatus.Text = "请稍候";
                try
                {
                    string result = await action!();
                    if (!_closed) _actionStatus.Text = result ?? "操作已完成";
                }
                catch (Exception)
                {
                    if (!_closed) _actionStatus.Text = "操作未完成，请稍后重试。";
                }
                finally
                {
                    _actionRunning = false;
                    if (!_closed)
                    {
                        _actionButton.Content = actionLabel; _actionButton.IsEnabled = true;
                        // A real case popup keeps its original lifetime even while
                        // connecting. Preview actions may leave their result visible.
                        if (snapshot.IsPreview && _options.DurationSeconds > 0)
                        {
                            _timer.Interval = TimeSpan.FromSeconds(Math.Max(10, Math.Clamp(_options.DurationSeconds, 1, 60)));
                            _timer.Start();
                        }
                    }
                }
            };
            stack.Children.Add(_actionButton); stack.Children.Add(_actionStatus);
        }
        var border = new Border { CornerRadius = new CornerRadius(22), BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(dark ? Color.FromRgb(66, 70, 77) : Color.FromRgb(211, 215, 221)),
            Background = new SolidColorBrush(Color.FromRgb(16, 16, 16)), Child = stack };
        Content = new Viewbox { RenderTransform = _slide, Child = new Grid { Width = 360, Height = cardHeight, Children = { border } }, Stretch = Stretch.Uniform };
        _timer.Interval = TimeSpan.FromSeconds(Math.Clamp(_options.DurationSeconds, 1, 60));
        _timer.Tick += (_, _) => Dismiss();
        SourceInitialized += (_, _) => MakeNonActivating();
        Loaded += (_, _) =>
        {
            PositionWindow();
            if (_animate)
            {
                BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240)));
                _slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(22, 0, TimeSpan.FromMilliseconds(280))
                    { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            }
            _artwork.SetOpen(_lastCaseOpen ?? snapshot.CaseOpen, _animate);
            if (_options.DurationSeconds > 0) _timer.Start();
        };
        MouseLeftButtonUp += (_, e) =>
        {
            if (_actionButton?.IsMouseOver == true) return;
            Dismiss();
        };
        Closed += (_, _) => { _closed = true; _timer.Stop(); };
        Update(snapshot);
    }
    private PopupSnapshot? _rendered;
    public void Update(PopupSnapshot snapshot)
    {
        if (_rendered==snapshot) return;
        _rendered=snapshot;
        _artwork.CustomImage = snapshot.Artwork;
        _name.Text = snapshot.DeviceName;
        _source.Text = (snapshot.IsPreview ? "预览 · " : "") + snapshot.Source;
        SetLevel(0,snapshot.LeftText); SetLevel(1,snapshot.RightText); SetLevel(2,snapshot.CaseText);
        if (_lastCaseOpen != snapshot.CaseOpen)
        {
            _lastCaseOpen = snapshot.CaseOpen;
            if (IsLoaded) _artwork.SetOpen(snapshot.CaseOpen, _animate);
        }
    }
    private void SetLevel(int index, string text)
    {
        var label = _values[index];
        if (label.Text == text) return;
        label.Text = text;
        bool cached = text.Contains("上次已知");
        label.FontSize = cached ? 12 : 20;
        label.Height = 32;
        var bar = _bars[index];
        int percent = text.IndexOf('%');
        bool known = int.TryParse(text.AsSpan(0, Math.Max(percent,0)), out int value) && value is >= 0 and <= 100;
        bar.Background = cached ? Brushes.Silver : value <= 20 && !text.Contains('⚡') ? Brushes.Salmon : Brushes.MediumSpringGreen;
        double width = known ? value * .72 : 0;
        if (_animate && IsVisible && known)
            bar.BeginAnimation(WidthProperty, new DoubleAnimation(bar.Width, width, TimeSpan.FromMilliseconds(220)) { FillBehavior=FillBehavior.Stop });
        bar.Width = width;
    }
    public void Dismiss()
    {
        if (_closing || _closed) return; _closing = true; _timer.Stop();
        if (!_animate || !IsVisible) { Close(); return; }
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(190));
        fade.Completed += (_, _) => Close(); BeginAnimation(OpacityProperty, fade);
    }
    private static bool ResolveDark(PopupTheme theme)
    {
        if (theme != PopupTheme.System) return theme == PopupTheme.Dark;
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is int value && value == 0; }
        catch { return false; }
    }
    private void PositionWindow()
    {
        var work = SystemParameters.WorkArea;
        if (_anchor is not null)
        {
            var handle = new WindowInteropHelper(_anchor).Handle;
            if (handle != IntPtr.Zero)
            {
                var pixels = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
                var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
                work = new Rect(transform.Transform(new Point(pixels.Left, pixels.Top)),
                    transform.Transform(new Point(pixels.Right, pixels.Bottom)));
            }
        }
        double margin = 20;
        Left = _options.Position switch
        {
            PopupPosition.TopLeft or PopupPosition.BottomLeft => work.Left + margin,
            PopupPosition.TopRight or PopupPosition.BottomRight => work.Right - Width - margin,
            _ => work.Left + (work.Width - Width) / 2
        };
        Top = _options.Position switch
        {
            PopupPosition.TopLeft or PopupPosition.TopCenter or PopupPosition.TopRight => work.Top + margin,
            PopupPosition.Center => work.Top + (work.Height - Height) / 2,
            _ => work.Bottom - Height - margin
        };
        Left = Math.Max(work.Left, Math.Min(Left, work.Right - Width));
        Top = Math.Max(work.Top, Math.Min(Top, work.Bottom - Height));
    }
    private void MakeNonActivating()
    {
        var handle = new WindowInteropHelper(this).Handle;
        nint style = GetWindowLongPtr(handle, -20);
        SetWindowLongPtr(handle, -20, style | 0x08000000 | 0x00000080);
    }
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
}
