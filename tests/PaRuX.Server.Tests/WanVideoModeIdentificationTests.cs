using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WanVideoModeIdentificationTests
{
    [Theory]
    [InlineData("Wan2.2-I2V-A14B-HighNoise", null)]
    [InlineData("wan2.2_s2v_14b_fp8", null)]
    [InlineData("Wan2.2 A14B Image to Video", null)]
    [InlineData("Wan2.2-A14B_Speech_To_Video_Fp8", null)]
    [InlineData("Wan2.2/Sound-to-Video-A14B", null)]
    [InlineData("Wan2.2.Audio.To.Video.A14B.gguf", null)]
    [InlineData("Wan2.2-A2V-A14B", null)]
    [InlineData("Wan2.2-A14B", "image-to-video")]
    [InlineData("Wan2.2-A14B", "  SPEECH-TO-VIDEO  ")]
    [InlineData("Wan2.2-A14B", "sound-to-video")]
    [InlineData("Wan2.2-A14B", "audio-to-video")]
    public void Refuses_explicit_Wan_14B_conditioning_outside_the_reviewed_T2V_graph(string hint, string? tag)
    {
        MediaFamilyDetection actual = MediaFamilyDetector.DetectByNameHint(hint, MediaCompanionRegistry.Shipped, tag);
        Assert.Null(actual.FamilyId);
        Assert.Contains("text-to-video experts only", actual.Reason);
    }

    [Theory]
    [InlineData("Wan2.2-T2V-A14B-HighNoise", "text-to-video", "wan2.2-14b")]
    [InlineData("Wan2.2-T2V-A14B-LowNoise", null, "wan2.2-14b")]
    [InlineData("Wan2.2-T2V-A14B-Text to Video", null, "wan2.2-14b")]
    [InlineData("Wan2.2-TI2V-5B", "image-to-video", "wan2.2-ti2v-5b")]
    [InlineData("Wan2.2-TI2V-5B", "text-to-video", "wan2.2-ti2v-5b")]
    [InlineData("ltx-video", "image-to-video", "ltx-video")]
    public void Preserves_reviewed_families(string hint, string? tag, string expected)
    {
        MediaFamilyDetection actual = MediaFamilyDetector.DetectByNameHint(hint, MediaCompanionRegistry.Shipped, tag);
        Assert.Equal(expected, actual.FamilyId);
    }

    [Theory]
    [InlineData("Wan2.2 A14B image-to-video", "weights.gguf")]
    [InlineData("Wan2.2", "Wan2.2-A14B-Sound-to-Video.gguf")]
    public void Refuses_same_misclassification_when_reading_a_GGUF_metadata_header(string modelName, string fileName)
    {
        string directory = Directory.CreateTempSubdirectory("parux-wan-mode-").FullName;
        try
        {
            string path = Path.Combine(directory, fileName);
            using (var file = new BinaryWriter(File.Create(path)))
            {
                file.Write("GGUF"u8);
                file.Write(3u);
                file.Write(1L);
                file.Write(1L);
                WriteGgufString(file, "general.name");
                file.Write(8u);
                WriteGgufString(file, modelName);
            }

            MediaFamilyDetection actual = MediaFamilyDetector.DetectFile(path, MediaCompanionRegistry.Shipped);
            Assert.Null(actual.FamilyId);
            Assert.Contains("text-to-video experts only", actual.Reason);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void WriteGgufString(BinaryWriter output, string text)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(text);
        output.Write((ulong)bytes.Length);
        output.Write(bytes);
    }
}
