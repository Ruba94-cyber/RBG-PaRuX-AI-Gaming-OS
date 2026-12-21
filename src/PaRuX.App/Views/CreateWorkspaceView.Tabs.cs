using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>Create shows one mode at a time (Image, Video, Edit, 3D, Speech, Workflows, Gallery) instead of one very long page.</summary>
    public sealed partial class CreateWorkspaceView
    {
        private readonly Dictionary<string, UIElement> _modePanels = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SelectorBarItem> _modeItems = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (Control Target, string Label)> _modeInputTargets = new(StringComparer.Ordinal);
        private readonly Button _focusModeInput = new() { Visibility = Visibility.Collapsed, MinHeight = 44 };
        private SelectorBar? _modeBar;
        private string? _selectedMode;
        private bool? _imageSetupReady;
        private bool _imageSetupUnavailable;
        private static bool SetupLineItalian =>
            System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";

        private UIElement BuildModeTabs(IReadOnlyList<(string Name, UIElement Panel, Control Target, string FocusLabel)> modes)
        {
            var root = new StackPanel { Spacing = 12 };
            _modeBar = new SelectorBar();
            AutomationProperties.SetAutomationId(_modeBar, "Create_Mode_Tabs");
            AutomationProperties.SetAutomationId(_focusModeInput, "Create_Focus_Mode_Input_Button");
            _focusModeInput.Click += (_, _) => FocusActiveModeInput();
            var host = new Grid();
            foreach ((string name, UIElement panel, Control target, string focusLabel) in modes)
            {
                var item = new SelectorBarItem { Text = ModeLabel(name), Tag = name };
                AutomationProperties.SetAutomationId(item, "Create_Mode_" + name);
                _modeBar.Items.Add(item);
                _modeItems[name] = item;
                _modePanels[name] = panel;
                _modeInputTargets[name] = (target, focusLabel);
                panel.Visibility = Visibility.Collapsed;
                host.Children.Add(panel);
            }
            _modeBar.SelectionChanged += (_, _) => ShowSelectedMode();
            root.Children.Add(_modeBar);
            root.Children.Add(_focusModeInput);
            root.Children.Add(host);
            SelectMode(modes[0].Name);
            return root;
        }

        private void FocusActiveModeInput()
        {
            // An explicit keyboard/button action, never a consequence of merely changing tabs.
            if (_selectedMode is not { } mode || !IsLoaded || XamlRoot is not { } root
                || (_modeBar?.SelectedItem?.Tag as string) != mode
                || !_modePanels.TryGetValue(mode, out UIElement? panel)
                || !_modeInputTargets.TryGetValue(mode, out var input)
                || !input.Target.IsLoaded || !input.Target.IsEnabled
                || !ReferenceEquals(root, input.Target.XamlRoot)) return;

            bool reachedOwningPanel = false;
            bool reachedThisView = false;
            for (DependencyObject? node = input.Target; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is UIElement { Visibility: not Visibility.Visible }) return;
                if (ReferenceEquals(node, panel)) reachedOwningPanel = true;
                if (ReferenceEquals(node, this))
                {
                    if (!reachedOwningPanel) return;
                    reachedThisView = true;
                }
            }
            if (reachedThisView) input.Target.Focus(FocusState.Programmatic);
        }

        /// <summary>Visible tab label; the English name stays the key and the AutomationId so tests and persisted choices are language-independent.</summary>
        private static string ModeLabel(string name) => !SetupLineItalian ? name : name switch
        {
            "Image" => "Immagine",
            "Video" => "Video",
            "Music" => "Musica",
            "Edit" => "Modifica",
            "Speech" => "Voce",
            "Workflows" => "Workflow",
            "Gallery" => "Galleria",
            _ => name
        };

        /// <summary>Opens the Image tab (used by the "Create an image" quick action).</summary>
        public void ShowImageMode() => SelectMode("Image");

        /// <summary>Opens the Music tab (used by Model Hub audio handoff).</summary>
        public void ShowMusicMode() => SelectMode("Music");

        private void SelectMode(string name)
        {
            if (_modeBar != null && _modeItems.TryGetValue(name, out SelectorBarItem? item)) _modeBar.SelectedItem = item;
            ShowSelectedMode();
        }

        private void ShowSelectedMode()
        {
            string? selected = (_modeBar?.SelectedItem as SelectorBarItem)?.Tag as string;
            if (_selectedMode == "Video" && selected != "Video")
            {
                // Leaving retires unfinished pickers and required-image preparation.
                // Entering does not consume an explicit gallery handoff into Video.
                ++_videoStartPickerRequest;
                ++_videoInputVisit;
                MarkUnfinishedVideoReviewRetired();
                ClearInterruptedVideoReview();
            }
            if (_selectedMode == "Gallery" && selected != "Gallery") ++_galleryVideoStartVisit;
            if (_selectedMode == "Workflows" && selected != "Workflows") RetireLoraSearch();
            if (_selectedMode == "Edit" && selected != "Edit")
            {
                ++_editVisit;
                FinishInpaintStroke();
                RetireInpaintComparison();
            }
            if (_selectedMode == "Speech" && selected != "Speech")
            {
                ++_sttVisit;
                ClearSpeechTimeline();
            }
            foreach (KeyValuePair<string, UIElement> pair in _modePanels)
                pair.Value.Visibility = pair.Key == selected ? Visibility.Visible : Visibility.Collapsed;
            if (_selectedMode != selected)
            {
                ++_createModeVisit;
                if (_selectedMode == "Image") RetireImageDraft();
            }
            _selectedMode = selected;
            RefreshInpaintStampControls();
            if (selected is not null && _modeInputTargets.TryGetValue(selected, out var input))
            {
                _focusModeInput.Content = input.Label;
                _focusModeInput.Visibility = Visibility.Visible;
            }
            else
            {
                _focusModeInput.Visibility = Visibility.Collapsed;
            }
            // The setup line describes image generation only; follow the tab unless a job/validation message owns the line.
            if (!_operations.IsBusy && !_operationMessageSticky && CreateSetupStatusLine.MayReplace(_status.Text))
                _status.Text = CreateSetupStatusLine.ForMode(selected, _imageSetupReady, SetupLineItalian, _imageSetupUnavailable);
        }
    }
}
