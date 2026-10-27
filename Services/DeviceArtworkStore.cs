using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PodBridge.Services;

public static class DeviceArtworkStore
{
    private static string PathFor(ulong address)
    {
        if (address == 0 || address > 0xFFFFFFFFFFFFUL) throw new ArgumentOutOfRangeException(nameof(address));
        return Path.Combine(SettingsStore.DataDirectory, "artwork", address.ToString("X12") + ".png");
    }
    public static BitmapSource? Load(ulong address)
    {
        try { string path = PathFor(address); return File.Exists(path) ? Decode(path) : null; }
        catch (Exception) { return null; }
    }
    private static BitmapSource Decode(string path)
    {
        if (new FileInfo(path).Length > 10 * 1024 * 1024) throw new InvalidDataException("请选择小于 10 MB 的图片。");
        using var stream = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var source = decoder.Frames[0];
        if (source.PixelWidth <= 0 || source.PixelHeight <= 0 || source.PixelWidth > 8192 || source.PixelHeight > 8192)
            throw new InvalidDataException("图片尺寸超出支持范围。");
        double scale = Math.Min(1, 1024d / Math.Max(source.PixelWidth, source.PixelHeight));
        BitmapSource bitmap = scale < 1 ? new TransformedBitmap(source, new ScaleTransform(scale, scale)) : source;
        bitmap.Freeze(); return bitmap;
    }
    public static BitmapSource Import(ulong address, string sourcePath)
    {
        var bitmap = Decode(sourcePath);
        string path = PathFor(address); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Re-encode pixels only: do not retain source EXIF or arbitrary input paths.
        var pixels = new FormatConvertedBitmap(bitmap, PixelFormats.Pbgra32, null, 0); pixels.Freeze();
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(pixels));
        string temporary = path + ".tmp";
        using (var stream = File.Create(temporary)) encoder.Save(stream);
        File.Move(temporary, path, true); return Load(address)!;
    }
    public static void Reset(ulong address)
    {
        string path = PathFor(address);
        if (File.Exists(path)) File.Move(path, path + "." + Guid.NewGuid().ToString("N") + ".bak");
    }
}
