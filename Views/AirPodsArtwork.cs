using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PodBridge.Views;

/// <summary>Plays locally cached Apple Shared Device Assets; no procedural product drawing.</summary>
public sealed class AirPodsArtwork : FrameworkElement
{
    public static readonly DependencyProperty CustomImageProperty = DependencyProperty.Register(nameof(CustomImage), typeof(ImageSource), typeof(AirPodsArtwork),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, CustomImageChanged));
    public ImageSource? CustomImage { get => (ImageSource?)GetValue(CustomImageProperty); set => SetValue(CustomImageProperty, value); }
    private static void CustomImageChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var art = (AirPodsArtwork)sender;
        art.ReleaseMedia();
        if (art.IsLoaded && args.NewValue is null) art.LoadMedia();
    }
    private MediaPlayer? _player;
    private BitmapImage? _poster;
    private bool _opened, _open = true, _animate;
    private string _stage = "";
    private static string Asset(string name) => PodBridge.Services.BundledContent.PathFor("Assets/AirPods2/" + name);
    public double OpenProgress { get; set; } = 1;
    public bool DarkTheme { get; set; }
    public AirPodsArtwork()
    {
        Loaded += (_, _) => LoadMedia();
        Unloaded += (_, _) => ReleaseMedia();
        IsVisibleChanged += (_, _) => { if (!IsVisible) ReleaseMedia(); else if (IsLoaded) LoadMedia(); };
    }
    private void ReleaseMedia()
    {
        var player = _player;
        _player = null; _opened = false; _poster = null;
        player?.Close();
        InvalidateVisual();
    }
    private void LoadMedia()
    {
        if (CustomImage is not null) { InvalidateVisual(); return; }
        if (_player is not null) return;
        if (_poster is null && File.Exists(Asset("poster.png")))
        {
            _poster = new BitmapImage(); _poster.BeginInit(); _poster.DecodePixelWidth = 560; _poster.CacheOption = BitmapCacheOption.OnLoad;
            _poster.UriSource = new Uri(Asset("poster.png")); _poster.EndInit(); _poster.Freeze();
        }
        // Settings use the still poster. Create a video decoder only for a
        // visible animated popup, so a hidden settings window does not retain it.
        if (!_animate || !IsVisible || !File.Exists(Asset("loop.mp4"))) { InvalidateVisual(); return; }
        _player = new MediaPlayer { Volume = 0, IsMuted = true, ScrubbingEnabled = true };
        var current = _player;
        _player.MediaOpened += (_, _) =>
        {
            if (_player != current) return;
            _opened = true; InvalidateVisual();
            if (_open && _animate && IsVisible) _player?.Play(); else { if (_player is not null) _player.Position = TimeSpan.FromSeconds(.05); _player?.Pause(); }
        };
        _player.MediaFailed += (_, _) => { if (_player != current) return; _opened = false; InvalidateVisual(); };
        _player.MediaEnded += (_, _) =>
        {
            if (_player != current) return;
            if (_stage == "intro") { _stage = "loop"; _opened = false; _player.Open(new Uri(Asset("loop.mp4"))); }
            else _player.Position = TimeSpan.Zero;
            if (_open && _animate && IsVisible) _player.Play();
        };
        _stage = File.Exists(Asset("intro.mp4")) ? "intro" : "loop";
        _player.Open(new Uri(Asset(_stage + ".mp4")));
        InvalidateVisual();
    }
    public void SetOpen(bool open, bool animate = true)
    {
        _open = open; _animate = animate && SystemParameters.ClientAreaAnimation;
        InvalidateVisual();
        if (_animate && open && IsVisible && _player is null) LoadMedia();
        if (_player is null) return;
        if (open && _animate && IsVisible) _player.Play(); else _player.Pause();
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double width = Math.Min(ActualWidth, ActualHeight * 1.5), height = width / 1.5;
        if (width <= 0 || height <= 0) return;
        var area = new Rect((ActualWidth - width) / 2, (ActualHeight - height) / 2, width, height);
        ImageSource? still = CustomImage ?? _poster;
        if (CustomImage is null && _opened && _player is not null && _animate) dc.DrawVideo(_player, area);
        else if (still is not null && still.Width > 0 && still.Height > 0)
        {
            double h = Math.Min(ActualHeight, ActualWidth * still.Height / still.Width);
            double w = h * still.Width / still.Height;
            dc.DrawImage(still, new Rect((ActualWidth - w) / 2, (ActualHeight - h) / 2, w, h));
        }
    }
}
