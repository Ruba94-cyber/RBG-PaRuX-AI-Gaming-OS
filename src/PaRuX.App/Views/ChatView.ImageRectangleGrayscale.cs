using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PaRuX.Models;
using PaRuX.Services;
using Windows.Graphics.Imaging;
using System;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private async Task ReviewGrayscaleRectangleAsync(ImageTransformScope scope, ChatSession session, Conversation owner,
        ChatAttachment source, string selectedPath, byte[] original, int width, int height, ChatImageCropBounds area)
    {
        if (XamlRoot is not { } root || !scope.IsCurrent()) return;
        CancellationToken ct = scope.Token;
        byte[]? edited = await Task.Run(() => ChatImageRegionPixels.CopyGrayscaleRectangle(original, width, height, area, ct), ct);
        if (!scope.IsCurrent()) return;
        if (edited is null)
        {
            ShowTransientStatus(T("The rectangle is already grayscale. No copy was added.",
                "Il rettangolo è già in scala di grigi. Nessuna copia aggiunta."));
            return;
        }

        byte[] png = await EncodeVerifiedPremultipliedPngCopyAsync(edited, width, height, scope.IsCurrent, ct);
        if (!scope.IsCurrent()) return;
        using var heldBytes = new MemoryStream(png, writable: false);
        using var reviewStream = heldBytes.AsRandomAccessStream();
        var check = await BitmapDecoder.CreateAsync(reviewStream);
        if (check.DecoderInformation.CodecId != BitmapDecoder.PngDecoderId
            || check.PixelWidth != (uint)width || check.PixelHeight != (uint)height)
            throw new InvalidDataException("The grayscale preview dimensions changed.");
        if (!scope.IsCurrent()) return;
        var provider = await check.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        if (!scope.IsCurrent()) return;
        byte[] readback = provider.DetachPixelData();
        if (!await Task.Run(() => ChatImageRegionPixels.MatchesGrayscaleRectangle(original, readback, width, height, area, ct), ct))
            throw new InvalidDataException("The grayscale preview did not preserve the selected image.");
        if (!scope.IsCurrent()) return;

        reviewStream.Seek(0);
        var bitmap = new BitmapImage { DecodePixelWidth = System.Math.Min(430, width) };
        await bitmap.SetSourceAsync(reviewStream);
        if (!scope.IsCurrent()) return;
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new Image { Source = bitmap, MaxWidth = 430, MaxHeight = 350, Stretch = Stretch.Uniform });
        content.Children.Add(new TextBlock
        {
            Text = T($"Grayscale rectangle: {area.Width} × {area.Height} px at ({area.X}, {area.Y}). Copy: {width} × {height} px, without cropping.",
                $"Rettangolo in scala di grigi: {area.Width} × {area.Height} px in ({area.X}, {area.Y}). Copia: {width} × {height} px, senza ritaglio."),
            TextWrapping = TextWrapping.Wrap
        });
        var review = new ContentDialog
        {
            XamlRoot = root, Title = T("Review the grayscale rectangle", "Controlla il rettangolo in scala di grigi"),
            Content = content, PrimaryButtonText = T("Save copy", "Salva copia"), CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close
        };
        AutomationProperties.SetAutomationId(review, "Chat_ImageCrop_GrayscaleRectangleReview");
        if (await scope.ShowAsync(review) != ContentDialogResult.Primary || !scope.IsCurrent()) return;

        if (!await session.SaveGrayscaleRectangleImageCopyAsync(owner, source, selectedPath, png, width, height, area, ct)
            && scope.IsCurrent())
            ShowTransientStatus(T("The grayscale copy was not added to this chat.", "La copia in scala di grigi non è stata aggiunta alla chat."));
    }
}
