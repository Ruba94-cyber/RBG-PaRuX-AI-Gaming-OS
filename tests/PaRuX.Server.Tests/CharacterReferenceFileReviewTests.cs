using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CharacterReferenceFileReviewTests
{
    private static readonly byte[] NeutralPng =
        Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jR8kAAAAASUVORK5CYII=");

    [Fact]
    public async Task Reopened_reference_set_reports_exact_match_changed_bytes_and_missing_slot_in_saved_order()
    {
        using var sandbox = new Sandbox();
        var owner = new Conversation();
        byte[] reviewedSecond = [..NeutralPng];
        reviewedSecond[^1] ^= 4;
        var valid = sandbox.Image("Lighthouse daytime.png", NeutralPng);
        var changed = sandbox.Image("Lighthouse twilight.png", reviewedSecond);
        byte[] reviewedThird = [..NeutralPng];
        reviewedThird[^1] ^= 16;
        var missing = sandbox.Image("Lighthouse study.png", reviewedThird);
        byte[] replacement = [..reviewedSecond];
        replacement[^2] ^= 8;
        File.WriteAllBytes(changed.LocalPath, replacement);
        File.Delete(missing.LocalPath);
        var thirdDigest = Digest(reviewedThird);
        owner.Messages.Add(Pin(owner, [valid, changed, missing], [Digest(NeutralPng), Digest(reviewedSecond), thirdDigest], 2));
        var loaded = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner))!;
        var pin = Assert.Single(loaded.Messages);
        string before = JsonSerializer.Serialize(loaded);
        var review = Assert.IsType<CharacterReferenceFileReview>(CharacterReferenceFileReview.Capture(loaded, pin, 1024));
        var results = Assert.IsAssignableFrom<IReadOnlyList<CharacterReferenceFileReview.Result>>(
            await review.CheckAsync(sandbox.Attachments, sandbox.Generated, () => true, default));
        Assert.Collection(results,
            item => Assert.Equal((1, "Lighthouse daytime.png", false, true), (item.Slot.Number, item.Slot.DisplayName, item.Slot.Active, item.Matched)),
            item => Assert.Equal((2, "Lighthouse twilight.png", true, false), (item.Slot.Number, item.Slot.DisplayName, item.Slot.Active, item.Matched)),
            item => Assert.Equal((3, "Lighthouse study.png", false, false), (item.Slot.Number, item.Slot.DisplayName, item.Slot.Active, item.Matched)));
        Assert.Equal(before, JsonSerializer.Serialize(loaded));
        Assert.Equal(NeutralPng, File.ReadAllBytes(valid.LocalPath));
        Assert.Equal(replacement, File.ReadAllBytes(changed.LocalPath));
        Assert.False(File.Exists(missing.LocalPath));
    }

    [Fact]
    public async Task Readback_refuses_even_an_exact_digest_from_outside_the_managed_roots()
    {
        using var sandbox = new Sandbox();
        var owner = new Conversation();
        var outside = sandbox.Image("../Not a safe display name.png", NeutralPng, managed: false);
        var pin = Pin(owner, [outside], [Digest(NeutralPng)], 1);
        owner.Messages.Add(pin);
        var review = Assert.IsType<CharacterReferenceFileReview>(CharacterReferenceFileReview.Capture(owner, pin, 1024));
        var result = Assert.Single((await review.CheckAsync(sandbox.Attachments, sandbox.Generated, () => true, default))!);
        Assert.False(result.Matched);
        Assert.Null(result.Slot.DisplayName);
    }

    [Theory]
    [InlineData("replace-same-pin")]
    [InlineData("duplicate-pin-object")]
    [InlineData("replace-same-attachment")]
    [InlineData("private")]
    [InlineData("foreign-owner")]
    [InlineData("clear")]
    [InlineData("cancel")]
    [InlineData("view-retired")]
    [InlineData("mutated-readback")]
    public async Task Only_the_exact_current_view_pin_and_slot_can_return_a_report(string scenario)
    {
        using var sandbox = new Sandbox();
        var owner = new Conversation();
        var image = sandbox.Image("Lighthouse.png", NeutralPng);
        var digest = Digest(NeutralPng);
        var pin = Pin(owner, [image], [digest], 1);
        owner.Messages.Add(pin);
        var review = Assert.IsType<CharacterReferenceFileReview>(CharacterReferenceFileReview.Capture(owner, pin, 1024));
        using var cts = new CancellationTokenSource();
        switch (scenario)
        {
            case "replace-same-pin":
                owner.Messages.Add(Pin(owner, [image], [digest], 1));
                break;
            case "duplicate-pin-object":
                owner.Messages.Add(pin);
                break;
            case "replace-same-attachment":
                pin.Attachments[0] = new()
                {
                    Id = image.Id, FileName = image.FileName, LocalPath = image.LocalPath,
                    SizeBytes = image.SizeBytes, MediaType = image.MediaType
                };
                break;
            case "private": owner.IsIncognito = true; break;
            case "foreign-owner": owner.Id = "another-chat"; break;
            case "clear":
                owner.Messages.Add(new() { Role = "user", CharacterReferenceAction = "clear", CharacterReferenceOwnerId = owner.Id });
                break;
            case "cancel": cts.Cancel(); break;
        }
        int observations = 0;
        bool Current()
        {
            observations++;
            // The fourth guard is the first after the checked file read.
            if (scenario == "mutated-readback" && observations == 4) image.FileName = "Changed.png";
            return scenario != "view-retired";
        }
        Assert.Null(await review.CheckAsync(sandbox.Attachments, sandbox.Generated, Current, cts.Token));
    }

    [Fact]
    public void The_button_is_on_the_existing_pin_row_and_never_opens_a_generation_or_persists_a_report()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.CharacterReferenceFileReview.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string chat = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.xaml.cs"));
        int begin = chat.IndexOf("private StackPanel BuildUserMessageActions(", StringComparison.Ordinal);
        int end = chat.IndexOf("private void ConfigureMessageCopy(", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        Assert.Contains("BuildCharacterReferenceFileReviewAction(message)", chat[begin..end], StringComparison.Ordinal);
        Assert.Contains("message.CharacterReferenceAction != ChatCharacterReferencePolicy.Pin", view, StringComparison.Ordinal);
        Assert.Contains("OwnsComposerVisit(owner, visit)", view, StringComparison.Ordinal);
        Assert.Contains("session.ConversationRevision == revision", view, StringComparison.Ordinal);
        Assert.Contains("results is null || !OwnsView() || !frozen.StillMatches()", view, StringComparison.Ordinal);
        Assert.DoesNotContain("HistoryStore.", view, StringComparison.Ordinal);
        Assert.DoesNotContain("SendAsync(", view, StringComparison.Ordinal);
        Assert.Contains("RegisterPropertyChangedCallback(VisibilityProperty", view, StringComparison.Ordinal);
        Assert.Contains("UnregisterPropertyChangedCallback(VisibilityProperty, callback)", view, StringComparison.Ordinal);
        Assert.Contains("button.Unloaded += RetireOnUnload", view, StringComparison.Ordinal);
        Assert.Contains("CharacterReferenceVisualInvalidated += RetireOnVisualInvalidation", view, StringComparison.Ordinal);
        Assert.Contains("report.Text = string.Empty", view, StringComparison.Ordinal);
        Assert.Contains("dialog.Content = null", view, StringComparison.Ordinal);
        Assert.Contains("SetMessageVisual(message, visuals)", chat, StringComparison.Ordinal);
        Assert.Contains("ResetMessageVisuals()", chat, StringComparison.Ordinal);
        string windowed = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.RenderWindow.cs"));
        Assert.Contains("ResetMessageVisuals()", windowed, StringComparison.Ordinal);
        Assert.DoesNotContain("_visuals.Clear()", windowed, StringComparison.Ordinal);
        Assert.DoesNotContain("_visuals.Clear()", chat, StringComparison.Ordinal);

    }

    [Theory]
    [InlineData("Check character reference 2.", 2)]
    [InlineData("Controlla il riferimento 2 del personaggio", 2)]
    [InlineData("Check character reference 0", 0)]
    [InlineData("What does ‘Check character reference 2’ do?", null)]
    [InlineData("Check character reference 2 and publish it", null)]
    public void Whole_message_requests_exactly_one_number(string command, int? number) =>
        Assert.Equal(number, CharacterReferenceFileReview.CheckReferenceNumber(command));

    [Fact]
    public async Task Numbered_read_verifies_only_one_inactive_slot_and_does_not_change_the_saved_set()
    {
        using var sandbox = new Sandbox();
        var owner = new Conversation();
        byte[] other = [..NeutralPng];
        other[^1] ^= 16;
        var active = sandbox.Image("Day.png", other);
        var selected = sandbox.Image("Night.png", NeutralPng);
        var pin = Pin(owner, [active, selected], [Digest(other), Digest(NeutralPng)], 1);
        owner.Messages.Add(pin);
        File.Delete(active.LocalPath);
        var frozen = Assert.IsType<CharacterReferenceFileReview>(CharacterReferenceFileReview.Capture(owner, pin, 1024));
        string before = JsonSerializer.Serialize(owner);
        int checks = 0;
        var result = Assert.Single((await frozen.CheckAsync(sandbox.Attachments, sandbox.Generated,
            () => { checks++; return true; }, default, 2))!);
        Assert.Equal((2, false, true), (result.Slot.Number, result.Slot.Active, result.Matched));
        Assert.Equal(6, checks); // Existing per-source pre/post guards run for one file only.
        Assert.Equal(before, JsonSerializer.Serialize(owner));
        Assert.Empty((await frozen.CheckAsync(sandbox.Attachments, sandbox.Generated, () => true, default, 3))!);

        other[^2] ^= 1;
        File.WriteAllBytes(selected.LocalPath, other); // same length, changed bytes
        Assert.False(Assert.Single((await frozen.CheckAsync(sandbox.Attachments, sandbox.Generated, () => true, default, 2))!).Matched);
    }

    [Fact]
    public async Task A_redirected_managed_ancestor_cannot_borrow_the_exact_saved_bytes()
    {
        if (OperatingSystem.IsWindows()) return; // Windows link admission requires an authorized native fixture.
        using var sandbox = new Sandbox();
        using var outside = new Sandbox();
        var owner = new Conversation();
        string bridge = Path.Combine(sandbox.Attachments, "redirect");
        Directory.CreateSymbolicLink(bridge, outside.Attachments);
        var image = outside.Image("Night.png", NeutralPng);
        image.LocalPath = Path.Combine(bridge, "deeper", Path.GetFileName(image.LocalPath));
        string physical = Path.Combine(outside.Attachments, "deeper");
        Directory.CreateDirectory(physical);
        File.WriteAllBytes(Path.Combine(physical, Path.GetFileName(image.LocalPath)), NeutralPng);
        var pin = Pin(owner, [image], [Digest(NeutralPng)], 1);
        owner.Messages.Add(pin);
        var frozen = Assert.IsType<CharacterReferenceFileReview>(CharacterReferenceFileReview.Capture(owner, pin, 1024));
        var result = Assert.Single((await frozen.CheckAsync(Path.GetDirectoryName(image.LocalPath)!,
            sandbox.Generated, () => true, default))!);
        Assert.False(result.Matched);
    }

    private static ChatMessage Pin(Conversation owner, ChatAttachment[] images, string[] digests, int selected) => new()
    {
        Role = "user", CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = "pin",
        CharacterReferenceDigest = digests[selected - 1], CharacterReferenceDigests = images.Length > 1 ? digests.ToList() : null,
        CharacterReferenceIndex = images.Length > 1 ? selected : null, Attachments = images.ToList()
    };

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private sealed class Sandbox : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-pin-check-" + Guid.NewGuid().ToString("N"));
        internal string Attachments => Path.Combine(_root, "attachments");
        internal string Generated => Path.Combine(_root, "generated");
        internal Sandbox()
        {
            Directory.CreateDirectory(Attachments);
            Directory.CreateDirectory(Generated);
        }

        internal ChatAttachment Image(string name, byte[] bytes, bool managed = true)
        {
            string path = Path.Combine(managed ? Attachments : _root, Guid.NewGuid().ToString("N") + ".png");
            File.WriteAllBytes(path, bytes);
            return new() { FileName = name, LocalPath = path, SizeBytes = bytes.Length, MediaType = "image/png" };
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
