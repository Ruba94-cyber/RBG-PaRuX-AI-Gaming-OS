using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>System-wide dictation rules (pure logic) and a static guard that the dictation code never installs a keyboard hook.</summary>
public sealed class SystemDictationPolicyTests
{
    [Theory]
    [InlineData(false, false, false, false, true, DictationRefusal.Disabled)]
    [InlineData(true, true, false, false, true, DictationRefusal.Gaming)]
    [InlineData(true, false, false, true, true, DictationRefusal.Busy)]
    [InlineData(true, false, false, false, false, DictationRefusal.NoTarget)]
    [InlineData(true, false, true, false, true, DictationRefusal.OwnWindowActive)]
    [InlineData(true, false, false, false, true, DictationRefusal.None)]
    public void Start_is_allowed_only_when_enabled_outside_gaming_with_another_window_in_front(
        bool enabled, bool gaming, bool own, bool busy, bool target, DictationRefusal expected) =>
        Assert.Equal(expected, SystemDictationPolicy.CanStart(enabled, gaming, own, busy, target));

    [Fact]
    public void Every_refusal_has_a_message()
    {
        foreach (DictationRefusal r in Enum.GetValues<DictationRefusal>().Where(r => r != DictationRefusal.None))
            Assert.NotEmpty(SystemDictationPolicy.Describe(r));
    }

    [Fact]
    public void Text_never_contains_control_characters_so_it_cannot_press_enter_tab_or_a_shortcut()
    {
        string t = SystemDictationPolicy.PrepareText("hello\r\nworld\tnext\u001b[31m  line‮evil\0end", false);
        Assert.Equal("hello world next [31m lineevil end", t);
        Assert.DoesNotContain(t, c => char.IsControl(c));
        Assert.Equal(string.Empty, SystemDictationPolicy.PrepareText("   \n\t ", false));
        Assert.Equal(string.Empty, SystemDictationPolicy.PrepareText(null, true));
    }

    [Fact]
    public void Fillers_are_removed_only_when_asked_and_text_is_bounded()
    {
        Assert.Equal("Hello there", SystemDictationPolicy.PrepareText("Um, hello there", true));
        Assert.Equal("Um, hello there", SystemDictationPolicy.PrepareText("Um, hello there", false));
        string big = SystemDictationPolicy.PrepareText(new string('a', 10_000), false);
        Assert.Equal(SystemDictationPolicy.MaxInsertCharacters, big.Length);
    }

    [Fact]
    public void Batches_never_split_a_surrogate_pair_and_reassemble_exactly()
    {
        string text = string.Concat(Enumerable.Repeat("a\U0001F600", 120)); // 3 UTF-16 units per repetition
        IReadOnlyList<string> batches = SystemDictationPolicy.Batches(text, 7);
        Assert.Equal(text, string.Concat(batches));
        Assert.All(batches, b => { Assert.False(char.IsHighSurrogate(b[^1])); Assert.True(b.Length <= 7); });
        Assert.Empty(SystemDictationPolicy.Batches(string.Empty));
    }

    [Fact]
    public void Text_is_typed_only_while_the_original_window_is_still_in_front()
    {
        Assert.True(SystemDictationPolicy.TargetStillActive(1234, 1234));
        Assert.False(SystemDictationPolicy.TargetStillActive(1234, 5678));
        Assert.False(SystemDictationPolicy.TargetStillActive(0, 0));
    }

    [Theory]
    [InlineData(true, true, false, 44L, 8u, "Cancelled")]
    [InlineData(false, false, false, 44L, 8u, "Disabled")]
    [InlineData(false, true, true, 44L, 8u, "Gaming")]
    [InlineData(false, true, false, 45L, 8u, "TargetChanged")]
    [InlineData(false, true, false, 44L, 9u, "TargetChanged")]
    [InlineData(false, true, false, 44L, 0u, "TargetChanged")]
    [InlineData(false, true, false, 44L, 8u, "None")]
    public void Late_voice_output_admits_only_a_still_enabled_original_window_process(
        bool cancelled, bool enabled, bool gaming, long hwnd, uint pid, string expected)
    {
        int calls = 0;
        DictationDelivery result = SystemDictationPolicy.Deliver("recognized text",
            () => SystemDictationPolicy.CheckDelivery(cancelled, enabled, gaming, 44L, 8, hwnd, pid),
            input => { calls++; return (uint)input.Length * 2; });
        Assert.Equal(expected, result.Block.ToString());
        Assert.Equal(expected == "None" ? 1 : 0, calls);
        Assert.Equal(calls == 1, result.AnyInputAccepted);
    }

    [Theory]
    [InlineData("foreground", "TargetChanged", true)]
    [InlineData("cancelled", "Cancelled", true)]
    [InlineData("gaming", "Gaming", true)]
    [InlineData("disabled", "Disabled", true)]
    [InlineData("partial", "InputIncomplete", true)]
    [InlineData("not-accepted", "InputIncomplete", false)]
    public void Interrupted_dictation_reports_accepted_input_and_never_sends_later_batches(
        string interrupt, string expected, bool anyAccepted)
    {
        int calls = 0;
        string text = new('a', SystemDictationPolicy.BatchCharacters * 3);
        DictationDelivery result = SystemDictationPolicy.Deliver(text, () =>
            SystemDictationPolicy.CheckDelivery(calls > 0 && interrupt == "cancelled",
                calls == 0 || interrupt != "disabled", calls > 0 && interrupt == "gaming",
                44, 8, calls > 0 && interrupt == "foreground" ? 45 : 44, 8), input =>
        {
            calls++;
            return interrupt == "partial" ? 1u : interrupt == "not-accepted" ? 0u : (uint)input.Length * 2;
        });
        Assert.Equal(expected, result.Block.ToString());
        Assert.Equal(anyAccepted, result.AnyInputAccepted);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("too-short")]
    public async Task Earlier_teardown_cannot_hide_or_replace_a_new_listening_indicator(string completion)
    {
        var fence = new DictationIndicatorFence();
        long first = fence.Begin();
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string indicator = "first listening";
        async Task FinishEarlierAsync()
        {
            await stopped.Task;
            if (fence.TryIssue(first) is { } ticket && fence.IsCurrent(ticket))
                indicator = completion == "cancel" ? "hidden" : "too short";
        }
        Task pending = FinishEarlierAsync();

        long second = fence.Begin();
        DictationIndicatorFence.Ticket next = fence.TryIssue(second)!.Value;
        Assert.True(fence.IsCurrent(next));
        indicator = "second listening";
        stopped.SetResult(true);
        await pending;
        Assert.Equal("second listening", indicator);
        Assert.True(fence.IsCurrent(next));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Earlier_delayed_notice_cannot_hide_newer_idle_notice(bool newAttempt)
    {
        var fence = new DictationIndicatorFence();
        long attempt = fence.Begin();
        DictationIndicatorFence.Ticket olderNotice = fence.TryIssue(attempt)!.Value;
        long newer = newAttempt ? fence.Begin() : attempt;
        DictationIndicatorFence.Ticket newerNotice = fence.TryIssue(newer)!.Value;
        Assert.False(fence.IsCurrent(olderNotice));
        Assert.True(fence.IsCurrent(newerNotice));
    }

    [Fact]
    public void Disposing_retires_queued_show_hide_and_late_transcription_notice()
    {
        var fence = new DictationIndicatorFence();
        long attempt = fence.Begin();
        DictationIndicatorFence.Ticket queuedShow = fence.TryIssue(attempt)!.Value;
        Assert.True(fence.IsCurrent(queuedShow));
        fence.Retire();
        Assert.False(fence.IsCurrent(queuedShow));
        Assert.False(fence.IsCurrent(attempt));
        Assert.Null(fence.TryIssue(attempt));
        Assert.Equal(0, fence.Begin());
    }

    [Fact]
    public void Disable_and_dispose_stop_the_owned_recorder_and_deferred_cleanup_is_fenced()
    {
        string source = File.ReadAllText(Path.Combine(FindServicesDir(), "SystemDictationService.cs"))
            .ReplaceLineEndings("\n");
        Assert.Contains("_hotkey.Unregister();\n                _ = CancelAsync();", source, StringComparison.Ordinal);
        Assert.Contains("if (_session.Cancel()) _ = DiscardRecorderAsync();", source, StringComparison.Ordinal);
        Assert.Contains("_presentation.Retire();", source, StringComparison.Ordinal);
        Assert.Contains("await DiscardRecorderAsync();\n                Notice(attempt,", source, StringComparison.Ordinal);
        Assert.Contains("await DiscardRecorderAsync(); }\n            HideIndicator(attempt);", source, StringComparison.Ordinal);
        Assert.Contains("if (_session.Phase == VoiceRecordingPhase.Idle && _presentation.IsCurrent(ticket))", source, StringComparison.Ordinal);
        Assert.Contains("if (!_presentation.IsCurrent(ticket)) return;", source, StringComparison.Ordinal);
        Assert.Contains("if (_presentation.IsCurrent(ticket)) _indicator?.Hide();", source, StringComparison.Ordinal);
    }

    [Fact]
    public void The_desktop_handler_checks_the_original_token_after_local_transcription_before_batch_delivery()
    {
        string source = File.ReadAllText(Path.Combine(FindServicesDir(), "SystemDictationService.cs"))
            .ReplaceLineEndings("\n");
        int local = source.IndexOf("await SpeechClient.Current.TranscribeAsync", StringComparison.Ordinal);
        int cancelled = source.IndexOf("ct.ThrowIfCancellationRequested();", local, StringComparison.Ordinal);
        int dispatch = source.IndexOf("SystemDictationPolicy.Deliver(text", local, StringComparison.Ordinal);
        int release = source.IndexOf("_session.Finish();", local, StringComparison.Ordinal);
        Assert.True(local >= 0 && cancelled > local && dispatch > cancelled && release > dispatch);
        Assert.Contains("CheckDelivery(ct.IsCancellationRequested || !ReferenceEquals(_cts, owner)", source);
        Assert.Contains("target.ToInt64(), targetProcess", source);
        int ready = source.IndexOf("DictationDeliveryBlock readiness = CheckTarget();", StringComparison.Ordinal);
        Assert.True(ready >= 0 && ready < local);
    }

    [Fact]
    public void The_dictation_sources_install_no_keyboard_hook_and_read_no_key_state()
    {
        string dir = FindServicesDir();
        foreach (string file in new[] { "SystemDictationPolicy.cs", "SystemDictationService.cs" })
        {
            string path = Path.Combine(dir, file);
            Assert.True(File.Exists(path), path);
            string code = File.ReadAllText(path);
            foreach (string forbidden in new[] { "SetWindowsHookEx", "GetAsyncKeyState", "GetKeyState", "GetKeyboardState", "RegisterRawInputDevices", "GetRawInputData", "WH_KEYBOARD" })
                Assert.DoesNotContain(forbidden, code);
        }
        Assert.Contains("RegisterHotKey", File.ReadAllText(Path.Combine(dir, "HotkeyService.cs")));
    }

    private static string FindServicesDir()
    {
        string? d = AppContext.BaseDirectory;
        while (d != null && !Directory.Exists(Path.Combine(d, "src", "PaRuX.App", "Services"))) d = Path.GetDirectoryName(d);
        return Path.Combine(d ?? throw new DirectoryNotFoundException("repository root"), "src", "PaRuX.App", "Services");
    }
}
