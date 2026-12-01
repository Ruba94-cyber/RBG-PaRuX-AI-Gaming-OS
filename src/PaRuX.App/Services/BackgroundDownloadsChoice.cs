namespace PaRuX.Services
{
    /// <summary>What the first-run question and the Settings switch show for background runtime downloads.</summary>
    public sealed record BackgroundDownloadsChoiceView(
        bool IsOn, bool CanChange,
        string TitleEn, string TitleIt,
        string ExplanationEn, string ExplanationIt,
        string StateEn, string StateIt);

    /// <summary>
    /// One wording and one rule for both places that ask: the first-run component step and Settings > Automatic checks. The safe default is
    /// OFF (nothing downloads or phones a catalog without a yes), and Corporate is always OFF and cannot be changed. The server stays the
    /// authority (it stamps the consent time and re-normalises Corporate to off); this only decides what the UI shows and sends.
    /// </summary>
    public static class BackgroundDownloadsChoice
    {
        public const bool DefaultOn = false;

        public const string TitleEn = "Keep runtimes up to date in the background";
        public const string TitleIt = "Mantieni i runtime aggiornati in background";

        public const string ExplanationEn =
            "If you turn this on, PaRuX may check runtime catalogs (for example the llama.cpp releases) and download newer builds of the runtimes it manages for you, while you are not using it. "
            + "With Automatic checks and Internet enabled, PaRuX may also refresh no-download model/media metadata so suggestions stay current; it never downloads models, never touches software you manage yourself, and never runs during Gaming. Off by default for runtime downloads; you can change it any time in Settings > Automatic checks.";

        public const string ExplanationIt =
            "Se lo attivi, PaRuX può consultare i cataloghi dei runtime (ad esempio le release di llama.cpp) e scaricare versioni più recenti dei runtime che gestisce per te, quando non lo stai usando. "
            + "Con Controlli automatici e Internet attivi può inoltre aggiornare i soli metadati dei modelli/media, senza scaricare file, per mantenere attuali i suggerimenti; non scarica mai modelli, non tocca il software che gestisci tu e non parte durante il Gaming. Spento per impostazione predefinita per i download dei runtime; puoi cambiarlo quando vuoi in Impostazioni > Controlli automatici.";

        public const string CorporateEn = "Corporate mode is offline: background downloads and online checks are always off.";
        public const string CorporateIt = "La modalità Corporate è offline: download in background e controlli online sono sempre spenti.";

        public static BackgroundDownloadsChoiceView Build(bool currentlyOn, bool corporate)
        {
            bool on = !corporate && currentlyOn;
            return new BackgroundDownloadsChoiceView(
                on, !corporate, TitleEn, TitleIt,
                corporate ? CorporateEn + " " + ExplanationEn : ExplanationEn,
                corporate ? CorporateIt + " " + ExplanationIt : ExplanationIt,
                on ? "On: PaRuX may check runtime catalogs and download runtime updates in the background; model/media metadata may refresh separately without downloads." : "Off: runtime downloads and checks are off; no-download model/media metadata may still refresh while Automatic checks and Internet are enabled.",
                on ? "Attivo: PaRuX può consultare i cataloghi dei runtime e scaricare aggiornamenti in background; i metadati modelli/media possono aggiornarsi separatamente senza download." : "Spento: download e controlli dei runtime sono disattivati; i soli metadati modelli/media possono comunque aggiornarsi con Controlli automatici e Internet attivi.");
        }

        /// <summary>The value to send to the server for a toggle position: Corporate can only ever send false.</summary>
        public static bool Requested(bool toggleOn, bool corporate) => !corporate && toggleOn;
    }
}
