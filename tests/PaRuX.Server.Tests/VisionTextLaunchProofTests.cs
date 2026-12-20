using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VisionTextLaunchProofTests
{
    [Theory]
    [InlineData("exact", true)]
    [InlineData("two-projectors", false)]
    [InlineData("two-media-roots", false)]
    [InlineData("two-aliases", false)]
    [InlineData("two-models", false)]
    [InlineData("projector-interrupts-model-value", false)]
    [InlineData("extra-router", false)]
    [InlineData("alternate-flag", false)]
    [InlineData("foreign-host", false)]
    [InlineData("ambiguous-port", false)]
    [InlineData("missing-projector", false)]
    [InlineData("relative-projector", false)]
    [InlineData("environment-projector", false)]
    [InlineData("environment-model", false)]
    public void One_vision_launch_proves_only_its_exact_local_arguments(string scenario, bool accepted)
    {
        string model = Path.GetFullPath("fixtures/model.gguf");
        string projector = Path.GetFullPath("fixtures/projector.gguf");
        string media = Path.GetFullPath("fixtures/media");
        var args = new List<string> { "--model", model, "--mmproj", projector,
            "--alias", "local-coder", "--media-path", media, "--host", "127.0.0.1", "--port", "19070",
            "--image-min-tokens", "256", "--image-max-tokens", "256", "--ctx-size", "4096", "--jinja" };
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        switch (scenario)
        {
            case "two-projectors": args.AddRange(["--mmproj", projector]); break;
            case "two-media-roots": args.AddRange(["--media-path", media]); break;
            case "two-aliases": args.AddRange(["--alias", "other"]); break;
            case "two-models": args.AddRange(["--model", model]); break;
            case "projector-interrupts-model-value":
                args.RemoveAt(1);
                args.Insert(3, model);
                break;
            case "extra-router": args.AddRange(["--models-dir", media]); break;
            case "alternate-flag": args.Add("--mmproj=" + projector); break;
            case "foreign-host": args[args.IndexOf("--host") + 1] = "0.0.0.0"; break;
            case "ambiguous-port": args.AddRange(["--port", "19070"]); break;
            case "missing-projector": args.RemoveRange(args.IndexOf("--mmproj"), 2); break;
            case "relative-projector": args[args.IndexOf("--mmproj") + 1] = "projector.gguf"; break;
            case "environment-projector": environment["LLAMA_ARG_MMPROJ"] = projector; break;
            case "environment-model": environment["LLAMA_ARG_MODEL"] = model; break;
        }
        var proof = VisionTextLaunchProof.Capture("text-vulkan", args, environment);
        Assert.Equal(accepted, proof is not null);
        if (proof is not null)
        {
            Assert.Equal(new VisionTextLaunchProof(model, projector, "local-coder", 19070), proof);
            Assert.Null(TextLaunchDescriptor.Create("text-vulkan", args, environment).Descriptor);
        }
    }
}
