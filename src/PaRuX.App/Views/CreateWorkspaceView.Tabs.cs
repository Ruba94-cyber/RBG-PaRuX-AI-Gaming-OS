using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>Create shows one mode at a time (Image, Video, Edit, 3D, Speech, Workflows, Gallery) instead of one very long page.</summary>
    public sealed partial class CreateWorkspaceView
    {
        private readonly Dictionary<string, UIElement> _modePanels = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SelectorBarItem> _modeItems = new(StringComparer.Ordinal);
        private SelectorBar? _modeBar;
        private string? _selectedMode;
        private bool? _imageSetupReady;
        private bool _imageSetupUnavailable;
        private static bool SetupLineItalian =>
            System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";

        private UIElement BuildModeTabs(IReadOnlyList<(string Name, UIElement Panel)> modes)
        {
            var root = new StackPanel { Spacing = 12 };
            _modeBar = new SelectorBar();
            AutomationProperties.SetAutomationId(_modeBar, "Create_Mode_Tabs");
            var host = new Grid();
            foreach ((string name, UIElement panel) in modes)
            {
                var item = new SelectorBarItem { Text = ModeLabel(name), Tag = name };
                AutomationProperties.SetAutomationId(item, "Create_Mode_" + name);
                _modeBar.Items.Add(item);
                _modeItems[name] = item;
                _modePanels[name] = panel;
                panel.Visibility = Visibility.Collapsed;
                host.Children.Add(panel);
            }
            _modeBar.SelectionChanged += (_, _) => ShowSelectedMode();
            root.Children.Add(_modeBar);
            root.Children.Add(host);
            SelectMode(modes[0].Name);
            return root;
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
            }
            foreach (KeyValuePair<string, UIElement> pair in _modePanels)
                pair.Value.Visibility = pair.Key == selected ? Visibility.Visible : Visibility.Collapsed;
            _selectedMode = selected;
            // The setup line describes image generation only; follow the tab unless a job/validation message owns the line.
            if (!_operations.IsBusy && !_operationMessageSticky && CreateSetupStatusLine.MayReplace(_status.Text))
                _status.Text = CreateSetupStatusLine.ForMode(selected, _imageSetupReady, SetupLineItalian, _imageSetupUnavailable);
        }
    }
}
