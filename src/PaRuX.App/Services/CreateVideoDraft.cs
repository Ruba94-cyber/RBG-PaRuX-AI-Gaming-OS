using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>The visible Create draft captured by one explicit Generate Video click.</summary>
internal readonly record struct CreateVideoDraft(
    long Visit, long Selection, long Revision, long PreferenceRevision, bool RequiresStartImage, string Prompt,
    int Width, int Height, double Seconds, int Fps, int Steps, long Seed)
{
    internal bool Owns(long visit, long selection, long revision, long? preferenceRevision, bool requiresStartImage) =>
        Visit == visit && Selection == selection && Revision == revision
        && PreferenceRevision == preferenceRevision && RequiresStartImage == requiresStartImage;

    internal void Apply(MediaJobRequest request)
    {
        request.Prompt = Prompt;
        request.Width = Width;
        request.Height = Height;
        request.DurationSeconds = Seconds;
        request.Fps = Fps;
        request.Steps = Steps;
        request.Seed = Seed;
    }
}
