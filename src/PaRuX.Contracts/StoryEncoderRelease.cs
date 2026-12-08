namespace PaRuX.Contracts;

/// <summary>Reviewed offline encoder for the Windows x64 story compositor. Independent of the Avatar install.</summary>
public static class StoryEncoderRelease
{
    // PyPI 0.8.2 Windows x64 artifact and publish attestation:
    // https://pypi.org/project/imageio-ffmpeg/0.8.2/#imageio_ffmpeg-0.8.2-py3-none-win_amd64.whl
    // Exact embedded FFmpeg build from the publisher's immutable release registry:
    // https://github.com/imageio/imageio-ffmpeg/blob/v0.8.2/tools/ffmpeg-sources.json
    public const string Version = "0.8.2";
    public const string PackageName = "imageio_ffmpeg-" + Version + "-py3-none-win_amd64.whl";
    public const long PackageBytes = 38_893_844;
    public const string PackageSha256 = "c5d528e1daa9c17c71d7a600c31e1a0983ca739a20dd014159b2b7431b0b1ea7";

    public const string BinaryMember = "imageio_ffmpeg/binaries/ffmpeg-win-x86_64-v9.0.2.exe";
    public const string RecordMember = "imageio_ffmpeg-" + Version + ".dist-info/RECORD";
    public const long BinaryBytes = 105_423_872;
    public const string BinarySha256 = "3256173f3f8bffd7df12227c68adf68025edb1832273a9530688a7bb1ed8edec";
}
