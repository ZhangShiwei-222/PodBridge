using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

// Application-resource assembly: retain the existing official product artwork.
string root = Directory.GetCurrentDirectory();
if (args.Length == 2 && args[0] == "--verify-exe")
{
    using var icon = Icon.ExtractAssociatedIcon(Path.GetFullPath(args[1])) ?? throw new InvalidOperationException("EXE icon missing.");
    using var bitmap = icon.ToBitmap();
    bitmap.Save(Path.Combine(root, "qa", "exe-icon-041.png"), ImageFormat.Png);
    Console.WriteLine($"EXE application icon extracted: {icon.Width}x{icon.Height}."); return;
}
using var product = new Bitmap(Path.Combine(root, "Assets", "AirPods2", "poster.png"));
int left = product.Width, top = product.Height, right = 0, bottom = 0;
for (int y = 0; y < product.Height; y++) for (int x = 0; x < product.Width; x++)
    if (product.GetPixel(x, y).A > 12) { left = Math.Min(left, x); top = Math.Min(top, y); right = Math.Max(right, x); bottom = Math.Max(bottom, y); }
var source = Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
Bitmap Render(int size)
{
    var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
    using var g = Graphics.FromImage(bitmap);
    g.SmoothingMode = SmoothingMode.AntiAlias; g.InterpolationMode = InterpolationMode.HighQualityBicubic;
    g.ScaleTransform(size / 256f, size / 256f);
    using var tile = new GraphicsPath();
    const float inset = 6, corner = 50, edge = 250;
    tile.AddArc(inset, inset, corner, corner, 180, 90); tile.AddArc(edge - corner, inset, corner, corner, 270, 90);
    tile.AddArc(edge - corner, edge - corner, corner, corner, 0, 90); tile.AddArc(inset, edge - corner, corner, corner, 90, 90); tile.CloseFigure();
    using var background = new SolidBrush(Color.FromArgb(43, 71, 88)); g.FillPath(background, tile);
    float scale = Math.Min(184f / source.Width, 210f / source.Height);
    float w = source.Width * scale, h = source.Height * scale;
    g.DrawImage(product, new RectangleF((256 - w) / 2, (256 - h) / 2, w, h), source, GraphicsUnit.Pixel);
    return bitmap;
}
int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
var images = new List<byte[]>();
foreach (int size in sizes)
{
    using var bitmap = Render(size);
    using var buffer = new MemoryStream(); bitmap.Save(buffer, ImageFormat.Png); images.Add(buffer.ToArray());
    if (size == 256) bitmap.Save(Path.Combine(root, "Assets", "PodBridge.png"), ImageFormat.Png);
}
using (var file = File.Create(Path.Combine(root, "Assets", "PodBridge.ico")))
using (var writer = new BinaryWriter(file))
{
    writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)sizes.Length);
    int offset = 6 + sizes.Length * 16;
    for (int i = 0; i < sizes.Length; i++)
    {
        writer.Write((byte)(sizes[i] == 256 ? 0 : sizes[i])); writer.Write((byte)(sizes[i] == 256 ? 0 : sizes[i]));
        writer.Write((byte)0); writer.Write((byte)0); writer.Write((ushort)1); writer.Write((ushort)32);
        writer.Write(images[i].Length); writer.Write(offset); offset += images[i].Length;
    }
    foreach (var image in images) writer.Write(image);
}
Console.WriteLine($"Application icon built: {sizes.Length} native sizes, artwork bounds {source}.");
