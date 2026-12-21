using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateImageDraftTests
{
    private static CreateImagePreference Preference(long revision = 2, string lane = "Standard", string file = "one.safetensors") =>
        new(revision, lane, file, "image.json", "fixture", false, null, false, "Automatic", false);

    [Fact]
    public void The_image_recipe_is_frozen_and_uses_fresh_ordered_lora_instances()
    {
        List<MediaLoraSelection> slots = [new() { Name = "first", Strength = 0.6 }, new() { Name = "second", Strength = 0.3 }];
        var draft = new CreateImageDraft(7, 9, Preference(), "prompt", "negative", 832, 480, 9007199254740993, true, slots);
        slots[0].Name = "unreviewed";
        slots.Reverse();
        var request = new MediaJobRequest();
        draft.Apply(request);
        Assert.True(draft.Enhance);
        Assert.Equal(("prompt", "negative", 832, 480, 9007199254740993L),
            (request.Prompt, request.NegativePrompt, request.Width, request.Height, request.Seed));
        Assert.Collection(request.Loras!,
            lora => Assert.Equal(("first", 0.6), (lora.Name, lora.Strength)),
            lora => Assert.Equal(("second", 0.3), (lora.Name, lora.Strength)));
        request.Loras![0].Name = "changed";
        draft.Apply(request);
        Assert.Equal("first", request.Loras![0].Name);
        Assert.Null(request.MediaModelId); // The visible selection is not a new Core pin.
    }

    [Theory]
    [InlineData(7, 9, 2, "Standard", "one.safetensors", true)]
    [InlineData(8, 9, 2, "Standard", "one.safetensors", false)]
    [InlineData(7, 10, 2, "Standard", "one.safetensors", false)]
    [InlineData(7, 9, 3, "Standard", "one.safetensors", false)]
    [InlineData(7, 9, 2, "Automatic", "one.safetensors", false)]
    [InlineData(7, 9, 2, "Standard", "two.safetensors", false)]
    [InlineData(7, 9, null, "Standard", "one.safetensors", false)]
    public void Only_the_exact_current_view_input_and_observed_image_preference_remain_eligible(
        long visit, long input, int? revision, string lane, string model, bool owns)
    {
        var draft = new CreateImageDraft(7, 9, Preference(), "prompt", null, 832, 480, -1, false, null);
        Assert.Equal(owns, draft.Owns(visit, input, revision.HasValue ? Preference(revision.Value, lane, model) : null));
    }

    [Fact]
    public async Task Repeated_image_preference_and_shared_lane_writes_do_not_revive_a_previous_choice()
    {
        string lane = "Standard", file = "one.safetensors";
        var refresh = new CreateMediaModelRefresh(_ => Task.FromResult(new MediaLaneStatus { Lane = lane }),
            _ => Task.FromResult(new List<MediaCheckpointStatus>
            {
                new() { Type = "image", CurrentFile = file, Template = "fixture.json" }
            }), () => { });
        Assert.Null(refresh.ReadImagePreference());
        refresh.Observe(true);
        var original = Assert.IsType<CreateImagePreference>(refresh.ReadImagePreference());

        await refresh.MutateAsync(() => Task.CompletedTask, _ => Assert.Fail(), affectsVideoPreference: true);
        Assert.Equal(original, refresh.ReadImagePreference()); // unrelated video change

        await refresh.MutateAsync(() =>
        {
            Assert.Null(refresh.ReadImagePreference()); // ambiguous while writing
            file = "two.safetensors";
            return Task.FromException(new InvalidOperationException("ambiguous response"));
        }, _ => { }, affectsImagePreference: true);
        Assert.Equal("two.safetensors", refresh.ReadImagePreference()!.CurrentFile);
        await refresh.MutateAsync(() => { file = "one.safetensors"; return Task.CompletedTask; },
            _ => Assert.Fail(), affectsImagePreference: true);
        var restored = Assert.IsType<CreateImagePreference>(refresh.ReadImagePreference());
        Assert.NotEqual(original, restored);
        Assert.Equal(original.CurrentFile, restored.CurrentFile);

        await refresh.MutateAsync(() => { lane = "Automatic"; return Task.CompletedTask; },
            _ => Assert.Fail(), affectsVideoPreference: true, affectsImagePreference: true);
        Assert.Equal("Automatic", refresh.ReadImagePreference()!.Lane);
        Assert.NotEqual(restored, refresh.ReadImagePreference());
        refresh.Observe(false);
        Assert.Null(refresh.ReadImagePreference());
        refresh.Observe(true);
        Assert.NotEqual(restored, refresh.ReadImagePreference());
    }

    [Theory]
    [InlineData("missing-model")]
    [InlineData("duplicate-model")]
    [InlineData("missing-lane")]
    [InlineData("missing-pinned-file")]
    [InlineData("route-refused")]
    public void Missing_or_ambiguous_initial_image_inventory_cannot_admit_a_job(string scenario)
    {
        var route = new MediaCheckpointStatus { Type = "image", CurrentFile = "fixture.safetensors", Template = "fixture.json" };
        if (scenario == "missing-pinned-file") route.IsCheckpointPinned = true;
        if (scenario == "route-refused") route.RoutingRefusalCode = "unavailable";
        List<MediaCheckpointStatus> models = scenario switch
        {
            "missing-model" => [],
            "duplicate-model" => [route, route],
            _ => [route]
        };
        var refresh = new CreateMediaModelRefresh(
            _ => Task.FromResult(new MediaLaneStatus { Lane = scenario == "missing-lane" ? "unknown" : "Standard" }),
            _ => Task.FromResult(models), () => { });
        refresh.Observe(true);
        Assert.Null(refresh.ReadImagePreference());
    }
}
