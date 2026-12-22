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
    private bool _storyStillComparisonActive;

    private async Task CompareRecordedStoryboardStillsAsync(
        Conversation owner, StoryboardStillComparison.Selection selection, string command)
    {
        if (_storyStillComparisonActive) return;
        using var visit = CaptureVideoReviewVisit(owner);
        var session = ChatSession.Current;
        long limit = ChatSession.CharacterImageLimit;
        if (visit is null || !visit.IsCurrent || XamlRoot is not { } root) return;
        var composerVisit = _boundAttachmentVisit;
        var accepted = StoryboardStillComparison.Capture(owner, selection, limit);
        var adoption = StoryboardStillComparison.CaptureAdoption(owner, selection, limit);
        var batch = selection.AdoptTargets is null ? null : StoryboardStillComparison.CaptureAdoptionBatch(owner, selection, limit);
        if (accepted is null || (selection.AdoptTargets is not null && batch is null))
        {
            ShowTransientStatus(selection.AdoptTargets is not null
                ? T("Choose one directly generated saved image and at least two distinct unused scenes from this saved storyboard. Nothing was linked.",
                    "Scegli un’immagine generata e salvata direttamente e almeno due scene distinte e ancora inutilizzate di questo storyboard salvato. Nessuna immagine associata.")
                : selection.AdoptInto is not null
                ? T("Choose a scene with a directly generated saved image and a different unused scene in this saved storyboard.",
                    "Scegli una scena con un’immagine generata e salvata direttamente e un’altra scena ancora inutilizzata nello storyboard salvato.")
                : selection.PreviewAdoptedStart
                ? T("This scene has no confirmed saved adopted video start image to preview.",
                    "Questa scena non ha un’immagine adottata e verificata da mostrare come inizio del video.")
                : selection.PreviewReference
                ? T("That numbered reference is unavailable in this chat.", "Quel riferimento numerato non è disponibile in questa chat.")
                : selection.PreviousRevision
                ? T("This scene needs distinct saved images before and after its latest visual edit.",
                    "Servono due immagini salvate distinte, prima e dopo l’ultima modifica visiva della scena.")
                : selection.PreviewOnly
                ? T("This scene needs a recorded local PNG still to preview.",
                    "Per l’anteprima serve un’immagine PNG locale registrata per questa scena.")
                : selection.ReferenceSlot is not null
                ? T("Both numbered images must be saved in this chat.", "Entrambe le immagini numerate devono essere salvate in questa chat.")
                : selection.WithPinnedReference
                ? T("Compare the active saved reference with a recorded still from this storyboard.",
                    "Confronta il riferimento salvato attivo con un’immagine registrata in questo storyboard.")
                : T("The current storyboard needs two recorded local PNG stills to compare.",
                    "Per il confronto servono due immagini PNG locali registrate nello storyboard corrente."));
            return;
        }

        using var lifetime = new CancellationTokenSource();
        CancellationToken token = lifetime.Token;
        ContentDialog? dialog = null;
        HistoryStore.NamedStoryboardRowIdentity? savedIdentity = null;
        async Task<bool> MatchesSavedReferenceAsync()
        {
            if (!selection.PreviewReference && !selection.PreviousRevision && !selection.PreviewAdoptedStart
                && selection.ReferenceSlot is null) return true;
            if (!Current()) return false;
            var checkpoint = await Task.Run(() => HistoryStore.CaptureNamedStoryboardCheckpoint(accepted.ChatId, readOnly: true));
            if (!Current() || checkpoint is null || (savedIdentity is not null && savedIdentity != checkpoint.Identity)
                || !(selection.PreviousRevision
                    ? StoryboardStillComparison.MatchesSavedVersionComparison(owner, checkpoint.Conversation, selection, limit, accepted)
                    : selection.PreviewAdoptedStart
                        ? StoryboardStillComparison.MatchesSavedAdoptedStart(owner, checkpoint.Conversation, selection, limit, accepted)
                    : selection.ReferenceSlot is not null
                        ? StoryboardStillComparison.MatchesSavedNumberedComparison(owner, checkpoint.Conversation, selection, limit, accepted)
                        : StoryboardStillComparison.MatchesSavedReferencePreview(owner, checkpoint.Conversation, selection, limit, accepted)))
                return false;
            savedIdentity = checkpoint.Identity;
            return true;
        }

        async Task<HistoryStore.NamedStoryboardCheckpoint?> ReadEditCheckpointAsync(
            HistoryStore.NamedStoryboardRowIdentity? expectedIdentity = null)
        {
            if (!Current() || StoryboardStillComparison.MatchEditableStill(owner, selection, limit, accepted) is null)
                return null;
            var checkpoint = await Task.Run(() => HistoryStore.CaptureNamedStoryboardCheckpoint(accepted.ChatId, readOnly: true));
            return Current() && checkpoint is not null && (expectedIdentity is null || expectedIdentity == checkpoint.Identity)
                && HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                && StoryboardStillComparison.MatchEditableStill(checkpoint.Conversation, selection, limit, accepted) is not null
                ? checkpoint : null;
        }

        async Task<HistoryStore.NamedStoryboardCheckpoint?> ReadAdoptionCheckpointAsync(
            HistoryStore.NamedStoryboardRowIdentity? expectedIdentity = null)
        {
            if (adoption is null || !Current()) return null;
            var checkpoint = await Task.Run(() => HistoryStore.CaptureNamedStoryboardCheckpoint(accepted.ChatId, readOnly: true));
            return Current() && checkpoint is not null && (expectedIdentity is null || expectedIdentity == checkpoint.Identity)
                && HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)
                && StoryboardStillComparison.CaptureAdoption(checkpoint.Conversation, selection, limit) == adoption
                && (batch is null || StoryboardStillComparison.MatchesAdoptionBatch(checkpoint.Conversation, selection, limit, batch))
                && StoryboardStillComparison.Capture(checkpoint.Conversation, selection, limit) == accepted ? checkpoint : null;
        }

        bool Current()
        {
            try
            {
                return visit.IsCurrent && !token.IsCancellationRequested && !session.IsBusy
                    && ChatSession.CharacterImageLimit == limit
                    && accepted == StoryboardStillComparison.Capture(owner, selection, limit)
                    && (adoption is null || adoption == StoryboardStillComparison.CaptureAdoption(owner, selection, limit))
                    && (batch is null || StoryboardStillComparison.MatchesAdoptionBatch(owner, selection, limit, batch));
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
            if ((selection.PreviewReference || selection.PreviousRevision || selection.PreviewAdoptedStart
                || selection.ReferenceSlot is not null || adoption is not null)
                && change.CharacterReferenceAction is ChatCharacterReferencePolicy.Pin or ChatCharacterReferencePolicy.Clear)
            {
                visit.Retire();
                return;
            }
            void Check() { if (!Current()) visit.Retire(); }
            if (DispatcherQueue.HasThreadAccess) Check();
            else DispatcherQueue.TryEnqueue(Check);
        }

        // The comparison may outlive edits to the composer. Matching text
        // alone cannot identify the original draft after an A-to-B-to-A edit.
        bool draftChanged = false;
        void ObserveDraftChange(object sender, TextChangedEventArgs args) => draftChanged = true;
        bool OwnsUnchangedDraft() => !draftChanged && Current() && OwnsComposerVisit(owner, composerVisit)
            && InputBox.Text == command && _pendingAttachments.Count == 0;

        _storyStillComparisonActive = true;
        InputBox.TextChanged += ObserveDraftChange;
        visit.ReleaseOnRetire(RetireView);
        session.MessageAdded += StoryChanged;
        session.MessageUpdated += StoryChanged;
        try
        {
            if (!Current()) return;
            if (!await MatchesSavedReferenceAsync())
            {
                if (Current()) ShowTransientStatus(selection.PreviewAdoptedStart
                    ? T("The exact saved link for this video start could not be confirmed.",
                        "Non è stato possibile confermare il collegamento salvato a questa immagine di inizio.")
                    : selection.PreviousRevision
                    ? T("The exact saved scene revisions could not be confirmed.", "Non è stato possibile confermare le revisioni salvate della scena.")
                    : T("The saved reference could not be confirmed.", "Non è stato possibile confermare il riferimento salvato."));
                return;
            }
            HistoryStore.NamedStoryboardCheckpoint? adoptCheckpoint = adoption is null ? null : await ReadAdoptionCheckpointAsync();
            if (adoption is not null && adoptCheckpoint is null)
            {
                if (Current()) ShowTransientStatus(T("The saved scene selection changed. Nothing was linked.",
                    "La selezione delle scene salvate è cambiata. Nessuna immagine è stata associata."));
                return;
            }
            using var heldVersions = selection.PreviousRevision
                ? await StoryboardStillComparison.ReadVerifiedVersionsAsync(accepted, AppPaths.GeneratedImagesDir, Current, token)
                : null;
            using var heldAdoptedStart = selection.PreviewAdoptedStart
                ? await StoryboardStillComparison.ReadVerifiedAdoptedStartAsync(accepted, AppPaths.GeneratedImagesDir, Current, token)
                : null;
            var first = selection.PreviousRevision ? heldVersions?.Previous
                : selection.PreviewAdoptedStart ? heldAdoptedStart?.Bytes
                : await StoryboardStillComparison.ReadVerifiedAsync(accepted.First, AppPaths.AttachmentsDir,
                    AppPaths.GeneratedImagesDir, token);
            if (!Current()) return;
            var second = selection.PreviousRevision ? heldVersions?.Current
                : first is null || accepted.Second is null ? null
                : await StoryboardStillComparison.ReadVerifiedAsync(accepted.Second, AppPaths.AttachmentsDir,
                AppPaths.GeneratedImagesDir, token);
            if (!Current()) return;
            if (first is null || (accepted.Second is not null && second is null))
            {
                ShowTransientStatus(selection.PreviewReference
                    ? T("The exact local reference could not be verified.", "Non è stato possibile verificare il riferimento locale esatto.")
                    : selection.PreviewOnly
                    ? T("The exact local still could not be verified. No preview was opened.",
                        "Non è stato possibile verificare l’immagine locale esatta. Nessuna anteprima aperta.")
                    : T("Both exact local stills could not be verified. No comparison was opened.",
                        "Non è stato possibile verificare entrambe le immagini locali. Nessun confronto aperto."));
                return;
            }

            BitmapImage firstImage = await Decode(accepted.First, first);
            if (!Current()) return;
            var images = new AdaptiveVideoReviewPanel();
            images.Children.Add(Panel(accepted.First, firstImage,
                selection.PreviousRevision ? T("Previous image", "Immagine precedente") : null));
            if (accepted.Second is { } recordedSecond && second is not null)
            {
                BitmapImage secondImage = await Decode(recordedSecond, second);
                if (!Current()) return;
                images.Children.Add(Panel(recordedSecond, secondImage,
                    selection.PreviousRevision ? T("Current image", "Immagine attuale") : null));
            }
            var body = new StackPanel { Spacing = 8 };
            body.Children.Add(new TextBlock
            {
                Text = batch is not null
                    ? T($"Use this exact image from scene {selection.Second} as the video start for all the scenes listed below? Original files, prompts and movements stay unchanged. Nothing is generated.",
                        $"Usare questa immagine della scena {selection.Second} come inizio del video per tutte le scene elencate qui sotto? File originali, prompt e movimenti restano invariati. Non viene generato nulla.")
                    : adoption is not null
                    ? T($"Use this exact image from scene {selection.Second} as the video start for scene {selection.AdoptInto}: {adoption.Target.Title}? The original and both scene prompts stay unchanged. Nothing is generated.",
                        $"Usare questa immagine della scena {selection.Second} come inizio del video della scena {selection.AdoptInto}: {adoption.Target.Title}? L’originale e i prompt di entrambe le scene restano invariati. Non viene generato nulla.")
                    : selection.PreviewReference
                    ? T("Viewing this exact saved reference. The active reference was not changed.",
                        "Stai visualizzando il riferimento salvato. Il riferimento attivo non è cambiato.")
                    : selection.PreviousRevision
                    ? T("These are the two saved images for this scene, before and after its latest visual edit. Neither image was changed.",
                        "Queste sono le due immagini salvate della scena, prima e dopo l’ultima modifica visiva. Nessuna immagine è stata modificata.")
                    : selection.PreviewAdoptedStart
                    ? T($"This is the saved image linked as the video start for scene {selection.Second}: {accepted.First.Title}. It is not a new still or video.",
                        $"Questa è l’immagine salvata come inizio del video della scena {selection.Second}: {accepted.First.Title}. Non è stata generata una nuova immagine né un video.")
                    : selection.PreviewOnly
                    ? T("Viewing the exact recorded image for this scene. No image was generated or changed.",
                        "Stai visualizzando l’immagine registrata per questa scena. Nessuna immagine è stata generata o modificata.")
                    : selection.ReferenceSlot is not null
                    ? T("Compare these saved images visually. This does not identify which reference the renderer used or score character identity.",
                        "Confronta a vista queste immagini salvate. Il confronto non indica quale riferimento è stato usato né valuta l’identità del personaggio.")
                    : accepted.First.IsReference
                    ? T("Compare the pinned reference and saved scene visually. The local files match their saved records; identity was not scored.",
                        "Confronta a vista il riferimento fissato e la scena salvata. I file locali corrispondono ai record salvati; l’identità non è stata valutata.")
                    : T("Compare visual continuity yourself. The local files match these saved scene records; identity was not scored.",
                        "Valuta tu la continuità visiva. I file locali corrispondono alle scene salvate; l’identità non è stata valutata."),
                TextWrapping = TextWrapping.Wrap
            });
            if (batch is not null && ChatCharacterReferencePolicy.StorySceneOrder.Read(batch.Ordinals) is { } targets)
            {
                for (int i = 0; i < targets.Ordinals.Count; i++)
                {
                    int number = targets.Ordinals[i];
                    string title = batch.Choices[i].Target.Title;
                    body.Children.Add(new TextBlock
                    {
                        Text = T($"Scene {number}: {title}", $"Scena {number}: {title}"),
                        TextWrapping = TextWrapping.Wrap
                    });
                }
            }
            body.Children.Add(images);
            HistoryStore.NamedStoryboardCheckpoint? editCheckpoint = selection.PreviewOnly && !selection.PreviewReference && !selection.PreviewAdoptedStart && adoption is null
                ? await ReadEditCheckpointAsync() : null;
            if (!Current()) return;
            dialog = new ContentDialog
            {
                XamlRoot = root, Title = adoption is not null ? T("Reuse this storyboard image", "Riusa questa immagine dello storyboard")
                    : selection.PreviewReference
                    ? T("Preview pinned reference", "Anteprima riferimento fissato")
                    : selection.PreviousRevision
                    ? T("Compare this scene’s saved images", "Confronta le immagini salvate della scena")
                    : selection.PreviewAdoptedStart
                    ? T("Preview adopted video start image", "Anteprima immagine adottata per il video")
                    : selection.PreviewOnly
                    ? T("Preview storyboard still", "Anteprima immagine dello storyboard")
                    : accepted.First.IsReference
                    ? T("Compare reference and storyboard scene", "Confronta riferimento e scena dello storyboard")
                    : T("Compare storyboard stills", "Confronta immagini dello storyboard"),
                Content = new ScrollViewer { Content = body, MaxHeight = 480 },
                CloseButtonText = T("Close", "Chiudi"), DefaultButton = ContentDialogButton.Close,
                PrimaryButtonText = adoptCheckpoint is not null
                    ? batch is not null ? T("Use image for all listed scenes", "Usa l’immagine per tutte le scene elencate")
                        : T("Use this exact image", "Usa questa immagine esatta")
                    : editCheckpoint is not null ? T("Edit image copy…", "Modifica copia dell’immagine…") : string.Empty
            };
            AutomationProperties.SetAutomationId(dialog, adoption is not null ? "Chat_StoryboardStillAdoption" : selection.PreviewReference ? "Chat_PinnedReferencePreview" : selection.PreviousRevision
                ? "Chat_StoryboardStillVersions" : selection.PreviewAdoptedStart ? "Chat_AdoptedStoryboardVideoStartPreview"
                : selection.PreviewOnly ? "Chat_StoryboardStillPreview" : "Chat_StoryboardStillComparison");
            if (!Current() || !await MatchesSavedReferenceAsync() || !Current()) return;
            var action = await dialog.ShowAsync();
            // The read-only dialog is closed before opening the existing
            // transform. Neither the old dialog nor stale receipts are reused.
            dialog = null;
            if (adoption is not null)
            {
                if (action != ContentDialogResult.Primary || adoptCheckpoint is null || !OwnsUnchangedDraft()
                    || await ReadAdoptionCheckpointAsync(adoptCheckpoint.Identity) is not { } exact || !OwnsUnchangedDraft())
                    return;
                if (await session.SaveReviewedStoryboardStillAdoptionAsync(owner, exact, selection, adoption, accepted, limit,
                    OwnsUnchangedDraft, token, batch))
                {
                    if (!draftChanged && OwnsComposerVisit(owner, composerVisit) && InputBox.Text == command && _pendingAttachments.Count == 0)
                    {
                        ChatDraftCoordinator.Current.ClearDraft(owner.Id);
                        InputBox.Text = string.Empty;
                        SetRoutePreview(null);
                    }
                }
                else if (OwnsUnchangedDraft())
                    ShowTransientStatus(T("The reviewed image was not linked. The source and storyboard are unchanged.",
                        "L’immagine verificata non è stata associata. L’originale e lo storyboard non sono cambiati."));
                return;
            }
            if (action == ContentDialogResult.Primary)
            {
                if (editCheckpoint is null || !OwnsUnchangedDraft()
                    || await ReadEditCheckpointAsync(editCheckpoint.Identity) is not { } exact || !OwnsUnchangedDraft()
                    || StoryboardStillComparison.MatchEditableStill(owner, selection, limit, accepted) is not { } source)
                    return;
                await ShowChatImageRotationAsync(owner, source, new ExactStoryboardTransform(first, OwnsUnchangedDraft, token,
                    async () => await ReadEditCheckpointAsync(exact.Identity) is not null,
                    (png, width, height, ct) => session.SaveReviewedStoryboardStillCopyAsync(owner, source, exact,
                        selection, accepted, limit, png, width, height, OwnsUnchangedDraft, ct)));
            }
            if ((selection.PreviewReference || selection.PreviousRevision || selection.PreviewAdoptedStart
                || selection.ReferenceSlot is not null)
                && (!OwnsUnchangedDraft() || !await MatchesSavedReferenceAsync())) return;
            if (OwnsUnchangedDraft())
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
                ShowTransientStatus(selection.PreviewOnly
                    ? T("The recorded still could not be previewed locally.", "Non è stato possibile aprire l’anteprima locale dell’immagine registrata.")
                    : T("The recorded stills could not be compared locally.",
                        "Non è stato possibile confrontare le immagini registrate in locale."));
        }
        finally
        {
            InputBox.TextChanged -= ObserveDraftChange;
            session.MessageUpdated -= StoryChanged;
            session.MessageAdded -= StoryChanged;
            _storyStillComparisonActive = false;
        }

        static async Task<BitmapImage> Decode(StoryboardStillComparison.Source source, byte[] bytes)
        {
            var (width, height) = StoryboardStillComparison.ReadDimensions(source, bytes)
                ?? throw new InvalidOperationException("The reviewed image dimensions are unavailable.");
            double scale = Math.Min(1, Math.Min(360d / width, 310d / height));
            var bitmap = new BitmapImage
            {
                DecodePixelWidth = Math.Max(1, (int)(width * scale)),
                DecodePixelHeight = Math.Max(1, (int)(height * scale))
            };
            using var memory = new MemoryStream(bytes, writable: false);
            using var stream = memory.AsRandomAccessStream();
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }

        static StackPanel Panel(StoryboardStillComparison.Source source, BitmapImage bitmap, string? version = null)
        {
            var panel = new StackPanel { Spacing = 4, MaxWidth = 360 };
            string label = source.IsReference
                ? T($"Pinned character reference {source.Number}", $"Riferimento fissato {source.Number} del personaggio")
                : T($"Scene {source.Number}: {source.Title}", $"Scena {source.Number}: {source.Title}");
            if (version is not null) label = version + " · " + label;
            panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
            var image = new Image { Source = bitmap, Stretch = Stretch.Uniform, MaxHeight = 310 };
            AutomationProperties.SetName(image, label);
            panel.Children.Add(image);
            return panel;
        }
    }
}
