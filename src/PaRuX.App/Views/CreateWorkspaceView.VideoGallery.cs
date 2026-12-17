using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class CreateWorkspaceView
{
    private long _galleryVideoStartVisit;
    private MediaGalleryVideoStart.StagedImage? _stagedGalleryVideoStart;

    private async Task UseGalleryVideoStartAsync(MediaGalleryItem item, Func<bool> ownsCard)
    {
        bool Available() => ownsCard() && _createLoaded && Visibility == Visibility.Visible && !_operations.IsBusy
            && !GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive();
        if (!Available() || _selectedMode != "Gallery") return;
        long request = ++_videoStartPickerRequest;
        long visit = _videoInputVisit, revision = _videoStartImageRevision, galleryVisit = _galleryVideoStartVisit;
        bool Current(string mode, long expectedGalleryVisit) => Available() && _selectedMode == mode
            && _galleryVideoStartVisit == expectedGalleryVisit
            && request == _videoStartPickerRequest && visit == _videoInputVisit && revision == _videoStartImageRevision;
        string? path = MediaGalleryVideoStart.ObserveLocalPath(item);
        if (!Current("Gallery", galleryVisit)) return;
        if (path is null)
        {
            Unavailable();
            return;
        }

        VideoStartImageHeader.ImageInfo header;
        MediaGalleryVideoStart.StagedImage staged;
        try
        {
            byte[] bytes = await VideoStartImageUpload.ReadPickedFileAsync(path, CancellationToken.None);
            if (!Current("Gallery", galleryVisit)) return;
            header = VideoStartImageHeader.Inspect(bytes);
            staged = new(item, path, bytes);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            if (Current("Gallery", galleryVisit)) Unavailable();
            return;
        }

        SelectMode("Video");
        if (!Current("Video", unchecked(galleryVisit + 1))) return;
        // Publish the verified selection together; do not load a template,
        // replace a prompt, copy the image or dispatch a generation job.
        ++_videoStartImageRevision;
        _videoStartImagePath = path;
        _stagedGalleryVideoStart = staged;
        _reviewedPickedVideoStart = null;
        _videoStartImageHeader = (header.Width, header.Height);
        _videoStartLabel.Text = Path.GetFileName(path);
        RenderVideoStartImageAspect();

        void Unavailable() => _status.Text = T(
            "This Gallery image could not be prepared as a local video start. The previous selection was kept.",
            "Non è stato possibile preparare questa immagine della Galleria come inizio del video locale. La selezione precedente è rimasta invariata.");
    }
}
