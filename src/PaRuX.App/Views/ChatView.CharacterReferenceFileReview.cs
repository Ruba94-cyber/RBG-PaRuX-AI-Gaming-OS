using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Models;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private event Action<ChatMessage?>? CharacterReferenceVisualInvalidated;

    private void ResetMessageVisuals()
    {
        _visuals.Clear();
        CharacterReferenceVisualInvalidated?.Invoke(null);
    }

    private void SetMessageVisual(ChatMessage message, MessageVisuals visuals)
    {
        bool replacing = _visuals.TryGetValue(message, out var previous) && !ReferenceEquals(previous, visuals);
        _visuals[message] = visuals;
        if (replacing) CharacterReferenceVisualInvalidated?.Invoke(message);
    }

    private Button? BuildCharacterReferenceFileReviewAction(ChatMessage message, bool videoInput = false)
    {
        var session = ChatSession.Current;
        var owner = session.Conversation;
        var visit = _boundAttachmentVisit;
        long imageLimit = ChatSession.CharacterImageLimit;
        if (message.CharacterReferenceAction != ChatCharacterReferencePolicy.Pin || !OwnsComposerVisit(owner, visit)
            || !_visuals.TryGetValue(message, out var visuals)
            || CharacterReferenceFileReview.Capture(owner, message, imageLimit) is not { } frozen
            || videoInput && !frozen.CanReviewActiveVideoInput())
            return null;

        var button = BuildActionButton("\uE9D5", videoInput
            ? T("Check pinned video input", "Controlla il riferimento per il video")
            : T("Check reference files", "Controlla i file dei riferimenti"));
        AutomationProperties.SetAutomationId(button, videoInput ? "Chat_CheckPinnedVideoInput" : "Chat_CheckCharacterReferenceFiles");
        bool checking = false;
        button.Click += async (_, _) =>
        {
            if (checking || XamlRoot is not { } root) return;
            var gaming = GamingManager.Current;
            long revision = session.ConversationRevision;
            using var lifetime = new CancellationTokenSource();
            int retired = 0;
            ContentDialog? dialog = null;
            TextBlock? report = null;

            bool OwnsView() => Volatile.Read(ref retired) == 0 && IsLoaded && Visibility == Visibility.Visible
                && ReferenceEquals(XamlRoot, root) && OwnsComposerVisit(owner, visit)
                && session.ConversationRevision == revision && ChatSession.CharacterImageLimit == imageLimit
                && !owner.IsIncognito && !gaming.IsActive && !session.IsBusy
                && (!videoInput || button.IsLoaded && ReferenceEquals(button.XamlRoot, root))
                && _visuals.TryGetValue(message, out var displayed) && ReferenceEquals(displayed, visuals);
            void Retire()
            {
                if (Interlocked.Exchange(ref retired, 1) != 0) return;
                try { lifetime.Cancel(); }
                catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
                void RemoveReport()
                {
                    try
                    {
                        if (report is not null) report.Text = string.Empty;
                        if (dialog is not null) dialog.Content = null;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                    try { dialog?.Hide(); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                }
                if (DispatcherQueue.HasThreadAccess) RemoveReport();
                else DispatcherQueue.TryEnqueue(RemoveReport);
            }
            void RetireOnReferenceEvent(ChatMessage changed)
            {
                if (changed.CharacterReferenceAction is ChatCharacterReferencePolicy.Pin or ChatCharacterReferencePolicy.Clear
                    || videoInput && ReferenceEquals(changed, message))
                    Retire();
            }
            void RetireOnVisualInvalidation(ChatMessage? retiredMessage)
            {
                if (retiredMessage is null || ReferenceEquals(retiredMessage, message)) Retire();
            }
            void RetireOnUnload(object sender, RoutedEventArgs args) => Retire();
            void RetireOnGaming(object? sender, EventArgs args) { if (gaming.IsActive) Retire(); }

            if (!OwnsView() || !frozen.StillMatches()) return;
            checking = true;
            long? visibilityToken = null;
            session.ConversationChanged += Retire;
            CharacterReferenceVisualInvalidated += RetireOnVisualInvalidation;
            session.MessageAdded += RetireOnReferenceEvent;
            if (videoInput) session.MessageUpdated += RetireOnReferenceEvent;
            Unloaded += RetireOnUnload;
            button.Unloaded += RetireOnUnload;
            gaming.StateChanged += RetireOnGaming;
            try
            {
                visibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
                {
                    if (Visibility != Visibility.Visible) Retire();
                });
                if (videoInput)
                {
                    using var checkedInput = await frozen.CheckActiveVideoInputAsync(AppPaths.AttachmentsDir,
                        AppPaths.GeneratedImagesDir, OwnsView,
                        ChatSession.ReadSavedPinForVideoInput, lifetime.Token);
                    await Task.Yield();
                    if (checkedInput is null || !OwnsView() || !checkedInput.IsCurrent()) return;
                    report = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = PinnedVideoInputText(checkedInput.Result) };
                    AutomationProperties.SetLiveSetting(report, AutomationLiveSetting.Polite);
                    dialog = new ContentDialog
                    {
                        XamlRoot = root,
                        Title = T("Pinned start image check", "Controllo immagine iniziale fissata"),
                        CloseButtonText = T("Close", "Chiudi"),
                        Content = report,
                        DefaultButton = ContentDialogButton.Close
                    };
                    if (OwnsView() && checkedInput.IsCurrent()) await dialog.ShowAsync();
                    return;
                }
                var results = await frozen.CheckAsync(AppPaths.AttachmentsDir, AppPaths.GeneratedImagesDir, OwnsView, lifetime.Token);
                // Give any queued visibility or row retirement notice a turn before showing verified text.
                await Task.Yield();
                if (results is null || !OwnsView() || !frozen.StillMatches()) return;
                report = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = ReferenceFileReviewText(results) };
                AutomationProperties.SetLiveSetting(report, AutomationLiveSetting.Polite);
                dialog = new ContentDialog
                {
                    XamlRoot = root,
                    Title = T("Character reference file check", "Controllo dei file di riferimento del personaggio"),
                    CloseButtonText = T("Close", "Chiudi"),
                    Content = report,
                    DefaultButton = ContentDialogButton.Close
                };
                if (OwnsView() && frozen.StillMatches()) await dialog.ShowAsync();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                if (OwnsView() && frozen.StillMatches())
                    ShowTransientStatus(T("Could not open the character reference file report.",
                        "Impossibile aprire il controllo dei file di riferimento del personaggio."));
            }
            finally
            {
                if (visibilityToken is long callback) UnregisterPropertyChangedCallback(VisibilityProperty, callback);
                gaming.StateChanged -= RetireOnGaming;
                button.Unloaded -= RetireOnUnload;
                Unloaded -= RetireOnUnload;
                CharacterReferenceVisualInvalidated -= RetireOnVisualInvalidation;
                if (videoInput) session.MessageUpdated -= RetireOnReferenceEvent;
                session.MessageAdded -= RetireOnReferenceEvent;
                session.ConversationChanged -= Retire;
                checking = false;
            }
        };
        return button;
    }

    private static string PinnedVideoInputText(CharacterReferenceFileReview.VideoHeaderResult observed)
    {
        if (observed is { Status: CharacterReferenceFileReview.VideoHeaderStatus.Observed, Header: { } image })
            return T($"The active image matches this chat’s saved reference. The {image.Format.ToUpperInvariant()} header reports {image.Width} × {image.Height} px, within the input size limits.",
                $"L’immagine attiva corrisponde al riferimento salvato in questa chat. L’intestazione {image.Format.ToUpperInvariant()} indica {image.Width} × {image.Height} px, entro i limiti dell’input.")
                + "\n\n" + T("This does not check pixel decoding, the selected video model or GPU readiness. No video was started or resumed.",
                    "Questo non verifica la decodifica dei pixel, il modello video selezionato né la GPU. Nessun video è stato avviato o ripreso.")
                + "\n\n" + T("To request a new video, type “Animate the pinned character reference: ” followed by the movement, without attachments, in this chat.",
                    "Per richiedere un nuovo video, scrivi «Anima il riferimento fissato del personaggio: » seguito dal movimento, senza allegati, in questa chat.");
        return observed.Status switch
        {
            CharacterReferenceFileReview.VideoHeaderStatus.SavedPinUnavailable => T("The exact active reference is not confirmed in saved history.",
                "Il riferimento attivo esatto non è confermato nella cronologia salvata."),
            CharacterReferenceFileReview.VideoHeaderStatus.SizeUnsupported => T("The saved reference exceeds the video input size limit.",
                "Il riferimento salvato supera il limite di dimensione dell’input video."),
            CharacterReferenceFileReview.VideoHeaderStatus.HeaderUnsupported => T("The saved bytes match but the format or dimensions are unsupported or the image is structurally incomplete.",
                "I byte salvati corrispondono, ma formato o dimensioni non sono supportati oppure l’immagine è strutturalmente incompleta."),
            _ => T("The saved image file could not be verified.", "Il file dell’immagine salvata non ha potuto essere verificato.")
        };
    }

    private async Task CheckCharacterReferenceFromComposerAsync(Conversation owner, int number)
    {
        using var visit = CaptureVideoReviewVisit(owner);
        if (visit is null || !visit.IsCurrent || owner.IsIncognito) return;
        var session = ChatSession.Current;
        long limit = ChatSession.CharacterImageLimit;
        var pin = ChatCharacterReferencePolicy.CurrentComicPin(owner);
        if (pin is null || CharacterReferenceFileReview.Capture(owner, pin, limit) is not { } frozen)
        {
            if (visit.IsCurrent)
                ShowTransientStatus(T("There is no confirmed character reference in this chat.",
                    "In questa chat non c’è un riferimento del personaggio confermato."));
            return;
        }

        using var cancellation = new CancellationTokenSource();
        visit.ReleaseOnRetire(() =>
        {
            try { cancellation.Cancel(); }
            catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
        });
        bool Current() => visit.IsCurrent && !owner.IsIncognito && !session.IsBusy
            && ChatSession.CharacterImageLimit == limit;
        if (!Current()) return;
        var results = await frozen.CheckAsync(AppPaths.AttachmentsDir, AppPaths.GeneratedImagesDir,
            Current, cancellation.Token, number);
        if (results is null || !Current() || !frozen.StillMatches()) return;
        if (results.Count != 1)
        {
            ShowTransientStatus(T("That reference number is not in this chat’s saved set.",
                "Il numero non è presente tra i riferimenti salvati in questa chat."));
            return;
        }

        var slot = results[0];
        ShowTransientStatus(slot.Matched
            ? T($"Reference {number} matches its saved bytes. The active reference was not changed.",
                $"Il riferimento {number} corrisponde ai byte salvati. Il riferimento attivo non è cambiato.")
            : T($"Reference {number} could not be verified locally. The active reference was not changed.",
                $"Non è stato possibile verificare in locale il riferimento {number}. Il riferimento attivo non è cambiato."));
    }

    private static string ReferenceFileReviewText(IReadOnlyList<CharacterReferenceFileReview.Result> results)
    {
        var lines = new List<string>
        {
            T("Only the local files were checked. No reference was switched and nothing was rendered.",
                "Sono stati controllati solo i file locali. Nessun riferimento è cambiato e non è stato eseguito alcun rendering.")
        };
        foreach (var result in results)
        {
            string label = result.Slot.DisplayName ?? T("Unnamed image", "Immagine senza nome");
            if (result.Slot.Active) label += T(" (active)", " (attivo)");
            lines.Add(FormattableString.Invariant($"{result.Slot.Number}. {label} — ")
                + (result.Matched ? T("Matches saved bytes", "Corrisponde ai byte salvati")
                    : T("Could not verify the saved file", "Impossibile verificare il file salvato")));
        }
        return string.Join("\n", lines);
    }
}
