using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>Create &gt; Music: ACE-Step 1.5 songs with optional lyrics, generated locally through the managed ComfyUI.</summary>
    public sealed partial class CreateWorkspaceView
    {
        private readonly TextBox _musicPrompt = new TextBox { PlaceholderText = T("Describe the music: style, instruments, mood", "Descrivi la musica: stile, strumenti, atmosfera"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64 };
        private readonly TextBox _musicLyrics = new TextBox { PlaceholderText = T("Lyrics (optional, with [Verse] / [Chorus] tags). Leave empty for an instrumental.", "Testo (facoltativo, con i tag [Verse] / [Chorus]). Lascia vuoto per un brano strumentale."), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 96 };
        private readonly NumberBox _musicSeconds = new NumberBox { Minimum = 10, Maximum = 240, Value = 30, SmallChange = 5, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        private readonly ComboBox _musicLanguage = new ComboBox { MinWidth = 160 };
        private long _musicReviewVisit;
        private MediaSetupCard? _musicSetup;

        private UIElement BuildMusicPanel()
        {
            var panel = new StackPanel { Spacing = 8 };
            _musicSetup = NewSetupCard("music", "music");
            panel.Children.Add(_musicSetup);
            AutomationProperties.SetAutomationId(_musicPrompt, "Create_Music_Prompt");
            AutomationProperties.SetAutomationId(_musicLyrics, "Create_Music_Lyrics");
            AutomationProperties.SetAutomationId(_musicLanguage, "Create_Music_Language");
            panel.Children.Add(_musicPrompt);
            panel.Children.Add(ExampleChips(_musicPrompt, "Create_Music_Example",
                "Warm acoustic folk, fingerpicked guitar, soft brushed drums, gentle vocals",
                "Lo-fi hip hop beat, dusty vinyl, mellow Rhodes, rainy night",
                "Epic cinematic orchestra, rising strings and taiko drums",
                "Upbeat 80s synth-pop, driving bass, bright female vocals"));
            panel.Children.Add(_musicLyrics);

            foreach ((string code, string label) in new[] { ("en", "English"), ("it", "Italiano"), ("es", "Español"), ("fr", "Français"), ("de", "Deutsch"), ("pt", "Português"), ("ja", "日本語"), ("zh", "中文") })
                _musicLanguage.Items.Add(new ComboBoxItem { Content = label, Tag = code });
            _musicLanguage.SelectedIndex = 0;
            var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            options.Children.Add(Labeled("Length (seconds)", _musicSeconds));
            options.Children.Add(Labeled("Lyrics language", _musicLanguage));
            panel.Children.Add(options);

            var run = new Button { Content = T("Compose with verified checkpoint", "Componi con il checkpoint verificato") };
            AutomationProperties.SetAutomationId(run, "Create_Music_Run_Button");
            run.Click += async (_, _) => await GenerateMusicAsync(MusicComposeLane.Reviewed);
            _runButtons.Add(run);
            panel.Children.Add(run);

            var manual = new Button { Content = T("Compose without verification", "Componi senza verifica") };
            AutomationProperties.SetAutomationId(manual, "Create_Music_Manual_Run_Button");
            manual.Click += async (_, _) => await GenerateMusicAsync(MusicComposeLane.ManualLocalInventory);
            _runButtons.Add(manual);
            var manualContent = new StackPanel { Spacing = 8 };
            manualContent.Children.Add(new TextBlock
            {
                Text = T("Uses only the fixed local ACE-Step checkpoint. This does not verify its publisher checksum.",
                    "Usa solo il checkpoint locale ACE-Step previsto. Questa opzione non verifica il checksum dell’editore."),
                TextWrapping = TextWrapping.Wrap
            });
            manualContent.Children.Add(manual);
            panel.Children.Add(new Expander
            {
                Header = T("Advanced · Manually installed checkpoint", "Avanzate · Checkpoint installato manualmente"),
                Content = manualContent, IsExpanded = false
            });
            return panel;
        }

        private async Task GenerateMusicAsync(MusicComposeLane lane)
        {
            string prompt;
            try { prompt = RequireText(_musicPrompt.Text, T("Describe the music first.", "Descrivi prima la musica.")); }
            catch (Exception ex) { _status.Text = ex.Message; return; }

            if (!_createLoaded || Visibility != Visibility.Visible || _selectedMode != "Music") return;
            bool reviewed = lane == MusicComposeLane.Reviewed;
            Guid? expectedReview = reviewed ? _musicSetup?.CaptureCurrentMusicReview() : null;
            if (reviewed && expectedReview is null)
            {
                FinishOperation(null, T(ReviewedMusicTransport.ReviewUnavailable,
                    "In Crea > Musica scegli Verifica checkpoint musica locale. Se la verifica non è disponibile, aggiorna PaRuX Core."));
                return;
            }

            long visit = Interlocked.Read(ref _musicReviewVisit), mode = Interlocked.Read(ref _createModeVisit);
            bool OwnsReview() => Interlocked.Read(ref _musicReviewVisit) == visit
                && Interlocked.Read(ref _createModeVisit) == mode && !GamingManager.Current.IsActive;
            CreateOperationTicket? ticket = BeginOperation(reviewed
                ? T("Checking the reviewed local music checkpoint…", "Controllo del checkpoint musicale locale verificato…")
                : T("Composing with the fixed local checkpoint, without checksum verification…",
                    "Composizione con il checkpoint locale previsto, senza verifica del checksum…"));
            if (ticket == null) return;
            try
            {
                var request = new MusicGenerateRequest
                {
                    Prompt = prompt,
                    Lyrics = _musicLyrics.Text ?? string.Empty,
                    DurationSeconds = double.IsNaN(_musicSeconds.Value) ? 30 : _musicSeconds.Value,
                    Language = (_musicLanguage.SelectedItem as ComboBoxItem)?.Tag as string ?? "en",
                    Seed = -1
                };
                MediaAsset asset = await ReviewedMusicTransport.DispatchComposeAsync(lane, expectedReview,
                    OwnsReview,
                    (review, ct) => MusicClient.Current.GenerateReviewedAsync(request, review, OwnsReview, ct),
                    ct => MusicClient.Current.GenerateAsync(request, ct), ticket.Token);
                string path = await MusicClient.SaveAsync(asset, ticket.Token);
                await ArtifactCaptureService.Current.CaptureFileAsync(
                    path, "audio", string.IsNullOrWhiteSpace(asset.FileName) ? Path.GetFileName(path) : asset.FileName, "create-workspace",
                    new { operation = "music", mediaType = asset.MediaType, durationSeconds = asset.DurationSeconds, steps = asset.Steps, seed = asset.Seed },
                    markFinal: true, CancellationToken.None);
                if (!OwnsReview()) { FinishOperation(ticket); return; }
                _lastOutput.Text = T("Output: ", "Output: ") + path;
                ShowResult(path);
                SetProvenance(new MediaProvenanceRecord
                {
                    EngineFamily = "Local Media Engine", Model = "ACE-Step 1.5 turbo", IsLocal = true,
                    SelectionReason = reviewed
                        ? T("This is the configured checkpoint. The file was held locally; the worker’s loaded weights were not independently verified.",
                            "Questo è il checkpoint configurato. Il file è stato mantenuto aperto in locale; i pesi caricati dal runtime non sono stati verificati separatamente.")
                        : T("Manual mode used the fixed local checkpoint without verifying the publisher checksum.",
                            "La modalità manuale ha usato il checkpoint locale previsto senza verificare il checksum dell’editore.")
                });
                string declared = asset.DurationSeconds.ToString("0.#", System.Globalization.CultureInfo.CurrentCulture);
                FinishOperation(ticket, T(
                    $"Music saved locally. FLAC metadata reports about {declared} s.",
                    $"Musica salvata in locale. I metadati FLAC indicano circa {declared} s."));
            }
            catch (OperationCanceledException) { FinishOperation(ticket, T("Music generation cancelled.", "Generazione della musica annullata.")); }
            catch (LocalAiException ex) when (reviewed && ex.Message == ReviewedMusicTransport.ReviewUnavailable)
            {
                FinishOperation(ticket, T(ReviewedMusicTransport.ReviewUnavailable,
                    "In Crea > Musica scegli Verifica checkpoint musica locale. Se la verifica non è disponibile, aggiorna PaRuX Core."));
            }

            catch (Exception ex) { FinishOperation(ticket, T("Music generation failed: ", "Generazione della musica non riuscita: ") + ex.Message); }
        }
    }
}
