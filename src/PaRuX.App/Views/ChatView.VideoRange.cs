using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Models;
using PaRuX.Services;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private static Button VideoReviewButton(string label)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
            IsEnabled = false
        };
        AutomationProperties.SetName(button, label);
        return button;
    }

    // Both groups keep their original logical children and keyboard order.
    // Size from the available DIPs and actual localized, text-scaled widths,
    // rather than a desktop pixel resolution or an estimated string length.
    private sealed class AdaptiveVideoReviewPanel : Panel
    {
        private bool _oneRow;

        protected override Size MeasureOverride(Size availableSize)
        {
            Span<double> naturalWidths = Children.Count <= 3 ? stackalloc double[Children.Count] : new double[Children.Count];
            for (int i = 0; i < Children.Count; i++)
            {
                Children[i].Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                naturalWidths[i] = Children[i].DesiredSize.Width;
            }

            _oneRow = WorkflowActionLayout.FitsOneRow(availableSize.Width, naturalWidths);
            double height = 0, width = 0;
            foreach (UIElement child in Children)
            {
                if (!_oneRow) child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
                Size desired = child.DesiredSize;
                width = _oneRow ? width + desired.Width : Math.Max(width, desired.Width);
                height = _oneRow ? Math.Max(height, desired.Height) : height + desired.Height;
            }

            double gaps = Math.Max(0, Children.Count - 1) * WorkflowActionLayout.Spacing;
            return new Size(Math.Min(availableSize.Width, width + (_oneRow ? gaps : 0)),
                height + (_oneRow ? 0 : gaps));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            double offset = 0;
            foreach (UIElement child in Children)
            {
                Size desired = child.DesiredSize;
                double widthLeft = Math.Max(0, finalSize.Width - (_oneRow ? offset : 0));
                child.Arrange(new Rect(_oneRow ? offset : 0, _oneRow ? 0 : offset,
                    Math.Min(widthLeft, desired.Width), desired.Height));
                offset += (_oneRow ? desired.Width : desired.Height) + WorkflowActionLayout.Spacing;
            }
            return finalSize;
        }
    }

    private readonly ChatStoryClipKeptMarks _storyClipKeptMarks = new();

    private void OnStoryClipMarksGamingChanged(object? sender, EventArgs args) => _storyClipKeptMarks.Retire();

    private static (StackPanel Panel, Action Refresh, Action Clear, Action Recall) CreateKeptVideoMarks(
        Func<bool> ownsTimeline, Func<TimeSpan> duration, Func<ChatVideoRange?> readRange, Action<ChatVideoRange> setMarks,
        Func<bool>? ownsRecordedSelection = null, Func<TimeSpan, ChatVideoKeptMarks?>? readKept = null,
        Func<ChatVideoKeptMarks, bool>? keepRecorded = null)
    {
        var panel = new StackPanel { Spacing = 6 };
        var actions = new AdaptiveVideoReviewPanel();
        var keep = VideoReviewButton(T("Keep these marks", "Tieni questi marcatori"));
        var restore = VideoReviewButton(T("Restore kept marks", "Ripristina marcatori tenuti"));
        var exchange = VideoReviewButton(T("Swap current and kept marks", "Scambia marcatori correnti e tenuti"));
        AutomationProperties.SetAutomationId(keep, "Chat_VideoRange_KeepMarks");
        AutomationProperties.SetAutomationId(restore, "Chat_VideoRange_RestoreMarks");
        AutomationProperties.SetHelpText(keep, keepRecorded is null
            ? T("Remember one start and end for this preview only.", "Ricorda un inizio e una fine solo per questa anteprima.")
            : T("Remember these marks if you reopen this exact recorded clip during this chat visit.",
                "Ricorda questi marcatori se riapri questa clip registrata durante questa visita alla chat."));
        AutomationProperties.SetHelpText(restore, T("Replace both current marks with the kept pair. No file is saved and playback does not start.",
            "Sostituisce entrambi i marcatori correnti con la coppia tenuta. Non salva file e non avvia la riproduzione."));
        AutomationProperties.SetAutomationId(exchange, "Chat_VideoRange_ExchangeMarks");
        AutomationProperties.SetHelpText(exchange, T(
            "Exchange two valid mark pairs. Use the same button again to return. This does not start playback or save a file.",
            "Scambia due coppie di marcatori valide. Premi di nuovo per tornare indietro. Non avvia la riproduzione e non salva file."));
        actions.Children.Add(keep);
        actions.Children.Add(restore);
        actions.Children.Add(exchange);
        panel.Children.Add(actions);
        var notice = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(notice, "Chat_VideoRange_KeptMarksStatus");
        AutomationProperties.SetLiveSetting(notice, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        panel.Children.Add(notice);

        ChatVideoKeptMarks? kept = null;
        keep.Click += (_, _) =>
        {
            if (!keep.IsEnabled || !ownsTimeline() || ChatVideoKeptMarks.Keep(duration(), readRange()) is not { } latest)
                return;
            if (keepRecorded is not null && !keepRecorded(latest)) return;
            kept = latest;
            Refresh();
        };
        restore.Click += (_, _) =>
        {
            if (!restore.IsEnabled || !ownsTimeline() || !(ownsRecordedSelection?.Invoke() ?? true) || kept?.Restore(duration(), readRange()) is not { } pair)
                return;
            setMarks(pair);
            Refresh();
        };
        exchange.Click += (_, _) =>
        {
            if (!exchange.IsEnabled || !ownsTimeline() || !(ownsRecordedSelection?.Invoke() ?? true)
                || kept?.Compare(duration(), readRange()) is not { } pair) return;
            kept = pair.Current;
            setMarks(pair.Kept.Range);
            Refresh();
        };
        return (panel, Refresh, Clear, Recall);

        void Recall()
        {
            if (readKept is not null && ownsTimeline())
                kept = readKept(duration());
        }

        void Refresh()
        {
            if (!ownsTimeline())
            {
                Clear();
                return;
            }
            TimeSpan timeline = duration();
            if (kept is { } old && old.Duration != timeline) Clear();
            var active = readRange();
            keep.IsEnabled = ChatVideoKeptMarks.Keep(timeline, active) is { } proposal && proposal != kept;
            restore.IsEnabled = kept?.Restore(timeline, active) is not null;
            var comparison = kept?.Compare(timeline, active);
            exchange.IsEnabled = comparison is not null;
            notice.Text = kept is { } retained
                ? T($"Kept: {Describe(retained.Range)}", $"Tenuti: {Describe(retained.Range)}")
                    + (keepRecorded is null ? T(" (this preview only).", " (solo per questa anteprima).") : ".")
                : string.Empty;
            if (comparison is { } pair)
                notice.Text += "\n" + T(
                    $"Current: {Describe(pair.Current.Range)}. Difference from kept: start {Sign(pair.StartDelta)} s, end {Sign(pair.EndDelta)} s, duration {Sign(pair.LengthDelta)} s.",
                    $"Correnti: {Describe(pair.Current.Range)}. Differenza dai tenuti: inizio {Sign(pair.StartDelta)} s, fine {Sign(pair.EndDelta)} s, durata {Sign(pair.LengthDelta)} s.");
        }

        static string Describe(ChatVideoRange range) =>
            $"{ChatVideoRangePolicy.FormatMark(range.Start)}–{ChatVideoRangePolicy.FormatMark(range.End)} s ({ChatVideoRangePolicy.FormatMark(range.Length)} s)";
        static string Sign(TimeSpan delta) =>
            (delta > TimeSpan.Zero ? "+" : delta < TimeSpan.Zero ? "−" : "") + ChatVideoRangePolicy.FormatMark(delta.Duration());

        void Clear()
        {
            kept = null;
            keep.IsEnabled = restore.IsEnabled = exchange.IsEnabled = false;
            notice.Text = string.Empty;
        }
    }

    private static bool IsChatVideoRangeSource(ChatAttachment attachment) =>
        string.Equals(attachment.MediaType, "video/mp4", StringComparison.OrdinalIgnoreCase)
        && string.Equals(Path.GetExtension(attachment.LocalPath), ".mp4", StringComparison.OrdinalIgnoreCase);

    private ChatVideoReviewLifetime? CaptureVideoReviewVisit(Conversation owner)
    {
        var session = ChatSession.Current;
        var gaming = GamingManager.Current;
        var visit = _boundAttachmentVisit;
        if (owner.IsIncognito || XamlRoot is not { } root) return null;
        long revision = session.ConversationRevision;
        bool OwnsView() => !owner.IsIncognito && IsLoaded && Visibility == Visibility.Visible && ReferenceEquals(XamlRoot, root)
            && !gaming.IsActive && session.ConversationRevision == revision && OwnsComposerVisit(owner, visit);
        if (!OwnsView()) return null;

        var scope = new ChatVideoReviewLifetime(OwnsView);
        void RetireOnUnload(object sender, RoutedEventArgs args) => scope.Retire();
        void RetireOnGaming(object? sender, EventArgs args) { if (gaming.IsActive) scope.Retire(); }
        long visibility = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility != Visibility.Visible) scope.Retire();
        });
        session.ConversationChanged += scope.Retire;
        Unloaded += RetireOnUnload;
        gaming.StateChanged += RetireOnGaming;
        scope.Detach = () =>
        {
            UnregisterPropertyChangedCallback(VisibilityProperty, visibility);
            gaming.StateChanged -= RetireOnGaming;
            Unloaded -= RetireOnUnload;
            session.ConversationChanged -= scope.Retire;
        };
        return scope;
    }

    private async void PreviewLocalMp4_Click(object sender, RoutedEventArgs args)
    {
        if (App.MainWin == null) return;
        Conversation owner = ChatSession.Current.Conversation;
        using var visit = CaptureVideoReviewVisit(owner);
        if (visit is null || !visit.IsCurrent) return;
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(".mp4");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
            StorageFile? selected = await visit.ReadIfCurrentAsync<StorageFile>(async () => await picker.PickSingleFileAsync());
            if (selected != null && visit.IsCurrent) await ShowChatVideoRangeAsync(owner, selected.Path, null, visit);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.Runtime.InteropServices.COMException)
        {
            if (visit.IsCurrent)
                ShowTransientStatus(T("This video could not be selected locally.", "Non è stato possibile selezionare questo video in locale."));
        }
    }

    private async Task ShowChatVideoRangeAsync(ChatAttachment attachment)
    {
        if (!IsChatVideoRangeSource(attachment)) return;
        Conversation owner = ChatSession.Current.Conversation;
        using var visit = CaptureVideoReviewVisit(owner);
        if (visit is not null && visit.IsCurrent)
            await ShowChatVideoRangeAsync(owner, attachment.LocalPath, attachment, visit);
    }

    private async Task PreviewRecordedStoryboardClipAsync(Conversation owner, int number, string? title = null, bool previous = false)
    {
        using var visit = CaptureVideoReviewVisit(owner);
        if (visit is null || !visit.IsCurrent) return;
        var session = ChatSession.Current;
        long imageLimit = ChatSession.CharacterImageLimit;
        int[] matches = [];
        ChatCharacterReferencePolicy.StoryClipPreview? Capture() => previous
            ? ChatCharacterReferencePolicy.CapturePreviousStoryClipPreview(owner, number, imageLimit)
            : title is null
                ? ChatCharacterReferencePolicy.CaptureStoryClipPreview(owner, number, imageLimit)
                : ChatCharacterReferencePolicy.CaptureNamedStoryClipPreview(owner, title, imageLimit, out matches);
        var selected = Capture();
        if (selected is null)
        {
            if (title is not null && matches.Length > 1)
            {
                string numbers = string.Join(", ", matches);
                ShowTransientStatus(T($"More than one scene matches that title ({numbers}). Preview the clip by scene number.",
                    $"Più scene corrispondono a quel titolo ({numbers}). Apri l’anteprima indicando il numero della scena."));
                return;
            }
            ShowTransientStatus(previous
                ? T("No verified local MP4 matches the last edited scene’s previous revision.",
                    "Nessun MP4 locale verificato corrisponde alla revisione precedente dell’ultima scena modificata.")
                : T("No recorded local MP4 matches that current storyboard scene.",
                    "Nessun MP4 locale registrato corrisponde alla scena corrente dello storyboard."));
            return;
        }

        bool StillSelected()
        {
            try { return selected == Capture(); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException) { return false; }
        }
        string? savedCreation = null;
        HistoryStore.NamedStoryboardCheckpoint? reviewedSceneRow = null;
        string ownerId = owner.Id;
        async Task<bool> ConfirmRecordedPreviewAsync()
        {
            if (!visit.IsCurrent || !StillSelected()) return false;
            var checkpoint = await Task.Run(() => HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId, readOnly: true));
            if (!visit.IsCurrent || !StillSelected() || ChatSession.CharacterImageLimit != imageLimit) return false;
            if (checkpoint is null || string.IsNullOrEmpty(checkpoint.Identity.CreatedUtc)
                || (savedCreation is not null && savedCreation != checkpoint.Identity.CreatedUtc)
                || !ChatCharacterReferencePolicy.MatchesSavedStoryClipPreview(selected, checkpoint.Conversation,
                    number, title, previous, imageLimit))
            {
                ShowTransientStatus(T("The recorded clip could not be confirmed in this saved storyboard.",
                    "Non è stato possibile confermare la clip registrata nello storyboard salvato."));
                return false;
            }
            // Unrelated changes may update the saved document without changing this
            // exact selected clip or creating a new history row incarnation.
            savedCreation = checkpoint.Identity.CreatedUtc;
            reviewedSceneRow = checkpoint;
            return true;
        }

        void StoryChanged(ChatMessage changed)
        {
            if (changed.CharacterReferenceAction is not null && !StillSelected()) visit.Retire();
        }

        session.MessageAdded += StoryChanged;
        session.MessageUpdated += StoryChanged;
        try
        {
            if (visit.IsCurrent && StillSelected() && await ConfirmRecordedPreviewAsync())
                await ShowChatVideoRangeAsync(owner, selected.AttachmentPath, selected.Attachment, visit, selected,
                    StillSelected, ConfirmRecordedPreviewAsync, () => reviewedSceneRow);
        }
        finally
        {
            session.MessageUpdated -= StoryChanged;
            session.MessageAdded -= StoryChanged;
        }
    }

    private async Task ShowChatVideoRangeAsync(Conversation owner, string selectedPath, ChatAttachment? attachment,
        ChatVideoReviewLifetime visit, ChatCharacterReferencePolicy.StoryClipPreview? story = null,
        Func<bool>? stillSelected = null, Func<Task<bool>>? confirmRecordedPreview = null,
        Func<HistoryStore.NamedStoryboardCheckpoint?>? recordedSceneCheckpoint = null)
    {
        ChatSession session = ChatSession.Current;
        string? selectedId = attachment?.Id, selectedName = attachment?.FileName,
            selectedType = attachment?.MediaType, selectedJob = attachment?.MediaJobId;
        long? selectedSize = attachment?.SizeBytes;
        object marksVisit = _storyClipKeptMarks.Visit;
        if (!StillInChat()) return;
        try
        {
            if (!Path.IsPathFullyQualified(selectedPath)) throw new InvalidDataException("A local video is required.");
            string path = Path.GetFullPath(selectedPath);
            if (!ChatVideoRangePolicy.IsOrdinaryWindowsMp4Path(path)
                || new DriveInfo(Path.GetPathRoot(path)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram)
                || !ChatVideoRangePolicy.HasOrdinarySourceMetadata(path))
                throw new InvalidDataException("The selected video is not available as an ordinary local file.");
            if (attachment != null)
            {
                string configured = SettingsStore.Current.Data.GeneratedVideosFolder;
                string expected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                    string.IsNullOrWhiteSpace(configured) ? AppPaths.GeneratedVideosDir : configured));
                string builtIn = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppPaths.GeneratedVideosDir));
                string? parent = Path.GetDirectoryName(path);
                if (!string.Equals(parent, expected, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(parent, builtIn, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Choose this video in the local picker to preview it.");
            }
            // Hold the checked source open read-only across preview and export. Ordinary writes
            // and replacement of this same file are denied by Windows while the handle is held.
            using var checkedSource = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long sourceBytes = checkedSource.Length;
            var prefix = new byte[ChatVideoRangePolicy.Mp4InspectionBytes];
            checkedSource.ReadExactly(prefix);
            if (!ChatVideoRangePolicy.HasPlausibleMp4TypeBox(prefix, sourceBytes))
                throw new InvalidDataException("The selected source has no plausible MP4 file type box.");
            ChatStoryClipMarksKey? recordedMarksKey = null;
            if (story is not null)
            {
                if (!OriginallySelected()) return;
                if (!await ChatCharacterReferencePolicy.MatchesOpenStoryClipAsync(checkedSource, story.Receipt.SizeBytes,
                    story.Receipt.Sha256, () => visit.IsCurrent))
                    throw new InvalidDataException("The selected video did not match its saved storyboard receipt.");
                if (!OriginallySelected() || confirmRecordedPreview is null
                    || !await confirmRecordedPreview() || !OriginallySelected()) return;
                checkedSource.Position = 0;
                recordedMarksKey = new(story.Scope, story.Activation, story.PreviousEdit, story.Receipt.Order,
                    story.Receipt.SceneId, story.Receipt.RevisionId, story.Receipt.JobId, story.AttachmentId,
                    story.Receipt.SizeBytes, story.Receipt.Sha256, story.Receipt.StartImageSha256);
            }
            bool canExportSource = story is null && sourceBytes <= ChatVideoHeldInput.MaximumBytes;
            long storyImageLimit = ChatSession.CharacterImageLimit;
            var excerptRow = recordedSceneCheckpoint?.Invoke();
            bool canSaveStoryExcerpt = story is not null && excerptRow is not null
                && ChatStoryboardExcerpt.Eligible(owner, story) && sourceBytes == story.Receipt.SizeBytes
                && HistoryStore.MatchesNamedStoryboardEditableHistory(owner, excerptRow);
            bool OwnsStoryExcerpt() => canSaveStoryExcerpt && OriginallySelected() && !GamingManager.Current.IsActive
                && ChatSession.CharacterImageLimit == storyImageLimit && ChatStoryboardExcerpt.Eligible(owner, story!);
            bool CanSaveClipCopy() => CanSaveCopy() && (canExportSource || OwnsStoryExcerpt());
            // Seekable preview and later decoder input both borrow this same
            // held file. Neither reconstructs a StorageFile from a path.
            checkedSource.Position = 0;
            using var previewStream = checkedSource.AsRandomAccessStream();
            if (!OriginallySelected()) return;
            using var source = MediaSource.CreateFromStream(previewStream, "video/mp4");
            using var player = new MediaPlayer { AutoPlay = false };
            var video = new MediaPlayerElement { AreTransportControlsEnabled = true, Height = 278, MaxWidth = 480 };
            AutomationProperties.SetAutomationId(video, "Chat_VideoRange_Player");
            video.SetMediaPlayer(player);
            var first = VideoReviewButton(T("Set start", "Segna inizio"));
            var last = VideoReviewButton(T("Set end", "Segna fine"));
            var play = VideoReviewButton(T("Play selection", "Riproduci selezione"));
            AutomationProperties.SetAutomationId(first, "Chat_VideoRange_Start");
            AutomationProperties.SetAutomationId(last, "Chat_VideoRange_End");
            AutomationProperties.SetAutomationId(play, "Chat_VideoRange_Play");
            var toolbar = new AdaptiveVideoReviewPanel();
            toolbar.Children.Add(first); toolbar.Children.Add(last); toolbar.Children.Add(play);
            var startField = new TextBox { Header = T("Start (seconds or m:ss)", "Inizio (secondi o m:ss)"), IsEnabled = false };
            var endField = new TextBox { Header = T("End (seconds or m:ss)", "Fine (secondi o m:ss)"), IsEnabled = false };
            AutomationProperties.SetAutomationId(startField, "Chat_VideoRange_StartSeconds");
            AutomationProperties.SetAutomationId(endField, "Chat_VideoRange_EndSeconds");
            var marks = new AdaptiveVideoReviewPanel();
            var seekStart = VideoReviewButton(T("Preview start", "Anteprima inizio"));
            var seekEnd = VideoReviewButton(T("Preview end", "Anteprima fine"));
            AutomationProperties.SetAutomationId(seekStart, "Chat_VideoRange_SeekStart");
            AutomationProperties.SetAutomationId(seekEnd, "Chat_VideoRange_SeekEnd");
            var startColumn = new StackPanel { Spacing = 4 };
            startColumn.Children.Add(startField);
            startColumn.Children.Add(seekStart);
            var endColumn = new StackPanel { Spacing = 4 };
            endColumn.Children.Add(endField);
            endColumn.Children.Add(seekEnd);
            marks.Children.Add(startColumn);
            marks.Children.Add(endColumn);
            var seekMiddle = VideoReviewButton(T("Preview selection midpoint", "Anteprima a metà selezione"));
            AutomationProperties.SetAutomationId(seekMiddle, "Chat_VideoRange_SeekMiddle");
            marks.Children.Add(seekMiddle);
            var nudgeButtons = new AdaptiveVideoReviewPanel();
            var seekEarlier = VideoReviewButton(T("Back 1 second", "Indietro di 1 secondo"));
            var seekLater = VideoReviewButton(T("Forward 1 second", "Avanti di 1 secondo"));
            AutomationProperties.SetAutomationId(seekEarlier, "Chat_VideoRange_SeekEarlier");
            AutomationProperties.SetAutomationId(seekLater, "Chat_VideoRange_SeekLater");
            string nudgeHelp = T("Move the paused preview without changing marks or saving a copy.",
                "Sposta l’anteprima in pausa senza cambiare i marcatori né salvare una copia.");
            AutomationProperties.SetHelpText(seekEarlier, nudgeHelp);
            AutomationProperties.SetHelpText(seekLater, nudgeHelp);
            nudgeButtons.Children.Add(seekEarlier);
            nudgeButtons.Children.Add(seekLater);
            var cutContextButtons = new AdaptiveVideoReviewPanel();
            var aroundStart = VideoReviewButton(T("Preview around start cut", "Anteprima attorno al taglio iniziale"));
            var aroundEnd = VideoReviewButton(T("Preview around end cut", "Anteprima attorno al taglio finale"));
            AutomationProperties.SetAutomationId(aroundStart, "Chat_VideoRange_ContextStartCut");
            AutomationProperties.SetAutomationId(aroundEnd, "Chat_VideoRange_ContextEndCut");
            string cutHelp = T("Play up to one second on each side of this cut, within the video. No marks change and no file is saved.",
                "Riproduce fino a un secondo per lato del taglio, entro i limiti del video. I marcatori non cambiano e nessun file viene salvato.");
            AutomationProperties.SetHelpText(aroundStart, cutHelp);
            AutomationProperties.SetHelpText(aroundEnd, cutHelp);
            cutContextButtons.Children.Add(aroundStart);
            cutContextButtons.Children.Add(aroundEnd);

            var wholeVideo = VideoReviewButton(T("Select whole video", "Seleziona tutto il video"));
            AutomationProperties.SetAutomationId(wholeVideo, "Chat_VideoRange_SelectWhole");
            AutomationProperties.SetHelpText(wholeVideo, T("Set both marks to the video bounds at millisecond precision. Longer selections can be previewed but not saved as clips.",
                "Imposta i due punti ai limiti del video al millisecondo. Le selezioni più lunghe si possono riprodurre in anteprima, ma non salvare come clip."));
            var clipLength = new TextBox
            {
                Header = T("Clip length (seconds, optional)", "Durata clip (secondi, facoltativa)"),
                IsEnabled = false
            };
            AutomationProperties.SetAutomationId(clipLength, "Chat_VideoRange_ClipLengthSeconds");
            AutomationProperties.SetHelpText(clipLength, T("Set an exact clip length by keeping the start, the end, or the midpoint. No video is saved.",
                "Imposta la durata esatta della clip conservando l’inizio, la fine o il punto medio. Nessun video viene salvato."));
            var applyLength = VideoReviewButton(T("Set end from length", "Imposta fine dalla durata"));
            AutomationProperties.SetAutomationId(applyLength, "Chat_VideoRange_ApplyLength");
            var applyLengthToStart = VideoReviewButton(T("Set start from length", "Imposta inizio dalla durata"));
            AutomationProperties.SetAutomationId(applyLengthToStart, "Chat_VideoRange_SetStartFromLength");
            var applyLengthAroundMiddle = VideoReviewButton(T("Resize around midpoint", "Ridimensiona attorno al punto medio"));
            AutomationProperties.SetAutomationId(applyLengthAroundMiddle, "Chat_VideoRange_SetLengthAroundMidpoint");
            AutomationProperties.SetHelpText(applyLengthAroundMiddle,
                T("Change both marks to fit this length around the current midpoint, to the nearest millisecond. Undo is available. Nothing is saved.",
                    "Sposta entrambi i marcatori per ottenere questa durata attorno al punto medio, al millisecondo più vicino. Puoi annullare. Non viene salvato nulla."));
            var moveSelection = VideoReviewButton(T("Align start to playhead", "Allinea l’inizio alla posizione corrente"));
            AutomationProperties.SetAutomationId(moveSelection, "Chat_VideoRange_MoveSelection");
            AutomationProperties.SetHelpText(moveSelection, T("Move both marks together without changing clip length.",
                "Sposta inizio e fine insieme senza cambiare la durata della clip."));
            var moveSelectionEnd = VideoReviewButton(T("Align end to playhead", "Allinea la fine alla posizione corrente"));
            AutomationProperties.SetAutomationId(moveSelectionEnd, "Chat_VideoRange_MoveSelectionEnd");
            AutomationProperties.SetHelpText(moveSelectionEnd, T(
                "Move both marks together so the selection ends at the current position. Clip length stays the same.",
                "Sposta insieme inizio e fine così la selezione termina alla posizione corrente. La durata non cambia."));
            var moveSelectionMiddle = VideoReviewButton(T("Center selection on playhead", "Centra la selezione sulla posizione corrente"));
            AutomationProperties.SetAutomationId(moveSelectionMiddle, "Chat_VideoRange_MoveSelectionMiddle");
            AutomationProperties.SetHelpText(moveSelectionMiddle, T(
                "Move both marks around the displayed playhead position without changing duration or the frame mark.",
                "Sposta inizio e fine attorno alla posizione corrente visualizzata senza cambiare durata o marcatore del fotogramma."));
            var shiftSeconds = new TextBox
            {
                Header = T("Move selection by (seconds)", "Sposta la selezione di (secondi)"),
                PlaceholderText = T("For example, -0.250 or +1.5", "Per esempio, -0,250 o +1,5"),
                IsEnabled = false
            };
            AutomationProperties.SetAutomationId(shiftSeconds, "Chat_VideoRange_ShiftSeconds");
            AutomationProperties.SetHelpText(shiftSeconds, T("Use up to three decimals. Negative moves earlier, positive moves later.",
                "Usa fino a tre decimali. Il segno meno anticipa, il segno più posticipa."));
            var shiftSelection = VideoReviewButton(T("Move both marks", "Sposta entrambi i marcatori"));
            AutomationProperties.SetAutomationId(shiftSelection, "Chat_VideoRange_ShiftSelection");
            AutomationProperties.SetHelpText(shiftSelection, T("Move the whole selection only if it fits. Duration stays the same and no copy is saved.",
                "Sposta l’intera selezione solo se rientra nel video. La durata non cambia e non viene salvata alcuna copia."));
            var frameField = new TextBox
            {
                Header = T("Frame position (seconds or m:ss, optional)", "Posizione fotogramma (secondi o m:ss, facoltativa)"),
                PlaceholderText = canExportSource
                    ? T("Empty uses the current position", "Vuoto usa la posizione corrente")
                    : T("Type seconds or m:ss", "Digita secondi o m:ss"),
                IsEnabled = false
            };
            AutomationProperties.SetAutomationId(frameField, "Chat_VideoRange_FrameSeconds");
            AutomationProperties.SetHelpText(frameField, canExportSource
                ? T("Preview or save the nearest frame before the end without changing clip marks.",
                    "Mostra o salva il fotogramma più vicino prima della fine senza cambiare i punti della clip.")
                : T("Preview a frame before the end. Saving is unavailable for this source.",
                    "Mostra un fotogramma prima della fine. Non è possibile salvarlo da questo sorgente."));
            var markFrame = VideoReviewButton(T("Mark current frame", "Segna fotogramma corrente"));
            AutomationProperties.SetAutomationId(markFrame, "Chat_VideoRange_MarkFrame");
            AutomationProperties.SetHelpText(markFrame, T(
                "Use the current position rounded down to a millisecond. The clip selection and playback stay unchanged.",
                "Usa la posizione corrente arrotondata per difetto al millisecondo. La selezione della clip e la riproduzione non cambiano."));
            var previewFrame = VideoReviewButton(T("Preview marked frame", "Anteprima del fotogramma indicato"));
            AutomationProperties.SetAutomationId(previewFrame, "Chat_VideoRange_PreviewFrame");
            AutomationProperties.SetHelpText(previewFrame, T("Pause and move to the typed frame time. No file is saved and clip marks stay unchanged.",
                "Mette in pausa e va alla posizione digitata. Non salva file e non cambia i punti della clip."));
            var setStartFromFrame = VideoReviewButton(T("Use frame as clip start", "Usa il fotogramma come inizio clip"));
            var setEndFromFrame = VideoReviewButton(T("Use frame as clip end", "Usa il fotogramma come fine clip"));
            AutomationProperties.SetAutomationId(setStartFromFrame, "Chat_VideoRange_FrameAsStart");
            AutomationProperties.SetAutomationId(setEndFromFrame, "Chat_VideoRange_FrameAsEnd");
            var centerSelection = VideoReviewButton(T("Center selection on marked frame", "Centra la selezione sul fotogramma indicato"));
            AutomationProperties.SetAutomationId(centerSelection, "Chat_VideoRange_CenterSelection");
            AutomationProperties.SetHelpText(centerSelection, T(
                "Keep the clip length and use the nearest millisecond marks that fit. No file is saved.",
                "Mantiene la durata della clip e usa i punti al millisecondo più vicini entro i limiti del video. Non salva file."));
            var undoCalculatedMarks = VideoReviewButton(T("Undo last mark calculation", "Annulla l’ultimo calcolo dei marcatori"));
            undoCalculatedMarks.Visibility = Visibility.Collapsed;
            AutomationProperties.SetAutomationId(undoCalculatedMarks, "Chat_VideoRange_UndoCalculatedMarks");
            AutomationProperties.SetHelpText(undoCalculatedMarks, T(
                "Restore the immediately previous valid pair of marks. This does not save a copy.",
                "Ripristina l’ultima coppia valida di marcatori. Non salva una copia."));
            var redoCalculatedMarks = VideoReviewButton(T("Redo last mark calculation", "Ripeti l’ultimo calcolo dei marcatori"));
            redoCalculatedMarks.Visibility = Visibility.Collapsed;
            AutomationProperties.SetAutomationId(redoCalculatedMarks, "Chat_VideoRange_RedoCalculatedMarks");
            AutomationProperties.SetHelpText(redoCalculatedMarks, T(
                "Reapply the exact pair you just undid in this video review. This does not save a copy.",
                "Riapplica la coppia appena annullata in questa anteprima video. Non salva una copia."));
            string audioLabel = T("Remove audio from the clip copy", "Rimuovi l’audio dalla copia della clip");
            var removeAudio = new CheckBox
            {
                Content = new TextBlock { Text = audioLabel, TextWrapping = TextWrapping.Wrap },
                IsEnabled = false
            };
            AutomationProperties.SetName(removeAudio, audioLabel);
            AutomationProperties.SetAutomationId(removeAudio, "Chat_VideoRange_RemoveAudio");
            var status = new TextBlock { Text = T("Opening local video…", "Apertura del video locale…"), TextWrapping = TextWrapping.Wrap };
            bool closed = false, release = false, settingMarks = false;
            var content = new StackPanel { Spacing = 8 };
            using StoryClipStartCard? compareStart = story is not null && excerptRow is not null
                ? BuildStoryClipStartComparison(owner, story, excerptRow, storyImageLimit,
                    () => !closed && !release && OriginallySelected() && HasExactPreviewPlayer())
                : null;
            if (compareStart is not null)
            {
                var media = new AdaptiveVideoReviewPanel();
                media.Children.Add(video);
                media.Children.Add(compareStart.Reference);
                content.Children.Add(media);
                content.Children.Add(compareStart.Controls);
            }
            else content.Children.Add(video);
            content.Children.Add(toolbar);
            content.Children.Add(marks);
            content.Children.Add(nudgeButtons);
            content.Children.Add(cutContextButtons);
            content.Children.Add(wholeVideo);
            content.Children.Add(clipLength);
            content.Children.Add(applyLength);
            content.Children.Add(applyLengthToStart);
            content.Children.Add(applyLengthAroundMiddle);
            content.Children.Add(moveSelection);
            content.Children.Add(moveSelectionEnd);
            content.Children.Add(moveSelectionMiddle);
            content.Children.Add(shiftSeconds);
            content.Children.Add(shiftSelection);
            content.Children.Add(removeAudio);
            content.Children.Add(frameField);
            content.Children.Add(markFrame);
            content.Children.Add(previewFrame);
            var frameBoundaries = new AdaptiveVideoReviewPanel();
            frameBoundaries.Children.Add(setStartFromFrame);
            frameBoundaries.Children.Add(setEndFromFrame);
            content.Children.Add(frameBoundaries);
            content.Children.Add(centerSelection);

            TimeSpan duration = TimeSpan.Zero;
            ChatVideoRange? playing = null;
            TimeSpan playingDuration = TimeSpan.Zero;
            bool playingEnteredRange = false;
            ChatVideoCutContext? playingCutContext = null;
            ChatVideoClipRequest? clipToSave = null;
            ChatVideoFrameRequest? frameToSave = null;
            int updatePending = 0;
            Action? refreshKeptMarks = null;
            ChatVideoCalculatedMarksUndo? calculatedUndo = null, calculatedRedo = null;
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = T("Review video range", "Controlla intervallo video"),
                Content = new ScrollViewer
                {
                    Content = content, MaxHeight = 490,
                    HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollMode = ScrollMode.Enabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                },
                PrimaryButtonText = story is null ? T("Save clip copy", "Salva copia clip")
                    : canSaveStoryExcerpt ? T("Choose folder and save excerpt", "Scegli cartella e salva estratto") : string.Empty,
                IsPrimaryButtonEnabled = false, CloseButtonText = T("Done", "Fine"),
                SecondaryButtonText = story is null ? T("Save frame copy", "Salva copia fotogramma") : string.Empty,
                IsSecondaryButtonEnabled = false, DefaultButton = ContentDialogButton.Close
            };
            bool OwnsRecordedMarks() => ReferenceEquals(_storyClipKeptMarks.Visit, marksVisit) && OriginallySelected();
            var keptMarks = CreateKeptVideoMarks(
                () => !closed && !release && StillInChat()
                    && startField.IsEnabled && endField.IsEnabled && player.PlaybackSession.NaturalDuration == duration,
                () => duration, ReadRange, RestoreKeptRangeMarks,
                recordedMarksKey is null ? null : OwnsRecordedMarks,
                recordedMarksKey is { } key
                    ? timeline => OwnsRecordedMarks() ? _storyClipKeptMarks.Read(marksVisit, key, timeline) : null
                    : null,
                recordedMarksKey is { } keepKey
                    ? marks => OwnsRecordedMarks() && _storyClipKeptMarks.Keep(marksVisit, keepKey, marks)
                    : null);
            content.Children.Add(keptMarks.Panel);
            content.Children.Add(undoCalculatedMarks);
            content.Children.Add(redoCalculatedMarks);
            content.Children.Add(status);
            refreshKeptMarks = keptMarks.Refresh;
            AutomationProperties.SetAutomationId(dialog, "Chat_VideoRange_Dialog");
            dialog.PrimaryButtonClick += (_, args) =>
            {
                clipToSave = null;
                if (!OwnsSeekControls() || !CanSaveClipCopy())
                {
                    args.Cancel = true;
                    return;
                }

                TimeSpan reviewedDuration = duration;
                string reviewedStart = startField.Text, reviewedEnd = endField.Text;
                bool? reviewedAudioChoice = canExportSource ? removeAudio.IsChecked : false;
                bool OwnsExactSelection() => OwnsSeekControls() && CanSaveClipCopy()
                    && (canExportSource || HistoryStore.MatchesNamedStoryboardEditableHistory(owner, excerptRow!))
                    && duration == reviewedDuration && startField.Text == reviewedStart
                    && endField.Text == reviewedEnd && (!canExportSource || removeAudio.IsChecked == reviewedAudioChoice);
                clipToSave = ChatVideoRangePolicy.CaptureReviewedClipRequest(reviewedDuration,
                    reviewedStart, reviewedEnd, reviewedAudioChoice == true, OwnsExactSelection,
                    () => player.PlaybackSession.NaturalDuration);
                if (clipToSave is null)
                {
                    args.Cancel = true;
                    if (OwnsSeekControls())
                        status.Text = T("The current marks or video timeline could not be confirmed. Check the selection or reopen the video. No clip was saved.",
                            "Impossibile confermare i marcatori o la durata del video. Controlla la selezione o riapri il video. Nessuna clip è stata salvata.");
                }
            };
            dialog.SecondaryButtonClick += (_, args) =>
            {
                frameToSave = null;
                if (release || !canExportSource || GamingManager.Current.IsActive || !StillInChat() || !CanSaveCopy())
                {
                    args.Cancel = true;
                    return;
                }
                playing = null;
                StopCutContext();
                frameToSave = CaptureFrameRequest();
                if (frameToSave is null)
                {
                    args.Cancel = true;
                    status.Text = T("Choose a position before the end, or type seconds or m:ss in the frame field.",
                        "Scegli una posizione prima della fine oppure inserisci secondi o m:ss nel campo fotogramma.");
                }
            };
            ContentDialogResult choice;
            first.Click += (_, _) => Mark(start: true);
            last.Click += (_, _) => Mark(start: false);
            startField.TextChanged += (_, _) => ChangedMarkText();
            endField.TextChanged += (_, _) => ChangedMarkText();
            void ChangedMarkText()
            {
                if (settingMarks) return;
                ClearCalculatedHistory();
                ReviewMarks();
            }
            frameField.TextChanged += (_, _) =>
            {
                if (!closed && !release && !GamingManager.Current.IsActive && StillInChat())
                {
                    RefreshFrameButton();
                    RefreshSeekButtons();
                }
            };
            clipLength.TextChanged += (_, _) => RefreshLengthButton();
            applyLength.Click += (_, _) =>
            {
                if (!CanSetLength() || ChatVideoRangePolicy.ResolveFromStartAndLength(duration, startField.Text, clipLength.Text)
                    is not { } selected) return;
                string end = ChatVideoRangePolicy.FormatMark(selected.End);
                if (PrepareCalculatedMarks(startField.Text, end)) SetRangeFields(startField.Text, end);
            };
            applyLengthToStart.Click += (_, _) =>
            {
                if (!CanSetLength() || ChatVideoRangePolicy.ResolveFromEndAndLength(duration, endField.Text, clipLength.Text)
                    is not { } selected) return;
                string start = ChatVideoRangePolicy.FormatMark(selected.Start);
                if (PrepareCalculatedMarks(start, endField.Text)) SetRangeFields(start, endField.Text);
            };
            applyLengthAroundMiddle.Click += (_, _) =>
            {
                if (!applyLengthAroundMiddle.IsEnabled || ReadCenteredLengthProposal() is not { } proposed
                    || !PrepareCalculatedRange(proposed)) return;
                SetRangeMarks(proposed);
            };
            wholeVideo.Click += (_, _) =>
            {
                if (closed || release || !wholeVideo.IsEnabled || GamingManager.Current.IsActive || !StillInChat()
                    || ChatVideoRangePolicy.ResolveWholeTimeline(duration) is not { } range) return;
                if (!PrepareCalculatedRange(range)) return;
                SetRangeMarks(range);
            };
            moveSelection.Click += (_, _) => AlignSelectionToPlayhead(moveSelection, ChatVideoRangePolicy.MoveSelectionToPlayhead);
            moveSelectionEnd.Click += (_, _) => AlignSelectionToPlayhead(moveSelectionEnd, ChatVideoRangePolicy.MoveSelectionEndToPlayhead);
            moveSelectionMiddle.Click += (_, _) => AlignSelectionToPlayhead(moveSelectionMiddle, ChatVideoRangePolicy.CenterSelectionOnPlayhead);
            void AlignSelectionToPlayhead(Button action, Func<TimeSpan, ChatVideoRange?, TimeSpan, ChatVideoRange?> propose)
            {
                TimeSpan reviewedDuration = duration;
                var selected = ReadRange();
                bool Current() => OwnsSeekControls() && action.IsEnabled && duration == reviewedDuration && ReadRange() == selected;
                if (selected is null || ReadReviewedPlayhead(reviewedDuration, Current) is not { } playhead) return;
                var proposal = propose(reviewedDuration, selected, playhead);
                if (proposal is not { } moved)
                {
                    status.Text = T("The full selection does not fit here. Both marks are unchanged.",
                        "La selezione intera non entra da qui. Inizio e fine sono invariati.");
                    return;
                }
                if (!Current() || !PrepareCalculatedRange(moved) || !Current()) return;
                SetRangeMarks(moved);
            }

            shiftSeconds.TextChanged += (_, _) => RefreshShiftButton();
            shiftSelection.Click += (_, _) =>
            {
                if (!shiftSelection.IsEnabled || ReadShiftProposal() is not { } shifted
                    || !PrepareCalculatedRange(shifted)) return;
                SetRangeMarks(shifted);
            };

            ChatVideoRange? ReadShiftProposal()
            {
                if (!shiftSeconds.IsEnabled || !OwnsSeekControls()) return null;
                try
                {
                    if (!OwnsCalculatedMarks()) return null;
                    return ChatVideoRangePolicy.ShiftSelection(duration, ReadRange(), shiftSeconds.Text);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    return null;
                }
            }

            void RefreshShiftButton() => shiftSelection.IsEnabled = ReadShiftProposal().HasValue;

            bool OwnsCalculatedMarks()
            {
                bool Current() => OwnsSeekControls() && startField.IsEnabled && endField.IsEnabled;
                if (!Current()) return false;
                try { return player.PlaybackSession.NaturalDuration == duration && Current(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    return false;
                }
            }

            bool PrepareCalculatedRange(ChatVideoRange range) => PrepareCalculatedMarks(
                ChatVideoRangePolicy.FormatMark(range.Start), ChatVideoRangePolicy.FormatMark(range.End));

            bool PrepareCalculatedMarks(string start, string end)
            {
                if (!OwnsCalculatedMarks() || ChatVideoRangePolicy.ResolveEdits(duration, start, end) is not { } next
                    || next == ReadRange()) return false;
                calculatedRedo = null;
                calculatedUndo = ChatVideoCalculatedMarksUndo.Capture(duration, startField.Text, endField.Text, start, end);
                return true;
            }

            void ClearCalculatedHistory()
            {
                calculatedUndo = calculatedRedo = null;
                SetCalculatedActionAvailable(undoCalculatedMarks, false);
                SetCalculatedActionAvailable(redoCalculatedMarks, false);
            }

            void RefreshCalculatedHistory()
            {
                if (!OwnsCalculatedMarks())
                {
                    ClearCalculatedHistory();
                    return;
                }
                if (calculatedUndo?.Restore(duration, startField.Text, endField.Text) is null)
                    calculatedUndo = null;
                if (calculatedRedo?.Reapply(duration, startField.Text, endField.Text) is null)
                    calculatedRedo = null;
                SetCalculatedActionAvailable(undoCalculatedMarks, calculatedUndo is not null);
                SetCalculatedActionAvailable(redoCalculatedMarks, calculatedRedo is not null);
            }

            static void SetCalculatedActionAvailable(Button button, bool available)
            {
                button.IsEnabled = available;
                button.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            }

            undoCalculatedMarks.Click += (_, _) =>
            {
                if (!undoCalculatedMarks.IsEnabled) return;
                if (!OwnsCalculatedMarks()
                    || calculatedUndo?.Restore(duration, startField.Text, endField.Text) is not { } previous)
                {
                    ClearCalculatedHistory();
                    return;
                }
                bool restoreFocus = undoCalculatedMarks.FocusState != FocusState.Unfocused;
                calculatedRedo = calculatedUndo;
                calculatedUndo = null;
                SetRangeFields(previous.Start, previous.End);
                if (restoreFocus && redoCalculatedMarks.IsLoaded && redoCalculatedMarks.IsEnabled && OwnsCalculatedMarks())
                    redoCalculatedMarks.Focus(FocusState.Programmatic);
            };

            redoCalculatedMarks.Click += (_, _) =>
            {
                if (!redoCalculatedMarks.IsEnabled) return;
                if (!OwnsCalculatedMarks()
                    || calculatedRedo?.Reapply(duration, startField.Text, endField.Text) is not { } replacement)
                {
                    ClearCalculatedHistory();
                    return;
                }
                bool restoreFocus = redoCalculatedMarks.FocusState != FocusState.Unfocused;
                calculatedUndo = calculatedRedo;
                calculatedRedo = null;
                SetRangeFields(replacement.Start, replacement.End);
                if (restoreFocus && undoCalculatedMarks.IsLoaded && undoCalculatedMarks.IsEnabled && OwnsCalculatedMarks())
                    undoCalculatedMarks.Focus(FocusState.Programmatic);
            };

            void SetRangeMarks(ChatVideoRange range) => SetRangeFields(
                ChatVideoRangePolicy.FormatMark(range.Start), ChatVideoRangePolicy.FormatMark(range.End));

            void RestoreKeptRangeMarks(ChatVideoRange range)
            {
                ClearCalculatedHistory();
                SetRangeMarks(range);
            }

            void SetRangeFields(string start, string end)
            {
                settingMarks = true;
                try
                {
                    startField.Text = start;
                    endField.Text = end;
                }
                finally { settingMarks = false; }
                ReviewMarks();
            }
            seekStart.Click += (_, _) => SeekToPosition(ChatVideoRangePolicy.ResolvePreviewPosition(duration, startField.Text));
            seekEnd.Click += (_, _) => SeekToPosition(ChatVideoRangePolicy.ResolvePreviewPosition(duration, endField.Text));
            seekMiddle.Click += (_, _) => SeekToPosition(ChatVideoRangePolicy.ResolveSelectionMidpoint(duration, ReadRange()));
            seekEarlier.Click += (_, _) => NudgePlayhead(seekEarlier, forward: false);
            seekLater.Click += (_, _) => NudgePlayhead(seekLater, forward: true);
            void NudgePlayhead(Button button, bool forward)
            {
                TimeSpan reviewedDuration = duration;
                bool Current() => button.IsEnabled && duration == reviewedDuration && OwnsSeekControls();
                if (ReadReviewedPlayhead(reviewedDuration, Current) is not { } playhead) return;
                if (Current())
                    SeekToPosition(ChatVideoRangePolicy.ResolvePlayheadNudge(reviewedDuration, playhead, forward));
            }

            markFrame.Click += (_, _) => MarkCurrentFrame();
            void MarkCurrentFrame()
            {
                TimeSpan reviewedDuration = duration;
                string previous = frameField.Text;
                bool Current() => OwnsSeekControls() && markFrame.IsEnabled && frameField.IsEnabled
                    && duration == reviewedDuration && frameField.Text == previous;
                if (ReadReviewedPlayhead(reviewedDuration, Current) is not { } playhead) return;
                if (ChatVideoRangePolicy.FrameMarkAtPlayhead(reviewedDuration, playhead) is not { } mark)
                {
                    status.Text = T("Choose a position before the end. The frame mark is unchanged.",
                        "Scegli una posizione prima della fine. Il marcatore del fotogramma non cambia.");
                    return;
                }
                if (Current()) frameField.Text = mark;
            }

            previewFrame.Click += (_, _) =>
            {
                if (frameField.IsEnabled && previewFrame.IsEnabled)
                    SeekToPosition(ChatVideoRangePolicy.ResolveFramePreviewPosition(duration, frameField.Text));
            };
            setStartFromFrame.Click += (_, _) => MarkBoundaryFromFrame(start: true);
            setEndFromFrame.Click += (_, _) => MarkBoundaryFromFrame(start: false);
            void MarkBoundaryFromFrame(bool start)
            {
                TimeSpan reviewedDuration = duration;
                string oldStart = startField.Text, oldEnd = endField.Text, frame = frameField.Text;
                if (!(start ? setStartFromFrame : setEndFromFrame).IsEnabled
                    || ReadFrameBoundaryProposal(start) is not { } exact
                    || duration != reviewedDuration || oldStart != startField.Text
                    || oldEnd != endField.Text || frame != frameField.Text)
                    return;
                calculatedRedo = null;
                calculatedUndo = ChatVideoCalculatedMarksUndo.Capture(reviewedDuration,
                    oldStart, oldEnd, exact.Start, exact.End);
                SetRangeFields(exact.Start, exact.End);
            }

            (string Start, string End)? ReadFrameBoundaryProposal(bool start)
            {
                TimeSpan reviewedDuration = duration;
                string exactFrame = frameField.Text, exactStart = startField.Text, exactEnd = endField.Text;
                if (!frameField.IsEnabled || !OwnsCalculatedMarks() || duration != reviewedDuration
                    || exactFrame != frameField.Text || exactStart != startField.Text || exactEnd != endField.Text)
                    return null;
                return ChatVideoRangePolicy.ResolveFrameAsClipBoundary(
                    reviewedDuration, exactFrame, exactStart, exactEnd, start);
            }

            centerSelection.Click += (_, _) =>
            {
                if (closed || release || !centerSelection.IsEnabled || GamingManager.Current.IsActive || !StillInChat()
                    || ChatVideoRangePolicy.CenterSelectionOnFrameMark(duration, ReadRange(), frameField.Text)
                        is not { } centered)
                    return;
                if (!PrepareCalculatedRange(centered)) return;
                SetRangeMarks(centered);
            };
            aroundStart.Click += (_, _) => PreviewCutContext(atStart: true);
            aroundEnd.Click += (_, _) => PreviewCutContext(atStart: false);

            bool HasExactPreviewPlayer()
            {
                try { return ReferenceEquals(video.MediaPlayer, player) && ReferenceEquals(player.Source, source); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { return false; }
            }

            bool OwnsCutPlayer() => !closed && !release && OriginallySelected() && HasExactPreviewPlayer();

            void PreviewCutContext(bool atStart)
            {
                var button = atStart ? aroundStart : aroundEnd;
                TimeSpan reviewedDuration = duration;
                string reviewedStart = startField.Text, reviewedEnd = endField.Text;
                if (!button.IsEnabled || !CanSeekReviewedTimeline()
                    || ChatVideoCutContext.Capture(reviewedDuration, reviewedStart, reviewedEnd, atStart) is not { } context) return;

                bool Current() => OwnsCutPlayer() && CanSeekReviewedTimeline() && duration == reviewedDuration
                    && startField.Text == reviewedStart && endField.Text == reviewedEnd;
                try
                {
                    if (!Current()) return;
                    playing = null;
                    playingCutContext = null;
                    bool started = context.TryStart(Current, () => player.PlaybackSession.NaturalDuration,
                        player.Pause, position => player.PlaybackSession.Position = position, () =>
                        {
                            playingCutContext = context;
                            player.Play();
                        });
                    if (!started || playingCutContext != context)
                    {
                        StopCutContext(mayBePlaying: true);
                        if (Current())
                            status.Text = T("The cut context could not be played. Your marks were kept.",
                                "Impossibile riprodurre il contesto del taglio. I marcatori sono rimasti invariati.");
                        return;
                    }
                    string first = ChatVideoRangePolicy.FormatMark(context.Window.Start);
                    string last = ChatVideoRangePolicy.FormatMark(context.Window.End);
                    string cut = ChatVideoRangePolicy.FormatMark(context.Cut);
                    status.Text = T($"Preview window: {first}–{last} s, cut at {cut} s. Marks are unchanged.",
                        $"Intervallo di anteprima: {first}–{last} s, taglio a {cut} s. I marcatori sono invariati.");
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    StopCutContext();
                }
            }

            void StopCutContext(bool mayBePlaying = false)
            {
                bool hadContext = playingCutContext.HasValue;
                playingCutContext = null;
                if (closed || release || (!hadContext && !mayBePlaying)) return;
                try
                {
                    // Never pause a replacement player or source by inference.
                    if (ReferenceEquals(video.MediaPlayer, player) && ReferenceEquals(player.Source, source))
                        player.Pause();
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    // If the decoder cannot pause, release only this exact
                    // preview; a replacement must remain untouched.
                    try
                    {
                        if (ReferenceEquals(video.MediaPlayer, player) && ReferenceEquals(player.Source, source)) Release();
                    }
                    catch (Exception releaseError) when (releaseError is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                }
            }

            void ObserveCutContext()
            {
                if (playingCutContext is not { } context) return;
                bool Current() => OwnsCutPlayer() && CanSeekReviewedTimeline() && duration == context.Duration
                    && ReadRange() == context.Marks && playingCutContext == context;
                try
                {
                    if (!Current() || !context.ContainsPlaybackPosition(player.PlaybackSession.Position) || !Current())
                        StopCutContext();
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    StopCutContext();
                }
            }

            play.Click += (_, _) =>
            {
                if (!play.IsEnabled || !CanSeekReviewedTimeline() || ReadRange() is not { } range
                    || !OwnsCutPlayer()) return;
                TimeSpan reviewedDuration = duration;
                bool boundedPlaybackMayBeActive = playing.HasValue || playingCutContext.HasValue;
                playingCutContext = null;
                try
                {
                    player.PlaybackSession.Position = range.Start;
                    // A seek can retire the reviewed timeline before Play.
                    if (!CanSeekReviewedTimeline() || duration != reviewedDuration || ReadRange() != range || !OwnsCutPlayer())
                    {
                        RetireBoundedPlayback();
                        return;
                    }
                    playing = range;
                    playingDuration = reviewedDuration;
                    playingEnteredRange = false;
                    boundedPlaybackMayBeActive = true;
                    player.Play();
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    RetireBoundedPlayback();
                    if (!closed && !release && StillInChat() && !GamingManager.Current.IsActive)
                        status.Text = T("The video could not play the selected range. Your marks were kept.",
                            "Impossibile riprodurre l’intervallo selezionato. I marcatori sono rimasti invariati.");
                }

                void RetireBoundedPlayback()
                {
                    playing = null;
                    if (!boundedPlaybackMayBeActive || closed || release) return;
                    try { if (HasExactPreviewPlayer()) player.Pause(); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                }
            };
            player.MediaOpened += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (closed || release || !StillInChat()) return;
                StopCutContext();
                keptMarks.Clear();
                ClearCalculatedHistory();
                duration = player.PlaybackSession.NaturalDuration;
                bool supported = ChatVideoRangePolicy.SupportsDuration(duration);
                first.IsEnabled = last.IsEnabled = startField.IsEnabled = endField.IsEnabled = clipLength.IsEnabled = supported;
                wholeVideo.IsEnabled = supported && StillInChat() && !GamingManager.Current.IsActive;
                shiftSeconds.IsEnabled = supported;
                RefreshLengthButton();
                RefreshShiftButton();
                frameField.IsEnabled = markFrame.IsEnabled = supported;
                keptMarks.Recall();
                keptMarks.Refresh();
                RefreshFrameButton();
                RefreshSeekButtons();
                status.Text = supported
                    ? T("Mark the start and end in the player or type seconds or m:ss (up to three decimals). The file is not changed.",
                        "Segna l’inizio e la fine nel video, oppure digita i secondi o m:ss (fino a tre decimali). Il file non cambia.")
                        + (story is not null ? (canSaveStoryExcerpt
                            ? T(" The saved excerpt is a separate local file. The storyboard is unchanged.",
                                " L’estratto salvato è un file locale separato. Lo storyboard non cambia.")
                            : T(" Preview only: the recorded storyboard clip was checked locally.",
                                " Solo anteprima: la clip registrata dello storyboard è stata controllata in locale."))
                            : canExportSource ? "" : T(" Preview only: the source exceeds the export limit.",
                                " Solo anteprima: il sorgente supera il limite per l’esportazione."))
                    : T("A bounded duration could not be verified.", "Non è stato possibile verificare una durata supportata.");
            });
            player.MediaFailed += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (closed || release || !StillInChat()) return;
                duration = TimeSpan.Zero;
                StopCutContext();
                keptMarks.Clear();
                ClearCalculatedHistory();
                playing = null;
                first.IsEnabled = last.IsEnabled = play.IsEnabled = startField.IsEnabled = endField.IsEnabled = false;
                aroundStart.IsEnabled = aroundEnd.IsEnabled = false;
                seekEarlier.IsEnabled = seekLater.IsEnabled = false;
                seekStart.IsEnabled = seekEnd.IsEnabled = seekMiddle.IsEnabled = previewFrame.IsEnabled = centerSelection.IsEnabled = false;
                setStartFromFrame.IsEnabled = setEndFromFrame.IsEnabled = false;
                removeAudio.IsEnabled = frameField.IsEnabled = markFrame.IsEnabled = wholeVideo.IsEnabled = false;
                clipLength.IsEnabled = applyLength.IsEnabled = applyLengthToStart.IsEnabled = applyLengthAroundMiddle.IsEnabled
                    = moveSelection.IsEnabled = moveSelectionEnd.IsEnabled = moveSelectionMiddle.IsEnabled = false;
                shiftSeconds.IsEnabled = shiftSelection.IsEnabled = false;
                dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
                status.Text = T("This video could not be decoded locally.", "Non è stato possibile decodificare questo video in locale.");
            });
            player.PlaybackSession.PositionChanged += (_, _) =>
            {
                if (Interlocked.Exchange(ref updatePending, 1) != 0) return;
                if (!DispatcherQueue.TryEnqueue(() =>
                {
                    Interlocked.Exchange(ref updatePending, 0);
                    if (closed || release) return;
                    if (GamingManager.Current.IsActive || !StillInChat()) { Release(); return; }
                    ObserveCutContext();
                    ObserveBoundedPlayback();
                    // With no typed frame time, Save follows the current playhead.
                    // Refresh only in this already coalesced, visit-owned callback.
                    RefreshFrameButtonAtOwnedPlayhead();
                })) Interlocked.Exchange(ref updatePending, 0);
            };
            void ObserveBoundedPlayback()
            {
                if (playing is not { } range) return;
                TimeSpan reviewedDuration = playingDuration;
                bool OwnsRange() => OriginallySelected() && CanSeekReviewedTimeline()
                    && duration == reviewedDuration && ReadRange() == range && OwnsCutPlayer();
                bool attemptedPause = false;
                try
                {
                    if (!HasExactPreviewPlayer()) { playing = null; return; }
                    var playback = player.PlaybackSession;
                    bool sameDuration = playback.NaturalDuration == reviewedDuration;
                    bool ownsRange = sameDuration && OwnsRange();
                    var decision = range.ObservePlayback(playback.Position, ownsRange, ref playingEnteredRange);
                    if (decision == ChatVideoRangePlaybackDecision.Continue) return;
                    playing = null;
                    if (!HasExactPreviewPlayer()) return;
                    attemptedPause = true;
                    player.Pause();
                    // Pause can retire the visit or change the decoder timeline/position.
                    if (decision == ChatVideoRangePlaybackDecision.ClampEnd && OwnsRange()
                        && playing is null && range.HasEnded(playback.Position))
                        playback.Position = range.End;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    playing = null;
                    if (!attemptedPause && !closed && !release)
                    {
                        try { if (HasExactPreviewPlayer()) player.Pause(); }
                        catch (Exception pauseError) when (pauseError is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                    }
                    if (OriginallySelected() && OwnsSeekControls())
                        status.Text = T("The video could not stop at the selection end. Your marks were kept.",
                            "Impossibile fermare il video alla fine della selezione. I marcatori sono rimasti invariati.");
                }
            }

            void RetirePreview()
            {
                void ReleaseOwnedPreview()
                {
                    if (closed) return;
                    Release();
                    try { dialog.Hide(); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                }
                if (DispatcherQueue.HasThreadAccess) ReleaseOwnedPreview();
                else DispatcherQueue.TryEnqueue(ReleaseOwnedPreview);
            }
            visit.ReleaseOnRetire(RetirePreview);
            try
            {
                if (!OriginallySelected()) return;
                player.Source = source;
                if (!OriginallySelected()) return;
                choice = await dialog.ShowAsync();
            }
            finally
            {
                closed = true;
                Release();
            }

            if (choice == ContentDialogResult.Primary && clipToSave is { } reviewed
                && !GamingManager.Current.IsActive && StillInChat() && CanSaveClipCopy())
            {
                if (canExportSource)
                    await ExportChatVideoClipAsync(owner, attachment, selectedPath, checkedSource, sourceBytes, reviewed, visit, StillInChat);
                else if (story is not null && excerptRow is not null)
                    await ExportReviewedStoryboardExcerptAsync(owner, excerptRow, story, storyImageLimit,
                        checkedSource, reviewed, visit, OwnsStoryExcerpt);
            }
            else if (canExportSource && choice == ContentDialogResult.Secondary && frameToSave is { } frame
                && !GamingManager.Current.IsActive && StillInChat() && CanSaveCopy())
                await ExportChatVideoFrameAsync(owner, attachment, selectedPath, checkedSource, sourceBytes, frame, visit, StillInChat);

            ChatVideoFrameRequest? CaptureFrameRequest()
            {
                if (!OwnsSeekControls() || !frameField.IsEnabled) return null;
                return ReadFrameRequestFromDecoder(OwnsSeekControls);
            }

            ChatVideoFrameRequest? ReadFrameRequestFromDecoder(Func<bool> ownsFrameAction)
            {
                TimeSpan reviewedDuration = duration;
                string reviewedMark = frameField.Text;
                bool Current() => ownsFrameAction() && frameField.IsEnabled
                    && duration == reviewedDuration && frameField.Text == reviewedMark;
                try
                {
                    if (!Current()) return null;
                    var playback = player.PlaybackSession;
                    return ChatVideoRangePolicy.CaptureReviewedFrameRequest(reviewedDuration, reviewedMark, Current,
                        () => playback.NaturalDuration, () => playback.Position,
                        () => (playback.NaturalVideoWidth, playback.NaturalVideoHeight));
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    return null;
                }
            }

            void RefreshFrameButton() =>
                dialog.IsSecondaryButtonEnabled = canExportSource && frameField.IsEnabled
                    && OwnsSeekControls() && CanSaveCopy() && CaptureFrameRequest() is not null;

            // The position dispatcher already checked exact attachment ownership.
            // Avoid repeating a full history lookup just to update this affordance.
            void RefreshFrameButtonAtOwnedPlayhead()
            {
                bool enabled = canExportSource && frameField.IsEnabled && MaySaveAtOwnedPlayhead()
                    && ReadFrameRequestFromDecoder(MaySaveAtOwnedPlayhead) is not null && MaySaveAtOwnedPlayhead();
                if (dialog.IsSecondaryButtonEnabled != enabled)
                    dialog.IsSecondaryButtonEnabled = enabled;
            }

            bool MaySaveAtOwnedPlayhead() => !closed && !release && visit.IsCurrent
                && ReferenceEquals(owner, session.Conversation) && !GamingManager.Current.IsActive
                && !owner.IsIncognito && !session.IsBusy;

            TimeSpan? ReadReviewedPlayhead(TimeSpan reviewedDuration, Func<bool> current)
            {
                if (!current()) return null;
                try
                {
                    var playback = player.PlaybackSession;
                    return ChatVideoRangePolicy.CaptureReviewedPlayhead(reviewedDuration, current,
                        () => playback.NaturalDuration, () => playback.Position);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    return null;
                }
            }

            void Mark(bool start)
            {
                TimeSpan reviewedDuration = duration;
                string previousStart = startField.Text, previousEnd = endField.Text;
                bool Current() => OwnsSeekControls() && (start ? first : last).IsEnabled
                    && startField.IsEnabled && endField.IsEnabled && duration == reviewedDuration
                    && startField.Text == previousStart && endField.Text == previousEnd;
                if (ReadReviewedPlayhead(reviewedDuration, Current) is not { } playhead) return;
                if (ChatVideoRangePolicy.ClipMarkAtPlayhead(reviewedDuration, playhead, start,
                    start ? previousEnd : previousStart) is not { } mark)
                {
                    status.Text = T("That position would not form a valid clip. Both marks are unchanged.",
                        "Quel punto non formerebbe una clip valida. Inizio e fine sono invariati.");
                    return;
                }
                string nextStart = start ? mark : previousStart, nextEnd = start ? previousEnd : mark;
                if (!Current() || ChatVideoRangePolicy.ParseTimelineMark(start ? previousStart : previousEnd)
                    == ChatVideoRangePolicy.ParseTimelineMark(mark)) return;
                // Retain the exact earlier text (including a local decimal
                // separator) if this replaces a valid reviewed selection.
                calculatedRedo = null;
                calculatedUndo = ChatVideoCalculatedMarksUndo.Capture(reviewedDuration,
                    previousStart, previousEnd, nextStart, nextEnd);
                SetRangeFields(nextStart, nextEnd);
            }

            bool CanSetLength() => !closed && !release && !GamingManager.Current.IsActive && StillInChat()
                && clipLength.IsEnabled;

            ChatVideoRange? ReadCenteredLengthProposal()
            {
                if (!CanSetLength()) return null;
                try
                {
                    if (player.PlaybackSession.NaturalDuration != duration || !CanSetLength()) return null;
                    return ChatVideoRangePolicy.ResizeSelectionAroundMidpoint(duration, ReadRange(), clipLength.Text);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    return null;
                }
            }

            void RefreshLengthButton()
            {
                bool canSet = CanSetLength();
                applyLength.IsEnabled = canSet
                    && ChatVideoRangePolicy.ResolveFromStartAndLength(duration, startField.Text, clipLength.Text).HasValue;
                applyLengthToStart.IsEnabled = canSet
                    && ChatVideoRangePolicy.ResolveFromEndAndLength(duration, endField.Text, clipLength.Text).HasValue;
                applyLengthAroundMiddle.IsEnabled = ReadCenteredLengthProposal().HasValue;
            }

            ChatVideoRange? ReadRange() =>
                ChatVideoRangePolicy.ResolveEdits(duration, startField.Text, endField.Text);

            bool OwnsSeekControls() => !closed && !release && !GamingManager.Current.IsActive && StillInChat();

            bool CanSeekReviewedTimeline()
            {
                if (!OwnsSeekControls()) return false;
                try
                {
                    var playback = player.PlaybackSession;
                    return playback.CanSeek && ChatVideoRangePolicy.SupportsDuration(duration)
                        && playback.NaturalDuration == duration && OwnsSeekControls();
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    return false;
                }
            }

            void RefreshSeekButtons()
            {
                bool canSeek = CanSeekReviewedTimeline();
                seekEarlier.IsEnabled = seekLater.IsEnabled = canSeek;
                setStartFromFrame.IsEnabled = ReadFrameBoundaryProposal(start: true).HasValue;
                setEndFromFrame.IsEnabled = ReadFrameBoundaryProposal(start: false).HasValue;
                play.IsEnabled = CanSeekReviewedTimeline() && ReadRange().HasValue;
                aroundStart.IsEnabled = canSeek && ChatVideoCutContext.Capture(duration, startField.Text, endField.Text, atStart: true).HasValue;
                aroundEnd.IsEnabled = canSeek && ChatVideoCutContext.Capture(duration, startField.Text, endField.Text, atStart: false).HasValue;

                seekStart.IsEnabled = canSeek && ChatVideoRangePolicy.ResolvePreviewPosition(duration, startField.Text).HasValue;
                seekEnd.IsEnabled = canSeek && ChatVideoRangePolicy.ResolvePreviewPosition(duration, endField.Text).HasValue;
                seekMiddle.IsEnabled = canSeek && ChatVideoRangePolicy.ResolveSelectionMidpoint(duration, ReadRange()).HasValue;
                centerSelection.IsEnabled = !closed && !release && !GamingManager.Current.IsActive && StillInChat()
                    && frameField.IsEnabled
                    && ChatVideoRangePolicy.CenterSelectionOnFrameMark(duration, ReadRange(), frameField.Text).HasValue;
                previewFrame.IsEnabled = canSeek && frameField.IsEnabled
                    && ChatVideoRangePolicy.ResolveFramePreviewPosition(duration, frameField.Text).HasValue;
            }

            void SeekToPosition(TimeSpan? target)
            {
                TimeSpan reviewedDuration = duration;
                if (target is not { } position || position < TimeSpan.Zero || position >= reviewedDuration
                    || !CanSeekReviewedTimeline() || duration != reviewedDuration)
                    return;
                try
                {
                    playing = null;
                    playingCutContext = null;
                    player.Pause();
                    if (!CanSeekReviewedTimeline() || duration != reviewedDuration) return;
                    player.PlaybackSession.Position = position;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                {
                    if (!OwnsSeekControls()) return;
                    status.Text = T("The video could not move to that mark.", "Non è stato possibile raggiungere quel punto del video.");
                }
            }

            void ReviewMarks()
            {
                if (settingMarks || closed || release || GamingManager.Current.IsActive || !StillInChat()) return;
                StopCutContext();
                RefreshSeekButtons();
                RefreshLengthButton();
                RefreshShiftButton();
                refreshKeptMarks?.Invoke();
                RefreshCalculatedHistory();
                if (playing.HasValue)
                {
                    playing = null;
                    player.Pause();
                }
                ChatVideoRange? selected = ReadRange();
                moveSelection.IsEnabled = moveSelectionEnd.IsEnabled = moveSelectionMiddle.IsEnabled = selected.HasValue;
                dialog.IsPrimaryButtonEnabled = selected is { } range && ChatVideoRangePolicy.CanExport(range)
                    && CanSaveClipCopy();
                removeAudio.IsEnabled = canExportSource && dialog.IsPrimaryButtonEnabled;
                status.Text = selected is { } valid
                    ? T("Selected duration: ", "Durata selezionata: ") + ChatVideoRangePolicy.FormatMark(valid.Length) + " s"
                        + (dialog.IsPrimaryButtonEnabled ? "" : T(" · Preview only", " · Solo anteprima"))
                    : T("Set a valid range inside the video (at least 0.1 s).", "Imposta un intervallo valido nel video (almeno 0,1 s).");
            }

            void Release()
            {
                if (release) return;
                release = true;
                compareStart?.Close();
                playingCutContext = null;
                keptMarks.Clear();
                ClearCalculatedHistory();
                playing = null;
                try { player.Pause(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                try { player.Source = null; }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
                first.IsEnabled = last.IsEnabled = play.IsEnabled = startField.IsEnabled = endField.IsEnabled = false;
                aroundStart.IsEnabled = aroundEnd.IsEnabled = false;
                seekEarlier.IsEnabled = seekLater.IsEnabled = false;
                seekStart.IsEnabled = seekEnd.IsEnabled = seekMiddle.IsEnabled = previewFrame.IsEnabled = centerSelection.IsEnabled = false;
                setStartFromFrame.IsEnabled = setEndFromFrame.IsEnabled = false;
                removeAudio.IsEnabled = frameField.IsEnabled = markFrame.IsEnabled = wholeVideo.IsEnabled = false;
                clipLength.IsEnabled = applyLength.IsEnabled = applyLengthToStart.IsEnabled = applyLengthAroundMiddle.IsEnabled
                    = moveSelection.IsEnabled = moveSelectionEnd.IsEnabled = moveSelectionMiddle.IsEnabled = false;
                shiftSeconds.IsEnabled = shiftSelection.IsEnabled = false;
                dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
                if (!closed)
                    status.Text = T("Video preview stopped. Reopen it to continue.",
                        "Anteprima video interrotta. Riaprila per continuare.");
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Log.Write("Local video range preview failed: " + ex.GetType().Name);
            if (OriginallySelected())
                ShowTransientStatus(T("This video could not be opened locally.", "Non è stato possibile aprire questo video in locale."));
        }

        bool StillInChat() => visit.IsCurrent && ReferenceEquals(owner, session.Conversation)
            && (attachment is null || (attachment.Id == selectedId && attachment.FileName == selectedName
                && attachment.MediaType == selectedType && attachment.MediaJobId == selectedJob && attachment.SizeBytes == selectedSize
                && IsChatVideoRangeSource(attachment)
                && string.Equals(attachment.LocalPath, selectedPath, StringComparison.Ordinal)
                && owner.Messages.Any(message => message.Attachments?.Any(a => ReferenceEquals(a, attachment)) == true)));

        bool OriginallySelected() => StillInChat() && (stillSelected?.Invoke() ?? true);

        bool CanSaveCopy() => attachment is null
            ? session.CanSavePickedMediaCopy(owner)
            : session.CanEditChatMedia(owner, attachment, selectedPath);
    }
}
