using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>The result strip of Create: a large inline preview of the last image plus the next things a person does with it.</summary>
    public sealed partial class CreateWorkspaceView
    {
        private readonly Image _resultImage = new Image { MaxHeight = 520, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        private readonly Border _resultImageBackdrop = new() { HorizontalAlignment = HorizontalAlignment.Left };
        private readonly ComboBox _cutoutBackdrop = new()
        {
            Header = T("Cutout preview backdrop", "Sfondo dell’anteprima ritaglio"),
            Visibility = Visibility.Collapsed
        };
        private BitmapImage? _cutoutPreviewImage;
        private readonly MediaOutputActionPanel _resultActions = new() { Visibility = Visibility.Collapsed };
        private readonly MediaPlayerElement _resultAudio = new MediaPlayerElement
        {
            AreTransportControlsEnabled = true, AutoPlay = false, Height = 110, HorizontalAlignment = HorizontalAlignment.Stretch, MaxWidth = 720, Visibility = Visibility.Collapsed
        };
        private readonly Button _resultAudioPreviewButton = new Button
        {
            Content = T("Preview audio", "Anteprima audio"), Visibility = Visibility.Collapsed
        };
        private long _resultAudioVisit;
        private Windows.Media.Core.MediaSource? _ownedResultAudioSource;
        private readonly MediaPlayerElement _resultVideo = new MediaPlayerElement
        {
            AreTransportControlsEnabled = true,
            AutoPlay = false,
            Height = 320,
            MaxWidth = 720,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed
        };
        private readonly Button _resultVideoPreviewButton = new Button
        {
            Content = T("Preview video", "Anteprima del video"), Visibility = Visibility.Collapsed
        };
        private readonly Button _resultVideoLoopButton = new()
        {
            Content = T("Loop preview", "Ripeti anteprima"), Visibility = Visibility.Collapsed
        };
        private long _resultVideoVisit;
        private Windows.Media.Core.MediaSource? _ownedResultVideoSource;
        private readonly Button _useResultAsVideoStart = CreateResultActionButton(
            T("Use as video start image", "Usa come immagine iniziale del video"), Visibility.Collapsed);
        private readonly Button _useResultAsTranscriptionSource = new()
        {
            Content = T("Use as transcription source", "Usa come origine della trascrizione"),
            Visibility = Visibility.Collapsed
        };
        private long _resultVersion;
        private readonly System.Collections.Generic.List<Button> _imageOnlyResultButtons = new();
        private string? _resultPath;

        private static bool IsAudioFile(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return ext is ".flac" or ".mp3" or ".wav" or ".ogg" or ".opus" or ".m4a";
        }

        private static bool IsVideoFile(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return ext is ".mp4" or ".webm" or ".mov" or ".mkv";
        }

        private static bool IsImageFile(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp";
        }

        private UIElement ThreedWithSetup()
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(NewSetupCard("3d", "image to 3D"));
            panel.Children.Add(BuildThreedPanel());
            return panel;
        }

        private UIElement BuildResultStrip()
        {
            var panel = new StackPanel { Spacing = 8 };
            AutomationProperties.SetAutomationId(_resultImage, "Create_Result_Image");
            AutomationProperties.SetName(_resultImage, T("Generated result", "Risultato generato"));
            _resultImageBackdrop.Child = _resultImage;
            panel.Children.Add(_resultImageBackdrop);
            AutomationProperties.SetAutomationId(_cutoutBackdrop, "Create_Result_CutoutBackdrop_ComboBox");
            _cutoutBackdrop.Items.Add(T("Theme", "Tema"));
            _cutoutBackdrop.Items.Add(T("Light", "Chiaro"));
            _cutoutBackdrop.Items.Add(T("Dark", "Scuro"));
            _cutoutBackdrop.SelectedIndex = 0;
            _cutoutBackdrop.SelectionChanged += (_, _) => ApplyCutoutPreviewBackdrop();
            ToolTipService.SetToolTip(_cutoutBackdrop, T("Check edges against light or dark without changing the cutout file.",
                "Controlla i bordi su uno sfondo chiaro o scuro senza modificare il file del ritaglio."));
            panel.Children.Add(_cutoutBackdrop);
            AutomationProperties.SetAutomationId(_resultAudio, "Create_Result_Audio");
            AutomationProperties.SetName(_resultAudio, T("Generated audio player", "Lettore audio del risultato generato"));
            panel.Children.Add(_resultAudio);
            AutomationProperties.SetAutomationId(_resultAudioPreviewButton, "Create_Result_PreviewAudio_Button");
            AutomationProperties.SetName(_resultAudioPreviewButton, T("Preview generated audio locally", "Ascolta l’anteprima locale dell’audio generato"));
            _resultAudioPreviewButton.Click += (_, _) => OpenInlineAudioPreview();
            panel.Children.Add(_resultAudioPreviewButton);
            AutomationProperties.SetAutomationId(_useResultAsTranscriptionSource, "Create_Result_TranscriptionSource_Button");
            _useResultAsTranscriptionSource.Click += UseResultAsTranscriptionSource_Click;
            panel.Children.Add(_useResultAsTranscriptionSource);
            AutomationProperties.SetAutomationId(_resultVideo, "Create_Result_VideoPreview");
            AutomationProperties.SetName(_resultVideo, T("Generated local video preview", "Anteprima locale del video generato"));
            panel.Children.Add(_resultVideo);
            AutomationProperties.SetAutomationId(_resultVideoPreviewButton, "Create_Result_PreviewVideo_Button");
            AutomationProperties.SetName(_resultVideoPreviewButton, T("Preview generated video locally", "Mostra l'anteprima locale del video generato"));
            _resultVideoPreviewButton.Click += (_, _) => OpenInlineVideoPreview();
            panel.Children.Add(_resultVideoPreviewButton);
            AutomationProperties.SetAutomationId(_resultVideoLoopButton, "Create_Result_LoopVideo_Button");
            _resultVideoLoopButton.Click += (_, _) => ToggleInlineVideoLoop();
            panel.Children.Add(_resultVideoLoopButton);
            _resultActions.Children.Add(ResultButton("Open", "Create_Result_Open_Button", (_, _) => LaunchResult(false)));
            _resultActions.Children.Add(ResultButton("Show in folder", "Create_Result_Folder_Button", (_, _) => LaunchResult(true)));
            _imageOnlyResultButtons.Add(ResultButton("Edit this image", "Create_Result_Edit_Button", async (_, _) =>
            {
                if (_resultPath is not { } path || !IsImageFile(path)) return;
                await UseHandedOffEditSourceAsync(path);
            }));
            _imageOnlyResultButtons.Add(ResultButton(T("Review for background removal", "Controlla per rimuovere lo sfondo"),
                "Create_Result_RemoveBackground_Button", async (_, _) =>
            {
                if (_resultPath is not { } path || !IsImageFile(path)) return;
                await UseHandedOffEditSourceAsync(path);
            }));
            AutomationProperties.SetAutomationId(_useResultAsVideoStart, "Create_Result_Animate_Button");
            _useResultAsVideoStart.Click += UseResultAsVideoStart_Click;
            _imageOnlyResultButtons.Add(_useResultAsVideoStart);
            _imageOnlyResultButtons.Add(ResultButton("Make 3D", "Create_Result_3D_Button", (_, _) =>
            {
                if (_resultPath == null || !IsImageFile(_resultPath)) return;
                _threedSourcePath = _resultPath;
                _threedSourceLabel.Text = _resultPath;
                SelectThreedMode("image-to-3d");
                SelectMode("3D");
                _status.Text = T("Result set as the source image in 3D STUDIO (Image → 3D).", "Risultato impostato come immagine di origine in STUDIO 3D (Immagine → 3D).");
            }));
            foreach (Button b in _imageOnlyResultButtons) _resultActions.Children.Add(b);
            panel.Children.Add(_resultActions);
            return panel;
        }

        private async void UseResultAsTranscriptionSource_Click(object sender, RoutedEventArgs _)
        {
            if (!ReferenceEquals(sender, _useResultAsTranscriptionSource)) return;
            await StageResultForTranscriptionAsync();
        }

        private async System.Threading.Tasks.Task StageResultForTranscriptionAsync()
        {
            bool Available() => _createLoaded && Visibility == Visibility.Visible && !_operations.IsBusy
                && !GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive()
                && _useResultAsTranscriptionSource.Visibility == Visibility.Visible;
            if (!Available() || _resultPath is not { } source
                || ChatAudioAttachmentPolicy.MediaTypeFor(Path.GetExtension(source)) is null) return;

            long request = ++_sttPickerRequest;
            long resultVersion = _resultVersion, visit = _sttVisit, modeVisit = _createModeVisit;
            bool Current(long expectedModeVisit) => Available()
                && _resultVersion == resultVersion && _sttVisit == visit && _sttPickerRequest == request
                && _createModeVisit == expectedModeVisit && string.Equals(_resultPath, source, StringComparison.Ordinal);

            LocalTranscriptionUpload.ReviewedOutput review;
            try
            {
                if (!TryAdmitLocalAudioResult(source, out _))
                {
                    if (Current(modeVisit)) _status.Text = TranscriptionOutputChanged();
                    return;
                }
                review = await LocalTranscriptionUpload.ReviewedOutput.CaptureAsync(source, CancellationToken.None);
                if (!Current(modeVisit)) return;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                if (Current(modeVisit)) _status.Text = TranscriptionOutputChanged();
                return;
            }

            long expectedModeVisit = _selectedMode == "Speech" ? modeVisit : unchecked(modeVisit + 1);
            SelectMode("Speech");
            if (_selectedMode != "Speech" || !Current(expectedModeVisit)) return;
            // Selection only. The owner must still explicitly choose Transcribe.
            SetTranscriptionSource(source, review);
            _status.Text = T("Audio is ready. Select Transcribe to start locally.",
                "L’audio è pronto. Seleziona Trascrivi per avviare la trascrizione in locale.");
        }

        private static string TranscriptionOutputChanged() => T(
            "This audio output is unavailable or has changed. Select the output again before transcribing.",
            "Questo risultato audio non è disponibile o è cambiato. Selezionalo di nuovo prima di trascriverlo.");

        private async void UseResultAsVideoStart_Click(object sender, RoutedEventArgs _)
        {
            if (!_createLoaded || Visibility != Visibility.Visible || !ReferenceEquals(sender, _useResultAsVideoStart)
                || _useResultAsVideoStart.Visibility != Visibility.Visible || GamingManager.Current.IsActive
                || _resultPath is not { } result || !VideoStartImageUpload.IsSupportedGeneratedFileName(result))
                return;

            // Do not probe a UNC, mapped or device root for a local handoff.
            try
            {
                string? drive = Path.GetPathRoot(result);
                if (drive is not { Length: 3 } || !char.IsAsciiLetter(drive[0]) || drive[1] != ':' || drive[2] != '\\'
                    || !Path.IsPathFullyQualified(result)
                    || new DriveInfo(drive).DriveType is not (DriveType.Fixed or DriveType.Removable)
                    || !File.Exists(result))
                    return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException)
            {
                return;
            }

            long handoff = ++_videoStartPickerRequest;
            SelectMode("Video");
            // A re-entrant tab notification must not let a replaced result, new picker,
            // clear action or detached view adopt the result after losing the handoff.
            if (handoff != _videoStartPickerRequest || _selectedMode != "Video"
                || !_createLoaded || Visibility != Visibility.Visible || GamingManager.Current.IsActive
                || !string.Equals(result, _resultPath, StringComparison.Ordinal)) return;
            await SetVideoStartImageAsync(result);
        }

        private static Button ResultButton(string label, string automationId, RoutedEventHandler click)
        {
            var button = CreateResultActionButton(label);
            AutomationProperties.SetAutomationId(button, automationId);
            button.Click += click;
            return button;
        }

        private static Button CreateResultActionButton(string caption, Visibility visibility = Visibility.Visible)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap },
                Visibility = visibility
            };
            AutomationProperties.SetName(button, caption);
            return button;
        }

        private void RetireCutoutPreviewBackdrop()
        {
            _cutoutPreviewImage = null;
            _cutoutBackdrop.Visibility = Visibility.Collapsed;
            _cutoutBackdrop.SelectedIndex = 0;
            _resultImageBackdrop.Background = null;
        }

        private void ApplyCutoutPreviewBackdrop()
        {
            if (_cutoutPreviewImage is not { } exact || !ReferenceEquals(exact, _resultImage.Source)
                || _resultImage.Visibility != Visibility.Visible)
            {
                _resultImageBackdrop.Background = null;
                return;
            }
            _resultImageBackdrop.Background = _cutoutBackdrop.SelectedIndex switch
            {
                1 => new SolidColorBrush(Microsoft.UI.Colors.White),
                2 => new SolidColorBrush(Microsoft.UI.Colors.Black),
                _ => null
            };
        }

        private void ShowResult(string path) => ShowResult(path, isCutout: false);

        private void ShowResult(string path, bool isCutout)
        {
            RetireCutoutPreviewBackdrop();
            ReleaseInlineAudioPreview();
            ReleaseInlineVideoPreview();
            ++_resultVersion;
            _resultPath = path;
            _resultActions.Visibility = Visibility.Visible;
            _resultVideoPreviewButton.Visibility = IsVideoFile(path)
                ? Visibility.Visible : Visibility.Collapsed;
            _resultAudioPreviewButton.Visibility = IsAudioFile(path) ? Visibility.Visible : Visibility.Collapsed;
            _useResultAsTranscriptionSource.Visibility = ChatAudioAttachmentPolicy.MediaTypeFor(Path.GetExtension(path)) is not null
                ? Visibility.Visible : Visibility.Collapsed;
            foreach (Button b in _imageOnlyResultButtons) b.Visibility = IsImageFile(path) ? Visibility.Visible : Visibility.Collapsed;
            _useResultAsVideoStart.Visibility = VideoStartImageUpload.IsSupportedGeneratedFileName(path)
                ? Visibility.Visible : Visibility.Collapsed;
            bool image = IsImageFile(path) && File.Exists(path);
            _resultImage.Visibility = image ? Visibility.Visible : Visibility.Collapsed;
            if (!image) { _resultImage.Source = null; return; }
            try
            {
                // The Create result strip is a preview, not an export. Do not
                // decode the full 4K/8K image into a permanently resident WinUI
                // bitmap on low-memory PCs; Open still accesses the original.
                if (!isCutout || !Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
                {
                    _resultImage.Source = new BitmapImage(new Uri(path)) { DecodePixelWidth = 1280 };
                    return;
                }
                var preview = new BitmapImage { DecodePixelWidth = 1280 };
                _cutoutPreviewImage = preview;
                preview.ImageOpened += (_, _) =>
                {
                    if (ReferenceEquals(preview, _cutoutPreviewImage) && ReferenceEquals(preview, _resultImage.Source))
                        _cutoutBackdrop.Visibility = Visibility.Visible;
                };
                preview.ImageFailed += (_, _) =>
                {
                    if (ReferenceEquals(preview, _cutoutPreviewImage))
                        RetireCutoutPreviewBackdrop();
                };
                _resultImage.Source = preview;
                preview.UriSource = new Uri(path);
            }
            catch (Exception ex) when (ex is UriFormatException or IOException or UnauthorizedAccessException)
            {
                RetireCutoutPreviewBackdrop();
                _resultImage.Source = null;
                _resultImage.Visibility = Visibility.Collapsed;
                _status.Text = T("Generated image preview is unavailable; the original output was not changed.", "L'anteprima dell'immagine generata non è disponibile; l'output originale non è stato modificato.");
            }
        }

        private void OpenInlineAudioPreview()
        {
            if (!_createLoaded || Visibility != Visibility.Visible || _resultAudioPreviewButton.Visibility != Visibility.Visible
                || GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive()
                || _resultPath is not { } path || !IsAudioFile(path)) return;
            ReleaseInlineAudioPreview();
            long visit = _resultAudioVisit;
            bool IsCurrent() => visit == _resultAudioVisit && _createLoaded && Visibility == Visibility.Visible
                && _resultAudioPreviewButton.Visibility == Visibility.Visible
                && !GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive()
                && string.Equals(path, _resultPath, StringComparison.Ordinal);

            if (!IsCurrent()) return;
            Windows.Media.Core.MediaSource? attemptedSource = null;
            try
            {
                if (!TryAdmitLocalAudioResult(path, out Uri? uri))
                {
                    if (IsCurrent())
                        _status.Text = T("This audio output is missing, empty or not a supported local file.",
                            "Questo audio manca, è vuoto o non è un file locale supportato.");
                    return;
                }
                if (!IsCurrent()) return;
                var source = Windows.Media.Core.MediaSource.CreateFromUri(uri!);
                if (!IsCurrent()) { source.Dispose(); return; }
                attemptedSource = _ownedResultAudioSource = source;
                _resultAudio.Source = source;
                if (!IsCurrent()) { RetireAttempt(); return; }
                _resultAudio.Visibility = Visibility.Visible;
                if (!IsCurrent()) { RetireAttempt(); return; }
                _status.Text = T("Local audio preview is ready. Press Play to listen; the original output is unchanged.",
                    "L’anteprima audio locale è pronta. Premi Riproduci per ascoltarla; il file originale non cambia.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException
                or InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
            {
                if (IsCurrent())
                    _status.Text = T("The generated audio could not be opened for preview.", "Impossibile aprire l’anteprima dell’audio generato.");
                RetireAttempt();
            }

            void RetireAttempt()
            {
                if (attemptedSource is not null && ReferenceEquals(attemptedSource, _ownedResultAudioSource))
                    ReleaseInlineAudioPreview();
            }
        }

        private static bool TryAdmitLocalAudioResult(string path, out Uri? uri) =>
            TryAdmitLocalMediaResult(path, IsAudioFile, out uri);

        private static bool TryAdmitLocalMediaResult(string path, Func<string, bool> supports, out Uri? uri)
        {
            uri = null;
            if (!Path.IsPathFullyQualified(path) || !supports(path) || !Uri.TryCreate(path, UriKind.Absolute, out var fileUri)
                || !fileUri.IsFile || fileUri.IsUnc)
                return false;
            string full = Path.GetFullPath(path);
            string? drive = Path.GetPathRoot(full);
            if (drive is not { Length: 3 } || !char.IsAsciiLetter(drive[0]) || drive[1] != ':' || drive[2] != '\\'
                || new DriveInfo(drive).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
                return false;
            // Check ancestors before child paths and reject metadata requiring hydration.
            // These are preflight observations, not a held file lease.
            string? parent = Path.GetDirectoryName(full);
            if (parent is null || CorporatePackagePathObservation.InspectDirectoryChain(parent) != DirectoryObservation.Ordinary)
                return false;
            if ((File.GetAttributes(full) & (FileAttributes.Directory | CorporatePackagePathObservation.UnavailableLocalPath)) != 0
                || new FileInfo(full).Length <= 0)
                return false;
            uri = new Uri(full);
            return true;
        }

        private void ReleaseInlineAudioPreview()
        {
            long retiringVisit = ++_resultAudioVisit;
            var source = _ownedResultAudioSource;
            _ownedResultAudioSource = null;
            try { _resultAudio.MediaPlayer?.Pause(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            { Log.Write("Create audio pause: " + ex.GetType().Name); }
            if (_resultAudioVisit == retiringVisit)
            {
                try { _resultAudio.Source = null; }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                { Log.Write("Create audio release: " + ex.GetType().Name); }
            }
            try { source?.Dispose(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            { Log.Write("Create audio dispose: " + ex.GetType().Name); }
            if (_resultAudioVisit == retiringVisit) _resultAudio.Visibility = Visibility.Collapsed;
        }

        private void OpenInlineVideoPreview()
        {
            if (!_createLoaded || Visibility != Visibility.Visible || _resultVideoPreviewButton.Visibility != Visibility.Visible
                || _resultPath is not { } path || !IsVideoFile(path)) return;
            long resultVersion = _resultVersion, visit = unchecked(_resultVideoVisit + 1);
            ReleaseInlineVideoPreview();
            bool Available() => OwnsVideoPreviewVisit(visit, resultVersion) && string.Equals(_resultPath, path, StringComparison.Ordinal);
            if (!Available()) return;

            Windows.Media.Core.MediaSource? attempted = null;
            try
            {
                if (!TryAdmitLocalMediaResult(path, IsVideoFile, out Uri? uri))
                {
                    if (Available())
                        _status.Text = T("This video output is missing, empty or not an ordinary local file.",
                            "Questo output video manca, è vuoto o non è un normale file locale.");
                    return;
                }
                if (!Available()) return;
                var source = Windows.Media.Core.MediaSource.CreateFromUri(uri!);
                if (!Available()) { source.Dispose(); return; }
                attempted = _ownedResultVideoSource = source;
                _resultVideo.Source = source;
                if (!Available()) { RetireAttempt(); return; }
                if (_resultVideo.MediaPlayer is { } player)
                {
                    player.IsLoopingEnabled = false;
                    if (!Available()) { RetireAttempt(); return; }
                    _resultVideoLoopButton.Content = T("Loop preview", "Ripeti anteprima");
                    _resultVideoLoopButton.Visibility = Visibility.Visible;
                }
                if (!Available()) { RetireAttempt(); return; }
                _resultVideo.Visibility = Visibility.Visible;
                if (!Available()) { RetireAttempt(); return; }
                _status.Text = T("Local video preview is ready. Press Play to start; the original output is unchanged.", "L'anteprima locale del video è pronta. Premi Riproduci per avviarla; l'output originale non è modificato.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException
                or InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
            {
                if (Available())
                    _status.Text = T("Video preview is unavailable: ", "L'anteprima del video non è disponibile: ") + ex.GetType().Name
                        + T(". The original output is unchanged.", ". L'output originale non è modificato.");
                RetireAttempt();
            }

            void RetireAttempt()
            {
                if (attempted is not null && ReferenceEquals(attempted, _ownedResultVideoSource))
                    ReleaseInlineVideoPreview();
            }
        }

        private bool OwnsVideoPreviewVisit(long visit, long resultVersion) => visit == _resultVideoVisit
            && resultVersion == _resultVersion && _createLoaded && Visibility == Visibility.Visible
            && _resultVideoPreviewButton.Visibility == Visibility.Visible
            && !GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive();

        private void ToggleInlineVideoLoop()
        {
            long visit = _resultVideoVisit, resultVersion = _resultVersion;
            if (!OwnsVideoPreviewVisit(visit, resultVersion) || _resultVideo.Visibility != Visibility.Visible
                || _resultVideoLoopButton.Visibility != Visibility.Visible || _ownedResultVideoSource is not { } source) return;
            bool IsCurrent() => OwnsVideoPreviewVisit(visit, resultVersion)
                && _resultVideo.Visibility == Visibility.Visible && _resultVideoLoopButton.Visibility == Visibility.Visible
                && ReferenceEquals(_ownedResultVideoSource, source);
            try
            {
                if (!ReferenceEquals(_resultVideo.Source, source) || _resultVideo.MediaPlayer is not { } player) return;
                bool next = !player.IsLoopingEnabled;
                if (!IsCurrent() || !ReferenceEquals(_resultVideo.Source, source) || !ReferenceEquals(_resultVideo.MediaPlayer, player)) return;
                // The transport itself stays in its previous play/pause state.
                player.IsLoopingEnabled = next;
                if (!IsCurrent() || !ReferenceEquals(_resultVideo.Source, source) || !ReferenceEquals(_resultVideo.MediaPlayer, player)) return;
                _resultVideoLoopButton.Content = player.IsLoopingEnabled
                    ? T("Stop looping", "Interrompi ripetizione") : T("Loop preview", "Ripeti anteprima");
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                if (IsCurrent())
                    _status.Text = T("Looping is unavailable for this preview.", "La ripetizione non è disponibile per questa anteprima.");
            }
        }

        private void ReleaseInlineVideoPreview()
        {
            long retiringVisit = ++_resultVideoVisit;
            var source = _ownedResultVideoSource;
            _ownedResultVideoSource = null;
            try
            {
                if (_resultVideo.MediaPlayer is { } player)
                {
                    player.Pause();
                    if (_resultVideoVisit == retiringVisit) player.IsLoopingEnabled = false;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            { Log.Write("Create video pause or loop reset: " + ex.GetType().Name); }
            if (_resultVideoVisit == retiringVisit)
            {
                try { _resultVideo.Source = null; }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
                { Log.Write("Create video release: " + ex.GetType().Name); }
            }
            try { source?.Dispose(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            { Log.Write("Create video dispose: " + ex.GetType().Name); }
            if (_resultVideoVisit == retiringVisit) _resultVideoLoopButton.Visibility = Visibility.Collapsed;
            if (_resultVideoVisit == retiringVisit) _resultVideo.Visibility = Visibility.Collapsed;
        }

        private void OnCreateGamingStateChanged(object? sender, EventArgs e)
        {
            if (!GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive())
            {
                RefreshInpaintStampControls();
                return;
            }
            RetireImageDraft();
            RetireInpaintStampControls();
            // A start-image preflight must not resume on returning from Gaming.
            ++_videoInputVisit;
            ClearInterruptedVideoReview();
            ++_sttVisit;
            ClearSpeechTimeline();
            ++_editVisit;
            FinishInpaintStroke();
            RetireInpaintComparison();
            bool hadAudio = _resultAudio.Visibility == Visibility.Visible;
            ReleaseInlineAudioPreview();
            ReleaseInlineVideoPreview();
            if (hadAudio)
                _status.Text = T("Gaming started: the audio preview was stopped.", "Gaming avviato: l’anteprima audio è stata fermata.");
            if (_resultPath != null && IsVideoFile(_resultPath))
                _status.Text = T("Gaming started: the video preview was stopped to leave the GPU free.", "Gaming avviato: l'anteprima del video è stata fermata per lasciare libera la GPU.");
        }

        private void LaunchResult(bool inFolder)
        {
            if (_resultPath == null || !File.Exists(_resultPath)) { _status.Text = T("The result file is no longer at ", "Il file del risultato non si trova più in ") + _resultPath; return; }
            try
            {
                var start = inFolder
                    ? new ProcessStartInfo("explorer.exe", "/select,\"" + _resultPath + "\"")
                    : new ProcessStartInfo(_resultPath) { UseShellExecute = true };
                Process.Start(start);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                _status.Text = T("Could not open the result: ", "Impossibile aprire il risultato: ") + ex.Message;
            }
        }
    }
}
