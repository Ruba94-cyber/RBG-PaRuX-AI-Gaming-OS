using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using PaRuX.Services;
using Windows.System;
using Windows.UI.Core;

namespace PaRuX
{
    /// <summary>One entry of the Ctrl+K palette. Keywords are extra search words (English and Italian) that are not part of the title.</summary>
    internal sealed record PaletteCommand(string Id, string Title, string Keywords, Action Run);

    /// <summary>
    /// Ctrl+K command palette: type a few letters to jump to a workspace, switch AI/Gaming, start a new chat or toggle Console/TV.
    /// It reuses the sidebar's own navigation (same profile gate), so it can never open a surface the sidebar would hide.
    /// </summary>
    public sealed partial class MainWindow
    {
        private bool _commandPaletteOpen;

        private void InitializeCommandPalette()
        {
            if (RootGrid is not { } shell) return;
            var accelerator = new KeyboardAccelerator { Key = VirtualKey.K, Modifiers = VirtualKeyModifiers.Control };
            accelerator.Invoked += async (_, args) =>
            {
                if (!args.Handled)
                    await ShowCommandPaletteAsync(() => args.Handled = true);
            };
            shell.KeyboardAccelerators.Add(accelerator);
            foreach (QuickAction qa in QuickActionCatalog.All)
            {
                if (qa.AcceleratorKey is not char key) continue;
                string id = qa.Id;
                var quick = new KeyboardAccelerator { Key = (VirtualKey)key, Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift };
                quick.Invoked += (_, args) =>
                {
                    if (!args.Handled && !_commandPaletteOpen && Content?.XamlRoot is { } root
                        && IsPaletteShellAvailable(root) && TryRunQuickAction(id))
                        args.Handled = true;
                };
                shell.KeyboardAccelerators.Add(quick);
            }
        }

        /// <summary>Runs a quick action by opening the same control the mouse path uses, after going to the right workspace.</summary>
        private string? QuickActionWorkspace(string id) => QuickActionCatalog.ResolveWorkspaceTarget(id,
            SetupProfilePolicy.Parse(SettingsStore.Current.Data.SetupProfileId), PaRuX.Contracts.CorporateMode.IsActive);

        private bool TryRunQuickAction(string id)
        {
            if (App.IsShuttingDown || FirstRunSetupScreenOpen || QuickActionWorkspace(id) is not { } target
                || !TryNavigateWorkspace(target)
                || !string.Equals(ActiveWorkspaceTag(), target, StringComparison.Ordinal))
                return false;
            if (id == QuickActionCatalog.CreateImage)
            {
                if (EnsurePage(StudioWorkspace.Create) is not PaRuX.Views.CreateWorkspaceView create) return false;
                create.ShowImageMode();
                return true;
            }

            if (Content?.XamlRoot is not { } root) return false;
            ChatSession session = ChatSession.Current;
            var conversation = session.Conversation;
            long revision = session.ConversationRevision;
            return _dispatcher.TryEnqueue(() =>
            {
                if (!QuickActionCatalog.CanDeliverChatAction(ActiveWorkspaceTag(), conversation, session.Conversation,
                    IsPaletteShellAvailable(root) && session.ConversationRevision == revision,
                    QuickActionWorkspace(id) is not null))
                    return;

                switch (id)
                {
                    case QuickActionCatalog.SearchChats: TryFocusChatHistorySearch(); break;
                    case QuickActionCatalog.ChooseModel: ChatPage.QuickOpenModelPicker(); break;
                    case QuickActionCatalog.GenerationSettings: ChatPage.QuickOpenGenerationSettings(); break;
                    case QuickActionCatalog.AttachFile: ChatPage.QuickOpenAttachPicker(); break;
                }
            });
        }

        private List<PaletteCommand> BuildPaletteCommands()
        {
            var list = new List<PaletteCommand>();
            void Add(string id, string en, string it, string keywords, Action run) =>
                list.Add(new PaletteCommand(id, ConsoleText(en, it), keywords, run));

            void Workspace(string tag, string en, string it, string keywords)
            {
                if (!IsWorkspaceAllowedForSetup(tag)) return;
                Add("go-" + tag.Trim('_'), "Go to " + en, "Vai a " + it, keywords, () => TryNavigateWorkspace(tag));
            }
            Workspace("__chat__", "Chat", "Chat", "conversation talk message conversazione");
            Workspace("__create__", "Create", "Crea", "image video music speech immagine musica voce 3d");
            Workspace("__projects__", "Projects", "Progetti", "artifacts gallery repository artefatti");
            Workspace("__modelhub__", "Model Hub", "Model Hub", "models download install modelli scarica");
            Workspace("__gamestools__", "Games tools", "Strumenti giochi", "playnite mods downloads controller pad streaming guide mod giochi scarica");
            Workspace("__documents__", "Documents", "Documenti", "search files rag cerca file");
            Workspace("__settings__", "Settings", "Impostazioni", "preferences options language theme lingua tema opzioni");
            Workspace("__help__", "Help", "Aiuto", "guide support how to supporto");
            if (StudioModeToggle.IsOn)
            {
                Workspace("__modelrouting__", "Model routing", "Instradamento dei modelli", "routes roles ruoli");
                Workspace("__runtime__", "Runtime", "Runtime", "engine llama backend motore");
                Workspace("__lifecycle__", "Lifecycle Lab", "Lifecycle Lab", "lab test");
                Workspace("__workflows__", "Workflows", "Workflow", "automation automazione");
                Workspace("__tools__", "Tools", "Strumenti", "mcp skills agents agenti");
                Workspace("__observability__", "Observability", "Osservabilità", "logs metrics log metriche");
                Workspace("__updates__", "Updates", "Aggiornamenti", "update version versione");
            }
            foreach (QuickAction qa in QuickActionCatalog.All)
                if (QuickActionWorkspace(qa.Id) is not null)
                    list.Add(new PaletteCommand(qa.Id, QuickActionCatalog.PaletteTitle(qa, UiText.IsItalian),
                        qa.Keywords, () => TryRunQuickAction(qa.Id)));
            if (IsWorkspaceAllowedForSetup(ChatHomeNavigationPolicy.ChatWorkspaceTag))
                Add("new-chat", "New chat", "Nuova chat", "start conversation clear nuova conversazione",
                    () => NewChat_Click(NewChatButton, new RoutedEventArgs()));
            // Console mode is Playnite Fullscreen (the native PaRuX Console/TV shell was removed in gaming-removal step 3).
            if (IsWorkspaceAllowedForSetup(WorkspaceNavigationOrder.GamesWorkspaceTag))
                Add("console", "Open Playnite Console (Fullscreen)", "Apri Playnite Console (schermo intero)", "console fullscreen tv controller big picture playnite schermo intero",
                    () => _ = ShowPlayniteLauncherAsync(PaRuX.Contracts.PlayniteLauncherAction.Console, gamepad: false, fromRequest: true));
            return list;
        }

        private bool IsPaletteShellCurrent(XamlRoot root) =>
            !App.IsShuttingDown && !FirstRunSetupScreenOpen && !PlayniteLauncherOpen
            && ReferenceEquals(root, Content?.XamlRoot) && ReferenceEquals(root, RootGrid?.XamlRoot)
            && OverlayEscapeManager.Instance.ActiveCount == 0;

        private bool IsPaletteShellAvailable(XamlRoot root) =>
            IsPaletteShellCurrent(root) && TopInteractivePopup() is null;

        private async System.Threading.Tasks.Task ShowCommandPaletteAsync(Action onAdmitted)
        {
            if (_commandPaletteOpen || Content?.XamlRoot is not { } root || !IsPaletteShellAvailable(root)) return;
            bool corporate = PaRuX.Contracts.CorporateMode.IsActive;
            SetupProfile profile = SetupProfilePolicy.Parse(SettingsStore.Current.Data.SetupProfileId, corporate);
            bool advanced = StudioModeToggle.IsOn;
            string? workspace = ActiveWorkspaceTag();
            ChatSession? chatSession = SetupProfilePolicy.Plan(profile, corporate).ShowAiWorkspaces ? ChatSession.Current : null;
            long? chatRevision = chatSession?.ConversationRevision;

            bool IsCurrent() =>
                IsPaletteShellCurrent(root) && PaRuX.Contracts.CorporateMode.IsActive == corporate
                && SetupProfilePolicy.Parse(SettingsStore.Current.Data.SetupProfileId, corporate) == profile
                && StudioModeToggle.IsOn == advanced && string.Equals(ActiveWorkspaceTag(), workspace, StringComparison.Ordinal)
                && chatSession?.ConversationRevision == chatRevision;

            _commandPaletteOpen = true;
            try
            {
                List<PaletteCommand> all = BuildPaletteCommands();
                var search = new TextBox
                {
                    PlaceholderText = ConsoleText("Type a command or a workspace…", "Scrivi un comando o un'area…"),
                    MinWidth = 380,
                };
                AutomationProperties.SetAutomationId(search, "CommandPalette_Search");
                AutomationProperties.SetName(search, ConsoleText("Search commands", "Cerca comandi"));
                var list = new ListView { MaxHeight = 360, SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true };
                AutomationProperties.SetAutomationId(list, "CommandPalette_List");
                var empty = new TextBlock { Text = ConsoleText("No matching command", "Nessun comando corrispondente"), Opacity = 0.7, Visibility = Visibility.Collapsed, Margin = new Thickness(4) };
                var panel = new StackPanel { Spacing = 8 };
                panel.Children.Add(search);
                panel.Children.Add(list);
                panel.Children.Add(empty);
                var dialog = new ContentDialog
                {
                    XamlRoot = root,
                    Title = ConsoleText("Command palette", "Tavolozza dei comandi"),
                    Content = panel,
                    CloseButtonText = ConsoleText("Close", "Chiudi"),
                };
                AutomationProperties.SetAutomationId(dialog, "CommandPalette_Dialog");

                PaletteCommand? chosen = null;
                void Refresh()
                {
                    IReadOnlyList<PaletteCommand> shown = CommandPaletteFilter.Filter(all, search.Text, c => c.Title, c => c.Keywords);
                    list.Items.Clear();
                    foreach (PaletteCommand command in shown)
                    {
                        var item = new ListViewItem { Content = command.Title, Tag = command };
                        AutomationProperties.SetAutomationId(item, "CommandPalette_Item_" + command.Id);
                        AutomationProperties.SetName(item, command.Title);
                        list.Items.Add(item);
                    }
                    empty.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                    if (shown.Count > 0) list.SelectedIndex = 0;
                }
                bool Select(PaletteCommand? command)
                {
                    if (command is null || chosen is not null || !IsCurrent()) return false;
                    chosen = command;
                    dialog.Hide();
                    return true;
                }
                search.TextChanged += (_, _) => Refresh();
                search.KeyDown += (_, e) =>
                {
                    if (e.Handled || (e.Key != VirtualKey.Up && e.Key != VirtualKey.Down && e.Key != VirtualKey.Enter)
                        || IsDown(VirtualKey.Control) || IsDown(VirtualKey.Shift) || IsDown(VirtualKey.Menu)
                        || IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows))
                        return;

                    if ((e.Key == VirtualKey.Down || e.Key == VirtualKey.Up) && list.Items.Count > 0)
                    {
                        int previous = list.SelectedIndex;
                        int next = e.Key == VirtualKey.Down
                            ? Math.Min(list.Items.Count - 1, previous + 1)
                            : Math.Max(0, previous - 1);
                        if (next != previous)
                        {
                            list.SelectedIndex = next;
                            // Focus stays in search; explicitly reveal the newly selected command.
                            if (list.SelectedItem is ListViewItem item) list.ScrollIntoView(item);
                        }
                        e.Handled = true;
                    }
                    else if (e.Key == VirtualKey.Enter && !e.KeyStatus.WasKeyDown
                        && list.SelectedItem is ListViewItem { Tag: PaletteCommand command } && Select(command))
                    {
                        e.Handled = true;
                    }

                    static bool IsDown(VirtualKey key) =>
                        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;
                };
                list.ItemClick += (_, e) =>
                {
                    if (e.ClickedItem is ListViewItem item && list.Items.Contains(item))
                        Select(item.Tag as PaletteCommand);
                };
                dialog.Opened += (_, _) => search.Focus(FocusState.Programmatic);
                Refresh();
                if (!IsCurrent() || !IsPaletteShellAvailable(root)) return;
                // Setting Handled before ShowAsync would swallow Ctrl+K even when
                // another modal already won the root. The WinRT operation starts
                // synchronously; do not retain the accelerator event across the wait.
                try
                {
                    var showing = dialog.ShowAsync();
                    if (showing.Status == Windows.Foundation.AsyncStatus.Started) onAdmitted();
                    await showing;
                }
                catch (Exception ex) when (ex.HResult == unchecked((int)0x8000000E))
                {
                    // WinUI can reject ShowAsync if a different ContentDialog owns the root.
                    return;
                }
                if (chosen is not null && IsCurrent() && IsPaletteShellAvailable(root))
                    chosen.Run();
            }
            finally { _commandPaletteOpen = false; }
        }
    }
}
