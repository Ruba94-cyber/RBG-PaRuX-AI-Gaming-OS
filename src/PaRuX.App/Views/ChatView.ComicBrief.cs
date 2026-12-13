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
            Content = new StackPanel
            {
                Spacing = 8,
                Children = { scope, field, new ScrollViewer { MaxHeight = 290, Content = preview } }
            },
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
