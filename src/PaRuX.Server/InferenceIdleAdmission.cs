namespace PaRuX.Server;

/// <summary>Linearizes taking an inference lease against the owning model's idle-unload check.</summary>
internal static class InferenceIdleAdmission
{
    internal static void Enter(object loadGate, ref int inFlight)
    {
        lock (loadGate) Interlocked.Increment(ref inFlight);
    }
}
