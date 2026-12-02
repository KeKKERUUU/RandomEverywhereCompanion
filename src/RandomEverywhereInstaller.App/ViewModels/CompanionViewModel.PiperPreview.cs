using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using RandomEverywhereInstaller.App.Infrastructure;
using RandomEverywhereInstaller.App.Services;

namespace RandomEverywhereInstaller.App.ViewModels;

public sealed partial class CompanionViewModel
{
    private CancellationTokenSource? _previewCancellation;
    private MediaPlayer? _previewPlayer;
    private string? _previewFile;
    private string _previewStatus = "";
    public string CatalogPreviewStatus { get => _previewStatus; private set => SetProperty(ref _previewStatus, value); }
    public ICommand PreviewCatalogVoiceCommand { get; private set; } = null!;
    public ICommand StopCatalogPreviewCommand { get; private set; } = null!;
    private void InitializeCatalogPreview()
    {
        PreviewCatalogVoiceCommand = new AsyncRelayCommand(PreviewCatalogVoiceAsync,
            () => !IsBusy && _previewCancellation is null && PiperPreviewSample.Address(CatalogVoice?.PreviewKey) is not null);
        StopCatalogPreviewCommand = new RelayCommand(StopCatalogPreview, () => _previewCancellation is not null);
    }
    private async Task PreviewCatalogVoiceAsync()
    {
        var key = CatalogVoice?.PreviewKey;
        if (key is null) return;
        StopCatalogPreview();
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        _previewCancellation = cancellation;
        CatalogPreviewStatus = T("C.Preview.Loading");
        RefreshCommands();
        try
        {
            var bytes = await PiperPreviewSample.DownloadAsync(key, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_previewCancellation, cancellation)) return;
            _previewFile = Path.Combine(GetDataDirectory("Temp"), "RE-PiperPreview-" + Guid.NewGuid().ToString("N") + ".mp3");
            using (var file = new FileStream(_previewFile, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(bytes);
            var player = new MediaPlayer { Volume = 0.7 };
            _previewPlayer = player;
            player.MediaOpened += (_, _) =>
            {
                if (!ReferenceEquals(_previewPlayer, player)) return;
                CatalogPreviewStatus = T("C.Preview.Playing");
                player.Play();
            };
            player.MediaEnded += (_, _) => { if (ReferenceEquals(_previewPlayer, player)) StopCatalogPreview(); };
            player.MediaFailed += (_, _) =>
            {
                if (!ReferenceEquals(_previewPlayer, player)) return;
                StopCatalogPreview(); CatalogPreviewStatus = T("C.Preview.Unavailable");
            };
            player.Open(new Uri(_previewFile));
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_previewCancellation, cancellation)) { StopCatalogPreview(); CatalogPreviewStatus = T("C.Preview.Unavailable"); }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Net.Http.HttpRequestException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            if (ReferenceEquals(_previewCancellation, cancellation)) { StopCatalogPreview(); CatalogPreviewStatus = T("C.Preview.Unavailable"); }
        }
    }
    internal void StopCatalogPreview()
    {
        var pending = _previewCancellation; _previewCancellation = null;
        pending?.Cancel(); pending?.Dispose();
        var player = _previewPlayer; _previewPlayer = null;
        player?.Close();
        var file = _previewFile; _previewFile = null;
        if (file is not null)
        {
            try { File.Delete(file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Only our unique temporary sample may remain. */ }
        }
        CatalogPreviewStatus = CatalogVoice is null ? T("C.Preview.Select")
            : PiperPreviewSample.Address(CatalogVoice.PreviewKey) is null ? T("C.Preview.Unavailable") : T("C.Preview.Hint");
        if (PreviewCatalogVoiceCommand is AsyncRelayCommand preview) preview.RaiseCanExecuteChanged();
        if (StopCatalogPreviewCommand is RelayCommand stop) stop.RaiseCanExecuteChanged();
    }
}
