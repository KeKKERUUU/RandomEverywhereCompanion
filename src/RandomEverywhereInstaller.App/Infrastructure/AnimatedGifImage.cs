using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace RandomEverywhereInstaller.App.Infrastructure;

/// <summary>
/// An image that plays an animated GIF in a loop. WPF decodes every frame but never animates a GIF by itself (MediaElement and Image both show it still),
/// so the frames are composed once (offsets and disposal honoured) and shown in turn by a timer that runs only while the control is on screen.
/// </summary>
public sealed class AnimatedGifImage : Image
{
    public static readonly DependencyProperty GifResourceProperty = DependencyProperty.Register(nameof(GifResource), typeof(string), typeof(AnimatedGifImage),
        new PropertyMetadata(null, (d, _) => ((AnimatedGifImage)d).Load()));

    private readonly List<(BitmapSource Frame, TimeSpan Delay)> _frames = [];
    private readonly DispatcherTimer _timer = new();
    private int _index;

    public AnimatedGifImage()
    {
        Stretch = Stretch.Uniform;
        _timer.Tick += (_, _) => Advance();
        IsVisibleChanged += (_, _) => Restart();
        Unloaded += (_, _) => _timer.Stop();
    }

    /// <summary>Name of an animated GIF embedded in the program (manifest resource).</summary>
    public string? GifResource { get => (string?)GetValue(GifResourceProperty); set => SetValue(GifResourceProperty, value); }

    private void Load()
    {
        _timer.Stop(); _frames.Clear(); _index = 0; Source = null;
        if (string.IsNullOrEmpty(GifResource)) return;
        try
        {
            using var stream = typeof(AnimatedGifImage).Assembly.GetManifestResourceStream(GifResource);
            if (stream is null) return;
            var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            Compose(decoder);
        }
        catch (Exception error) when (error is IOException or NotSupportedException or InvalidOperationException or FileFormatException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("The animation could not be loaded: {0}", error.Message);
            _frames.Clear();
        }
        Restart();
    }

    private static T Meta<T>(BitmapMetadata? metadata, string query, T fallback)
    {
        try { return metadata is not null && metadata.ContainsQuery(query) ? (T)Convert.ChangeType(metadata.GetQuery(query), typeof(T), System.Globalization.CultureInfo.InvariantCulture) : fallback; }
        catch (Exception error) when (error is InvalidCastException or FormatException or OverflowException or NotSupportedException) { return fallback; }
    }

    private void Compose(GifBitmapDecoder decoder)
    {
        var screen = decoder.Metadata;
        int width = Meta(screen, "/logscrdesc/Width", decoder.Frames[0].PixelWidth), height = Meta(screen, "/logscrdesc/Height", decoder.Frames[0].PixelHeight);
        BitmapSource? canvas = null, beforeFrame = null;
        var previousDisposal = 0; var previousRect = Rect.Empty;
        foreach (var frame in decoder.Frames)
        {
            var metadata = frame.Metadata as BitmapMetadata;
            var rect = new Rect(Meta(metadata, "/imgdesc/Left", 0), Meta(metadata, "/imgdesc/Top", 0), frame.PixelWidth, frame.PixelHeight);
            var delay = Meta(metadata, "/grctlext/Delay", 10) * 10;
            var disposal = Meta(metadata, "/grctlext/Disposal", 0);
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                if (canvas is not null)
                {
                    // The previous frame asked to be erased (2) or undone (3) before this one is drawn.
                    var basis = previousDisposal == 3 && beforeFrame is not null ? beforeFrame : canvas;
                    if (previousDisposal == 2 && !previousRect.IsEmpty)
                        context.PushClip(Geometry.Combine(new RectangleGeometry(new Rect(0, 0, width, height)), new RectangleGeometry(previousRect), GeometryCombineMode.Exclude, null));
                    context.DrawImage(basis, new Rect(0, 0, width, height));
                    if (previousDisposal == 2 && !previousRect.IsEmpty) context.Pop();
                }
                context.DrawImage(frame, rect);
            }
            var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual); target.Freeze();
            beforeFrame = canvas; canvas = target;
            previousDisposal = disposal; previousRect = rect;
            _frames.Add((target, TimeSpan.FromMilliseconds(delay <= 10 ? 100 : delay)));
        }
    }

    private void Restart()
    {
        _timer.Stop();
        if (_frames.Count == 0) return;
        _index = 0; Source = _frames[0].Frame;
        if (_frames.Count < 2 || !IsVisible) return;
        _timer.Interval = _frames[0].Delay; _timer.Start();
    }

    private void Advance()
    {
        _index = (_index + 1) % _frames.Count;
        Source = _frames[_index].Frame;
        _timer.Interval = _frames[_index].Delay;
    }
}
