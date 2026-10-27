using System;
using PodBridge.Services;

namespace PodBridge.Tests;

public static class ShellCases
{
    public static void Run(Action<bool, string> check)
    {
        foreach (var item in new[] { (level: 80, charging: false), (level: 5, charging: false), (level: 80, charging: true) })
        {
            using var full = TrayIconRenderer.Render(32, TrayBatteryDisplay.Average, item.level, item.level, null, System.Drawing.Color.FromArgb(255, 8, 126, 139), item.charging);
            using var dim = TrayIconRenderer.Render(32, TrayBatteryDisplay.Average, item.level, item.level, null, System.Drawing.Color.FromArgb(105, 8, 126, 139), item.charging);
            int fullAlpha = 0, dimAlpha = 0;
            for (int y = 0; y < 32; y++) for (int x = 0; x < 32; x++)
            { fullAlpha = Math.Max(fullAlpha, full.GetPixel(x, y).A); dimAlpha = Math.Max(dimAlpha, dim.GetPixel(x, y).A); }
            check(fullAlpha > dimAlpha && dimAlpha > 0 && dimAlpha <= 105, "Inactive output dims actual icon ink, including low and charging colors");
        }
        check(!DesktopShell.TryParseHotkey(null, out _, out _), "Null hotkey rejected");
        check(!DesktopShell.TryParseHotkey("Ctrl++P", out _, out _), "Empty modifier rejected");
        check(!DesktopShell.TryParseHotkey("Ctrl+P+", out _, out _), "Trailing empty key rejected");
        check(DesktopShell.TryParseHotkey("Ctrl+Alt+Space", out uint modifiers, out uint key) && modifiers == 3 && key == 0x20, "Space key parsed");
        check(DesktopShell.TryParseHotkey("Ctrl+Up", out modifiers, out key) && modifiers == 2 && key == 0x26, "Arrow key parsed");
        check(DesktopShell.SelectBattery(TrayBatteryDisplay.Minimum, 84, 63, 20) == 63, "Tray minimum uses ears not case");
        check(DesktopShell.SelectBattery(TrayBatteryDisplay.Average, 80, 60, 20) == 70, "Tray average combines known ears");
        check(DesktopShell.SelectBattery(TrayBatteryDisplay.Average, null, 63, null) == 63, "Tray single ear remains exact");
        check(DesktopShell.SelectBattery(TrayBatteryDisplay.Left, null, 63, 20) is null, "Missing chosen ear stays unknown");
        check(DesktopShell.SelectBattery(TrayBatteryDisplay.Case, 80, 60, 23) == 23, "Tray case selection");
        check(DesktopShell.SelectBattery(TrayBatteryDisplay.Minimum, -1, 101, 20) is null, "Invalid readings stay unknown");
        check(DesktopShell.SelectBattery(TrayBatteryDisplay.Icon, 80, 60, 20) is null, "Icon mode has no numeric value");
        string tooltip = DesktopShell.BuildTooltip(new string('耳', 180), 100, null, 23);
        check(tooltip.Length <= 127 && tooltip.Contains("100%") && tooltip.Contains("23%") && tooltip.Contains("右耳 —"), "Tooltip bounded while preserving component values");
    }
}
