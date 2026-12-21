using System;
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
    private sealed record StoryClipStartCard(StackPanel Controls, StackPanel Reference, Action Close) : IDisposable
    {
        public void Dispose() => Close();
    }

    private StoryClipStartCard? BuildStoryClipStartComparison(Conversation owner,
        ChatCharacterReferencePolicy.StoryClipPreview preview, HistoryStore.NamedStoryboardCheckpoint checkpoint,
        long imageLimit, Func<bool> ownsOriginalPlayer)
    {
        if (!OperatingSystem.IsWindows() || XamlRoot is not { } root
            || StoryClipStartComparison.Capture(owner, preview, imageLimit) is not { } selected
            || StoryClipStartComparison.Capture(checkpoint.Conversation, preview, imageLimit) != selected)
            return null;

        var session = ChatSession.Current;
        var lifetime = new CancellationTokenSource();
        CancellationToken token = lifetime.Token;
        StoryClipStartComparison.HeldImage? held = null;
        bool closed = false, busy = false;
        string showLabel = T("Compare with recorded start image", "Confronta con l’immagine iniziale registrata");
        string hideLabel = T("Hide recorded start image", "Nascondi l’immagine iniziale registrata");
        var toggle = VideoReviewButton(showLabel);
        toggle.IsEnabled = true;
        AutomationProperties.SetAutomationId(toggle, "Chat_StoryClip_CompareRecordedStart");
        var notice = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var controls = new StackPanel { Spacing = 4 };
        controls.Children.Add(toggle);
        controls.Children.Add(notice);
        var reference = new StackPanel { Spacing = 4, Width = 220, Visibility = Visibility.Collapsed };
        string heading = T("Recorded start image for this clip", "Immagine iniziale registrata per questa clip");
        reference.Children.Add(new TextBlock { Text = heading, TextWrapping = TextWrapping.Wrap });
        var still = new Image { Stretch = Stretch.Uniform, Height = 146 };
        AutomationProperties.SetName(still, heading);
        reference.Children.Add(still);
        reference.Children.Add(new TextBlock
        {
            Text = T("Compare it visually using the existing player. This image was recorded as input, but it does not prove which pixels or identity the model reproduced.",
                "Confrontala a vista usando il lettore. È l’immagine registrata come input, ma non dimostra quali pixel o quale identità il modello abbia riprodotto."),
            TextWrapping = TextWrapping.Wrap
        });
        toggle.Click += Toggle;
        session.MessageAdded += HistoryChanged;
        session.MessageUpdated += HistoryChanged;

        bool Current()
        {
            try
            {
                return !closed && !token.IsCancellationRequested && ReferenceEquals(XamlRoot, root) && ownsOriginalPlayer()
                    && ChatSession.CharacterImageLimit == imageLimit && StoryClipStartComparison.Capture(owner, preview, imageLimit) == selected;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException) { return false; }
        }

        async Task<bool> StillSavedAsync()
        {
            if (!Current()) return false;
            var latest = await Task.Run(() => HistoryStore.CaptureNamedStoryboardCheckpoint(selected.Evidence.ChatId, readOnly: true), token);
            return Current() && latest is not null && latest.Identity == checkpoint.Identity
                && StoryClipStartComparison.Capture(latest.Conversation, preview, imageLimit) == selected;
        }

        async void Toggle(object sender, RoutedEventArgs args)
        {
            if (closed || busy) return;
            if (held is not null) { Hide(); return; }
            if (!Current()) { Close(); return; }
            busy = true;
            toggle.IsEnabled = false;
            notice.Visibility = Visibility.Collapsed;
            StoryClipStartComparison.HeldImage? candidate = null;
            try
            {
                if (!await StillSavedAsync()) { Refused(); return; }
                candidate = await StoryClipStartComparison.ReadAsync(selected, AppPaths.GeneratedImagesDir, Current, token);
                if (!Current() || candidate is null) { Refused(); return; }
                if (StoryboardStillComparison.ReadDimensions(selected.Source, candidate.Bytes) is not { } size)
                { Refused(); return; }
                double factor = Math.Min(1, Math.Min(220d / size.Width, 146d / size.Height));
                var bitmap = new BitmapImage
                {
                    DecodePixelWidth = Math.Max(1, (int)(size.Width * factor)),
                    DecodePixelHeight = Math.Max(1, (int)(size.Height * factor))
                };
                using (var buffer = new MemoryStream(candidate.Bytes, writable: false))
                using (var stream = buffer.AsRandomAccessStream())
                    await bitmap.SetSourceAsync(stream);

                if (!await StillSavedAsync()) { Refused(); return; }
                held = candidate;
                candidate = null;
                still.Source = bitmap;
                reference.Visibility = Visibility.Visible;
                UpdateLabel(hideLabel);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException or OperationCanceledException
                or System.Runtime.InteropServices.COMException)
            {
                if (!token.IsCancellationRequested) Refused();
            }
            finally
            {
                candidate?.Dispose();
                busy = false;
                if (!closed) toggle.IsEnabled = Current();
            }
        }

        void Refused()
        {
            if (!Current()) return;
            notice.Text = T("The exact recorded start image could not be verified. No substitute was opened.",
                "Non è stato possibile verificare l’immagine iniziale registrata. Non è stato aperto alcun sostituto.");
            notice.Visibility = Visibility.Visible;
        }

        void UpdateLabel(string label)
        {
            toggle.Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetName(toggle, label);
        }

        void Hide()
        {
            still.Source = null;
            reference.Visibility = Visibility.Collapsed;
            held?.Dispose();
            held = null;
            UpdateLabel(showLabel);
        }

        void HistoryChanged(ChatMessage _)
        {
            // The clip player keeps its existing narrower controls. A different
            // saved observation retires only this original-file comparison.
            if (DispatcherQueue.HasThreadAccess) Close();
            else DispatcherQueue.TryEnqueue(Close);
        }

        void Close()
        {
            if (closed) return;
            closed = true;
            lifetime.Cancel();
            session.MessageUpdated -= HistoryChanged;
            session.MessageAdded -= HistoryChanged;
            toggle.Click -= Toggle;
            Hide();
            notice.Visibility = Visibility.Collapsed;
            toggle.IsEnabled = false;
            lifetime.Dispose();
        }

        return new(controls, reference, Close);
    }
}
