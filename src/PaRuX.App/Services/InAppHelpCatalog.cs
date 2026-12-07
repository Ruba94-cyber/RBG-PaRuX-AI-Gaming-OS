using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace PaRuX.Services
{
    /// <summary>
    /// Represents an in-app help topic.
    /// </summary>
    public sealed class InAppHelpTopic
    {
        public string Id { get; }
        public string Title { get; }
        public string Category { get; }
        public string Summary { get; }
        public string Content { get; }
        public bool SupportsReplayTour { get; }
        public IReadOnlyList<string> Keywords { get; }

        public InAppHelpTopic(
            string id,
            string title,
            string category,
            string summary,
            string content,
            bool supportsReplayTour = false,
            IEnumerable<string>? keywords = null)
        {
            Id = id ?? throw new ArgumentNullException(nameof(id));
            Title = title ?? throw new ArgumentNullException(nameof(title));
            Category = category ?? "General";
            Summary = summary ?? string.Empty;
            Content = content ?? string.Empty;
            SupportsReplayTour = supportsReplayTour;
            Keywords = keywords != null ? keywords.ToList().AsReadOnly() : Array.Empty<string>();
        }
    }

    /// <summary>
    /// Pure in-app help and documentation catalog for RBG – PaRuX AI & Gaming OS.
    /// Provides structured guide topics, search, and markdown rendering.
    /// </summary>
    public sealed class InAppHelpCatalog
    {
        private static readonly Lazy<InAppHelpCatalog> _default = new(() => new InAppHelpCatalog(CreateDefaultTopics()));
        private static readonly Lazy<InAppHelpCatalog> _italian = new(() => new InAppHelpCatalog(CreateItalianTopics(), italian: true));
        public static InAppHelpCatalog Default => _default.Value;
        /// <summary>The same topics in Italian, with the same ids and keywords, so the Help dialog follows the UI language.</summary>
        public static InAppHelpCatalog Italian => _italian.Value;
        public static InAppHelpCatalog ForLanguage(bool italian) => italian ? Italian : Default;

        private readonly List<InAppHelpTopic> _topics;
        private readonly bool _italianText;

        public InAppHelpCatalog(IEnumerable<InAppHelpTopic> topics, bool italian = false)
        {
            _topics = topics != null ? new List<InAppHelpTopic>(topics) : new List<InAppHelpTopic>();
            _italianText = italian;
        }

        public IReadOnlyList<InAppHelpTopic> GetAllTopics() => _topics.AsReadOnly();

        public InAppHelpTopic? GetTopic(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            return _topics.FirstOrDefault(t => string.Equals(t.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        public IReadOnlyList<InAppHelpTopic> Search(string? query)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return GetAllTopics();
            }

            string term = query.Trim();
            return _topics
                .Where(t => t.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || t.Summary.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || t.Category.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || t.Keywords.Any(k => k.Contains(term, StringComparison.OrdinalIgnoreCase))
                    || t.Content.Contains(term, StringComparison.OrdinalIgnoreCase))
                .ToList()
                .AsReadOnly();
        }

        public string GenerateHelpSummaryMarkdown()
        {
            var sb = new StringBuilder();
            if (_italianText)
            {
                sb.AppendLine("# RBG – PaRuX AI & Gaming OS — Guida e visita guidata");
                sb.AppendLine();
                sb.AppendLine("Benvenuto in RBG – PaRuX AI & Gaming OS. Qui sotto trovi una guida alle funzioni principali e agli strumenti dell'app.");
                sb.AppendLine("Puoi rivedere la visita interattiva in qualsiasi momento con **Rivedi la visita guidata**.");
            }
            else
            {
                sb.AppendLine("# RBG – PaRuX AI & Gaming OS — Help & Guided Tour");
                sb.AppendLine();
                sb.AppendLine("Welcome to RBG – PaRuX AI & Gaming OS. Below is a guide to key features and in-app tools.");
                sb.AppendLine("You can replay the interactive tour at any time by selecting **Replay Guided Tour**.");
            }
            sb.AppendLine();

            var groups = _topics.GroupBy(t => t.Category);
            foreach (var group in groups)
            {
                sb.AppendLine($"## {group.Key}");
                sb.AppendLine();
                foreach (var topic in group)
                {
                    sb.AppendLine($"### {topic.Title}");
                    sb.AppendLine(topic.Content.Trim());
                    sb.AppendLine();
                }
            }

            return sb.ToString();
        }

        public string GenerateTopicMarkdown(string id)
        {
            InAppHelpTopic? topic = GetTopic(id);
            if (topic == null)
            {
                return $"# Topic Not Found\n\nNo in-app help topic with ID '{id}' was found.";
            }

            var sb = new StringBuilder();
            sb.AppendLine($"# {topic.Title}");
            sb.AppendLine($"*Category: {topic.Category}*");
            sb.AppendLine();
            sb.AppendLine(topic.Content.Trim());
            return sb.ToString();
        }

        private static List<InAppHelpTopic> CreateDefaultTopics()
        {
            return new List<InAppHelpTopic>
            {
                new(
                    id: "tour",
                    title: "Interactive Guided Tour",
                    category: "Getting Started",
                    summary: "Step-by-step walkthrough of the sidebar, workspace navigation, and model controls.",
                    content: "The guided tour walks you through the primary workspaces in PaRuX: Chat, Model Hub, "
                           + "Create, Projects, Settings, and the Simple vs Advanced interface mode switch.\n\n"
                           + "You can skip the tour at any step by clicking Skip or pressing Escape. "
                           + "To replay the walkthrough at any time, open Help and click 'Replay Guided Tour'.",
                    supportsReplayTour: true,
                    keywords: new[] { "tour", "walkthrough", "onboarding", "intro", "sidebar", "replay" }),

                new(
                    id: "first-start",
                    title: "First Start & Local Chat",
                    category: "Getting Started",
                    summary: "How on-device AI runs 100% privately on your machine without external cloud dependencies.",
                    content: "PaRuX runs entirely on your local PC through llama.cpp. Prompts and documents never leave "
                           + "your machine. You can select profiles (Auto, Standard, Uncensored) in the header. "
                           + "Chat history is stored locally in your app data folder.",
                    supportsReplayTour: false,
                    keywords: new[] { "chat", "local", "privacy", "llama", "profile", "prompts" }),

                new(
                    id: "model-hub",
                    title: "Model Hub & Hardware Fit",
                    category: "Models & Hardware",
                    summary: "Discovering and downloading GGUF models with automatic hardware fit classification.",
                    content: "Model Hub searches Hugging Face and evaluates whether models fit your hardware. "
                           + "Verdicts indicate:\n"
                           + "- **Fits**: Full GPU acceleration in VRAM.\n"
                           + "- **Tight**: Fits with partial CPU/RAM offload.\n"
                           + "- **Big**: Exceeds available memory; recommend smaller quantisation.\n\n"
                           + "Downloads support pause, resume, and integrity checks.",
                    supportsReplayTour: false,
                    keywords: new[] { "model hub", "download", "hugging face", "quant", "gguf", "hardware fit", "vram" }),

                new(
                    id: "workspaces",
                    title: "Simple & Advanced Interface Modes",
                    category: "Workspaces",
                    summary: "Switch between focused everyday creation and advanced orchestration tools.",
                    content: "Chat is the home workspace in PaRuX, listed first at the top of the sidebar and always "
                           + "one click away from any workspace. Returning to Chat keeps your open conversation and unsent draft intact.\n\n"
                           + "The Interface switch lets you toggle modes:\n"
                           + "- **Simple**: Focused on Chat, Create, Projects, and Model Hub.\n"
                           + "- **Advanced**: Unlocks Model Routing, Runtime Manager, Lifecycle Lab, Workflows, "
                           + "Tools & Automations, Observability, and Updates.\n\n"
                           + "Toggling the interface changes what is visible in the sidebar, never how PaRuX answers.",
                    supportsReplayTour: false,
                    keywords: new[] { "workspaces", "interface", "simple", "advanced", "sidebar", "tools", "runtime" }),

                new(
                    id: "shortcuts",
                    title: "Keyboard Shortcuts & Accessibility",
                    category: "Accessibility",
                    summary: "Keyboard navigation shortcuts, accessible automation IDs, and overlay dismissal.",
                    content: "Key keyboard shortcuts:\n"
                           + "- **Alt+H**: Return to Chat (Home workspace).\n"
                           + "- **Ctrl+N**: Start a new conversation.\n"
                           + "- **Escape**: Dismiss overlays, TeachingTips, and dialogs.\n"
                           + "- **? or Ctrl+F1**: Open Keyboard Shortcuts cheat sheet.\n"
                           + "- **Ctrl+Alt+Left / Right**: Navigate alternative branches in conversation history.\n\n"
                           + "All controls maintain stable AutomationIds for assistive technologies.",
                    supportsReplayTour: false,
                    keywords: new[] { "shortcuts", "keyboard", "escape", "accessibility", "automation" }),

                new(
                    id: "troubleshooting",
                    title: "Diagnostics & Troubleshooting",
                    category: "Diagnostics & Support",
                    summary: "Checking runtime health, port allocation, and error recovery guidance.",
                    content: "If local inference stops responding, check:\n"
                           + "1. **Runtime Workspace**: Verify llama-server or ComfyUI health and port allocation.\n"
                           + "2. **Settings**: View diagnostics and local log files.\n"
                           + "3. **Actionable Errors**: Error cards provide root cause and immediate recovery actions.",
                    supportsReplayTour: false,
                    keywords: new[] { "troubleshooting", "diagnostics", "recovery", "health", "ports", "logs", "error" })
            };
        }

        private static List<InAppHelpTopic> CreateItalianTopics()
        {
            // Same ids and English keywords as the default topics (search keeps working), plus Italian keywords.
            return new List<InAppHelpTopic>
            {
                new(
                    id: "tour",
                    title: "Visita guidata interattiva",
                    category: "Per iniziare",
                    summary: "Percorso passo passo nella barra laterale, nella navigazione tra le aree di lavoro e nei controlli dei modelli.",
                    content: "La visita guidata ti accompagna nelle aree di lavoro principali di PaRuX: Chat, Model Hub, "
                           + "Crea, Progetti, Impostazioni e il passaggio tra interfaccia Semplice e Avanzata.\n\n"
                           + "Puoi saltare la visita in qualsiasi passo con Salta o premendo Esc. "
                           + "Per rivederla in qualsiasi momento, apri la Guida e scegli 'Rivedi la visita guidata'.",
                    supportsReplayTour: true,
                    keywords: new[] { "tour", "walkthrough", "onboarding", "intro", "sidebar", "replay", "visita", "guida", "barra laterale" }),

                new(
                    id: "first-start",
                    title: "Primo avvio e chat locale",
                    category: "Per iniziare",
                    summary: "Come l'IA gira in modo privato sul tuo PC, senza dipendere dal cloud.",
                    content: "PaRuX funziona interamente sul tuo PC tramite llama.cpp. Le richieste e i documenti non lasciano "
                           + "mai il computer. Nell'intestazione puoi scegliere il profilo (Auto, Standard, Uncensored). "
                           + "La cronologia delle chat è salvata in locale nella cartella dati dell'app.",
                    supportsReplayTour: false,
                    keywords: new[] { "chat", "local", "privacy", "llama", "profile", "prompts", "locale", "profilo" }),

                new(
                    id: "model-hub",
                    title: "Model Hub e compatibilità hardware",
                    category: "Modelli e hardware",
                    summary: "Trovare e scaricare modelli GGUF con la valutazione automatica della compatibilità con il tuo hardware.",
                    content: "Model Hub cerca su Hugging Face e valuta se i modelli entrano nel tuo hardware. "
                           + "I verdetti indicano:\n"
                           + "- **Entra**: accelerazione GPU completa nella VRAM.\n"
                           + "- **Al limite**: entra spostando una parte su CPU e RAM.\n"
                           + "- **Troppo grande**: supera la memoria disponibile; meglio una quantizzazione più piccola.\n\n"
                           + "I download si possono mettere in pausa e riprendere, e l'integrità dei file viene verificata.",
                    supportsReplayTour: false,
                    keywords: new[] { "model hub", "download", "hugging face", "quant", "gguf", "hardware fit", "vram", "modelli", "scaricare" }),

                new(
                    id: "workspaces",
                    title: "Interfaccia Semplice e Avanzata",
                    category: "Aree di lavoro",
                    summary: "Passa dalla creazione di tutti i giorni agli strumenti avanzati.",
                    content: "Chat è l'area di lavoro principale di PaRuX: è la prima della barra laterale ed è sempre "
                           + "a un clic da ogni altra area. Tornando in Chat ritrovi la conversazione aperta e la bozza non inviata.\n\n"
                           + "Il selettore Interfaccia cambia modalità:\n"
                           + "- **Semplice**: Chat, Crea, Progetti e Model Hub.\n"
                           + "- **Avanzata**: aggiunge Instradamento modelli, Runtime Manager, Lifecycle Lab, Workflow, "
                           + "Strumenti e automazioni, Osservabilità e Aggiornamenti.\n\n"
                           + "Cambiare interfaccia cambia ciò che vedi nella barra laterale, mai il modo in cui PaRuX risponde.",
                    supportsReplayTour: false,
                    keywords: new[] { "workspaces", "interface", "simple", "advanced", "sidebar", "tools", "runtime", "interfaccia", "semplice", "avanzata" }),

                new(
                    id: "shortcuts",
                    title: "Scorciatoie da tastiera e accessibilità",
                    category: "Accessibilità",
                    summary: "Scorciatoie da tastiera, identificatori di automazione accessibili e chiusura dei pannelli.",
                    content: "Scorciatoie principali:\n"
                           + "- **Alt+H**: torna alla Chat (area principale).\n"
                           + "- **Ctrl+N**: nuova conversazione.\n"
                           + "- **Esc**: chiude pannelli, suggerimenti e finestre di dialogo.\n"
                           + "- **? o Ctrl+F1**: apre l'elenco delle scorciatoie da tastiera.\n"
                           + "- **Ctrl+Alt+Sinistra / Destra**: passa tra i rami alternativi della conversazione.\n\n"
                           + "Tutti i controlli hanno AutomationId stabili per le tecnologie assistive.",
                    supportsReplayTour: false,
                    keywords: new[] { "shortcuts", "keyboard", "escape", "accessibility", "automation", "scorciatoie", "tastiera", "accessibilità" }),

                new(
                    id: "troubleshooting",
                    title: "Diagnostica e risoluzione dei problemi",
                    category: "Diagnostica e supporto",
                    summary: "Controllo dello stato del runtime, delle porte e indicazioni per il ripristino dopo un errore.",
                    content: "Se l'IA locale smette di rispondere, controlla:\n"
                           + "1. **Runtime**: verifica lo stato di llama-server o ComfyUI e le porte assegnate.\n"
                           + "2. **Impostazioni**: consulta la diagnostica e i file di log locali.\n"
                           + "3. **Errori con azioni**: le schede di errore indicano la causa e come ripristinare subito.",
                    supportsReplayTour: false,
                    keywords: new[] { "troubleshooting", "diagnostics", "recovery", "health", "ports", "logs", "error", "diagnostica", "errore", "problemi" })
            };
        }
    }
}
