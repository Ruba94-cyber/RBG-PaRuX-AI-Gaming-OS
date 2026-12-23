using System;
using System.Collections.Generic;

namespace PaRuX.Services;

/// <summary>
/// Italian display text for the bundled text-model catalogue, keyed by the server's stable ids and category values.
/// Model names, licences and file formats stay as published; unknown ids (discovered or newer) show the server text.
/// </summary>
public static class ModelCatalogText
{
    private static readonly Dictionary<string, string> Descriptions = new(StringComparer.Ordinal)
    {
        ["qwen3-0-6b"] = "Candidato di chat molto piccolo per poca RAM. Per risposte rapide offline su PC modesti; non aspettarti grande ragionamento o codice.",
        ["qwen3-1-7b"] = "Candidato di chat compatto per portatili con 8 GB di RAM o sola CPU. Più leggero dei modelli 4B, con conoscenze meno profonde.",
        ["qwen3-4b"] = "Piccolo candidato di chat, più facile da usare con GPU da 4-6 GB o 16 GB di RAM. Meno capace dei modelli grandi in ragionamento e codice.",
        ["qwen3-5-4b"] = "Candidato 4B compatto con ragionamento e proiettore visivo. Per GPU da 4-8 GB o 16 GB di RAM; controlla il proiettore al download.",
        ["gemma-4-e4b"] = "Candidato Gemma 4 multimodale compatto con proiettore visivo, per GPU da 6-8 GB.",
        ["qwen3-vl-4b"] = "Candidato compatto per capire immagini, per GPU da 4-8 GB. Richiede il suo proiettore mmproj.",
        ["qwen3-vl-8b"] = "Candidato 8B per capire immagini, per GPU da 8-12 GB. Richiede il suo proiettore mmproj.",
        ["qwen3-5-9b"] = "Candidato 9B di media taglia con ragionamento e proiettore visivo, per GPU da 8-12 GB.",
        ["qwen3-8b"] = "Candidato di chat 8B equilibrato per GPU da 8 GB.",
        ["qwen2-5-coder-7b"] = "Candidato 7B specializzato nel codice per GPU da 8 GB. Provalo sui tuoi compiti prima di sostituire il modello attuale.",
        ["deepseek-r1-distill-qwen-7b"] = "Candidato di ragionamento compatto per GPU da 8 GB. Ragionamenti più lunghi non garantiscono risposte corrette.",
        ["dolphin-3-0-llama3-1-8b"] = "Alternativa senza censura per GPU da 8 GB. Solo su tua scelta; i controlli di sicurezza di PaRuX restano attivi.",
        ["mistral-nemo-12b"] = "Candidato di chat 12B multilingue per GPU da 12 GB.",
        ["gemma-3-12b"] = "Candidato Gemma 3 12B multimodale per GPU da 12 GB, con proiettore visivo.",
        ["qwen3-14b"] = "Candidato 14B per chat e ragionamento, per GPU da 12-16 GB.",
        ["qwen2-5-coder-14b"] = "Candidato 14B specializzato nel codice per GPU da 12-16 GB.",
        ["deepseek-r1-distill-qwen-14b"] = "Candidato di ragionamento 14B per GPU da 12-16 GB.",
        ["phi-4-reasoning-plus"] = "Candidato di ragionamento 14B con licenza MIT, per matematica e logica strutturata.",
        ["qwen3-14b-abliterated"] = "Alternativa 14B senza censura per GPU da 12-16 GB. I controlli di sicurezza di PaRuX restano attivi.",
        ["qwen4-35b-a3b"] = "Candidato mixture-of-experts: 35B parametri, circa 3B attivi per token, con propria testa MTP. PaRuX sceglie dai file reali la quantizzazione adatta a questo PC, senza scendere sotto la qualità minima. Parte del file è letta dal disco al bisogno. Serve llama.cpp con architettura qwen4exp. Velocità e qualità dipendono dal PC.",
        ["qwen3-8-27b"] = "Candidato di chat più grande. Qualità e velocità dipendono da file, runtime, contesto e compito; non è una scelta valida per tutti.",
        ["qwen3-8-27b-uncensored"] = "Alternativa senza censura. È una preferenza, non una garanzia di qualità né la scelta predefinita; i controlli di PaRuX restano attivi.",
        ["gemma-4-26b-a4b"] = "Candidato multimodale mixture-of-experts con proiettore visivo. Misura la velocità reale su questo PC.",
        ["mistral-small-3-2-24b"] = "Candidato multilingue per chat e immagini. Qualità, ingombro e reattività dipendono dal carico e dal runtime.",
        ["devstral-small-2505"] = "Candidato per sviluppo software e programmazione ad agenti, per GPU da 16 GB.",
        ["magistral-small-2506"] = "Candidato 24B orientato al ragionamento, per GPU da 16 GB.",
        ["gemma-3-27b-qat"] = "Candidato Gemma 3 27B multimodale da un repository GGUF libero. Confronta la qualità in locale prima di preferirlo.",
        ["dolphin-mistral-24b-venice"] = "Alternativa 24B senza censura per GPU da 16 GB. I controlli di sicurezza di PaRuX restano attivi.",
        ["qwen3-30b-a3b"] = "Candidato di chat mixture-of-experts. I soli parametri attivi non dicono velocità o qualità: valuta runtime e compito.",
        ["qwen3-coder-30b-a3b"] = "Candidato mixture-of-experts per il codice, per GPU da 20-24 GB.",
        ["gemma-4-31b"] = "Candidato Gemma 4 31B multimodale per GPU da 24 GB.",
        ["deepseek-r1-distill-qwen-32b"] = "Candidato di ragionamento per compiti a più passaggi. Ragionamenti lunghi non provano da soli la correttezza.",
        ["qwen2-5-coder-32b"] = "Candidato per scrivere, rivedere e correggere codice; va promosso solo se supera i test del modello attuale.",
        ["qwen3-vl-32b"] = "Candidato per capire immagini. Non prova la qualità visiva locale e non sostituisce i modelli che creano o modificano immagini.",
        ["llama-3-3-70b"] = "Grande candidato di chat che richiede molto spazio e memoria. I parametri da soli non dicono qualità o tempi di risposta.",
        ["nomic-embed-text-v1-5"] = "Candidato GGUF leggero di embedding per cercare e indicizzare i documenti locali.",
        ["bge-m3-gguf"] = "Candidato GGUF di embedding multilingue per cercare documenti in lingue diverse.",
        ["qwen3-reranker-0-6b"] = "Candidato GGUF compatto che riordina i passaggi trovati nei documenti.",
        ["qwen3-embedding-4b"] = "Candidato GGUF di embedding multilingue più capace, per la ricerca nei documenti con GPU.",
        ["huihui-qwen3-5-4b-abliterated"] = "Candidato di chat Qwen3.5 4B senza rifiuti per poca VRAM o 16 GB di RAM. Solo su tua scelta; i controlli di PaRuX restano attivi.",
        ["huihui-qwen3-5-9b-abliterated"] = "Candidato Qwen3.5 9B senza rifiuti per chat, ragionamento e domande sui documenti, per GPU da 8-12 GB.",
        ["qwen2-5-coder-7b-abliterated"] = "Candidato 7B senza censura specializzato nel codice, per GPU da 8 GB.",
        ["qwen2-5-coder-14b-abliterated"] = "Candidato 14B senza censura specializzato nel codice, per GPU da 12-16 GB.",
        ["qwen2-5-coder-32b-abliterated"] = "Candidato 32B senza censura specializzato nel codice, per GPU da 24 GB.",
        ["deepseek-r1-qwen3-8b-abliterated"] = "Candidato di ragionamento 8B senza censura per GPU da 8 GB.",
        ["deepseek-r1-distill-qwen-14b-abliterated"] = "Candidato di ragionamento 14B senza censura per GPU da 12-16 GB.",
        ["deepseek-r1-distill-qwen-32b-abliterated"] = "Candidato di ragionamento 32B senza censura per GPU da 24 GB.",
        ["huihui-qwen3-vl-4b-abliterated"] = "Candidato 4B senza censura per capire immagini, per GPU da 4-8 GB. Richiede il suo proiettore mmproj.",
        ["huihui-qwen3-vl-32b-abliterated"] = "Candidato 32B senza censura per capire immagini, per GPU da 24 GB. Richiede il suo proiettore mmproj.",
        ["engine:kokoro-tts"] = "Percorso vocale fisso di PaRuX. Il rilevamento dei pacchetti non verifica modelli o voci locali.",
        ["engine:parakeet-stt"] = "Percorso vocale fisso di PaRuX. Il rilevamento dei pacchetti non verifica modelli o voci locali.",
        ["engine:ace-step-1.5-turbo"] = "Flusso musicale ComfyUI incluso (Crea > Musica).",
        ["builtin:onnx-e5-mmarco"] = "Ricerca nei documenti pronta con modelli ONNX locali fissati (embedding e riordino)."
    };

    private static readonly Dictionary<string, string> Categories = new(StringComparer.Ordinal)
    {
        ["Ultra-light / low-RAM CPU"] = "Leggerissimo / CPU con poca RAM",
        ["Lightweight / CPU-friendly"] = "Leggero / adatto alla CPU",
        ["Lightweight / low-VRAM fallback"] = "Leggero / riserva per poca VRAM",
        ["Compact multimodal chat & reasoning"] = "Chat multimodale compatta e ragionamento",
        ["Compact multimodal chat"] = "Chat multimodale compatta",
        ["Vision (low-VRAM)"] = "Visione (poca VRAM)",
        ["Vision (mid-range)"] = "Visione (fascia media)",
        ["General chat, reasoning & vision (8 GB+)"] = "Chat, ragionamento e visione (da 8 GB)",
        ["General chat (8 GB VRAM)"] = "Chat generale (8 GB VRAM)",
        ["Coding (8 GB VRAM)"] = "Programmazione (8 GB VRAM)",
        ["Reasoning (8 GB VRAM)"] = "Ragionamento (8 GB VRAM)",
        ["General chat, uncensored (8 GB VRAM)"] = "Chat senza censura (8 GB VRAM)",
        ["General chat (12 GB VRAM)"] = "Chat generale (12 GB VRAM)",
        ["General chat & vision (12 GB VRAM)"] = "Chat e visione (12 GB VRAM)",
        ["General chat & reasoning (12-16 GB VRAM)"] = "Chat e ragionamento (12-16 GB VRAM)",
        ["Coding (12-16 GB VRAM)"] = "Programmazione (12-16 GB VRAM)",
        ["Reasoning (12-16 GB VRAM)"] = "Ragionamento (12-16 GB VRAM)",
        ["Reasoning (12 GB+ VRAM)"] = "Ragionamento (da 12 GB VRAM)",
        ["General chat, uncensored (12-16 GB VRAM)"] = "Chat senza censura (12-16 GB VRAM)",
        ["General chat & reasoning (Mixture-of-Experts)"] = "Chat e ragionamento (mixture-of-experts)",
        ["General chat (flagship)"] = "Chat generale (top di gamma)",
        ["General chat, uncensored"] = "Chat senza censura",
        ["General chat & reasoning (MoE, 16 GB+)"] = "Chat e ragionamento (MoE, da 16 GB)",
        ["General chat, multilingual, vision"] = "Chat multilingue e visione",
        ["Coding (16 GB VRAM)"] = "Programmazione (16 GB VRAM)",
        ["Reasoning (16 GB VRAM)"] = "Ragionamento (16 GB VRAM)",
        ["General chat & vision (16 GB+ VRAM)"] = "Chat e visione (da 16 GB VRAM)",
        ["General chat, uncensored (16 GB VRAM)"] = "Chat senza censura (16 GB VRAM)",
        ["General chat (mixture-of-experts)"] = "Chat generale (mixture-of-experts)",
        ["Coding (MoE, 24 GB VRAM)"] = "Programmazione (MoE, 24 GB VRAM)",
        ["General chat, reasoning & vision (24 GB VRAM)"] = "Chat, ragionamento e visione (24 GB VRAM)",
        ["Deep reasoning / math / logic"] = "Ragionamento profondo / matematica / logica",
        ["Coding"] = "Programmazione",
        ["Vision"] = "Visione",
        ["General chat (large, needs 40GB+ or CPU offload)"] = "Chat generale (grande: 40 GB o più, oppure CPU)",
        ["Documents & RAG (fast embedding)"] = "Documenti e RAG (embedding veloce)",
        ["Documents & RAG (multilingual embedding)"] = "Documenti e RAG (embedding multilingue)",
        ["Documents & RAG (reranker)"] = "Documenti e RAG (riordino)",
        ["Documents & RAG (high-capacity embedding)"] = "Documenti e RAG (embedding ad alta capacità)",
        ["General chat, uncensored (4-6 GB VRAM)"] = "Chat senza censura (4-6 GB VRAM)",
        ["General chat, reasoning & RAG, uncensored (8 GB VRAM)"] = "Chat, ragionamento e RAG senza censura (8 GB VRAM)",
        ["Coding, uncensored (8 GB VRAM)"] = "Programmazione senza censura (8 GB VRAM)",
        ["Coding, uncensored (12-16 GB VRAM)"] = "Programmazione senza censura (12-16 GB VRAM)",
        ["Coding, uncensored (24 GB VRAM)"] = "Programmazione senza censura (24 GB VRAM)",
        ["Reasoning, uncensored (8 GB VRAM)"] = "Ragionamento senza censura (8 GB VRAM)",
        ["Reasoning, uncensored (12-16 GB VRAM)"] = "Ragionamento senza censura (12-16 GB VRAM)",
        ["Reasoning, uncensored (24 GB VRAM)"] = "Ragionamento senza censura (24 GB VRAM)",
        ["Vision, uncensored (low-VRAM)"] = "Visione senza censura (poca VRAM)",
        ["Vision, uncensored (24 GB VRAM)"] = "Visione senza censura (24 GB VRAM)"
    };

    public static string Description(string? id, string english, bool italian) =>
        italian && id is not null && Descriptions.TryGetValue(id, out string? text) ? text : english;

    public static string Category(string english, bool italian) =>
        italian && Categories.TryGetValue(english, out string? text) ? text : english;

    /// <summary>The words around the file and parameter labels; quantization names are unchanged.</summary>
    public static string Quant(string hint, bool italian) => !italian ? hint : hint
        .Replace("no file fits this PC at the quality floor; the smallest is shown", "nessun file raggiunge la qualità minima su questo PC; è mostrato il più piccolo", StringComparison.Ordinal)
        .Replace("chosen for this PC from the repository's files", "scelto per questo PC tra i file del repository", StringComparison.Ordinal)
        .Replace("Dynamic quantisation chosen for this PC", "Quantizzazione dinamica scelta per questo PC", StringComparison.Ordinal)
        .Replace("tested locally); other quants differ", "provato in locale); le altre quantizzazioni differiscono", StringComparison.Ordinal)
        .Replace("(A3B active)", "(A3B attivi)", StringComparison.Ordinal)
        .Replace("(A4B active)", "(A4B attivi)", StringComparison.Ordinal)
        .Replace(" for ", " per ", StringComparison.Ordinal)
        .Replace(" or ", " o ", StringComparison.Ordinal);
}
