using System;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class CreateWorkspaceView
{
    private readonly Button _reviewSpeech = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel _speechTimelinePanel = new() { Spacing = 5, Visibility = Visibility.Collapsed };
    private readonly ComboBox _speechTimelineSection = new();
    private readonly Button _speechHighestSamplePeak = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _speechTimelineText = new() { TextWrapping = TextWrapping.Wrap };
    private SpeechPcmTimeline? _savedSpeechTimeline;
    private long _speechTimelineVisit;

    private UIElement BuildSpeechTimelineReview()
    {
        var row = new StackPanel { Spacing = 5 };
        _reviewSpeech.Content = T("Review saved speech timing", "Esamina i tempi della voce salvata");
        AutomationProperties.SetAutomationId(_reviewSpeech, "Create_TTS_ReviewSavedTiming");
        AutomationProperties.SetHelpText(_reviewSpeech, T("Inspect the saved run's one-second PCM peaks without playing or reopening the audio.",
            "Esamina i picchi PCM a intervalli di un secondo senza riprodurre né riaprire l’audio salvato."));
        _reviewSpeech.Click += (_, _) => ToggleSpeechTimeline();
        row.Children.Add(_reviewSpeech);
        _speechTimelinePanel.Children.Add(new TextBlock
        {
            Text = T("Sample peaks observed while saving this WAV. They are not loudness or a check of the file now on disk.",
                "Picchi dei campioni osservati durante il salvataggio del WAV. Non misurano il volume percepito né verificano il file attuale sul disco."),
            TextWrapping = TextWrapping.Wrap
        });
        _speechTimelineSection.Header = T("Interval in the saved run", "Intervallo nella sintesi salvata");
        AutomationProperties.SetAutomationId(_speechTimelineSection, "Create_TTS_ReviewPcmInterval");
        _speechTimelineSection.SelectionChanged += (_, _) => ShowSpeechInterval();
        AutomationProperties.SetLiveSetting(_speechTimelineText, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _speechHighestSamplePeak.Content = T("Go to highest sample peak", "Vai al picco massimo dei campioni");
        AutomationProperties.SetAutomationId(_speechHighestSamplePeak, "Create_TTS_ReviewHighestSamplePeak");
        AutomationProperties.SetHelpText(_speechHighestSamplePeak, T(
            "Select the first observed interval with the highest nonzero sample peak. This does not play audio.",
            "Seleziona il primo intervallo con il picco non nullo più alto. Non avvia la riproduzione."));
        _speechHighestSamplePeak.Click += (_, _) => SelectHighestSpeechPeak();
        _speechTimelinePanel.Children.Add(_speechTimelineSection);
        _speechTimelinePanel.Children.Add(_speechHighestSamplePeak);
        _speechTimelinePanel.Children.Add(_speechTimelineText);
        row.Children.Add(_speechTimelinePanel);
        return row;
    }

    private void OfferSpeechTimeline(SpeechPcmTimeline? timeline, long visit)
    {
        if (timeline is null || !IsCurrentTranscriptionVisit(visit)) return;
        ClearSpeechTimeline();
        _savedSpeechTimeline = timeline;
        _speechHighestSamplePeak.Visibility = timeline.HighestSamplePeakIndex() is null ? Visibility.Collapsed : Visibility.Visible;
        _speechTimelineVisit = visit;
        _reviewSpeech.Visibility = Visibility.Visible;
    }

    private void ClearSpeechTimeline()
    {
        _savedSpeechTimeline = null;
        _reviewSpeech.Visibility = _speechTimelinePanel.Visibility = Visibility.Collapsed;
        _speechHighestSamplePeak.Visibility = Visibility.Collapsed;
        _speechTimelineSection.Items.Clear();
        _speechTimelineText.Text = string.Empty;
        _reviewSpeech.Content = T("Review saved speech timing", "Esamina i tempi della voce salvata");
    }

    private void ToggleSpeechTimeline()
    {
        if (_savedSpeechTimeline is not { } exact || !IsCurrentTranscriptionVisit(_speechTimelineVisit)) return;
        if (_speechTimelinePanel.Visibility == Visibility.Visible)
        {
            _speechTimelinePanel.Visibility = Visibility.Collapsed;
            _reviewSpeech.Content = T("Review saved speech timing", "Esamina i tempi della voce salvata");
            return;
        }
        if (_speechTimelineSection.Items.Count == 0)
            foreach (SpeechPcmTimeline.Segment interval in exact.Sections)
            {
                string start = ((double)interval.FirstSample / exact.Rate).ToString("0.#####", CultureInfo.CurrentCulture);
                string end = ((double)interval.EndSampleExclusive / exact.Rate).ToString("0.#####", CultureInfo.CurrentCulture);
                _speechTimelineSection.Items.Add($"{start}–{end} s");
            }
        _speechTimelinePanel.Visibility = Visibility.Visible;
        _reviewSpeech.Content = T("Hide speech timing", "Nascondi i tempi della voce");
        if (_speechTimelineSection.SelectedIndex < 0) _speechTimelineSection.SelectedIndex = 0;
        ShowSpeechInterval();
    }

    private void SelectHighestSpeechPeak()
    {
        if (_savedSpeechTimeline is not { } exact || _speechTimelinePanel.Visibility != Visibility.Visible
            || !IsCurrentTranscriptionVisit(_speechTimelineVisit)
            || exact.HighestSamplePeakIndex() is not int index
            || _speechTimelineSection.Items.Count != exact.Sections.Count) return;
        _speechTimelineSection.SelectedIndex = index;
        ShowSpeechInterval();
    }

    private void ShowSpeechInterval()
    {
        int index = _speechTimelineSection.SelectedIndex;
        if (_savedSpeechTimeline is not { } exact || _speechTimelinePanel.Visibility != Visibility.Visible
            || !IsCurrentTranscriptionVisit(_speechTimelineVisit) || (uint)index >= (uint)exact.Sections.Count) return;
        SpeechPcmTimeline.Segment section = exact.Sections[index];
        _speechTimelineText.Text = section.PeakDbfs is double dbfs
            ? T($"Sample peak: {dbfs:0.0} dBFS.", $"Picco dei campioni: {dbfs:0.0} dBFS.")
            : T("Every PCM sample in this interval was zero.", "Tutti i campioni PCM in questo intervallo erano nulli.");
    }
}
