using System;
using System.Buffers.Binary;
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

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private bool _storyStillComparisonActive;

    private async Task CompareRecordedStoryboardStillsAsync(
        Conversation owner, StoryboardStillComparison.Selection selection, string command)
    {
        if (_storyStillComparisonActive) return;
        using var visit = CaptureVideoReviewVisit(owner);
        var session = ChatSession.Current;
        long limit = ChatSession.CharacterImageLimit;
        if (visit is null || !visit.IsCurrent || XamlRoot is not { } root) return;
        var accepted = StoryboardStillComparison.Capture(owner, selection, limit);
        if (accepted is null)
        {
            ShowTransientStatus(T("The current storyboard needs two recorded local PNG stills to compare.",
                "Per il confronto servono due immagini PNG locali registrate nello storyboard corrente."));
            return;
        }

        using var lifetime = new CancellationTokenSource();
        CancellationToken token = lifetime.Token;
        ContentDialog? dialog = null;
        bool Current()
        {
            try
            {
                return visit.IsCurrent && !token.IsCancellationRequested && !session.IsBusy
                    && ChatSession.CharacterImageLimit == limit
                    && accepted == StoryboardStillComparison.Capture(owner, selection, limit);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException) { return false; }
        }
        void RetireView()
        {
            try { lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
            void Clear()
            {
                try
                {
                    if (dialog is not null) { dialog.Content = null; dialog.Hide(); }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            }
            if (DispatcherQueue.HasThreadAccess) Clear();
            else DispatcherQueue.TryEnqueue(Clear);
        }
        void StoryChanged(ChatMessage change)
        {
            if (change.CharacterReferenceAction is null) return;
            void Check() { if (!Current()) visit.Retire(); }
            if (DispatcherQueue.HasThreadAccess) Check();
            else DispatcherQueue.TryEnqueue(Check);
        }

        _storyStillComparisonActive = true;
        visit.ReleaseOnRetire(RetireView);
        session.MessageAdded += StoryChanged;
        session.MessageUpdated += StoryChanged;
        try
        {
            if (!Current()) return;
            var first = await StoryboardStillComparison.ReadVerifiedAsync(accepted.First, AppPaths.AttachmentsDir,
                AppPaths.GeneratedImagesDir, token);
            if (!Current()) return;
            var second = first is null ? null : await StoryboardStillComparison.ReadVerifiedAsync(accepted.Second, AppPaths.AttachmentsDir,
                AppPaths.GeneratedImagesDir, token);
            if (!Current()) return;
            if (first is null || second is null)
            {
                ShowTransientStatus(T("Both exact local stills could not be verified. No comparison was opened.",
                    "Non è stato possibile verificare entrambe le immagini locali. Nessun confronto aperto."));
                return;
            }

            BitmapImage firstImage = await Decode(first);
            if (!Current()) return;
            BitmapImage secondImage = await Decode(second);
            if (!Current()) return;

            var images = new AdaptiveVideoReviewPanel();
            images.Children.Add(Panel(accepted.First, firstImage));
            images.Children.Add(Panel(accepted.Second, secondImage));
            var body = new StackPanel { Spacing = 8 };
            body.Children.Add(new TextBlock
            {
                Text = T("Compare visual continuity yourself. The local files match these saved scene records; identity was not scored.",
                    "Valuta tu la continuità visiva. I file locali corrispondono alle scene salvate; l’identità non è stata valutata."),
                TextWrapping = TextWrapping.Wrap
            });
            body.Children.Add(images);
            dialog = new ContentDialog
            {
                XamlRoot = root, Title = T("Compare storyboard stills", "Confronta immagini dello storyboard"),
                Content = new ScrollViewer { Content = body, MaxHeight = 480 },
                CloseButtonText = T("Close", "Chiudi"), DefaultButton = ContentDialogButton.Close
            };
            AutomationProperties.SetAutomationId(dialog, "Chat_StoryboardStillComparison");
            if (!Current()) return;
            await dialog.ShowAsync();
            if (Current() && InputBox.Text == command && _pendingAttachments.Count == 0)
            {
                ChatDraftCoordinator.Current.ClearDraft(owner.Id);
                InputBox.Text = string.Empty;
                SetRoutePreview(null);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            if (Current())
                ShowTransientStatus(T("The recorded stills could not be compared locally.",
                    "Non è stato possibile confrontare le immagini registrate in locale."));
        }
        finally
        {
            session.MessageUpdated -= StoryChanged;
            session.MessageAdded -= StoryChanged;
            _storyStillComparisonActive = false;
        }

        static async Task<BitmapImage> Decode(byte[] png)
        {
            int width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
            int height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
            double scale = Math.Min(1, Math.Min(360d / width, 310d / height));
            var bitmap = new BitmapImage
            {
                DecodePixelWidth = Math.Max(1, (int)(width * scale)),
                DecodePixelHeight = Math.Max(1, (int)(height * scale))
            };
            using var memory = new MemoryStream(png, writable: false);
            using var stream = memory.AsRandomAccessStream();
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }

        static StackPanel Panel(StoryboardStillComparison.Source source, BitmapImage bitmap)
        {
            var panel = new StackPanel { Spacing = 4, MaxWidth = 360 };
            string label = T($"Scene {source.Number}: {source.Title}", $"Scena {source.Number}: {source.Title}");
            panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
            var image = new Image { Source = bitmap, Stretch = Stretch.Uniform, MaxHeight = 310 };
            AutomationProperties.SetName(image, label);
            panel.Children.Add(image);
            return panel;
        }
    }
}
