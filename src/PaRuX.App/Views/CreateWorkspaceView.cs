using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using Windows.Storage.Pickers;

namespace PaRuX.Views
{
    /// <summary>
    /// One first-class surface for PaRuX's existing local media engines. Image/video/edit reuse the
    /// cancellable MediaJobService pipeline; 3D and TTS reuse their clients (which already persist
    /// and catalog successful outputs as Artifacts); STT consumes a user audio file and therefore
    /// returns text without creating a new Artifact.
    /// </summary>
    public sealed partial class CreateWorkspaceView : UserControl
    {
        private static string T(string en, string it) => PaRuX.Services.UiText.Pick(en, it);
        private readonly DispatcherQueue _dispatcher;
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private readonly ProgressBar _progress = new ProgressBar { Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };
        private readonly TextBlock _lastOutput = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.72 };
        private readonly Button _cancelActiveJobButton = new Button { Content = T("Cancel active job", "Annulla il job in corso"), Visibility = Visibility.Collapsed };
        private readonly TextBlock _provenanceText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        private readonly Button _provenanceDetailsButton = new Button { Content = T("Details", "Dettagli") };
        private readonly StackPanel _provenanceDetailsPanel = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 4) };
        private readonly TextBlock _provenanceDetailsContent = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75, FontSize = 12 };
        // One job at a time: starting a second is refused, and the run buttons stay disabled while a job runs.
        private readonly CreateOperationGate _operations = new();
        private readonly List<Button> _runButtons = new();
        private readonly List<MediaSetupCard> _setupCards = new();

        private readonly TextBox _imagePrompt = new TextBox { PlaceholderText = T("Describe the image to create", "Descrivi l'immagine da creare"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 72 };
        private readonly NumberBox _imageWidth = DimensionBox(1024);
        private readonly NumberBox _imageHeight = DimensionBox(1024);
        private readonly TextBox _imageNegativePrompt = new TextBox
        {
            Header = T("What to avoid (optional)", "Cosa evitare (facoltativo)"),
            PlaceholderText = T("For example: blur, text, watermarks", "Per esempio: sfocatura, testo, filigrane"),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 60
        };
        private readonly TextBox _imageSeed = new TextBox
        {
            Header = T("Seed (optional)", "Seed (facoltativo)"),
            PlaceholderText = T("Random when blank", "Casuale se vuoto")
        };

        private readonly TextBox _videoPrompt = new TextBox { PlaceholderText = T("Describe the video to create", "Descrivi il video da creare"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 72 };
        private readonly NumberBox _videoWidth = DimensionBox(1280);
        private readonly NumberBox _videoHeight = DimensionBox(720);
        private readonly NumberBox _videoDuration = new NumberBox { Minimum = 1, Maximum = 60, Value = 5, SmallChange = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        private readonly NumberBox _videoFps = new NumberBox { Minimum = 1, Maximum = 60, Value = 24, SmallChange = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        private readonly NumberBox _videoSteps = new NumberBox { Minimum = 1, Maximum = 100, Value = 30, SmallChange = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        private readonly TextBox _videoSeed = new TextBox
        {
            Header = T("First clip seed (optional)", "Seed del primo clip (facoltativo)"),
            PlaceholderText = T("Random when blank", "Casuale se vuoto")
        };
        // Optional start image (image-to-video): becomes the first frame of clip one. Empty means text-to-video.
        private bool _videoTemplateRequiresStartImage;
        private readonly Button _videoUseTextOnly = new() { Visibility = Visibility.Collapsed };
        private string? _videoStartImagePath;
        private VideoStartImageUpload.ReviewedBytes? _reviewedPickedVideoStart;
        private ChatSession.PreparedChatVideoStart? _stagedChatVideoStart;
        private long _videoStartPickerRequest;
        private long _videoInputVisit;
        private long _videoStartImageRevision;
        private long _videoDraftRevision;
        private long _imageDraftRevision;
        private CancellationTokenSource? _imageEnhancement;
        private Func<bool>? _ownsImageEnhancement;

        private void RetireImageDraft()
        {
            Interlocked.Increment(ref _imageDraftRevision);
            CancelRetiredImageEnhancement();
        }

        private void CancelRetiredImageEnhancement()
        {
            if (_imageEnhancement is not { } preparing || _ownsImageEnhancement?.Invoke() == true) return;
            try { preparing.Cancel(); }
            catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) { }
        }

        private (int Width, int Height)? _videoStartImageHeader;
        private readonly TextBlock _videoStartLabel = new TextBlock { Text = T("No start image: text-to-video", "Nessuna immagine iniziale: da testo a video"), FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _videoStartCheck = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };

        private readonly TextBox _editPrompt = new TextBox { PlaceholderText = T("Describe the edit", "Descrivi la modifica"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64 };
        private readonly TextBlock _editSourceLabel = new TextBlock { Text = T("No source image selected", "Nessuna immagine di origine selezionata"), TextWrapping = TextWrapping.Wrap, Opacity = 0.7 };
        private readonly ComboBox _editMode = new ComboBox { MinWidth = 220 };
        private long _reviewedEditDraftRevision;
        private readonly TextBlock _editModeDescription = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
        private readonly StackPanel _variationStrengthPanel = new StackPanel { Spacing = 3, Visibility = Visibility.Collapsed };
        private readonly Button _editRunButton = new Button { Content = T("Edit image", "Modifica l'immagine") };
        private readonly NumberBox _editStrength = new NumberBox { Minimum = 0.05, Maximum = 1, Value = 0.6, SmallChange = 0.05, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        private string? _editSourcePath;

        private readonly ComboBox _threedMode = new ComboBox { MinWidth = 220 };
        private readonly TextBlock _threedModeDescription = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
        private readonly StackPanel _threedImagePanel = new StackPanel { Spacing = 8 };
        private readonly StackPanel _threedTextPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        private readonly TextBox _threedPrompt = new TextBox { PlaceholderText = T("Describe the 3D object to create", "Descrivi l'oggetto 3D da creare"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 72 };
        private readonly Button _threedRunButton = new Button { Content = T("Generate 3D model", "Genera il modello 3D") };
        private readonly TextBlock _threedSourceLabel = new TextBlock { Text = T("No source image selected", "Nessuna immagine di origine selezionata"), TextWrapping = TextWrapping.Wrap, Opacity = 0.7 };
        private readonly TextBlock _threedExportSourceLabel = new TextBlock { Text = T("No GLB model ready to export yet.", "Nessun modello GLB pronto per l'esportazione."), TextWrapping = TextWrapping.Wrap, Opacity = 0.7 };
        private readonly Button _threedExportObjButton = new Button { Content = T("Export OBJ", "Esporta OBJ"), IsEnabled = false };
        private readonly Button _threedExportStlButton = new Button { Content = T("Export STL", "Esporta STL"), IsEnabled = false };
        private readonly Button _threedExportUsdzButton = new Button { Content = T("Export USDZ", "Esporta USDZ"), IsEnabled = false };
        private string? _threedSourcePath;
        private string? _threedLastGlbPath;

        private readonly TextBox _ttsText = new TextBox { PlaceholderText = T("Text to synthesize locally", "Testo da sintetizzare in locale"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 72 };
        private readonly ComboBox _ttsVoicePreset = new() { Header = T("Local voice", "Voce locale") };
        private readonly TextBox _ttsVoice = new()
        {
            Header = T("Custom voice ID", "ID voce personalizzata"),
            PlaceholderText = T("For example, if_sara", "Ad esempio, if_sara"),
            Visibility = Visibility.Collapsed
        };
        private readonly TextBlock _ttsStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };

        private readonly TextBlock _sttSourceLabel = new TextBlock { Text = T("No audio file selected", "Nessun file audio selezionato"), TextWrapping = TextWrapping.Wrap, Opacity = 0.7 };
        private readonly Button _saveTranscript = new()
        {
            Content = T("Save transcript as text…", "Salva la trascrizione come testo…"),
            IsEnabled = false
        };
        private long _sttExportRequest;
        private readonly TextBox _transcription = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90, PlaceholderText = T("Transcription appears here", "La trascrizione appare qui") };
        private string? _sttSourcePath;
        private LocalTranscriptionUpload.ReviewedOutput? _sttReviewedOutput;
        private long _createModeVisit;
        private long _sttVisit;
        private long _sttPickerRequest;
        private long _sttSelection;

        private readonly CreateMediaModelRefresh _modelRefresh;
        private bool _createLoaded;

        public CreateWorkspaceView()
        {
            _dispatcher = DispatcherQueue.GetForCurrentThread();
            _modelRefresh = new(MediaCheckpointsClient.Current.GetLaneAsync,
                MediaCheckpointsClient.Current.GetCheckpointsAsync, ApplyModelInventory);
            foreach (MediaModelRow row in ModelRows()) row.AttachWorkspaceRefresh(_modelRefresh);
            RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => OnCreateWorkspaceVisibilityChanged());
            Content = BuildUi();
            _runButtons.Add(_editRunButton);
            Loaded += (_, _) =>
            {
                GamingManager.Current.StateChanged += OnCreateGamingStateChanged;
                ChatSession.Current.ConversationChanged += OnChatVideoStartOwnerChanged;
                _createLoaded = true;
                RefreshInpaintStampControls();
                ObserveModelInventory();
            };
            Unloaded += (_, _) =>
            {
                _createLoaded = false;
                RetireImageDraft();
                RetireInpaintStampControls();
                Interlocked.Increment(ref _musicReviewVisit);
                RetireLoraSearch();
                ++_videoStartPickerRequest;
                ++_videoInputVisit;
                MarkUnfinishedVideoReviewRetired();
                ClearInterruptedVideoReview();
                ++_sttVisit;
                ClearSpeechTimeline();
                ++_editVisit;
                FinishInpaintStroke();
                RetireInpaintComparison();
                ObserveModelInventory();
                GamingManager.Current.StateChanged -= OnCreateGamingStateChanged;
                ChatSession.Current.ConversationChanged -= OnChatVideoStartOwnerChanged;
                ReleaseInlineAudioPreview();
                ReleaseInlineVideoPreview();
                _operations.CancelActive();
                foreach (MediaSetupCard card in _setupCards) card.StopPolling();
            };
        }

        public void OnShown()
        {
            _imageSetupReady = null;
            _imageSetupUnavailable = false;
            _status.Text = CreateSetupStatusLine.ForMode(_selectedMode, _imageSetupReady, SetupLineItalian);
            SetProvenance(null);
            UpdateCancelJobVisibility();
            PaRuX.Services.MediaPrewarmClient.Request("create-opened");
            ObserveModelInventory();
            foreach (MediaSetupCard card in _setupCards) card.StartPolling();
        }

        private void OnCreateWorkspaceVisibilityChanged()
        {
            // MainWindow collapses the cached workspace without unloading it.
            // Retire pending work without clearing an already selected reference.
            if (Visibility == Visibility.Visible) RetireStaleChatVideoStart(_stagedChatVideoStart);
            if (Visibility != Visibility.Visible)
            {
                RetireImageDraft();
                Interlocked.Increment(ref _musicReviewVisit);
                RetireLoraSearch();
                ++_videoStartPickerRequest;
                ++_videoInputVisit;
                MarkUnfinishedVideoReviewRetired();
                ClearInterruptedVideoReview();
                ++_sttVisit;
                ClearSpeechTimeline();
                ++_editVisit;
                FinishInpaintStroke();
                RetireInpaintComparison();
                ReleaseInlineAudioPreview();
                ReleaseInlineVideoPreview();
            }
            RefreshInpaintStampControls();
            ObserveModelInventory();
        }

        private void ObserveModelInventory() => _modelRefresh.Observe(_createLoaded && Visibility == Visibility.Visible);

        private IEnumerable<MediaModelRow> ModelRows()
        {
            yield return _imageModelRow;
            yield return _videoModelRow;
            yield return _editModelRow;
        }

        private void ApplyModelInventory()
        {
            CancelRetiredImageEnhancement();
            foreach (MediaModelRow row in ModelRows()) row.ApplyWorkspaceInventory();
            if (_preparedVideoCanvas is not null) RenderVideoStartImageAspect();
            else _updatePickedVideoCanvasActions?.Invoke();
        }

        private UIElement BuildUi()
        {
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var body = new StackPanel
            {
                Spacing = 16,
                Margin = new Thickness(24),
                MaxWidth = 1080,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            scroll.Content = body;

            body.Children.Add(new TextBlock { Text = T("Create", "Crea"), FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            body.Children.Add(new TextBlock
            {
                Text = T("Create images, videos, music, speech and more with local AI. Each tool has its own tab; finished results stay in your gallery.", "Crea immagini, video, musica, voce e altro con l'IA locale. Ogni strumento ha la sua scheda; i risultati finiti restano nella tua galleria."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.78
            });

            body.Children.Add(GuidanceUi.Intro(WorkspaceGuideIds.Create));
            var statusBlock = new StackPanel { Spacing = 8 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_cancelActiveJobButton, "Create_Cancel_Active_Job_Button");
            _cancelActiveJobButton.Click += (_, _) => CancelActive();
            statusBlock.Children.Add(_cancelActiveJobButton);
            statusBlock.Children.Add(_progress);
            statusBlock.Children.Add(_status);
            statusBlock.Children.Add(new ModelTuningStatusControl(ModelTuningStatusControl.Mode.Line, "media"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_status, "Create_Operation_Status_Text");
            statusBlock.Children.Add(_lastOutput);
            // Nothing to say yet must take no room. The status line stays in the automation tree (screen readers and UI
            // tests look it up), so it is folded to nothing instead of collapsed; -8 takes back the stack spacing.
            WhenTextChanges(_status, empty =>
            {
                _status.MaxHeight = empty ? 0 : double.PositiveInfinity;
                _status.Margin = new Thickness(0, 0, 0, empty ? -statusBlock.Spacing : 0);
            });
            WhenTextChanges(_lastOutput, empty => _lastOutput.Visibility = empty ? Visibility.Collapsed : Visibility.Visible);
            statusBlock.Children.Add(BuildResultStrip());

            var provenanceRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_provenanceText, MediaProvenanceFormatter.ProvenanceTextAutomationId);
            // Before anything has been created there is no "older result" to be missing provenance for, so say what is true.
            string noResultYet = T("Nothing created yet. Details about how a result was made appear here.", "Ancora nulla di creato. Qui compaiono i dettagli su come è stato fatto un risultato.");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_provenanceText, noResultYet);
            _provenanceText.Text = noResultYet;
            provenanceRow.Children.Add(_provenanceText);

            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_provenanceDetailsButton, MediaProvenanceFormatter.ProvenanceDetailsButtonAutomationId);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_provenanceDetailsButton, T("Details", "Dettagli"));
            _provenanceDetailsButton.Click += (_, _) => ToggleProvenanceDetails();
            provenanceRow.Children.Add(_provenanceDetailsButton);
            statusBlock.Children.Add(provenanceRow);

            _provenanceDetailsPanel.Children.Add(_provenanceDetailsContent);
            statusBlock.Children.Add(_provenanceDetailsPanel);

            // One mode at a time: the long single page made every mode compete for attention. Results, status and setup stay above.
            var speech = new StackPanel { Spacing = 14 };
            speech.Children.Add(NewSetupCard("speech", "speech"));
            speech.Children.Add(Section("TEXT TO SPEECH", BuildTtsPanel()));
            speech.Children.Add(Section("SPEECH TO TEXT", BuildSttPanel()));
            var gallery = new MediaGalleryView();
            gallery.ItemReusedAsVideoStart += async (item, ownsCard) => await UseGalleryVideoStartAsync(item, ownsCard);
            gallery.ItemReusedAsEditSource += async (_, item) =>
            {
                if (item.FilePath is not { Length: > 0 } filePath) return;
                await UseHandedOffEditSourceAsync(filePath);
            };
            // Status, progress and results sit above the tabs so a tall mode panel (LoRA stack, inpaint editor) never scrolls them off screen.
            body.Children.Add(statusBlock);
            body.Children.Add(BuildModeTabs(new (string, UIElement, Control, string)[]
            {
                ("Image", Section("IMAGE", BuildImagePanel()), _imagePrompt, T("Go to image description", "Vai alla descrizione dell’immagine")),
                ("Video", Section("VIDEO", BuildVideoPanel()), _videoPrompt, T("Go to video description", "Vai alla descrizione del video")),
                ("Music", Section("MUSIC", BuildMusicPanel()), _musicPrompt, T("Go to music description", "Vai alla descrizione della musica")),
                ("Edit", Section("IMAGE EDIT", BuildEditPanel()), _editMode, T("Go to edit mode", "Vai alla modalità di modifica")),
                ("3D", Section("3D STUDIO", ThreedWithSetup()), _threedMode, T("Go to 3D mode", "Vai alla modalità 3D")),
                ("Speech", speech, _ttsText, T("Go to text to speak", "Vai al testo da leggere")),
                ("Workflows", Section("COMFYUI WORKFLOWS AND LORAS", BuildWorkflowLoraPanel()), _importWorkflow,
                    T("Go to workflow import", "Vai all’importazione del workflow")),
                ("Gallery", gallery, gallery.SearchInput, T("Go to gallery search", "Vai alla ricerca nella galleria"))
            }));
            return scroll;
        }

        private static void WhenTextChanges(TextBlock block, Action<bool> apply)
        {
            block.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => apply(string.IsNullOrEmpty(block.Text)));
            apply(string.IsNullOrEmpty(block.Text));
        }

        /// <summary>One-click example prompts, so a first-time user sees what to type. Clicking only fills the box.</summary>
        private static UIElement ExampleChips(TextBox target, string idPrefix, params string[] examples)
        {
            var row = new StackPanel { Spacing = 6 };
            row.Children.Add(new TextBlock { Text = T("Try an example, or just ask in Chat (\"create an image of…\", \"crea un'immagine di…\")", "Prova un esempio oppure chiedi direttamente in Chat (\"crea un'immagine di…\", \"create an image of…\")"), FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
            var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            int i = 0;
            foreach (string example in examples)
            {
                var chip = new Button { Content = example.Length > 44 ? example.Substring(0, 41) + "…" : example, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(chip, idPrefix + "_" + (++i));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chip, example);
                string text = example;
                chip.Click += (_, _) => { target.Text = text; target.Focus(FocusState.Programmatic); };
                chips.Children.Add(chip);
            }
            row.Children.Add(new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Auto, Content = chips });
            return row;
        }

        private void ApplyImageTemplate(WorkspaceTemplate template)
        {
            _imagePrompt.Text = template.Prompt.Pick();
            _imageWidth.Value = int.Parse(template.Field("width", "1024"));
            _imageHeight.Value = int.Parse(template.Field("height", "1024"));
            _imagePrompt.Focus(FocusState.Programmatic);
            _status.Text = T("Template filled in. Change the description if you like, then press Generate image.", "Modello compilato. Cambia la descrizione se vuoi, poi premi Genera l'immagine.");
        }

        private void ApplyVideoTemplate(WorkspaceTemplate template)
        {
            bool needsStartImage = template.Field("needsStartImage") == "true";
            SetVideoTemplateInput(needsStartImage);
            _videoPrompt.Text = template.Prompt.Pick();
            _videoWidth.Value = int.Parse(template.Field("width", "832"));
            _videoHeight.Value = int.Parse(template.Field("height", "480"));
            _videoDuration.Value = int.Parse(template.Field("seconds", "5"));
            _videoPrompt.Focus(FocusState.Programmatic);
            _status.Text = needsStartImage
                ? T("Template filled in. Choose a start image for this clip. The previous selection was cleared.",
                    "Modello compilato. Scegli un’immagine iniziale per questa clip. La selezione precedente è stata rimossa.")
                : T("Text-only template filled in. The previous start image was cleared.",
                    "Modello da testo compilato. L’immagine iniziale precedente è stata rimossa.");
        }

        private void SetVideoTemplateInput(bool needsStartImage)
        {
            // A picker or gallery handoff opened before this choice belongs to the old draft.
            ++_videoStartPickerRequest;
            _videoTemplateRequiresStartImage = needsStartImage;
            _videoUseTextOnly.Visibility = needsStartImage ? Visibility.Visible : Visibility.Collapsed;
            _ = SetVideoStartImageAsync(null); // The clear branch runs synchronously without opening a file.
        }

        private void UseVideoTextOnly()
        {
            if (!_videoTemplateRequiresStartImage) return;
            SetVideoTemplateInput(false);
            _status.Text = T("Using text only. Your prompt and video settings were kept.",
                "Verrà usato solo il testo. Il prompt e le impostazioni del video sono rimasti invariati.");
            _videoPrompt.Focus(FocusState.Programmatic);
        }

        /// <summary>One-click aspect-ratio presets that fill the width and height boxes.</summary>
        private static UIElement SizePresets(string idPrefix, NumberBox width, NumberBox height, params (string Key, string Label, int W, int H)[] presets)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row.Children.Add(new TextBlock { Text = T("Size", "Dimensione"), FontSize = 12, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center });
            foreach ((string key, string label, int w, int h) in presets)
            {
                var button = new Button { Content = label + " " + w + "×" + h, Padding = new Thickness(10, 3, 10, 3), FontSize = 12 };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, idPrefix + "_" + key);
                int pw = w, ph = h;
                button.Click += (_, _) => { width.Value = pw; height.Value = ph; };
                row.Children.Add(button);
            }
            return row;
        }

        private MediaSetupCard NewSetupCard(string type, string label)
        {
            var card = new MediaSetupCard(type, label, _dispatcher);
            if (type == "image")
                card.StatusChanged += status =>
                {
                    _imageSetupReady = status?.Ready;
                    _imageSetupUnavailable = status is null;
                    if (_operations.IsBusy || _operationMessageSticky || !CreateSetupStatusLine.MayReplace(_status.Text)) return;
                    _status.Text = CreateSetupStatusLine.ForMode(_selectedMode, _imageSetupReady, SetupLineItalian, _imageSetupUnavailable);
                };
            _setupCards.Add(card);
            return card;
        }

        private UIElement BuildImagePanel()
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(NewSetupCard("image", "image generation"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_imagePrompt, "Create_Image_Prompt_Box");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_imageWidth, "Create_Image_Width_Box");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_imageHeight, "Create_Image_Height_Box");
            panel.Children.Add(_imagePrompt);
            panel.Children.Add(ExampleChips(_imagePrompt, "Create_Image_Example",
                "A cozy cabin in a snowy forest at dusk, warm light in the windows",
                "Macro photo of a dew-covered spider web at sunrise",
                "Watercolor portrait of an old sailor with a pipe",
                "Isometric pixel-art city at night, neon signs"));
            panel.Children.Add(GuidanceUi.TemplateRow("Create_Image_Template", WorkspaceTemplateCatalog.For(TemplateWorkspaces.MediaImage), ApplyImageTemplate));
            panel.Children.Add(_enhanceImage);
            panel.Children.Add(_imageModelRow);
            var imageAdvanced = new StackPanel { Spacing = 8 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_imageNegativePrompt, "Create_Image_NegativePrompt");
            imageAdvanced.Children.Add(_imageNegativePrompt);
            imageAdvanced.Children.Add(new TextBlock
            {
                Text = T("Only compatible image models can use these exclusions. Leave blank for the model default.",
                    "Solo i modelli immagine compatibili possono usare queste esclusioni. Lascia vuoto per mantenere le impostazioni del modello."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.72
            });
            var dimensions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            dimensions.Children.Add(Labeled("Width", _imageWidth, ControlHelpIds.MediaWidth));
            dimensions.Children.Add(Labeled("Height", _imageHeight, ControlHelpIds.MediaHeight));
            imageAdvanced.Children.Add(dimensions);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_imageSeed, "Create_Image_Seed");
            imageAdvanced.Children.Add(_imageSeed);
            imageAdvanced.Children.Add(new TextBlock
            {
                Text = T("A fixed seed does not guarantee identical images.", "Un seed fisso non garantisce immagini identiche."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.72
            });
            imageAdvanced.Children.Add(BuildLoraStackPanel());
            _imagePrompt.TextChanged += (_, _) => RetireImageDraft();
            _imageNegativePrompt.TextChanged += (_, _) => RetireImageDraft();
            _imageSeed.TextChanged += (_, _) => RetireImageDraft();
            _imageWidth.ValueChanged += (_, _) => RetireImageDraft();
            _imageHeight.ValueChanged += (_, _) => RetireImageDraft();
            _enhanceImage.Checked += (_, _) => RetireImageDraft();
            _enhanceImage.Unchecked += (_, _) => RetireImageDraft();
            _enhanceImage.Indeterminate += (_, _) => RetireImageDraft();
            panel.Children.Add(SizePresets("Create_Image_Size", _imageWidth, _imageHeight,
                ("Square", T("Square", "Quadrato"), 1024, 1024), ("Portrait", T("Portrait", "Verticale"), 896, 1152),
                ("Landscape", T("Landscape", "Orizzontale"), 1344, 768), ("Phone", T("Phone", "Telefono"), 768, 1344)));
            panel.Children.Add(GuidanceUi.Advanced(imageAdvanced, "Create_Image_Advanced_Expander"));
            var run = new Button { Content = T("Generate image", "Genera l'immagine") };
            run.Click += async (_, _) => await GenerateMediaAsync("image");
            _runButtons.Add(run);
            panel.Children.Add(run);
            return panel;
        }

        // Model + content lane per generating tab. Edit follows its mode: instruction edits use the edit checkpoint, variations the image one.
        private readonly MediaModelRow _imageModelRow = new MediaModelRow("image", "Create_Image", autoRefresh: false);
        private readonly MediaModelRow _videoModelRow = new MediaModelRow("video", "Create_Video", autoRefresh: false);
        private readonly MediaModelRow _editModelRow = new MediaModelRow("edit", "Create_Edit", autoRefresh: false);
        private readonly CheckBox _enhanceImage = MediaPromptEnhancerUi.CreateToggle();
        private readonly CheckBox _enhanceVideo = MediaPromptEnhancerUi.CreateToggle("_Video");
        private IReadOnlyDictionary<string, string>? _pendingEnhancementDetails;

        /// <summary>Optional, default-off prompt enhancement with user review. Returns false when the user cancels.</summary>
        private async Task<bool> ApplyPromptEnhancementAsync(CheckBox toggle, MediaJobRequest request, string kind,
            CancellationToken ct = default, Func<bool>? stillCurrent = null, bool? reviewedEnhance = null)
        {
            if (stillCurrent?.Invoke() == false) return false;
            _pendingEnhancementDetails = null;
            if (!(reviewedEnhance ?? (toggle.IsChecked == true))) return true;
            _status.Text = T("Enhancing prompt with the local text model…", "Miglioramento del prompt con il modello di testo locale…");
            MediaPromptEnhancerUi.Outcome? outcome = await MediaPromptEnhancerUi.ReviewAsync(XamlRoot, kind, request.Prompt, ct, stillCurrent,
                closeOnCancellation: reviewedEnhance.HasValue);
            if (stillCurrent?.Invoke() == false) return false;
            if (outcome == null) { _status.Text = T("Generation cancelled.", "Generazione annullata."); return false; }
            request.Prompt = outcome.PromptToUse;
            request.PromptAlreadyReviewed = true; // the reviewed text runs verbatim; server skips its silent rewrite
            _pendingEnhancementDetails = outcome.Result.ToProvenanceDetails(outcome.UsedEnhanced);
            return true;
        }

        private UIElement BuildVideoPanel()
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(NewSetupCard("video", "video generation"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_videoPrompt, "Create_Video_Prompt_Box");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_videoWidth, "Create_Video_Width_Box");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_videoHeight, "Create_Video_Height_Box");
            panel.Children.Add(_videoPrompt);
            panel.Children.Add(ExampleChips(_videoPrompt, "Create_Video_Example",
                "Waves rolling onto a beach at sunset, cinematic, slow motion",
                "A paper boat drifting down a rain-soaked street",
                "Clouds racing over a mountain ridge, time-lapse"));
            panel.Children.Add(GuidanceUi.TemplateRow("Create_Video_Template", WorkspaceTemplateCatalog.For(TemplateWorkspaces.MediaVideo), ApplyVideoTemplate));
            panel.Children.Add(_enhanceVideo);
            panel.Children.Add(_videoModelRow);
            var row = new WrapRowPanel { ColumnSpacing = 8, RowSpacing = 8 };
            row.Children.Add(Labeled("Width", _videoWidth, ControlHelpIds.MediaWidth));
            row.Children.Add(Labeled("Height", _videoHeight, ControlHelpIds.MediaHeight));
            panel.Children.Add(SizePresets("Create_Video_Size", _videoWidth, _videoHeight,
                ("Fast480p", T("Fast 480p", "Veloce 480p"), 832, 480), ("HD720p", "HD 720p", 1280, 720), ("Vertical", T("Vertical", "Verticale"), 480, 832)));
            row.Children.Add(Labeled("Seconds", _videoDuration, ControlHelpIds.MediaSeconds));
            panel.Children.Add(row);
            // Smoothness and steps are technical: folded away, still one click and fully keyboard reachable.
            var videoAdvanced = new WrapRowPanel { ColumnSpacing = 8, RowSpacing = 8 };
            videoAdvanced.Children.Add(Labeled("FPS", _videoFps, ControlHelpIds.MediaFps));
            videoAdvanced.Children.Add(Labeled("Steps", _videoSteps, ControlHelpIds.MediaSteps));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_videoSeed, "Create_Video_Seed");
            videoAdvanced.Children.Add(_videoSeed);
            panel.Children.Add(GuidanceUi.Advanced(videoAdvanced, "Create_Video_Advanced_Expander"));
            var startRow = new WrapRowPanel { ColumnSpacing = 8, RowSpacing = 8 };
            var chooseStart = GuidanceUi.Help(VideoStartImageAction(T("Choose start image…", "Scegli l'immagine iniziale…")), ControlHelpIds.MediaStartImage);
            chooseStart.Click += async (_, _) =>
            {
                long picker = ++_videoStartPickerRequest;
                string? picked = await PickFileAsync(new[] { ".png", ".jpg", ".jpeg", ".webp" });
                if (picker == _videoStartPickerRequest && !string.IsNullOrEmpty(picked)
                    && _selectedMode == "Video" && _createLoaded && Visibility == Visibility.Visible
                    && !GamingManager.Current.IsActive)
                    await SetVideoStartImageAsync(picked);
            };
            var clearStart = VideoStartImageAction(T("Clear start image", "Cancella l'immagine iniziale"));
            clearStart.Click += async (_, _) =>
            {
                ++_videoStartPickerRequest;
                await SetVideoStartImageAsync(null);
            };
            startRow.Children.Add(chooseStart);
            startRow.Children.Add(clearStart);
            panel.Children.Add(startRow);
            _videoUseTextOnly.Content = T("Use text only instead", "Usa solo il testo");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_videoUseTextOnly, "Create_Video_UseTextOnly_Button");
            _videoUseTextOnly.Click += (_, _) => UseVideoTextOnly();
            panel.Children.Add(_videoUseTextOnly);
            panel.Children.Add(_videoStartLabel);
            panel.Children.Add(_videoStartCheck);
            panel.Children.Add(BuildPickedVideoCanvasActions());
            _videoWidth.ValueChanged += (_, _) => { ++_videoDraftRevision; ++_videoCanvasRevision; RenderVideoStartImageAspect(); };
            _videoHeight.ValueChanged += (_, _) => { ++_videoDraftRevision; ++_videoCanvasRevision; RenderVideoStartImageAspect(); };
            _videoDuration.ValueChanged += (_, _) => { ++_videoDraftRevision; };
            _videoFps.ValueChanged += (_, _) => { ++_videoDraftRevision; };
            _videoSteps.ValueChanged += (_, _) => { ++_videoDraftRevision; };
            _videoSeed.TextChanged += (_, _) => ++_videoDraftRevision;
            _videoPrompt.TextChanged += (_, _) => ++_videoDraftRevision;
            _enhanceVideo.Checked += (_, _) => ++_videoDraftRevision;
            _enhanceVideo.Unchecked += (_, _) => ++_videoDraftRevision;
            _enhanceVideo.Indeterminate += (_, _) => ++_videoDraftRevision;
            var run = new Button { Content = T("Generate video", "Genera il video") };
            run.Click += async (_, _) => await GenerateMediaAsync("video");
            _runButtons.Add(run);
            panel.Children.Add(run);
            panel.Children.Add(BuildInterruptedVideoReview());
            return panel;
        }

        private static Button VideoStartImageAction(string caption)
        {
            var action = new Button
            {
                Content = new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap }
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(action, caption);
            return action;
        }

        // A preview reads metadata once for each explicit selection. Core still validates
        // the uploaded bytes against the exact fitted graph before queue admission.
        private async Task SetVideoStartImageAsync(string? path)
        {
            long selection = ++_videoStartImageRevision;
            long visit = _videoInputVisit;
            bool requiresStartImage = _videoTemplateRequiresStartImage;
            bool OwnsPreview() => IsCurrentPickedVideoInput(visit, selection, requiresStartImage);
            _videoStartImagePath = path;
            _preparedVideoCanvas = null;
            _preparedVideoCanvasInventory = null;
            _pickedVideoSourceIsPng = false;
            _updatePickedVideoCanvasActions?.Invoke();
            _stagedGalleryVideoStart = null;
            _stagedChatVideoStart = null;
            _reviewedPickedVideoStart = null;
            _videoStartImageHeader = null;
            _videoStartCheck.Text = string.Empty;
            if (string.IsNullOrEmpty(path))
            {
                _videoStartLabel.Text = _videoTemplateRequiresStartImage
                    ? T("Start image required by this template", "Il modello richiede un’immagine iniziale")
                    : T("No start image: text-to-video", "Nessuna immagine iniziale: da testo a video");
                return;
            }

            _videoStartLabel.Text = Path.GetFileName(path);
            _videoStartCheck.Text = T("Reading image dimensions…", "Lettura delle dimensioni dell’immagine…");
            try
            {
                // Match the actual generation preflight, not every file format
                // the OS can decode. This advice does not validate any pixels.
                byte[] bytes = await VideoStartImageUpload.ReadPickedFileAsync(path, CancellationToken.None);
                if (!OwnsPreview()) return;
                var header = VideoStartImageHeader.Inspect(bytes);
                var reviewed = new VideoStartImageUpload.ReviewedBytes(bytes);
                if (!OwnsPreview()) return;
                _reviewedPickedVideoStart = reviewed;
                _pickedVideoSourceIsPng = header.Format == "png";
                _videoStartImageHeader = (header.Width, header.Height);
                RenderVideoStartImageAspect();
            }
            catch (Exception)
            {
                if (OwnsPreview())
                    _videoStartCheck.Text = T("Choose a readable PNG, JPEG or WebP of at most 25 MiB, with both sides between 64 and 8192 pixels.",
                        "Scegli un PNG, JPEG o WebP leggibile di massimo 25 MiB, con entrambi i lati tra 64 e 8192 pixel.");
            }
        }

        private static string VideoStartReviewNeeded() => T(
            "The selected start image has not been reviewed. Choose it again before generating.",
            "L’immagine iniziale selezionata non è stata verificata. Selezionala di nuovo prima di generare.");

        private void MarkUnfinishedVideoReviewRetired()
        {
            if (_videoStartImagePath is not null && _reviewedPickedVideoStart is null && _stagedGalleryVideoStart is null)
                _videoStartCheck.Text = VideoStartReviewNeeded();
        }

        private void RenderVideoStartImageAspect()
        {
            _updatePickedVideoCanvasActions?.Invoke();
            if (_preparedVideoCanvas is { } fit)
            {
                _videoStartCheck.Text = OwnsPreparedVideoCanvas(fit)
                    ? T($"Temporary PNG with transparent margins: {fit.Width}×{fit.Height}. The video workflow still checks its actual output size.",
                        $"PNG temporaneo con margini trasparenti: {fit.Width}×{fit.Height}. Il flusso video controlla comunque le dimensioni effettive.")
                    : VideoCanvasReviewAgain();
                return;
            }
            if (_videoStartImageHeader is not { } image) return;
            int width = IntValue(_videoWidth, 1280);
            int height = IntValue(_videoHeight, 720);
            _videoStartCheck.Text = (VideoStartImageUpload.MatchesAspectRatio(image.Width, image.Height, width, height)
                ? T($"Start image {image.Width}×{image.Height} matches the requested {width}×{height} proportions.",
                    $"L’immagine iniziale {image.Width}×{image.Height} corrisponde alle proporzioni richieste per {width}×{height}.")
                : T($"Start image {image.Width}×{image.Height} does not match the requested {width}×{height} proportions.",
                    $"L’immagine iniziale {image.Width}×{image.Height} non corrisponde alle proporzioni richieste per {width}×{height}."))
                + " " + T("The selected video workflow checks its actual output size before generation.",
                    "Il flusso video selezionato verifica le dimensioni effettive prima della generazione.");
        }

        private UIElement BuildEditPanel()
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(NewSetupCard("edit", "image editing"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_editMode, "Create_EditMode_ComboBox");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_editMode, T("Edit mode", "Modalità di modifica"));
            var instructionEdit = new ComboBoxItem { Content = T("Instruction edit", "Modifica con istruzioni"), Tag = "edit" };
            var imageVariation = new ComboBoxItem { Content = T("Image variation", "Variazione dell'immagine"), Tag = "img2img" };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(instructionEdit, "Create_EditMode_InstructionEdit_Item");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(imageVariation, "Create_EditMode_ImageVariation_Item");
            var maskInpaint = new ComboBoxItem { Content = CreateInpaintPresenter.ModeLabel, Tag = CreateInpaintPresenter.ModeTag };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(maskInpaint, CreateInpaintPresenter.ModeItem);
            _editMode.Items.Add(instructionEdit);
            _editMode.Items.Add(imageVariation);
            _editMode.Items.Add(maskInpaint);
            _editMode.SelectionChanged += (_, _) =>
            {
                Interlocked.Increment(ref _reviewedEditDraftRevision);
                UpdateEditModeDescription();
            };
            _editPrompt.TextChanged += (_, _) => Interlocked.Increment(ref _reviewedEditDraftRevision);
            _editStrength.ValueChanged += (_, _) => Interlocked.Increment(ref _reviewedEditDraftRevision);
            _editMode.SelectedIndex = 0;
            panel.Children.Add(Labeled("Edit mode", _editMode));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_editModeDescription, "Create_EditMode_Description_Text");
            panel.Children.Add(_editModeDescription);
            var choose = new Button { Content = T("Choose source image…", "Scegli l'immagine di origine…") };
            choose.Click += async (_, _) => await ChooseEditSourceAsync();
            panel.Children.Add(choose);
            panel.Children.Add(_editSourceLabel);
            BuildInpaintControls(panel);
            panel.Children.Add(_editPrompt);
            panel.Children.Add(_editModelRow);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_variationStrengthPanel, "Create_EditVariationStrength_Panel");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_editStrength, "Create_EditVariationStrength_NumberBox");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_editStrength, T("Variation strength", "Intensità della variazione"));
            _variationStrengthPanel.Children.Add(new TextBlock { Text = T("Variation strength", "Intensità della variazione"), FontSize = 11, Opacity = 0.68 });
            _variationStrengthPanel.Children.Add(_editStrength);
            GuidanceUi.Help(_editStrength, ControlHelpIds.MediaStrength);
            panel.Children.Add(_variationStrengthPanel);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_editRunButton, "Create_Edit_Run_Button");
            _editRunButton.Click += async (_, _) => await GenerateMediaAsync(SelectedEditType());
            panel.Children.Add(_editRunButton);
            panel.Children.Add(new TextBlock { Text = T("Or cut the subject out and keep a transparent background:", "Oppure ritaglia il soggetto e mantieni lo sfondo trasparente:"), Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(BuildCutoutControls());
            UpdateEditModeDescription();
            return panel;
        }

        private string SelectedEditType() => (_editMode.SelectedItem as ComboBoxItem)?.Tag as string switch
        {
            "img2img" => "img2img",
            CreateInpaintPresenter.ModeTag => CreateInpaintPresenter.ModeTag,
            _ => "edit"
        };

        private void UpdateEditModeDescription()
        {
            bool variation = SelectedEditType() == "img2img";
            bool inpaint = SelectedEditType() == CreateInpaintPresenter.ModeTag;
            _ = _editModelRow.SetTypeAsync(variation ? "image" : "edit");
            _variationStrengthPanel.Visibility = variation ? Visibility.Visible : Visibility.Collapsed;
            _editRunButton.Content = variation ? T("Create variation", "Crea la variazione") : inpaint ? T("Repaint masked area", "Ridipingi l'area mascherata") : T("Edit image", "Modifica l'immagine");
            _editModeDescription.Text = variation
                ? T("Create a variation of your source image. Strength controls how far the result can move from the original.", "Crea una variazione dell'immagine di origine. L'intensità controlla quanto il risultato può allontanarsi dall'originale.")
                : inpaint
                    ? CreateInpaintPresenter.ModeDescription
                    : T("Describe the changes you want. The source image guides the edit while your instructions shape the result.", "Descrivi le modifiche che vuoi. L'immagine di origine guida la modifica mentre le tue istruzioni danno forma al risultato.");
            ApplyInpaintModeVisibility();
        }

        private UIElement BuildThreedPanel()
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock
            {
                Text = T("Creates a textured depth relief from one image, not a closed object. Text → 3D first generates a local reference image. Use Printable Models for a closed STL.", "Crea un rilievo con texture da una sola immagine, non un oggetto chiuso. Testo → 3D genera prima un’immagine di riferimento locale. Per un STL chiuso usa Modelli stampabili."),
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.72
            });

            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_threedMode, "Create_Threed_Mode_ComboBox");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_threedMode, T("3D mode", "Modalità 3D"));
            var imageTo3d = new ComboBoxItem { Content = T("Image → 3D", "Immagine → 3D"), Tag = "image-to-3d" };
            var textTo3d = new ComboBoxItem { Content = T("Text → 3D", "Testo → 3D"), Tag = "text-to-3d" };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(imageTo3d, "Create_Threed_Mode_Image_Item");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(textTo3d, "Create_Threed_Mode_Text_Item");
            _threedMode.Items.Add(imageTo3d);
            _threedMode.Items.Add(textTo3d);
            _threedMode.SelectionChanged += (_, _) => UpdateThreedModeUi();
            _threedMode.SelectedIndex = 0;
            panel.Children.Add(Labeled(T("3D mode", "Modalità 3D"), _threedMode));

            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_threedModeDescription, "Create_Threed_Mode_Description_Text");
            panel.Children.Add(_threedModeDescription);

            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_threedImagePanel, "Create_Threed_Image_Panel");
            var choose = new Button { Content = T("Choose source image…", "Scegli l'immagine di origine…") };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(choose, "Create_Threed_ChooseSource_Button");
            choose.Click += async (_, _) =>
            {
                _threedSourcePath = await PickFileAsync(new[] { ".png", ".jpg", ".jpeg", ".webp" });
                _threedSourceLabel.Text = _threedSourcePath ?? T("No source image selected", "Nessuna immagine di origine selezionata");
            };
            _threedImagePanel.Children.Add(choose);
            _threedImagePanel.Children.Add(_threedSourceLabel);
            panel.Children.Add(_threedImagePanel);

            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_threedTextPanel, "Create_Threed_Text_Panel");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_threedPrompt, "Create_Threed_Prompt_Box");
            _threedTextPanel.Children.Add(_threedPrompt);
            panel.Children.Add(_threedTextPanel);

            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_threedRunButton, "Create_Threed_Run_Button");
            _threedRunButton.Click += async (_, _) => await GenerateThreedAsync();
            _runButtons.Add(_threedRunButton);
            panel.Children.Add(_threedRunButton);

            var exportPanel = new StackPanel { Spacing = 6, Margin = new Thickness(0, 8, 0, 0) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(exportPanel, "Create_Threed_Export_Panel");
            exportPanel.Children.Add(new TextBlock
            {
                Text = T("Local 3D export (OBJ / STL / USDZ)", "Esportazione 3D locale (OBJ / STL / USDZ)"),
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Opacity = 0.8
            });
            var chooseGlb = new Button { Content = T("Choose GLB from generated/3d…", "Scegli un GLB da generated/3d…") };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(chooseGlb, "Create_Threed_ChooseGlb_Button");
            chooseGlb.Click += async (_, _) =>
            {
                string? picked = await PickFileAsync(new[] { ".glb" });
                if (!string.IsNullOrWhiteSpace(picked)) SetThreedExportSource(picked);
            };
            exportPanel.Children.Add(chooseGlb);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_threedExportSourceLabel, "Create_Threed_ExportSource_Text");
            exportPanel.Children.Add(_threedExportSourceLabel);

            var exportButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_threedExportObjButton, "Create_Threed_Export_Obj_Button");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_threedExportStlButton, "Create_Threed_Export_Stl_Button");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_threedExportUsdzButton, "Create_Threed_Export_Usdz_Button");
            _threedExportObjButton.Click += async (_, _) => await ExportThreedAsync("obj");
            _threedExportStlButton.Click += async (_, _) => await ExportThreedAsync("stl");
            _threedExportUsdzButton.Click += async (_, _) => await ExportThreedAsync("usdz");
            exportButtons.Children.Add(_threedExportObjButton);
            exportButtons.Children.Add(_threedExportStlButton);
            exportButtons.Children.Add(_threedExportUsdzButton);
            exportPanel.Children.Add(exportButtons);
            panel.Children.Add(exportPanel);

            UpdateThreedModeUi();
            return panel;
        }

        private string SelectedThreedMode() =>
            (_threedMode.SelectedItem as ComboBoxItem)?.Tag as string == "text-to-3d" ? "text-to-3d" : "image-to-3d";

        private void SelectThreedMode(string tag)
        {
            foreach (object item in _threedMode.Items)
            {
                if (item is ComboBoxItem cbi && string.Equals(cbi.Tag as string, tag, StringComparison.Ordinal))
                {
                    _threedMode.SelectedItem = cbi;
                    break;
                }
            }
            UpdateThreedModeUi();
        }

        private void UpdateThreedModeUi()
        {
            bool textMode = SelectedThreedMode() == "text-to-3d";
            _threedImagePanel.Visibility = textMode ? Visibility.Collapsed : Visibility.Visible;
            _threedTextPanel.Visibility = textMode ? Visibility.Visible : Visibility.Collapsed;
            _threedRunButton.Content = textMode
                ? T("Generate 3D from text", "Genera 3D da testo")
                : T("Generate 3D model", "Genera il modello 3D");
            _threedModeDescription.Text = textMode
                ? T("Stage 1 generates a local reference image from your prompt; Stage 2 turns it into a local GLB 3D model.", "La fase 1 genera un'immagine di riferimento locale dal prompt; la fase 2 la trasforma in un modello 3D GLB locale.")
                : T("Turn an existing local image into a 3D GLB model using the managed local 3D engine.", "Trasforma un'immagine locale esistente in un modello 3D GLB usando il motore 3D locale gestito.");
        }

        private void SetThreedExportSource(string? glbPath)
        {
            _threedLastGlbPath = string.IsNullOrWhiteSpace(glbPath) ? null : glbPath;
            bool hasGlb = _threedLastGlbPath != null;
            _threedExportSourceLabel.Text = hasGlb
                ? T("Ready to export: ", "Pronto per l'esportazione: ") + _threedLastGlbPath
                : T("No GLB model ready to export yet.", "Nessun modello GLB pronto per l'esportazione.");
            UpdateThreedExportButtonsEnabled();
        }

        private void UpdateThreedExportButtonsEnabled()
        {
            bool enabled = !_operations.IsBusy && !string.IsNullOrWhiteSpace(_threedLastGlbPath);
            _threedExportObjButton.IsEnabled = enabled;
            _threedExportStlButton.IsEnabled = enabled;
            _threedExportUsdzButton.IsEnabled = enabled;
        }

        private UIElement BuildTtsPanel()
        {
            var panel = new StackPanel { Spacing = 8 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_ttsText, "Create_TTS_Text_Box");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_ttsVoice, "Create_TTS_Voice_Box");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_ttsVoicePreset, "Create_TTS_VoicePreset_ComboBox");
            AddVoice(LocalSpeechPreviewVoices.Automatic, T("Automatic from text", "Automatica dal testo"));
            AddVoice(LocalSpeechPreviewVoices.English, T("English", "Inglese"));
            AddVoice(LocalSpeechPreviewVoices.Italian, T("Italian", "Italiano"));
            AddVoice(LocalSpeechPreviewVoices.Spanish, T("Spanish", "Spagnolo"));
            AddVoice(LocalSpeechPreviewVoices.French, T("French", "Francese"));
            AddVoice(LocalSpeechPreviewVoices.Portuguese, T("Portuguese", "Portoghese"));
            AddVoice(LocalSpeechPreviewVoices.Custom, T("Custom voice ID", "ID voce personalizzata"));
            _ttsVoicePreset.SelectedIndex = 0;
            _ttsVoicePreset.SelectionChanged += (_, _) =>
                _ttsVoice.Visibility = SelectedTtsVoicePreset() == LocalSpeechPreviewVoices.Custom
                    ? Visibility.Visible : Visibility.Collapsed;

            panel.Children.Add(_ttsText);
            panel.Children.Add(_ttsVoicePreset);
            panel.Children.Add(_ttsVoice);
            var run = new Button { Content = T("Synthesize speech", "Sintetizza la voce") };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(run, "Create_TTS_Run_Button");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_ttsStatus, SpeechTimingPresenter.StatusTextAutomationId);
            run.Click += async (_, _) => await SynthesizeAsync();
            _runButtons.Add(run);
            panel.Children.Add(run);
            panel.Children.Add(_ttsStatus);
            panel.Children.Add(BuildSpeechTimelineReview());
            return panel;

            void AddVoice(string preset, string label) =>
                _ttsVoicePreset.Items.Add(new ComboBoxItem { Tag = preset, Content = label });
        }

        private string? SelectedTtsVoicePreset() => (_ttsVoicePreset.SelectedItem as ComboBoxItem)?.Tag as string;

        private UIElement BuildSttPanel()
        {
            var panel = new StackPanel { Spacing = 8 };
            var choose = new Button { Content = T("Choose audio file…", "Scegli il file audio…") };
            choose.Click += async (_, _) =>
            {
                await ChooseTranscriptionSourceAsync();
            };
            panel.Children.Add(choose);
            panel.Children.Add(_sttSourceLabel);
            var run = new Button { Content = T("Transcribe", "Trascrivi") };
            run.Click += async (_, _) => await TranscribeAsync();
            _runButtons.Add(run);
            panel.Children.Add(run);
            panel.Children.Add(_transcription);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_saveTranscript, "Create_STT_SaveTranscript_Button");
            _saveTranscript.Click += async (_, _) => await ExportTranscriptAsync();
            panel.Children.Add(_saveTranscript);
            return panel;
        }

        private static string GalleryStartChanged() => T("The Gallery image changed. Return to Gallery and choose it again before generating.",
            "L’immagine della Galleria è cambiata. Torna in Galleria e selezionala di nuovo prima di generare.");

        private bool IsCurrentPickedVideoInput(long visit, long selection, bool requiresStartImage) =>
            _createLoaded && Visibility == Visibility.Visible && _selectedMode == "Video" && !GamingManager.Current.IsActive
            && !LocalAiController.Current.IsGameActive()
            && _videoTemplateRequiresStartImage == requiresStartImage && _videoInputVisit == visit && _videoStartImageRevision == selection;

        private bool IsCurrentVideoDraft(CreateVideoDraft draft) =>
            IsCurrentPickedVideoInput(draft.Visit, draft.Selection, draft.RequiresStartImage)
            && draft.Owns(_videoInputVisit, _videoStartImageRevision, _videoDraftRevision,
                _modelRefresh.ReadVideoPreferenceRevision(), _videoTemplateRequiresStartImage);

        private async Task GenerateMediaAsync(string type)
        {
            if (type is ("image" or "img2img" or "edit") && _operations.IsBusy) return;
            CreateVideoJobReview? acceptedVideo = null;
            bool storedResult = false;
            long recoveryVisit = _videoInputVisit;
            CreateOperationTicket? ticket = null;
            Func<bool>? continueVideo = null;
            Func<bool>? continueInpaint = null;
            Func<bool>? continueImage = null;
            Func<bool>? continueReviewedEdit = null;
            Func<string?>? imageProjectAtLink = null;
            bool IsCurrent() => (continueInpaint ?? continueVideo ?? continueImage ?? continueReviewedEdit)?.Invoke() != false;
            try
            {
                var request = new MediaJobRequest { Type = type, Seed = -1 };
                string? selectedStartImage = type == "video" ? _videoStartImagePath : null;
                var galleryStart = type == "video" ? _stagedGalleryVideoStart : null;
                var chatStart = type == "video" ? _stagedChatVideoStart : null;
                var pickedReview = type == "video" ? _reviewedPickedVideoStart : null;
                var videoCanvas = type == "video" ? _preparedVideoCanvas : null;
                bool requiresVideoReference = type == "video" && _videoTemplateRequiresStartImage;
                bool hasPickedVideoReference = !string.IsNullOrEmpty(selectedStartImage);
                byte[]? reviewedVideoReference = null;
                if (type == "image")
                {
                    if (!CreateImageSeed.TryRead(_imageSeed.Text, out long imageSeed))
                    {
                        FinishOperation(null, T("Enter a whole-number image seed from 1 to 9223372036854775807, or leave it blank.",
                            "Inserisci un seed immagine intero da 1 a 9223372036854775807, oppure lascia il campo vuoto."));
                        return;
                    }
                    string prompt = RequireText(_imagePrompt.Text, T("An image prompt is required.", "Serve una descrizione dell'immagine."));
                    if (_modelRefresh.ReadImagePreference() is not { } imagePreference)
                    {
                        // Without a working engine there is no model to confirm, so "wait" would never end.
                        if (_imageSetupReady == false)
                        {
                            FinishOperation(null, T("Image generation is not ready on this PC. The setup card in the Image section says what is missing.",
                                "La generazione di immagini non è pronta su questo PC. La scheda di configurazione nella sezione Immagine indica cosa manca."));
                            return;
                        }
                        FinishOperation(null, T("The current image model and content preference are not verified. Wait for Create to finish checking them.",
                            "Il modello immagine e la preferenza contenuti correnti non sono verificati. Attendi che Crea finisca il controllo."));
                        return;
                    }
                    if (!MediaNegativePromptInput.TryNormalize(_imageNegativePrompt.Text, out string? avoid))
                    {
                        FinishOperation(null, T("Use valid text of at most 2000 characters and no unsupported control characters in What to avoid.",
                            "In Cosa evitare inserisci un testo valido di massimo 2000 caratteri, senza caratteri di controllo non supportati."));
                        return;
                    }
                    ApplyLoraStack(request);
                    long imageRevision = Interlocked.Read(ref _imageDraftRevision);
                    var draft = new CreateImageDraft(_createModeVisit, imageRevision, imagePreference,
                        prompt, avoid, IntValue(_imageWidth, 1024), IntValue(_imageHeight, 1024), imageSeed,
                        _enhanceImage.IsChecked == true, request.Loras);
                    bool OwnsImageDraft() => _createLoaded && Visibility == Visibility.Visible && _selectedMode == "Image"
                        && !GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive()
                        && draft.Owns(_createModeVisit, Interlocked.Read(ref _imageDraftRevision), _modelRefresh.ReadImagePreference());
                    if (!OwnsImageDraft()) return;
                    ticket = BeginOperation(draft.Enhance
                        ? T("Preparing image review…", "Preparazione del controllo immagine…")
                        : T("Generating image…", "Generazione dell'immagine…"));
                    if (ticket is null) return;
                    bool OwnsImage() => OwnsImageDraft() && _operations.Owns(ticket);
                    continueImage = OwnsImage;
                    var projectSession = ProjectWorkspaceSession.Current;
                    var originalProject = projectSession.CaptureArtifactProjectSelection();
                    // Artifact callbacks resume off the UI thread after local registration.
                    // Read only managed epochs and return the captured project, not the current one.
                    imageProjectAtLink = () => _operations.Owns(ticket)
                        && imageRevision == Interlocked.Read(ref _imageDraftRevision)
                        && imagePreference == _modelRefresh.ReadImagePreference()
                        && projectSession.IsCurrentArtifactProjectSelection(originalProject)
                        ? originalProject.ProjectId : null;
                    if (!OwnsImage()) throw new OperationCanceledException(ticket.Token);
                    draft.Apply(request);
                    bool ready;
                    using (var preparing = CancellationTokenSource.CreateLinkedTokenSource(ticket.Token))
                    {
                        _imageEnhancement = preparing;
                        _ownsImageEnhancement = OwnsImage;
                        try
                        {
                            ready = await ApplyPromptEnhancementAsync(_enhanceImage, request, "image", preparing.Token,
                                OwnsImage, reviewedEnhance: draft.Enhance);
                        }
                        finally
                        {
                            if (ReferenceEquals(_imageEnhancement, preparing))
                            {
                                _imageEnhancement = null;
                                _ownsImageEnhancement = null;
                            }
                        }
                    }
                    if (!OwnsImage()) throw new OperationCanceledException(ticket.Token);
                    if (!ready) { FinishOperation(ticket); return; }
                    _status.Text = T("Generating image…", "Generazione dell'immagine…");
                }
                else if (type == "video")
                {
                    if (_reviewingVideoCanvas) return;
                    if (requiresVideoReference && !hasPickedVideoReference)
                    {
                        FinishOperation(null, T("Choose a start image for this template, or explicitly use text only.",
                            "Scegli un’immagine iniziale per questo modello oppure scegli esplicitamente di usare solo il testo."));
                        return;
                    }
                    string prompt = RequireText(_videoPrompt.Text, T("A video prompt is required.", "Serve una descrizione del video."));
                    if (!double.IsFinite(_videoDuration.Value))
                    {
                        FinishOperation(null, T("Enter a video duration from 1 to 60 seconds.", "Inserisci una durata video da 1 a 60 secondi."));
                        return;
                    }
                    if (_modelRefresh.ReadVideoPreferenceRevision() is not long preferenceRevision)
                    {
                        FinishOperation(null, T("Wait for the local video model or content preference change to finish.",
                            "Attendi il completamento della modifica al modello video o alla preferenza sui contenuti."));
                        return;
                    }
                    if (!CreateVideoSeed.TryRead(_videoSeed.Text, out long videoSeed))
                    {
                        string maximum = VideoRenderBounds.MaximumFirstClipSeed.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        FinishOperation(null, T($"Enter a whole-number video seed from 1 to {maximum}, or leave it blank.",
                            $"Inserisci un seed video intero da 1 a {maximum}, oppure lascia il campo vuoto."));
                        return;
                    }
                    var draft = new CreateVideoDraft(_videoInputVisit, _videoStartImageRevision, _videoDraftRevision,
                        preferenceRevision, requiresVideoReference, prompt, IntValue(_videoWidth, 1280), IntValue(_videoHeight, 720),
                        Math.Clamp(_videoDuration.Value, 1, 60), IntValue(_videoFps, 24), IntValue(_videoSteps, 30), videoSeed);
                    bool OwnsCanvas() => ReferenceEquals(_preparedVideoCanvas, videoCanvas)
                        && (videoCanvas is null || OwnsPreparedVideoCanvas(videoCanvas));
                    if (!OwnsCanvas())
                    {
                        FinishOperation(null, VideoCanvasReviewAgain());
                        return;
                    }
                    bool OwnsVideo() => IsCurrentVideoDraft(draft) && OwnsCanvas()
                        && (chatStart is null || (ReferenceEquals(_stagedChatVideoStart, chatStart)
                            && ChatSession.Current.IsChatVideoStartVisitCurrent(chatStart)));
                    continueVideo = OwnsVideo;
                    if (!OwnsVideo()) return;
                    if (hasPickedVideoReference && galleryStart is null && pickedReview is null)
                    {
                        FinishOperation(null, VideoStartReviewNeeded());
                        return;
                    }
                    draft.Apply(request);
                    ticket = BeginOperation(hasPickedVideoReference
                        ? T("Checking the selected start image…", "Verifica dell’immagine iniziale selezionata…")
                        : T("Preparing video…", "Preparazione del video…"));
                    if (ticket is null) return;
                    if (hasPickedVideoReference)
                    {
                        try
                        {
                            ticket.Token.ThrowIfCancellationRequested();
                            if (!OwnsVideo()) throw new OperationCanceledException(ticket.Token);
                            if (galleryStart is not null && (galleryStart.Path != selectedStartImage
                                || MediaGalleryVideoStart.ObserveLocalPath(galleryStart.Item) != selectedStartImage))
                                throw new InvalidOperationException(GalleryStartChanged());
                            if (!OwnsVideo()) throw new OperationCanceledException(ticket.Token);
                            if (chatStart is not null && chatStart.Reviewed.Selection.Path != selectedStartImage)
                                throw new InvalidDataException("The saved Chat start image is no longer the selected input.");
                            reviewedVideoReference = chatStart is not null
                                ? await ChatSession.Current.ReadPreparedChatVideoStartAsync(chatStart, ticket.Token)
                                : await VideoStartImageUpload.ReadPickedFileAsync(selectedStartImage!, ticket.Token);
                            ticket.Token.ThrowIfCancellationRequested();
                            if (!OwnsVideo()) throw new OperationCanceledException(ticket.Token);
                            if (galleryStart is not null && !galleryStart.Matches(reviewedVideoReference))
                                throw new InvalidOperationException(GalleryStartChanged());
                            if (galleryStart is null && pickedReview?.Matches(reviewedVideoReference) != true)
                                throw new InvalidOperationException(T("The selected start image changed. Choose it again before generating.",
                                    "L’immagine iniziale selezionata è cambiata. Selezionala di nuovo prima di generare."));
                            if (videoCanvas is not null)
                                reviewedVideoReference = videoCanvas.ForUpload(reviewedVideoReference);
                            _ = VideoStartImageHeader.Inspect(reviewedVideoReference);
                        }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                        {
                            if (!OwnsVideo()) throw new OperationCanceledException(ticket.Token);
                            if (videoCanvas is not null) throw new InvalidOperationException(VideoCanvasReviewAgain());
                            if (chatStart is not null)
                                throw new InvalidOperationException(T("The saved Chat image is no longer verified. Review it again in the original chat.",
                                    "L’immagine salvata della chat non è più verificabile. Rivedila nella chat originale."));
                            throw new InvalidOperationException(T("Choose a readable PNG, JPEG or WebP of at most 25 MiB, with both sides between 64 and 8192 pixels.",
                                "Scegli un PNG, JPEG o WebP leggibile di massimo 25 MiB, con entrambi i lati tra 64 e 8192 pixel."));
                        }
                    }
                    if (!await ApplyPromptEnhancementAsync(_enhanceVideo, request, "video", ticket.Token, OwnsVideo))
                    {
                        if (!OwnsVideo()) throw new OperationCanceledException(ticket.Token);
                        FinishOperation(ticket);
                        return;
                    }
                    ticket.Token.ThrowIfCancellationRequested();
                    if (!OwnsVideo()) throw new OperationCanceledException(ticket.Token);
                }
                else if (type is "edit" or "img2img")
                {
                    long visit = _editVisit, revision = Interlocked.Read(ref _reviewedEditDraftRevision);
                    if (!OwnsEditVisit(visit) || SelectedEditType() != type) return;
                    string prompt = RequireText(_editPrompt.Text, T("Describe the image edit first.", "Descrivi prima la modifica dell'immagine."));
                    var reviewed = CreateReviewedEditInput.Capture(visit, revision, type, _inpaintReviewedSource,
                        _editSelection, _editSourcePath, prompt, _editStrength.Value);
                    if (reviewed is null)
                    {
                        FinishOperation(null, T("Choose and review a supported source image and valid edit settings before continuing.",
                            "Seleziona e controlla un’immagine supportata e impostazioni di modifica valide prima di continuare."));
                        return;
                    }
                    ticket = BeginOperation(T("Checking the reviewed edit source…", "Verifica dell’immagine selezionata per la modifica…"));
                    if (ticket is null) return;
                    bool OwnsEdit() => _operations.Owns(ticket) && OwnsEditVisit(visit)
                        && reviewed.Owns(_editVisit, Interlocked.Read(ref _reviewedEditDraftRevision),
                            SelectedEditType(), _inpaintReviewedSource, _editSelection, _editSourcePath);
                    continueReviewedEdit = OwnsEdit;

                    var projectSession = ProjectWorkspaceSession.Current;
                    var originalProject = projectSession.CaptureArtifactProjectSelection();
                    imageProjectAtLink = () => _operations.Owns(ticket)
                        && visit == Interlocked.Read(ref _editVisit) && revision == Interlocked.Read(ref _reviewedEditDraftRevision)
                        && reviewed.Source.Selection == Interlocked.Read(ref _editSelection)
                        && projectSession.IsCurrentArtifactProjectSelection(originalProject)
                        ? originalProject.ProjectId : null;

                    Stream OpenReviewedEditSource(string path)
                    {
                        try { return StoryNarrationWav.OpenOrdinaryWindowsStageRead(path); }
                        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
                        {
                            throw new InvalidDataException(T("Choose a readable ordinary image on a local fixed drive.",
                                "Scegli un’immagine leggibile e non reindirizzata su un disco fisso locale."), ex);
                        }
                    }
                    byte[] input = await reviewed.ReadReviewedAsync(OwnsEdit, OpenReviewedEditSource, ticket.Token);
                    if (!OwnsEdit()) throw new OperationCanceledException(ticket.Token);
                    reviewed.Apply(request, input);
                    _status.Text = T("Editing image…", "Modifica dell'immagine…");
                }
                else if (type == "inpaint")
                {
                    string source = _editSourcePath ?? throw new InvalidOperationException(T("Choose a source image first.", "Scegli prima un'immagine di origine."));
                    var snapshot = _inpaintReviewedSource;
                    if (snapshot is null || !OwnsInpaintSnapshot(snapshot, _editVisit))
                        throw new InvalidOperationException(T("Load and review the current source image before masking it.",
                            "Carica e controlla l’immagine di origine corrente prima di mascherarla."));
                    long visit = _editVisit;
                    continueInpaint = () => OwnsInpaintSnapshot(snapshot, visit);
                    ApplyInpaintRequest(request);
                    request.Prompt = RequireText(_editPrompt.Text, T("Describe what should appear in the painted area.", "Descrivi cosa deve comparire nell'area dipinta."));
                    ticket = BeginOperation(T("Verifying the masked source…", "Verifica dell’immagine mascherata…"));
                    if (ticket is null) return;
                    byte[] input = await VideoStartImageUpload.ReadPickedFileAsync(source, ticket.Token);
                    ticket.Token.ThrowIfCancellationRequested();
                    if (continueInpaint?.Invoke() != true) { FinishOperation(ticket); return; }
                    if (!InpaintSourceSnapshot.Matches(_inpaintReviewedSource!, input))
                        throw new InvalidOperationException(T("The image changed after masking. Choose it again and paint a new mask.",
                            "L’immagine è cambiata dopo la mascheratura. Sceglila di nuovo e ridisegna la maschera."));
                    _status.Text = T("Repainting masked area…", "Ridipintura dell'area mascherata…");
                    request.SourceImageBase64 = Convert.ToBase64String(input);
                }
                else throw new InvalidOperationException("Unknown media generation mode.");

                ticket ??= BeginOperation(type == "video" ? T("Generating video…", "Generazione del video…") : type == "image" ? T("Generating image…", "Generazione dell'immagine…") : type == "inpaint" ? T("Repainting masked area…", "Ridipintura dell'area mascherata…") : T("Editing image…", "Modifica dell'immagine…"));
                if (ticket == null) return;
                if (type == "video")
                {
                    if (continueVideo?.Invoke() != true) throw new OperationCanceledException(ticket.Token);
                    if (reviewedVideoReference is not null)
                        request.SourceImageBase64 = Convert.ToBase64String(reviewedVideoReference);
                    _status.Text = T("Generating video…", "Generazione del video…");
                }
                var jobClock = System.Diagnostics.Stopwatch.StartNew();
                var progress = new Progress<MediaJobStatus>(job =>
                {
                    if (!IsCurrent()) return;
                    _progress.Value = Math.Clamp(job.ProgressPercent, 0, 100);
                    _status.Text = LongJobProgressPresenter.Line(job.Stage, job.ProgressPercent, job.EtaSeconds, jobClock.Elapsed, PaRuX.Services.UiText.IsItalian);
                });
                var (asset, jobProvenance) = await RunWithCompanionConsentAsync(request, type, progress, ticket.Token,
                    continueInpaint ?? continueVideo ?? continueImage ?? continueReviewedEdit, type == "video" ? review => acceptedVideo = review : null,
                    chatStart is not null ? () => ChatSession.Current.OwnsChatVideoStart(chatStart) : null,
                    guardImageCreate: continueImage is not null || continueReviewedEdit is not null);
                // Once the original save starts its local outcome may be ambiguous.
                // Keep status review, but do not offer a second save for this same accepted job.
                acceptedVideo?.RetireResultSave();
                // An already accepted image remains the original Core job. A retired
                // draft cannot initiate another local copy or repaint a different canvas.
                Func<bool>? ownsReviewedImageSave = continueImage ?? continueReviewedEdit;
                if (ownsReviewedImageSave?.Invoke() == false) { FinishOperation(ticket); return; }
                string path = await SaveMediaAssetAsync(asset, type, ticket.Token, ownsReviewedImageSave, imageProjectAtLink);
                storedResult = true;
                if (!IsCurrent()) { FinishOperation(ticket); return; }
                _lastOutput.Text = T("Output: ", "Output: ") + path;
                ShowResult(path);
                _status.Text = T("Generation completed locally and registered in Artifact Workspace.", "Generazione completata in locale e registrata nell'area di lavoro degli artefatti.");
                if (continueInpaint is not null)
                {
                    await ShowInpaintResultAsync(path, continueInpaint);
                    if (!continueInpaint()) { FinishOperation(ticket); return; }
                }
                bool modelRecorded = type != "video" || jobProvenance?.VideoCheckpointsObserved == true;
                string modelName = modelRecorded && !string.IsNullOrWhiteSpace(jobProvenance?.ModelFileName) ? jobProvenance!.ModelFileName!
                    : T("Not recorded", "Non registrato");
                if (type == "video" && modelRecorded && jobProvenance?.SecondaryModelFileName is { Length: > 0 } second)
                    modelName += " + " + second;
                IReadOnlyDictionary<string, string>? details = _pendingEnhancementDetails;
                if (type is ("image" or "video") && asset.Seed > 0)
                {
                    var mediaDetails = details == null ? new Dictionary<string, string>() : new Dictionary<string, string>(details);
                    string seedLabel = type == "video"
                        ? T("First clip seed used", "Seed usato per il primo clip")
                        : T("Seed used", "Seed usato");
                    mediaDetails[seedLabel] = asset.Seed.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    details = mediaDetails;
                }
                SetProvenance(new MediaProvenanceRecord
                {
                    EngineFamily = "Local Media Engine",
                    Model = modelName,
                    IsLocal = true,
                    SelectionReason = modelRecorded ? jobProvenance?.ModelSelectionReason : null,
                    AdditionalDetails = details
                });
                _pendingEnhancementDetails = null;
                FinishOperation(ticket);
            }
            catch (LocalAiException ex) when (type == "image" && ex.Message == MediaNegativePromptInput.UnsupportedGraphMessage)
            {
                FinishOperation(ticket, !IsCurrent() ? null : T("This image model cannot use What to avoid. Choose a compatible model or leave the field blank.",
                    "Questo modello immagine non può usare Cosa evitare. Scegli un modello compatibile o lascia vuoto il campo."));
            }
            catch (InvalidDataException ex) when (continueReviewedEdit is not null && ex.Message == CreateReviewedEditInput.SourceChanged)
            {
                FinishOperation(ticket, !IsCurrent() ? null : T("The image changed after review. Choose it again; nothing was sent.",
                    "L’immagine è cambiata dopo il controllo. Sceglila di nuovo: non è stato inviato nulla."));
            }
            catch (MediaJobClient.CreateImageStopUnconfirmedException)
            {
                FinishOperation(ticket, !IsCurrent() ? null : T(
                    "Stopped waiting for the image. Cancellation is not yet confirmed.",
                    "Attesa dell’immagine interrotta. L’annullamento non è ancora confermato."));
            }
            catch (OperationCanceledException)
            {
                FinishOperation(ticket, continueInpaint?.Invoke() == false ? null
                    : (continueImage ?? continueReviewedEdit)?.Invoke() == false ? null
                    : continueVideo?.Invoke() == false
                        ? OwnsInterruptedVideoVisit(recoveryVisit) && acceptedVideo is null
                            ? T("The video draft changed. The previous attempt will not update this canvas.",
                                "La bozza video è cambiata. Il tentativo precedente non aggiornerà questa schermata.")
                            : null
                    : type == "video"
                        ? T("Stopped waiting for the video. Cancellation is not yet confirmed.", "Attesa del video interrotta. L’annullamento non è ancora confermato.")
                        : T("Generation cancelled.", "Generazione annullata."));
            }
            catch (MediaDependencyJobException ex) { FinishOperation(ticket, !IsCurrent() ? null : WorkspaceErrorExplainer.StatusLine(T("Generation failed: ", "Generazione non riuscita: "), ex.Message, PaRuX.Services.UiText.IsItalian)); }
            catch (Exception ex) { FinishOperation(ticket, !IsCurrent() ? null : WorkspaceErrorExplainer.StatusLine(T("Generation failed: ", "Generazione non riuscita: "), ex.Message, PaRuX.Services.UiText.IsItalian)); }
            finally
            {
                if (!storedResult && acceptedVideo is { } interrupted)
                    OfferInterruptedVideoReview(interrupted, recoveryVisit);
            }
        }

        private async Task<(MediaAsset Asset, MediaJobProvenance? Provenance)> RunWithCompanionConsentAsync(
            MediaJobRequest request,
            string jobType,
            IProgress<MediaJobStatus> progress,
            CancellationToken ct,
            Func<bool>? stillCurrent = null, Action<CreateVideoJobReview>? acceptedVideo = null,
            Func<bool>? exactVideoSource = null, bool guardImageCreate = false)
        {
            void CheckCurrent()
            {
                ct.ThrowIfCancellationRequested();
                if (stillCurrent?.Invoke() == false || exactVideoSource?.Invoke() == false)
                    throw new OperationCanceledException(ct);
            }

            try
            {
                if (guardImageCreate)
                {
                    CheckCurrent();
                    return await MediaJobClient.Current.RunWithReceiptAsync(request, progress, ct, verifyBeforeCreate: CheckCurrent);
                }
                CheckCurrent();
                return await MediaJobClient.Current.RunWithReceiptAsync(request, progress, ct, acceptedVideo,
                    acceptedVideo is null ? null : CheckCurrent);
            }
            catch (MediaDependencyJobException failure)
            {
                MediaDependencyError error = failure.ErrorDetail;
                string? companionType = MediaCompanionRemediationText.CompanionTypeForJob(jobType);
                if (companionType == null || error.UpdateRequired
                    || !string.Equals(error.Reason, "component_missing", StringComparison.Ordinal))
                    throw;

                CheckCurrent();
                MediaCompanionPlan plan;
                try
                {
                    plan = await MediaJobClient.Current.GetCompanionPlanAsync(companionType, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    throw new MediaDependencyJobException(error, "The companion plan could not be listed: " + ex.Message);
                }

                if (!MediaCompanionRemediationText.CanOfferFetch(error, plan, companionType))
                    throw new MediaDependencyJobException(error, MediaCompanionRemediationText.FormatPlan(plan));

                CheckCurrent();
                var content = new ScrollViewer
                {
                    MaxHeight = 440,
                    Content = new TextBlock
                    {
                        Text = MediaCompanionRemediationText.BuildConsentMessage(error, plan),
                        TextWrapping = TextWrapping.Wrap
                    }
                };
                var dialog = new ContentDialog
                {
                    Title = T("Missing media components", "Componenti multimediali mancanti"),
                    Content = content,
                    PrimaryButtonText = T("Fetch and retry once", "Scarica e riprova una volta"),
                    CloseButtonText = T("Not now", "Non ora"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = XamlRoot
                };
                using CancellationTokenRegistration closeOnCancel = ct.Register(() =>
                {
                    _ = DispatcherQueue.TryEnqueue(() =>
                    {
                        try { dialog.Hide(); }
                        catch { }
                    });
                });
                ContentDialogResult choice = await dialog.ShowAsync();
                CheckCurrent();
                if (choice != ContentDialogResult.Primary)
                    throw new MediaDependencyJobException(error, "No companion files were fetched because consent was not given.");

                MediaCompanionFetchResult fetched;
                try
                {
                    fetched = await MediaJobClient.Current.FetchCompanionsAsync(plan, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    throw new MediaDependencyJobException(error, "The companion fetch could not be completed: " + ex.Message);
                }

                if (!fetched.Ok)
                {
                    string failedStep = string.IsNullOrWhiteSpace(fetched.FailedStep) ? string.Empty : " Failed step: " + fetched.FailedStep + ".";
                    throw new MediaDependencyJobException(error, "Companion fetch failed: " + fetched.Message + failedStep);
                }

                if (!MediaCompanionRemediationText.ShouldRetryAfterFetch(fetched.Ok, retryAlreadyAttempted: false))
                    throw new MediaDependencyJobException(error, "The job was not retried because the companion fetch did not complete.");

                CheckCurrent();
                _progress.Value = 0;
                _status.Text = T("Companions installed. Retrying the media job once…", "Componenti installati. Nuovo tentativo del job multimediale una volta…");
                if (guardImageCreate)
                {
                    CheckCurrent();
                    return await MediaJobClient.Current.RunWithReceiptAsync(request, progress, ct, verifyBeforeCreate: CheckCurrent);
                }
                CheckCurrent();
                return await MediaJobClient.Current.RunWithReceiptAsync(request, progress, ct, acceptedVideo,
                    acceptedVideo is null ? null : CheckCurrent);
            }
        }

        private async Task<string> SaveMediaAssetAsync(MediaAsset asset, string type, CancellationToken ct,
            Func<bool>? ownsImageSave = null, Func<string?>? reviewedImageProjectAtLink = null)
        {
            if (ownsImageSave?.Invoke() == false) throw new OperationCanceledException(ct);
            if (string.IsNullOrWhiteSpace(asset.Base64Data)) throw new InvalidDataException("PaRuX Core returned no media bytes.");
            byte[] bytes = Convert.FromBase64String(asset.Base64Data);
            AppPaths.EnsureCreated();
            StorageQuotaService.EnsureCapacity(bytes.LongLength);

            bool video = type == "video" || asset.MediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
            string directory = video ? AppPaths.GeneratedVideosDir : AppPaths.GeneratedImagesDir;
            string extension = video
                ? string.Equals(asset.MediaType, "video/webm", StringComparison.OrdinalIgnoreCase) ? ".webm" : ".mp4"
                : string.Equals(asset.MediaType, "image/jpeg", StringComparison.OrdinalIgnoreCase) ? ".jpg" : ".png";
            string path = Path.Combine(directory, Guid.NewGuid().ToString("N") + extension);
            if (ownsImageSave?.Invoke() == false) throw new OperationCanceledException(ct);
            await File.WriteAllBytesAsync(path, bytes, ct);
            if (ownsImageSave?.Invoke() == false) return path; // Already admitted local save: keep its file only.

            await ArtifactCaptureService.Current.CaptureFileAsync(
                path,
                video ? "video" : "image",
                string.IsNullOrWhiteSpace(asset.FileName) ? Path.GetFileName(path) : asset.FileName,
                "create-workspace",
                new
                {
                    operation = type,
                    mediaType = asset.MediaType,
                    width = asset.Width,
                    height = asset.Height,
                    durationSeconds = asset.DurationSeconds,
                    fps = asset.Fps,
                    steps = asset.Steps,
                    seed = asset.Seed
                },
                markFinal: true,
                CancellationToken.None,
                reviewedProjectAtLink: reviewedImageProjectAtLink);
            return path;
        }

        private async Task GenerateThreedAsync()
        {
            if (SelectedThreedMode() == "text-to-3d")
            {
                await GenerateTextToThreedAsync();
                return;
            }

            string source = _threedSourcePath ?? string.Empty;
            if (source.Length == 0) { _status.Text = T("Choose a source image first.", "Scegli prima un'immagine di origine."); return; }
            CreateOperationTicket? ticket = BeginOperation(T("Generating local 3D model…", "Generazione del modello 3D locale…"));
            if (ticket == null) return;
            try
            {
                ThreedGenerateResponse result = await ThreedClient.Current.GenerateAsync(source, ticket.Token);
                if (!string.IsNullOrWhiteSpace(result.SavedPath))
                {
                    SetThreedExportSource(result.SavedPath);
                    ShowResult(result.SavedPath);
                }
                _status.Text = T("3D generation completed and registered in Artifact Workspace.", "Generazione 3D completata e registrata nell'area di lavoro degli artefatti.");
                _lastOutput.Text = T("Generated: ", "Generato: ") + (result.SavedPath ?? (string.IsNullOrWhiteSpace(result.FileName) ? "model.glb" : result.FileName))
                    + " · " + result.DurationSeconds.ToString("0.0") + "s";
                FinishOperation(ticket);
            }
            catch (OperationCanceledException) { FinishOperation(ticket, T("3D generation cancelled.", "Generazione 3D annullata.")); }
            catch (Exception ex) { FinishOperation(ticket, T("3D generation failed: ", "Generazione 3D non riuscita: ") + ex.Message); }
        }

        private async Task GenerateTextToThreedAsync()
        {
            string prompt;
            try { prompt = RequireText(_threedPrompt.Text, T("Describe the 3D object first.", "Descrivi prima l'oggetto 3D.")); }
            catch (Exception ex) { _status.Text = ex.Message; return; }

            CreateOperationTicket? ticket = BeginOperation(T("Checking local 3D engine…", "Verifica del motore 3D locale…"));
            if (ticket == null) return;
            try
            {
                _progress.Value = 5;
                ThreedEngineStatus engineStatus = await ThreedClient.Current.GetStatusAsync(ticket.Token);
                if (!engineStatus.Installed)
                {
                    string reason = string.IsNullOrWhiteSpace(engineStatus.LastError)
                        ? T("The local 3D engine is not installed yet. Install it above before running Text → 3D.", "Il motore 3D locale non è ancora installato. Installalo qui sopra prima di eseguire Testo → 3D.")
                        : T("The local 3D engine is not installed: ", "Il motore 3D locale non è installato: ") + engineStatus.LastError;
                    FinishOperation(ticket, reason);
                    return;
                }

                if (engineStatus.DepthCacheDetected != true)
                {
                    FinishOperation(ticket, T("A compatible cached depth model could not be confirmed. No reference image or model download was started.",
                        "Non è stato possibile confermare un modello di profondità compatibile nella cache. Nessuna immagine di riferimento o download avviato."));
                    return;
                }

                _status.Text = T("Stage 1/2: Generating local reference image…", "Fase 1/2: Generazione dell'immagine di riferimento locale…");
                _progress.Value = 10;
                var imageRequest = new MediaJobRequest
                {
                    Type = "image",
                    Prompt = prompt,
                    Width = 1024,
                    Height = 1024,
                    Seed = -1
                };
                var stage1Progress = new Progress<MediaJobStatus>(job =>
                {
                    int scaled = 10 + (int)(0.45 * Math.Clamp(job.ProgressPercent, 0, 100));
                    _progress.Value = scaled;
                    _status.Text = T("Stage 1/2 (reference image): ", "Fase 1/2 (immagine di riferimento): ") + job.Stage + " · " + job.ProgressPercent + "%";
                });
                var (referenceImage, _) = await RunWithCompanionConsentAsync(imageRequest, "image", stage1Progress, ticket.Token);
                if (string.IsNullOrWhiteSpace(referenceImage.Base64Data))
                    throw new InvalidOperationException(T("Local image generation returned no reference image.", "La generazione locale di immagini non ha restituito alcuna immagine di riferimento."));

                ticket.Token.ThrowIfCancellationRequested();
                _progress.Value = 60;
                _status.Text = T("Stage 2/2: Generating local 3D GLB mesh from reference image…", "Fase 2/2: Generazione del mesh 3D GLB locale dall'immagine di riferimento…");
                ThreedGenerateResponse mesh = await ThreedClient.Current.GenerateFromBase64Async(
                    referenceImage.Base64Data,
                    string.IsNullOrWhiteSpace(referenceImage.FileName) ? "reference.png" : referenceImage.FileName,
                    mode: "text-to-3d",
                    prompt: prompt,
                    ticket.Token);

                _progress.Value = 100;
                if (!string.IsNullOrWhiteSpace(mesh.SavedPath))
                {
                    SetThreedExportSource(mesh.SavedPath);
                    ShowResult(mesh.SavedPath);
                }
                _status.Text = T("Text → 3D completed locally and registered in Artifact Workspace.", "Testo → 3D completato in locale e registrato nell'area di lavoro degli artefatti.");
                _lastOutput.Text = T("Generated: ", "Generato: ") + (mesh.SavedPath ?? (string.IsNullOrWhiteSpace(mesh.FileName) ? "model.glb" : mesh.FileName))
                    + " · " + mesh.DurationSeconds.ToString("0.0") + "s";
                FinishOperation(ticket);
            }
            catch (OperationCanceledException) { FinishOperation(ticket, T("Text → 3D cancelled.", "Testo → 3D annullato.")); }
            catch (MediaDependencyJobException ex) { FinishOperation(ticket, T("Text → 3D image stage failed: ", "Fase immagine di Testo → 3D non riuscita: ") + ex.Message); }
            catch (Exception ex) { FinishOperation(ticket, T("Text → 3D failed: ", "Testo → 3D non riuscito: ") + ex.Message); }
        }

        private async Task ExportThreedAsync(string format)
        {
            string source = _threedLastGlbPath ?? string.Empty;
            if (source.Length == 0)
            {
                _status.Text = T("Generate or choose a GLB model in generated/3d first.", "Genera o scegli prima un modello GLB in generated/3d.");
                return;
            }
            string upper = format.ToUpperInvariant();
            CreateOperationTicket? ticket = BeginOperation(T($"Exporting 3D model to {upper}…", $"Esportazione del modello 3D in {upper}…"));
            if (ticket == null) return;
            try
            {
                ThreedExportResponse exported = await ThreedClient.Current.ExportAsync(source, format, ticket.Token);
                ShowResult(exported.OutputPath);
                _status.Text = T($"Exported {upper} locally ({exported.VertexCount} vertices, {exported.TriangleCount} triangles).", $"Esportato {upper} in locale ({exported.VertexCount} vertici, {exported.TriangleCount} triangoli).");
                _lastOutput.Text = T("Exported: ", "Esportato: ") + exported.OutputPath;
                FinishOperation(ticket);
            }
            catch (OperationCanceledException) { FinishOperation(ticket, T("3D export cancelled.", "Esportazione 3D annullata.")); }
            catch (Exception ex) { FinishOperation(ticket, T("3D export failed: ", "Esportazione 3D non riuscita: ") + ex.Message); }
        }

        private async Task SynthesizeAsync()
        {
            long visit = _sttVisit;
            if (!IsCurrentTranscriptionVisit(visit)) return;
            string text;
            try { text = RequireText(_ttsText.Text, T("Enter text to synthesize.", "Inserisci il testo da sintetizzare.")); }
            catch (Exception ex) { _status.Text = ex.Message; return; }

            if (!LocalSpeechPreviewVoices.TryGetCreateRequestVoice(SelectedTtsVoicePreset(), _ttsVoice.Text, out string? voice))
            {
                _status.Text = T("Choose a preset or enter one valid local voice ID.",
                    "Scegli un preset o inserisci un solo ID di voce locale valido.");
                return;
            }

            string runningMessage = SpeechTimingPresenter.FormatGenerating();
            _ttsStatus.Text = runningMessage;
            CreateOperationTicket? ticket = BeginOperation(runningMessage);
            if (ticket == null)
            {
                _ttsStatus.Text = _status.Text;
                return;
            }

            ClearSpeechTimeline();
            string? outcome = null;
            bool OwnsSpeechVisit() => IsCurrentTranscriptionVisit(visit);
            try
            {
                SpeechSynthesisArtifactResult result = await SpeechClient.Current.SynthesizeStreamToArtifactAsync(
                    text,
                    voice,
                    ticket.Token);

                ticket.Token.ThrowIfCancellationRequested();
                if (!OwnsSpeechVisit()) return;
                _ttsStatus.Text = SpeechTimingPresenter.FormatTtfa(result.TtfaMilliseconds);
                OfferSpeechTimeline(result.Timeline, visit);
                outcome = result.ArtifactRegistered
                    ? T("Speech synthesis completed and registered in Artifact Workspace.", "Sintesi vocale completata e registrata nell'area di lavoro degli artefatti.")
                    : T("Speech synthesis completed and saved locally, but Artifact Workspace registration failed.", "Sintesi vocale completata e salvata in locale, ma la registrazione nell'area di lavoro degli artefatti non è riuscita.");
                _lastOutput.Text = T("Generated: ", "Generato: ") + (string.IsNullOrWhiteSpace(result.FileName) ? "speech.wav" : result.FileName)
                    + " · " + result.DurationSeconds.ToString("0.0") + "s";
            }
            catch (OperationCanceledException)
            {
                outcome = SpeechTimingPresenter.FormatCancelled();
                if (OwnsSpeechVisit()) _ttsStatus.Text = outcome;
            }
            catch (Exception ex)
            {
                outcome = ticket.Token.IsCancellationRequested ? SpeechTimingPresenter.FormatCancelled()
                    : SpeechTimingPresenter.FormatFailed(ex.Message);
                if (OwnsSpeechVisit()) _ttsStatus.Text = outcome;
            }
            finally { FinishOperation(ticket, OwnsSpeechVisit() ? outcome : null); }
        }

        private bool IsCurrentTranscriptionVisit(long visit) =>
            _createLoaded && Visibility == Visibility.Visible && _selectedMode == "Speech"
            && !GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive() && _sttVisit == visit;

        private async Task ChooseTranscriptionSourceAsync()
        {
            long visit = _sttVisit;
            if (!IsCurrentTranscriptionVisit(visit) || _operations.IsBusy) return;
            long request = ++_sttPickerRequest;
            string? selected = await PickFileAsync(ChatAudioAttachmentPolicy.Extensions);
            if (string.IsNullOrWhiteSpace(selected) || !IsCurrentTranscriptionVisit(visit)
                || _sttPickerRequest != request || _operations.IsBusy)
                return;

            SetTranscriptionSource(selected, reviewedOutput: null);
        }

        private void SetTranscriptionSource(string selected, LocalTranscriptionUpload.ReviewedOutput? reviewedOutput)
        {
            _sttSourcePath = selected;
            _sttReviewedOutput = reviewedOutput;
            ++_sttSelection;
            _sttSourceLabel.Text = Path.GetFileName(selected);
            SetTranscriptionText(string.Empty);
        }

        private void SetTranscriptionText(string text)
        {
            _transcription.Text = text;
            _saveTranscript.IsEnabled = !string.IsNullOrWhiteSpace(text);
        }

        private async Task ExportTranscriptAsync()
        {
            long visit = _sttVisit, selection = _sttSelection;
            string text = _transcription.Text;
            if (!IsCurrentTranscriptionVisit(visit) || _operations.IsBusy || string.IsNullOrWhiteSpace(text)) return;
            long request = ++_sttExportRequest;
            bool OwnsSelection() => IsCurrentTranscriptionVisit(visit) && !_operations.IsBusy
                && _sttExportRequest == request && _sttSelection == selection
                && string.Equals(_transcription.Text, text, StringComparison.Ordinal);
            try
            {
                var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
                string? directory = (await picker.PickSingleFolderAsync())?.Path;
                if (directory is null || !OwnsSelection()) return;
                if (!IsOrdinaryTranscriptFolder(directory))
                {
                    if (OwnsSelection()) _status.Text = T("Choose an ordinary local folder for the transcript.",
                        "Scegli una cartella locale ordinaria per la trascrizione.");
                    return;
                }
                string? saved = await LocalTranscriptExport.SaveCopyAsync(directory, text,
                    () => OwnsSelection() && IsOrdinaryTranscriptFolder(directory));
                if (saved is not null && OwnsSelection())
                    _status.Text = T("Transcript saved as ", "Trascrizione salvata come ") + Path.GetFileName(saved) + ".";
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or ArgumentException or InvalidOperationException or NotSupportedException
                or System.Security.SecurityException or System.Runtime.InteropServices.COMException)
            {
                if (OwnsSelection())
                    _status.Text = T("The transcript could not be saved. The displayed text was kept.",
                        "Non è stato possibile salvare la trascrizione. Il testo visualizzato è rimasto invariato.");
            }
        }

        private static bool IsOrdinaryTranscriptFolder(string directory) =>
            Path.IsPathFullyQualified(directory)
            && Path.GetPathRoot(directory) is { Length: 3 } drive && char.IsAsciiLetter(drive[0]) && drive[1] == ':' && drive[2] == '\\'
            && new DriveInfo(drive).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram
            && CorporatePackagePathObservation.InspectDirectoryChain(directory) == DirectoryObservation.Ordinary;

        private async Task TranscribeAsync()
        {
            long visit = _sttVisit;
            if (!IsCurrentTranscriptionVisit(visit)) return;
            long selection = _sttSelection;
            string source = _sttSourcePath ?? string.Empty;
            var reviewedOutput = _sttReviewedOutput;
            if (source.Length == 0) { _status.Text = T("Choose an audio file first.", "Scegli prima un file audio."); return; }
            CreateOperationTicket? ticket = BeginOperation(T("Transcribing locally…", "Trascrizione in locale…"));
            if (ticket == null) return;
            ++_sttPickerRequest;
            ++_sttExportRequest;
            bool OwnsResult() => IsCurrentTranscriptionVisit(visit) && _sttSelection == selection;
            string? outcome = null;
            try
            {
                if (reviewedOutput is not null && !TryAdmitLocalAudioResult(source, out _))
                {
                    outcome = TranscriptionOutputChanged();
                    return;
                }
                byte[] bytes = await LocalTranscriptionUpload.ReadAsync(source, ticket.Token);
                ticket.Token.ThrowIfCancellationRequested();
                if (!OwnsResult()) return;
                if (reviewedOutput is not null && !reviewedOutput.Matches(bytes))
                {
                    outcome = TranscriptionOutputChanged();
                    return;
                }

                var audio = Convert.ToBase64String(bytes);
                ticket.Token.ThrowIfCancellationRequested();
                if (!OwnsResult()) return;
                TranscribeResponse result = await SpeechClient.Current.TranscribeAsync(
                    audio, Path.GetFileName(source), ticket.Token);

                ticket.Token.ThrowIfCancellationRequested();
                if (!OwnsResult()) return;
                SetTranscriptionText(result.Text);
                outcome = T("Transcription completed locally", "Trascrizione completata in locale")
                    + (string.IsNullOrWhiteSpace(result.LanguageDetected) ? "." : T(" · language ", " · lingua ") + result.LanguageDetected + ".");
                _lastOutput.Text = T("Transcribed: ", "Trascritto: ") + Path.GetFileName(source)
                    + (double.IsFinite(result.DurationSeconds) && result.DurationSeconds > 0
                        ? T(" · processed in ", " · elaborato in ") + result.DurationSeconds.ToString("0.0") + " s"
                        : string.Empty);
            }
            catch (OperationCanceledException) { outcome = T("Transcription cancelled.", "Trascrizione annullata."); }
            catch (InvalidDataException)
            {
                outcome = T("Could not read the selected audio. Choose an unchanged, non-empty file up to 45 MiB.",
                    "Impossibile leggere l'audio selezionato. Scegli un file invariato, non vuoto e fino a 45 MiB.");
            }
            catch (Exception) { outcome = T("Local transcription failed for the selected audio.", "Trascrizione locale non riuscita per l'audio selezionato."); }
            finally { FinishOperation(ticket, OwnsResult() ? outcome : null); }
        }

        /// <summary>
        /// Starts a job and locks the run buttons. Returns null, and leaves the running job untouched, when another
        /// job is still running.
        /// </summary>
        private CreateOperationTicket? BeginOperation(string message)
        {
            CreateOperationTicket? ticket = _operations.TryBegin();
            if (ticket == null)
            {
                _status.Text = T("A Create job is still running. Cancel it first, or wait for it to finish.", "Un job di Crea è ancora in esecuzione. Annullalo prima oppure attendi che finisca.");
                return null;
            }
            ClearInterruptedVideoReview();
            _operationMessageSticky = false;
            _progress.Value = 0;
            _progress.Visibility = Visibility.Visible;
            UpdateCancelJobVisibility();
            SetRunButtonsEnabled(false);
            _status.Text = message;
            return ticket;
        }

        /// <summary>
        /// Ends the job the ticket started and unlocks the run buttons once no job is running. A null ticket means the
        /// job never started (its input was refused), so the running job, if any, keeps its progress and buttons.
        /// </summary>
        private void FinishOperation(CreateOperationTicket? ticket, string? message = null)
        {
            if (ticket != null) _operations.Finish(ticket);
            if (!_operations.IsBusy)
            {
                _progress.Visibility = Visibility.Collapsed;
                UpdateCancelJobVisibility();
                SetRunButtonsEnabled(true);
            }
            if (!string.IsNullOrWhiteSpace(message))
            {
                _status.Text = message;
                // The result of the last job stays on screen: the setup card's periodic refresh must not replace it with "Create is ready".
                _operationMessageSticky = true;
            }
        }

        private bool _operationMessageSticky;

        private void SetRunButtonsEnabled(bool enabled)
        {
            foreach (Button button in _runButtons)
            {
                button.IsEnabled = enabled;
            }
            _ttsVoicePreset.IsEnabled = enabled;
            _ttsVoice.IsEnabled = enabled;
            RefreshInpaintStampAvailability();
            UpdateThreedExportButtonsEnabled();
        }

        private void UpdateCancelJobVisibility() =>
            _cancelActiveJobButton.Visibility = _operations.IsBusy ? Visibility.Visible : Visibility.Collapsed;

        private void CancelActive()
        {
            if (!_operations.CancelActive()) { _status.Text = T("No Create job is active.", "Nessun job di Crea è attivo."); return; }
            _status.Text = T("Cancellation requested…", "Annullamento richiesto…");
        }

        public void SetProvenance(MediaProvenanceRecord? record)
        {
            MediaProvenancePresentation presentation = MediaProvenanceFormatter.Format(record);
            // No record at all means nothing has been created in this session, which is not an "older result".
            string line = record is null
                ? T("Nothing created yet. Details about how a result was made appear here.", "Ancora nulla di creato. Qui compaiono i dettagli su come è stato fatto un risultato.")
                : presentation.Line;
            _provenanceText.Text = line;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_provenanceText, line);
            _provenanceDetailsContent.Text = presentation.Details.Count > 0
                ? string.Join(Environment.NewLine, presentation.Details)
                : line;
        }

        private void ToggleProvenanceDetails()
        {
            _provenanceDetailsPanel.Visibility = _provenanceDetailsPanel.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private async Task<string?> PickFileAsync(string[] extensions)
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            foreach (string extension in extensions) picker.FileTypeFilter.Add(extension);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
            Windows.Storage.StorageFile file = await picker.PickSingleFileAsync();
            return file?.Path;
        }

        private static string SectionTitle(string title) => !SetupLineItalian ? title : title switch
        {
            "IMAGE" => "IMMAGINE",
            "VIDEO" => "VIDEO",
            "MUSIC" => "MUSICA",
            "IMAGE EDIT" => "MODIFICA IMMAGINE",
            "3D STUDIO" => "STUDIO 3D",
            "TEXT TO SPEECH" => "DA TESTO A VOCE",
            "SPEECH TO TEXT" => "DA VOCE A TESTO",
            "COMFYUI WORKFLOWS AND LORAS" => "WORKFLOW COMFYUI E LORA",
            _ => title
        };

        private static Border Section(string title, UIElement content)
        {
            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(new TextBlock { Text = SectionTitle(title), FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Opacity = 0.72 });
            body.Children.Add(content);
            return new Border { Padding = new Thickness(14), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Child = body };
        }

        private static StackPanel Labeled(string label, Control control)
        {
            var panel = new StackPanel { Spacing = 3 };
            panel.Children.Add(new TextBlock { Text = FieldName(label), FontSize = 11, Opacity = 0.68 });
            if (string.IsNullOrEmpty(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(control)))
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(control, FieldName(label));
            panel.Children.Add(control);
            return panel;
        }

        /// <summary>Like <see cref="Labeled(string, Control)"/> but shows the plain-language catalog label and tooltip. The automation name is the field label in the UI language.</summary>
        private static StackPanel Labeled(string label, Control control, string helpId)
        {
            if (string.IsNullOrEmpty(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(control)))
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(control, FieldName(label));
            GuidanceUi.Help(control, helpId);
            var panel = new StackPanel { Spacing = 3 };
            panel.Children.Add(new TextBlock { Text = ControlHelpCatalog.Label(helpId, PaRuX.Services.UiText.IsItalian), FontSize = 11, Opacity = 0.68 });
            panel.Children.Add(control);
            return panel;
        }

        /// <summary>Field labels follow the UI language; call sites keep the English source text.</summary>
        private static string FieldName(string label) => !PaRuX.Services.UiText.IsItalian ? label : label switch
        {
            "Width" => "Larghezza",
            "Height" => "Altezza",
            "Seconds" => "Secondi",
            "Steps" => "Passaggi",
            "Edit mode" => "Modalità di modifica",
            "Length (seconds)" => "Durata (secondi)",
            "Lyrics language" => "Lingua del testo",
            "Edge blend (pixels)" => "Sfumatura bordi (pixel)",
            _ => label
        };

        private static NumberBox DimensionBox(double value) => new NumberBox
        {
            Minimum = 256,
            Maximum = 3840,
            Value = value,
            SmallChange = 64,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
        };

        private static int IntValue(NumberBox box, int fallback) =>
            double.IsNaN(box.Value) ? fallback : Math.Max(1, (int)Math.Round(box.Value));

        private static string RequireText(string? value, string error)
        {
            string text = (value ?? string.Empty).Trim();
            if (text.Length == 0) throw new InvalidOperationException(error);
            return text;
        }
    }
}
