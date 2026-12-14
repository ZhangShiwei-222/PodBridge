using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace PodBridge.Services;

public enum TrayBatteryDisplay { Minimum, Average, Left, Right, Case, Icon, Graphic, Split }

/// <summary>Tray presentation and transactional, action-based hotkeys. Use on the owner UI thread.</summary>
public sealed class DesktopShell : IDisposable
{
    private readonly Forms.NotifyIcon _tray;
    private readonly HwndSource _source;
    private readonly IntPtr _handle;
    private readonly Dictionary<string, Action> _actions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Forms.ToolStripMenuItem> _actionItems = new(StringComparer.Ordinal);
    private Dictionary<string, Registration> _registrations = new(StringComparer.Ordinal);
    private Icon? _icon;
    private int _nextHotkeyId = 0x4F12;
    private bool _disposed;
    private long _doubleClick;
    private string? _lastIconKey;
    private TrayBatteryDisplay _display = TrayBatteryDisplay.Average;
    private Color _color = Color.FromArgb(8, 126, 139);
    private int? _left, _right, _case;
    private string _deviceName = "PodBridge";
    private bool _charging, _caseCharging;
    private bool _dimmed;
    private int _fontSize = 30, _lowThreshold = 20;
    private sealed record Registration(int Id, uint Modifiers, uint Key);

    public DesktopShell(Window owner, Action show, Action preview, Action exit, Action? hotkey = null)
    {
        // A message-only window keeps hotkeys independent of the deferred control center.
        _source = new HwndSource(new HwndSourceParameters("PodBridge.Hotkeys")
        { ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 0, Height = 0 });
        _handle = _source.Handle;
        _source.AddHook(Hook);
        _actions["show"] = show;
        _actions["popup"] = preview;
        _actions["toggle"] = hotkey ?? show;
        _actions["exit"] = exit;
        var menu = new Forms.ContextMenuStrip();
        AddMenu(menu, "show", "打开耳机控制中心");
        AddMenu(menu, "popup", "显示电量弹窗");
        AddMenu(menu, "connect", "连接耳机");
        AddMenu(menu, "disconnect", "断开耳机");
        AddMenu(menu, "pause15", "暂停自动连接 15 分钟");
        AddMenu(menu, "pause60", "暂停自动连接 1 小时");
        AddMenu(menu, "resume-auto", "恢复自动连接");
        AddMenu(menu, "output", "声音输出与音量");
        AddMenu(menu, "skip-speech", "跳过通知朗读");
        menu.Items.Add(new Forms.ToolStripSeparator());
        AddMenu(menu, "toggle", "播放 / 暂停");
        AddMenu(menu, "previous", "上一首");
        AddMenu(menu, "next", "下一首");
        AddMenu(menu, "mute", "静音 / 恢复声音");
        menu.Items.Add(new Forms.ToolStripSeparator());
        AddMenu(menu, "exit", "退出 PodBridge");
        _tray = new Forms.NotifyIcon { Text = "PodBridge · 等待耳机信息", ContextMenuStrip = menu, Visible = true };
        _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left && Environment.TickCount64 - _doubleClick > 150) Invoke("quick"); };
        _tray.DoubleClick += (_, _) => { _doubleClick = Environment.TickCount64; Invoke("show"); };
        UpdateBattery(null);
    }

    public void SetPause(DateTimeOffset? until)
    {
        var item = _actionItems["resume-auto"];
        item.Visible = until.HasValue;
        item.Text = until.HasValue ? $"恢复自动连接（已暂停至 {until.Value.LocalDateTime:HH:mm}）" : "恢复自动连接";
    }
    private void AddMenu(Forms.ContextMenuStrip menu, string action, string label)
    {
        var item = new Forms.ToolStripMenuItem(label) { Enabled = _actions.ContainsKey(action) };
        item.Click += (_, _) => Invoke(action);
        menu.Items.Add(item); _actionItems[action] = item;
    }
    private void Invoke(string action)
    {
        if (!_disposed && _actions.TryGetValue(action, out var callback)) callback();
    }
    public void SetActionHandler(string action, Action callback)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        ArgumentNullException.ThrowIfNull(callback);
        _actions[action] = callback;
        if (_actionItems.TryGetValue(action, out var item)) item.Enabled = true;
    }
    private IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0312 && !_disposed)
        {
            foreach (var pair in _registrations)
                if (pair.Value.Id == wParam.ToInt32()) { Invoke(pair.Key); handled = true; break; }
        }
        return IntPtr.Zero;
    }
    public bool ApplyHotkey(string text, out string message)
    {
        // Keep all other actions when the legacy play/pause editor is used.
        var requested = _registrations.ToDictionary(p => p.Key, p => FormatHotkey(p.Value.Modifiers, p.Value.Key), StringComparer.Ordinal);
        requested["toggle"] = text;
        return ApplyHotkeys(requested, out message);
    }

    /// <summary>Replace the entire hotkey configuration. Empty values disable an action.
    /// A conflict leaves every previous registration active, including edits and swaps.</summary>
    public bool ApplyHotkeys(IReadOnlyDictionary<string, string> bindings, out string message)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(bindings);
        var parsed = new Dictionary<string, (uint Modifiers, uint Key)>(StringComparer.Ordinal);
        var combinations = new HashSet<(uint, uint)>();
        foreach (var pair in bindings)
        {
            if (string.IsNullOrWhiteSpace(pair.Value)) continue;
            if (!_actions.ContainsKey(pair.Key)) { message = "动作尚未配置：" + pair.Key; return false; }
            if (!TryParseHotkey(pair.Value, out uint modifiers, out uint key))
            { message = "热键格式无效。示例：Ctrl+Alt+P、Ctrl+Shift+F8。"; return false; }
            if (!combinations.Add((modifiers, key)))
            { message = "多个动作不能使用同一组热键；原配置已保留。"; return false; }
            parsed[pair.Key] = (modifiers, key);
        }
        var next = new Dictionary<string, Registration>(StringComparer.Ordinal);
        var newlyRegistered = new List<Registration>();
        foreach (var pair in parsed)
        {
            // Reuse the OS registration by chord, allowing two actions to swap their keys.
            var reuse = _registrations.Values.FirstOrDefault(r => r.Modifiers == pair.Value.Modifiers && r.Key == pair.Value.Key);
            if (reuse is not null) { next[pair.Key] = reuse; continue; }
            int id = AllocateId(newlyRegistered);
            var registration = new Registration(id, pair.Value.Modifiers, pair.Value.Key);
            if (!RegisterHotKey(_handle, id, registration.Modifiers | 0x4000, registration.Key))
            {
                foreach (var pending in newlyRegistered) UnregisterHotKey(_handle, pending.Id);
                message = "热键被占用或无法注册：" + FormatHotkey(registration.Modifiers, registration.Key) + "；原配置已保留。";
                return false;
            }
            newlyRegistered.Add(registration); next[pair.Key] = registration;
        }
        foreach (var old in _registrations.Values)
            if (!next.Values.Any(r => r.Id == old.Id)) UnregisterHotKey(_handle, old.Id);
        _registrations = next;
        message = $"已应用 {next.Count} 个热键。";
        return true;
    }
    private int AllocateId(List<Registration> pending)
    {
        for (int count = 0; count < 0xBFFF; count++)
        {
            if (++_nextHotkeyId >= 0xC000) _nextHotkeyId = 1;
            if (!_registrations.Values.Any(r => r.Id == _nextHotkeyId) && !pending.Any(r => r.Id == _nextHotkeyId)) return _nextHotkeyId;
        }
        throw new InvalidOperationException("没有可用热键标识。");
    }
    public static bool TryParseHotkey(string? text, out uint modifiers, out uint key)
    {
        modifiers = 0; key = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || parts.Any(string.IsNullOrWhiteSpace)) return false;
        foreach (string part in parts[..^1])
        {
            uint bit = part.ToLowerInvariant() switch { "alt" => 1, "ctrl" or "control" => 2, "shift" => 4, _ => 0 };
            if (bit == 0 || (modifiers & bit) != 0) return false;
            modifiers |= bit;
        }
        string last = parts[^1].ToUpperInvariant();
        if (last.Length == 1 && char.IsAsciiLetterOrDigit(last[0])) key = last[0];
        else if (last.StartsWith('F') && int.TryParse(last[1..], out int fn) && fn is >= 1 and <= 12) key = (uint)(0x6F + fn);
        else key = last switch { "SPACE" => 0x20, "UP" => 0x26, "DOWN" => 0x28, "LEFT" => 0x25, "RIGHT" => 0x27, _ => 0 };
        return key != 0;
    }
    private static string FormatHotkey(uint modifiers, uint key)
    {
        var parts = new List<string>();
        if ((modifiers & 2) != 0) parts.Add("Ctrl");
        if ((modifiers & 1) != 0) parts.Add("Alt");
        if ((modifiers & 4) != 0) parts.Add("Shift");
        parts.Add(key is >= 0x70 and <= 0x7B ? "F" + (key - 0x6F) : key switch
        { 0x20 => "Space", 0x26 => "Up", 0x28 => "Down", 0x25 => "Left", 0x27 => "Right", _ => ((char)key).ToString() });
        return string.Join('+', parts);
    }

    public void ConfigureTray(TrayBatteryDisplay display, string color = "#087E8B", int fontSize = 30, int lowThreshold = 20)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!Enum.IsDefined(display)) throw new ArgumentOutOfRangeException(nameof(display));
        // Explicit RGB only; do not accept arbitrary named system colors or transparency.
        if (color.Length != 7 || color[0] != '#' || !int.TryParse(color.AsSpan(1), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out int rgb))
            throw new ArgumentException("托盘颜色须为 #RRGGBB。", nameof(color));
        _display = display; _color = Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
        _fontSize = Math.Clamp(fontSize, 12, 32); _lowThreshold = Math.Clamp(lowThreshold, 5, 50);
        RefreshTray();
    }
    public void UpdateBattery(int? percent) => UpdateBattery(percent, null, null);
    public void SetDimmed(bool dimmed)
    {
        if (_disposed || _dimmed == dimmed) return;
        _dimmed = dimmed; RefreshTray();
    }
    public void UpdateBattery(int? left, int? right, int? caseBattery, string? deviceName = null, bool charging = false, bool caseCharging = false)
    {
        if (_disposed) return;
        if (_lastIconKey!=null && _left==left && _right==right && _case==caseBattery && _deviceName==deviceName
            && _charging==charging && _caseCharging==caseCharging) return;
        _left = ValidPercent(left); _right = ValidPercent(right); _case = ValidPercent(caseBattery);
        _deviceName = string.IsNullOrWhiteSpace(deviceName) ? "PodBridge" : deviceName;
        _charging = charging; _caseCharging = caseCharging;
        RefreshTray();
    }
    private static int? ValidPercent(int? value) => value is >= 0 and <= 100 ? value : null;
    public static int? SelectBattery(TrayBatteryDisplay display, int? left, int? right, int? caseBattery)
    {
        left = ValidPercent(left); right = ValidPercent(right); caseBattery = ValidPercent(caseBattery);
        var ears = new[] { left, right }.Where(v => v.HasValue).Select(v => v!.Value).ToArray();
        return display switch
        {
            TrayBatteryDisplay.Left => left, TrayBatteryDisplay.Right => right, TrayBatteryDisplay.Case => caseBattery,
            TrayBatteryDisplay.Minimum => ears.Length > 0 ? ears.Min() : null,
            TrayBatteryDisplay.Average => ears.Length > 0 ? (int)Math.Round(ears.Average()) : null, _ => null
        };
    }
    public static string BuildTooltip(string device, int? left, int? right, int? caseBattery)
    {
        string Level(int? value) => ValidPercent(value) is int percent ? percent + "%" : "—";
        // NotifyIcon permits 127 characters; reserve space for the actual battery values.
        string name = device.Replace('\r', ' ').Replace('\n', ' ');
        if (name.Length > 65) name = name[..64] + "…";
        return $"{name}\n左耳 {Level(left)} · 右耳 {Level(right)} · 盒 {Level(caseBattery)}";
    }
    private void RefreshTray()
    {
        string tooltip = BuildTooltip(_deviceName, _left, _right, _case);
        if (_tray.Text != tooltip) _tray.Text = tooltip;
        int? percent = SelectBattery(_display, _left, _right, _case);
        Color color = Color.FromArgb(_dimmed ? 105 : 255, _color);
        bool charging = _display == TrayBatteryDisplay.Case ? _caseCharging : _charging;
        string key = $"{percent}:{_display}:{color.ToArgb()}:{charging}:{_fontSize}:{_lowThreshold}:{_left}:{_right}";
        if (_lastIconKey == key) return;
        Icon icon = TrayIconRenderer.CreateIcon(_display, _left, _right, _case, color, charging,
            _fontSize, _lowThreshold, Forms.SystemInformation.SmallIconSize);
        var previous = _icon; _icon = icon; _tray.Icon = icon; previous?.Dispose();
        _lastIconKey = key;
    }
    public void Notify(string title, string text)
    {
        if (_disposed) return;
        _tray.BalloonTipTitle = title; _tray.BalloonTipText = text; _tray.BalloonTipIcon = Forms.ToolTipIcon.Info;
        _tray.ShowBalloonTip(5000);
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        foreach (var registration in _registrations.Values) UnregisterHotKey(_handle, registration.Id);
        _registrations.Clear(); _actions.Clear();
        _source.RemoveHook(Hook); _source.Dispose();
        _tray.Visible = false; _tray.ContextMenuStrip?.Dispose(); _tray.Dispose(); _icon?.Dispose(); _icon = null;
    }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
}


