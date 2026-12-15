using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PaRuX.Models;

namespace PaRuX.Services
{
    /// <summary>
    /// Opt-in dictation outside the chat box. One registered key combination toggles it (press to start, press again or use Cancel on the
    /// indicator to stop); there is no keyboard hook and no key state is read. While recording a small always-on-top indicator is visible
    /// and never takes focus. The speech is transcribed by the local engine; the text is typed into the window that was in front when you
    /// started, as Unicode characters only (no shortcuts). If the target changes, no further batch is sent and the indicator reports the interruption.
    /// Refused during Gaming Mode and while PaRuX itself is in front.
    /// </summary>
    public sealed class SystemDictationService : IDisposable
    {
        private const int DictationHotkeyId = 0xA17F;
        public static SystemDictationService Current { get; } = new SystemDictationService();

        private readonly HotkeyService _hotkey = new HotkeyService(DictationHotkeyId);
        private readonly VoiceRecordingSession _session = new VoiceRecordingSession();
        private bool _starting;
        private readonly DictationIndicatorFence _presentation = new();
        private MicrophoneRecorder? _recorder;
        private CancellationTokenSource? _cts;
        private IntPtr _ownWindow;
        private IntPtr _target;
        private uint _targetProcess;
        private DictationIndicator? _indicator;
        private Microsoft.UI.Dispatching.DispatcherQueue? _ui;
        private Timer? _limit;

        private SystemDictationService() { }

        public bool IsRegistered => _hotkey.IsRegistered;

        /// <summary>Attaches to the main window handle once. Registers the combination only while the setting is on.</summary>
        public void Attach(IntPtr mainWindow, Microsoft.UI.Dispatching.DispatcherQueue ui)
        {
            _ownWindow = mainWindow;
            _ui = ui;
            _hotkey.Attach(mainWindow);
            _hotkey.Pressed += () => _ = ToggleAsync();
            Apply();
        }

        /// <summary>(Re)reads the setting: unregisters when off, registers the chosen combination when on. Returns false if Windows refused it.</summary>
        public bool Apply()
        {
            AppSettings s = SettingsStore.Current.Data;
            if (!s.SystemDictationEnabled)
            {
                _hotkey.Unregister();
                _ = CancelAsync();
                return true;
            }
            return _hotkey.Register(s.SystemDictationHotkey);
        }

        private static bool GamingActive()
        {
            try { return File.Exists(AppPaths.GameMarkerFile); } catch (IOException) { return false; }
        }

        private async Task ToggleAsync()
        {
            if (_starting || _session.Phase == VoiceRecordingPhase.Transcribing) return;
            if (_session.Phase == VoiceRecordingPhase.Recording)
            {
                await StopAndInsertAsync(_presentation.CurrentAttempt);
                return;
            }
            long attempt = _presentation.Begin();
            if (attempt == 0) return;
            AppSettings s = SettingsStore.Current.Data;
            IntPtr fg = GetForegroundWindow();
            uint targetProcess = ForegroundProcess(fg);
            DictationRefusal refusal = SystemDictationPolicy.CanStart(s.SystemDictationEnabled, GamingActive(),
                fg == _ownWindow || targetProcess == (uint)Environment.ProcessId,
                _session.Phase != VoiceRecordingPhase.Idle, fg != IntPtr.Zero && targetProcess != 0);
            if (refusal != DictationRefusal.None) { Notice(attempt, SystemDictationPolicy.Describe(refusal), 5); return; }
            if (!_session.TryStart(DateTime.UtcNow)) return;
            _target = fg;
            _targetProcess = targetProcess;
            var owner = new CancellationTokenSource();
            _cts = owner;
            _starting = true;
            var recorder = new MicrophoneRecorder();
            bool adopted = false;
            try
            {
                await recorder.StartAsync();
                if (!_presentation.IsCurrent(attempt) || !ReferenceEquals(_cts, owner) || owner.IsCancellationRequested) return;
                _recorder = recorder;
                adopted = true;
                ShowIndicator(attempt, UiText.Pick("Listening… press the shortcut again to type", "In ascolto… premi di nuovo la scorciatoia per scrivere"), cancelable: true);
                _limit?.Dispose();
                _limit = new Timer(_ => _ui?.TryEnqueue(() =>
                {
                    if (_presentation.IsCurrent(attempt) && ReferenceEquals(_cts, owner) && !owner.IsCancellationRequested
                        && _session.Phase == VoiceRecordingPhase.Recording) _ = StopAndInsertAsync(attempt);
                }), null, SystemDictationPolicy.MaxRecording, Timeout.InfiniteTimeSpan);
            }
            catch (VoiceCaptureException ex)
            {
                if (ReferenceEquals(_cts, owner) && !owner.IsCancellationRequested) Notice(attempt, ex.Message, 6);
            }
            finally
            {
                if (!adopted)
                {
                    if (ReferenceEquals(_cts, owner))
                    {
                        _session.Cancel();
                        _cts = null;
                        owner.Dispose();
                    }
                    await recorder.CancelAsync();
                }
                _starting = false;
            }
        }

        private async Task StopAndInsertAsync(long attempt)
        {
            if (!_presentation.IsCurrent(attempt)) return;
            _limit?.Dispose(); _limit = null;
            if (_session.Stop(DateTime.UtcNow) != VoiceStopOutcome.Accepted)
            {
                await DiscardRecorderAsync();
                Notice(attempt, UiText.Pick("Too short, nothing was typed.", "Troppo breve, non è stato scritto nulla."), 3);
                return;
            }
            ShowIndicator(attempt, UiText.Pick("Transcribing locally…", "Trascrizione in locale…"), cancelable: true);
            CancellationTokenSource? owner = _cts;
            IntPtr target = _target;
            uint targetProcess = _targetProcess;
            MicrophoneRecorder? recorder = _recorder;
            _recorder = null;
            try
            {
                if (owner is null || recorder is null)
                {
                    NoticeDeliveryBlock(attempt, new(DictationDeliveryBlock.Cancelled, false));
                    return;
                }
                byte[] wav = await recorder.StopAsync();
                CancellationToken ct = owner.Token;
                ct.ThrowIfCancellationRequested();
                DictationDeliveryBlock readiness = CheckTarget();
                if (readiness != DictationDeliveryBlock.None)
                {
                    NoticeDeliveryBlock(attempt, new(readiness, false));
                    return;
                }
                var response = await SpeechClient.Current.TranscribeAsync(Convert.ToBase64String(wav), "dictation.wav", ct);
                // A cancelled or superseded local request can still return text.
                ct.ThrowIfCancellationRequested();
                string text = SystemDictationPolicy.PrepareText(response.Text, SettingsStore.Current.Data.DictationRemoveFillers);
                if (text.Length == 0)
                {
                    Notice(attempt, UiText.Pick("Nothing was heard, nothing was typed.", "Non si è sentito nulla, non è stato scritto nulla."), 4);
                    return;
                }

                DictationDelivery delivery = SystemDictationPolicy.Deliver(text, CheckTarget, TypeBatch);
                if (delivery.Block == DictationDeliveryBlock.None) HideIndicator(attempt);
                else NoticeDeliveryBlock(attempt, delivery);

                DictationDeliveryBlock CheckTarget()
                {
                    IntPtr current = GetForegroundWindow();
                    uint currentProcess = ForegroundProcess(current);
                    if (current != GetForegroundWindow()) current = IntPtr.Zero;
                    return SystemDictationPolicy.CheckDelivery(ct.IsCancellationRequested || !ReferenceEquals(_cts, owner)
                            || !_presentation.IsCurrent(attempt),
                        SettingsStore.Current.Data.SystemDictationEnabled, GamingActive(), target.ToInt64(), targetProcess,
                        current.ToInt64(), currentProcess);
                }
            }
            catch (OperationCanceledException) { NoticeDeliveryBlock(attempt, new(DictationDeliveryBlock.Cancelled, false)); }
            catch (Exception ex)
            {
                Log.Write("SystemDictation transcription failed: " + ex.GetType().Name);
                Notice(attempt, UiText.Pick("Local speech recognition could not complete.", "Il riconoscimento vocale locale non è riuscito a completare l’operazione."), 6);
            }
            finally
            {
                _session.Finish();
                if (ReferenceEquals(_cts, owner)) { _cts = null; owner?.Dispose(); }
            }
        }

        private void NoticeDeliveryBlock(long attempt, DictationDelivery delivery)
        {
            string reason = delivery.Block switch
            {
                DictationDeliveryBlock.Cancelled => UiText.Pick("Dictation cancelled.", "Dettatura annullata."),
                DictationDeliveryBlock.Disabled => SystemDictationPolicy.Describe(DictationRefusal.Disabled),
                DictationDeliveryBlock.Gaming => SystemDictationPolicy.Describe(DictationRefusal.Gaming),
                DictationDeliveryBlock.TargetChanged => UiText.Pick("The original window is no longer detected in front.", "La finestra originale non risulta più in primo piano."),
                _ => UiText.Pick("Windows did not accept the complete input.", "Windows non ha accettato tutto l’input.")
            };
            Notice(attempt, reason + (delivery.AnyInputAccepted
                ? UiText.Pick(" Windows accepted some input before the interruption. Check the target window.", "Windows ha accettato parte dell’input prima dell’interruzione. Controlla la finestra di destinazione.")
                : UiText.Pick(" Nothing was typed.", "Non è stato scritto nulla.")), 7);
        }

        private async Task DiscardRecorderAsync()
        {
            MicrophoneRecorder? recorder = _recorder;
            CancellationTokenSource? owner = _cts;
            _recorder = null;
            _cts = null;
            owner?.Dispose();
            try { if (recorder != null) await recorder.CancelAsync(); } catch (Exception) { }
        }

        /// <summary>Cancel from the indicator: discards the recording or the transcription, types nothing.</summary>
        private async Task CancelAsync()
        {
            long attempt = _presentation.CurrentAttempt;
            if (attempt == 0) return;
            _limit?.Dispose(); _limit = null;
            _cts?.Cancel();
            if (_session.Phase == VoiceRecordingPhase.Recording) { _session.Cancel(); await DiscardRecorderAsync(); }
            HideIndicator(attempt);
        }

        // ------------------------------------------------------------------ input (characters only)

        private static uint TypeBatch(string batch)
        {
            var inputs = new INPUT[batch.Length * 2];
            int n = 0;
            foreach (char c in batch)
            {
                inputs[n++] = Key(c, KEYEVENTF_UNICODE);
                inputs[n++] = Key(c, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP);
            }
            return SendInput((uint)n, inputs, Marshal.SizeOf<INPUT>());
        }

        private static INPUT Key(char c, uint flags) => new INPUT { type = 1, U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = c, dwFlags = flags } } };

        private static uint ForegroundProcess(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || GetWindowThreadProcessId(hwnd, out uint pid) == 0) return 0;
            return pid;
        }

        // ------------------------------------------------------------------ indicator

        private void Notice(long attempt, string message, int seconds)
        {
            if (ShowIndicator(attempt, message, cancelable: false) is not { } ticket) return;
            _ = Task.Delay(TimeSpan.FromSeconds(seconds)).ContinueWith(_ => _ui?.TryEnqueue(() =>
            {
                if (_session.Phase == VoiceRecordingPhase.Idle && _presentation.IsCurrent(ticket))
                    HideIndicator(attempt);
            }));
        }

        private DictationIndicatorFence.Ticket? ShowIndicator(long attempt, string message, bool cancelable)
        {
            if (_presentation.TryIssue(attempt) is not { } ticket) return null;
            void Do()
            {
                if (!_presentation.IsCurrent(ticket)) return;
                _indicator ??= new DictationIndicator(() => _ = CancelAsync());
                _indicator.Show(message, cancelable);
            }
            if (_ui == null || _ui.HasThreadAccess) Do(); else _ui.TryEnqueue(Do);
            return ticket;
        }

        private void HideIndicator(long attempt)
        {
            if (_presentation.TryIssue(attempt) is not { } ticket) return;
            void Do()
            {
                if (_presentation.IsCurrent(ticket)) _indicator?.Hide();
            }
            if (_ui == null || _ui.HasThreadAccess) Do(); else _ui.TryEnqueue(Do);
        }

        public void Dispose()
        {
            _presentation.Retire();
            _limit?.Dispose(); _limit = null;
            _cts?.Cancel();
            if (_session.Cancel()) _ = DiscardRecorderAsync();
            _hotkey.Dispose();
            _indicator?.Close();
        }

        /// <summary>A small always-on-top window shown whenever the microphone is in use for dictation. It is never activated, so the
        /// application you are typing into keeps the keyboard focus.</summary>
        private sealed class DictationIndicator
        {
            private readonly Window _window = new Window();
            private readonly TextBlock _text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 0, 8, 0) };
            private readonly Button _cancel = new Button { Content = UiText.Pick("Cancel", "Annulla"), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            private bool _styled;

            public DictationIndicator(Action cancel)
            {
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_text, "Dictation_Indicator_Text");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(_cancel, "Dictation_Indicator_Cancel");
                _cancel.Click += (_, _) => cancel();
                var dot = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 12, Height = 12, Fill = new SolidColorBrush(Microsoft.UI.Colors.Red), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                var grid = new Grid { Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(240, 32, 32, 32)) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                _text.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
                Grid.SetColumn(_text, 1); Grid.SetColumn(_cancel, 2);
                grid.Children.Add(dot); grid.Children.Add(_text); grid.Children.Add(_cancel);
                _window.Content = grid;
            }

            public void Show(string message, bool cancelable)
            {
                _text.Text = message;
                _cancel.Visibility = cancelable ? Visibility.Visible : Visibility.Collapsed;
                IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(_window);
                AppWindow app = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
                if (!_styled)
                {
                    if (app.Presenter is OverlappedPresenter p) { p.IsAlwaysOnTop = true; p.IsResizable = false; p.IsMaximizable = false; p.IsMinimizable = false; p.SetBorderAndTitleBar(true, false); }
                    app.IsShownInSwitchers = false;
                    long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                    SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
                    _styled = true;
                }
                Windows.Graphics.RectInt32 work = DisplayArea.Primary.WorkArea;
                int w = 460, h = 64;
                app.MoveAndResize(new Windows.Graphics.RectInt32(work.X + (work.Width - w) / 2, work.Y + work.Height - h - 48, w, h));
                ShowWindow(hwnd, SW_SHOWNOACTIVATE);
            }

            public void Hide() => ShowWindow(WinRT.Interop.WindowNative.GetWindowHandle(_window), SW_HIDE);
            public void Close() { try { _window.Close(); } catch (Exception) { } }
        }

        // ------------------------------------------------------------------ Win32

        private const uint KEYEVENTF_UNICODE = 0x0004, KEYEVENTF_KEYUP = 0x0002;
        private const int GWL_EXSTYLE = -20, SW_HIDE = 0, SW_SHOWNOACTIVATE = 4;
        private const long WS_EX_NOACTIVATE = 0x08000000L, WS_EX_TOOLWINDOW = 0x00000080L;

        [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
        [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion U; }

        [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint n, INPUT[] inputs, int size);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);
    }
}
