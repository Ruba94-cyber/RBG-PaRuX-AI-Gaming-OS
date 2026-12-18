using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Services;

namespace PaRuX
{
    /// <summary>
    /// A short walkthrough of the sidebar, shown once after first-run setup.
    ///
    /// PaRuX has a lot of surface, and someone who has never used a local AI tool has no way to guess
    /// that "Model Hub" is where models come from or that the interface switch hides most of the
    /// product. Documentation does not fix that, because nobody reads it before their first question.
    ///
    /// Deliberately built in code rather than XAML: each step points at a control that already
    /// exists, and a tour that lived in markup would be a second place where the sidebar is
    /// described - free to drift from the sidebar itself. One TeachingTip is created, reused and
    /// removed, so a skipped tour leaves nothing behind in the visual tree.
    /// </summary>
    public sealed partial class MainWindow
    {
        private sealed record TourStep(FrameworkElement? Target, string Title, string Body);

        private List<TourStep>? _tourSteps;
        private int _tourIndex;
        private TeachingTip? _tourTip;

        /// <summary>
        /// Runs the tour if this user has never seen it. Called after first-run setup finishes;
        /// safe to call at any time, because it does nothing once the flag is set.
        /// </summary>
        private void MaybeStartGuidedTour()
        {
            if (SettingsStore.Current.Data.GuidedTourCompleted) return;
            StartGuidedTour();
        }

        /// <summary>Starts the tour unconditionally - what the "Show me around" button or Help calls.</summary>
        public void StartGuidedTour()
        {
            if (_tourTip != null && _tourTip.IsOpen) return;

            if (NavView != null)
            {
                NavView.IsPaneOpen = true;
            }

            OverlayEscapeManager.Instance.Push(new OverlayDescriptor(
                "GuidedTour",
                OverlayKind.TeachingTip,
                isDismissibleOnEscape: true,
                triggeringControlAutomationId: "MainWindow_NewChat_Button",
                accessibleLabel: "Guided Tour Walkthrough"));
            _tourSteps = BuildTourSteps();
            _tourIndex = 0;
            ShowCurrentTourStep();
        }

        private List<TourStep> BuildTourSteps() => new()
        {
            new(ChatNavItem,
                T("Chat is your home workspace", "Chat è la tua area principale"),
                T("Chat is always listed first and is one click away from any workspace. Returning from another workspace keeps your open conversation and unsent draft intact.",
                    "Chat è sempre la prima voce ed è a un clic da ogni altra area. Tornando da un'altra area ritrovi la conversazione aperta e la bozza non inviata.")),

            new(NewChatButton,
                T("Start a new conversation", "Inizia una nuova conversazione"),
                T("Click New chat whenever you want a fresh conversation with clean context. Every conversation is saved in the list below and can be reopened.",
                    "Fai clic su Nuova chat quando vuoi una conversazione nuova, con un contesto pulito. Ogni conversazione resta salvata nell'elenco qui sotto e si può riaprire.")),

            new(ModelHubNavItem,
                T("Model Hub is where models come from", "Model Hub è da dove arrivano i modelli"),
                T("PaRuX needs at least one model file. Model Hub finds them, tells you which ones your graphics card can actually run, and downloads them. You can have several and switch.",
                    "PaRuX ha bisogno di almeno un file di modello. Model Hub li trova, ti dice quali la tua scheda video può davvero far girare e li scarica. Puoi averne diversi e cambiarli.")),

            new(CreateNavItem,
                T("Create makes images, video and speech", "Crea genera immagini, video e voce"),
                T("The same idea as chat, for pictures, short video, voice and 3D - all generated on this PC. It needs its own models, which PaRuX will offer to install the first time.",
                    "La stessa idea della chat, per immagini, brevi video, voce e 3D, tutto generato su questo PC. Servono modelli dedicati, che PaRuX ti propone di installare la prima volta.")),

            new(ProjectsNavItem,
                T("Projects give the AI your material", "I Progetti danno all'IA il tuo materiale"),
                T("Point a Project at folders, documents or notes and PaRuX will answer from them, citing the file. Good for a codebase, a contract, or a year of research.",
                    "Collega un Progetto a cartelle, documenti o note e PaRuX risponderà partendo da lì, citando il file. Utile per un codice sorgente, un contratto o un anno di ricerche.")),

            new(StudioModeToggle,
                T("Advanced shows the rest of PaRuX", "Avanzata mostra il resto di PaRuX"),
                T("Simple keeps the sidebar short. Switch to Advanced and you get model routing, the runtime, the training lab, workflows, tools and observability. It changes what you can see, never how PaRuX answers - flip it any time.",
                    "Semplice tiene corta la barra laterale. Con Avanzata ottieni instradamento dei modelli, runtime, laboratorio di addestramento, workflow, strumenti e osservabilità. Cambia ciò che vedi, mai come risponde PaRuX: puoi passare da una all'altra quando vuoi.")),

            new(SettingsNavItem,
                T("Settings holds the connections", "Le Impostazioni contengono i collegamenti"),
                T("Connect your notes, mail, calendar and documents so PaRuX can answer from them, and set the optional cloud fallback for when local inference cannot run.",
                    "Collega note, posta, calendario e documenti perché PaRuX possa rispondere partendo da lì, e imposta il ripiego cloud facoltativo per quando l'IA locale non può funzionare.")),

            new(HelpNavItem,
                T("Help and guided tour replay", "Guida e visita guidata"),
                T("Access in-app guides, documentation topics, keyboard shortcuts, or replay this tour anytime from Help. You are done - ask your first question whenever you like.",
                    "Dalla Guida trovi le istruzioni, gli argomenti di aiuto, le scorciatoie da tastiera e puoi rivedere questa visita quando vuoi. Hai finito: fai la tua prima domanda quando vuoi."))
        };

        private void ShowCurrentTourStep()
        {
            if (_tourSteps == null || _tourIndex >= _tourSteps.Count)
            {
                EndGuidedTour();
                return;
            }

            TourStep step = _tourSteps[_tourIndex];

            // A step whose control is not on screen - the pane collapsed, an item hidden by Simple
            // mode - is skipped rather than shown pointing at nothing.
            if (step.Target == null || step.Target.Visibility != Visibility.Visible)
            {
                _tourIndex++;
                ShowCurrentTourStep();
                return;
            }

            EnsureTourTip();
            if (_tourTip == null) { EndGuidedTour(); return; }

            bool last = _tourIndex == _tourSteps.Count - 1;
            _tourTip.Target = step.Target;
            _tourTip.Title = step.Title;
            _tourTip.Subtitle = step.Body;
            _tourTip.ActionButtonContent = last ? T("Finish", "Fine") : T("Next", "Avanti");
            _tourTip.CloseButtonContent = last ? T("Close", "Chiudi") : T("Skip", "Salta");
            _tourTip.IsOpen = true;
        }

        private void EnsureTourTip()
        {
            if (_tourTip != null) return;
            if (RootGrid == null) return;

            _tourTip = new TeachingTip
            {
                IsLightDismissEnabled = false,
                PreferredPlacement = TeachingTipPlacementMode.RightTop
            };

            _tourTip.ActionButtonClick += (_, _) =>
            {
                _tourTip!.IsOpen = false;
                _tourIndex++;
                ShowCurrentTourStep();
            };
            // Skipping is a decision, not a postponement: someone who dismissed the tour should not
            // be shown it again on the next launch.
            _tourTip.CloseButtonClick += (_, _) => EndGuidedTour();

            RootGrid.Children.Add(_tourTip);
        }

        private void EndGuidedTour()
        {
            OverlayEscapeManager.Instance.Pop("GuidedTour");
            if (_tourTip != null)
            {
                _tourTip.IsOpen = false;
                RootGrid?.Children.Remove(_tourTip);
                _tourTip = null;
            }
            _tourSteps = null;
            _tourIndex = 0;

            if (GuidedTourTriggerPolicy.ShouldRecordCompletionOnDismiss(SettingsStore.Current.Data.GuidedTourCompleted)
                && !SettingsStore.Current.Data.GuidedTourCompleted)
            {
                SettingsStore.Current.Data.GuidedTourCompleted = true;
                SettingsStore.Current.Save();
            }
        }

        /// <summary>
        /// Renders generated Markdown (headings, tables, bold) instead of showing its raw markup in a dialog.
        /// </summary>
        private static StackPanel RenderMarkdownPanel(string markdown)
        {
            var panel = new StackPanel();
            PaRuX.Services.MarkdownRenderer.Render(markdown, panel);
            return panel;
        }

        /// <summary>
        /// Displays the in-app help and documentation dialog with topics from InAppHelpCatalog.
        /// Offers immediate replay of the guided tour and keyboard shortcuts sheet.
        /// </summary>
        internal async Task ShowInAppHelpDialogAsync(Control invoker)
        {
            if (Content?.XamlRoot is not { } root || invoker.XamlRoot != root) return;
            string overlayId = "InAppHelpDialog_" + Guid.NewGuid().ToString("N");
            OverlayEscapeManager.Instance.Push(new OverlayDescriptor(
                overlayId,
                OverlayKind.Dialog,
                isDismissibleOnEscape: true,
                triggeringControlAutomationId: AutomationProperties.GetAutomationId(invoker),
                accessibleLabel: "PaRuX In-App Help & Guided Tour"));

            bool showKeyboardShortcuts = false;
            try
            {
                string markdown = InAppHelpCatalog.ForLanguage(UiText.IsItalian).GenerateHelpSummaryMarkdown();
                var dialog = new ContentDialog
                {
                    Title = T("PaRuX Help & Guided Tour", "Guida e visita guidata di PaRuX"),
                    Content = new ScrollViewer
                    {
                        MaxHeight = 480,
                        Content = RenderMarkdownPanel(markdown)
                    },
                    PrimaryButtonText = T("Replay Guided Tour", "Rivedi la visita guidata"),
                    SecondaryButtonText = T("Keyboard Shortcuts", "Scorciatoie da tastiera"),
                    CloseButtonText = T("Close", "Chiudi"),
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = root
                };
                AutomationProperties.SetAutomationId(dialog, "MainWindow_InAppHelp_Dialog");

                ContentDialogResult result = await dialog.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    // Replay tour unconditionally
                    StartGuidedTour();
                }
                else if (result == ContentDialogResult.Secondary)
                {
                    showKeyboardShortcuts = true;
                }
                else if (Content?.XamlRoot == root && invoker.XamlRoot == root
                    && invoker.Visibility == Visibility.Visible && invoker.IsEnabled)
                {
                    // A plain dismissal should return to the exact control that opened Help.
                    // Do not steal focus from the shortcuts dialog or guided tour.
                    invoker.Focus(FocusState.Keyboard);
                }
            }
            finally
            {
                OverlayEscapeManager.Instance.Pop(overlayId);
            }

            // The first dialog has closed and no longer owns Escape. Apply
            // the normal shortcut-dialog gate, never a modal bypass.
            if (showKeyboardShortcuts && Content?.XamlRoot == root && invoker.XamlRoot == root
                && CanOpenKeyboardShortcuts())
                await ShowKeyboardShortcutsDialogAsync();
        }
    }
}
