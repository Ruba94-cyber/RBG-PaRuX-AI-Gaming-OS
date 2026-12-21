using System;

namespace PaRuX.Services
{
    /// <summary>
    /// An error we can show the user verbatim: already phrased for humans,
    /// not a raw PowerShell stack trace.
    /// </summary>
    public class LocalAiException : Exception
    {
        public LocalAiException(string message) : base(message) { }
    }

    internal sealed class GuidedTextWeightsQuotaRefusedException() : LocalAiException(English)
    {
        internal const string English =
            "The shared AI storage quota blocked this request before it was queued. Reduce managed storage or review a smaller model.";
        internal const string Italian =
            "La quota condivisa dello spazio IA ha bloccato questa richiesta prima della messa in coda. Riduci lo spazio gestito occupato o valuta un modello più piccolo.";
    }

    internal sealed class LocalTtsFilesUnavailableException()
        : LocalAiException("The selected local voice or its dependencies are unavailable.")
    {
    }

    internal sealed class LocalSttFilesUnavailableException()
        : LocalAiException("The compatible local speech-to-text files are unavailable.")
    {
    }

    /// <summary>A deterministic preflight rejection: Core confirmed that a Candidate evaluation
    /// did not start, so the UI must not reconcile it as an unknown in-flight job.</summary>
    public sealed class CandidateEvaluationStartRejectedException : LocalAiException
    {
        public string ErrorCode { get; }

        public CandidateEvaluationStartRejectedException(string errorCode)
            : base("Candidate evaluation was rejected before it started: " + errorCode)
        {
            ErrorCode = errorCode;
        }
    }
}
