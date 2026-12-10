using System;
using System.IO;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AutoSetupNvidiaRuntimeRegressionTests
{
    private static string Root()
    {
        DirectoryInfo? d = new(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "PaRuX.sln"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("PaRuX.sln not found.");
    }

    [Theory]
    [InlineData(true, "llama-server-cuda")]
    [InlineData(false, "llama-server-vulkan")]
    public void Automatic_setup_offers_cuda_before_vulkan_only_when_the_exact_install_is_advertised(bool nvidia, string expected)
    {
        AutoSetupRuntimeOffer offer = Assert.IsType<AutoSetupRuntimeOffer>(AutoSetupRuntimeSelection.Offer(
            [Installable("llama-server-vulkan"), Installable("llama-server-cuda")],
            active: null, nvidia: nvidia, executableDownloadsAllowed: true));
        Assert.Equal(expected, offer.ComponentId);
        Assert.True(offer.Required);
    }

    [Theory]
    [InlineData("skipped")]
    [InlineData("missing-row")]
    [InlineData("duplicate-row")]
    [InlineData("no-install-action")]
    [InlineData("configured-user-owned")]
    [InlineData("system-detected")]
    [InlineData("policy")]
    public void An_unavailable_or_nonmanaged_component_cannot_produce_a_runtime_install_offer(string reason)
    {
        ComponentStatus vulkan = Installable("llama-server-vulkan");
        ComponentStatus cuda = Installable("llama-server-cuda");
        var rows = new System.Collections.Generic.List<ComponentStatus> { vulkan, cuda };
        switch (reason)
        {
            case "skipped": cuda.Skipped = vulkan.Skipped = true; break;
            case "missing-row": rows.Clear(); break;
            case "duplicate-row":
                rows.Add(Installable(cuda.Id));
                rows.Add(Installable(vulkan.Id));
                break;
            case "no-install-action": cuda.Actions = vulkan.Actions = ["locate"]; break;
            case "configured-user-owned": cuda.Ownership = vulkan.Ownership = ComponentOwnership.USER_MANAGED; break;
            case "system-detected": cuda.Ownership = vulkan.Ownership = ComponentOwnership.SYSTEM_DETECTED; break;
        }

        Assert.Null(AutoSetupRuntimeSelection.Offer(rows, active: null, nvidia: true, executableDownloadsAllowed: reason != "policy"));
    }

    [Fact]
    public void An_nvidia_pc_can_offer_the_explicit_vulkan_fallback_when_cuda_was_skipped()
    {
        ComponentStatus vulkan = Installable("llama-server-vulkan");
        ComponentStatus cuda = Installable("llama-server-cuda");
        cuda.Skipped = true;
        var offer = Assert.IsType<AutoSetupRuntimeOffer>(AutoSetupRuntimeSelection.Offer(
            [vulkan, cuda], active: null, nvidia: true, executableDownloadsAllowed: true));
        Assert.Equal(vulkan.Id, offer.ComponentId);
        Assert.True(offer.Required);
        Assert.Null(AutoSetupRuntimeSelection.FindInstallable([cuda], cuda.Id));
    }

    [Fact]
    public void Managed_detected_runtime_may_keep_its_optional_accelerator_but_user_managed_stays_untouched()
    {
        ComponentStatus active = Installable("llama-server-vulkan");
        active.Detected = true;
        ComponentStatus cuda = Installable("llama-server-cuda");
        var offer = Assert.IsType<AutoSetupRuntimeOffer>(AutoSetupRuntimeSelection.Offer(
            [active, cuda], active, nvidia: true, executableDownloadsAllowed: true));
        Assert.False(offer.Required);
        Assert.Equal(cuda.Id, offer.ComponentId);
        active.Ownership = ComponentOwnership.USER_MANAGED;
        Assert.Null(AutoSetupRuntimeSelection.Offer([active, cuda], active, nvidia: true, executableDownloadsAllowed: true));
    }

    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("skip-after-review", false)]
    [InlineData("owner-runtime-before-queue", false)]
    [InlineData("requiredness-changed", false)]
    [InlineData("install-action-retired", false)]
    public void Runtime_offer_recheck_refuses_a_retired_confirmation(string scenario, bool allowed)
    {
        ComponentStatus vulkan = Installable("llama-server-vulkan");
        ComponentStatus cuda = Installable("llama-server-cuda");
        var offer = Assert.IsType<AutoSetupRuntimeOffer>(AutoSetupRuntimeSelection.Offer(
            [vulkan, cuda], active: null, nvidia: true, executableDownloadsAllowed: true));
        if (scenario == "skip-after-review") cuda.Skipped = true;
        if (scenario is "owner-runtime-before-queue" or "requiredness-changed") vulkan.Detected = true;
        if (scenario == "owner-runtime-before-queue") vulkan.Ownership = ComponentOwnership.USER_MANAGED;
        if (scenario == "install-action-retired") cuda.Actions = ["locate"];

        Assert.Equal(allowed, AutoSetupRuntimeSelection.InstallOfferStillCurrent([vulkan, cuda], offer,
            executableDownloadsAllowed: true));
    }

    private static ComponentStatus Installable(string id) =>
        new() { Id = id, DisplayName = id, Ownership = ComponentOwnership.PARUX_MANAGED, Actions = ["install", "locate"] };

    [Fact]
    public void Vulkan_launch_does_not_hardcode_the_first_adapter()
    {
        string source = File.ReadAllText(Path.Combine(Root(), "src", "PaRuX.Server", "RuntimeLaunchOptimizer.cs"));
        Assert.Contains("VulkanDeviceSelector.ChooseAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("profile.Device = \"Vulkan0\";", source, StringComparison.Ordinal);
    }
}
