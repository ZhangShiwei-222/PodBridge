using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PodBridge.Services;

namespace PodBridge.Views;

/// <summary>Explicit output picker. Slider/wheel affect only the selected endpoint.</summary>
public sealed class SoundOutputWindow : Window
{
    private readonly WindowsIntegration _windows;
    private readonly ComboBox _outputs = new() { DisplayMemberPath = "Name", MinHeight = 34, Foreground = Brushes.Black, Background = Brushes.White };
    private readonly Slider _volume = new() { Minimum = 0, Maximum = 100, TickFrequency = 1, IsSnapToTickEnabled = true, IsEnabled = false };
    private readonly CheckBox _mute = new() { Content = "静音", IsEnabled = false };
    private readonly TextBlock _value = new(), _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly SemaphoreSlim _volumeGate = new(1, 1);
    private bool _loading, _closed;
    private long _selectionGeneration;
    public SoundOutputWindow(WindowsIntegration windows, bool dark, MainWindow? quick = null)
    {
        Icon = AppArtwork.Icon;
        _windows = windows;
        Title = "声音输出 · PodBridge"; Width = 430; Height = 320; MinWidth = 360; MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; ShowInTaskbar = false; Topmost = true;
        Background = new SolidColorBrush(dark ? Color.FromRgb(32, 32, 32) : Color.FromRgb(247, 248, 250));
        Foreground = dark ? Brushes.WhiteSmoke : Brushes.Black;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"); FontSize = 14;
        var panel = new StackPanel { Margin = new Thickness(22) }; Content = panel;
        if (quick != null)
        {
            Title = "PodBridge · 快捷控制";
            DataContext = quick;
            foreach (object key in new object[] { "Surface","Text","Line","Accent","AccentText","Muted","Selection","SelectionText",typeof(Button),typeof(ComboBox) })
                Resources[key] = quick.Resources[key];
            if (quick.IsDemo)
            {
                _outputs.ItemsSource=quick.AudioOutputs; _outputs.SelectedIndex=0;
                _value.Text="音量  35%"; _volume.Value=35;
                _status.Text="演示模式";
            }
            Width = 388; Height = 506; MinHeight = 0;
            WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            var work = SystemParameters.WorkArea;
            Height = Math.Min(Height, work.Height - 24);
            Left = work.Right - Width - 14; Top = work.Bottom - Height - 14;
            var surface = Background;
            Background = Brushes.Transparent;
            Content = null;
            Content = new Border { Background = surface, CornerRadius = new CornerRadius(20),
                BorderBrush = dark ? Brushes.DimGray : Brushes.LightGray, BorderThickness = new Thickness(1),
                Child = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
            TextBlock Bound(string property, int size, bool bold = false)
            {
                var text = new TextBlock { FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis,
                    FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
                text.SetBinding(TextBlock.TextProperty, property);
                return text;
            }
            var header = new DockPanel();
            var settings = new Button { Content = "控制中心", Padding = new Thickness(9,4,9,4) };
            settings.Click += (_,_) => quick.OpenControlCenter();
            DockPanel.SetDock(settings, Dock.Right); header.Children.Add(settings);
            header.Children.Add(Bound(nameof(MainWindow.DeviceName),19,true));
            panel.Children.Add(header);
            panel.Children.Add(Bound(nameof(MainWindow.ConnectionText),13));
            var row = new System.Windows.Controls.Primitives.UniformGrid { Columns=3, Margin=new Thickness(0,16,0,16) };
            foreach(var (name,property) in new[]{("左耳","LeftBatteryText"),("右耳","RightBatteryText"),("充电仓","CaseBatteryText")})
            {
                var cell = new StackPanel { Margin=new Thickness(10) };
                cell.Children.Add(new TextBlock{ Text=name, FontSize=12, Opacity=.75 });
                var level=Bound(property,18,true);
                level.SetBinding(ToolTipProperty,property);
                cell.Children.Add(level);
                row.Children.Add(new Border{ Background=new SolidColorBrush(dark?Color.FromRgb(50,54,60):Colors.White),
                    Margin=new Thickness(2,0,2,0), CornerRadius=new CornerRadius(11), Child=cell });
            }
            panel.Children.Add(row);
            var actions = new System.Windows.Controls.Primitives.UniformGrid { Columns=2, Margin=new Thickness(0,0,0,12) };
            foreach(bool disconnect in new[]{false,true})
            {
                var command = new Button { Content=disconnect?"断开":"连接耳机", Height=33, Margin=new Thickness(2,0,2,0) };
                command.Click += async (_,_) => {
                    actions.IsEnabled=false;
                    try { var message=await quick.QuickConnectionAsync(disconnect); if(!_closed){await RefreshAsync(); _status.Text=message;} }
                    catch(Exception ex){ _status.Text=ex.Message; }
                    finally { actions.IsEnabled=true; }
                };
                if (!disconnect) command.Style=(Style)quick.Resources["PrimaryButton"];
                actions.Children.Add(command);
            }
            panel.Children.Add(actions);
            var ear = new CheckBox { Content="自动入耳检测", Foreground=Foreground, Margin=new Thickness(2,0,2,16) };
            ear.SetBinding(CheckBox.IsCheckedProperty,nameof(MainWindow.AutoEarDetection));
            panel.Children.Add(ear);
            _mute.Foreground = Foreground;
            _status.Opacity=.75;
            PreviewKeyDown += (_,e) => { if (e.Key == System.Windows.Input.Key.Escape) Close(); };
            Deactivated += (_,_) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsActive && !_outputs.IsDropDownOpen && !_closed && IsVisible) Close();
            }));
        }
        panel.Children.Add(new TextBlock { Text = "声音输出", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14) });
        panel.Children.Add(_outputs);
        var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 12) };
        var apply = new Button { Content = "切换到此输出", Padding = new Thickness(12, 5, 12, 5) };
        var refresh = new Button { Content = "刷新", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(apply); buttons.Children.Add(refresh); panel.Children.Add(buttons);
        panel.Children.Add(_value); panel.Children.Add(_volume); panel.Children.Add(_mute);
        _status.Margin = new Thickness(0, 12, 0, 0); _status.FontSize = 12; panel.Children.Add(_status);
        Loaded += async (_, _) => { if (quick?.IsDemo != true) await RefreshAsync(); };
        Closed += (_, _) => { _closed = true; ++_selectionGeneration; };
        _outputs.SelectionChanged += async (_, _) => await ReadVolumeAsync();
        refresh.Click += async (_, _) => await RefreshAsync();
        apply.Click += async (_, _) =>
        {
            if (_outputs.SelectedItem is not AudioOutput selected) return;
            apply.IsEnabled = false;
            try { _status.Text = await _windows.SetDefaultOutputAsync(selected.Id); }
            catch (Exception ex) { _status.Text = "切换失败：" + ex.Message; }
            finally { apply.IsEnabled = true; }
        };
        _volume.ValueChanged += async (_, _) => { _value.Text = $"音量：{(int)_volume.Value}% · 滚轮可调节"; if (!_loading) await WriteVolumeAsync(); };
        _volume.PreviewMouseWheel += (_, e) => { if (_volume.IsEnabled) { _volume.Value = Math.Clamp(_volume.Value + Math.Sign(e.Delta) * 5, 0, 100); e.Handled = true; } };
        _mute.Click += async (_, _) =>
        {
            if (_outputs.SelectedItem is not AudioOutput selected || _loading) return;
            try { await AudioEndpointControl.SetMuteAsync(selected.Id, _mute.IsChecked == true); }
            catch (Exception ex) { _status.Text = "静音未更改：" + ex.Message; }
        };
    }
    private async Task RefreshAsync()
    {
        try
        {
            var outputs = await _windows.GetAudioOutputsAsync();
            if (_closed) return;
            _outputs.ItemsSource = outputs; _outputs.SelectedItem = outputs.FirstOrDefault(o => o.IsDefault) ?? outputs.FirstOrDefault();
            _status.Text = outputs.Count == 0 ? "没有可用输出。" : "选择设备后点击切换；音量只作用于所选设备。";
        }
        catch (Exception ex) { if (!_closed) _status.Text = "读取失败：" + ex.Message; }
    }
    private async Task ReadVolumeAsync()
    {
        long generation = ++_selectionGeneration; _volume.IsEnabled = _mute.IsEnabled = false;
        if (_outputs.SelectedItem is not AudioOutput selected) return;
        try
        {
            var state = await AudioEndpointControl.ReadAsync(selected.Id);
            if (_closed || generation != _selectionGeneration) return;
            _loading = true; _volume.Value = state.VolumePercent; _mute.IsChecked = state.Muted; _loading = false;
            _value.Text = $"音量：{state.VolumePercent}% · 滚轮可调节";
            _volume.IsEnabled = _mute.IsEnabled = true;
        }
        catch (Exception ex) { if (!_closed && generation == _selectionGeneration) _status.Text = "读取音量失败：" + ex.Message; }
    }
    private async Task WriteVolumeAsync()
    {
        long generation = _selectionGeneration;
        if (_outputs.SelectedItem is not AudioOutput selected || !_volume.IsEnabled) return;
        await _volumeGate.WaitAsync();
        try
        {
            if (!_closed && generation == _selectionGeneration)
                await AudioEndpointControl.SetVolumeAsync(selected.Id, (int)_volume.Value);
        }
        catch (Exception ex) { if (!_closed) _status.Text = "音量未更改：" + ex.Message; }
        finally { _volumeGate.Release(); }
    }
}
