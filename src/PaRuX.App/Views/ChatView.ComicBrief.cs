using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Models;
using PaRuX.Services;
using Windows.ApplicationModel.DataTransfer;

namespace PaRuX.Views;

public sealed partial class ChatView
{
    private async Task ShowComicBriefAsync(ChatMessage message)
    {
        var session = ChatSession.Current;
        if (session.PrepareComicPanelEdit(message) is not { } selection || message.ComicStory is not { } draft
            || XamlRoot is not { } root)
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
        var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = false };
        AutomationProperties.SetAutomationId(preview, "Chat_ComicBrief_Preview");
        var dialog = new ContentDialog
        {
            Title = T("Comic brief (text only)", "Riepilogo del fumetto (solo testo)"),
            XamlRoot = root,
            Content = new StackPanel
            {
                Spacing = 8,
                Children = { scope, new ScrollViewer { MaxHeight = 290, Content = preview } }
            },
            PrimaryButtonText = T("Copy preview", "Copia anteprima"),
            CloseButtonText = T("Close", "Chiudi"),
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false
        };
        AutomationProperties.SetAutomationId(dialog, "Chat_ComicBrief_Dialog");
        scope.SelectionChanged += (_, _) =>
        {
            string? text = scope.SelectedIndex switch
            {
                0 => draft.BuildTextBrief(italian),
                > 0 => draft.BuildPanelTextBrief(scope.SelectedIndex, italian),
                _ => null
            };
            preview.Text = text ?? string.Empty;
            dialog.IsPrimaryButtonEnabled = text is not null;
        };
        scope.SelectedIndex = 0;

        ContentDialogResult result;
        try { result = await dialog.ShowAsync(); }
        catch (Exception)
        {
            ShowTransientStatus(T("The comic brief could not open.", "Non è stato possibile aprire il riepilogo."));
            return;
        }

        if (result != ContentDialogResult.Primary || XamlRoot != root || scope.SelectedIndex < 0) return;
        int? panelNumber = scope.SelectedIndex == 0 ? null : scope.SelectedIndex;
        if (session.BuildCurrentComicTextBrief(message, selection, italian, panelNumber) is not { } fresh
            || !string.Equals(fresh, preview.Text, StringComparison.Ordinal))
        {
            ShowTransientStatus(T("The draft or its reference changed. Nothing was copied.",
                "La bozza o il suo riferimento è cambiato. Non è stato copiato nulla."));
            return;
        }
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
}
