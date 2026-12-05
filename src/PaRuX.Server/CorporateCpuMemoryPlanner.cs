namespace PaRuX.Server;

/// <summary>
/// Chooses the largest safe context for the SAME Corporate CPU GGUF, never a
/// different model. A lower context reduces KV memory without tampering with
/// other Windows processes or raising a user's per-model system RAM ceiling.
/// This is a just-in-time launch decision; a concurrent OS memory change can
/// still make native allocation fail, which is reported separately.
/// </summary>
internal static class CorporateCpuMemoryPlanner
{
    internal const int NormalContextTokens = 4096;
    internal const int MinimumUsefulContextTokens = 2048;
    internal static readonly int[] CandidateContexts = [4096, 3072, 2048];

    /// <param name="Busy">Fits only by letting Windows page idle applications out: run it, with a plain-language warning.</param>
    /// <param name="Refusal">Why it does not fit (null when it fits or the cause is the classic free-memory shortfall).</param>
    internal sealed record Plan(int ContextTokens, double NeededMib, double AvailableMib, bool Fits,
        bool Busy = false, RuntimeMemoryBudget.CorporateAdmissionOutcome? Refusal = null)
    {
        public bool Reduced => Fits && ContextTokens < NormalContextTokens;
    }

    /// <summary>
    /// The bundled CPU engine memory-maps the GGUF (no --no-mmap / --mlock / --load-mode in
    /// <see cref="LocalAiProcessManager.BuildCorporateCpuArguments"/>), so weights are file-backed: they cost no commit
    /// charge and Windows may evict them, but every token reads them, so they stay in the hot working set. Only the rest
    /// (KV cache, compute buffers, runtime reserve) is private and commit-charged.
    /// </summary>
    internal static double MappedWeightsMib(string modelPath) => new FileInfo(modelPath).Length / 1048576d;

    internal static Plan ForModel(string modelPath, SystemRamSnapshot? ram, double maxSystemRamPercent,
        long reclaimableOwnedTextBytes = 0)
    {
        // Do not read a multi-GB model's metadata if Windows RAM could not be
        // measured in the first place. Fail closed with an actionable reason.
        if (ram?.IsValid != true)
            return new Plan(NormalContextTokens, 0, 0, false);
        return Select(ram, maxSystemRamPercent, reclaimableOwnedTextBytes,
            CpuFallbackAdmission.CreateContextEstimator(modelPath), MappedWeightsMib(modelPath));
    }

    /// <summary>Pure deterministic test seam; no Windows APIs or file access.</summary>
    internal static Plan Select(SystemRamSnapshot? ram, double maxSystemRamPercent,
        long reclaimableOwnedTextBytes, Func<int, double> estimateMib, double mappedWeightsMib = 0,
        double maximumFootprintMib = double.PositiveInfinity)
    {
        if (ram?.IsValid != true || !double.IsFinite(maxSystemRamPercent) ||
            maxSystemRamPercent is <= 0 or > 100 || !double.IsFinite(mappedWeightsMib) || mappedWeightsMib < 0 ||
            double.IsNaN(maximumFootprintMib) || maximumFootprintMib <= 0)
            return new Plan(NormalContextTokens, 0, 0, false);

        double comfortableMib = RuntimeMemoryBudget.CalculateCorporateAvailableBytes(
            ram, maxSystemRamPercent, reclaimableOwnedTextBytes) / 1048576d;
        Plan? firstBusy = null;
        RuntimeMemoryBudget.CorporateAdmission? last = null;
        double lastNeededMib = 0;
        foreach (int contextTokens in CandidateContexts)
        {
            double neededMib = estimateMib(contextTokens);
            if (!double.IsFinite(neededMib) || neededMib <= 0 || neededMib < mappedWeightsMib)
                return new Plan(NormalContextTokens, 0, comfortableMib, false);
            lastNeededMib = neededMib;
            // An optional device cap does not replace host RAM/commit admission.
            // A smaller context can fit both when the first one cannot.
            if (neededMib > maximumFootprintMib) continue;
            RuntimeMemoryBudget.CorporateAdmission verdict = RuntimeMemoryBudget.EvaluateCorporate(
                ram, maxSystemRamPercent, reclaimableOwnedTextBytes, neededMib - mappedWeightsMib, mappedWeightsMib);
            last = verdict;
            if (verdict.Outcome == RuntimeMemoryBudget.CorporateAdmissionOutcome.Admit)
                return new Plan(contextTokens, neededMib, verdict.AvailableMib, true);
            if (verdict.Busy) firstBusy ??= new Plan(contextTokens, neededMib, verdict.AvailableMib, true, Busy: true);
        }
        // A comfortable fit at a smaller context wins over a busy fit at a larger one only when the larger one is not
        // needed for the chat to work; the largest context that fits comfortably is returned above, otherwise the largest
        // busy one (never silently shrinking below what Windows can actually serve).
        if (firstBusy is not null) return firstBusy;
        return new Plan(MinimumUsefulContextTokens, lastNeededMib, last?.AvailableMib ?? comfortableMib, false,
            Refusal: last?.Outcome);
    }

    /// <summary>
    /// The CPU runtime itself releases its idle model state; shorten that wait
    /// when the *approved* headroom left after the selected model is small.
    /// This does not unload a model while it is answering and does not modify
    /// system apps, the RAM ceiling, or the selected GGUF.
    /// </summary>
    internal static int IdleUnloadSeconds(Plan plan)
    {
        if (!plan.Fits) return LocalAiProcessManager.CorporateIdleUnloadSeconds;
        // A busy PC: give the memory back quickly so the other applications are not paged out for long.
        if (plan.Busy) return 120;
        double remainingMib = Math.Max(0, plan.AvailableMib - plan.NeededMib);
        if (remainingMib < 768) return 120;
        if (remainingMib < 1536) return 180;
        return LocalAiProcessManager.CorporateIdleUnloadSeconds;
    }

    internal static HardwareFitEstimate? ToPreflightEstimate(Plan plan, SystemRamSnapshot ram, double maxSystemRamPercent) =>
        plan.NeededMib > 0
            ? new HardwareFitEstimate(plan.Fits, plan.NeededMib, plan.AvailableMib, null, plan.ContextTokens)
            {
                CorporatePreflightFailure = plan.Fits ? null : Shortfall(plan, ram, maxSystemRamPercent)
            }
            : null;

    internal static string Shortfall(Plan plan, SystemRamSnapshot? ram, double maxSystemRamPercent)
    {
        if (ram?.IsValid != true || plan.NeededMib <= 0)
            return "Corporate CPU memory availability could not be measured safely, or the model footprint is unknown. "
                + "Retry in Runtime Manager; no other application was stopped.";
        if (plan.Refusal == RuntimeMemoryBudget.CorporateAdmissionOutcome.RefuseCommit)
            return CorporateMemoryMessages.InsufficientCommit(ram);
        return DescribeShortfall(plan.NeededMib, plan.AvailableMib, ram, maxSystemRamPercent,
            plan.ContextTokens);
    }

    /// <summary>
    /// Explain the estimated footprint and the budget the caller actually evaluated.
    /// The non-adaptive caller need not assert a tested context size.
    /// </summary>
    internal static string DescribeShortfall(double neededMib, double availableMib, SystemRamSnapshot ram,
        double maxSystemRamPercent, int? contextTokens = null)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        double windowsAvailableGiB = ram.AvailableBytes / 1073741824d;
        double missingGiB = Math.Max(0.1, Math.Ceiling(Math.Max(0, neededMib - availableMib) / 1024d * 10d) / 10d);
        string contextNote = contextTokens is int tokens
            ? " (at the " + tokens.ToString(inv) + "-token context)"
            : string.Empty;
        string limitNote = maxSystemRamPercent < RuntimeMemoryBudget.CorporateDynamicFromPercent
            ? " The PaRuX profile caps total system RAM use at " + maxSystemRamPercent.ToString("0.#", inv) + "%."
            : string.Empty;
        return "Not enough available memory to start the local model. It needs about " + (neededMib / 1024d).ToString("0.0", inv)
            + " GB" + contextNote + "; PaRuX can use about " + (availableMib / 1024d).ToString("0.0", inv)
            + " GB under the current memory policy. Windows reports " + windowsAvailableGiB.ToString("0.0", inv) + " GB available."
            + limitNote + " The estimated shortfall is " + missingGiB.ToString("0.0", inv)
            + " GB. Close an application or browser tabs you do not need, then try again."
            + " PaRuX did not close any program and did not change the model.";
    }
}

/// <summary>Plain-language, bilingual (Italian / English) texts for the Corporate memory admission. No raw numbers jargon, always a next action.</summary>
internal static class CorporateMemoryMessages
{
    internal static string PreflightFailure(HardwareFitEstimate? fit)
    {
        if (fit?.CorporatePreflightFailure is { } measuredReason) return measuredReason;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return fit is null
            ? "Corporate CPU memory availability could not be measured; model load was refused. Check Runtime Manager and retry."
            : "Not enough free memory for CPU mode: this model needs about "
                + (fit.NeededMib / 1024d).ToString("0.0", inv)
                + " GB but PaRuX can use about " + (fit.AvailableMib / 1024d).ToString("0.0", inv)
                + " GB on this PC right now. Close a heavy program or choose a smaller installed model, then try again. No other program was stopped.";
    }

    internal const string BusyEnglish =
        "Your PC is busy; replies may be slower. PaRuX started the model anyway because Windows can make room by moving idle programs out of memory. No program was closed.";
    internal const string BusyItalian =
        "Il PC è molto occupato: le risposte potrebbero essere più lente. PaRuX ha avviato comunque il modello perché Windows può fare spazio spostando i programmi inattivi. Nessun programma è stato chiuso.";

    internal static string Busy => BusyItalian + " / " + BusyEnglish;

    /// <summary>The estimated private allocations plus the safety margin do not fit in the commit budget.</summary>
    internal static string InsufficientCommit(SystemRamSnapshot ram)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        double freeGiB = (ram.CommitAvailableBytes ?? 0UL) / 1073741824d;
        string free = freeGiB.ToString("0.0", inv);
        return "Not enough free memory to start the local model. Windows reports about " + free
            + " GB of commit capacity left (RAM and page file together), which does not leave enough room for the model's private allocations and PaRuX's safety margin. "
            + "Close a heavy program or some browser tabs, or ask IT to check the Windows page file, then try again. "
            + "PaRuX did not close any program. / "
            + "Memoria insufficiente per avviare il modello locale. Windows segnala circa " + free
            + " GB di capacità residua (RAM e file di paging): non bastano per la memoria privata del modello e il margine di sicurezza di PaRuX. "
            + "Chiudi un programma pesante o alcune schede del browser, oppure chiedi all'IT di verificare il file di paging di Windows, poi riprova. "
            + "PaRuX non ha chiuso alcun programma.";
    }
}
