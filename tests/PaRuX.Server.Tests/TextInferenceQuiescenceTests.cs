using System.Text.Json;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TextInferenceQuiescenceTests
{
    [Fact]
    public void Idle_slots_are_accepted_only_when_every_slot_reports_not_processing()
    {
        using JsonDocument document = JsonDocument.Parse(
            "[{\"id\":0,\"is_processing\":false},{\"id\":1,\"is_processing\":false}]");

        TextInferenceQuiescence.SlotProbe probe = TextInferenceQuiescence.ParseSlots(document.RootElement);

        Assert.Equal(TextInferenceQuiescence.SlotState.Idle, probe.State);
        Assert.Equal(2, probe.Slots);
        Assert.Equal(0, probe.Processing);
    }

    [Fact]
    public void Any_processing_slot_keeps_media_takeover_blocked()
    {
        using JsonDocument document = JsonDocument.Parse(
            "[{\"id\":0,\"is_processing\":false},{\"id\":1,\"is_processing\":true}]");

        TextInferenceQuiescence.SlotProbe probe = TextInferenceQuiescence.ParseSlots(document.RootElement);

        Assert.Equal(TextInferenceQuiescence.SlotState.Busy, probe.State);
        Assert.Equal(2, probe.Slots);
        Assert.Equal(1, probe.Processing);
    }

    [Theory]
    [InlineData("[{\"id\":0,\"is_processing\":false},{\"id\":1}]")]
    [InlineData("[null]")]
    [InlineData("[{\"id\":0,\"is_processing\":false},null]")]
    [InlineData("[{\"id\":0,\"is_processing\":true,\"is_processing\":false}]")]
    [InlineData("[{\"id\":0,\"is_processing\":true,\"is_\\u0070rocessing\":false}]")]
    [InlineData("[{\"id\":0,\"is_processing\":false},{\"id\":0,\"is_processing\":false}]")]
    [InlineData("[{\"id\":0,\"id\":1,\"is_processing\":false}]")]
    [InlineData("[{\"id\":-1,\"is_processing\":false}]")]
    [InlineData("[{\"id\":0,\"is_processing\":\"false\"}]")]
    public void Malformed_reported_slots_cannot_be_a_positive_idle_observation(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        TextInferenceQuiescence.SlotProbe probe = TextInferenceQuiescence.ParseSlots(document.RootElement);

        Assert.Equal(TextInferenceQuiescence.SlotState.Malformed, probe.State);
        Assert.True(probe.ServerResponded);
        Assert.Equal(0, probe.Slots);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    public void Unsupported_slot_shapes_do_not_supply_positive_idle_evidence(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);

        TextInferenceQuiescence.SlotProbe probe = TextInferenceQuiescence.ParseSlots(document.RootElement);

        Assert.Equal(TextInferenceQuiescence.SlotState.Unsupported, probe.State);
    }

    [Fact]
    public void Oversized_slot_table_has_no_partial_idle_evidence()
    {
        string json = "[" + string.Join(",", Enumerable.Range(0, 129).Select(id =>
            "{\"id\":" + id + ",\"is_processing\":false}")) + "]";
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Equal(TextInferenceQuiescence.SlotState.Malformed, TextInferenceQuiescence.ParseSlots(document.RootElement).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Idle_admission_distinguishes_malformed_from_unsupported_without_transport(bool malformed)
    {
        int fallbackCalls = 0;
        var state = malformed ? TextInferenceQuiescence.SlotState.Malformed : TextInferenceQuiescence.SlotState.Unsupported;
        Task Wait() => TextInferenceQuiescence.WaitForObservedIdleAsync(TimeSpan.FromSeconds(1),
            _ => Task.FromResult(new TextInferenceQuiescence.SlotProbe(state, 0, 0, ServerResponded: true)),
            _ => { fallbackCalls++; return Task.FromResult(false); }, () => false, CancellationToken.None);

        if (malformed)
            await Assert.ThrowsAsync<TextRuntimeStateUnavailableException>(Wait);
        else
            await Wait();
        Assert.Equal(malformed ? 0 : 1, fallbackCalls);
    }

    private static int FreePort()
    {
        using var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        return ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
    }

    [Fact]
    public async Task Unreachable_listener_owned_only_by_pid_zero_is_not_ours_and_does_not_block()
    {
        // Windows leaves orphaned listener rows with owning PID 0 behind a killed server. They cannot
        // be serving a chat, so refusing every later model load because of them was a bug.
        using IDisposable port = LocalAiPaths.UseTextPortForTests(FreePort());
        using IDisposable owners = TextInferenceQuiescence.OverrideListenerOwnersForTests(_ => new[] { 0 });

        TextInferenceQuiescence.SlotProbe probe = await TextInferenceQuiescence.ProbeAsync(CancellationToken.None);
        Assert.Equal(TextInferenceQuiescence.SlotState.TextServerAbsent, probe.State);
        await TextInferenceQuiescence.WaitForIdleAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
    }

    [Fact]
    public async Task Unreachable_listener_owned_by_a_live_process_fails_closed_with_a_typed_error()
    {
        using IDisposable port = LocalAiPaths.UseTextPortForTests(FreePort());
        using IDisposable owners = TextInferenceQuiescence.OverrideListenerOwnersForTests(_ => new[] { 4242 });
        using IDisposable names = TextInferenceQuiescence.OverrideProcessNamesForTests(_ => "llama-server");

        TextRuntimeStateUnavailableException error = await Assert.ThrowsAsync<TextRuntimeStateUnavailableException>(
            () => TextInferenceQuiescence.WaitForIdleAsync(TimeSpan.FromSeconds(2), CancellationToken.None));
        Assert.Contains("slot processing state", error.Message);
    }

    [Fact]
    public async Task Silent_foreign_app_on_the_text_port_is_not_a_runtime_and_does_not_block_a_cold_chat()
    {
        // Real finding 2026-11-30: a silent non-PaRuX listener on 1234 before the first launch made every chat 503.
        using IDisposable port = LocalAiPaths.UseTextPortForTests(FreePort());
        using IDisposable owners = TextInferenceQuiescence.OverrideListenerOwnersForTests(_ => new[] { 4242 });
        using IDisposable names = TextInferenceQuiescence.OverrideProcessNamesForTests(_ => "SomeVendorAgent");

        TextInferenceQuiescence.SlotProbe probe = await TextInferenceQuiescence.ProbeAsync(CancellationToken.None);
        Assert.Equal(TextInferenceQuiescence.SlotState.TextServerAbsent, probe.State);
        await TextInferenceQuiescence.WaitForIdleAsync(TimeSpan.FromSeconds(2), CancellationToken.None);
    }

    [Theory]
    [InlineData("llama-server")]
    [InlineData("koboldcpp_cu12")]
    [InlineData("python")]
    [InlineData(null)]
    public async Task Unreachable_runtime_like_or_unreadable_owner_still_fails_closed(string? name)
    {
        using IDisposable port = LocalAiPaths.UseTextPortForTests(FreePort());
        using IDisposable owners = TextInferenceQuiescence.OverrideListenerOwnersForTests(_ => new[] { 4242 });
        using IDisposable names = TextInferenceQuiescence.OverrideProcessNamesForTests(_ => name);

        await Assert.ThrowsAsync<TextRuntimeStateUnavailableException>(
            () => TextInferenceQuiescence.WaitForIdleAsync(TimeSpan.FromSeconds(2), CancellationToken.None));
    }

    [Fact]
    public async Task Unreadable_listener_table_stays_fail_closed()
    {
        using IDisposable port = LocalAiPaths.UseTextPortForTests(FreePort());
        using IDisposable owners = TextInferenceQuiescence.OverrideListenerOwnersForTests(
            _ => throw new InvalidOperationException("table unreadable"));

        TextInferenceQuiescence.SlotProbe probe = await TextInferenceQuiescence.ProbeAsync(CancellationToken.None);
        Assert.Equal(TextInferenceQuiescence.SlotState.Unsupported, probe.State);
    }
}
