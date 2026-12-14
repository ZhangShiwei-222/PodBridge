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
    public SoundOutputWindow(WindowsIntegration windows, bool dark)
    {
        Icon = AppArtwork.Icon;
        _windows = windows;
        Title = "声音输出 · PodBridge"; Width = 430; Height = 320; MinWidth = 360; MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; ShowInTaskbar = false; Topmost = true;
        Background = new SolidColorBrush(dark ? Color.FromRgb(32, 32, 32) : Color.FromRgb(247, 248, 250));
        Foreground = dark ? Brushes.WhiteSmoke : Brushes.Black;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"); FontSize = 14;
        var panel = new StackPanel { Margin = new Thickness(22) }; Content = panel;
        panel.Children.Add(new TextBlock { Text = "声音输出", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14) });
        panel.Children.Add(_outputs);
        var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 12) };
        var apply = new Button { Content = "切换到此输出", Padding = new Thickness(12, 5, 12, 5) };
        var refresh = new Button { Content = "刷新", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(apply); buttons.Children.Add(refresh); panel.Children.Add(buttons);
        panel.Children.Add(_value); panel.Children.Add(_volume); panel.Children.Add(_mute);
        _status.Margin = new Thickness(0, 12, 0, 0); _status.FontSize = 12; panel.Children.Add(_status);
        Loaded += async (_, _) => await RefreshAsync();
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
