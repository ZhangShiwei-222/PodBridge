using System.Drawing;
using PodBridge.Services;

namespace PodBridge.Tests;

public static class TrayRendererCases
{
    public static void Run(Action<bool, string> check)
    {
        foreach (int value in new[] { 7, 97, 100 })
        {
            using var bitmap = TrayIconRenderer.Render(16, TrayBatteryDisplay.Average, value, value, null, Color.Black, fontSize: 32);
            int minX = 16, minY = 16, maxX = -1, maxY = -1;
            for (int y = 0; y < 16; y++) for (int x = 0; x < 16; x++)
                if (bitmap.GetPixel(x, y).A > 90) { minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y); }
            check(maxY - minY + 1 >= (value == 100 ? 8 : 10), $"Native 16px tray glyph {value} remains legible");
            check(minX >= 0 && maxX < 16 && minY >= 0 && maxY < 16, $"Tray glyph {value} is not clipped");
        }
        using var icon = TrayIconRenderer.CreateIcon(TrayBatteryDisplay.Average, 97, 97, null, Color.Black, false, 32, 20, new Size(24, 24));
        check(icon.Width == 24 && icon.Height == 24, "Multi-resolution tray ICO selects native 150-percent frame");
    }
}
