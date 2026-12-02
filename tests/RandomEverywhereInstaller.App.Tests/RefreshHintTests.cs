using System.Windows.Media.Imaging;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.App.ViewModels;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    // The REFRESH help popup showed a still picture and the setup refuses loose .gif files: the animation must travel inside the program and have several frames.
    private static void RefreshAnimationIsEmbedded()
    {
        using var stream = typeof(AnimatedGifImage).Assembly.GetManifestResourceStream(CompanionViewModel.RefreshGifResource);
        Check(stream is not null, "The REFRESH animation is not embedded in the program.");
        var decoder = new GifBitmapDecoder(stream!, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        Check(decoder.Frames.Count > 1, "The REFRESH animation has a single frame.");
    }
}