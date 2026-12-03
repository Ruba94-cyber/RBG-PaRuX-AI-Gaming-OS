namespace PaRuX.Server;

/// <summary>Linearizes inference admission with idle unload and deferred shutdown.</summary>
internal static class InferenceIdleAdmission
{
    internal static bool TryEnter(object loadGate, ref int inFlight, ref bool closed)
    {
        lock (loadGate)
        {
            if (closed) return false;
            Interlocked.Increment(ref inFlight);
            return true;
        }
    }

    /// <summary>True only for the one caller that now owns final cleanup.</summary>
    internal static bool ExitForShutdown(object loadGate, ref int inFlight, ref bool closed)
    {
        lock (loadGate) return Interlocked.Decrement(ref inFlight) == 0 && closed;
    }

    /// <summary>Closes new admission without waiting; true if this caller owns final cleanup.</summary>
    internal static bool Close(object loadGate, ref int inFlight, ref bool closed)
    {
        lock (loadGate)
        {
            if (closed) return false;
            Volatile.Write(ref closed, true);
            return inFlight == 0;
        }
    }
}
