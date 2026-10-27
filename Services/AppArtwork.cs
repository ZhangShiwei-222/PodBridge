using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PodBridge.Services;

public static class AppArtwork
{
    private static readonly Lazy<ImageSource> CachedIcon = new(() =>
    {
        var image = BitmapFrame.Create(new Uri("pack://application:,,,/PodBridge;component/Assets/PodBridge.ico", UriKind.Absolute),
            BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        image.Freeze(); return image;
    });
    public static ImageSource Icon => CachedIcon.Value;
}
