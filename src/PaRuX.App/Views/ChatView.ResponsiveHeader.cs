using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using PaRuX.Services;

namespace PaRuX.Views
{
    public sealed partial class ChatView
    {
        private const double ChatHeaderTitleMinimumWidth = 148;
        private bool _profileSelectorIsStacked = true;

        private void ChatHeaderGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // Use the viewport cap, not the child DesiredSize: while this selector is scrollable
            // its content can report a clipped/zero desired width during an initial measure pass.
            double inlineWidth = ChatHeaderTitleMinimumWidth
                + ProfileSelectorScrollViewer.MaxWidth
                + ChatHeaderGrid.ColumnSpacing;
            bool stackSelector = e.NewSize.Width < inlineWidth;
            if (_profileSelectorIsStacked == stackSelector) return;

            _profileSelectorIsStacked = stackSelector;
            Grid.SetRow(ChatHeaderTitlePanel, 0);
            Grid.SetColumn(ChatHeaderTitlePanel, 0);
            Grid.SetColumnSpan(ChatHeaderTitlePanel, stackSelector ? 2 : 1);

            Grid.SetRow(ProfileSelectorScrollViewer, stackSelector ? 1 : 0);
            Grid.SetColumn(ProfileSelectorScrollViewer, stackSelector ? 0 : 1);
            Grid.SetColumnSpan(ProfileSelectorScrollViewer, stackSelector ? 2 : 1);
            ProfileSelectorScrollViewer.HorizontalAlignment = HorizontalAlignment.Left;
        }

        private void OnChatViewSizeChanged(object sender, SizeChangedEventArgs e)
        {
            ApplyResponsiveLayout(e.NewSize.Width, e.NewSize.Height);
        }

        private const double ComposerToolsBelowWidth = 760;
        private bool _composerToolsBelow;

        /// <summary>
        /// In a narrow window the tool buttons (attach, voice, prompts, generation...) used to take most of the row and squeeze
        /// the message box into a four-line sliver. They now drop to their own row under the box, like mobile chat apps.
        /// </summary>
        private void ApplyComposerToolsPlacement(double width)
        {
            if (ComposerGrid == null || ComposerToolsScrollViewer == null || InputBox == null) return;
            bool below = width < ComposerToolsBelowWidth;
            if (below == _composerToolsBelow) return;
            _composerToolsBelow = below;
            if (below)
            {
                Grid.SetRow(InputBox, 0); Grid.SetColumn(InputBox, 0); Grid.SetColumnSpan(InputBox, 2);
                Grid.SetRow(ComposerToolsScrollViewer, 1); Grid.SetColumn(ComposerToolsScrollViewer, 0); Grid.SetColumnSpan(ComposerToolsScrollViewer, 3);
            }
            else
            {
                Grid.SetRow(InputBox, 0); Grid.SetColumn(InputBox, 1); Grid.SetColumnSpan(InputBox, 1);
                Grid.SetRow(ComposerToolsScrollViewer, 0); Grid.SetColumn(ComposerToolsScrollViewer, 0); Grid.SetColumnSpan(ComposerToolsScrollViewer, 1);
            }
        }

        private void ComposerGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // The real composer grid excludes shell chrome, gutters and border
            // padding. Clamp the scroll viewport to that width, not the toolbar
            // children's unconstrained desired width or the outer HWND size.
            if (ComposerToolsScrollViewer == null || !double.IsFinite(e.NewSize.Width) || e.NewSize.Width <= 0) return;
            ComposerToolsScrollViewer.MaxWidth = e.NewSize.Width;
            if (XamlRoot is not null) BringFocusedComposerToolIntoView(FocusManager.GetFocusedElement(XamlRoot));
        }

        private void ComposerToolsScrollViewer_GotFocus(object sender, RoutedEventArgs e) =>
            BringFocusedComposerToolIntoView(e.OriginalSource);

        private void BringFocusedComposerToolIntoView(object? focused)
        {
            if (focused is Button tool && ComposerTools?.Children.Contains(tool) == true)
                tool.StartBringIntoView();
        }

        internal void ApplyResponsiveLayout(double width, double height)
        {
            if (width <= 0 || height <= 0) return;
            // SizeChanged reports ChatView's content width after NavigationView has laid out its pane.
            var profile = WindowResponsivenessPolicy.EvaluateComposer(width, height);

            if (InputBox != null)
            {
                InputBox.MaxHeight = profile.MaxInputHeight;
            }

            ApplyComposerToolsPlacement(width);

            if (CodeFolderButton != null)
            {
                CodeFolderButton.MaxWidth = profile.CodeFolderButtonMaxWidth;
            }

            if (ModelSelector != null)
            {
                ModelSelector.MinWidth = profile.ModelSelectorMinWidth;
            }

            if (SkillSelector != null)
            {
                SkillSelector.MinWidth = profile.SkillSelectorMinWidth;
            }
        }
    }
}
