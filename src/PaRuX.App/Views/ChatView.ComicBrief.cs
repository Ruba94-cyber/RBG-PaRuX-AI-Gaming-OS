using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Windows.ApplicationModel.DataTransfer;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private ScrollViewer CreateComicTextReviewScroll(UIElement content, string label, string automationId)
    {
        var scroll = new ScrollViewer
        {
            Content = content,
            IsTabStop = true,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Enabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        AutomationProperties.SetAutomationId(scroll, automationId);
        AutomationProperties.SetName(scroll, label);
        return scroll;
    }

    private async Task ShowPreviousComicPanelComparisonAsync(Conversation owner, int number, string exactCommand)
    {
        var session = ChatSession.Current;
        var gaming = GamingManager.Current;
        var visit = _boundAttachmentVisit;
        if (!IsLoaded || XamlRoot is not { } root) return;
        int retired = 0;
        bool Current() => Volatile.Read(ref retired) == 0 && IsLoaded && XamlRoot == root && !gaming.IsActive
            && !owner.IsIncognito && OwnsComposerVisit(owner, visit)
            && _pendingAttachments.Count == 0 && InputBox.Text == exactCommand;
        if (!Current()) return;
        var comparison = session.ReadPreviouslySavedComicPanel(owner, number);
        if (!Current()) return;
        if (comparison is null)
        {
            ShowTransientStatus(T("No exact saved previous version for that one panel. A move, an insertion or another draft is not compared by position.",
                "Non c’è una versione precedente salvata per quella singola vignetta. Spostamenti, inserimenti o altre bozze non sono confrontati per posizione."));
            return;
        }

        var lines = new System.Collections.Generic.List<string>();
        Add(T("Caption", "Didascalia"), comparison.Previous.Caption, comparison.Current.Caption);
        Add(T("Image description", "Descrizione dell’immagine"), comparison.Previous.ImagePrompt, comparison.Current.ImagePrompt);
        lines.Add(T("Saved text only. No comic text or image changed.",
            "Solo testo salvato. Il testo del fumetto e le immagini non sono cambiati."));
        void Add(string label, string previous, string current)
        {
            if (previous != current)
                lines.Add(label + "\n" + T("Before: ", "Prima: ") + previous + "\n" + T("Now: ", "Ora: ") + current);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = T($"Comic panel {number}: previous and current text", $"Vignetta {number}: testo precedente e attuale"),
            CloseButtonText = T("Close", "Chiudi"),
            DefaultButton = ContentDialogButton.Close,
            Content = CreateComicTextReviewScroll(new TextBlock
            {
                Text = string.Join("\n\n", lines), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = false
            }, T("Previous and current panel text", "Testo precedente e attuale della vignetta"), "Chat_ComicPanelPreviousText_Scroll")
        };
        AutomationProperties.SetAutomationId(dialog, "Chat_ComicPanelPreviousText");
        void Retire()
        {
            if (Interlocked.Exchange(ref retired, 1) != 0) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                try { dialog.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            });
        }
        void RetireOnUnload(object sender, RoutedEventArgs args) => Retire();
        void RetireOnGaming(object? sender, EventArgs args) { if (gaming.IsActive) Retire(); }
        session.ConversationChanged += Retire;
        Unloaded += RetireOnUnload;
        gaming.StateChanged += RetireOnGaming;
        try
        {
            if (!Current()) return;
            await dialog.ShowAsync();
            if (!Current()) return;
            ChatDraftCoordinator.Current.ClearDraft(owner.Id);
            InputBox.Text = string.Empty;
            SetRoutePreview(null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (Current())
                ShowTransientStatus(T("The comic comparison could not open.", "Non è stato possibile aprire il confronto del fumetto."));
        }
        finally
        {
            session.ConversationChanged -= Retire;
            Unloaded -= RetireOnUnload;
            gaming.StateChanged -= RetireOnGaming;
        }
    }

    private async Task ShowComicDraftRoutingAsync(Conversation owner, string exactCommand)
    {
        var session = ChatSession.Current;
        var gaming = GamingManager.Current;
        var visit = _boundAttachmentVisit;
        if (!IsLoaded || XamlRoot is not { } root) return;
        int retired = 0;
        bool Current() => Volatile.Read(ref retired) == 0 && IsLoaded && XamlRoot == root && !gaming.IsActive
            && !owner.IsIncognito && OwnsComposerVisit(owner, visit) && _pendingAttachments.Count == 0
            && InputBox.Text == exactCommand;
        if (!Current()) return;
        var review = session.ReadSavedComicDraftRouting(owner);
        if (!Current()) return;
        if (review is null)
        {
            ShowTransientStatus(T("The exact saved comic draft is unavailable for routing review.",
                "La bozza esatta salvata non è disponibile per la revisione del percorso."));
            return;
        }

        bool italian = ChatItalian;
        var rows = new StackPanel { Spacing = 8, MaxWidth = 540 };
        void AddText(string text, bool heading = false)
        {
            var row = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = false };
            if (heading) row.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            rows.Children.Add(row);
        }
        void AddRoute(string title, ChatModelRouteInfo route)
        {
            AddText(title, heading: true);
            foreach (var line in ChatModelRouteExplanationBuilder.Build(route, italian))
                AddText(line.Label + ": " + line.Value);
        }
        AddRoute(T("Current saved draft · text", "Bozza attuale salvata · testo"), review.Current);
        if (review.Previous is { } prior)
            AddRoute(T("Linked previous draft · text", "Bozza precedente collegata · testo"), prior);
        AddText(T("This review shows saved text evidence only. It does not confirm routing for any panel image or video.",
            "Questa revisione mostra solo evidenze testuali salvate. Non conferma il percorso di immagini o video delle vignette."));

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = T("Comic draft routing", "Percorso del modello del fumetto"),
            CloseButtonText = T("Close", "Chiudi"),
            DefaultButton = ContentDialogButton.Close,
            Content = CreateComicTextReviewScroll(rows, T("Saved text routing evidence", "Evidenze salvate del percorso testuale"),
                "Chat_ComicDraftRouting_Scroll")
        };
        AutomationProperties.SetAutomationId(dialog, "Chat_ComicDraftRouting");
        void Retire()
        {
            if (Interlocked.Exchange(ref retired, 1) != 0) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                rows.Children.Clear();
                try { dialog.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            });
        }
        void RetireOnUnload(object sender, RoutedEventArgs args) => Retire();
        void RetireOnGaming(object? sender, EventArgs args) { if (gaming.IsActive) Retire(); }
        session.ConversationChanged += Retire;
        Unloaded += RetireOnUnload;
        gaming.StateChanged += RetireOnGaming;
        try
        {
            if (!Current()) return;
            await dialog.ShowAsync();
            if (!Current()) return;
            ChatDraftCoordinator.Current.ClearDraft(owner.Id);
            InputBox.Text = string.Empty;
            SetRoutePreview(null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (Current())
                ShowTransientStatus(T("The routing review could not open.", "Non è stato possibile aprire la revisione del percorso."));
        }
        finally
        {
            session.ConversationChanged -= Retire;
            Unloaded -= RetireOnUnload;
            gaming.StateChanged -= RetireOnGaming;
        }
    }

    private async Task ShowComicBriefAsync(ChatMessage message)
    {
        var session = ChatSession.Current;
        var owner = session.Conversation;
        var visit = _boundAttachmentVisit;
        if (session.PrepareComicPanelEdit(message) is not { } selection || message.ComicStory is not { } draft
            || XamlRoot is not { } root || !IsLoaded || !OwnsComposerVisit(owner, visit))
        {
            ShowTransientStatus(T("Open the current draft in this chat to preview its text.",
                "Apri la bozza corrente in questa chat per visualizzarne il testo."));
            return;
        }

        bool italian = ChatItalian;
        var scope = new ComboBox
        {
            Header = T("Text to preview", "Testo da visualizzare"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Items = { T("Entire comic", "Fumetto intero") }
        };
        AutomationProperties.SetAutomationId(scope, "Chat_ComicBrief_Scope");
        foreach (var panel in draft.Panels)
            scope.Items.Add(T("Panel ", "Vignetta ") + panel.Number.ToString(CultureInfo.CurrentCulture));
        var field = new ComboBox
        {
            Header = T("Panel text", "Testo della vignetta"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Items = { T("Full panel brief", "Riepilogo completo della vignetta"),
                T("Caption only", "Solo didascalia"), T("Image description only", "Solo descrizione immagine") },
            SelectedIndex = 0, IsEnabled = false
        };
        AutomationProperties.SetAutomationId(field, "Chat_ComicBrief_Field");
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = false };
        AutomationProperties.SetAutomationId(preview, "Chat_ComicBrief_Preview");
        var dialog = new ContentDialog
        {
            Title = T("Comic brief (text only)", "Riepilogo del fumetto (solo testo)"),
            XamlRoot = root,
            Content = CreateComicTextReviewScroll(new StackPanel
            {
                Spacing = 8,
                Children = { scope, field, preview }
            }, T("Comic brief preview", "Anteprima del riepilogo del fumetto"), "Chat_ComicBrief_Scroll"),
            PrimaryButtonText = T("Copy preview", "Copia anteprima"),
            CloseButtonText = T("Close", "Chiudi"),
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false
        };
        AutomationProperties.SetAutomationId(dialog, "Chat_ComicBrief_Dialog");
        var gaming = GamingManager.Current;
        int retired = 0;
        bool StillOwnsBrief() => Volatile.Read(ref retired) == 0 && IsLoaded && XamlRoot == root
            && !gaming.IsActive && OwnsComposerVisit(owner, visit);
        void Retire()
        {
            if (Interlocked.Exchange(ref retired, 1) != 0) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                try { dialog.Hide(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            });
        }
        void RetireOnUnload(object sender, RoutedEventArgs args) => Retire();
        void RetireOnGaming(object? sender, EventArgs args) { if (gaming.IsActive) Retire(); }
        ComicPanelField SelectedField() => scope.SelectedIndex <= 0 ? ComicPanelField.None : field.SelectedIndex switch
        {
            0 => ComicPanelField.None,
            1 => ComicPanelField.Caption,
            2 => ComicPanelField.ImagePrompt,
            _ => (ComicPanelField)(-1)
        };
        void Refresh()
        {
            field.IsEnabled = scope.SelectedIndex > 0;
            string? text = scope.SelectedIndex < 0 || !StillOwnsBrief() ? null : draft.BuildSelectedTextBrief(
                italian, scope.SelectedIndex == 0 ? null : scope.SelectedIndex, SelectedField());
            preview.Text = text ?? string.Empty;
            dialog.IsPrimaryButtonEnabled = text is not null;
        }

        scope.SelectionChanged += (_, _) => Refresh();
        field.SelectionChanged += (_, _) => Refresh();
        dialog.PrimaryButtonClick += (_, args) => { if (!StillOwnsBrief()) args.Cancel = true; };
        scope.SelectedIndex = 0;

        session.ConversationChanged += Retire;
        Unloaded += RetireOnUnload;
        gaming.StateChanged += RetireOnGaming;
        try
        {
            if (!StillOwnsBrief()) return;
            ContentDialogResult result;
            try { result = await dialog.ShowAsync(); }
            catch (Exception)
            {
                if (StillOwnsBrief())
                    ShowTransientStatus(T("The comic brief could not open.", "Non è stato possibile aprire il riepilogo."));
                return;
            }

            if (result != ContentDialogResult.Primary || XamlRoot != root || scope.SelectedIndex < 0 || !StillOwnsBrief()) return;
            int? panelNumber = scope.SelectedIndex == 0 ? null : scope.SelectedIndex;
            ComicPanelField selectedField = SelectedField();
            if (session.BuildCurrentComicTextBrief(message, selection, italian, panelNumber, selectedField) is not { } fresh
                || !string.Equals(fresh, preview.Text, StringComparison.Ordinal))
            {
                if (StillOwnsBrief())
                    ShowTransientStatus(T("The draft or its reference changed. Nothing was copied.",
                        "La bozza o il suo riferimento è cambiato. Non è stato copiato nulla."));
                return;
            }
            if (!StillOwnsBrief()) return;
            bool copied;
            try
            {
                var package = new DataPackage();
                package.SetText(fresh);
                copied = Clipboard.SetContentWithOptions(package, new ClipboardContentOptions
                {
                    IsAllowedInHistory = false,
                    IsRoamable = false
                });
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                copied = false;
            }
            ShowTransientStatus(copied
                ? T("Comic brief copied (text only).", "Riepilogo del fumetto copiato (solo testo).")
                : T("Could not copy the comic brief.", "Impossibile copiare il riepilogo del fumetto."));
        }
        finally
        {
            session.ConversationChanged -= Retire;
            Unloaded -= RetireOnUnload;
            gaming.StateChanged -= RetireOnGaming;
        }
    }
}
