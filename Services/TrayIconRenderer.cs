using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace PodBridge.Services;

/// <summary>Fits the glyph ink, rather than the font's padded line box, to the notification icon.</summary>
public static class TrayIconRenderer
{
    public static Bitmap Render(int size, TrayBatteryDisplay display, int? left, int? right, int? caseBattery,
        Color normal, bool charging = false, int fontSize = 30, int lowThreshold = 20)
    {
        if (size is < 16 or > 128) throw new ArgumentOutOfRangeException(nameof(size));
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        int opacity = normal.A;
        normal = Color.FromArgb(255, normal);
        {
        using var g = Graphics.FromImage(bitmap);
        g.ScaleTransform(size / 32f, size / 32f);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int? percent = DesktopShell.SelectBattery(display, left, right, caseBattery);
        Color BatteryColor(int? level) => charging ? Color.FromArgb(normal.A, 45, 183, 106)
            : (display == TrayBatteryDisplay.Case ? level < lowThreshold : level <= lowThreshold)
                ? Color.FromArgb(normal.A, 230, 80, 70) : normal;
        using var brush = new SolidBrush(BatteryColor(percent));
        if (display is TrayBatteryDisplay.Graphic or TrayBatteryDisplay.Split)
        {
            int?[] values = { left, right };
            for (int i = 0; i < 2; i++)
            {
                using var component = new SolidBrush(BatteryColor(values[i]));
                if (display == TrayBatteryDisplay.Split)
                    DrawFitted(g, values[i]?.ToString() ?? "—", component, new RectangleF(1, i * 16 + 1, 30, 14));
                else
                {
                    int x = 3 + i * 16;
                    using var pen = new Pen(normal, 1.5f);
                    g.DrawRectangle(pen, x, 5, 10, 24); g.FillRectangle(component, x + 3, 2, 4, 3);
                    if (values[i] is { } level)
                    { float height = 20 * Math.Clamp(level, 0, 100) / 100f; g.FillRectangle(component, x + 2, 27 - height, 6, height); }
                    else DrawFitted(g, "?", component, new RectangleF(x + 1, 10, 8, 12));
                }
            }
        }
        else if (percent is not null)
        {
            float height = Math.Clamp(fontSize, 12, 32) - 2;
            DrawFitted(g, percent.Value.ToString(), brush, new RectangleF(1, (32 - height) / 2, 30, height));
        }
        else
        {
            using var pen = new Pen(brush, 3);
            g.DrawArc(pen, 6, 5, 20, 22, 180, 180);
            g.FillRectangle(brush, 4, 16, 6, 11); g.FillRectangle(brush, 22, 16, 6, 11);
        }
        if (charging) g.FillPolygon(brush, new[] { new Point(29, 20), new Point(25, 26), new Point(28, 26), new Point(26, 31), new Point(32, 24), new Point(29, 24) });
        }
        if (opacity < 255)
        {
            // Apply opacity after compositing, so overlapping charging marks and
            // antialiased glyphs have the same output-state opacity.
            var bits = bitmap.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                byte[] pixels = new byte[Math.Abs(bits.Stride) * size];
                System.Runtime.InteropServices.Marshal.Copy(bits.Scan0, pixels, 0, pixels.Length);
                for (int i = 3; i < pixels.Length; i += 4) pixels[i] = (byte)((pixels[i] * opacity + 127) / 255);
                System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bits.Scan0, pixels.Length);
            }
            finally { bitmap.UnlockBits(bits); }
        }
        return bitmap;
    }
    private static void DrawFitted(Graphics g, string text, Brush brush, RectangleF area)
    {
        using var path = new GraphicsPath();
        using var family = new FontFamily("Segoe UI");
        path.AddString(text, family, (int)FontStyle.Bold, 32, PointF.Empty, StringFormat.GenericTypographic);
        var bounds = path.GetBounds();
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        float scale = Math.Min(area.Width / bounds.Width, area.Height / bounds.Height);
        // Three digits need a condensed face to remain readable in a 16px
        // notification slot; preserve height instead of shrinking all axes.
        float scaleY = text.Length == 3 && text.All(char.IsDigit)
            ? Math.Min(area.Height / bounds.Height, scale * 1.65f) : scale;
        using var transform = new Matrix();
        transform.Translate(-bounds.X, -bounds.Y);
        transform.Scale(scale, scaleY, MatrixOrder.Append);
        transform.Translate(area.X + (area.Width - bounds.Width * scale) / 2,
            area.Y + (area.Height - bounds.Height * scaleY) / 2, MatrixOrder.Append);
        path.Transform(transform); g.FillPath(brush, path);
    }
    public static Icon CreateIcon(TrayBatteryDisplay display, int? left, int? right, int? caseBattery,
        Color normal, bool charging, int fontSize, int lowThreshold, Size requestedSize)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64 };
        var frames = new List<byte[]>();
        foreach (int size in sizes)
        {
            using var bitmap = Render(size, display, left, right, caseBattery, normal, charging, fontSize, lowThreshold);
            using var png = new MemoryStream(); bitmap.Save(png, ImageFormat.Png); frames.Add(png.ToArray());
        }
        using var ico = new MemoryStream();
        using (var writer = new BinaryWriter(ico, System.Text.Encoding.UTF8, true))
        {
            writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                writer.Write((byte)sizes[i]); writer.Write((byte)sizes[i]); writer.Write((byte)0); writer.Write((byte)0);
                writer.Write((ushort)1); writer.Write((ushort)32); writer.Write(frames[i].Length); writer.Write(offset); offset += frames[i].Length;
            }
            foreach (var frame in frames) writer.Write(frame);
        }
        ico.Position = 0;
        using var icon = new Icon(ico, requestedSize);
        return (Icon)icon.Clone();
    }
}
