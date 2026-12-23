using PaRuX.Contracts;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;

namespace PaRuX.Services;

internal static class ChatCharacterReferencePolicy
{
    internal const string Pin = "pin";
    // Slash commands stored as the user's turn. They are parsed input, so they are never translated.
    internal const string PinCommandText = "/character pin";
    internal const string ReferencesCommandText = "/character references";
    internal const string FirstAttachedPin = "attached-reference";
    private const string NumberedAttachmentPinPrefix = "attached-reference:";
    internal const string PinSet = "pin-set";
    internal const string UseSetReference = "use-set-reference";
    internal const string ShowReferences = "show-references";
    internal const int MaximumReferenceSetCount = 3;
    internal const string Clear = "clear";
    internal const string Edit = "edit";
    internal const string Notice = "notice";
    internal const string Render = "render";
    internal const string Video = "video";
    internal const string EditPinnedReference = "edit-pinned-reference";
    internal const string EditPinnedEnglish = "Edit the pinned character reference";
    internal const string EditPinnedItalian = "Modifica il riferimento fissato del personaggio";
    internal const string AnimatePinnedReference = "animate-pinned-reference";
    internal const string AnimateNumberedPinnedReference = "animate-numbered-pinned-reference";
    internal static bool IsExplicitPinnedAnimation(string? action) =>
        action is AnimatePinnedReference or AnimateNumberedPinnedReference;
    internal const string AnimatePinnedEnglish = "Animate the pinned character reference";
    internal const string AnimatePinnedItalian = "Anima il riferimento fissato del personaggio";
    internal const string UnconfirmedPinnedVideoStage = "pinned-reference-video-restart-unconfirmed";
    internal const string VideoRender = "video-render";
    internal const string Story = "story";
    internal const string StoryStart = "story-start";
    internal const string StoryTextStart = "story-text-start";
    internal const string TextStoryStartCommand = "plan-start";
    internal const string TextStoryRenameCommand = "plan-rename";
    internal const string StoryTextRename = "story-text-rename";
    internal const string TextStoryReopenCommand = "plan-reopen";
    internal const string StoryComicDraft = ComicStoryDraft.LocalDraftTurn;
    internal const string StoryComicDiscussion = ComicStoryDraft.LocalDiscussionTurn;
    internal const string StoryClose = "story-close";
    internal const string StoryReopen = "story-reopen";
    internal const string StoryRename = "story-rename";
    internal const string StoryInsert = "story-insert";
    internal const string StoryScene = "story-scene";
    internal const string StoryEdit = "story-edit";
    internal const string StoryMove = "story-move";
    internal const string StoryUndoMove = "story-undo-move";
    internal const string StoryUndoPromptEdit = "story-undo-prompt-edit";
    internal const string StoryTextUndoPromptEdit = "story-text-undo-prompt-edit";
    internal const string TextStoryUndoPromptCommand = "plan-undo-prompt-edit";
    internal const string StoryRemove = "story-remove";
    internal const string StoryRestore = "story-restore";
    internal const string StorySummary = "story-summary";
    internal const string StoryNarration = "story-narration";
    internal const string StoryNarrationClear = "story-narration-clear";
    internal const int MaximumScenes = 12;
    private const int MaximumSceneTextLength = 2300;
    internal const int MaximumNarrationTextLength = 220;
    internal const int MaximumNewScenesPerRender = 3;
    internal const string RenderWholeBoard = "render-all";
    internal const string RenderNextScene = "render-next";
    internal const string RenderSelectedScene = "render-scene";
    internal const string RenderNamedScene = "render-named-scene";
    internal const string ResumeStoryboard = "resume";
    internal const string DiscardStoryboardResume = "discard-resume";
    internal const string DiscardFocusedStoryboardResume = "discard-focused-render";
    internal const long MaximumBytes = 20L * 1024 * 1024;

    private static readonly Regex SameCharacter = new(
        @"\b(?:same\s+character|stess[oa]\s+personaggi[oa]|medesimo\s+personaggio)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ShortCharacterEdit = new(
        @"^(?:mettigli|mettile|fagli\s+indossare|falle\s+indossare|put\s+him\s+in|put\s+her\s+in)\s+\S",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static (string? Action, string Prompt) Parse(string? text, RouteKind ordinaryRoute, bool hasPin = false, bool hasTextStoryboard = false)
    {
        string trimmed = text?.Trim() ?? string.Empty;
        if (IsReferenceReview(trimmed)) return (ShowReferences, string.Empty);
        const string command = "/character";
        if (trimmed.Equals(command, StringComparison.OrdinalIgnoreCase))
            return (Notice, string.Empty);
        if (trimmed.Length > command.Length && char.IsWhiteSpace(trimmed[command.Length])
            && trimmed.StartsWith(command, StringComparison.OrdinalIgnoreCase))
        {
            string prompt = trimmed[command.Length..].Trim();
            if (prompt.Equals(Pin, StringComparison.OrdinalIgnoreCase)) return (Pin, string.Empty);
            const string setPrefix = "references ";
            const string selectPrefix = "reference ";
            if (prompt.Equals("references", StringComparison.OrdinalIgnoreCase)) return (PinSet, string.Empty);
            if (prompt.Equals("reference", StringComparison.OrdinalIgnoreCase)) return (UseSetReference, string.Empty);
            if (prompt.StartsWith(setPrefix, StringComparison.OrdinalIgnoreCase))
                return (PinSet, prompt[setPrefix.Length..]);
            if (prompt.StartsWith(selectPrefix, StringComparison.OrdinalIgnoreCase))
                return (UseSetReference, prompt[selectPrefix.Length..]);
            if (prompt.Equals(Clear, StringComparison.OrdinalIgnoreCase)) return (Clear, string.Empty);
            if (prompt.Equals(Video, StringComparison.OrdinalIgnoreCase)) return (Video, string.Empty);
            if (prompt.Length > Video.Length && char.IsWhiteSpace(prompt[Video.Length])
                && prompt.StartsWith(Video, StringComparison.OrdinalIgnoreCase))
                return (Video, prompt[Video.Length..].Trim());
            if (prompt.Equals(Story, StringComparison.OrdinalIgnoreCase)) return (Story, string.Empty);
            if (prompt.Length > Story.Length && char.IsWhiteSpace(prompt[Story.Length])
                && prompt.StartsWith(Story, StringComparison.OrdinalIgnoreCase))
                return (Story, prompt[Story.Length..].Trim());
            return (Edit, prompt);
        }

        // Whole-message aliases only. Quoted examples, questions and prose stay ordinary chat.
        // Do not infer an ambiguous storyboard operation in a chat that has no pinned character.
        if (IsExplicitAttachmentPin(trimmed)) return (Pin, FirstAttachedPin);
        if (ParseNumberedAttachmentPin(trimmed) is { } numberedPin) return (Pin, numberedPin);
        if (ParseReferenceSetTurn(trimmed) is { } referenceTurn) return referenceTurn;
        if (ParsePinnedImageEdit(trimmed) is { } instruction) return (EditPinnedReference, instruction);
        if (ParseNumberedPinnedVideo(trimmed) is { } numberedMotion)
            return (AnimateNumberedPinnedReference, numberedMotion);
        if (ParsePinnedVideo(trimmed) is { } motion) return (AnimatePinnedReference, motion);
        // An explicitly addressed scene is never a generic media prompt. The storyboard handler
        // refuses it in an unpinned chat instead of falling back to an unrelated image or video job.
        if (TryDiscardFocusedRenderFollowUp(trimmed) is { } focusedDiscard) return (Story, focusedDiscard);
        if (TryRenderNamedSceneFollowUp(trimmed) is { } namedRender) return (Story, namedRender);
        if (TryRenderSelectedSceneFollowUp(trimmed) is { } selectedRender) return (Story, selectedRender);
        if (TryStoryboardRangeCheckFollowUp(trimmed) is { } rangeCheck) return (Story, rangeCheck);
        if (TryStoryboardOrderedExportFollowUp(trimmed) is { } orderedExport)
            return (Story, orderedExport);
        if (TryMissingClipRestoreFollowUp(trimmed) is { } restoreMissing)
            return (Story, restoreMissing);
        if (TryStoryboardMediaFollowUp(trimmed) is { } mediaOperation) return (Story, mediaOperation);
        if (StoryClipPreviewTitle(trimmed) is not null || StoryPreviousClipPreviewNumber(trimmed) is not null
            || StoryboardStillComparison.Parse(trimmed) is not null)
            return (Story, "invalid"); // Desktop visual review only; never model dispatch.
        if (TryCheckSceneNarrationFollowUp(trimmed) is { } narrationCheck) return (Story, narrationCheck);
        if (TryStoryboardNarrationFollowUp(trimmed) is { } narration) return (Story, narration);
        if (TryNarrationCopyFollowUp(trimmed) is { } copyNarration) return (Story, copyNarration);
        if (TrySceneDirectionCopyFollowUp(trimmed) is not null)
            return (Story, "invalid"); // The guarded direction handler consumes this before general dispatch.
        if (TryScenePromptCopyFollowUp(trimmed) is { } copyPrompt) return (Story, copyPrompt);
        if (TryNarrationGainFollowUp(trimmed) is { } gainNarration) return (Story, gainNarration);
        if (TryNarrationDelayFollowUp(trimmed) is { } delayNarration) return (Story, delayNarration);
        if (TryNarrationTrimFollowUp(trimmed) is { } trimNarration) return (Story, trimNarration);
        if (TryNarrationRangeFollowUp(trimmed) is { } rangeNarration) return (Story, rangeNarration);
        if (TryStoryboardRenameFollowUp(trimmed) is { } rename) return (Story, rename);
        if (TryStoryboardInsertFollowUp(trimmed) is { } insert) return (Story, insert);
        if (TryStoryboardDuplicateFollowUp(trimmed) is { } duplicate) return (Story, duplicate);
        if (TryStoryboardSceneTitleFollowUp(trimmed) is { } sceneTitle) return (Story, sceneTitle);
        if (TryStoryboardRelativeMoveFollowUp(trimmed) is { } relativeMove) return (Story, relativeMove);
        if ((TryNamedStoryboardSwapFollowUp(trimmed) ?? TrySceneSwapFollowUp(trimmed)) is { } swap) return (Story, swap);
        if (TryScenePromptFollowUp(trimmed) is { } scenePrompt) return (Story, scenePrompt);
        if (IsReopenStoryFollowUp(trimmed)) return (Story, "reopen");
        if (IsStoryboardPromptComparisonFollowUp(trimmed)) return (Story, ComparePromptEdit);
        if (TryTextStoryboardPermutationFollowUp(trimmed) is { } permutation) return (Story, permutation);
        if (IsTextStoryboardReorderReviewFollowUp(trimmed)) return (Story, ReviewTextStoryboardReorder);
        if (TryNamedStoryboardSceneEditFollowUp(trimmed) is { } namedEdit) return (Story, namedEdit);
        if (TryQuotedStoryboardTitleFollowUp(trimmed, "find text storyboard scenes with title containing",
            "trova scene dello storyboard testuale con titolo contenente", FindTextStoryboardScenes) is { } findTitles)
            return (Story, findTitles);
        if (TryQuotedStoryboardTitleFollowUp(trimmed, "find storyboard scenes with title containing",
            "trova scene dello storyboard con titolo contenente", FindStoryboardScenes) is { } findStoryTitles)
            return (Story, findStoryTitles);
        if (TryNamedStoryboardSceneFollowUp(trimmed) is { } namedInspection) return (Story, namedInspection);
        if ((TryNamedStoryboardScenePairFollowUp(trimmed) ?? TryStoryboardScenePairFollowUp(trimmed)) is { } pairInspection) return (Story, pairInspection);
        if (TryStoryboardSceneRangeFollowUp(trimmed) is { } inspection) return (Story, inspection);
        if (IsStoryboardChecklistFollowUp(trimmed)) return (Story, "checklist");
        if (IsStoryboardProgressFollowUp(trimmed)) return (Story, ShowStoryboardProgress);
        if (TryExplicitStoryFollowUp(trimmed) is { } operation
            && (hasPin || hasTextStoryboard || IsTextStoryboardPrompt(operation))) return (Story, operation);

        if (ordinaryRoute == RouteKind.Video && SameCharacter.IsMatch(trimmed)) return (Video, trimmed);

        return ((ordinaryRoute is RouteKind.Image or RouteKind.ImageEdit) && SameCharacter.IsMatch(trimmed))
            || (hasPin && ShortCharacterEdit.IsMatch(trimmed)) ? (Edit, trimmed) : (null, trimmed);
    }

    private static string? ParsePinnedImageEdit(string text)
    {
        foreach (string prefix in new[] { EditPinnedEnglish, EditPinnedItalian })
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (text.Length == prefix.Length) return string.Empty;
            if (text[prefix.Length] != ':')
                return char.IsWhiteSpace(text[prefix.Length]) || char.IsPunctuation(text[prefix.Length])
                    ? string.Empty : null;
            ReadOnlySpan<char> raw = text.AsSpan(prefix.Length + 1);
            if (raw.IndexOfAny('\r', '\n', '\0') >= 0) return string.Empty;
            string instruction = raw.Trim().ToString();
            return IsBoundedLine(instruction, 1600) ? instruction : string.Empty;
        }
        return null;
    }

    private static string? ParseNumberedPinnedVideo(string text)
    {
        foreach (string prefix in new[] { AnimatePinnedEnglish + " ", AnimatePinnedItalian + " " })
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            string tail = text[prefix.Length..];
            if (tail.Length == 0 || !char.IsAsciiDigit(tail[0])) return null;
            return TryReadNumberedPinnedMotion(tail, out _, out _) ? tail : string.Empty;
        }
        return null;
    }

    internal static bool TryReadNumberedPinnedMotion(string raw, out int number, out string motion)
    {
        number = 0;
        motion = string.Empty;
        if (raw.Length is < 3 or > 1603 || raw.IndexOf(':') is not (1 or 2) ||
            raw.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0) return false;
        int split = raw.IndexOf(':');
        var digits = raw.AsSpan(0, split);
        foreach (char digit in digits)
            if (!char.IsAsciiDigit(digit)) return false;
        if (digits[0] == '0' || !TryAttachmentIndex(digits, out number) || number > MaximumReferenceSetCount) return false;
        foreach (char character in raw.AsSpan(split + 1))
            if (character is '\u0085' or '\u2028' or '\u2029') return false;
        motion = raw[(split + 1)..].Trim();
        return IsBoundedLine(motion, 1600);
    }

    private static string? ParsePinnedVideo(string text)
    {
        foreach (string prefix in new[] { AnimatePinnedEnglish, AnimatePinnedItalian })
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (text.Length == prefix.Length) return string.Empty;
            if (text[prefix.Length] != ':')
                return char.IsWhiteSpace(text[prefix.Length]) || char.IsPunctuation(text[prefix.Length])
                    ? string.Empty : null;

            // A malformed explicit pin animation needs local usage guidance, not a
            // generic video route. Don't trim away a newline before validating.
            ReadOnlySpan<char> raw = text.AsSpan(prefix.Length + 1);
            foreach (char character in raw)
                if (character is '\r' or '\n' or '\0' or '\u0085' or '\u2028' or '\u2029') return string.Empty;
            string motion = raw.Trim().ToString();
            return IsBoundedLine(motion, 1600) ? motion : string.Empty;
        }
        return null;
    }

    private static bool IsExplicitAttachmentPin(string text)
    {
        if (text.Length > 96) return false;
        if (text.EndsWith('.')) text = text[..^1].TrimEnd();
        return text.Equals("use this image as the character reference", StringComparison.OrdinalIgnoreCase)
            || text.Equals("usa questa immagine come riferimento del personaggio", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ParseNumberedAttachmentPin(string text)
    {
        if (text.EndsWith('.')) text = text[..^1].TrimEnd();
        const string enPrefix = "use attachment ", enSuffix = " as the character reference";
        const string itPrefix = "usa l'allegato ", itCurlyPrefix = "usa l’allegato ",
            itSuffix = " come riferimento del personaggio";
        int start = text.StartsWith(enPrefix, StringComparison.OrdinalIgnoreCase) ? enPrefix.Length : 0;
        string suffix = start > 0 ? enSuffix : itSuffix;
        if (start == 0) start = PrefixLength(text, itPrefix, itCurlyPrefix);
        if (start == 0 || !text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return null;
        int length = text.Length - start - suffix.Length;
        if (length is < 1 or > 10 || !TryAttachmentIndex(text.AsSpan(start, length), out int number))
            return NumberedAttachmentPinPrefix + "invalid";
        return FormattableString.Invariant($"{NumberedAttachmentPinPrefix}{number}");
    }

    internal static bool IsReferenceReview(string? text)
    {
        text = text?.Trim();
        if (text is null || text.Length > 96) return false;
        if (text.EndsWith('.')) text = text[..^1].TrimEnd();
        return text.Equals("show character references", StringComparison.OrdinalIgnoreCase)
            || text.Equals("mostra i riferimenti del personaggio", StringComparison.OrdinalIgnoreCase)
            || text.Equals("/character show references", StringComparison.OrdinalIgnoreCase);
    }

    private static (string Action, string Prompt)? ParseReferenceSetTurn(string text)
    {
        if (text.EndsWith('.')) text = text[..^1].TrimEnd();
        var forms = new[]
        {
            ("use attachments ", " as the character references", PinSet),
            ("usa gli allegati ", " come riferimenti del personaggio", PinSet),
            ("use character reference ", "", UseSetReference),
            ("usa il riferimento ", " del personaggio", UseSetReference)
        };
        foreach (var (prefix, suffix, action) in forms)
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || !text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            int length = text.Length - prefix.Length - suffix.Length;
            if (length is < 1 or > 48) return (action, "invalid");
            string argument = text.Substring(prefix.Length, length);
            if (action == UseSetReference && !argument.All(char.IsAsciiDigit)) return null;
            return (action, argument);
        }
        return null;
    }

    private static bool TryAttachmentIndex(ReadOnlySpan<char> value, out int number) =>
        int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
            out number) && number > 0;

    private static readonly Regex ShowSceneFollowUp = new(
        @"^(?:show storyboard scene (?<number>-?[0-9]+)|mostra la scena (?<number>-?[0-9]+) dello storyboard)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ImageSceneFollowUp = new(
        @"^(?:generate the image for storyboard scene (?<number>-?[0-9]+)|genera l['’]immagine per la scena (?<number>-?[0-9]+) dello storyboard)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex VideoSceneFollowUp = new(
        @"^(?:animate storyboard scene (?<number>-?[0-9]+)|anima la scena (?<number>-?[0-9]+) dello storyboard)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal const string RecoverStoryboardClip = "recover-clip";
    internal const string RestoreMissingStoryboardClip = "restore-missing-clip";
    private static readonly Regex MissingClipRestoreFollowUp = new(
        @"\A(?:restore the missing copy for storyboard scene (?<number>[1-9][0-9]?)|ripristina la copia mancante della scena (?<number>[1-9][0-9]?) dello storyboard)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static string? TryMissingClipRestoreFollowUp(string text)
    {
        int prefix = PrefixLength(text, "restore the missing copy for storyboard scene", "ripristina la copia mancante della scena");
        if (prefix == 0 || text.EndsWith('?') || (text.Length > prefix && !char.IsWhiteSpace(text[prefix])
            && !char.IsPunctuation(text[prefix]))) return null;
        if (!IsBoundedLine(text, 120)) return "invalid";
        Match match = MissingClipRestoreFollowUp.Match(text);
        return match.Success && TryCanonicalFocusedSceneNumber(match.Groups["number"].Value, out int scene)
            ? FormattableString.Invariant($"{RestoreMissingStoryboardClip} {scene}") : "invalid";
    }

    private static readonly Regex RecoverClipFollowUp = new(
        @"^(?:recover the clip for storyboard scene (?<number>-?[0-9]+)|recupera la clip della scena (?<number>-?[0-9]+) dello storyboard)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex CheckSceneFollowUp = new(
        @"^(?:check storyboard scene (?<number>-?[0-9]+)|controlla la scena (?<number>-?[0-9]+) dello storyboard)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex RestoreSceneNarrationFollowUp = new(
        @"^(?:restore narration for storyboard scene (?<number>-?[0-9]+)|ripristina la narrazione della scena (?<number>-?[0-9]+) dello storyboard)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex RestorePreviousSceneNarrationFollowUp = new(
        @"^(?:restore the previous narration for storyboard scene (?<number>-?[0-9]+)|ripristina la narrazione precedente della scena (?<number>-?[0-9]+) dello storyboard)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex DetachSceneNarrationFollowUp = new(
        @"^(?:detach narration from storyboard scene (?<number>-?[0-9]+)|scollega la narrazione dalla scena (?<number>-?[0-9]+) dello storyboard)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex OmitNarrationExportFollowUp = new(
        @"\A(?:export the storyboard with narration except scene (?<scene>[0-9]{1,2})|esporta lo storyboard con narrazione tranne la scena (?<scene>[0-9]{1,2}))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SilentRangeExportFollowUp = new(
        @"\A(?:export storyboard scenes (?<first>-?[0-9]{1,10}) to (?<last>-?[0-9]{1,10}) without audio|esporta le scene dalla (?<first>-?[0-9]{1,10}) alla (?<last>-?[0-9]{1,10}) dello storyboard senza audio)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex CheckRangeFollowUp = new(
        @"\A(?:check storyboard scenes (?<first>[1-9][0-9]?) to (?<last>[1-9][0-9]?)|controlla le scene dalla (?<first>[1-9][0-9]?) alla (?<last>[1-9][0-9]?) dello storyboard)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal const string CheckStoryboardRange = "check-scenes";

    private static string? TryStoryboardRangeCheckFollowUp(string text)
    {
        int prefix = PrefixLength(text, "check storyboard scenes", "controlla le scene dalla");
        if (prefix == 0 || (text.Length > prefix && text[prefix] != '.' && !char.IsWhiteSpace(text[prefix]))
            || text.EndsWith('?')) return null;
        if (!IsBoundedLine(text, 96)) return CheckStoryboardRange;
        if (text.EndsWith('.')) text = text[..^1].TrimEnd();
        Match range = CheckRangeFollowUp.Match(text);
        return range.Success && TrySceneNumber(range.Groups["first"].Value, out int first)
            && TrySceneNumber(range.Groups["last"].Value, out int last) && first < last
            ? FormattableString.Invariant($"{CheckStoryboardRange} {first} {last}") : CheckStoryboardRange;
    }

    private static readonly Regex NarratedRangeExportFollowUp = new(
        @"\A(?:export storyboard scenes (?<first>-?[0-9]{1,10}) to (?<last>-?[0-9]{1,10}) with narration|esporta le scene dalla (?<first>-?[0-9]{1,10}) alla (?<last>-?[0-9]{1,10}) dello storyboard con narrazione)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string? TryRenderNamedSceneFollowUp(string text)
    {
        int prefix = PrefixLength(text, "render only storyboard scene named", "genera solo la scena dello storyboard intitolata");
        if (prefix == 0 || (text.Length > prefix && !char.IsWhiteSpace(text[prefix])) || text.EndsWith('?'))
            return null;
        ReadOnlySpan<char> quoted = text.AsSpan(prefix).TrimStart();
        if (!quoted.IsEmpty && quoted[^1] == '.') quoted = quoted[..^1];
        // Malformed explicit title selection must not become a general media prompt.
        return IsBoundedLine(text, 150) && TryReadQuotedSceneTitle(quoted, out _)
            ? RenderNamedScene + " " + quoted.ToString() : RenderNamedScene;
    }

    private static string? TryRenderSelectedSceneFollowUp(string text)
    {
        // A narrow explicit action, not a general model instruction.
        const string english = "Render only storyboard scene";
        const string italian = "Genera solo la scena";
        if (text.EndsWith('?')) return null;
        if (!text.Equals(english, StringComparison.OrdinalIgnoreCase)
            && !text.StartsWith(english + " ", StringComparison.OrdinalIgnoreCase)
            && !(text.StartsWith(italian + " ", StringComparison.OrdinalIgnoreCase)
                && text.Contains(" dello storyboard", StringComparison.OrdinalIgnoreCase))) return null;
        if (text.Length > 96 || text.Any(char.IsControl)) return "invalid";
        if (text.EndsWith('.')) text = text[..^1].TrimEnd();
        string value;
        if (text.StartsWith(english + " ", StringComparison.OrdinalIgnoreCase))
            value = text[(english.Length + 1)..];
        else if (text.StartsWith(italian + " ", StringComparison.OrdinalIgnoreCase)
            && text.EndsWith(" dello storyboard", StringComparison.OrdinalIgnoreCase))
            value = text[(italian.Length + 1)..^" dello storyboard".Length];
        else
            return "invalid";
        return TryCanonicalFocusedSceneNumber(value, out int number)
            ? FormattableString.Invariant($"{RenderSelectedScene} {number}") : "invalid";
    }

    private static string? TryDiscardFocusedRenderFollowUp(string text)
    {
        const string en = "Discard the saved storyboard render for scene ";
        const string it = "Scarta la generazione salvata per la scena ";
        const string qualifier = " dello storyboard";
        if (text.EndsWith('?')) return null;
        bool english = text.StartsWith(en, StringComparison.OrdinalIgnoreCase);
        if (!english && !text.StartsWith(it, StringComparison.OrdinalIgnoreCase)) return null;
        if (!IsBoundedLine(text, 100)) return "invalid";
        if (text.EndsWith('.')) text = text[..^1];
        if (!english && (text.Length <= it.Length + qualifier.Length || !text.EndsWith(qualifier, StringComparison.OrdinalIgnoreCase))) return "invalid";
        string value = english ? text[en.Length..] : text[it.Length..^qualifier.Length];
        return TryCanonicalFocusedSceneNumber(value, out int number)
            ? FormattableString.Invariant($"{DiscardFocusedStoryboardResume} {number}") : "invalid";
    }

    private static bool TryCanonicalFocusedSceneNumber(string value, out int number) =>
        TrySceneNumber(value, out number)
        && value == number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    internal const string ExportNarratedPortraitStoryboard = "assemble-narrated-portrait";
    internal const string ExportStoryboardFadeJoins = "assemble-fade-joins";
    internal const string ExportNarratedStoryboardHoldLastFrame = "assemble-narrated-hold-frame";
    internal const string ExportPortraitStoryboard = "assemble-portrait";
    internal const string ExportStoryboardInOrder = "assemble-ordered";
    internal const string ExportNarratedStoryboardInOrder = "assemble-narrated-ordered";

    private static string? TryStoryboardOrderedExportFollowUp(string text)
    {
        const string english = "Export storyboard clips in this order";
        const string italian = "Esporta le clip dello storyboard in questo ordine";
        const string narratedEnglish = "Export storyboard clips with narration in this order";
        const string narratedItalian = "Esporta le clip dello storyboard con narrazione in questo ordine";
        int narratedPrefix = PrefixLength(text, narratedEnglish, narratedItalian);
        int prefix = narratedPrefix != 0 ? narratedPrefix : PrefixLength(text, english, italian);
        if (prefix == 0 || text.EndsWith('?') || (text.Length > prefix
            && text[prefix] is not ':' && !char.IsWhiteSpace(text[prefix]))) return null;
        if (!IsBoundedLine(text, 128) || text.Length <= prefix || text[prefix] != ':') return "invalid";
        ReadOnlySpan<char> ordered = text.AsSpan(prefix + 1).Trim();
        if (!ordered.IsEmpty && ordered[^1] == '.') ordered = ordered[..^1];
        return StorySceneOrder.Read(ordered.ToString()) is { } sequence
            ? (narratedPrefix != 0 ? ExportNarratedStoryboardInOrder : ExportStoryboardInOrder) + " " + sequence.Text : "invalid";
    }

    private static string? TryStoryboardMediaFollowUp(string text)
    {
        if (text.Length > 96) return null;
        if (text.EndsWith('.')) text = text[..^1].TrimEnd();
        Match narratedRange = NarratedRangeExportFollowUp.Match(text);
        if (narratedRange.Success)
            return TrySceneNumber(narratedRange.Groups["first"].Value, out int narratedFirst)
                && TrySceneNumber(narratedRange.Groups["last"].Value, out int narratedLast) && narratedFirst < narratedLast
                ? FormattableString.Invariant($"assemble-narrated-range {narratedFirst} {narratedLast}") : "invalid";
        Match silentRange = SilentRangeExportFollowUp.Match(text);
        if (silentRange.Success)
            return TrySceneNumber(silentRange.Groups["first"].Value, out int first)
                && TrySceneNumber(silentRange.Groups["last"].Value, out int last) && first < last
                ? FormattableString.Invariant($"assemble-range {first} {last}") : "invalid";
        Match omitNarration = OmitNarrationExportFollowUp.Match(text);
        if (omitNarration.Success)
            return TrySceneNumber(omitNarration.Groups["scene"].Value, out int omitted)
                ? FormattableString.Invariant($"assemble-narrated-except {omitted}") : "invalid";
        Match show = ShowSceneFollowUp.Match(text);
        if (show.Success)
            return TrySceneNumber(show.Groups["number"].Value, out int sceneToShow)
                ? FormattableString.Invariant($"show-scene {sceneToShow}") : "invalid";
        Match recover = RecoverClipFollowUp.Match(text);
        if (recover.Success)
            return TrySceneNumber(recover.Groups["number"].Value, out int sceneToRecover)
                ? FormattableString.Invariant($"{RecoverStoryboardClip} {sceneToRecover}") : "invalid";
        Match check = CheckSceneFollowUp.Match(text);
        if (check.Success)
            return TrySceneNumber(check.Groups["number"].Value, out int sceneToCheck)
                ? FormattableString.Invariant($"check-scene {sceneToCheck}") : "invalid";
        Match image = ImageSceneFollowUp.Match(text);
        if (image.Success)
            return TrySceneNumber(image.Groups["number"].Value, out int imageScene)
                ? FormattableString.Invariant($"image {imageScene}") : "invalid";
        Match video = VideoSceneFollowUp.Match(text);
        if (video.Success)
            return TrySceneNumber(video.Groups["number"].Value, out int videoScene)
                ? FormattableString.Invariant($"video {videoScene}") : "invalid";
        Match previous = RestorePreviousSceneNarrationFollowUp.Match(text);
        if (previous.Success)
            return TrySceneNumber(previous.Groups["number"].Value, out int priorScene)
                ? FormattableString.Invariant($"narration-restore-previous {priorScene}") : "invalid";
        Match restore = RestoreSceneNarrationFollowUp.Match(text);
        if (restore.Success)
            return TrySceneNumber(restore.Groups["number"].Value, out int sceneToRestore)
                ? FormattableString.Invariant($"narration-restore {sceneToRestore}") : "invalid";
        Match detach = DetachSceneNarrationFollowUp.Match(text);
        if (detach.Success)
            return TrySceneNumber(detach.Groups["number"].Value, out int narrationScene)
                ? FormattableString.Invariant($"narration-clear {narrationScene}") : "invalid";
        return text.ToLowerInvariant() switch
        {
            "render all storyboard scenes" or "genera tutte le scene dello storyboard" => RenderWholeBoard,
            "render the next storyboard scene" or "genera la prossima scena dello storyboard" => RenderNextScene,
            "resume the storyboard render" or "riprendi la generazione dello storyboard" => ResumeStoryboard,
            "discard the saved storyboard render" or "scarta la generazione salvata dello storyboard" => DiscardStoryboardResume,
            "check the storyboard clips" or "controlla le clip dello storyboard" => "check",
            "export the storyboard with fade-to-black joins"
                or "esporta lo storyboard con dissolvenze al nero tra le scene" => ExportStoryboardFadeJoins,
            "export the storyboard with narration, holding the last frame for longer lines"
                or "esporta lo storyboard con narrazione, tenendo l’ultimo fotogramma per le battute più lunghe"
                or "esporta lo storyboard con narrazione, tenendo l'ultimo fotogramma per le battute più lunghe" => ExportNarratedStoryboardHoldLastFrame,
            "export the storyboard in portrait with narration" or "esporta lo storyboard in verticale con narrazione" => ExportNarratedPortraitStoryboard,
            "export the storyboard in portrait without narration" or "esporta lo storyboard in verticale senza narrazione" => ExportPortraitStoryboard,
            "export the storyboard without narration" or "esporta lo storyboard senza narrazione" => "assemble",
            _ => null
        };
    }

    private static readonly Regex SceneDirectionCopyFollowUp = new(
        @"\A(?:copy visual direction from storyboard scene (?<from>[1-9][0-9]?) to scene (?<to>[1-9][0-9]?)|copia la regia visiva dalla scena (?<from>[1-9][0-9]?) alla scena (?<to>[1-9][0-9]?) dello storyboard)\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal const string NamedDirectionCopy = "direction-copy-named";

    private static StoryCommand? TryNamedDirectionCopy(string text)
    {
        const string english = "copy visual direction from storyboard scene named ";
        const string italian = "copia la regia visiva dalla scena dello storyboard intitolata ";
        bool en = text.StartsWith(english, StringComparison.OrdinalIgnoreCase);
        if (text.EndsWith('?') || !en && !text.StartsWith(italian, StringComparison.OrdinalIgnoreCase))
            return null;
        var invalid = new StoryCommand("invalid", string.Empty);
        if (!IsBoundedLine(text, 320)) return invalid;
        ReadOnlySpan<char> rest = text.AsSpan(en ? english.Length : italian.Length);
        if (rest.IsEmpty) return invalid;
        char end = MatchingSceneQuote(rest[0]);
        if (end == default) return invalid;
        int close = rest[1..].IndexOf(end) + 1;
        string separator = en ? " to scene named " : " alla scena intitolata ";
        if (close < 2 || !TryReadQuotedSceneTitle(rest[..(close + 1)], out string source)
            || !rest[(close + 1)..].StartsWith(separator, StringComparison.OrdinalIgnoreCase)) return invalid;
        var tail = rest[(close + 1 + separator.Length)..];
        if (!tail.IsEmpty && tail[^1] == '.') tail = tail[..^1];
        return TryReadQuotedSceneTitle(tail, out string target)
            ? new(NamedDirectionCopy, source, TargetTitle: target) : invalid;
    }

    internal static StoryCommand? BindNamedDirectionCopy(Storyboard board, StoryCommand command) =>
        command.Operation == NamedDirectionCopy && command.TargetTitle is { } title
        && NamedSceneOrdinals(board, command.Text) is [int source]
        && NamedSceneOrdinals(board, title) is [int target] && source != target
            ? new("direction-copy", string.Empty, source, target) : null;

    internal static StoryCommand? TrySceneDirectionCopyFollowUp(string text)
    {
        if (TryNamedDirectionCopy(text) is { } named) return named;
        if (text.EndsWith('?')) return null;
        const string english = "copy visual direction from storyboard scene";
        const string italian = "copia la regia visiva dalla scena";
        if (!text.Equals(english, StringComparison.OrdinalIgnoreCase) && !text.StartsWith(english + " ", StringComparison.OrdinalIgnoreCase)
            && !text.StartsWith(english + ":", StringComparison.OrdinalIgnoreCase)
            && !(text.StartsWith(italian + " ", StringComparison.OrdinalIgnoreCase)
                && text.Contains(" dello storyboard", StringComparison.OrdinalIgnoreCase))) return null;

        var invalid = new StoryCommand("invalid", string.Empty);
        if (text.Length > 120 || text.Any(char.IsControl)) return invalid;
        Match match = SceneDirectionCopyFollowUp.Match(text);
        return match.Success && TrySceneNumber(match.Groups["from"].Value, out int from)
            && TrySceneNumber(match.Groups["to"].Value, out int to) && from != to
            ? new("direction-copy", string.Empty, from, to) : invalid;
    }

    private static readonly Regex ScenePromptCopyFollowUp = new(
        @"\A(?:copy (?<kind>motion|still prompt) from storyboard scene (?<from>[0-9]{1,2}) to scene (?<to>[0-9]{1,2})|copia (?<kind>il movimento|la descrizione dell’immagine|la descrizione dell'immagine) dalla scena (?<from>[0-9]{1,2}) alla scena (?<to>[0-9]{1,2}) dello storyboard)\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string? TryScenePromptCopyFollowUp(string text)
    {
        if (text.Length > 120 || text.Any(char.IsControl)) return null;
        Match match = ScenePromptCopyFollowUp.Match(text);
        bool motion = match.Groups["kind"].Value.Equals("motion", StringComparison.OrdinalIgnoreCase)
            || match.Groups["kind"].Value.Equals("il movimento", StringComparison.OrdinalIgnoreCase);
        if (!match.Success) return null;
        return TrySceneNumber(match.Groups["from"].Value, out int from)
            && TrySceneNumber(match.Groups["to"].Value, out int to) && from != to
            ? FormattableString.Invariant($"{(motion ? "motion-copy" : "still-copy")} {from} {to}") : "invalid";
    }

    private static readonly Regex NarrationCopyFollowUp = new(
        @"^(?:copy narration from storyboard scene (?<from>[0-9]{1,2}) to scene (?<to>[0-9]{1,2})|copia la narrazione dalla scena (?<from>[0-9]{1,2}) alla scena (?<to>[0-9]{1,2}) dello storyboard)\.?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string? TryNarrationCopyFollowUp(string text)
    {
        if (text.Length > 120 || text.Any(char.IsControl)) return null;
        Match match = NarrationCopyFollowUp.Match(text);
        if (!match.Success) return null;
        return TrySceneNumber(match.Groups["from"].Value, out int from)
            && TrySceneNumber(match.Groups["to"].Value, out int to) && from != to
            ? FormattableString.Invariant($"narration-copy {from} {to}") : "invalid";
    }

    private static readonly Regex NarrationGainFollowUp = new(
        @"\A(?:reduce narration for storyboard scene (?<scene>[0-9]{1,2}) to (?<percent>[0-9]{1,2})%|riduci la narrazione della scena (?<scene>[0-9]{1,2}) dello storyboard al (?<percent>[0-9]{1,2})%)\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string? TryNarrationGainFollowUp(string text)
    {
        const string english = "reduce narration for storyboard scene";
        const string italian = "riduci la narrazione della scena";
        bool explicitEnglish = text.Equals(english, StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(english + " ", StringComparison.OrdinalIgnoreCase);
        bool explicitItalian = text.StartsWith(italian + " ", StringComparison.OrdinalIgnoreCase)
            && text.Contains(" dello storyboard", StringComparison.OrdinalIgnoreCase);
        if (!explicitEnglish && !explicitItalian) return null;
        if (text.Length > 120 || text.Any(char.IsControl)) return "invalid";
        Match match = NarrationGainFollowUp.Match(text);
        return match.Success && TrySceneNumber(match.Groups["scene"].Value, out int scene)
            && TryNarrationGainPercent(match.Groups["percent"].Value, out int percent)
            ? FormattableString.Invariant($"narration-gain {scene} {percent}") : "invalid";
    }

    private static bool TryNarrationGainPercent(string text, out int percent)
    {
        percent = 0;
        return text.Length is 1 or 2 && text[0] is >= '1' and <= '9'
            && text.All(char.IsAsciiDigit) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out percent);
    }

    internal const string NarrationDelayCommand = "narration-delay";

    private static readonly Regex NarrationDelayFollowUp = new(
        @"\A(?:delay narration for storyboard scene (?<scene>[0-9]{1,2}) by (?<ms>[0-9]{1,5}) ms|ritarda la narrazione della scena (?<scene>[0-9]{1,2}) dello storyboard di (?<ms>[0-9]{1,5}) ms)\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string? TryNarrationDelayFollowUp(string text)
    {
        const string english = "delay narration for storyboard scene";
        const string italian = "ritarda la narrazione della scena";
        bool targeted = text.Equals(english, StringComparison.OrdinalIgnoreCase)
            || text.StartsWith(english + " ", StringComparison.OrdinalIgnoreCase)
            || (text.StartsWith(italian + " ", StringComparison.OrdinalIgnoreCase)
                && text.Contains(" dello storyboard", StringComparison.OrdinalIgnoreCase));
        if (!targeted) return null;
        if (text.Length > 120 || text.Any(char.IsControl)) return "invalid";
        Match match = NarrationDelayFollowUp.Match(text);
        return match.Success && TrySceneNumber(match.Groups["scene"].Value, out int scene)
            && TryNarrationDelayMilliseconds(match.Groups["ms"].Value, out int ms)
            ? FormattableString.Invariant($"{NarrationDelayCommand} {scene} {ms}") : "invalid";
    }

    private static bool TryNarrationDelayMilliseconds(string value, out int milliseconds) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out milliseconds)
        && milliseconds is > 0 and <= StoryNarrationWav.MaximumSeconds * 1000;

    private static readonly Regex NarrationTrimFollowUp = new(
        @"^(?:keep the first (?<seconds>[0-9.,]{1,8}) seconds of narration for storyboard scene (?<scene>[0-9]{1,2})|mantieni i primi (?<seconds>[0-9.,]{1,8}) secondi della narrazione della scena (?<scene>[0-9]{1,2}) dello storyboard)\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string? TryNarrationTrimFollowUp(string text)
    {
        if (text.Length > 120 || text.Any(char.IsControl)) return null;
        Match match = NarrationTrimFollowUp.Match(text);
        if (!match.Success) return null;
        string seconds = match.Groups["seconds"].Value;
        return TrySceneNumber(match.Groups["scene"].Value, out int scene) && TryNarrationTrimLength(seconds, out _)
            ? FormattableString.Invariant($"narration-trim {scene} {seconds}") : "invalid";
    }

    private static readonly Regex NarrationRangeFollowUp = new(
        @"^(?:keep narration from (?<start>[0-9.,]{1,8}) to (?<end>[0-9.,]{1,8}) seconds for storyboard scene (?<scene>[0-9]{1,2})|mantieni la narrazione da (?<start>[0-9.,]{1,8}) a (?<end>[0-9.,]{1,8}) secondi della scena (?<scene>[0-9]{1,2}) dello storyboard)\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex NarrationSilenceFollowUp = new(
        @"^(?:silence narration from (?<start>-?[0-9.,]{1,8}) to (?<end>-?[0-9.,]{1,8}) seconds for storyboard scene (?<scene>-?[0-9]{1,2})|silenzia la narrazione da (?<start>-?[0-9.,]{1,8}) a (?<end>-?[0-9.,]{1,8}) secondi della scena (?<scene>-?[0-9]{1,2}) dello storyboard)\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string? TryNarrationRangeFollowUp(string text)
    {
        if (text.Length > 144 || text.Any(char.IsControl)) return null;
        Match match = NarrationRangeFollowUp.Match(text);
        bool silence = false;
        if (!match.Success)
        {
            match = NarrationSilenceFollowUp.Match(text);
            if (!match.Success) return null;
            silence = true;
        }
        string start = match.Groups["start"].Value;
        string end = match.Groups["end"].Value;
        return TrySceneNumber(match.Groups["scene"].Value, out int scene)
            && TryNarrationRange(start, end, out _, out _)
            ? FormattableString.Invariant($"{(silence ? "narration-silence" : "narration-range")} {scene} {start} {end}") : "invalid";
    }

    private static bool TryNarrationRange(string first, string last, out int start, out int end)
    {
        start = end = 0;
        if (ChatVideoRangePolicy.ParseMark(first) is not { } a || ChatVideoRangePolicy.ParseMark(last) is not { } b
            || a < TimeSpan.Zero || b <= a || b > TimeSpan.FromSeconds(StoryNarrationWav.MaximumSeconds)) return false;
        start = (int)(a.Ticks / TimeSpan.TicksPerMillisecond);
        end = (int)(b.Ticks / TimeSpan.TicksPerMillisecond);
        return start < end;
    }

    private static bool TryNarrationTrimLength(string text, out int milliseconds)
    {
        milliseconds = 0;
        if (ChatVideoRangePolicy.ParseMark(text) is not { } length || length <= TimeSpan.Zero
            || length >= TimeSpan.FromSeconds(StoryNarrationWav.MaximumSeconds)) return false;
        milliseconds = (int)(length.Ticks / TimeSpan.TicksPerMillisecond);
        return true;
    }

    internal const string CheckSceneNarration = "check-narration";

    private static readonly Regex CheckSceneNarrationFollowUp = new(
        @"\A(?:check narration for storyboard scene (?<number>[1-9][0-9]?)|controlla la narrazione della scena (?<number>[1-9][0-9]?) dello storyboard)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static string? TryCheckSceneNarrationFollowUp(string text)
    {
        int prefix = PrefixLength(text, "check narration for storyboard scene", "controlla la narrazione della scena");
        if (prefix == 0 || (text.Length > prefix && text[prefix] != '.' && !char.IsWhiteSpace(text[prefix]))
            || text.EndsWith('?')) return null;
        if (!IsBoundedLine(text, 108)) return CheckSceneNarration;
        if (text.EndsWith('.')) text = text[..^1].TrimEnd();
        Match match = CheckSceneNarrationFollowUp.Match(text);
        return match.Success && TryCanonicalFocusedSceneNumber(match.Groups["number"].Value, out int number)
            ? FormattableString.Invariant($"{CheckSceneNarration} {number}") : CheckSceneNarration;
    }

    private static readonly Regex NarrateSceneFollowUp = new(
        @"^(?:(?:narrate storyboard scene|(?<replace>replace narration for storyboard scene)) (?<number>-?[0-9]+)(?: with voice (?<voice>[a-z0-9_-]{1,40}))?|(?:narra la scena|(?<replace>sostituisci la narrazione della scena)) (?<number>-?[0-9]+) dello storyboard(?: con la voce (?<voice>[a-z0-9_-]{1,40}))?):(?<line>[\s\S]*)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string? TryStoryboardNarrationFollowUp(string text)
    {
        bool english = text.StartsWith("narrate storyboard scene ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("replace narration for storyboard scene ", StringComparison.OrdinalIgnoreCase);
        bool italian = (text.StartsWith("narra la scena ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("sostituisci la narrazione della scena ", StringComparison.OrdinalIgnoreCase))
            && text.Contains(" dello storyboard", StringComparison.OrdinalIgnoreCase);
        if (!english && !italian) return null;
        if (text.Length > 2400) return "invalid";
        Match match = NarrateSceneFollowUp.Match(text);
        if (!match.Success) return "invalid";
        string line = match.Groups["line"].Value.Trim();
        if (!TrySceneNumber(match.Groups["number"].Value, out int scene)
            || !IsBoundedLine(line, MaximumNarrationTextLength)) return "invalid";
        string command = match.Groups["replace"].Success ? "narration-replace" : "narrate";
        string voice = match.Groups["voice"].Value;
        return voice.Length == 0
            ? FormattableString.Invariant($"{command} {scene} {line}")
            : IsNarrationVoice(voice) ? FormattableString.Invariant($"{command}-voice {scene} {voice.ToLowerInvariant()} {line}") : "invalid";
    }

    private static readonly Regex RemoveSceneFollowUp = new(
        @"^(?:remove scene ([0-9]{1,2}) from the storyboard|rimuovi la scena ([0-9]{1,2}) dallo storyboard)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex MoveSceneFollowUp = new(
        @"^(?:move storyboard scene (?<source>[0-9]{1,2}) to position (?<destination>[0-9]{1,2})|sposta la scena (?<source>[0-9]{1,2}) dello storyboard in posizione (?<destination>[0-9]{1,2}))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex SwapScenesFollowUp = new(
        @"^(?:swap storyboard scenes (?<a>[0-9]{1,2}) and (?<b>[0-9]{1,2})|scambia le scene (?<a>[0-9]{1,2}) e (?<b>[0-9]{1,2}) dello storyboard)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string? TrySceneSwapFollowUp(string text)
    {
        if (text.Length > 96 || text.Any(char.IsControl)) return null;
        if (text.EndsWith('.')) text = text[..^1].TrimEnd();
        Match swap = SwapScenesFollowUp.Match(text);
        if (!swap.Success) return null;
        return TrySceneNumber(swap.Groups["a"].Value, out int a)
            && TrySceneNumber(swap.Groups["b"].Value, out int b) && a != b
            ? FormattableString.Invariant($"swap {a} {b}") : "invalid";
    }

    private static readonly Regex EditSceneFollowUp = new(
        @"^(?:edit storyboard scene (?<number>[0-9]{1,2})|modifica la scena (?<number>[0-9]{1,2}) dello storyboard):(?<fields>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ScenePromptFollowUp = new(
        @"^(?:change storyboard scene (?<number>[0-9]{1,2}) (?<field>still|motion)|cambia (?<field>immagine|movimento) della scena (?<number>[0-9]{1,2}) dello storyboard):(?<prompt>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string? TryScenePromptFollowUp(string text)
    {
        if (text.Length > 2400) return null;
        Match match = ScenePromptFollowUp.Match(text);
        if (!match.Success) return null;
        string prompt = match.Groups["prompt"].Value.Trim();
        if (text.Any(char.IsControl) || !TrySceneNumber(match.Groups["number"].Value, out int scene)
            || !IsScenePrompt(prompt)) return "invalid";
        string field = match.Groups["field"].Value.ToLowerInvariant() is "still" or "immagine" ? "still" : "motion";
        return FormattableString.Invariant($"edit-{field} {scene} {prompt}");
    }

    private static bool IsScenePrompt(string prompt) => IsBoundedLine(prompt, 1000) && !prompt.Contains('|');

    private static string? TryStoryboardRenameFollowUp(string text)
    {
        int renameLength = PrefixLength(text, "rename the character storyboard:", "rinomina lo storyboard del personaggio:");
        if (renameLength == 0) return null;
        if (!IsBoundedLine(text, renameLength + 1 + 96)) return "invalid";
        string title = text[renameLength..].Trim();
        return IsStoryboardRenameTitle(title) ? "rename " + title : "invalid";
    }

    private static readonly Regex SceneInsertFollowUp = new(
        @"^(?:insert before storyboard scene (?<number>[0-9]{1,2})|inserisci prima della scena (?<number>[0-9]{1,2}) dello storyboard):(?<fields>.*)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static string? TryStoryboardInsertFollowUp(string text)
    {
        if (text.Length > 2400) return null;
        Match match = SceneInsertFollowUp.Match(text);
        if (!match.Success) return null;
        string fields = match.Groups["fields"].Value.Trim();
        return !text.Any(char.IsControl) && TrySceneNumber(match.Groups["number"].Value, out int position)
            && ParseScene("pending", fields) != null
            ? FormattableString.Invariant($"insert {position} {fields}") : "invalid";
    }

    private static readonly Regex SceneTitleFollowUp = new(
        @"^(?:rename storyboard scene (?<number>[0-9]{1,2})|rinomina la scena (?<number>[0-9]{1,2}) dello storyboard):(?<title>.*)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static string? TryStoryboardSceneTitleFollowUp(string text)
    {
        if (text.Length > 160) return null;
        Match match = SceneTitleFollowUp.Match(text);
        if (!match.Success) return null;
        string title = match.Groups["title"].Value.Trim();
        return !text.Any(char.IsControl) && TrySceneNumber(match.Groups["number"].Value, out int scene)
            && IsSceneTitle(title) ? FormattableString.Invariant($"rename-scene {scene} {title}") : "invalid";
    }

    private static readonly Regex DuplicateSceneFollowUp = new(
        @"^(?:duplicate storyboard scene (?<number>[0-9]{1,2})(?: before scene (?<before>[0-9]{1,2}))?|duplica la scena (?<number>[0-9]{1,2}) dello storyboard(?: prima della scena (?<before>[0-9]{1,2}))?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string? TryStoryboardDuplicateFollowUp(string text)
    {
        const string english = "duplicate storyboard scene";
        const string italian = "duplica la scena";
        const string italianSuffix = "dello storyboard";
        string? argument = DuplicateArgument(text, english);
        bool englishCommand = argument is not null
            && (IsDuplicateStub(argument) || StartsLikeDuplicateNumber(argument));
        argument = DuplicateArgument(text, italian);
        bool italianCommand = argument is not null
            && (string.Equals(argument, italianSuffix, StringComparison.OrdinalIgnoreCase)
                || string.Equals(argument, italianSuffix + ".", StringComparison.OrdinalIgnoreCase)
                || HasImmediateDuplicateSuffix(argument, italianSuffix));
        if (!englishCommand && !italianCommand) return null;
        if (!IsBoundedLine(text, 96)) return "invalid";
        if (text.EndsWith('.')) text = text[..^1].TrimEnd();
        Match match = DuplicateSceneFollowUp.Match(text);
        if (!match.Success || !TrySceneNumber(match.Groups["number"].Value, out int scene)) return "invalid";
        if (!match.Groups["before"].Success) return FormattableString.Invariant($"duplicate {scene}");
        return TrySceneNumber(match.Groups["before"].Value, out int before)
            ? FormattableString.Invariant($"duplicate {scene} before {before}") : "invalid";
    }

    private static string? DuplicateArgument(string text, string prefix)
    {
        if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        if (text.Length != prefix.Length && !char.IsWhiteSpace(text[prefix.Length]) && text[prefix.Length] != '.')
            return null;
        return text[prefix.Length..].TrimStart(' ');
    }

    private static bool IsDuplicateStub(string text) => text is "" or ".";

    private static bool StartsLikeDuplicateNumber(string text) => text.Length != 0
        && (char.IsDigit(text[0]) || text[0] is '+' or '-' || char.IsControl(text[0]));

    private static bool HasImmediateDuplicateSuffix(string argument, string suffix)
    {
        if (!StartsLikeDuplicateNumber(argument)) return false;
        int offset = 0;
        while (offset < argument.Length && (char.IsWhiteSpace(argument[offset]) || char.IsControl(argument[offset])))
            offset++;
        int tokenStart = offset;
        if (offset < argument.Length && argument[offset] is '+' or '-') offset++;
        while (offset < argument.Length && char.IsDigit(argument[offset])) offset++;
        if (offset == tokenStart || offset == argument.Length
            || !(char.IsWhiteSpace(argument[offset]) || char.IsControl(argument[offset])))
            return false;
        do { offset++; }
        while (offset < argument.Length && (char.IsWhiteSpace(argument[offset]) || char.IsControl(argument[offset])));
        return argument.AsSpan(offset).StartsWith(suffix, StringComparison.OrdinalIgnoreCase)
            && (offset + suffix.Length == argument.Length || !char.IsLetterOrDigit(argument[offset + suffix.Length]));
    }

    private static bool IsReopenStoryFollowUp(string text)
    {
        if (text.Length > 96) return false;
        if (text.EndsWith('.')) text = text[..^1].TrimEnd();
        return text.Equals("reopen the character storyboard", StringComparison.OrdinalIgnoreCase)
            || text.Equals("riapri lo storyboard del personaggio", StringComparison.OrdinalIgnoreCase);
    }

    internal const string ComparePromptEdit = "compare-prompt-edit";
    internal const string TextStoryboardPermutation = "plan-reorder-all";

    private static string? TryTextStoryboardPermutationFollowUp(string text)
    {
        foreach (string lead in new[] { "reorder text storyboard scenes:", "riordina le scene dello storyboard testuale:" })
        {
            if (!text.StartsWith(lead, StringComparison.OrdinalIgnoreCase)) continue;
            if (text.Length - lead.Length > 96) return TextStoryboardPermutation;
            string tail = text[lead.Length..];
            return TryTextStoryboardPermutation(tail, out _)
                ? TextStoryboardPermutation + " " + tail.Trim(' ') : TextStoryboardPermutation;
        }
        return null;
    }

    internal static bool TryTextStoryboardPermutation(string text, out int[] order)
    {
        order = [];
        if (text.Length is < 3 or > 96 || text.Any(char.IsControl)) return false;
        string[] fields = text.Split(',');
        if (fields.Length is < 2 or > MaximumScenes) return false;
        var seen = new HashSet<int>();
        var numbers = new int[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            string token = fields[i].Trim(' ');
            if (!TrySceneNumber(token, out int ordinal) || ordinal > fields.Length
                || token != ordinal.ToString(CultureInfo.InvariantCulture) || !seen.Add(ordinal)) return false;
            numbers[i] = ordinal;
        }
        order = numbers;
        return true;
    }

    internal const string ReviewTextStoryboardReorder = "plan-review-last-reorder";

    private static bool IsTextStoryboardReorderReviewFollowUp(string text)
    {
        if (!IsBoundedLine(text, 96)) return false;
        if (text.EndsWith('.')) text = text[..^1].TrimEnd(' ');
        return text.Equals("review the last reorder in the text-only storyboard", StringComparison.OrdinalIgnoreCase)
            || text.Equals("rivedi l’ultimo riordino dello storyboard testuale", StringComparison.OrdinalIgnoreCase)
            || text.Equals("rivedi l'ultimo riordino dello storyboard testuale", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsStoryboardPromptComparisonCommand(string command) =>
        command.StartsWith(ComparePromptEdit, StringComparison.OrdinalIgnoreCase)
        && (command.Length == ComparePromptEdit.Length || char.IsWhiteSpace(command[ComparePromptEdit.Length]));

    private static bool IsStoryboardPromptComparisonFollowUp(string text)
    {
        if (!IsBoundedLine(text, 96)) return false;
        if (text.EndsWith('.')) text = text[..^1].TrimEnd(' ');
        return text.Equals("compare the last storyboard prompt edit", StringComparison.OrdinalIgnoreCase)
            || text.Equals("confronta l’ultima modifica dei prompt dello storyboard", StringComparison.OrdinalIgnoreCase)
            || text.Equals("confronta l'ultima modifica dei prompt dello storyboard", StringComparison.OrdinalIgnoreCase);
    }

    internal const string NamedSceneEdit = "edit-named";
    internal const string NamedSceneStillEdit = "edit-named-still";
    internal const string NamedSceneMotionEdit = "edit-named-motion";
    internal const string NamedSceneTitleEdit = "rename-named-scene";

    internal static bool IsNamedStoryboardSceneEditCommand(string command)
    {
        return IsOperation(NamedSceneEdit) || IsOperation(NamedSceneStillEdit)
            || IsOperation(NamedSceneMotionEdit) || IsOperation(NamedSceneTitleEdit);

        bool IsOperation(string operation) =>
            command.StartsWith(operation, StringComparison.OrdinalIgnoreCase)
            && (command.Length == operation.Length || char.IsWhiteSpace(command[operation.Length]));
    }

    private static string? TryNamedStoryboardSceneEditFollowUp(string text)
    {
        const string englishStill = "change the still prompt for storyboard scene named";
        int stillPrefix = PrefixLength(text, englishStill,
            "cambia la descrizione dell’immagine della scena dello storyboard intitolata");
        if (stillPrefix == 0) stillPrefix = PrefixLength(text, englishStill,
            "cambia la descrizione dell'immagine della scena dello storyboard intitolata");
        int motionPrefix = stillPrefix == 0 ? PrefixLength(text, "change the motion prompt for storyboard scene named",
            "cambia la descrizione del movimento della scena dello storyboard intitolata") : 0;
        int titlePrefix = stillPrefix == 0 && motionPrefix == 0 ? PrefixLength(text, "rename storyboard scene named",
            "rinomina la scena dello storyboard intitolata") : 0;
        int prefix = stillPrefix != 0 ? stillPrefix : motionPrefix != 0 ? motionPrefix : titlePrefix != 0 ? titlePrefix
            : PrefixLength(text, "edit storyboard scene named", "modifica la scena dello storyboard intitolata");
        if (prefix == 0 || text.Length <= prefix || !char.IsWhiteSpace(text[prefix])) return null;
        ReadOnlySpan<char> tail = text.AsSpan(prefix).TrimStart();
        if (tail.IsEmpty || MatchingSceneQuote(tail[0]) == default) return null;
        string operation = stillPrefix != 0 ? NamedSceneStillEdit : motionPrefix != 0 ? NamedSceneMotionEdit
            : titlePrefix != 0 ? NamedSceneTitleEdit : NamedSceneEdit;
        int limit = operation == NamedSceneTitleEdit ? 256 : operation is NamedSceneStillEdit or NamedSceneMotionEdit ? 1200 : 2400;
        return IsBoundedLine(text, limit) ? operation + " " + tail.ToString() : operation;
    }

    private static char MatchingSceneQuote(char first) => first switch { '"' => '"', '“' => '”', '«' => '»', _ => default };

    private static StoryCommand ParseNamedStoryboardSceneEdit(string value, string operation)
    {
        if (value.Length < 4) return new("invalid", string.Empty);
        char closing = MatchingSceneQuote(value[0]);
        if (closing == default) return new("invalid", string.Empty);
        int close = value.IndexOf(closing, 1);
        if (close < 2 || !TryReadQuotedSceneTitle(value.AsSpan(0, close + 1), out var title))
            return new("invalid", string.Empty);
        ReadOnlySpan<char> rest = value.AsSpan(close + 1).TrimStart(' ');
        if (rest.IsEmpty || rest[0] != ':') return new("invalid", string.Empty);
        string fields = rest[1..].Trim().ToString();
        if (operation is NamedSceneStillEdit or NamedSceneMotionEdit)
            return IsScenePrompt(fields) && !fields.Contains('|')
                ? new(operation, fields, TargetTitle: title) : new("invalid", string.Empty);
        if (operation == NamedSceneTitleEdit)
            return IsSceneTitle(fields) && !fields.Contains('|')
                ? new(NamedSceneTitleEdit, fields, TargetTitle: title) : new("invalid", string.Empty);
        return ParseScene("pending", fields) is not null
            ? new(NamedSceneEdit, fields, TargetTitle: title) : new("invalid", string.Empty);
    }

    private const string NamedSceneInspection = "show-scene-title";
    internal const string FindTextStoryboardScenes = "find-text-scene-titles";
    internal const string FindStoryboardScenes = "find-scene-titles";

    internal static bool IsStoryboardTitleSearchCommand(string command) => HasCommandPrefix(command, FindStoryboardScenes);


    internal static bool IsNamedStoryboardSceneInspection(string command) =>
        command.StartsWith(NamedSceneInspection, StringComparison.OrdinalIgnoreCase)
        && (command.Length == NamedSceneInspection.Length || char.IsWhiteSpace(command[NamedSceneInspection.Length]));

    private static string? TryNamedStoryboardSceneFollowUp(string text) =>
        TryQuotedStoryboardTitleFollowUp(text, "show storyboard scene named",
            "mostra la scena dello storyboard intitolata", NamedSceneInspection);

    private static string? TryQuotedStoryboardTitleFollowUp(string text, string english, string italian, string operation)
    {
        int prefix = PrefixLength(text, english, italian);
        if (prefix == 0 || text.Length <= prefix || !char.IsWhiteSpace(text[prefix])
            || text.EndsWith('?')) return null;
        ReadOnlySpan<char> tail = text.AsSpan(prefix).TrimStart();
        if (tail.IsEmpty || tail[0] is not ('"' or '“' or '«')) return null;
        if (tail[^1] == '.') tail = tail[..^1];
        // Once the user supplies a quoted imperative, keep even malformed input
        // under the local guard rather than passing saved-story intent to a model.
        return IsBoundedLine(text, 150) && TryReadQuotedSceneTitle(tail, out _)
            ? operation + " " + tail.ToString() : operation;
    }

    private static bool TryReadQuotedSceneTitle(ReadOnlySpan<char> quoted, out string title)
    {
        title = string.Empty;
        if (quoted.Length is < 3 or > 98) return false;
        char closing = MatchingSceneQuote(quoted[0]);
        if (closing == default || quoted[^1] != closing || quoted[1..^1].IndexOfAny(quoted[0], closing) >= 0)
            return false;
        string candidate = quoted[1..^1].ToString();
        if (!IsSceneTitle(candidate)) return false;
        title = candidate;
        return true;
    }

    internal static bool IsStoryboardSceneRangeCommand(string command)
    {
        const string operation = "show-scenes";
        return command.StartsWith(operation, StringComparison.OrdinalIgnoreCase)
            && (command.Length == operation.Length || char.IsWhiteSpace(command[operation.Length]));
    }

    private static string? TryStoryboardSceneRangeFollowUp(string text)
    {
        const string english = "show storyboard scenes";
        const string italian = "mostra le scene dalla";
        int prefix = PrefixLength(text, english, italian);
        if (prefix == 0 || (text.Length > prefix && !char.IsWhiteSpace(text[prefix]) && text[prefix] != '.'))
            return null;
        bool isItalian = prefix == italian.Length;
        const string suffix = " dello storyboard";
        if (text.EndsWith('?')) return null;
        ReadOnlySpan<char> tail = text.AsSpan(prefix).TrimStart(' ');
        // Do not claim ordinary prose about storyboard scenes.
        if (!tail.IsEmpty && tail[0] != '.' && tail[0] is not ('+' or '-')
            && !char.IsDigit(tail[0]) && !char.IsControl(tail[0]))
            return null;
        if (!IsBoundedLine(text, 96)) return "show-scenes";
        if (text.EndsWith('.')) text = text[..^1].TrimEnd();
        if (isItalian && !text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return "show-scenes";
        string argument = (isItalian ? text[prefix..^suffix.Length] : text[prefix..]).Trim();
        string[] fields = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length == 3 && fields[1].Equals(isItalian ? "alla" : "to", StringComparison.OrdinalIgnoreCase)
            && TrySceneNumber(fields[0], out int first) && TrySceneNumber(fields[2], out int last) && first < last
            ? FormattableString.Invariant($"show-scenes {first} {last}") : "show-scenes";
    }

    internal const string CompareStoryboardScenes = "compare-scenes";

    internal const string CompareNamedStoryboardScenes = "compare-scenes-named";
    private const string CompareNamedStoryboardScenesEnglish = "compare storyboard scene named ";
    private const string CompareNamedStoryboardScenesItalian = "confronta la scena dello storyboard intitolata ";

    internal static bool IsStoryboardScenePairCommand(string command) =>
        HasCommandPrefix(command, CompareStoryboardScenes) || HasCommandPrefix(command, CompareNamedStoryboardScenes);

    private static bool HasCommandPrefix(string text, string prefix) =>
        text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        && (text.Length == prefix.Length || char.IsWhiteSpace(text[prefix.Length]));

    internal const string MoveStoryboardSceneBefore = "move-before";
    internal const string MoveNamedStoryboardSceneRelative = "move-relative-named";
    internal const string MoveStoryboardSceneAfter = "move-after";
    private const string MoveNamedSceneEnglish = "move storyboard scene named ";
    private const string MoveNamedSceneItalian = "sposta la scena dello storyboard intitolata ";
    private static readonly Regex NumberedRelativeMove = new(
        @"\A(?:move storyboard scene (?<from>[0-9]{1,2}) (?:before|(?<after>after)) scene (?<anchor>[0-9]{1,2})|sposta la scena (?<from>[0-9]{1,2}) dello storyboard (?:prima della|(?<after>dopo la)) scena (?<anchor>[0-9]{1,2}))\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool IsStoryboardRelativeMoveCommand(string command) =>
        HasCommandPrefix(command, MoveStoryboardSceneBefore) || HasCommandPrefix(command, MoveStoryboardSceneAfter)
        || HasCommandPrefix(command, MoveNamedStoryboardSceneRelative);

    private static string? TryStoryboardRelativeMoveFollowUp(string text)
    {
        int prefix = PrefixLength(text, MoveNamedSceneEnglish, MoveNamedSceneItalian);
        if (prefix > 0 && prefix < text.Length && MatchingSceneQuote(text[prefix]) != default && !text.EndsWith('?'))
            return IsBoundedLine(text, 320) ? MoveNamedStoryboardSceneRelative + " " + text : MoveNamedStoryboardSceneRelative;
        if (!IsBoundedLine(text, 96)) return null;
        Match match = NumberedRelativeMove.Match(text);
        return match.Success ? FormattableString.Invariant($"{(match.Groups["after"].Success ? MoveStoryboardSceneAfter : MoveStoryboardSceneBefore)} {match.Groups["from"].Value} {match.Groups["anchor"].Value}")
            : null;
    }

    internal const string SwapNamedStoryboardScenes = "swap-scenes-named";
    private const string SwapNamedStoryboardScenesEnglish = "swap storyboard scenes named ";
    private const string SwapNamedStoryboardScenesItalian = "scambia le scene dello storyboard intitolate ";

    internal static bool IsNamedStoryboardSwapCommand(string command) => HasCommandPrefix(command, SwapNamedStoryboardScenes);

    private static string? TryNamedStoryboardSwapFollowUp(string text)
    {
        int prefix = PrefixLength(text, SwapNamedStoryboardScenesEnglish, SwapNamedStoryboardScenesItalian);
        if (prefix == 0 || text.EndsWith('?') || prefix == text.Length || MatchingSceneQuote(text[prefix]) == default)
            return null;
        return IsBoundedLine(text, 320) ? SwapNamedStoryboardScenes + " " + text : SwapNamedStoryboardScenes;
    }

    private static string? TryNamedStoryboardScenePairFollowUp(string text)
    {
        int prefix = PrefixLength(text, CompareNamedStoryboardScenesEnglish, CompareNamedStoryboardScenesItalian);
        if (prefix == 0 || text.Length == prefix || text.EndsWith('?') || MatchingSceneQuote(text[prefix]) == default)
            return null;
        return IsBoundedLine(text, 320) ? CompareNamedStoryboardScenes + " " + text : CompareNamedStoryboardScenes;
    }

    private static StoryCommand ParseNamedStoryboardScenePair(string text, string operation)
    {
        var invalid = new StoryCommand("invalid", string.Empty);
        bool swap = operation == SwapNamedStoryboardScenes;
        bool move = operation == MoveNamedStoryboardSceneRelative;
        string english = swap ? SwapNamedStoryboardScenesEnglish : move ? MoveNamedSceneEnglish : CompareNamedStoryboardScenesEnglish;
        string italian = swap ? SwapNamedStoryboardScenesItalian : move ? MoveNamedSceneItalian : CompareNamedStoryboardScenesItalian;
        int prefix = PrefixLength(text, english, italian);
        if (prefix == 0 || text.Length == prefix || !IsBoundedLine(text, 320)) return invalid;
        var rest = text.AsSpan(prefix);
        char end = MatchingSceneQuote(rest[0]);
        if (end == default) return invalid;
        int close = rest[1..].IndexOf(end) + 1;
        string separator = swap ? (prefix == english.Length ? " and " : " e ")
            : move ? (prefix == english.Length ? " before scene named " : " prima della scena intitolata ")
            : (prefix == english.Length ? " with scene named " : " con la scena intitolata ");
        string afterSeparator = prefix == english.Length ? " after scene named " : " dopo la scena intitolata ";
        bool after = move && close >= 2 && rest[(close + 1)..].StartsWith(afterSeparator, StringComparison.OrdinalIgnoreCase);
        if (after) separator = afterSeparator;
        if (close < 2 || !TryReadQuotedSceneTitle(rest[..(close + 1)], out string first)
            || !rest[(close + 1)..].StartsWith(separator, StringComparison.OrdinalIgnoreCase)) return invalid;
        var tail = rest[(close + 1 + separator.Length)..];
        if (!tail.IsEmpty && tail[^1] == '.') tail = tail[..^1];
        return TryReadQuotedSceneTitle(tail, out string second)
            ? new(operation, first, TargetTitle: second, AfterAnchor: after) : invalid;
    }

    internal static (int First, int Second)? BindNamedStoryboardScenePair(Storyboard board, StoryCommand command) =>
        command.Operation == CompareNamedStoryboardScenes ? ResolveNamedStoryboardScenePair(board, command) : null;

    internal static (int First, int Second)? BindNamedStoryboardSwap(Storyboard board, StoryCommand command) =>
        command.Operation == SwapNamedStoryboardScenes ? ResolveNamedStoryboardScenePair(board, command) : null;

    private static (int First, int Second)? ResolveNamedStoryboardScenePair(Storyboard board, StoryCommand command) =>
        command.TargetTitle is { } title
        && NamedSceneOrdinals(board, command.Text) is [int first]
        && NamedSceneOrdinals(board, title) is [int second] && first != second
            ? (first, second) : null;

    private static string? TryStoryboardScenePairFollowUp(string text)
    {
        const string english = "compare storyboard scenes";
        const string italian = "confronta le scene";
        int prefix = PrefixLength(text, english, italian);
        if (prefix == 0 || (text.Length > prefix && !char.IsWhiteSpace(text[prefix]) && text[prefix] != '.')
            || text.EndsWith('?')) return null;
        ReadOnlySpan<char> tail = text.AsSpan(prefix).TrimStart(' ');
        if (!tail.IsEmpty && tail[0] != '.' && tail[0] is not ('+' or '-')
            && !char.IsDigit(tail[0]) && !char.IsControl(tail[0])) return null;
        bool isItalian = prefix == italian.Length;
        const string suffix = " dello storyboard";
        if (!IsBoundedLine(text, 96)) return CompareStoryboardScenes;
        if (text.EndsWith('.')) text = text[..^1].TrimEnd();
        if (isItalian && !text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return null;
        string argument = (isItalian ? text[prefix..^suffix.Length] : text[prefix..]).Trim();
        string[] fields = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length == 3 && fields[1].Equals(isItalian ? "e" : "and", StringComparison.OrdinalIgnoreCase)
            && TrySceneNumber(fields[0], out int first) && TrySceneNumber(fields[2], out int second) && first != second
            ? FormattableString.Invariant($"{CompareStoryboardScenes} {first} {second}") : CompareStoryboardScenes;
    }

    internal const string ShowStoryboardProgress = "progress";

    internal static bool IsStoryboardProgressCommand(string command) =>
        command.StartsWith(ShowStoryboardProgress, StringComparison.OrdinalIgnoreCase)
        && (command.Length == ShowStoryboardProgress.Length || char.IsWhiteSpace(command[ShowStoryboardProgress.Length]));

    private static bool IsStoryboardProgressFollowUp(string text)
    {
        if (!IsBoundedLine(text, 96)) return false;
        if (text[^1] is '.' or '?') text = text[..^1].TrimEnd();
        return text.Equals("show storyboard progress", StringComparison.OrdinalIgnoreCase)
            || text.Equals("mostra l’avanzamento dello storyboard", StringComparison.OrdinalIgnoreCase)
            || text.Equals("mostra l'avanzamento dello storyboard", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStoryboardChecklistFollowUp(string text)
    {
        if (text.Length > 96) return false;
        if (text.EndsWith('.')) text = text[..^1].TrimEnd();
        return text.Equals("show storyboard checklist", StringComparison.OrdinalIgnoreCase)
            || text.Equals("mostra la checklist dello storyboard", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryExplicitStoryFollowUp(string text)
    {
        int renamePrefix = PrefixLength(text, "rename the text-only storyboard:", "rinomina lo storyboard testuale:");
        if (renamePrefix != 0)
        {
            if (!IsBoundedLine(text, renamePrefix + 1 + 96)) return TextStoryRenameCommand;
            string title = text[renamePrefix..].Trim();
            return IsStoryboardRenameTitle(title) ? TextStoryRenameCommand + " " + title : TextStoryRenameCommand;
        }
        int planPrefix = PrefixLength(text, "start a storyboard:", "inizia uno storyboard:");
        if (planPrefix != 0)
        {
            if (!IsBoundedLine(text, planPrefix + 1 + 96)) return TextStoryStartCommand;
            string title = text[planPrefix..].Trim();
            return IsBoundedLine(title, 96) ? TextStoryStartCommand + " " + title : TextStoryStartCommand;
        }
        int startLength = PrefixLength(text, "start a character storyboard:", "inizia uno storyboard del personaggio:");
        if (startLength > 0)
        {
            if (!IsBoundedLine(text, startLength + 1 + 96)) return null;
            string title = text[startLength..].Trim();
            return IsBoundedLine(title, 96) ? "start " + title : null;
        }
        const string addEnglish = "add storyboard scene:";
        const string addItalian = "aggiungi una scena allo storyboard:";
        int prefixLength = PrefixLength(text, addEnglish, addItalian);
        if (prefixLength > 0)
        {
            if (!IsBoundedLine(text, prefixLength + 1 + MaximumSceneTextLength)) return null;
            string fields = text[prefixLength..].Trim();
            return ParseScene("pending", fields) == null ? null : "scene " + fields;
        }
        if (IsBoundedLine(text, 64 + MaximumSceneTextLength))
        {
            Match edit = EditSceneFollowUp.Match(text);
            if (edit.Success && TrySceneNumber(edit.Groups["number"].Value, out int sceneNumber))
            {
                string fields = edit.Groups["fields"].Value.Trim();
                if (ParseScene("pending", fields) != null)
                    return FormattableString.Invariant($"edit {sceneNumber} {fields}");
            }
        }
        if (text.Length > 96) return null;
        if (text.EndsWith('.')) text = text[..^1].TrimEnd();
        Match removal = RemoveSceneFollowUp.Match(text);
        if (removal.Success && TrySceneNumber(removal.Groups[1].Success ? removal.Groups[1].Value : removal.Groups[2].Value,
                out int scene))
            return "remove " + scene.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Match movement = MoveSceneFollowUp.Match(text);
        if (movement.Success && TrySceneNumber(movement.Groups["source"].Value, out int source)
            && TrySceneNumber(movement.Groups["destination"].Value, out int destination))
            return FormattableString.Invariant($"move {source} {destination}");
        return text.ToLowerInvariant() switch
        {
            "restore the last removed storyboard scene" or "ripristina l’ultima scena rimossa dallo storyboard"
                or "ripristina l'ultima scena rimossa dallo storyboard" => "restore",
            "undo the last storyboard move" or "annulla l’ultimo spostamento dello storyboard"
                or "annulla l'ultimo spostamento dello storyboard" => "undo-move",
            "undo the last scene prompt edit in the text-only storyboard"
                or "annulla l’ultima modifica dei prompt nello storyboard testuale"
                or "annulla l'ultima modifica dei prompt nello storyboard testuale" => TextStoryUndoPromptCommand,
            "undo the last storyboard prompt edit" or "annulla l’ultima modifica dei prompt dello storyboard"
                or "annulla l'ultima modifica dei prompt dello storyboard" => "undo-prompt-edit",
            "show the character storyboard" or "mostra lo storyboard del personaggio"
                or "show the storyboard" or "mostra lo storyboard" => "show",
            "reopen the text-only storyboard" or "riapri lo storyboard testuale" => TextStoryReopenCommand,
            "close the text-only storyboard" or "chiudi lo storyboard testuale" => "plan-close",
            "close the character storyboard" or "chiudi lo storyboard del personaggio" => "close",
            "render the missing storyboard scenes" or "genera le scene mancanti dello storyboard" => "render",
            "export the storyboard with narration" or "esporta lo storyboard con la narrazione" or "esporta lo storyboard con narrazione" => "assemble-narrated",
            _ => null
        };
    }

    private static int PrefixLength(string text, string english, string italian) =>
        text.StartsWith(english, StringComparison.OrdinalIgnoreCase) ? english.Length
            : text.StartsWith(italian, StringComparison.OrdinalIgnoreCase) ? italian.Length : 0;

    internal static bool IsLocalTurn(ChatMessage message) =>
        message.CharacterReferenceAction is Pin or PinSet or UseSetReference or Clear or Edit or Notice or Render or Video or VideoRender
            or StoryStart or StoryTextStart or StoryTextRename or StoryClose or StoryReopen or StoryRename or StoryScene or StoryInsert or StoryEdit or StoryMove or StoryUndoMove
            or StoryUndoPromptEdit or StoryTextUndoPromptEdit or StoryRemove or StoryRestore or StorySummary or StoryNarration or StoryNarrationClear
            or StoryComicDraft or StoryComicDiscussion;

    internal static bool IsComicTurn(ChatMessage message) =>
        message.ComicStory is not null || message.CharacterReferenceAction is StoryComicDraft or StoryComicDiscussion;

    internal static bool IsStoryTurn(ChatMessage message) =>
        message.CharacterReferenceAction is StoryStart or StoryTextStart or StoryTextRename or StoryClose or StoryReopen or StoryRename or StoryScene or StoryInsert or StoryEdit or StoryMove or StoryUndoMove
            or StoryUndoPromptEdit or StoryTextUndoPromptEdit or StoryRemove or StoryRestore or StorySummary or StoryNarration or StoryNarrationClear
            or StoryComicDraft or StoryComicDiscussion || message.CharacterStorySceneId != null;

    internal static bool IsOwnedBy(Conversation chat, ChatMessage message) =>
        !string.IsNullOrEmpty(chat.Id) && string.Equals(chat.Id, message.CharacterReferenceOwnerId, StringComparison.Ordinal);

    internal static bool CanRecoverMedia(Conversation chat, ChatMessage reply) =>
        reply.MediaJobState != ChatMediaJobReconciler.StoryboardUnconfirmed
        && (!IsLocalTurn(reply) || (reply.Role == "assistant" && IsOwnedBy(chat, reply)
            && ((reply.CharacterReferenceAction == Render && reply.MediaJobKind == "edit")
                || (reply.CharacterReferenceAction == VideoRender && reply.MediaJobKind == "video"))
            && !reply.MediaChainVideoPending && chat.Messages.Contains(reply)
            && !HasPinnedImageEditBinding(chat, reply)
            && (reply.CharacterReferenceAction != VideoRender || VideoReplyKeepsPinnedReference(chat, reply, MaximumBytes))));

    // Generic status/asset responses cannot attest a storyboard clip's
    // exact scope and output-byte receipt. Even a partial marker is
    // meaningful here; never downgrade it to the ordinary video lane.
    internal static bool HasStoryboardVideoBinding(Conversation chat, ChatMessage reply)
    {
        if (reply.Role != "assistant" || reply.CharacterReferenceAction != VideoRender) return false;
        if (Marked(reply)) return true;
        int at = chat.Messages.FindIndex(message => ReferenceEquals(message, reply));
        return at > 0 && chat.Messages[at - 1] is { Role: "user", CharacterReferenceAction: Video } request
            && IsOwnedBy(chat, request) && Marked(request);

        static bool Marked(ChatMessage message) =>
            message.CharacterStorySceneId is not null || message.CharacterStoryScopeId is not null;
    }

    internal static bool CanReattachPersistedMedia(Conversation chat, ChatMessage reply) =>
        CanRecoverMedia(chat, reply) && !HasStoryboardVideoBinding(chat, reply);

    internal static bool TryMarkUnconfirmedStoryboardVideo(Conversation chat, ChatMessage reply, string detail)
    {
        if (chat.IsIncognito || !ChatMediaJobReconciler.NeedsReconcile(reply)
            || !IsOwnedBy(chat, reply) || !chat.Messages.Contains(reply)
            || !HasStoryboardVideoBinding(chat, reply)) return false;
        ChatMediaJobReconciler.MarkStoryboardUnconfirmed(reply, detail);
        return true;
    }

    internal sealed record PinnedVideoReference(ChatMessage Pin, ChatAttachment Image, string Digest);

    internal static PinnedVideoReference? ChoosePinnedVideoReference(Conversation chat, long limit)
    {
        if (chat.IsIncognito || LastPin(chat) is not { } marker) return null;
        var (image, digest) = ChooseEditSource(chat, null, limit);
        if (!IsDigest(digest) || image is null || string.IsNullOrEmpty(image.Id)
            || SingleVideoStill([image], limit) is null) return null;
        return new(marker, image, digest!);
    }

    internal sealed record NumberedPinnedVideoReference(PinnedVideoReference Source, int Number, string SetSha256);

    internal static NumberedPinnedVideoReference? ChooseNumberedPinnedVideoReference(Conversation chat, int number, long limit)
    {
        if (chat.IsIncognito || chat.ParentConversationId is not null || chat.ParentMessageId is not null
            || !LocalStoryboardRenderArchive.IsCanonicalId(chat.Id) || CurrentReferenceSet(chat) is not { } marker
            || !LocalStoryboardRenderArchive.IsCanonicalId(marker.MessageId)
            || chat.Messages.Count(m => string.Equals(m.MessageId, marker.MessageId, StringComparison.OrdinalIgnoreCase)) != 1
            || marker.IsError || marker.IsStreaming || marker.CharacterStorySceneId is not null || marker.CharacterStoryScopeId is not null
            || marker.CharacterStoryLifecycleParentId is not null || marker.ComicStory is not null
            || number < 1 || number > marker.Attachments.Count || marker.CharacterReferenceDigests is not { } digests
            || ReadReferenceReview(chat, limit).Rows.Count != marker.Attachments.Count
            || SingleVideoStill([marker.Attachments[number - 1]], limit) is not { } image
            || marker.Attachments.Any(a => !LocalStoryboardRenderArchive.IsCanonicalId(a.Id)
                || !IsBoundedLine(a.FileName, 256) || !IsBoundedLine(a.LocalPath, 1024)
                || !IsBoundedLine(a.MediaType, 32) || (a.MediaJobId is not null && !IsBoundedLine(a.MediaJobId, 64))))
            return null;
        // Transport equality witness for the already-owned ordered metadata, not media provenance.
        string fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            domain = "parux-numbered-pin-video-v1",
            chat.Id,
            marker.MessageId,
            marker.CharacterReferenceIndex,
            files = marker.Attachments.Select((a, i) => new
            {
                a.Id, a.FileName, a.LocalPath, a.MediaType, a.SizeBytes, a.MediaJobId, Digest = digests[i]
            }).ToArray()
        })));
        return new(new(marker, image, digests[number - 1]), number, fingerprint);
    }

    internal static bool MatchesSavedNumberedVideoPin(Conversation saved, string ownerId, string? pinId,
        int number, string? expectedSet, long limit) =>
        saved.Id == ownerId && ChooseNumberedPinnedVideoReference(saved, number, limit) is { } exact
        && exact.Source.Pin.MessageId == pinId && exact.SetSha256 == expectedSet;

    private static PinnedVideoReference? PinnedSourceForRequest(Conversation chat, ChatMessage request, long limit) =>
        request.CharacterReferenceIndex is int number
            ? ChooseNumberedPinnedVideoReference(chat, number, limit) is { } exact && exact.SetSha256 == request.CharacterReferenceSetSha256
                ? exact.Source : null
            : request.CharacterReferenceSetSha256 is null ? ChoosePinnedVideoReference(chat, limit) : null;

    internal static bool MatchesPinnedVideoRequest(Conversation chat, ChatMessage request, long limit)
    {
        if (request.CharacterReferenceAction != Video || request.Role != "user" || !IsOwnedBy(chat, request)
            || request.CharacterStorySceneId is not null || request.CharacterStoryScopeId is not null
            || !LocalStoryboardRenderArchive.IsCanonicalId(request.CharacterStoryLifecycleParentId)
            || PinnedSourceForRequest(chat, request, limit) is not { } current
            || request.CharacterStoryLifecycleParentId != current.Pin.MessageId
            || !string.Equals(request.CharacterReferenceDigest, current.Digest, StringComparison.OrdinalIgnoreCase)
            || SingleVideoStill(request.Attachments, limit) is not { } image
            || image.Id != current.Image.Id || image.LocalPath != current.Image.LocalPath
            || image.MediaType != current.Image.MediaType || image.SizeBytes != current.Image.SizeBytes)
            return false;
        int pinIndex = chat.Messages.IndexOf(current.Pin);
        return pinIndex >= 0 && chat.Messages.IndexOf(request) > pinIndex
            && chat.Messages.Count(m => m.MessageId == current.Pin.MessageId) == 1;
    }

    internal static bool HasPinnedVideoBinding(Conversation chat, ChatMessage reply)
    {
        if (reply.CharacterReferenceAction != VideoRender) return false;
        int position = chat.Messages.IndexOf(reply);
        return reply.CharacterStoryLifecycleParentId is not null || reply.CharacterReferenceIndex is not null
            || reply.CharacterReferenceSetSha256 is not null || reply.PinnedVideoGeneration is { Version: 2 }
            || (position > 0 && chat.Messages[position - 1] is { CharacterReferenceAction: Video } before
                && (before.CharacterStoryLifecycleParentId is not null || before.CharacterReferenceIndex is not null
                    || before.CharacterReferenceSetSha256 is not null));
    }

    internal static bool VideoReplyKeepsPinnedReference(Conversation chat, ChatMessage reply, long limit)
    {
        if (!HasPinnedVideoBinding(chat, reply)) return true;
        int position = chat.Messages.IndexOf(reply);
        ChatMessage? request = position > 0 ? chat.Messages[position - 1] : null;
        return request is not null && reply.Role == "assistant" && reply.CharacterReferenceAction == VideoRender
            && IsOwnedBy(chat, reply) && reply.CharacterStorySceneId is null && reply.CharacterStoryScopeId is null
            && request.CharacterStoryLifecycleParentId == reply.CharacterStoryLifecycleParentId
            && request.CharacterReferenceIndex == reply.CharacterReferenceIndex
            && request.CharacterReferenceSetSha256 == reply.CharacterReferenceSetSha256
            && MatchesPinnedVideoRequest(chat, request, limit);
    }

    internal sealed record PinnedVideoSnapshot(Conversation Owner, ChatMessage Pin, ChatMessage Request, ChatMessage Reply,
        string OwnerId, string? PinId, string? RequestId, string? ReplyId, int? SelectedIndex,
        string SourceId, string SourcePath, string MediaType, long Size, string Digest, string Prompt,
        int? ReferenceNumber = null, string? ReferenceSetSha256 = null)
    {
        internal ChatAttachment CopySource() => new()
        {
            Id = SourceId, LocalPath = SourcePath, MediaType = MediaType, SizeBytes = Size
        };
    }

    internal static PinnedVideoSnapshot? CapturePinnedVideo(Conversation chat, ChatMessage reply, long limit)
    {
        if (!HasPinnedVideoBinding(chat, reply) || !VideoReplyKeepsPinnedReference(chat, reply, limit)) return null;
        int position = chat.Messages.IndexOf(reply);
        if (position <= 0) return null;
        ChatMessage request = chat.Messages[position - 1];
        var numbered = request.CharacterReferenceIndex is int number
            ? ChooseNumberedPinnedVideoReference(chat, number, limit) : null;
        if (request.CharacterReferenceIndex is not null && numbered is null) return null;
        if ((numbered?.Source ?? ChoosePinnedVideoReference(chat, limit)) is not { } current) return null;
        if (numbered is not null && (request.Attachments[0].FileName != current.Image.FileName
            || request.Attachments[0].MediaJobId != current.Image.MediaJobId)) return null;
        return new(chat, current.Pin, request, reply, chat.Id, current.Pin.MessageId, request.MessageId, reply.MessageId,
            current.Pin.CharacterReferenceIndex, current.Image.Id, current.Image.LocalPath, current.Image.MediaType,
            current.Image.SizeBytes, current.Digest, request.Content, numbered?.Number, numbered?.SetSha256);
    }

    internal static PinnedVideoGenerationRequest? CapturePinnedVideoGeneration(PinnedVideoSnapshot input, MediaJobRequest request)
    {
        if (!LocalStoryboardRenderArchive.IsCanonicalId(input.OwnerId)
            || !LocalStoryboardRenderArchive.IsCanonicalId(input.RequestId) || input.RequestId == input.ReplyId
            || !LocalStoryboardRenderArchive.IsCanonicalId(input.ReplyId)
            || input.Owner.Messages.Count(message => message.MessageId == input.RequestId) != 1
            || input.Owner.Messages.Count(message => message.MessageId == input.ReplyId) != 1
            || !LocalStoryboardRenderArchive.IsCanonicalId(input.PinId)
            || !LocalStoryboardRenderArchive.IsCanonicalId(input.SourceId) || !IsDigest(input.Digest)
            || (input.ReferenceNumber is not null ? !IsDigest(input.ReferenceSetSha256) : input.ReferenceSetSha256 is not null)
            || !IsBoundedLine(input.Prompt, 1600) || request.Type != "video" || request.StoryClip is not null
            || request.Prompt != VideoPrompt(input.Prompt) || request.MediaModelId is not null
            || request.Width is < 256 or > 3840 || request.Width % 8 != 0
            || request.Height is < 256 or > 3840 || request.Height % 8 != 0
            || !double.IsFinite(request.DurationSeconds) || request.DurationSeconds is < 1 or > 60
            || request.Fps is < 8 or > 60 || request.Steps is < 8 or > 60 || request.Seed != -1)
            return null;

        string digest;
        try { digest = Convert.ToHexString(SHA256.HashData(new System.Text.UTF8Encoding(false, true).GetBytes(request.Prompt))); }
        catch (System.Text.EncoderFallbackException) { return null; }
        return new(input.ReferenceNumber is null ? 1 : 2, input.OwnerId, input.PinId!, input.RequestId!, input.ReplyId!, input.SourceId,
            input.Digest, digest, request.Width, request.Height, request.DurationSeconds, request.Fps, request.Steps, request.Seed,
            input.ReferenceNumber, input.ReferenceSetSha256);
    }

    internal static PinnedVideoGenerationRequest? ReadPinnedVideoGeneration(PinnedVideoSnapshot input)
    {
        if (input.Reply.PinnedVideoGeneration is not { } receipt) return null;
        return receipt == CapturePinnedVideoGeneration(input, new MediaJobRequest
        {
            Type = "video", Prompt = VideoPrompt(input.Prompt), Width = receipt.Width, Height = receipt.Height,
            DurationSeconds = receipt.DurationSeconds, Fps = receipt.Fps, Steps = receipt.Steps, Seed = receipt.Seed
        }) ? receipt : null;
    }

    internal static ChatMessage? MatchSavedNumberedPinnedVideo(Conversation saved, PinnedVideoGenerationRequest expected, long limit)
    {
        if (expected is not { Version: 2, ReferenceNumber: int number } || saved.Id != expected.ChatId
            || !MatchesSavedNumberedVideoPin(saved, expected.ChatId, expected.PinId, number, expected.ReferenceSetSha256, limit)
            || saved.Messages.Where(m => m.MessageId == expected.ReplyId).Take(2).ToArray() is not [var reply]
            || CapturePinnedVideo(saved, reply, limit) is not { } exact
            || exact.ReferenceNumber != number || ReadPinnedVideoGeneration(exact) != expected)
            return null;
        return reply;
    }

    internal sealed record PinnedImageEditInput(Conversation Owner, ChatMessage Pin, string OwnerId,
        string PinId, int? SelectedIndex, string SourceId, string SourceName, string SourcePath, string MediaType,
        long Size, string Digest, string Prompt)
    {
        internal ChatAttachment CopySource() => new()
        {
            Id = SourceId, FileName = SourceName, LocalPath = SourcePath, MediaType = MediaType, SizeBytes = Size
        };
    }

    internal static PinnedImageEditInput? CapturePinnedImageEditInput(Conversation chat, string prompt, long limit)
    {
        if (!IsBoundedLine(prompt, 1600) || ChoosePinnedVideoReference(chat, limit) is not { } current
            || !LocalStoryboardRenderArchive.IsCanonicalId(current.Pin.MessageId)
            || chat.Messages.Count(m => m.MessageId == current.Pin.MessageId) != 1)
            return null;
        return new(chat, current.Pin, chat.Id, current.Pin.MessageId!, current.Pin.CharacterReferenceIndex,
            current.Image.Id, current.Image.FileName, current.Image.LocalPath, current.Image.MediaType, current.Image.SizeBytes, current.Digest, prompt);
    }

    internal static bool IsPinnedImageEditRequest(ChatMessage request) =>
        request.CharacterReferenceAction == Edit && request.CharacterStoryLifecycleParentId is not null;

    internal static bool HasPinnedImageEditBinding(Conversation chat, ChatMessage reply)
    {
        if (reply.CharacterReferenceAction != Render) return false;
        int position = chat.Messages.IndexOf(reply);
        return reply.CharacterStoryLifecycleParentId is not null
            || (position > 0 && IsPinnedImageEditRequest(chat.Messages[position - 1]));
    }

    internal sealed record PinnedImageEditSnapshot(PinnedImageEditInput Input, ChatMessage Request, ChatMessage Reply,
        string RequestId, string ReplyId);

    internal static PinnedImageEditSnapshot? CapturePinnedImageEdit(Conversation chat, ChatMessage reply, long limit)
    {
        if (!HasPinnedImageEditBinding(chat, reply) || reply.Role != "assistant" || !IsOwnedBy(chat, reply)
            || reply.CharacterStorySceneId is not null || reply.CharacterStoryScopeId is not null
            || reply.MediaChainVideoPending || reply.Attachments is not { Count: 0 }) return null;
        int position = chat.Messages.IndexOf(reply);
        if (position <= 0) return null;
        ChatMessage request = chat.Messages[position - 1];
        if (!IsPinnedImageEditRequest(request) || request.Role != "user" || !IsOwnedBy(chat, request)
            || request.CharacterStorySceneId is not null || request.CharacterStoryScopeId is not null
            || CapturePinnedImageEditInput(chat, request.Content, limit) is not { } current
            || request.CharacterStoryLifecycleParentId != current.PinId || reply.CharacterStoryLifecycleParentId != current.PinId
            || chat.Messages.IndexOf(current.Pin) >= position - 1
            || !string.Equals(request.CharacterReferenceDigest, current.Digest, StringComparison.OrdinalIgnoreCase)
            || SingleVideoStill(request.Attachments, limit) is not { } image
            || image.Id != current.SourceId || image.FileName != current.SourceName || image.LocalPath != current.SourcePath
            || image.MediaType != current.MediaType || image.SizeBytes != current.Size
            || !LocalStoryboardRenderArchive.IsCanonicalId(request.MessageId)
            || !LocalStoryboardRenderArchive.IsCanonicalId(reply.MessageId)
            || chat.Messages.Count(m => m.MessageId == request.MessageId) != 1
            || chat.Messages.Count(m => m.MessageId == reply.MessageId) != 1)
            return null;
        return new(current, request, reply, request.MessageId!, reply.MessageId!);
    }

    // The existing edit graphs both use SaveImage (PNG). Reuse the bounded PNG envelope and
    // Chat's pixel budget; neither validates decoded pixels or the visual match to the input.
    internal static bool IsPinnedImageEditOutput(ReadOnlySpan<byte> bytes, string? mediaType) =>
        mediaType == "image/png" && PaRuX.Server.LocalPngEnvelope.IsComplete(bytes, MaximumBytes)
        && ChatImageCropGeometry.IsSupportedSize(BinaryPrimitives.ReadInt32BigEndian(bytes[16..]),
            BinaryPrimitives.ReadInt32BigEndian(bytes[20..]));

    internal static (ChatMediaRetryPlan? Plan, ChatAttachment? Source, string? Digest) PlanRenderRetry(
        Conversation chat, ChatMessage reply, long limit)
    {
        bool video = reply.CharacterReferenceAction == VideoRender;
        if ((!video && reply.CharacterReferenceAction != Render) || !CanRecoverMedia(chat, reply)
            || (video && (reply.MediaProgressStage == UnconfirmedPinnedVideoStage
                || !VideoReplyKeepsPinnedReference(chat, reply, limit)))
            || reply.MediaJobState is not (ChatMediaJobReconciler.Failed or ChatMediaJobReconciler.Cancelled))
            return default;

        if (reply.CharacterStorySceneId is { } revision
            && !(ReadStoryboard(chat)?.Scenes is { } scenes
                && System.Linq.Enumerable.Any(scenes, scene => scene.RevisionId == revision))) return default;

        int index = chat.Messages.IndexOf(reply);
        if (index < 1) return default;
        ChatMessage request = chat.Messages[index - 1];
        if (request.Role != "user" || request.CharacterReferenceAction != (video ? Video : Edit) || !IsOwnedBy(chat, request)
            || !string.Equals(request.CharacterStorySceneId, reply.CharacterStorySceneId, StringComparison.Ordinal)
            || !string.Equals(request.CharacterStoryScopeId, reply.CharacterStoryScopeId, StringComparison.Ordinal)
            || !IsDigest(request.CharacterReferenceDigest) || string.IsNullOrWhiteSpace(request.Content))
            return default;

        ChatAttachment? source = video ? SingleVideoStill(request.Attachments, limit) : SingleImage(request.Attachments, limit);
        if (source == null) return default;
        if (video && reply.CharacterStoryScopeId is not null)
        {
            if (CaptureScopedStoryboardVideoRetry(chat, reply, limit) is null) return default;
        }
        else if (video && reply.CharacterStorySceneId is { } stillRevision
            && ReadStoryboard(chat)?.Scenes.Any(scene => scene.RevisionId == stillRevision && scene.StillLineage is not null) == true
            && !MatchesCurrentStoryboardStill(chat, limit, stillRevision, reply.CharacterStoryScopeId,
                source, request.CharacterReferenceDigest)) return default;
        return (video ? new ChatMediaRetryPlan { RunVideo = true, Prompt = VideoPrompt(request.Content) }
            : new ChatMediaRetryPlan { RunEdit = true, EditType = "edit", Prompt = RenderPrompt(request.Content) },
            source, request.CharacterReferenceDigest);
    }

    internal sealed record StoryboardRetrySelection(
        Conversation Owner, ChatMessage Request, ChatMessage Reply, string OwnerId, string RequestId, string ReplyId,
        string Scope, string? Activation, string SceneId, string Revision, string Motion, string Digest,
        string StillId, string StillName, string StillPath, string StillType, long StillSize,
        string? StillJob, ChatMessage Pin, string PinId, string PinDigest,
        string PinImageId, string PinImageName, string PinImagePath, string PinImageType, long PinImageSize, string? PinImageJob)
    {
        internal bool RequiresCompletePng { get; init; }

        internal bool MatchesSource(ChatAttachment? source) =>
            source is not null && source.Id == StillId && source.FileName == StillName && source.LocalPath == StillPath
            && source.MediaType == StillType && source.SizeBytes == StillSize && source.MediaJobId == StillJob;
    }

    internal sealed record ScopedStoryboardVideoRetry(StoryboardRetrySelection Selection, string OldJob, string OldState)
    {
        internal ChatMessage? MatchAccepted(Conversation owner, string acceptedJobId, long limit, bool durableCopy = false)
        {
            if (!LocalStoryboardRenderArchive.IsCanonicalId(acceptedJobId) || acceptedJobId == OldJob
                || owner.IsIncognito || owner.Id != Selection.OwnerId
                || (!durableCopy && !ReferenceEquals(owner, Selection.Owner))) return null;
            try
            {
                var reply = durableCopy
                    ? owner.Messages.SingleOrDefault(row => row.MessageId == Selection.ReplyId)
                    : Selection.Reply;
                if (reply is null || reply.MediaJobId != acceptedJobId || reply.IsStreaming || reply.IsError
                    || reply.MediaJobState != ChatMediaJobReconciler.Running
                    || ReadStoryboardRetrySelection(owner, reply, limit) is not { } selected) return null;
                if (!durableCopy) return selected == Selection ? reply : null;
                // The durable checkpoint is detached. The canonical marker ids and all
                // frozen content must agree; only CLR identity differs across copies.
                return selected == (Selection with
                {
                    Owner = owner, Request = selected.Request, Reply = reply, Pin = selected.Pin
                }) ? reply : null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        internal bool Matches(Conversation owner, ChatMessage reply, long limit, bool trackingStarted)
        {
            try
            {
                return (trackingStarted
                    ? reply.MediaJobId is null && reply.MediaJobState == ChatMediaJobReconciler.Running
                    : reply.MediaJobId == OldJob && reply.MediaJobState == OldState)
                    && Selection == ReadStoryboardRetrySelection(owner, reply, limit);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
            {
                return false;
            }
        }
    }

    internal static ScopedStoryboardVideoRetry? CaptureScopedStoryboardVideoRetry(
        Conversation owner, ChatMessage reply, long limit) =>
        reply.MediaJobState is ChatMediaJobReconciler.Failed or ChatMediaJobReconciler.Cancelled
        && LocalStoryboardRenderArchive.IsCanonicalId(reply.MediaJobId)
        && ReadStoryboardRetrySelection(owner, reply, limit) is { } selected
            ? new(selected, reply.MediaJobId!, reply.MediaJobState) : null;

    private static StoryboardRetrySelection? ReadStoryboardRetrySelection(Conversation owner, ChatMessage reply, long limit)
    {
        // Keep the frozen proof independent of the terminal-to-tracking transition.
        if (owner.IsIncognito || reply.CharacterStoryScopeId is not { } scope
            || !LocalStoryboardRenderArchive.IsCanonicalId(scope) || reply.MediaJobKind != "video"
            || reply.MediaChainVideoPending || reply.Attachments.Count != 0
            || ReadStoryboard(owner) is not { } active || active.ScopeId != scope
            || active.Scenes.Where(scene => scene.RevisionId == reply.CharacterStorySceneId).ToArray() is not [var selected])
            return null;
        var (still, digest, _) = ResolveLiveStoryboardStill(owner, active, selected, limit);
        if (still is null || !IsDigest(digest)
            || !ReferenceEquals(ResolveLiveStoryboardClip(owner, active, selected, still, digest, out _), reply)
            || LastPin(owner) is not { } pin || !IsDigest(pin.CharacterReferenceDigest)
            || ChooseEditSource(owner, null, limit).Image is not { } pinImage
            || owner.Messages.IndexOf(reply) is not (> 0 and var index)) return null;
        ChatMessage request = owner.Messages[index - 1];
        if (!Unique(request.MessageId) || !Unique(reply.MessageId) || !Unique(pin.MessageId)) return null;
        return new(owner, request, reply, owner.Id, request.MessageId!, reply.MessageId!, scope, active.ReopenedById,
            selected.Id, selected.RevisionId, selected.Motion, digest!, still.Id, still.FileName, still.LocalPath,
            still.MediaType, still.SizeBytes, still.MediaJobId, pin, pin.MessageId!, pin.CharacterReferenceDigest!,
            pinImage.Id, pinImage.FileName, pinImage.LocalPath, pinImage.MediaType, pinImage.SizeBytes, pinImage.MediaJobId) { RequiresCompletePng = selected.StillLineage is not null || HasStillAdoptionNotice(owner, selected) };

        bool Unique(string? id) => LocalStoryboardRenderArchive.IsCanonicalId(id)
            && owner.Messages.Count(row => row.MessageId == id) == 1;
    }

    internal static string RenderPrompt(string prompt) =>
        "Keep the same character's identity and distinctive visual features from the reference. " + prompt;

    internal static bool RequiresTrackedStoryboardClipTail(ChatMessage? request, bool isBatchVideo) =>
        request?.CharacterReferenceAction == Video
        && (isBatchVideo || request.CharacterStoryScopeId is not null || request.CharacterStorySceneId is not null);

    internal sealed record StoryboardVideoSource(string Id, string Name, string Path, string MediaType,
        long Bytes, string JobId, string Digest)
    {
        internal static StoryboardVideoSource? Capture(ChatAttachment still, string? digest) =>
            still.MediaJobId is { } imageJob && LocalStoryboardRenderArchive.IsCanonicalId(still.Id)
                && LocalStoryboardRenderArchive.IsCanonicalId(imageJob) && IsDigest(digest)
                ? new(still.Id, still.FileName, still.LocalPath, still.MediaType, still.SizeBytes, imageJob, digest!) : null;

        internal ChatAttachment CopyStill() => new()
        {
            Id = Id, FileName = Name, LocalPath = Path, MediaType = MediaType,
            SizeBytes = Bytes, MediaJobId = JobId
        };
    }

    internal sealed record StoryboardVideoDispatch(Storyboard Board, ChatMessage Request, ChatMessage Reply,
        string RequestId, string ReplyId, PaRuX.Contracts.StoryClipBinding Binding, string Motion, StoryboardVideoSource Source)
    {
        internal bool RequiresCompletePng => AdoptedOrSuperseded || Board.Scenes.Any(scene =>
            scene.RevisionId == Binding.RevisionId && scene.StillLineage is not null);
        internal bool AdoptedOrSuperseded { get; init; }
    }

    internal static StoryboardVideoDispatch? CaptureStoryboardVideoDispatch(Conversation chat,
        Storyboard? board, ChatMessage request, ChatMessage reply, long limit) =>
        CaptureStoryboardVideoPair(chat, board, request, reply, limit, tailOnly: true);

    private static StoryboardVideoDispatch? CaptureStoryboardVideoPair(Conversation chat,
        Storyboard? board, ChatMessage request, ChatMessage reply, long limit, bool tailOnly)
    {
        if (chat.IsIncognito || board is null || chat.Messages.Count < 2
            || (tailOnly && (!ReferenceEquals(chat.Messages[^2], request) || !ReferenceEquals(chat.Messages[^1], reply)))
            || request.Role != "user" || reply.Role != "assistant"
            || request.CharacterReferenceAction != Video || reply.CharacterReferenceAction != VideoRender
            || !IsOwnedBy(chat, request) || !IsOwnedBy(chat, reply)
            || request.CharacterStoryLifecycleParentId is not null || reply.CharacterStoryLifecycleParentId is not null
            || request.MessageId is not { } requestId || reply.MessageId is not { } replyId || requestId == replyId
            || !LocalStoryboardRenderArchive.IsCanonicalId(requestId) || !LocalStoryboardRenderArchive.IsCanonicalId(replyId)
            || chat.Messages.Count(message => message.MessageId == requestId || message.MessageId == replyId) != 2
            || CoreBinding(request) is not { } binding || board.ScopeId != binding.ScopeId
            || reply.CharacterStoryScopeId != binding.ScopeId || reply.CharacterStorySceneId != binding.RevisionId
            || !MatchesRenderStoryboard(chat, board)
            || board.Scenes.Where(scene => scene.RevisionId == binding.RevisionId).Take(2).ToArray() is not [var scene]
            || !string.Equals(request.Content, scene.Motion, StringComparison.Ordinal)
            || SingleVideoStill(request.Attachments, limit) is not { } still
            || StoryboardVideoSource.Capture(still, request.CharacterReferenceDigest) is not { } source
            || !MatchesCurrentStoryboardStill(chat, limit, binding.RevisionId, binding.ScopeId, still, source.Digest))
            return null;
        return new(board, request, reply, requestId, replyId, binding, scene.Motion, source)
            { AdoptedOrSuperseded = HasStillAdoptionNotice(chat, scene) };
    }

    internal static PaRuX.Contracts.StoryClipBinding? CoreBinding(ChatMessage message) =>
        Guid.TryParseExact(message.CharacterStoryScopeId, "N", out Guid scope) && scope != Guid.Empty
        && Guid.TryParseExact(message.CharacterStorySceneId, "N", out Guid scene) && scene != Guid.Empty
            ? new PaRuX.Contracts.StoryClipBinding(scope.ToString("N"), scene.ToString("N")) : null;

    internal static string VideoPrompt(string prompt) =>
        "Keep the same character's identity and distinctive visual features from the starting frame throughout this scene. " + prompt;

    internal static (ChatAttachment? Still, string? Digest) ChooseVideoStill(Conversation chat, long limit, string? sceneId = null) =>
        ChooseVideoStill(chat, limit, sceneId, reviewScopeId: null, out _);

    internal static (ChatAttachment? Still, string? Digest) ChooseOrdinaryCharacterVideoStill(Conversation chat, long limit)
    {
        if (chat.IsIncognito) return default;
        var (still, digest) = ChooseVideoStill(chat, limit, sceneId: null, reviewScopeId: null, out var render);
        if (still is null || render is null) return default;
        if (render.CharacterStorySceneId is null && render.CharacterStoryScopeId is null)
            return (still, digest);

        // A scene render can supply a plain follow-up only while that same
        // source is still effective in the current storyboard. Do not select
        // an older shot if the newest one is closed, removed or superseded.
        if (render.CharacterStorySceneId is not { } revision
            || render.CharacterStoryScopeId is not { } scope
            || ReadStoryboard(chat) is not { } board || board.ScopeId != scope
            || board.Scenes.Where(scene => scene.RevisionId == revision
                || scene.StillLineage?.Split(',').Contains(revision, StringComparer.Ordinal) == true).ToArray() is not [var scene])
            return default;
        var current = ResolveLiveStoryboardStill(chat, board, scene, limit);
        return SameStoryboardImage(current.Still, still) && string.Equals(current.Digest, digest, StringComparison.OrdinalIgnoreCase)
            ? (still, digest) : default;
    }

    private static (ChatAttachment? Still, string? Digest) ChooseVideoStill(
        Conversation chat, long limit, string? sceneId, string? reviewScopeId, out ChatMessage? matchedRender)
    {
        matchedRender = null;
        ChatMessage? pin = LastPin(chat);
        if (pin == null || !IsDigest(pin.CharacterReferenceDigest)) return default;
        int pinIndex = chat.Messages.IndexOf(pin);
        for (int i = chat.Messages.Count - 1; i > pinIndex; i--)
        {
            ChatMessage request = chat.Messages[i];
            if (request.Role != "user" || request.CharacterReferenceAction != Edit || !IsOwnedBy(chat, request)
                || (sceneId != null && !string.Equals(sceneId, request.CharacterStorySceneId, StringComparison.Ordinal))
                || (reviewScopeId != null && request.CharacterStoryScopeId != reviewScopeId))
                continue;
            if (!string.Equals(request.CharacterReferenceDigest, pin.CharacterReferenceDigest, StringComparison.OrdinalIgnoreCase))
            {
                if (reviewScopeId != null) return default;
                continue;
            }
            // The newest matching request is authoritative, even if its reply is missing.
            // An unfinished attempt never implies consent to animate an older shot.
            if (i + 1 >= chat.Messages.Count) return default;
            ChatMessage render = chat.Messages[i + 1];
            if (render.Role != "assistant" || render.CharacterReferenceAction != Render || !IsOwnedBy(chat, render)
                || !string.Equals(request.CharacterStorySceneId, render.CharacterStorySceneId, StringComparison.Ordinal)
                || !string.Equals(request.CharacterStoryScopeId, render.CharacterStoryScopeId, StringComparison.Ordinal)
                || render.IsError || render.IsStreaming || render.MediaJobKind != "edit"
                || render.MediaJobState != ChatMediaJobReconciler.Completed || string.IsNullOrEmpty(render.MediaJobId))
                return default;
            ChatAttachment? still = SingleVideoStill(render.Attachments, limit);
            if (still?.MediaJobId != render.MediaJobId || !IsDigest(render.CharacterReferenceDigest)) return default;
            matchedRender = render;
            return (still, render.CharacterReferenceDigest);
        }
        return default;
    }

    private const int MaximumStillParents = 32;

    internal sealed record Scene(string Id, string RevisionId, string Title, string Still, string Motion)
    {
        // Canonical revision IDs, newest parent first. Bounded and reconstructed only
        // from explicit, scoped edit events, never from matching prompt text alone.
        internal string? StillLineage { get; init; }
        internal StoryStillReuseReceipt? StillAnchor { get; init; }
    }

    private readonly record struct StillSelection(ChatAttachment? Still, string? Digest, bool ObservedAttempt);

    internal static (ChatAttachment? Still, string? Digest) ChooseActiveStoryboardStill(Conversation chat,
        long limit, string revisionId, string? scopeId)
    {
        Storyboard? board = ReadStoryboard(chat);
        if (board == null || scopeId != board.ScopeId) return default;
        Scene? scene = board.Scenes.FirstOrDefault(item => item.RevisionId == revisionId);
        if (scene == null) return default;
        var selection = ResolveLiveStoryboardStill(chat, board, scene, limit);
        return (selection.Still, selection.Digest);
    }

    private static readonly Regex RestoreMissingStillCommand = new(
        @"^(?:restore the missing image for storyboard scene (?<number>[0-9]{1,2})|ripristina l['’]immagine mancante della scena (?<number>[0-9]{1,2}) dello storyboard)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static int? MissingStoryboardStillNumber(string text)
    {
        if (text.Length > 160 || text.Any(char.IsControl)) return null;
        var match = RestoreMissingStillCommand.Match(text.Trim());
        return match.Success ? TryCanonicalFocusedSceneNumber(match.Groups["number"].Value, out int number) ? number : 0 : null;
    }

    internal sealed record MissingStoryboardStill(string ChatId, string Scope, string? Activation, int Number,
        string SceneId, string Revision, int PinRow, string? PinId, string PinDigest, int? PinIndex,
        int RequestRow, string? RequestId, int ReplyRow, string? ReplyId, string Leaf, long Size, StoryStillReuseReceipt Asset);

    internal static MissingStoryboardStill? CaptureMissingStoryboardStill(Conversation chat, int number, long limit)
    {
        if (chat.IsIncognito || chat.ParentConversationId is not null || chat.ParentMessageId is not null
            || !LocalStoryboardRenderArchive.IsCanonicalId(chat.Id) || chat.Messages is null || chat.Messages.Count > MaximumRecoveryHistory
            || chat.Messages.Any(row => row is null)
            || HasActiveStoryJobs(chat) || ReadStoryboard(chat) is not { ScopeId: { } scope } board
            || !LocalStoryboardRenderArchive.IsCanonicalId(scope) || NumberedScene(board, number) is not { StillLineage: null, StillAnchor: null } scene
            || !LocalStoryboardRenderArchive.IsCanonicalId(scene.Id) || !LocalStoryboardRenderArchive.IsCanonicalId(scene.RevisionId)
            || board.Scenes.Count(item => item.Id == scene.Id || item.RevisionId == scene.RevisionId) != 1
            || CurrentComicPin(chat) is not { CharacterReferenceDigest: { } pinDigest } pin
            || !IsDigest(pinDigest)) return null;
        var (still, digest, _) = ResolveDirectLiveStoryboardStill(chat, board, scene, limit);
        if (still is not { MediaType: "image/png", MediaJobId: { } job }
            || MakeStillReuseReceipt(still, digest) is not { } exact
            || !TryRecordedStillPngLeaf(still.LocalPath, out string leaf)
            || ChooseVideoStill(chat, limit, scene.RevisionId, scope, out var reply).Still is not { } chosen
            || !SameStoryboardImage(chosen, still) || reply is not { SwitchedToUncensored: false,
                TextInterruption: null, CharacterReferenceOwnerId: { } replyOwner } || replyOwner != chat.Id)
            return null;
        int position = chat.Messages.IndexOf(reply), pinRow = chat.Messages.IndexOf(pin);
        if (position < 1 || pinRow < 0 || pinRow >= position - 1
            || chat.Messages[position - 1] is not { SwitchedToUncensored: false, TextInterruption: null,
                CharacterReferenceOwnerId: { } requestOwner, IsError: false, IsStreaming: false } request || requestOwner != chat.Id)
            return null;
        // The shipping producer may leave MessageId unset on older adjacent
        // Edit/Render rows. Exact ordinals are stable in the independently
        // hashed durable history row; observed IDs still have to be unique.
        var identities = new[] { pin.MessageId, scope, scene.RevisionId, request.MessageId, reply.MessageId }
            .Where(id => id is not null).ToArray();
        if (identities.Distinct(StringComparer.OrdinalIgnoreCase).Count() != identities.Length
            || identities.Any(id => !LocalStoryboardRenderArchive.IsCanonicalId(id)
                || chat.Messages.Count(row => string.Equals(row.MessageId, id, StringComparison.OrdinalIgnoreCase)) != 1)
            || chat.Messages.Count(row => string.Equals(row.MediaJobId, job, StringComparison.OrdinalIgnoreCase)) != 1
            || chat.Messages.Count(row => row.Role == "assistant" && row.Attachments is { } attachments
                && attachments.Any(asset => asset is not null && (string.Equals(asset.Id, still.Id, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(asset.LocalPath, still.LocalPath, StringComparison.OrdinalIgnoreCase)))
                && row.CharacterReferenceAction == Render) != 1)
            return null;
        return new(chat.Id, scope, board.ReopenedById, number, scene.Id, scene.RevisionId,
            pinRow, pin.MessageId, pinDigest, pin.CharacterReferenceIndex, position - 1, request.MessageId, position,
            reply.MessageId, leaf, still.SizeBytes, exact);
    }

    private static bool TryRecordedStillPngLeaf(string path, out string leaf)
    {
        leaf = string.Empty;
        try
        {
            if (!System.IO.Path.IsPathFullyQualified(path) || System.IO.Path.GetFullPath(path) != path) return false;
            string name = System.IO.Path.GetFileName(path);
            if (!name.EndsWith(".png", StringComparison.Ordinal)
                || !LocalStoryboardRenderArchive.IsCanonicalId(name[..^4])) return false;
            leaf = name;
            return true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return false; }
    }

    internal static async Task<byte[]?> VerifyMissingStoryboardStillAsync(Stream held, MissingStoryboardStill target,
        Func<bool> ownsRead, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var asset = target.Asset;
        if (!ownsRead() || target.Size is <= 0 or > MaximumBytes || !IsDigest(asset.Sha256)
            || !held.CanRead || !held.CanSeek || held.Position != 0 || held.Length != target.Size) return null;
        var bytes = new byte[(int)target.Size];
        if (await held.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: ct) != bytes.Length
            || await held.ReadAsync(new byte[1], ct) != 0 || held.Length != target.Size || !ownsRead()
            || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(asset.Sha256))
            || !IsPinnedImageEditOutput(bytes, "image/png")
            || !PaRuX.Server.LocalPngEnvelope.IsCompleteWithValidChecksums(bytes, MaximumBytes, ct)) return null;
        ct.ThrowIfCancellationRequested();
        return ownsRead() ? bytes : null;
    }

    internal static bool MatchesCurrentStoryboardStill(Conversation chat, long limit, string revisionId,
        string? scopeId, ChatAttachment source, string? digest)
    {
        var (still, proof) = ChooseActiveStoryboardStill(chat, limit, revisionId, scopeId);
        return SameStoryboardImage(still, source) && IsDigest(digest) && string.Equals(proof, digest, StringComparison.OrdinalIgnoreCase);
    }

    internal static StoryStillReuseReceipt? MakeStillReuseReceipt(ChatAttachment? still, string? digest) =>
        still is not null && LocalStoryboardRenderArchive.IsCanonicalId(still.Id)
        && LocalStoryboardRenderArchive.IsCanonicalId(still.MediaJobId) && IsDigest(digest)
        && still.LocalPath is { Length: > 0 and <= 32_768 }
            ? new(still.Id, still.MediaJobId!, digest!.ToUpperInvariant(),
                Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(still.LocalPath))))
            : null;

    internal sealed record WholeSceneStillReuse(string PinDigest, string ParentRevision, string Lineage,
        StoryStillReuseReceipt Anchor);

    // Reuse is a previously accepted local asset, not a new render or a
    // replacement attachment. Both exact story histories must select it.
    internal static WholeSceneStillReuse? ReviewWholeSceneStillReuse(Conversation owner, Conversation saved,
        Storyboard reviewed, int sceneNumber, Scene proposed, long imageLimit, Func<ChatAttachment, bool> isManaged)
    {
        if (!MatchesNamedSceneEditCheckpoint(owner, saved, reviewed) || sceneNumber < 1 || sceneNumber > reviewed.Scenes.Count)
            return null;
        Scene prior = reviewed.Scenes[sceneNumber - 1];
        if (proposed.Id != prior.Id || proposed.Title != prior.Title || proposed.Still != prior.Still
            || proposed.Motion == prior.Motion || !LocalStoryboardRenderArchive.IsCanonicalId(prior.RevisionId)
            || (prior.StillLineage?.Length ?? 0) > (MaximumStillParents - 1) * 33 - 1
            || CurrentComicPin(owner)?.CharacterReferenceDigest is not { } pinDigest || !IsDigest(pinDigest)) return null;

        var (livePin, livePinDigest) = ChooseEditSource(owner, null, imageLimit);
        var (savedPin, savedPinDigest) = ChooseEditSource(saved, null, imageLimit);
        if (livePin is null || savedPin is null || !SameStoryboardImage(livePin, savedPin)
            || !string.Equals(livePinDigest, pinDigest, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(savedPinDigest, pinDigest, StringComparison.OrdinalIgnoreCase)
            || !isManaged(livePin) || !isManaged(savedPin)) return null;

        var (live, liveDigest) = ChooseActiveStoryboardStill(owner, imageLimit, prior.RevisionId, reviewed.ScopeId);
        var (durable, durableDigest) = ChooseActiveStoryboardStill(saved, imageLimit, prior.RevisionId, reviewed.ScopeId);
        if (live is null || durable is null || live.MediaType != "image/png" || !SameStoryboardImage(live, durable)
            || !isManaged(live) || !isManaged(durable)
            || MakeStillReuseReceipt(live, liveDigest) is not { } anchor
            || MakeStillReuseReceipt(durable, durableDigest) != anchor) return null;
        return new(pinDigest, prior.RevisionId,
            prior.RevisionId + (prior.StillLineage is { } ancestors ? "," + ancestors : string.Empty), anchor);
    }

    private static bool IsStillReuseReceipt(StoryStillReuseReceipt? anchor) =>
        anchor != null && LocalStoryboardRenderArchive.IsCanonicalId(anchor.AttachmentId)
        && LocalStoryboardRenderArchive.IsCanonicalId(anchor.MediaJobId) && IsDigest(anchor.Sha256) && IsDigest(anchor.PathSha256);

    private static bool SameStoryboardImage(ChatAttachment? first, ChatAttachment? second) =>
        first is not null && second is not null && first.Id == second.Id && first.LocalPath == second.LocalPath
        && first.FileName == second.FileName && first.MediaType == second.MediaType && first.MediaJobId == second.MediaJobId
        && first.SizeBytes == second.SizeBytes;

    internal const string StorySceneStillAdoption = "story-scene-still-adoption";

    internal sealed record SceneStillAdoption(string OwnerId, string Scope, string? Activation, string PinId,
        string PinDigest, int? PinIndex, Scene Source, Scene Target, StoryStillReuseReceipt Anchor);

    internal static SceneStillAdoption? CaptureSceneStillAdoption(Conversation chat, int from, int to, long limit)
    {
        if (from == to || chat.ParentConversationId is not null || chat.ParentMessageId is not null
            || chat.IsIncognito || HasActiveStoryJobs(chat)
            || ReadStoryboard(chat) is not { ScopeId: { } scope } board
            || !LocalStoryboardRenderArchive.IsCanonicalId(scope)
            || !LocalStoryboardRenderArchive.IsCanonicalId(chat.Id)
            || NumberedScene(board, from) is not { StillLineage: null } source
            || NumberedScene(board, to) is not { StillLineage: null } target
            || target.Id != target.RevisionId
            || !LocalStoryboardRenderArchive.IsCanonicalId(source.RevisionId)
            || !LocalStoryboardRenderArchive.IsCanonicalId(target.RevisionId)
            || board.Scenes.Count(scene => scene.RevisionId == source.RevisionId) != 1
            || board.Scenes.Count(scene => scene.RevisionId == target.RevisionId) != 1
            || CurrentComicPin(chat) is not { MessageId: { } pinId, CharacterReferenceDigest: { } pinDigest } pin
            || !LocalStoryboardRenderArchive.IsCanonicalId(pinId) || !IsDigest(pinDigest)
            || chat.Messages.Count(row => row.MessageId == pinId) != 1
            || chat.Messages.Count(row => row.MessageId == source.RevisionId) != 1
            || chat.Messages.Count(row => row.MessageId == target.RevisionId) != 1
            || chat.Messages.Any(row => row.CharacterStorySceneId == target.RevisionId
                && row.CharacterReferenceAction is Edit or Render or Video or VideoRender or StorySceneStillAdoption))
            return null;

        var (still, digest, _) = ResolveDirectLiveStoryboardStill(chat, board, source, limit);
        if (still is not { MediaType: "image/png", MediaJobId: { } job }
            || chat.Messages.Count(row => row.MediaJobId == job) != 1
            || MakeStillReuseReceipt(still, digest) is not { } anchor) return null;
        return new(chat.Id, scope, board.ReopenedById, pinId, pinDigest, pin.CharacterReferenceIndex, source, target, anchor);
    }

    private static bool HasStillAdoptionNotice(Conversation chat, Scene target) => chat.Messages.Any(row =>
        row.CharacterReferenceAction == StorySceneStillAdoption && row.CharacterStorySceneId == target.RevisionId);

    private static StillSelection ResolveAdoptedStoryboardStill(Conversation chat, Storyboard board, Scene target, long limit)
    {
        var markers = chat.Messages.Where(row => row.CharacterReferenceAction == StorySceneStillAdoption
            && row.CharacterStorySceneId == target.RevisionId).Take(2).ToArray();
        if (markers.Length == 0) return default;
        if (markers is not [var marker] || chat.IsIncognito || chat.ParentConversationId is not null || chat.ParentMessageId is not null
            || marker is not { Role: "assistant", IsStreaming: false, IsError: false, SwitchedToUncensored: false,
                TextInterruption: null, MediaJobId: null, Attachments.Count: 0, MessageId: { } markerId }
            || !LocalStoryboardRenderArchive.IsCanonicalId(markerId)
            || chat.Messages.Count(row => row.MessageId == markerId) != 1
            || target.Id != target.RevisionId || target.StillLineage is not null
            || marker.CharacterReferenceOwnerId != chat.Id || marker.CharacterStoryScopeId != board.ScopeId
            || marker.CharacterStoryLifecycleParentId != (board.ReopenedById ?? board.ScopeId)
            || CurrentComicPin(chat) is not { MessageId: { } pinId, CharacterReferenceDigest: { } pinDigest } pin
            || marker.CharacterStoryStillAdoptionPinId != pinId || marker.CharacterReferenceDigest != pinDigest
            || marker.CharacterReferenceIndex != pin.CharacterReferenceIndex
            || !LocalStoryboardRenderArchive.IsCanonicalId(pinId) || !IsDigest(pinDigest)
            || chat.Messages.Count(row => row.MessageId == pinId) != 1
            || !IsStillReuseReceipt(marker.CharacterStoryStillReuseReceipt)
            || marker.CharacterStoryStillParentRevisionId is not { } revision || revision == target.RevisionId)
            return new(null, null, true);
        var sources = board.Scenes.Where(scene => scene.RevisionId == revision).Take(2).ToArray();
        if (sources is not [{ StillLineage: null } source]
            || chat.Messages.Count(row => row.MessageId == target.RevisionId) != 1
            || chat.Messages.Count(row => row.MessageId == source.RevisionId) != 1)
            return new(null, null, true);

        var (still, digest, _) = ResolveDirectLiveStoryboardStill(chat, board, source, limit);
        if (still is not { MediaType: "image/png", MediaJobId: { } job }
            || MakeStillReuseReceipt(still, digest) != marker.CharacterStoryStillReuseReceipt
            || chat.Messages.Count(row => row.MediaJobId == job) != 1
            || chat.Messages.FindIndex(row => row.MediaJobId == job) >= chat.Messages.IndexOf(marker))
            return new(null, null, true);
        return new(still, digest, true);
    }

    internal sealed record AdoptedStoryboardStartPreview(string MarkerId, Scene Source, Scene Target,
        StoryStillReuseReceipt Anchor, string RequestId, string ReplyId);

    // This is the linked video-start input, not a render in the target scene.
    // Refuse rather than substituting a direct target image or a former source.
    internal static AdoptedStoryboardStartPreview? CaptureAdoptedStoryboardStartPreview(Conversation chat,
        Storyboard board, Scene target, long limit, out ChatAttachment? selected)
    {
        selected = null;
        if (chat.IsIncognito || chat.ParentConversationId is not null || chat.ParentMessageId is not null
            || chat.Messages.Count > MaximumRecoveryHistory || HasActiveStoryJobs(chat)
            || !LocalStoryboardRenderArchive.IsCanonicalId(chat.Id) || !LocalStoryboardRenderArchive.IsCanonicalId(board.ScopeId)
            || chat.Messages.Any(row => row.CharacterStorySceneId == target.RevisionId
                && row.CharacterReferenceAction is Edit or Render)
            || ResolveAdoptedStoryboardStill(chat, board, target, limit) is not { Still: { } image, Digest: { } digest }
            || MakeStillReuseReceipt(image, digest) is not { } exact)
            return null;

        var markers = chat.Messages.Where(row => row.CharacterReferenceAction == StorySceneStillAdoption
            && row.CharacterStorySceneId == target.RevisionId).Take(2).ToArray();
        if (markers is not [{ MessageId: { } markerId, CharacterStoryStillParentRevisionId: { } sourceRevision }]
            || board.Scenes.SingleOrDefault(scene => scene.RevisionId == sourceRevision) is not { } source
            || ChooseVideoStill(chat, limit, source.RevisionId, board.ScopeId, out var reply).Still is not { } declared
            || !SameStoryboardImage(declared, image) || reply is not { SwitchedToUncensored: false, TextInterruption: null, MessageId: { } replyId })
            return null;

        int position = chat.Messages.IndexOf(reply);
        if (position < 1 || chat.Messages[position - 1] is not { MessageId: { } requestId,
                SwitchedToUncensored: false, TextInterruption: null, IsError: false, IsStreaming: false }
            || !LocalStoryboardRenderArchive.IsCanonicalId(requestId) || !LocalStoryboardRenderArchive.IsCanonicalId(replyId)
            || !Unique(requestId) || !Unique(replyId) || !Unique(markerId))
            return null;

        selected = image;
        return new(markerId, source, target, exact, requestId, replyId);

        bool Unique(string id) => chat.Messages.Count(row => string.Equals(row.MessageId, id, StringComparison.OrdinalIgnoreCase)) == 1;
    }

    private static StillSelection ResolveLiveStoryboardStill(Conversation chat, Storyboard board, Scene scene, long limit)
    {
        if (chat.IsIncognito || !LocalStoryboardRenderArchive.IsCanonicalId(board.ScopeId))
            return new(null, null, true);
        if (scene.StillLineage is not null) return ResolveStoryboardStill(chat, board, scene, limit, exactLiveReference: true);
        var direct = ResolveDirectLiveStoryboardStill(chat, board, scene, limit);
        return direct.ObservedAttempt ? direct : ResolveAdoptedStoryboardStill(chat, board, scene, limit);
    }

    private static StillSelection ResolveDirectLiveStoryboardStill(Conversation chat, Storyboard board, Scene scene, long limit)
    {
        int latest = chat.Messages.FindLastIndex(row => IsOwnedBy(chat, row)
            && row.CharacterStorySceneId == scene.RevisionId && row.CharacterReferenceAction is Edit or Render);
        if (latest < 0) return default;
        if (latest == 0 || chat.Messages[latest].CharacterStoryScopeId != board.ScopeId)
            return new(null, null, true);
        var (still, digest) = ChooseVideoStill(chat, limit, scene.RevisionId, board.ScopeId, out var render);
        if (render is null || !ReferenceEquals(chat.Messages[latest], render))
            return new(null, null, true);

        ChatMessage request = chat.Messages[latest - 1];
        var (pin, _) = ChooseEditSource(chat, null, limit);
        return request.Attachments is { Count: 1 } && SameStoryboardImage(request.Attachments[0], pin)
            && string.Equals(request.Content, scene.Still, StringComparison.Ordinal)
            ? new(still, digest, true) : new(null, null, true);
    }

    private static ChatMessage? ResolveLiveStoryboardClip(Conversation chat, Storyboard board, Scene scene,
        ChatAttachment still, string? digest, out bool observedAttempt)
    {
        int latest = chat.Messages.FindLastIndex(row => IsOwnedBy(chat, row)
            && row.CharacterStorySceneId == scene.RevisionId && row.CharacterReferenceAction is Video or VideoRender);
        observedAttempt = latest >= 0;
        if (latest < 1) return null;
        ChatMessage? render = FindSceneClip(chat, scene.RevisionId, still, digest, board.ScopeId);
        if (render is null || !ReferenceEquals(chat.Messages[latest], render)) return null;
        ChatMessage request = chat.Messages[latest - 1];
        return request.Attachments is { Count: 1 } && SameStoryboardImage(request.Attachments[0], still)
            && string.Equals(request.Content, scene.Motion, StringComparison.Ordinal) ? render : null;
    }

    internal static bool IsRunningOwnedStoryboardClipTail(Conversation chat, Storyboard expected,
        string requestId, string replyId, string jobId, long imageLimit) =>
        IsOwnedStoryboardClipTail(chat, expected, requestId, replyId, jobId, imageLimit, recovering: false);

    internal static bool IsOwnedStoryboardClipTail(Conversation chat, Storyboard expected,
        string requestId, string replyId, string jobId, long imageLimit, bool recovering)
    {
        if (chat.IsIncognito || chat.Messages.Count < 2) return false;
        ChatMessage request = chat.Messages[^2], reply = chat.Messages[^1];
        return request.MessageId == requestId && reply.MessageId == replyId
            && IsOwnedStoryboardClipPair(chat, expected, request, reply, jobId, imageLimit, recovering);
    }

    private static bool IsOwnedStoryboardClipPair(Conversation chat, Storyboard expected,
        ChatMessage request, ChatMessage reply, string jobId, long imageLimit, bool recovering)
    {
        if (!MatchesRenderStoryboard(chat, expected)
            || !LocalStoryboardRenderArchive.IsCanonicalId(request.MessageId)
            || !LocalStoryboardRenderArchive.IsCanonicalId(reply.MessageId)
            || request.MessageId == reply.MessageId || !MediaJobReceiptPolicy.IsJobId(jobId)
            || chat.Messages.Count(m => m.MessageId == request.MessageId || m.MessageId == reply.MessageId) != 2
            || (recovering ? reply.MediaJobState is not (ChatMediaJobReconciler.StoryboardUnconfirmed or ChatMediaJobReconciler.Running)
                : !ChatMediaJobReconciler.NeedsReconcile(reply)) || reply.MediaJobKind != "video"
            || reply.MediaJobId != jobId || reply.IsError || reply.MediaChainVideoPending || reply.Attachments.Count != 0
            || reply.CharacterReferenceDigest is not null || reply.CharacterStoryScopeId != expected.ScopeId
            || expected.Scenes.Where(scene => scene.RevisionId == reply.CharacterStorySceneId).Take(2).ToArray() is not [var target])
            return false;
        var (still, digest, _) = ResolveLiveStoryboardStill(chat, expected, target, imageLimit);
        return still is not null && ReferenceEquals(ResolveLiveStoryboardClip(chat, expected, target, still, digest, out _), reply);
    }

    private const int MaximumRecoveryHistory = 4_096;
    private const int MaximumRecoverySuffix = 512;

    internal sealed record CompletedStoryboardCopy(string ChatId, string Scope, string? Activation, string SceneId,
        string Revision, string RequestId, string ReplyId, string JobId, string? ModelId, StoryboardVideoSource Start,
        string AssetId, string FileName, string Path, string MediaType, long Size, string Digest)
    {
        internal StoryClipRecoveryRequest Request => new(Scope, JobId, Revision, Start.Digest);

        internal bool CanAdopt(ChatAttachment output, string digest) =>
            output.MediaJobId == JobId && output.SizeBytes == Size && output.MediaType == MediaType
            && LocalStoryboardRenderArchive.IsCanonicalId(output.Id) && output.Id != AssetId
            && System.IO.Path.IsPathFullyQualified(output.LocalPath)
            && string.Equals(System.IO.Path.GetDirectoryName(output.LocalPath), System.IO.Path.GetDirectoryName(Path), StringComparison.OrdinalIgnoreCase)
            && string.Equals(System.IO.Path.GetFileName(output.LocalPath), output.Id + ".mp4", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(output.LocalPath, Path, StringComparison.OrdinalIgnoreCase)
            && string.Equals(digest, Digest, StringComparison.OrdinalIgnoreCase);
    }

    internal static CompletedStoryboardCopy? CaptureCompletedStoryboardCopy(Conversation chat, Storyboard board,
        int sceneNumber, long imageLimit)
    {
        if (chat.IsIncognito || chat.ParentMessageId is not null || chat.ParentConversationId is not null
            || !LocalStoryboardRenderArchive.IsCanonicalId(chat.Id) || !LocalStoryboardRenderArchive.IsCanonicalId(board.ScopeId)
            || chat.Messages.Count is < 2 or > MaximumRecoveryHistory || !MatchesRenderStoryboard(chat, board)
            || NumberedScene(board, sceneNumber) is not { } target) return null;
        int index = chat.Messages.FindLastIndex(row => row.CharacterStorySceneId == target.RevisionId
            && row.CharacterReferenceAction is Video or VideoRender);
        if (index < Math.Max(1, chat.Messages.Count - MaximumRecoverySuffix + 1)) return null;
        ChatMessage reply = chat.Messages[index], request = chat.Messages[index - 1];
        if (reply is not { Role: "assistant", MediaJobKind: "video", MediaJobState: ChatMediaJobReconciler.Completed,
                IsError: false, IsStreaming: false, SwitchedToUncensored: false, MediaChainVideoPending: false,
                TextInterruption: null, MediaJobId: { } job, CharacterReferenceDigest: { } digest }
            || !LocalStoryboardRenderArchive.IsCanonicalId(job) || !IsDigest(digest) || request.SwitchedToUncensored
            || request.IsStreaming || request.IsError || request.TextInterruption is not null
            || request.CharacterReferenceOwnerId != chat.Id || reply.CharacterReferenceOwnerId != chat.Id
            || chat.Messages.Count(row => string.Equals(row.MediaJobId, job, StringComparison.OrdinalIgnoreCase)) != 1
            || ExactVideoAttachment(reply) is not { MediaType: "video/mp4" } asset
            || !LocalStoryboardRenderArchive.IsCanonicalId(asset.Id)
            || asset.SizeBytes is < StoryExportBody.MinimumBytes or > StoryClipRecoveryRequest.MaximumBytes
            || CaptureStoryboardVideoPair(chat, board, request, reply, imageLimit, tailOnly: false) is not { } pair
            || !Unique(pair.RequestId) || !Unique(pair.ReplyId))
            return null;

        var (still, startDigest, _) = ResolveLiveStoryboardStill(chat, board, target, imageLimit);
        if (still is null || !ReferenceEquals(ResolveLiveStoryboardClip(chat, board, target, still, startDigest, out _), reply))
            return null;
        return new(chat.Id, pair.Binding.ScopeId, board.ReopenedById, target.Id, pair.Binding.RevisionId,
            pair.RequestId, pair.ReplyId, job, reply.ModelId, pair.Source, asset.Id, asset.FileName, asset.LocalPath,
            asset.MediaType, asset.SizeBytes, digest);

        bool Unique(string id) => chat.Messages.Count(row => string.Equals(row.MessageId, id, StringComparison.OrdinalIgnoreCase)) == 1;
    }

    internal static StoryboardVideoDispatch? CaptureInterruptedStoryboardClip(Conversation chat, Storyboard board,
        int sceneNumber, long imageLimit) =>
        NumberedScene(board, sceneNumber) is { } scene
            ? CaptureInterruptedStoryboardScene(chat, board, scene.RevisionId, imageLimit) : null;

    internal static ChatMessage? MatchInterruptedStoryboardClip(Conversation chat, Storyboard board,
        string requestId, string replyId, string jobId, long imageLimit)
    {
        if (chat.IsIncognito || chat.Messages.Count is < 2 or > MaximumRecoveryHistory) return null;
        ChatMessage? expected = chat.Messages.FirstOrDefault(row => row.MessageId == replyId);
        if (expected?.CharacterStorySceneId is not { } revision
            || CaptureInterruptedStoryboardScene(chat, board, revision, imageLimit) is not { } current
            || current.RequestId != requestId || current.ReplyId != replyId || current.Reply.MediaJobId != jobId)
            return null;
        return current.Reply;
    }

    private static StoryboardVideoDispatch? CaptureInterruptedStoryboardScene(Conversation chat, Storyboard board,
        string revision, long imageLimit)
    {
        if (chat.IsIncognito || chat.Messages.Count is < 2 or > MaximumRecoveryHistory) return null;
        int first = Math.Max(1, chat.Messages.Count - MaximumRecoverySuffix + 1);
        for (int i = chat.Messages.Count - 1; i >= first; i--)
        {
            ChatMessage reply = chat.Messages[i];
            if (reply.CharacterStorySceneId != revision
                || reply.CharacterReferenceAction is not (Video or VideoRender)) continue;

            // The latest scene attempt is decisive even if incomplete, stopped or
            // inconsistent. Never search behind it for a more convenient result.
            ChatMessage request = chat.Messages[i - 1];
            if (reply.MediaJobId is not { } job
                || chat.Messages.Count(row => row.MediaJobId == job) != 1
                || !IsOwnedStoryboardClipPair(chat, board, request, reply, job, imageLimit, recovering: true))
                return null;
            return CaptureStoryboardVideoPair(chat, board, request, reply, imageLimit, tailOnly: false);
        }
        return null;
    }

    private static StillSelection ResolveStoryboardStill(Conversation chat, Storyboard board, Scene scene, long limit,
        bool exactLiveReference = false)
    {
        if (scene.StillLineage is null)
        {
            bool hasDirect = chat.Messages.Any(message => message.CharacterStorySceneId == scene.RevisionId
                && message.CharacterReferenceAction is Render or Edit);
            if (!hasDirect)
            {
                var adopted = ResolveAdoptedStoryboardStill(chat, board, scene, limit);
                if (adopted.ObservedAttempt) return adopted;
            }
            var (still, digest) = ChooseVideoStill(chat, limit, scene.RevisionId);
            bool seen = chat.Messages.Any(message => IsOwnedBy(chat, message) && message.CharacterStoryScopeId == board.ScopeId
                && message.CharacterStorySceneId == scene.RevisionId && message.CharacterReferenceAction is Render or Edit);
            return new(still, digest, seen);
        }

        ChatMessage? pin = LastPin(chat);
        if (pin == null || !IsDigest(pin.CharacterReferenceDigest) || !LocalStoryboardRenderArchive.IsCanonicalId(board.ScopeId))
            return default;
        var (pinnedImage, _) = ChooseEditSource(chat, null, limit);
        if (pinnedImage is null) return new(null, null, true);
        int pinIndex = chat.Messages.IndexOf(pin);
        string[] revisions = (scene.RevisionId + "," + scene.StillLineage).Split(',');
        if (revisions.Length > MaximumStillParents + 1 || revisions.Any(id => !LocalStoryboardRenderArchive.IsCanonicalId(id)))
            return new(null, null, true);
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = pinIndex + 1; i < chat.Messages.Count; i++)
        {
            ChatMessage marker = chat.Messages[i];
            if (marker.Role == "user" && IsOwnedBy(chat, marker) && marker.MessageId is { } id
                && Array.IndexOf(revisions, id) >= 0
                && marker.CharacterReferenceAction is StoryEdit or StoryScene
                && (marker.CharacterStoryScopeId == board.ScopeId
                    || (marker.CharacterReferenceAction == StoryScene && marker.CharacterStoryScopeId is null))
                && !positions.TryAdd(id, i))
                return new(null, null, true);
        }
        var windows = new Dictionary<string, (int Start, int Stop)>(StringComparer.Ordinal);
        int stop = chat.Messages.Count;
        foreach (string revision in revisions)
        {
            if (!positions.TryGetValue(revision, out int start) || start >= stop || !windows.TryAdd(revision, (start, stop)))
                return new(null, null, true);
            stop = start;
        }

        for (int i = chat.Messages.Count - 1; i > pinIndex; i--)
        {
            ChatMessage attempt = chat.Messages[i];
            if (!IsOwnedBy(chat, attempt)
                || attempt.CharacterStorySceneId is not { } revision || !windows.TryGetValue(revision, out var window)
                || attempt.CharacterReferenceAction is not (Edit or Render))
                continue;
            // The latest exact-lineage attempt is decisive, even when it is a
            // lone request, failed reply, or record outside its revision window.
            if (attempt.CharacterStoryScopeId != board.ScopeId || attempt.CharacterReferenceAction != Render
                || i <= window.Start + 1 || i >= window.Stop)
                return new(null, null, true);
            ChatMessage request = chat.Messages[i - 1];
            if (request.Role != "user" || !IsOwnedBy(chat, request) || request.CharacterReferenceAction != Edit
                || request.CharacterStorySceneId != revision || request.CharacterStoryScopeId != board.ScopeId
                || !string.Equals(request.CharacterReferenceDigest, pin.CharacterReferenceDigest, StringComparison.OrdinalIgnoreCase)
                || request.Attachments is not { Count: 1 } || request.Attachments[0].Id != pinnedImage.Id
                || request.Attachments[0].LocalPath != pinnedImage.LocalPath
                || (exactLiveReference && !SameStoryboardImage(request.Attachments[0], pinnedImage))
                || !string.Equals(request.Content, scene.Still, StringComparison.Ordinal)
                || attempt.Role != "assistant" || attempt.IsError || attempt.IsStreaming || attempt.MediaJobKind != "edit"
                || attempt.MediaJobState != ChatMediaJobReconciler.Completed || string.IsNullOrEmpty(attempt.MediaJobId)
                || !IsDigest(attempt.CharacterReferenceDigest))
                return new(null, null, true);
            ChatAttachment? source = SingleVideoStill(attempt.Attachments, limit);
            if (source?.MediaJobId != attempt.MediaJobId) return new(null, null, true);
            if (revision != scene.RevisionId && (scene.StillAnchor is null
                || MakeStillReuseReceipt(source, attempt.CharacterReferenceDigest) != scene.StillAnchor))
                return new(null, null, true);
            return new(source, attempt.CharacterReferenceDigest, true);
        }
        // A motion-only descendant can retain its original reviewed cross-scene
        // adoption, but the original marker is not a generated Edit/Render row.
        // Look only at this exact target's initial revision, never another
        // destination's inherited image, and only after excluding every real
        // (including incomplete) target render attempt in the lineage.
        if (revisions.Length > 1 && revisions[^1] == scene.Id)
        {
            var markers = chat.Messages.Where(row => row.CharacterReferenceAction == StorySceneStillAdoption
                && row.CharacterStorySceneId == scene.Id).Take(2).ToArray();
            if (markers.Length == 0) return default;
            var ids = revisions.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in chat.Messages)
            {
                if (row.MessageId is { } id && ids.Contains(id) && !seen.Add(id)
                    || row.CharacterStorySceneId is { } revision && ids.Contains(revision)
                        && row.CharacterReferenceAction is Edit or Render)
                    return new(null, null, true);
            }
            var original = chat.Messages[positions[scene.Id]];
            var adoptionTarget = ParseScene(scene.Id, original.Content);
            if (seen.Count != ids.Count || original.CharacterReferenceAction != StoryScene || adoptionTarget is null
                || adoptionTarget.Still != scene.Still || scene.StillAnchor is null)
                return new(null, null, true);
            adoptionTarget = adoptionTarget with { RevisionId = scene.Id };

            if (markers is not [var marker]
                || chat.Messages.IndexOf(marker) <= positions[scene.Id]
                || chat.Messages.IndexOf(marker) >= positions[revisions[^2]]
                || marker.CharacterStoryStillReuseReceipt != scene.StillAnchor)
                return new(null, null, true);
            for (int step = 0; step < revisions.Length - 1; step++)
            {
                var edit = chat.Messages[positions[revisions[step]]];
                if (edit.CharacterReferenceAction != StoryEdit || edit.CharacterStorySceneId != scene.Id
                    || edit.IsStreaming || edit.IsError || edit.SwitchedToUncensored || edit.TextInterruption is not null
                    || edit.CharacterStoryScopeId != board.ScopeId
                    || edit.CharacterStoryStillParentRevisionId != revisions[step + 1]
                    || edit.CharacterStoryStillReuseReceipt != scene.StillAnchor
                    || !string.Equals(edit.CharacterReferenceDigest, pin.CharacterReferenceDigest, StringComparison.OrdinalIgnoreCase)
                    || ParseScene(scene.Id, edit.Content) is not { } parsed || parsed.Still != adoptionTarget.Still)
                    return new(null, null, true);
            }

            var adopted = ResolveAdoptedStoryboardStill(chat, board, adoptionTarget, limit);
            if (MakeStillReuseReceipt(adopted.Still, adopted.Digest) != scene.StillAnchor)
                return new(null, null, true);
            return adopted;
        }

        return default;
    }
    internal sealed record RemovedScene(Scene Scene, int Index, string RemovalId);
    internal sealed record MovedScene(Scene Scene, int PreviousIndex, int NewIndex, string MoveId, Scene? SwapPartner = null);
    internal sealed record PromptEdit(Scene Previous, Scene Edited, int Index);
    internal sealed record Storyboard(string Title, string? ScopeId, IReadOnlyList<Scene> Scenes)
    {
        internal RemovedScene? UndoRemoval { get; init; }
        internal MovedScene? UndoMove { get; init; }
        internal PromptEdit? UndoPromptEdit { get; init; }
        // Null for a board opened by its start marker. A reopened activation
        // does not change the enduring scene/media scope.
        internal string? ReopenedById { get; init; }
    }
    internal sealed record ClosedStoryboard(string ScopeId, string CloseId, string PinDigest);
    internal sealed record StoryCommand(string Operation, string Text, int Number = 0, int Destination = 0, string? Voice = null, int Milliseconds = 0, int StartMilliseconds = 0, int GainPercent = 0, string? TargetTitle = null, bool AfterAnchor = false);

    internal static StoryCommand ParseStoryCommand(string input)
    {
        if (input.Length > 2400) return new("invalid", string.Empty);
        string[] fields = input.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length == 0) return new("show", string.Empty);
        string command = fields[0].ToLowerInvariant();
        string value = fields.Length == 2 ? fields[1].Trim() : string.Empty;
        if (command is CompareNamedStoryboardScenes or SwapNamedStoryboardScenes or MoveNamedStoryboardSceneRelative)
            return !input.Any(char.IsControl) ? ParseNamedStoryboardScenePair(value, command) : new("invalid", string.Empty);
        if (command is CompareStoryboardScenes or MoveStoryboardSceneBefore or MoveStoryboardSceneAfter)
        {
            string[] ordinals = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return !input.Any(char.IsControl) && ordinals.Length == 2
                && TrySceneNumber(ordinals[0], out int first) && TrySceneNumber(ordinals[1], out int second) && first != second
                ? new(command, string.Empty, first, second, AfterAnchor: command == MoveStoryboardSceneAfter) : new("invalid", string.Empty);
        }
        if (command == RenderNamedScene)
            return !input.Any(char.IsControl) && TryReadQuotedSceneTitle(value.AsSpan(), out string titleForRender)
                ? new(command, string.Empty, TargetTitle: titleForRender) : new("invalid", string.Empty);
        if (command is RenderSelectedScene or DiscardFocusedStoryboardResume or CheckSceneNarration)
            return !input.Any(char.IsControl) && TryCanonicalFocusedSceneNumber(value, out int focus)
                ? new(command, string.Empty, focus) : new("invalid", string.Empty);
        if (command == TextStoryboardPermutation)
            return new(command, !input.Any(char.IsControl) && TryTextStoryboardPermutation(value, out _) ? value : string.Empty);
        if (command is ShowStoryboardProgress or ReviewTextStoryboardReorder)
            return value.Length == 0 && !input.Any(char.IsControl) ? new(command, string.Empty) : new("invalid", string.Empty);
        if ((command is "show" or "close" or "reopen" or "checklist" or "check" or "assemble" or "assemble-narrated" or ExportPortraitStoryboard or ExportNarratedPortraitStoryboard or ExportNarratedStoryboardHoldLastFrame or ExportStoryboardFadeJoins or "runtime"
            or "render" or RenderWholeBoard or RenderNextScene or ResumeStoryboard or DiscardStoryboardResume or "restore" or "undo-move" or "undo-prompt-edit" or ComparePromptEdit) && value.Length == 0)
            return new(command, string.Empty);
        if ((command is "new" or "start" or TextStoryStartCommand) && IsBoundedLine(value, 96)
            && (command != TextStoryStartCommand || !input.Any(char.IsControl))) return new(command, value);
        if ((command is TextStoryReopenCommand or TextStoryUndoPromptCommand or "plan-close") && value.Length == 0 && !input.Any(char.IsControl))
            return new(command, string.Empty);
        if (command is ("rename" or TextStoryRenameCommand) && !input.Any(char.IsControl) && IsStoryboardRenameTitle(value))
            return new(command, value);
        if (command == "insert")
        {
            string[] args = value.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            return !input.Any(char.IsControl) && args.Length == 2 && TrySceneNumber(args[0], out int position)
                && ParseScene("pending", args[1].Trim()) != null
                ? new("insert", args[1].Trim(), position) : new("invalid", string.Empty);
        }
        if (command == "scene" && ParseScene("pending", value) != null) return new("scene", value);
        if (command == "duplicate" && !input.Any(char.IsControl))
        {
            if (TrySceneNumber(value, out int duplicate)) return new(command, string.Empty, duplicate);
            string[] args = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (args.Length == 3 && args[1].Equals("before", StringComparison.OrdinalIgnoreCase)
                && TrySceneNumber(args[0], out int source) && TrySceneNumber(args[2], out int before))
                return new(command, string.Empty, source, before);
        }
        if (command is "edit" or "move" or "rename-scene" or "edit-still" or "edit-motion" or "motion-copy" or "still-copy" or "narration-copy" or "swap")
        {
            string[] args = value.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (args.Length != 2 || !TrySceneNumber(args[0], out int source))
                return new("invalid", string.Empty);
            if (command == "edit" && ParseScene("pending", args[1].Trim()) != null)
                return new("edit", args[1].Trim(), source);
            if ((command is "edit-still" or "edit-motion") && !input.Any(char.IsControl) && IsScenePrompt(args[1]))
                return new(command, args[1], source);
            if (command == "rename-scene" && !input.Any(char.IsControl) && IsSceneTitle(args[1]))
                return new(command, args[1], source);
            if (command == "move" && TrySceneNumber(args[1].Trim(), out int destination))
                return new("move", string.Empty, source, destination);
            if ((command is "motion-copy" or "still-copy" or "narration-copy" or "swap") && !input.Any(char.IsControl)
                && TrySceneNumber(args[1], out int other) && source != other)
                return new(command, string.Empty, source, other);
            return new("invalid", string.Empty);
        }
        if (command is ExportStoryboardInOrder or ExportNarratedStoryboardInOrder)
            return !input.Any(char.IsControl) && StorySceneOrder.Read(value) is { } order
                ? new(command, order.Text) : new("invalid", string.Empty);
        if (command is "assemble-range" or "assemble-narrated-range" or CheckStoryboardRange)
        {
            string[] exact = value.Split(' ');
            return !input.Any(char.IsControl) && exact.Length == 2 && TrySceneNumber(exact[0], out int first)
                && TrySceneNumber(exact[1], out int last) && first < last
                && (command != CheckStoryboardRange
                    || (TryCanonicalFocusedSceneNumber(exact[0], out _) && TryCanonicalFocusedSceneNumber(exact[1], out _)))
                ? new(command, string.Empty, first, last) : new("invalid", string.Empty);
        }
        if (command == "narration-gain")
        {
            string[] exact = value.Split(' ');
            return !input.Any(char.IsControl) && exact.Length == 2 && TrySceneNumber(exact[0], out int scene)
                && TryNarrationGainPercent(exact[1], out int percent)
                ? new(command, string.Empty, scene, GainPercent: percent) : new("invalid", string.Empty);
        }
        if (command == NarrationDelayCommand)
        {
            string[] exact = value.Split(' ');
            return !input.Any(char.IsControl) && exact.Length == 2 && TrySceneNumber(exact[0], out int scene)
                && TryNarrationDelayMilliseconds(exact[1], out int milliseconds)
                ? new(command, string.Empty, scene, Milliseconds: milliseconds) : new("invalid", string.Empty);
        }
        if (command is "narration-range" or "narration-silence")
        {
            string[] exact = value.Split(' ');
            return !input.Any(char.IsControl) && exact.Length == 3 && TrySceneNumber(exact[0], out int scene)
                && TryNarrationRange(exact[1], exact[2], out int start, out int end)
                ? new(command, string.Empty, scene, Milliseconds: end, StartMilliseconds: start)
                : new("invalid", string.Empty);
        }
        if (command == "narration-trim")
        {
            string[] exact = value.Split(' ');
            return !input.Any(char.IsControl) && exact.Length == 2 && TrySceneNumber(exact[0], out int scene)
                && TryNarrationTrimLength(exact[1], out int milliseconds)
                ? new(command, string.Empty, scene, Milliseconds: milliseconds) : new("invalid", string.Empty);
        }
        if (command is "narrate-voice" or "narration-replace-voice")
        {
            string[] narration = value.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
            if (narration.Length == 3 && TrySceneNumber(narration[0], out int scene)
                && IsNarrationVoice(narration[1]) && IsBoundedLine(narration[2].Trim(), MaximumNarrationTextLength))
                return new(command == "narrate-voice" ? "narrate" : "narration-replace", narration[2].Trim(), scene, Voice: narration[1].ToLowerInvariant());
            return new("invalid", string.Empty);
        }
        if (command is "narrate" or "narration-replace")
        {
            string[] narration = value.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (narration.Length == 2 && TrySceneNumber(narration[0], out int scene)
                && IsBoundedLine(narration[1].Trim(), MaximumNarrationTextLength))
                return new(command, narration[1].Trim(), scene);
            return new("invalid", string.Empty);
        }
        if (command is NamedSceneEdit or NamedSceneStillEdit or NamedSceneMotionEdit or NamedSceneTitleEdit)
            return input.Any(char.IsControl) ? new("invalid", string.Empty) : ParseNamedStoryboardSceneEdit(value, command);
        if (command is NamedSceneInspection or FindTextStoryboardScenes or FindStoryboardScenes)
            return !input.Any(char.IsControl) && TryReadQuotedSceneTitle(value.AsSpan(), out string namedTitle)
                ? new(command, namedTitle)
                : new(command == NamedSceneInspection ? "invalid" : command, string.Empty);
        if (command == "show-scenes" && !input.Any(char.IsControl))
        {
            string[] range = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (range.Length == 2 && TrySceneNumber(range[0], out int first) && TrySceneNumber(range[1], out int last) && first < last)
                return new(command, string.Empty, first, last);
        }
        if (command == RestoreMissingStoryboardClip)
            return !input.Any(char.IsControl) && TryCanonicalFocusedSceneNumber(value, out int restoreScene)
                ? new(command, string.Empty, restoreScene) : new("invalid", string.Empty);
        if ((command is "show-scene" or "check-scene" or "assemble-narrated-except" or RecoverStoryboardClip) && !input.Any(char.IsControl) && TrySceneNumber(value, out int sceneToShow))
            return new(command, string.Empty, sceneToShow);
        if ((command is "image" or "video" or "narration" or "narration-clear" or "narration-restore" or "narration-restore-previous" or "remove") && TrySceneNumber(value, out int number))
            return new(command, string.Empty, number);
        return new("invalid", string.Empty);
    }

    // One local preset identifier, not a model path, URL, blend or install request.
    private static bool IsNarrationVoice(string value) => value.Length is > 0 and <= 40
        && char.IsAsciiLetter(value[0]) && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');

    private static bool TrySceneNumber(string value, out int number) =>
        int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number)
        && number is >= 1 and <= MaximumScenes;

    internal static Scene? NumberedScene(Storyboard board, int number) =>
        number >= 1 && number <= board.Scenes.Count && number <= MaximumScenes
            ? board.Scenes[number - 1] : null;

    // Compare canonical Unicode spellings without rewriting any saved titles.
    // Case and canonical collisions are ambiguous even for a verbatim match.
    internal static int[] NamedSceneOrdinals(Storyboard board, string title)
    {
        if (!IsSceneTitle(title) || board.Scenes.Count > MaximumScenes) return [];
        string key = title.Normalize(NormalizationForm.FormC);
        return Enumerable.Range(1, board.Scenes.Count)
            .Where(number =>
            {
                string saved = board.Scenes[number - 1].Title;
                return IsSceneTitle(saved)
                    && string.Equals(saved.Normalize(NormalizationForm.FormC), key, StringComparison.OrdinalIgnoreCase);
            }).ToArray();
    }

    internal static int[]? FindSceneTitleOrdinals(Storyboard board, string fragment)
    {
        static string? NormalizeTitle(string title)
        {
            if (!IsSceneTitle(title)) return null;
            // A well-formed UTF-16 sequence can still be rejected by the platform normalizer.
            try { return title.Normalize(NormalizationForm.FormC); }
            catch (ArgumentException) { return null; }
        }

        if (board.Scenes.Count > MaximumScenes || NormalizeTitle(fragment) is not { } key) return null;
        return Enumerable.Range(1, board.Scenes.Count)
            .Where(number => NormalizeTitle(board.Scenes[number - 1].Title) is { } saved
                && saved.Contains(key, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    internal static Storyboard? ReadStoryboard(Conversation chat) => ReadStoryboardHistory(chat).Active;

    internal static ClosedStoryboard? PrepareStoryboardReopen(Conversation chat) =>
        HasActiveStoryJobs(chat) ? null : ReadStoryboardHistory(chat).Closed;

    // The same projection and message structure are used for text plans, but
    // the separate start marker can never appear in the pinned media board.
    internal static bool IsTextStoryboardPrompt(string prompt)
    {
        int end = prompt.AsSpan().IndexOfAny(" \t\r\n");
        string operation = (end < 0 ? prompt : prompt[..end]).ToLowerInvariant();
        return operation is TextStoryStartCommand or TextStoryRenameCommand or TextStoryReopenCommand or TextStoryUndoPromptCommand or FindTextStoryboardScenes or ReviewTextStoryboardReorder or TextStoryboardPermutation or "plan-close";
    }

    internal static (Storyboard? Active, ClosedStoryboard? Closed) ReadTextStoryboard(Conversation chat) =>
        chat.IsIncognito || !chat.Messages.Any(message => message.CharacterReferenceAction == StoryTextStart)
            ? default : ReadStoryboardHistory(chat, textOnly: true);

    private static (Storyboard? Active, ClosedStoryboard? Closed) ReadStoryboardHistory(Conversation chat, bool textOnly = false)
    {
        ChatMessage? pin = textOnly ? null : LastPin(chat);
        string? pinDigest = pin?.CharacterReferenceDigest;
        if (!textOnly && (pin == null || !IsDigest(pinDigest))) return default;
        string? title = null;
        string? scopeId = null;
        string? closedBy = null;
        string? reopenedBy = null;
        var lifecycleIds = new HashSet<string>(StringComparer.Ordinal);
        var scenes = new List<Scene>();
        RemovedScene? removed = null;
        MovedScene? moved = null;
        PromptEdit? promptEdit = null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        int pinIndex = pin is null ? -1 : chat.Messages.IndexOf(pin);
        // Remember prior lifecycle identities without rebuilding their scenes.
        // Replaying an older Start after pinning the same bytes is not a new board.
        for (int i = 0; i < pinIndex; i++)
        {
            ChatMessage prior = chat.Messages[i];
            if (prior.Role == "user" && IsOwnedBy(chat, prior)
                && prior.CharacterReferenceAction is StoryStart or StoryClose or StoryReopen
                && LocalStoryboardRenderArchive.IsCanonicalId(prior.MessageId))
                lifecycleIds.Add(prior.MessageId!);
        }
        for (int i = pinIndex + 1; i < chat.Messages.Count; i++)
        {
            ChatMessage message = chat.Messages[i];
            if (message.Role != "user" || !IsOwnedBy(chat, message)) continue;
            if (textOnly && (message.CharacterReferenceAction is not (StoryTextStart or StoryTextRename or StoryClose or StoryReopen
                    or StoryScene or StoryInsert or StoryEdit or StoryMove or StoryUndoMove or StoryTextUndoPromptEdit or StoryRemove or StoryRestore)
                || (message.CharacterReferenceAction == StoryRestore && message.Content != "restore")
                || message.CharacterReferenceOwnerId != chat.Id || message.CharacterReferenceDigest is not null
                || message.Attachments is not { Count: 0 }
                || message.CharacterStoryStillParentRevisionId is not null || message.CharacterStoryStillReuseReceipt is not null
                || (message.CharacterStorySwap is not null && message.CharacterReferenceAction != StoryMove)
                || (message.CharacterStoryMoveId is not null && message.CharacterReferenceAction != StoryUndoMove)
                || (message.CharacterReferenceAction == StoryTextUndoPromptEdit
                    && (message.CharacterStoryInsertion is not null || message.CharacterStoryRemovalId is not null
                        || message.CharacterStoryNarration is not null || message.ComicStory is not null
                        || message.ComicStoryBatchFields is not null))
                || ((message.CharacterStorySwap is not null || message.CharacterReferenceAction == StoryUndoMove)
                    && (message.CharacterStoryLifecycleParentId != (reopenedBy ?? scopeId)
                        || lifecycleIds.Contains(message.MessageId!)))
                || !LocalStoryboardRenderArchive.IsCanonicalId(message.MessageId)
                || (message.CharacterReferenceAction != StoryTextStart && (scopeId is null || message.CharacterStoryScopeId != scopeId))
                || (message.CharacterReferenceAction == StoryTextStart && (title is not null || message.CharacterStoryScopeId is not null))))
                continue;
            if (message.CharacterReferenceAction == (textOnly ? StoryTextStart : StoryStart) && IsBoundedLine(message.Content, 96))
            {
                string? nextScope = Guid.TryParseExact(message.MessageId, "N", out _) ? message.MessageId : null;
                if (nextScope is not null && !lifecycleIds.Add(nextScope)) continue; // An old Start must not revive its scope.
                title = message.Content;
                scopeId = nextScope;
                closedBy = null;
                reopenedBy = null;
                scenes.Clear();
                ids.Clear();
                removed = null;
                moved = null;
                promptEdit = null;
            }
            if (title == null) continue;
            if (message.CharacterReferenceAction == StoryClose)
            {
                string? parent = message.CharacterStoryLifecycleParentId;
                // Old Close markers were scope-bound only. They are valid only before this
                // board is reopened, so delayed old markers cannot close a new activation.
                bool matchesActivation = parent == (reopenedBy ?? scopeId)
                    || (parent is null && reopenedBy is null);
                if (closedBy is null && matchesActivation && message.Content == "close"
                    && LocalStoryboardRenderArchive.IsCanonicalId(scopeId) && scopeId == message.CharacterStoryScopeId
                    && message.CharacterStorySceneId is null && LocalStoryboardRenderArchive.IsCanonicalId(message.MessageId)
                    && !ids.Contains(message.MessageId!) && lifecycleIds.Add(message.MessageId!))
                    closedBy = message.MessageId;
                continue;
            }
            if (message.CharacterReferenceAction == StoryReopen)
            {
                if (closedBy is not null && message.CharacterStoryLifecycleParentId == closedBy
                    && message.Content == "reopen" && scopeId == message.CharacterStoryScopeId
                    && message.CharacterStorySceneId is null
                    && string.Equals(message.CharacterReferenceDigest, pinDigest, StringComparison.OrdinalIgnoreCase)
                    && LocalStoryboardRenderArchive.IsCanonicalId(message.MessageId) && !ids.Contains(message.MessageId!)
                    && lifecycleIds.Add(message.MessageId!))
                {
                    closedBy = null;
                    reopenedBy = message.MessageId;
                    promptEdit = null;
                }
                continue;
            }
            if (closedBy is not null) continue;
            if (message.CharacterReferenceAction == (textOnly ? StoryTextRename : StoryRename))
            {
                if (LocalStoryboardRenderArchive.IsCanonicalId(scopeId) && scopeId == message.CharacterStoryScopeId
                    && message.CharacterStorySceneId is null && IsStoryboardRenameTitle(message.Content)
                    && LocalStoryboardRenderArchive.IsCanonicalId(message.MessageId)
                    && (!textOnly || message.CharacterStoryLifecycleParentId == (reopenedBy ?? scopeId)
                        && message.CharacterStoryInsertion is null && message.CharacterStoryRemovalId is null
                        && message.CharacterStoryPromptEditId is null && message.CharacterStoryNarration is null
                        && message.ComicStory is null && message.ComicStoryBatchFields is null
                        && !lifecycleIds.Contains(message.MessageId!))
                    && ids.Add(message.MessageId!))
                {
                    if (!textOnly && title != message.Content) promptEdit = null;
                    title = message.Content;
                }
                continue;
            }
            if (message.CharacterReferenceAction == StoryScene && scenes.Count < MaximumScenes
                && (message.CharacterStoryScopeId == null || (scopeId != null && message.CharacterStoryScopeId == scopeId))
                && Guid.TryParseExact(message.MessageId, "N", out _) && ids.Add(message.MessageId!))
            {
                Scene? scene = ParseScene(message.MessageId!, message.Content);
                if (scene != null)
                {
                    scenes.Add(scene);
                    removed = null;
                    moved = null;
                    promptEdit = null;
                }
            }
            if (message.CharacterReferenceAction == StoryInsert)
            {
                if (LocalStoryboardRenderArchive.IsCanonicalId(scopeId) && message.CharacterStoryScopeId == scopeId
                    && message.CharacterStoryLifecycleParentId == (reopenedBy ?? scopeId)
                    && string.Equals(message.CharacterReferenceDigest, pinDigest, StringComparison.OrdinalIgnoreCase)
                    && message.CharacterStoryInsertion is { } insertion
                    && insertion.Position >= 1 && insertion.Position <= scenes.Count && scenes.Count < MaximumScenes
                    && scenes[insertion.Position - 1] is { } anchor && anchor.Id == message.CharacterStorySceneId
                    && anchor.RevisionId == insertion.AnchorRevision && LocalStoryboardRenderArchive.IsCanonicalId(anchor.Id)
                    && LocalStoryboardRenderArchive.IsCanonicalId(anchor.RevisionId)
                    && LocalStoryboardRenderArchive.IsCanonicalId(message.MessageId) && !lifecycleIds.Contains(message.MessageId!)
                    && ParseScene(message.MessageId!, message.Content) is { } inserted && ids.Add(message.MessageId!))
                {
                    scenes.Insert(insertion.Position - 1, inserted);
                    removed = null;
                    moved = null;
                    promptEdit = null;
                }
                continue;
            }
            if (message.CharacterReferenceAction == StoryRestore)
            {
                if (removed != null && scopeId != null && message.CharacterStoryScopeId == scopeId
                    && message.CharacterStorySceneId == removed.Scene.Id && message.CharacterStoryRemovalId == removed.RemovalId
                    && Guid.TryParseExact(message.MessageId, "N", out _) && ids.Add(message.MessageId!)
                    && scenes.Count < MaximumScenes)
                {
                    scenes.Insert(removed.Index, removed.Scene);
                    removed = null;
                    moved = null;
                    promptEdit = null;
                }
                continue;
            }
            if (message.CharacterReferenceAction == StoryUndoMove)
            {
                if (moved != null && LocalStoryboardRenderArchive.IsCanonicalId(scopeId)
                    && message.CharacterStoryScopeId == scopeId && message.CharacterStoryMoveId == moved.MoveId
                    && message.CharacterStorySceneId == moved.Scene.Id && moved.NewIndex < scenes.Count
                    && moved.PreviousIndex < scenes.Count && scenes[moved.NewIndex] == moved.Scene
                    && (moved.SwapPartner is null || scenes[moved.PreviousIndex] == moved.SwapPartner)
                    && LocalStoryboardRenderArchive.IsCanonicalId(message.MessageId) && ids.Add(message.MessageId!))
                {
                    if (moved.SwapPartner is { } partner)
                        (scenes[moved.PreviousIndex], scenes[moved.NewIndex]) = (moved.Scene, partner);
                    else
                    {
                        scenes.RemoveAt(moved.NewIndex);
                        scenes.Insert(moved.PreviousIndex, moved.Scene);
                    }
                    moved = null;
                    promptEdit = null;
                }
                continue;
            }
            if (message.CharacterReferenceAction == (textOnly ? StoryTextUndoPromptEdit : StoryUndoPromptEdit))
            {
                if (promptEdit is { } pending && LocalStoryboardRenderArchive.IsCanonicalId(scopeId)
                    && message.CharacterStoryScopeId == scopeId && message.CharacterStoryLifecycleParentId == (reopenedBy ?? scopeId)
                    && message.Content == "undo-prompt-edit"
                    && string.Equals(message.CharacterReferenceDigest, pinDigest, StringComparison.OrdinalIgnoreCase)
                    && message.CharacterStorySceneId == pending.Edited.Id
                    && message.CharacterStoryPromptEditId == pending.Edited.RevisionId
                    && scenes[pending.Index] == pending.Edited && LocalStoryboardRenderArchive.IsCanonicalId(message.MessageId)
                    && !lifecycleIds.Contains(message.MessageId!) && ids.Add(message.MessageId!))
                {
                    // Restore the exact previous text as a new revision. Do not resurrect old
                    // still lineage, clip or narration identity, or read either revision's files.
                    Scene previous = pending.Previous;
                    scenes[pending.Index] = new Scene(previous.Id, message.MessageId!, previous.Title, previous.Still, previous.Motion);
                    promptEdit = null;
                    removed = null;
                    moved = null;
                }
                continue;
            }
            if (message.CharacterReferenceAction is not (StoryEdit or StoryMove or StoryRemove)
                || string.IsNullOrEmpty(message.CharacterStorySceneId)) continue;
            int index = scenes.FindIndex(scene => string.Equals(scene.Id, message.CharacterStorySceneId, StringComparison.Ordinal));
            if (index < 0) continue;
            if (message.CharacterReferenceAction == StoryRemove)
            {
                if (scopeId != null && message.CharacterStoryScopeId == scopeId && message.Content == "remove")
                {
                    bool identified = Guid.TryParseExact(message.MessageId, "N", out _);
                    if (identified && !ids.Add(message.MessageId!)) continue; // Ignore a replayed removal.
                    removed = identified ? new RemovedScene(scenes[index], index, message.MessageId!) : null;
                    scenes.RemoveAt(index);
                    moved = null;
                    promptEdit = null;
                }
                continue;
            }

            Scene current = scenes[index];
            if (message.CharacterReferenceAction == StoryMove && message.CharacterStorySwap is { } swap)
            {
                if (LocalStoryboardRenderArchive.IsCanonicalId(scopeId) && message.CharacterStoryScopeId == scopeId
                    && LocalStoryboardRenderArchive.IsCanonicalId(message.MessageId)
                    && TryMatchSceneSwap(swap, scenes, index, current, out int other) && ids.Add(message.MessageId!))
                {
                    Scene partner = scenes[other];
                    (scenes[index], scenes[other]) = (partner, current);
                    removed = null;
                    moved = new MovedScene(current, index, other, message.MessageId!, partner);
                    promptEdit = null;
                }
                continue;
            }
            // Legacy move records did not store their scope. New moves must match the current board.
            if (message.CharacterReferenceAction == StoryMove
                && (message.CharacterStoryScopeId == null || (scopeId != null && message.CharacterStoryScopeId == scopeId))
                && TrySceneNumber(message.Content, out int destination)
                && destination <= scenes.Count && destination != index + 1)
            {
                bool identified = LocalStoryboardRenderArchive.IsCanonicalId(scopeId)
                    && message.CharacterStoryScopeId == scopeId && LocalStoryboardRenderArchive.IsCanonicalId(message.MessageId);
                if (identified && !ids.Add(message.MessageId!)) continue; // Ignore a replayed move.
                scenes.RemoveAt(index);
                scenes.Insert(destination - 1, current);
                removed = null;
                moved = identified ? new MovedScene(current, index, destination - 1, message.MessageId!) : null;
                promptEdit = null;
            }
            if (message.CharacterReferenceAction == StoryEdit
                && (message.CharacterStoryScopeId == null || (scopeId != null && message.CharacterStoryScopeId == scopeId))
                && Guid.TryParseExact(message.MessageId, "N", out _) && ids.Add(message.MessageId!))
            {
                Scene? edited = ParseScene(current.Id, message.Content);
                if (edited == null) continue;
                bool stillChanged = !string.Equals(current.Still, edited.Still, StringComparison.Ordinal);
                bool motionChanged = !string.Equals(current.Motion, edited.Motion, StringComparison.Ordinal);
                string? lineage = !stillChanged && !motionChanged ? current.StillLineage : null;
                StoryStillReuseReceipt? anchor = !stillChanged && !motionChanged ? current.StillAnchor : null;
                if (!stillChanged && motionChanged && scopeId != null && message.CharacterStoryScopeId == scopeId
                    && message.CharacterStoryStillParentRevisionId == current.RevisionId
                    && LocalStoryboardRenderArchive.IsCanonicalId(current.RevisionId)
                    && !textOnly && string.Equals(message.CharacterReferenceDigest, pinDigest, StringComparison.OrdinalIgnoreCase)
                    && (current.StillLineage?.Length ?? 0) <= (MaximumStillParents - 1) * 33 - 1)
                {
                    lineage = current.RevisionId + (current.StillLineage is { } ancestors ? "," + ancestors : string.Empty);
                    if (IsStillReuseReceipt(message.CharacterStoryStillReuseReceipt))
                        anchor = message.CharacterStoryStillReuseReceipt;
                }
                scenes[index] = edited with
                {
                    RevisionId = stillChanged || motionChanged ? message.MessageId! : current.RevisionId,
                    StillLineage = lineage,
                    StillAnchor = anchor
                };
                removed = null;
                moved = null;
                if (current != scenes[index])
                    promptEdit = (stillChanged || motionChanged) && LocalStoryboardRenderArchive.IsCanonicalId(scopeId)
                        && message.CharacterStoryScopeId == scopeId && LocalStoryboardRenderArchive.IsCanonicalId(current.Id)
                        && LocalStoryboardRenderArchive.IsCanonicalId(current.RevisionId)
                        && LocalStoryboardRenderArchive.IsCanonicalId(message.MessageId) && !lifecycleIds.Contains(message.MessageId!)
                        ? new PromptEdit(current, scenes[index], index) : null;
            }
        }
        if (title is null) return default;
        if (closedBy is not null) return (null, new ClosedStoryboard(scopeId!, closedBy, textOnly ? string.Empty : pinDigest!));
        return (new Storyboard(title, scopeId, scenes)
        { UndoRemoval = removed, UndoMove = moved, UndoPromptEdit = promptEdit, ReopenedById = reopenedBy }, null);
    }

    // A single history marker binds both reviewed positions, identities and revisions.
    // Replayed or reordered histories cannot silently substitute a different scene.
    internal sealed record RelativeSceneMove(Scene Source, Scene Anchor, int From, int AnchorPosition, int Destination, bool AfterAnchor)
    {
        internal IReadOnlyList<Scene> Project(Storyboard board)
        {
            var scenes = board.Scenes.ToList();
            scenes.RemoveAt(From - 1);
            scenes.Insert(Destination - 1, Source);
            return scenes;
        }
    }

    internal static RelativeSceneMove? BindStoryboardRelativeMove(Storyboard board, StoryCommand command)
    {
        var pair = command.Operation switch
        {
            MoveStoryboardSceneBefore or MoveStoryboardSceneAfter => (command.Number, command.Destination),
            MoveNamedStoryboardSceneRelative => ResolveNamedStoryboardScenePair(board, command),
            _ => null
        };
        return pair is { } ordinals ? MakeStoryboardRelativeMove(board, ordinals.Item1, ordinals.Item2, command.AfterAnchor || command.Operation == MoveStoryboardSceneAfter) : null;
    }

    internal static RelativeSceneMove? MakeStoryboardRelativeMove(Storyboard board, int from, int anchorPosition, bool afterAnchor)
    {
        if (!LocalStoryboardRenderArchive.IsCanonicalId(board.ScopeId) || from == anchorPosition
            || NumberedScene(board, from) is not { } source || NumberedScene(board, anchorPosition) is not { } anchor
            || !LocalStoryboardRenderArchive.IsCanonicalId(source.Id) || !LocalStoryboardRenderArchive.IsCanonicalId(source.RevisionId)
            || !LocalStoryboardRenderArchive.IsCanonicalId(anchor.Id) || !LocalStoryboardRenderArchive.IsCanonicalId(anchor.RevisionId))
            return null;
        int destination = (from < anchorPosition ? anchorPosition - 1 : anchorPosition) + (afterAnchor ? 1 : 0);
        return destination == from ? null : new(source, anchor, from, anchorPosition, destination, afterAnchor);
    }

    internal static bool MatchesRelativeMoveProjection(Storyboard reviewed, Storyboard? projected,
        RelativeSceneMove move, string markerId) =>
        MakeStoryboardRelativeMove(reviewed, move.From, move.AnchorPosition, move.AfterAnchor) == move
        && projected is not null && projected.Title == reviewed.Title && projected.ScopeId == reviewed.ScopeId
        && projected.ReopenedById == reviewed.ReopenedById && projected.UndoRemoval is null && projected.UndoPromptEdit is null
        && projected.UndoMove == new MovedScene(move.Source, move.From - 1, move.Destination - 1, markerId)
        && projected.Scenes.SequenceEqual(move.Project(reviewed));

    internal static (StoryboardChangeAdmission Admission, StorySceneSwapReceipt? Receipt) PrepareSceneSwap(
        Conversation chat, Storyboard board, int first, int second, ChatAttachment? pin, string? digest,
        StoryRenderResumeTicket? resume)
    {
        var admission = AdmitIdleStoryboardChange(chat, board, pin, digest, resume);
        return (admission, admission == StoryboardChangeAdmission.Allowed ? MakeSceneSwapReceipt(board, first, second) : null);
    }

    internal static StorySceneSwapReceipt? MakeSceneSwapReceipt(Storyboard board, int first, int second)
    {
        if (first == second || NumberedScene(board, first) is not { } a || NumberedScene(board, second) is not { } b
            || !LocalStoryboardRenderArchive.IsCanonicalId(a.Id) || !LocalStoryboardRenderArchive.IsCanonicalId(a.RevisionId)
            || !LocalStoryboardRenderArchive.IsCanonicalId(b.Id) || !LocalStoryboardRenderArchive.IsCanonicalId(b.RevisionId))
            return null;
        return new(first, second, a.RevisionId, b.Id, b.RevisionId);
    }

    private static bool TryMatchSceneSwap(StorySceneSwapReceipt swap, List<Scene> scenes, int index, Scene first, out int other)
    {
        other = -1;
        int a = swap.FirstPosition, b = swap.SecondPosition;
        if (!LocalStoryboardRenderArchive.IsCanonicalId(first.Id)
            || a != index + 1 || b == a || b < 1 || b > scenes.Count
            || !LocalStoryboardRenderArchive.IsCanonicalId(swap.FirstRevision) || swap.FirstRevision != first.RevisionId
            || !LocalStoryboardRenderArchive.IsCanonicalId(swap.SecondSceneId) || swap.SecondSceneId != scenes[b - 1].Id
            || !LocalStoryboardRenderArchive.IsCanonicalId(swap.SecondRevision) || swap.SecondRevision != scenes[b - 1].RevisionId)
            return false;
        other = b - 1;
        return true;
    }

    internal sealed record NarrationTarget(string ConversationId, string ScopeId, string SceneId, string RevisionId);

    internal static NarrationTarget? MakeNarrationTarget(Conversation chat, int ordinal)
    {
        if (chat.IsIncognito || ordinal < 1) return null;
        var board = ReadStoryboard(chat);
        if (board == null || !Guid.TryParseExact(board.ScopeId, "N", out Guid scope) || scope == Guid.Empty
            || ordinal > board.Scenes.Count) return null;
        var scene = board.Scenes[ordinal - 1];
        return new NarrationTarget(chat.Id, board.ScopeId!, scene.Id, scene.RevisionId);
    }

    internal static bool MatchesNarrationTarget(Conversation chat, NarrationTarget target)
    {
        if (chat.IsIncognito || chat.Id != target.ConversationId || string.IsNullOrEmpty(chat.Id)) return false;
        var board = ReadStoryboard(chat);
        return board != null && board.ScopeId == target.ScopeId && System.Linq.Enumerable.Any(board.Scenes,
            scene => scene.Id == target.SceneId && scene.RevisionId == target.RevisionId);
    }

    internal sealed record NarrationPickerSelection(NarrationTarget Target, int Number, string? BoardActivation,
        ChatMessage? Marker, string? MarkerAction, StoryNarrationReceipt? Receipt);

    internal static NarrationPickerSelection? CaptureNarrationPickerSelection(Conversation chat, int number)
    {
        if (MakeNarrationTarget(chat, number) is not { } target || ReadStoryboard(chat) is not { } board
            || board.ScopeId != target.ScopeId) return null;
        ChatMessage? marker = LatestNarrationMarker(chat, target);
        return new(target, number, board.ReopenedById, marker, marker?.CharacterReferenceAction, marker?.CharacterStoryNarration);
    }

    internal static NarrationTarget? CaptureVacantNarrationTarget(Conversation chat, int number)
    {
        if (CaptureNarrationPickerSelection(chat, number) is not { Marker: null } selection
            || !HasExactOrderedNarrationEvidence(chat, selection.Target, marker: null)
            || chat.Messages.Any(row => string.Equals(row.CharacterStorySceneId, selection.Target.RevisionId, StringComparison.OrdinalIgnoreCase)
                && (row.CharacterStoryNarration is not null || row.CharacterReferenceAction is StoryNarration or StoryNarrationClear)))
            return null;
        return selection.Target;
    }

    internal static bool MatchesNarrationPickerSelection(Conversation chat, NarrationPickerSelection selection) =>
        CaptureNarrationPickerSelection(chat, selection.Number) is { } current
        && current.Target == selection.Target && current.BoardActivation == selection.BoardActivation
        && ReferenceEquals(current.Marker, selection.Marker) && current.MarkerAction == selection.MarkerAction
        && ReferenceEquals(current.Receipt, selection.Receipt);

    internal static bool OwnsGeneratedNarrationVisit(Conversation owner, long visit,
        Conversation currentOwner, long currentVisit, NarrationPickerSelection narration) =>
        ReferenceEquals(owner, currentOwner) && visit == currentVisit
        && MatchesNarrationPickerSelection(owner, narration);

    internal static NarrationPickerSelection? CaptureNarrationVerification(Conversation chat, int number) =>
        !HasActiveStoryJobs(chat) && CaptureNarrationPickerSelection(chat, number) is
            { MarkerAction: StoryNarration, Receipt: { } receipt } selection && StoryNarrationWav.IsReceipt(receipt)
                ? selection : null;

    internal static NarrationPickerSelection? CaptureDisplayedNarrationVerification(Conversation chat,
        ChatMessage marker, StoryNarrationReceipt receipt)
    {
        if (chat.IsIncognito || !ReferenceEquals(marker.CharacterStoryNarration, receipt)
            || ReadStoryboard(chat) is not { } board || board.ScopeId != marker.CharacterStoryScopeId)
            return null;
        for (int i = 0; i < board.Scenes.Count; i++)
            if (board.Scenes[i].RevisionId == marker.CharacterStorySceneId)
                return CaptureNarrationVerification(chat, i + 1) is { } selection
                    && ReferenceEquals(selection.Marker, marker) && ReferenceEquals(selection.Receipt, receipt)
                        ? selection : null;
        return null;
    }

    internal static bool MatchesNarrationVerification(Conversation chat, NarrationPickerSelection selection) =>
        selection.MarkerAction == StoryNarration && StoryNarrationWav.IsReceipt(selection.Receipt)
        && !HasActiveStoryJobs(chat) && MatchesNarrationPickerSelection(chat, selection);

    internal static bool HasExactCurrentNarrationCopyEvidence(Conversation chat, NarrationPickerSelection selection) =>
        !chat.IsIncognito && chat.ParentConversationId is null && chat.ParentMessageId is null
        && chat.Messages.Count <= 10_000 && MatchesNarrationVerification(chat, selection)
        && HasExactOrderedNarrationEvidence(chat, selection.Target, selection.Marker)
        && !chat.Messages.Any(row => string.Equals(row.CharacterStorySceneId, selection.Target.RevisionId,
            StringComparison.OrdinalIgnoreCase) && row.CharacterStoryScopeId != selection.Target.ScopeId
            && (row.CharacterStoryNarration is not null || row.CharacterReferenceAction is StoryNarration or StoryNarrationClear));

    internal sealed record NarrationRestore(NarrationPickerSelection Selection, ChatMessage Current,
        ChatMessage Prior, StoryNarrationReceipt Receipt, bool Replacing)
    {
        internal NarrationTarget Target => Selection.Target;
    }

    internal static NarrationRestore? CaptureNarrationRestore(Conversation chat, int number, bool replacing = false)
    {
        if (HasActiveStoryJobs(chat) || CaptureNarrationPickerSelection(chat, number) is not { } selection
            || selection.Marker is not { } current)
            return null;
        int currentIndex = chat.Messages.IndexOf(current);
        var prior = NarrationMarkerBefore(chat, selection.Target, currentIndex);
        if (prior is not { CharacterReferenceAction: StoryNarration, CharacterStoryNarration: { } receipt }
            || !StoryNarrationWav.IsReceipt(receipt)) return null;
        if (!replacing)
            return current is { CharacterReferenceAction: StoryNarrationClear, CharacterStoryNarration: null }
                ? new(selection, current, prior, receipt, false) : null;

        if (current.CharacterReferenceAction != StoryNarration || current.IsError || current.IsStreaming
            || prior.IsError || prior.IsStreaming || current.CharacterStoryNarration is not { } attached || !StoryNarrationWav.IsReceipt(attached)
            || attached.AssetId == receipt.AssetId || string.Equals(attached.Sha256, receipt.Sha256, StringComparison.OrdinalIgnoreCase))
            return null;
        // A -> B -> A is already a return to the earlier WAV. Do not turn a
        // repeated restore into a hidden toggle back to B. A clear (or any
        // invalid receipt) remains a barrier rather than being skipped.
        var beforePrior = NarrationMarkerBefore(chat, selection.Target, chat.Messages.IndexOf(prior));
        if (beforePrior is { CharacterReferenceAction: StoryNarration, CharacterStoryNarration: { } before }
            && (before.AssetId == attached.AssetId || string.Equals(before.Sha256, attached.Sha256, StringComparison.OrdinalIgnoreCase)))
            return null;
        return new(selection, current, prior, receipt, true);
    }

    internal static bool MatchesNarrationRestore(Conversation chat, NarrationRestore restore) =>
        MatchesNarrationPickerSelection(chat, restore.Selection)
        && CaptureNarrationRestore(chat, restore.Selection.Number, restore.Replacing) is { } current
        && ReferenceEquals(current.Current, restore.Current) && ReferenceEquals(current.Prior, restore.Prior)
        && ReferenceEquals(current.Receipt, restore.Receipt);

    internal sealed record NarrationCopy(NarrationTarget Source, NarrationTarget Destination, ChatMessage Marker, StoryNarrationReceipt Receipt);

    internal static NarrationCopy? CaptureNarrationCopy(Conversation chat, int from, int to)
    {
        if (from == to || HasActiveStoryJobs(chat)
            || MakeNarrationTarget(chat, from) is not { } source || MakeNarrationTarget(chat, to) is not { } destination
            || ActiveNarration(chat, source) is not { CharacterStoryNarration: { } receipt } marker)
            return null;
        var copy = new NarrationCopy(source, destination, marker, receipt);
        return MatchesNarrationCopy(chat, copy) ? copy : null;
    }

    internal static bool MatchesNarrationCopy(Conversation chat, NarrationCopy copy) =>
        copy.Source.ScopeId == copy.Destination.ScopeId && copy.Source.SceneId != copy.Destination.SceneId
        && !HasActiveStoryJobs(chat) && MatchesNarrationTarget(chat, copy.Destination)
        && ReferenceEquals(ActiveNarration(chat, copy.Source), copy.Marker)
        && ReferenceEquals(copy.Marker.CharacterStoryNarration, copy.Receipt)
        // A malformed latest attachment is not an empty scene and cannot be overwritten.
        && IsVacantNarration(chat, copy.Destination);

    internal sealed record NarrationReplacement(ChatMessage Marker, StoryNarrationReceipt Receipt);

    internal static NarrationReplacement? CaptureNarrationReplacement(Conversation chat, NarrationTarget target)
    {
        ChatMessage? marker = ActiveNarration(chat, target);
        return marker?.CharacterStoryNarration is { } receipt ? new(marker, receipt) : null;
    }

    internal sealed record NarrationEditIdentity(NarrationTarget Target, string? BoardActivation,
        int Ordinal, string? MarkerId, StoryNarrationReceipt Receipt);

    internal static NarrationEditIdentity? CaptureNarrationEditIdentity(Conversation chat, NarrationTarget target)
    {
        if (chat.IsIncognito || chat.ParentConversationId is not null || chat.ParentMessageId is not null
            || chat.Messages.Count > 10_000 || HasActiveStoryJobs(chat)
            || ReadStoryboard(chat) is not { } board || board.ScopeId != target.ScopeId
            || ActiveNarration(chat, target) is not { CharacterStoryNarration: { } receipt } marker
            || marker.IsError || marker.IsStreaming || marker.SwitchedToUncensored || marker.TextInterruption is not null
            || marker.CharacterReferenceOwnerId != chat.Id
            || marker.MessageId is { } id && (!LocalStoryboardRenderArchive.IsCanonicalId(id)
                || chat.Messages.Count(row => string.Equals(row.MessageId, id, StringComparison.OrdinalIgnoreCase)) != 1)
            || chat.Messages.Any(row => string.Equals(row.CharacterStoryNarration?.AssetId, receipt.AssetId,
                StringComparison.OrdinalIgnoreCase) && (row.CharacterStoryNarration != receipt
                    || row.CharacterStoryScopeId != target.ScopeId || row.CharacterStorySceneId != target.RevisionId))
            || chat.Messages.Any(row => !ReferenceEquals(row, marker)
                && string.Equals(row.CharacterStorySceneId, target.RevisionId, StringComparison.OrdinalIgnoreCase)
                && (row.CharacterStoryNarration is not null || row.CharacterReferenceAction is StoryNarration or StoryNarrationClear)
                && (row.CharacterStoryScopeId != target.ScopeId || row.CharacterStorySceneId != target.RevisionId
                    || row.CharacterReferenceOwnerId != chat.Id || row.Role != "assistant" || row.IsError
                    || row.IsStreaming || row.SwitchedToUncensored || row.TextInterruption is not null
                    || row.CharacterReferenceAction == StoryNarration && !StoryNarrationWav.IsReceipt(row.CharacterStoryNarration)
                    || row.CharacterReferenceAction == StoryNarrationClear && row.CharacterStoryNarration is not null
                    || row.CharacterReferenceAction is not (StoryNarration or StoryNarrationClear)))) return null;

        return new(target, board.ReopenedById, chat.Messages.IndexOf(marker), marker.MessageId, receipt);
    }

    internal sealed record NarrationGain(NarrationTarget Target, NarrationReplacement Replacement,
        int Number, int Percent, ChatMessage Pin, string Digest);

    internal static NarrationGain? CaptureNarrationGain(Conversation chat, int number, int percent)
    {
        if (percent is < 1 or > 99 || MakeNarrationTarget(chat, number) is not { } target
            || LastPin(chat) is not { CharacterReferenceDigest: { } digest } pin || !IsDigest(digest)
            || CaptureNarrationReplacement(chat, target) is not { } replacement)
            return null;
        var gain = new NarrationGain(target, replacement, number, percent, pin, digest);
        return MatchesNarrationGain(chat, gain, gaming: false) ? gain : null;
    }

    internal static bool MatchesNarrationGain(Conversation chat, NarrationGain gain, bool gaming) =>
        !gaming && gain.Percent is >= 1 and <= 99
        && ReferenceEquals(LastPin(chat), gain.Pin) && gain.Pin.CharacterReferenceDigest == gain.Digest
        && IsDigest(gain.Digest) && MakeNarrationTarget(chat, gain.Number) == gain.Target
        && MayWriteGeneratedNarration(chat, gain.Target, gaming: false, gain.Replacement);

    internal sealed record NarrationDelay(NarrationTarget Target, NarrationReplacement Replacement,
        int Number, int Milliseconds, ChatMessage Pin, string Digest);

    internal static NarrationDelay? CaptureNarrationDelay(Conversation chat, int number, int milliseconds)
    {
        if (milliseconds is <= 0 or > StoryNarrationWav.MaximumSeconds * 1000
            || MakeNarrationTarget(chat, number) is not { } target
            || LastPin(chat) is not { CharacterReferenceDigest: { } digest } pin || !IsDigest(digest)
            || CaptureNarrationReplacement(chat, target) is not { } replacement) return null;
        var delay = new NarrationDelay(target, replacement, number, milliseconds, pin, digest);
        return MatchesNarrationDelay(chat, delay, gaming: false) ? delay : null;
    }

    internal static bool MatchesNarrationDelay(Conversation chat, NarrationDelay delay, bool gaming) =>
        !gaming && delay.Milliseconds is > 0 and <= StoryNarrationWav.MaximumSeconds * 1000
        && ReferenceEquals(LastPin(chat), delay.Pin) && delay.Pin.CharacterReferenceDigest == delay.Digest
        && IsDigest(delay.Digest) && MakeNarrationTarget(chat, delay.Number) == delay.Target
        && MayWriteGeneratedNarration(chat, delay.Target, gaming: false, delay.Replacement);

    internal static bool MayWriteGeneratedNarration(Conversation chat, NarrationTarget target, bool gaming,
        NarrationReplacement? replacement = null)
    {
        if (gaming || !MatchesNarrationTarget(chat, target) || HasActiveStoryJobs(chat)) return false;
        ChatMessage? active = ActiveNarration(chat, target);
        // Keep the old track active until the same marker and immutable receipt are replaced durably.
        return replacement is null ? IsVacantNarration(chat, target)
            : ReferenceEquals(active, replacement.Marker) && ReferenceEquals(active?.CharacterStoryNarration, replacement.Receipt);
    }

    private static bool IsVacantNarration(Conversation chat, NarrationTarget target) =>
        LatestNarrationMarker(chat, target) is null or
            { CharacterReferenceAction: StoryNarrationClear, CharacterStoryNarration: null };

    internal static ChatMessage? ActiveNarration(Conversation chat, NarrationTarget target)
    {
        if (!MatchesNarrationTarget(chat, target)) return null;
        var marker = LatestNarrationMarker(chat, target);
        return marker?.CharacterReferenceAction == StoryNarration
            && StoryNarrationWav.IsReceipt(marker.CharacterStoryNarration) ? marker : null;
    }

    internal enum RecordedSceneNarration { Missing, Recorded, Detached, Unconfirmed }

    internal static (RecordedSceneNarration Status, double? Seconds) ReviewStoryboardSceneNarration(
        Conversation chat, Storyboard board, Scene scene, int number)
    {
        if (chat.IsIncognito || string.IsNullOrEmpty(chat.Id) || !LocalStoryboardRenderArchive.IsCanonicalId(board.ScopeId)
            || ReadStoryboard(chat) is not { } current || current.ScopeId != board.ScopeId
            || current.ReopenedById != board.ReopenedById || NumberedScene(current, number) != scene)
            return (RecordedSceneNarration.Unconfirmed, null);

        var target = new NarrationTarget(chat.Id, board.ScopeId!, scene.Id, scene.RevisionId);
        return LatestNarrationMarker(chat, target) switch
        {
            null => (RecordedSceneNarration.Missing, null),
            { CharacterReferenceAction: StoryNarration, CharacterStoryNarration: { } receipt }
                when StoryNarrationWav.IsReceipt(receipt) => (RecordedSceneNarration.Recorded, Seconds(receipt)),
            { CharacterReferenceAction: StoryNarrationClear, CharacterStoryNarration: null } detached =>
                (RecordedSceneNarration.Detached,
                    NarrationMarkerBefore(chat, target, chat.Messages.IndexOf(detached))
                        is { CharacterReferenceAction: StoryNarration, CharacterStoryNarration: { } prior }
                        && StoryNarrationWav.IsReceipt(prior) ? Seconds(prior) : null),
            _ => (RecordedSceneNarration.Unconfirmed, null)
        };

        static double Seconds(StoryNarrationReceipt receipt) => (double)receipt.Frames / receipt.SampleRate;
    }

    private static ChatMessage? LatestNarrationMarker(Conversation chat, NarrationTarget target) =>
        NarrationMarkerBefore(chat, target, chat.Messages.Count);

    private static ChatMessage? NarrationMarkerBefore(Conversation chat, NarrationTarget target, int endExclusive)
    {
        for (int i = endExclusive - 1; i >= 0; i--)
        {
            ChatMessage message = chat.Messages[i];
            if (message.Role == "assistant" && IsOwnedBy(chat, message)
                && message.CharacterStoryScopeId == target.ScopeId && message.CharacterStorySceneId == target.RevisionId
                && message.CharacterReferenceAction is StoryNarration or StoryNarrationClear)
                return message;
        }
        return null;
    }

    internal sealed record NarrationExportEntry(NarrationTarget Target, ChatMessage? Marker, string? Action,
        StoryNarrationReceipt? Receipt);

    internal static IReadOnlyList<NarrationExportEntry>? CaptureNarrationExport(Conversation chat, Storyboard board,
        StorySceneRange? exportRange = null, StorySceneOrder? exportOrder = null, bool exactCurrent = false)
    {
        if (chat.IsIncognito || !MatchesRenderStoryboard(chat, board) || board.Scenes.Count == 0
            || (exportRange is { } interval && !interval.Fits(board.Scenes.Count))
            || (exportOrder is not null && (exportRange is not null || !exportOrder.Fits(board.Scenes.Count)))
            || ((exportOrder is not null || exactCurrent) && (chat.ParentConversationId is not null
                || chat.ParentMessageId is not null || chat.Messages.Count > 10_000))) return null;
        int first = exportRange?.First ?? 1;
        int last = exportRange?.Last ?? board.Scenes.Count;
        IReadOnlyList<int> ordinals = exportOrder?.Ordinals ?? Enumerable.Range(first, last - first + 1).ToArray();
        var entries = new List<NarrationExportEntry>(ordinals.Count);
        foreach (int ordinal in ordinals)
        {
            Scene scene = board.Scenes[ordinal - 1];
            var target = new NarrationTarget(chat.Id, board.ScopeId!, scene.Id, scene.RevisionId);
            var marker = LatestNarrationMarker(chat, target);
            if ((exportOrder is not null || exactCurrent) && !HasExactOrderedNarrationEvidence(chat, target, marker))
                return null;
            if (exactCurrent && chat.Messages.Any(row => string.Equals(row.CharacterStorySceneId, target.RevisionId, StringComparison.OrdinalIgnoreCase)
                && row.CharacterStoryScopeId != target.ScopeId
                && (row.CharacterStoryNarration is not null || row.CharacterReferenceAction is StoryNarration or StoryNarrationClear)))
                return null;
            var action = marker?.CharacterReferenceAction;
            var receipt = marker?.CharacterStoryNarration;
            // Silence must mean no marker or an explicit detach, not an unreadable
            // latest association or a fallback to an older WAV.
            if (action == StoryNarration ? !StoryNarrationWav.IsReceipt(receipt) : receipt is not null)
                return null;
            entries.Add(new NarrationExportEntry(target, marker, action, receipt));
        }
        return entries.Any(entry => entry.Receipt is not null) ? entries.AsReadOnly() : null;
    }

    // A selected scene can be silent only when its current revision has no
    // voice history for this scene or has the exact active explicit detach.
    // An earlier-revision voice is never quietly omitted or reused.
    private static bool HasExactOrderedNarrationEvidence(Conversation chat, NarrationTarget target, ChatMessage? marker)
    {
        var current = chat.Messages.Where(row => string.Equals(row.CharacterStoryScopeId, target.ScopeId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(row.CharacterStorySceneId, target.RevisionId, StringComparison.OrdinalIgnoreCase)
            && ObservesVoice(row)).ToArray();
        if (current.Any(row => row.CharacterStoryScopeId != target.ScopeId || row.CharacterStorySceneId != target.RevisionId
                || row.CharacterReferenceAction is not (StoryNarration or StoryNarrationClear)
                || row.CharacterReferenceOwnerId != chat.Id || row.Role != "assistant"
                || row.IsError || row.IsStreaming || row.SwitchedToUncensored || row.TextInterruption is not null
                || !LocalStoryboardRenderArchive.IsCanonicalId(row.MessageId)
                || (row.CharacterReferenceAction == StoryNarration
                    ? !StoryNarrationWav.IsReceipt(row.CharacterStoryNarration) : row.CharacterStoryNarration is not null)))
            return false;
        if (current.Length != 0)
        {
            var currentIds = current.Select(row => row.MessageId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return ReferenceEquals(current[^1], marker) && currentIds.Count == current.Length
                && chat.Messages.Count(row => row.MessageId is not null && currentIds.Contains(row.MessageId)) == current.Length
                && (marker!.CharacterReferenceAction != StoryNarrationClear
                    || (current.Length >= 2 && current[^2].CharacterReferenceAction == StoryNarration));
        }

        // Story edits keep the scene ID and use their row IDs as new revision
        // IDs. Treat any observed attached voice for those earlier IDs as
        // unconfirmed for a fresh revision, even if an old track was detached.
        var priorRevisions = chat.Messages.Where(row => row.Role == "user" && IsOwnedBy(chat, row)
            && (row.CharacterStoryScopeId is null || row.CharacterStoryScopeId == target.ScopeId)
            && row.CharacterStorySceneId == target.SceneId
            && row.CharacterReferenceAction is StoryEdit or StoryUndoPromptEdit
            && LocalStoryboardRenderArchive.IsCanonicalId(row.MessageId))
            .Select(row => row.MessageId!).Append(target.SceneId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return marker is null && !chat.Messages.Any(row => string.Equals(row.CharacterStoryScopeId, target.ScopeId, StringComparison.OrdinalIgnoreCase)
            && row.CharacterStorySceneId is { } revision && priorRevisions.Contains(revision)
            && ObservesVoice(row));

        static bool ObservesVoice(ChatMessage row) =>
            row.CharacterStoryNarration is not null || row.CharacterReferenceAction is StoryNarration or StoryNarrationClear;
    }

    internal static bool MatchesNarrationExport(Conversation chat, Storyboard board, IReadOnlyList<NarrationExportEntry> frozen,
        StorySceneRange? exportRange = null, StorySceneOrder? exportOrder = null, bool exactCurrent = false)
    {
        if (CaptureNarrationExport(chat, board, exportRange, exportOrder, exactCurrent) is not { } current || current.Count != frozen.Count) return false;
        for (int i = 0; i < current.Count; i++)
            if (current[i].Target != frozen[i].Target || current[i].Action != frozen[i].Action
                || !ReferenceEquals(current[i].Marker, frozen[i].Marker)
                || !ReferenceEquals(current[i].Receipt, frozen[i].Receipt))
                return false;
        return true;
    }

    internal static bool MatchesNarratedClipOrder(Storyboard board, IEnumerable<string> revisionIds,
        StorySceneRange? exportRange, StorySceneOrder? exportOrder = null)
    {
        if (exportOrder is not null)
            return exportRange is null && exportOrder.Fits(board.Scenes.Count)
                && exportOrder.Ordinals.Select(number => board.Scenes[number - 1].RevisionId).SequenceEqual(revisionIds);
        if (exportRange is { } interval && !interval.Fits(board.Scenes.Count)) return false;
        int start = (exportRange?.First ?? 1) - 1;
        int end = exportRange?.Last ?? board.Scenes.Count;
        return board.Scenes.Skip(start).Take(end - start).Select(scene => scene.RevisionId).SequenceEqual(revisionIds);
    }

    /// <summary>One existing exact track omitted from this output only, not detached or reclassified as missing.</summary>
    internal static NarrationTarget? SelectNarrationOmission(IReadOnlyList<NarrationExportEntry> frozen, int sceneNumber)
    {
        if (sceneNumber < 1 || sceneNumber > frozen.Count || frozen[sceneNumber - 1].Receipt is null) return null;
        if (!frozen.Where((entry, index) => index != sceneNumber - 1 && entry.Receipt is not null).Any())
            return null;
        return frozen[sceneNumber - 1].Target;
    }

    internal static StoryNarrationReceipt? NarrationForExport(NarrationExportEntry entry, NarrationTarget? omitted) =>
        entry.Target == omitted ? null : entry.Receipt;

    internal static NarrationTarget? TargetForNarrationMessage(Conversation chat, ChatMessage message)
    {
        if (message.CharacterReferenceAction != StoryNarration || message.Role != "assistant" || !IsOwnedBy(chat, message))
            return null;
        var board = ReadStoryboard(chat);
        if (board?.ScopeId == null || board.ScopeId != message.CharacterStoryScopeId) return null;
        foreach (var scene in board.Scenes)
            if (scene.RevisionId == message.CharacterStorySceneId)
            {
                var target = new NarrationTarget(chat.Id, board.ScopeId, scene.Id, scene.RevisionId);
                return ReferenceEquals(message, ActiveNarration(chat, target)) ? target : null;
            }
        return null;
    }

    internal enum StoryStartAdmission { Allowed, ExistingBoard, Busy }

    internal static StoryStartAdmission AdmitStoryboardStart(Conversation chat, Storyboard? board, bool allowReplace)
    {
        if (HasActiveStoryJobs(chat)) return StoryStartAdmission.Busy;
        return board != null && !allowReplace ? StoryStartAdmission.ExistingBoard : StoryStartAdmission.Allowed;
    }

    internal enum StoryboardChangeAdmission { Allowed, ChangedBoard, Busy, HasResume }

    internal static StoryboardChangeAdmission AdmitIdleStoryboardChange(Conversation chat, Storyboard board, ChatAttachment? pin,
        string? digest, StoryRenderResumeTicket? resume)
    {
        if (!LocalStoryboardRenderArchive.IsCanonicalId(board.ScopeId) || !MatchesRenderStoryboard(chat, board))
            return StoryboardChangeAdmission.ChangedBoard;
        if (HasActiveStoryJobs(chat)) return StoryboardChangeAdmission.Busy;
        if (resume is not null && pin is not null && digest is not null
            && MatchesStoryRenderResume(chat, board, pin, digest, resume))
            return StoryboardChangeAdmission.HasResume;
        return StoryboardChangeAdmission.Allowed;
    }

    internal static (StoryboardChangeAdmission Admission, PromptEdit? Edit) PrepareScenePromptUndo(
        Conversation chat, Storyboard board, ChatAttachment? pin, string? digest, StoryRenderResumeTicket? resume)
    {
        var admission = AdmitIdleStoryboardChange(chat, board, pin, digest, resume);
        if (admission != StoryboardChangeAdmission.Allowed) return (admission, null);
        if (chat.IsIncognito || ReadStoryboard(chat) is not { } current || current.ScopeId != board.ScopeId
            || current.ReopenedById != board.ReopenedById || current.Title != board.Title
            || !current.Scenes.SequenceEqual(board.Scenes) || current.UndoPromptEdit != board.UndoPromptEdit
            || !IsDigest(digest) || !string.Equals(LastPin(chat)?.CharacterReferenceDigest, digest, StringComparison.OrdinalIgnoreCase))
            return (StoryboardChangeAdmission.ChangedBoard, null);
        return (StoryboardChangeAdmission.Allowed, current.UndoPromptEdit);
    }

    internal enum StoryPromptField { Title, Still, Motion }
    internal sealed record StoryPromptDifference(StoryPromptField Field, string Before, string After);
    internal sealed record StoryPromptComparison(int Number, string Title, IReadOnlyList<StoryPromptDifference> Changes);

    internal sealed record StoryScenePairComparison(int First, int Second, string FirstTitle, string SecondTitle,
        IReadOnlyList<StoryPromptDifference> Changes);

    internal static StoryScenePairComparison? CompareSavedScenePair(Conversation owner, Conversation persisted,
        Storyboard board, int first, int second)
    {
        if (owner.IsIncognito || persisted.IsIncognito || owner.Id != persisted.Id || first == second
            || !ComicStoryboardBridge.MatchesBoard(board, ReadStoryboard(owner))
            || !ComicStoryboardBridge.MatchesBoard(board, ReadStoryboard(persisted))
            || NumberedScene(board, first) is not { } a || NumberedScene(board, second) is not { } b) return null;
        return DescribeScenePair(first, second, a, b);
    }

    internal static StoryScenePairComparison DescribeScenePair(int first, int second, Scene a, Scene b)
    {
        var changes = new List<StoryPromptDifference>(3);
        AddDifference(StoryPromptField.Title, a.Title, b.Title);
        AddDifference(StoryPromptField.Still, a.Still, b.Still);
        AddDifference(StoryPromptField.Motion, a.Motion, b.Motion);
        return new(first, second, a.Title, b.Title, changes);

        void AddDifference(StoryPromptField field, string left, string right)
        {
            if (!string.Equals(left, right, StringComparison.Ordinal)) changes.Add(new(field, left, right));
        }
    }


    // Reuse only the supported undoable projection. Older track and prompt events
    // are not independently replayed and are not an authority for a new comparison.
    internal static StoryPromptComparison? CompareCurrentStoryPromptEdit(Conversation chat, Storyboard board)
    {
        if (chat.IsIncognito || !LocalStoryboardRenderArchive.IsCanonicalId(board.ScopeId)
            || ReadStoryboard(chat) is not { UndoPromptEdit: { } edit } current
            || current.ScopeId != board.ScopeId || current.ReopenedById != board.ReopenedById || current.Title != board.Title
            || !current.Scenes.SequenceEqual(board.Scenes) || edit != board.UndoPromptEdit
            || edit.Index < 0 || edit.Index >= current.Scenes.Count || edit.Edited != current.Scenes[edit.Index]
            || edit.Previous.Id != edit.Edited.Id || edit.Previous.RevisionId == edit.Edited.RevisionId)
            return null;

        return DescribeStoryPromptEdit(edit);
    }

    internal static StoryPromptComparison? DescribeStoryPromptEdit(PromptEdit edit)
    {
        var changes = new List<StoryPromptDifference>(3);
        void Add(StoryPromptField field, string before, string after)
        {
            if (!string.Equals(before, after, StringComparison.Ordinal)) changes.Add(new(field, before, after));
        }
        Add(StoryPromptField.Title, edit.Previous.Title, edit.Edited.Title);
        Add(StoryPromptField.Still, edit.Previous.Still, edit.Edited.Still);
        Add(StoryPromptField.Motion, edit.Previous.Motion, edit.Edited.Motion);
        return changes.Count == 0 ? null : new(edit.Index + 1, edit.Edited.Title, changes.AsReadOnly());
    }

    internal static StoryCommand? BindNamedStoryboardTitleEdit(Storyboard board, StoryCommand command, int number)
    {
        if (command.Operation != NamedSceneTitleEdit || command.TargetTitle is not { } title
            || NamedSceneOrdinals(board, title) is not [int exact] || number != exact
            || !IsSceneTitle(command.Text) || command.Text.Contains('|')) return null;
        return command with { Operation = "rename-scene", Number = number };
    }

    internal static StoryCommand? BindNamedStoryboardStillEdit(Storyboard board, StoryCommand command, int number)
    {
        if (command.Operation != NamedSceneStillEdit || command.TargetTitle is not { } title
            || NamedSceneOrdinals(board, title) is not [int exact] || number != exact
            || NumberedScene(board, number) is not { } current || !IsScenePrompt(command.Text)
            || command.Text.Contains('|')) return null;
        string fields = string.Join('|', current.Title, command.Text, current.Motion);
        return ParseScene("pending", fields) is { } parsed && parsed.Title == current.Title
            && parsed.Still == command.Text && parsed.Motion == current.Motion
            ? command with { Operation = "edit", Number = number, Text = fields } : null;
    }

    internal static StoryCommand? BindNamedStoryboardMotionEdit(Storyboard board, StoryCommand command, int number)
    {
        if (command.Operation != NamedSceneMotionEdit || command.TargetTitle is not { } title
            || NamedSceneOrdinals(board, title) is not [int exact] || number != exact
            || NumberedScene(board, number) is not { } current || !IsScenePrompt(command.Text)
            || command.Text.Contains('|')) return null;
        string fields = string.Join('|', current.Title, current.Still, command.Text);
        return ParseScene("pending", fields) is { } parsed && parsed.Title == current.Title
            && parsed.Still == current.Still && parsed.Motion == command.Text
            ? command with { Operation = "edit", Number = number, Text = fields } : null;
    }

    internal static (int Number, string Title)[]? FindSavedStoryboardSceneTitles(
        Conversation owner, Conversation persisted, Storyboard board, string fragment)
    {
        if (!MatchesNamedSceneEditCheckpoint(owner, persisted, board)
            || FindSceneTitleOrdinals(board, fragment) is not { } ordinals) return null;
        return ordinals.Select(number => (number, board.Scenes[number - 1].Title)).ToArray();
    }

    internal static bool MatchesNamedSceneEditCheckpoint(Conversation owner, Conversation? saved, Storyboard reviewed) =>
        MatchesNamedSceneEditBoard(ReadStoryboard(owner), reviewed) && MatchesNamedSceneEditPredecessor(owner, saved, reviewed);

    internal static bool MatchesNamedSceneEditPredecessor(Conversation owner, Conversation? saved, Storyboard reviewed)
    {
        if (owner.IsIncognito || saved is null || saved.IsIncognito || saved.Id != owner.Id
            || !LocalStoryboardRenderArchive.IsCanonicalId(reviewed.ScopeId)
            || CurrentComicPin(owner) is not { } currentPin || CurrentComicPin(saved) is not { } savedPin
            || !LocalStoryboardRenderArchive.IsCanonicalId(currentPin.MessageId) || currentPin.MessageId != savedPin.MessageId
            || currentPin.CharacterReferenceIndex != savedPin.CharacterReferenceIndex
            || !IsDigest(currentPin.CharacterReferenceDigest) || currentPin.CharacterReferenceDigest != savedPin.CharacterReferenceDigest)
            return false;
        return MatchesNamedSceneEditBoard(ReadStoryboard(saved), reviewed);
    }

    private static bool MatchesNamedSceneEditBoard(Storyboard? board, Storyboard reviewed) =>
        board is not null && board.ScopeId == reviewed.ScopeId
        && board.ReopenedById == reviewed.ReopenedById && board.Title == reviewed.Title
        && board.Scenes.SequenceEqual(reviewed.Scenes) && board.UndoPromptEdit == reviewed.UndoPromptEdit;

    internal enum SceneDuplicateAdmission { Allowed, ChangedBoard, Busy, HasResume, MissingScene, FullBoard }

    internal static (SceneDuplicateAdmission Admission, Scene? Anchor) PrepareSceneInsertion(Conversation chat,
        Storyboard board, int position, string fields, ChatAttachment? pin, string? digest, StoryRenderResumeTicket? resume)
    {
        var admission = AdmitSceneCopyOrTitleChange(chat, board, position, pin, digest, resume);
        if (admission != SceneDuplicateAdmission.Allowed) return (admission, null);
        if (board.Scenes.Count >= MaximumScenes) return (SceneDuplicateAdmission.FullBoard, null);
        Scene anchor = board.Scenes[position - 1];
        if (!LocalStoryboardRenderArchive.IsCanonicalId(anchor.Id) || !LocalStoryboardRenderArchive.IsCanonicalId(anchor.RevisionId)
            || !IsDigest(digest) || !string.Equals(LastPin(chat)?.CharacterReferenceDigest, digest, StringComparison.OrdinalIgnoreCase)
            || ParseScene("pending", fields) is null) return (SceneDuplicateAdmission.ChangedBoard, null);
        return (SceneDuplicateAdmission.Allowed, anchor);
    }

    internal static (SceneDuplicateAdmission Admission, string? Fields) PrepareSceneDuplicate(Conversation chat,
        Storyboard board, int number, ChatAttachment? pin, string? digest, StoryRenderResumeTicket? resume)
    {
        var admission = AdmitSceneCopyOrTitleChange(chat, board, number, pin, digest, resume);
        if (admission != SceneDuplicateAdmission.Allowed) return (admission, null);
        if (board.Scenes.Count >= MaximumScenes) return (SceneDuplicateAdmission.FullBoard, null);
        Scene source = board.Scenes[number - 1];
        string fields = string.Join('|', source.Title, source.Still, source.Motion);
        Scene? roundTrip = ParseScene("pending", fields);
        return roundTrip is not null && roundTrip.Title == source.Title && roundTrip.Still == source.Still && roundTrip.Motion == source.Motion
            ? (SceneDuplicateAdmission.Allowed, fields) : (SceneDuplicateAdmission.ChangedBoard, null);
    }

    internal static (SceneDuplicateAdmission Admission, string? Fields) PrepareMotionCopy(Conversation chat,
        Storyboard board, StoryCommand command, ChatAttachment? pin, string? digest, StoryRenderResumeTicket? resume)
    {
        return PrepareScenePromptCopy(chat, board, command, "motion-copy", pin, digest, resume);
    }

    internal static (SceneDuplicateAdmission Admission, string? Fields) PrepareStillCopy(Conversation chat,
        Storyboard board, StoryCommand command, ChatAttachment? pin, string? digest, StoryRenderResumeTicket? resume) =>
        PrepareScenePromptCopy(chat, board, command, "still-copy", pin, digest, resume);

    internal static (SceneDuplicateAdmission Admission, string? Fields) PrepareSceneDirectionCopy(Conversation chat,
        Storyboard board, StoryCommand command, ChatAttachment? pin, string? digest, StoryRenderResumeTicket? resume) =>
        PrepareScenePromptCopy(chat, board, command, "direction-copy", pin, digest, resume);

    private static (SceneDuplicateAdmission Admission, string? Fields) PrepareScenePromptCopy(Conversation chat,
        Storyboard board, StoryCommand command, string operation, ChatAttachment? pin, string? digest, StoryRenderResumeTicket? resume)
    {
        if (command.Operation != operation || command.Text.Length != 0 || command.Number == command.Destination
            || chat.IsIncognito || pin is null || !IsDigest(digest)
            || !string.Equals(LastPin(chat)?.CharacterReferenceDigest, digest, StringComparison.OrdinalIgnoreCase))
            return (SceneDuplicateAdmission.ChangedBoard, null);
        var admission = AdmitSceneCopyOrTitleChange(chat, board, command.Number, pin, digest, resume);
        if (admission != SceneDuplicateAdmission.Allowed) return (admission, null);
        if (NumberedScene(board, command.Destination) is not { } target)
            return (SceneDuplicateAdmission.MissingScene, null);
        Scene source = board.Scenes[command.Number - 1];
        if (source.Id == target.Id || !LocalStoryboardRenderArchive.IsCanonicalId(source.Id)
            || !LocalStoryboardRenderArchive.IsCanonicalId(source.RevisionId)
            || !LocalStoryboardRenderArchive.IsCanonicalId(target.Id)
            || !LocalStoryboardRenderArchive.IsCanonicalId(target.RevisionId))
            return (SceneDuplicateAdmission.ChangedBoard, null);
        if (operation == "direction-copy")
        {
            if (source.Still == target.Still && source.Motion == target.Motion)
                return (SceneDuplicateAdmission.Allowed, null);
            string fields = $"{target.Title} | {source.Still} | {source.Motion}";
            return ParseScene(target.Id, fields) is { } exact && exact.Title == target.Title
                && exact.Still == source.Still && exact.Motion == source.Motion
                ? (SceneDuplicateAdmission.Allowed, fields) : (SceneDuplicateAdmission.ChangedBoard, null);
        }
        bool motion = operation == "motion-copy";
        return PrepareScenePromptChange(chat, board, new StoryCommand(motion ? "edit-motion" : "edit-still",
            motion ? source.Motion : source.Still, command.Destination),
            pin, digest, resume);
    }

    internal static (SceneDuplicateAdmission Admission, string? Fields) PrepareScenePromptChange(Conversation chat,
        Storyboard board, StoryCommand command, ChatAttachment? pin, string? digest, StoryRenderResumeTicket? resume)
    {
        var admission = AdmitSceneCopyOrTitleChange(chat, board, command.Number, pin, digest, resume);
        if (admission != SceneDuplicateAdmission.Allowed) return (admission, null);
        if ((command.Operation is not ("edit-still" or "edit-motion")) || !IsScenePrompt(command.Text))
            return (SceneDuplicateAdmission.ChangedBoard, null);

        Scene scene = board.Scenes[command.Number - 1];
        string still = command.Operation == "edit-still" ? command.Text : scene.Still;
        string motion = command.Operation == "edit-motion" ? command.Text : scene.Motion;
        // A no-op preserves the exact current revision, clips and pending undo.
        if (still == scene.Still && motion == scene.Motion) return (SceneDuplicateAdmission.Allowed, null);
        string fields = $"{scene.Title} | {still} | {motion}";
        return ParseScene(scene.Id, fields) != null
            ? (SceneDuplicateAdmission.Allowed, fields) : (SceneDuplicateAdmission.ChangedBoard, null);
    }

    internal static (SceneDuplicateAdmission Admission, Scene? Proposed) PrepareWholeSceneEdit(Conversation chat,
        Storyboard board, StoryCommand command, ChatAttachment? pin, string? digest, StoryRenderResumeTicket? resume)
    {
        if (chat.IsIncognito || command.Operation != "edit" || pin is null || !IsDigest(digest)
            || !string.Equals(LastPin(chat)?.CharacterReferenceDigest, digest, StringComparison.OrdinalIgnoreCase))
            return (SceneDuplicateAdmission.ChangedBoard, null);
        var admission = AdmitSceneCopyOrTitleChange(chat, board, command.Number, pin, digest, resume);
        if (admission != SceneDuplicateAdmission.Allowed) return (admission, null);
        Scene current = board.Scenes[command.Number - 1];
        Scene? proposed = ParseScene(current.Id, command.Text);
        if (proposed is null) return (SceneDuplicateAdmission.ChangedBoard, null);
        return (SceneDuplicateAdmission.Allowed, proposed);
    }

    internal static (SceneDuplicateAdmission Admission, string? Fields) PrepareSceneTitleChange(Conversation chat,
        Storyboard board, int number, string title, ChatAttachment? pin, string? digest, StoryRenderResumeTicket? resume)
    {
        var admission = AdmitSceneCopyOrTitleChange(chat, board, number, pin, digest, resume);
        if (admission != SceneDuplicateAdmission.Allowed) return (admission, null);
        if (!IsSceneTitle(title)) return (SceneDuplicateAdmission.ChangedBoard, null);
        Scene source = board.Scenes[number - 1];
        string fields = string.Join('|', title, source.Still, source.Motion);
        return (SceneDuplicateAdmission.Allowed, fields);
    }

    private static SceneDuplicateAdmission AdmitSceneCopyOrTitleChange(Conversation chat,
        Storyboard board, int number, ChatAttachment? pin, string? digest, StoryRenderResumeTicket? resume)
    {
        var admission = AdmitIdleStoryboardChange(chat, board, pin, digest, resume);
        if (admission != StoryboardChangeAdmission.Allowed)
            return admission switch
            {
                StoryboardChangeAdmission.Busy => SceneDuplicateAdmission.Busy,
                StoryboardChangeAdmission.HasResume => SceneDuplicateAdmission.HasResume,
                _ => SceneDuplicateAdmission.ChangedBoard
            };

        // Render identity intentionally ignores titles. These commands also require the
        // exact visible board before choosing a numbered scene or preserving its prompts.
        Storyboard? current = ReadStoryboard(chat);
        if (current is null || current.ScopeId != board.ScopeId || current.ReopenedById != board.ReopenedById || current.Title != board.Title
            || !current.Scenes.SequenceEqual(board.Scenes))
            return SceneDuplicateAdmission.ChangedBoard;
        return number >= 1 && number <= current.Scenes.Count
            ? SceneDuplicateAdmission.Allowed : SceneDuplicateAdmission.MissingScene;
    }

    // The existing command stays a small batch. Only the exact whole-board command
    // can spend up to the board's bounded scene count in this interactive run.
    internal static int StoryRenderSceneBudget(string operation, int sceneCount) => Math.Clamp(sceneCount, 0,
        operation switch { "render" => MaximumNewScenesPerRender, RenderWholeBoard => MaximumScenes, RenderNextScene => 1, _ => 0 });

    internal enum SceneRenderStage { Image, Video, Verify, Busy, Ambiguous }

    private static string? StoryRenderScopeFingerprint(Conversation chat, Storyboard board, ChatAttachment pin, string digest)
    {
        if (chat.IsIncognito || !LocalStoryboardRenderArchive.IsCanonicalId(chat.Id)
            || !LocalStoryboardRenderArchive.IsCanonicalId(pin.Id) || !IsDigest(digest)
            || !MatchesRenderStoryboard(chat, board) || board.Scenes.Count is < 1 or > MaximumScenes
            || board.Scenes.Any(scene => !LocalStoryboardRenderArchive.IsCanonicalId(scene.Id)
                || !LocalStoryboardRenderArchive.IsCanonicalId(scene.RevisionId)))
            return null;
        // The script does not retain titles, prompts, device paths or source
        // bytes. This digest binds the exact pinned reference and ordered prompts.
        var payload = new
        {
            Version = 1, Chat = chat.Id, board.ScopeId, Pin = pin.Id, PinSha256 = digest,
            Scenes = board.Scenes.Select(scene => new { scene.Id, scene.RevisionId, scene.Still, scene.Motion }).ToArray()
        };
        byte[] bytes;
        if (board.ReopenedById is { } activation)
        {
            if (!LocalStoryboardRenderArchive.IsCanonicalId(activation)) return null;
            // Keep scene/media identities, but require a new explicit render
            // selection for this later activation of the same storyboard.
            bytes = JsonSerializer.SerializeToUtf8Bytes(new { Version = 3, Board = payload, Activation = activation,
                StillLineage = board.Scenes.Select(scene => new { scene.StillLineage, scene.StillAnchor }).ToArray() });
        }
        else
            bytes = board.Scenes.Any(scene => scene.StillLineage is not null)
                ? JsonSerializer.SerializeToUtf8Bytes(new { Version = 2, Board = payload,
                    StillLineage = board.Scenes.Select(scene => new { scene.StillLineage, scene.StillAnchor }).ToArray() })
                : JsonSerializer.SerializeToUtf8Bytes(payload);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    internal static StoryRenderResumeTicket? SelectStoryRenderResume(Conversation chat, Storyboard board,
        ChatAttachment pin, string digest, int limit, bool nextOnly, long imageLimit)
    {
        string? scope = StoryRenderScopeFingerprint(chat, board, pin, digest);
        if (scope is null || limit is < 1 or > MaximumScenes || (nextOnly && limit != 1)) return null;
        var allowed = new List<string>(limit);
        foreach (var scene in board.Scenes)
        {
            var stage = NextSceneRenderStage(chat, board, scene, imageLimit);
            if (stage is SceneRenderStage.Busy or SceneRenderStage.Ambiguous) break;
            if (stage == SceneRenderStage.Verify) continue;
            allowed.Add(scene.RevisionId);
            if (allowed.Count == limit) break;
        }
        var ticket = new StoryRenderResumeTicket(Guid.NewGuid().ToString("N"), scope, allowed.ToArray(), nextOnly);
        return LocalStoryboardRenderArchive.IsValid(ticket) ? ticket : null;
    }

    // Domain-separate a focused receipt from legacy render-next receipts.
    // Older builds cannot interpret a focused ticket as a whole-board action.
    private static string? FocusedStoryRenderFingerprint(Conversation chat, string boardDigest, string revision)
    {
        if (CurrentComicPin(chat) is not { MessageId: { } eventId } pin
            || !LocalStoryboardRenderArchive.IsCanonicalId(eventId)) return null;
        string subject = FormattableString.Invariant($"focused-story-render-v1:{boardDigest}:{revision}:{eventId}:{pin.CharacterReferenceIndex}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(subject)));
    }

    internal static StoryRenderResumeTicket? SelectFocusedStoryRenderResume(Conversation chat, Storyboard board,
        ChatAttachment pin, string digest, string revision, long imageLimit)
    {
        string? scope = StoryRenderScopeFingerprint(chat, board, pin, digest);
        var targets = StoryRenderTargets(board, revision);
        if (scope is null || targets.Length != 1 || FocusedStoryRenderFingerprint(chat, scope, revision) is not { } focusedScope
            || NextSceneRenderStage(chat, board, targets[0].Scene, imageLimit) is not (SceneRenderStage.Image or SceneRenderStage.Video))
            return null;
        var ticket = new StoryRenderResumeTicket(Guid.NewGuid().ToString("N"),
            focusedScope, [revision], NextOnly: true);
        return LocalStoryboardRenderArchive.IsValid(ticket) ? ticket : null;
    }

    private static bool MatchesFocusedStoryRenderRevision(Conversation chat, Storyboard board, string scope,
        StoryRenderResumeTicket ticket, string revision) =>
        ticket.BoardSha256 == FocusedStoryRenderFingerprint(chat, scope, revision)
        && StoryRenderTargets(board, revision).Length == 1;

    internal static (Scene Scene, int Number)[] StoryRenderTargets(Storyboard board, string? focusedRevision)
    {
        var targets = board.Scenes.Select((scene, index) => (Scene: scene, Number: index + 1));
        if (focusedRevision is null) return targets.ToArray();
        if (!LocalStoryboardRenderArchive.IsCanonicalId(focusedRevision)) return [];
        var exact = targets.Where(item => item.Scene.RevisionId == focusedRevision).Take(2).ToArray();
        return exact.Length == 1 ? exact : [];
    }

    internal static bool MatchesStoryRenderResume(Conversation chat, Storyboard board, ChatAttachment pin,
        string digest, StoryRenderResumeTicket ticket) =>
        TryGetStoryRenderResumeFocus(chat, board, pin, digest, ticket, out _);

    internal static bool TryGetStoryRenderResumeFocus(Conversation chat, Storyboard board, ChatAttachment pin,
        string digest, StoryRenderResumeTicket ticket, out string? focusedRevision)
    {
        focusedRevision = null;
        if (!LocalStoryboardRenderArchive.IsValid(ticket)
            || StoryRenderScopeFingerprint(chat, board, pin, digest) is not { } scope)
            return false;
        if (!string.Equals(ticket.BoardSha256, scope, StringComparison.Ordinal))
        {
            if (!ticket.NextOnly || ticket.AllowedRevisions is not [string revision]
                || !MatchesFocusedStoryRenderRevision(chat, board, scope, ticket, revision)) return false;
            focusedRevision = revision;
            return true;
        }
        int next = 0;
        foreach (var scene in board.Scenes)
            if (scene.RevisionId == ticket.AllowedRevisions[next] && ++next == ticket.AllowedRevisions.Length)
                return true;
        return false;
    }

    internal static bool MatchesRenderStoryboard(Conversation chat, Storyboard before)
    {
        Storyboard? current = ReadStoryboard(chat);
        if (current == null || !Guid.TryParseExact(before.ScopeId, "N", out _)
            || current.ScopeId != before.ScopeId || current.ReopenedById != before.ReopenedById
            || current.Scenes.Count != before.Scenes.Count)
            return false;
        for (int i = 0; i < before.Scenes.Count; i++)
            if (current.Scenes[i].Id != before.Scenes[i].Id || current.Scenes[i].RevisionId != before.Scenes[i].RevisionId
                || !string.Equals(current.Scenes[i].Still, before.Scenes[i].Still, StringComparison.Ordinal)
                || !string.Equals(current.Scenes[i].Motion, before.Scenes[i].Motion, StringComparison.Ordinal)
                || current.Scenes[i].StillLineage != before.Scenes[i].StillLineage
                || current.Scenes[i].StillAnchor != before.Scenes[i].StillAnchor)
                return false;
        return true;
    }

    internal static bool HasActiveStoryJobs(Conversation chat) =>
        System.Linq.Enumerable.Any(chat.Messages, message => IsOwnedBy(chat, message)
            && message.Role == "assistant" && message.CharacterStorySceneId != null
            && (message.CharacterReferenceAction is Render or VideoRender)
            && (message.IsStreaming || message.MediaJobState == ChatMediaJobReconciler.Running));

    internal static SceneRenderStage NextSceneRenderStage(Conversation chat, Storyboard board, Scene scene, long imageLimit)
    {
        if (!MatchesRenderStoryboard(chat, board) || !board.Scenes.Contains(scene))
            return SceneRenderStage.Ambiguous;
        if (HasActiveStoryJobs(chat)) return SceneRenderStage.Busy;
        // A request alone, cancelled or locally failed can still have reached Core.
        // Never start a replacement automatically unless there was no prior attempt.
        var (still, digest, observed) = ResolveLiveStoryboardStill(chat, board, scene, imageLimit);
        if (still == null)
            return observed || chat.Messages.Any(row => IsOwnedBy(chat, row)
                && row.CharacterStorySceneId == scene.RevisionId && row.CharacterReferenceAction is Video or VideoRender)
                ? SceneRenderStage.Ambiguous : SceneRenderStage.Image;
        ChatMessage? currentClip = ResolveLiveStoryboardClip(chat, board, scene, still, digest, out bool priorVideo);
        if (currentClip is { MediaJobState: ChatMediaJobReconciler.Completed, IsError: false, IsStreaming: false }
            && ExactVideoAttachment(currentClip) is not null)
            return SceneRenderStage.Verify; // Verify preserved exact bytes and Core receipt, never submit a new clip.
        return priorVideo ? SceneRenderStage.Ambiguous : SceneRenderStage.Video;
    }

    internal sealed record SceneChecklistItem(int Number, string Title, SceneRenderStage Next);

    // Saved history only: a clip recorded in history still needs its exact file
    // and Core receipt checked before any export.
    internal static IReadOnlyList<SceneChecklistItem>? ReadStoryboardChecklist(Conversation chat, Storyboard board, long imageLimit)
    {
        if (!MatchesRenderStoryboard(chat, board) || board.Scenes.Count > MaximumScenes) return null;
        return board.Scenes.Select((scene, index) =>
            new SceneChecklistItem(index + 1, scene.Title, NextSceneRenderStage(chat, board, scene, imageLimit))).ToArray();
    }

    internal sealed record FocusedStoryboardProgress(int Number, SceneRenderStage Next);

    internal sealed record StoryboardProgress(int SceneCount, bool Busy, bool HasSavedSelection, IReadOnlyList<int> NeedsStill,
        IReadOnlyList<int> NeedsClip, IReadOnlyList<int> VerifyClip, IReadOnlyList<int> ReviewAttempt,
        FocusedStoryboardProgress? FocusedResume = null);

    internal static bool SameSavedStoryRenderSelection(StoryRenderResumeTicket reviewed, StoryRenderResumeTicket? observed) =>
        LocalStoryboardRenderArchive.IsValid(reviewed) && LocalStoryboardRenderArchive.IsValid(observed)
        && observed!.AttemptId == reviewed.AttemptId && observed.BoardSha256 == reviewed.BoardSha256
        && observed.NextOnly == reviewed.NextOnly && observed.AllowedRevisions.SequenceEqual(reviewed.AllowedRevisions, StringComparer.Ordinal);

    internal static bool CanDiscardFocusedStoryRender(Conversation owner, Conversation? durable, Storyboard board,
        int number, long limit, StoryRenderResumeTicket ticket)
    {
        if (durable is null || !MatchesNamedSceneEditCheckpoint(owner, durable, board)
            || HasActiveStoryJobs(owner) || HasActiveStoryJobs(durable)
            || NumberedScene(board, number) is not { } scene) return false;
        return Matches(owner) && Matches(durable);

        bool Matches(Conversation chat)
        {
            var (pin, digest) = ChooseEditSource(chat, null, limit);
            return pin is not null && digest is not null
                && TryGetStoryRenderResumeFocus(chat, board, pin, digest, ticket, out string? revision)
                && revision is not null && revision == scene.RevisionId;
        }
    }

    // This is a read-only summary, not authority to generate or export. Report only
    // stages present in the exact saved board and still observed in the live chat.
    internal static StoryboardProgress? ReadSavedStoryboardProgress(
        Conversation owner, Conversation persisted, Storyboard board, long imageLimit, StoryRenderResumeTicket? resume = null)
    {
        if (owner.IsIncognito || persisted.IsIncognito || owner.Id != persisted.Id
            || LastPin(owner) is not { MessageId: { } pinId } pin
            || LastPin(persisted) is not { } savedPin
            || !LocalStoryboardRenderArchive.IsCanonicalId(pinId)
            || savedPin.MessageId != pinId || savedPin.CharacterReferenceDigest != pin.CharacterReferenceDigest
            || ReadStoryboard(owner) is not { } current || ReadStoryboard(persisted) is not { } saved
            || !SameVisibleBoard(current) || !SameVisibleBoard(saved)) return null;

        if (HasActiveStoryJobs(owner) || HasActiveStoryJobs(persisted))
            return new(board.Scenes.Count, true, false, [], [], [], []);

        if (ReadStoryboardChecklist(persisted, saved, imageLimit) is not { } items
            || ReadStoryboardChecklist(owner, current, imageLimit) is not { } live
            || !items.SequenceEqual(live)) return null;

        bool hasSavedSelection = false;
        FocusedStoryboardProgress? focused = null;
        if (resume is not null)
        {
            var (reference, digest) = ChooseEditSource(owner, null, imageLimit);
            var (savedReference, savedDigest) = ChooseEditSource(persisted, null, imageLimit);
            if (reference is not null && savedReference is not null && digest is not null && savedDigest is not null
                && TryGetStoryRenderResumeFocus(owner, current, reference, digest, resume, out var activeFocus)
                && TryGetStoryRenderResumeFocus(persisted, saved, savedReference, savedDigest, resume, out var durableFocus)
                && activeFocus == durableFocus)
            {
                hasSavedSelection = true;
                if (activeFocus is not null && StoryRenderTargets(current, activeFocus) is [var exact])
                    focused = new(exact.Number, items[exact.Number - 1].Next);
            }
        }
        return new(items.Count, false, hasSavedSelection, Ordinals(SceneRenderStage.Image), Ordinals(SceneRenderStage.Video),
            Ordinals(SceneRenderStage.Verify), Ordinals(SceneRenderStage.Ambiguous), focused);

        bool SameVisibleBoard(Storyboard candidate) => candidate.ScopeId == board.ScopeId
            && candidate.ReopenedById == board.ReopenedById && candidate.Title == board.Title
            && candidate.Scenes.SequenceEqual(board.Scenes);
        IReadOnlyList<int> Ordinals(SceneRenderStage stage) =>
            items.Where(item => item.Next == stage).Select(item => item.Number).ToArray();
    }

    internal enum RecordedSceneMedia { Missing, Recorded, Unconfirmed, Running, Failed, Cancelled }

    // Text review is a saved-history projection, not a local file or Core receipt check.
    // The render, retry and verification paths do not use this projection.
    internal static (RecordedSceneMedia Still, RecordedSceneMedia Clip) ReviewStoryboardSceneMedia(
        Conversation chat, Storyboard board, Scene scene, long imageLimit)
    {
        if (board.ScopeId is not { } scope || ReadStoryboard(chat) is not { } active
            || active.ScopeId != scope || active.ReopenedById != board.ReopenedById
            || !active.Scenes.Contains(scene))
            return (RecordedSceneMedia.Unconfirmed, RecordedSceneMedia.Unconfirmed);

        bool SameScene(ChatMessage message) => IsOwnedBy(chat, message)
            && message.CharacterStoryScopeId == scope && message.CharacterStorySceneId == scene.RevisionId;

        var latestStill = chat.Messages.LastOrDefault(message => SameScene(message)
            && message.CharacterReferenceAction is Edit or Render);
        var (still, digest, stillAttempted) = scene.StillLineage is not null
            ? ResolveStoryboardStill(chat, board, scene, imageLimit)
            : latestStill is null && HasStillAdoptionNotice(chat, scene)
                ? ResolveAdoptedStoryboardStill(chat, board, scene, imageLimit) : ScopedReviewStill();
        RecordedSceneMedia stillStatus = still is not null ? RecordedSceneMedia.Recorded
            : stillAttempted ? RecordedSceneMedia.Unconfirmed : RecordedSceneMedia.Missing;

        var latestClip = chat.Messages.LastOrDefault(message => SameScene(message)
            && message.CharacterReferenceAction is Video or VideoRender);
        if (latestClip is null) return (stillStatus, RecordedSceneMedia.Missing);
        var clip = FindSceneClip(chat, scene.RevisionId, still, digest, scope);
        var clipStatus = !ReferenceEquals(clip, latestClip) ? RecordedSceneMedia.Unconfirmed
            : latestClip.MediaJobState switch
            {
                ChatMediaJobReconciler.Completed when !latestClip.IsError && !latestClip.IsStreaming
                    && ExactVideoAttachment(latestClip) != null => RecordedSceneMedia.Recorded,
                ChatMediaJobReconciler.Running => RecordedSceneMedia.Running,
                ChatMediaJobReconciler.Failed => RecordedSceneMedia.Failed,
                ChatMediaJobReconciler.Cancelled => RecordedSceneMedia.Cancelled,
                _ => RecordedSceneMedia.Unconfirmed
            };
        return (stillStatus, clipStatus);

        StillSelection ScopedReviewStill()
        {
            var (candidate, proof) = ChooseVideoStill(chat, imageLimit, scene.RevisionId, scope, out var matchedRender);
            // An unmatched later event must not make an older pair look current.
            bool latestOwnsCandidate = matchedRender is not null && ReferenceEquals(latestStill, matchedRender);
            return new(latestOwnsCandidate ? candidate : null, latestOwnsCandidate ? proof : null, latestStill != null);
        }
    }

    internal static (ChatAttachment? Still, string? Digest) ReadScopedStoryboardStillForPreview(
        Conversation chat, Storyboard board, Scene scene, long imageLimit)
    {
        if (chat.IsIncognito || !LocalStoryboardRenderArchive.IsCanonicalId(board.ScopeId)
            || !board.Scenes.Contains(scene)) return default;
        if (scene.StillLineage is not null)
        {
            var selection = ResolveStoryboardStill(chat, board, scene, imageLimit);
            return (selection.Still, selection.Digest);
        }

        var latest = chat.Messages.LastOrDefault(message => IsOwnedBy(chat, message)
            && message.CharacterStoryScopeId == board.ScopeId && message.CharacterStorySceneId == scene.RevisionId
            && message.CharacterReferenceAction is Edit or Render);
        var result = ChooseVideoStill(chat, imageLimit, scene.RevisionId, board.ScopeId, out var render);
        return render is not null && ReferenceEquals(latest, render) ? result : default;
    }

    internal static string? SceneClipState(Conversation chat, string id, ChatAttachment? currentStill, string? currentDigest,
        string? scopeId = null)
    {
        ChatMessage? render = FindSceneClip(chat, id, currentStill, currentDigest, scopeId);
        if (render?.MediaJobState != ChatMediaJobReconciler.Completed) return render?.MediaJobState;
        return ExactVideoAttachment(render) != null ? render.MediaJobState : null;
    }

    private static ChatMessage? FindSceneClip(Conversation chat, string id, ChatAttachment? currentStill, string? currentDigest,
        string? scopeId = null)
    {
        if (currentStill == null || !IsDigest(currentDigest)) return null;
        for (int i = chat.Messages.Count - 1; i > 0; i--)
        {
            ChatMessage render = chat.Messages[i];
            ChatMessage request = chat.Messages[i - 1];
            if (render.Role == "assistant" && IsOwnedBy(chat, render) && render.CharacterReferenceAction == VideoRender
                && request.Role == "user" && IsOwnedBy(chat, request) && request.CharacterReferenceAction == Video
                && (scopeId is null || (scopeId == request.CharacterStoryScopeId && scopeId == render.CharacterStoryScopeId))
                && string.Equals(id, render.CharacterStorySceneId, StringComparison.Ordinal)
                && string.Equals(id, request.CharacterStorySceneId, StringComparison.Ordinal))
            {
                if (request.Attachments is not { Count: 1 } || request.Attachments[0].Id != currentStill.Id
                    || (scopeId != null && request.Attachments[0].LocalPath != currentStill.LocalPath)
                    || !string.Equals(request.CharacterReferenceDigest, currentDigest, StringComparison.OrdinalIgnoreCase))
                    return null;
                return render;
            }
        }
        return null;
    }

    private static ChatAttachment? ExactVideoAttachment(ChatMessage render) =>
        render.Attachments is { Count: 1 } && render.Attachments[0] is { } clip && IsVideoOutput(clip.MediaType)
            && !string.IsNullOrEmpty(render.MediaJobId) && clip.MediaJobId == render.MediaJobId ? clip : null;

    internal sealed record SceneClipReceipt(int Order, string SceneId, string RevisionId, string JobId,
        string MediaType, long SizeBytes, string Sha256, string StartImageSha256);
    internal sealed record StoryClipManifest(int SchemaVersion, string Kind, string Assembly, IReadOnlyList<SceneClipReceipt> Clips)
    {
        // Desktop rechecks these local references before admitting and attaching an export.
        // They are not included in the exported verification report or the Core request.
        [System.Text.Json.Serialization.JsonIgnore]
        internal IReadOnlyList<SceneClipInput> LocalSelection { get; init; } = Array.Empty<SceneClipInput>();
    }

    internal sealed record SceneClipInput(SceneClipReceipt Receipt, string Path, string AttachmentId, string RecordedPath);
    internal sealed class StoryClipCheckException(string code, int order) : IOException(code)
    {
        internal string Code { get; } = code;
        internal int Order { get; } = order;
    }

    internal readonly record struct StorySceneRange(int First, int Last)
    {
        internal bool Fits(int sceneCount) => First >= 1 && Last > First && Last <= sceneCount && Last <= MaximumScenes;
    }

    internal sealed class StorySceneOrder
    {
        private StorySceneOrder(int[] ordinals)
        {
            Ordinals = Array.AsReadOnly(ordinals);
            Text = string.Join(", ", ordinals.Select(value => value.ToString(CultureInfo.InvariantCulture)));
        }

        internal IReadOnlyList<int> Ordinals { get; }
        internal string Text { get; }
        internal bool Fits(int count) => Ordinals.All(value => value <= count);

        internal static StorySceneOrder? Read(string text)
        {
            if (!IsBoundedLine(text, 80)) return null;
            string[] fields = text.Split(',');
            if (fields.Length is < 2 or > MaximumScenes) return null;
            var exact = new HashSet<int>();
            var ordered = new int[fields.Length];
            for (int i = 0; i < fields.Length; i++)
            {
                string field = fields[i].Trim(' ');
                if (!TryCanonicalFocusedSceneNumber(field, out int number) || !exact.Add(number)) return null;
                ordered[i] = number;
            }
            return new(ordered);
        }
    }

    private static IReadOnlyList<int>? StoryClipOrdinals(Conversation chat, Storyboard board, StorySceneRange? exportRange,
        StorySceneOrder? exportOrder, string? revisionId = null)
    {
        if (exportOrder is not null)
        {
            if (chat.IsIncognito || chat.ParentConversationId is not null || chat.ParentMessageId is not null
                || !LocalStoryboardRenderArchive.IsCanonicalId(board.ScopeId)
                || exportRange is not null || revisionId is not null || !exportOrder.Fits(board.Scenes.Count))
                return null;
            return exportOrder.Ordinals;
        }
        if (exportRange is { } interval && (revisionId != null || !interval.Fits(board.Scenes.Count))) return null;
        int first = exportRange?.First ?? 1;
        int last = exportRange?.Last ?? board.Scenes.Count;
        return Enumerable.Range(first, last - first + 1).ToArray();
    }

    internal const long MaximumStoryClipBytes = 256L * 1024 * 1024;

    internal static async Task<StoryClipManifest> BuildClipManifestAsync(Conversation chat, long imageLimit,
        string managedVideoRoot, CancellationToken ct, string? revisionId = null, StorySceneRange? exportRange = null,
        bool exactLiveHandoff = false, StorySceneOrder? exportOrder = null, Func<bool>? ownsOrderedRead = null)
    {
        var board = ReadStoryboard(chat);
        if (board == null || board.Scenes.Count == 0) throw new StoryClipCheckException("empty", 0);
        if (StoryClipOrdinals(chat, board, exportRange, exportOrder, revisionId) is not { } ordinals)
            throw new StoryClipCheckException("range", 0);
        void RequireOrderedRead()
        {
            if ((exportOrder is not null || ownsOrderedRead is not null) && (!exactLiveHandoff || ownsOrderedRead?.Invoke() != true
                || !MatchesRenderStoryboard(chat, board))) throw new StoryClipCheckException("selection-changed", 0);
        }
        RequireOrderedRead();
        var inputs = new List<SceneClipInput>();
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var jobs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (int ordinal in ordinals)
        {
            ct.ThrowIfCancellationRequested();
            RequireOrderedRead();
            Scene scene = board.Scenes[ordinal - 1];
            if (revisionId != null && scene.RevisionId != revisionId) continue;
            var (receipt, clip) = ReadRecordedSceneClip(chat, board, imageLimit, scene, ordinal,
                exactLiveHandoff: exactLiveHandoff);
            if (!IsManagedSource(clip, managedVideoRoot, managedVideoRoot))
                throw new StoryClipCheckException("path", ordinal);
            string expectedExtension = receipt.MediaType == "video/mp4" ? ".mp4" : ".webm";
            if (!string.Equals(Path.GetExtension(clip.LocalPath), expectedExtension, StringComparison.OrdinalIgnoreCase))
                throw new StoryClipCheckException("format", ordinal);
            string path = Path.GetFullPath(clip.LocalPath);
            if (!paths.Add(path) || !jobs.Add(receipt.JobId))
                throw new StoryClipCheckException("duplicate", ordinal);
            if (receipt.SizeBytes < 12 || receipt.SizeBytes > MaximumStoryClipBytes - total)
                throw new StoryClipCheckException("size", ordinal);
            total += receipt.SizeBytes;
            inputs.Add(new SceneClipInput(receipt, path, clip.Id, clip.LocalPath));
        }

        if (inputs.Count == 0) throw new StoryClipCheckException("empty", 0);
        foreach (SceneClipInput input in inputs)
        {
            ct.ThrowIfCancellationRequested();
            RequireOrderedRead();
            try
            {
                await VerifyClipAsync(input, managedVideoRoot, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
            {
                if (ex is StoryClipCheckException) throw;
                throw new StoryClipCheckException("unreadable", input.Receipt.Order);
            }
        }
        RequireOrderedRead();
        return new StoryClipManifest(1, "verified-ordered-local-clips", "not-run",
            inputs.ConvertAll(item => item.Receipt).AsReadOnly()) { LocalSelection = inputs.AsReadOnly() };
    }

    private static (SceneClipReceipt Receipt, ChatAttachment Attachment) ReadRecordedSceneClip(
        Conversation chat, Storyboard board, long imageLimit, Scene scene, int order, bool requireScope = false,
        bool exactLiveHandoff = false, bool requireCurrentClipEvent = false, Action<ChatMessage>? observeRender = null)
    {
        var (still, stillDigest, _) = exactLiveHandoff
            ? ResolveLiveStoryboardStill(chat, board, scene, imageLimit) : ResolveStoryboardStill(chat, board, scene, imageLimit);
        ChatMessage? render = exactLiveHandoff
            ? (still is null ? null : ResolveLiveStoryboardClip(chat, board, scene, still, stillDigest, out _))
            : FindSceneClip(chat, scene.RevisionId, still, stillDigest,
                requireScope || scene.StillLineage is not null ? board.ScopeId : null);
        // Current preview may not backtrack over a later unmatched request or reply for
        // this active scope/revision. Historical preview has its own exact cutoff policy.
        if (requireCurrentClipEvent && !ReferenceEquals(render, chat.Messages.LastOrDefault(row => IsOwnedBy(chat, row)
                && row.CharacterStoryScopeId == board.ScopeId && row.CharacterStorySceneId == scene.RevisionId
                && row.CharacterReferenceAction is Video or VideoRender)))
            throw new StoryClipCheckException("missing", order);
        if (render == null || render.IsError || render.IsStreaming || render.MediaJobKind != "video"
            || render.MediaChainVideoPending || render.MediaJobState != ChatMediaJobReconciler.Completed
            || !Guid.TryParseExact(render.MediaJobId, "N", out _) || !IsDigest(render.CharacterReferenceDigest))
            throw new StoryClipCheckException("missing", order);
        ChatAttachment? clip = ExactVideoAttachment(render);
        if (clip == null) throw new StoryClipCheckException("path", order);
        observeRender?.Invoke(render);
        return (new SceneClipReceipt(order, scene.Id, scene.RevisionId, render.MediaJobId!, clip.MediaType.ToLowerInvariant(),
            clip.SizeBytes, render.CharacterReferenceDigest!.ToUpperInvariant(), stillDigest!.ToUpperInvariant()), clip);
    }

    // Recheck the selected records without opening a second time or claiming current-byte proof.
    // The local preflight and Core each independently verify the bytes they actually read.
    internal static bool MatchesStoryExportSelection(Conversation chat, Storyboard before, StoryClipManifest manifest, long imageLimit,
        StorySceneRange? exportRange = null, bool exactLiveHandoff = false, StorySceneOrder? exportOrder = null)
    {
        if (before.Scenes.Count == 0 || !MatchesRenderStoryboard(chat, before)
            || exportOrder is not null && !exactLiveHandoff
            || StoryClipOrdinals(chat, before, exportRange, exportOrder) is not { } ordinals
            || manifest.LocalSelection.Count != ordinals.Count || manifest.Clips.Count != ordinals.Count) return false;
        for (int i = 0; i < ordinals.Count; i++)
        {
            int order = ordinals[i];
            SceneClipInput expected = manifest.LocalSelection[i];
            try
            {
                var (receipt, clip) = ReadRecordedSceneClip(chat, before, imageLimit, before.Scenes[order - 1], order,
                    exactLiveHandoff: exactLiveHandoff);
                if (receipt != expected.Receipt || manifest.Clips[i] != receipt || clip.Id != expected.AttachmentId
                    || !string.Equals(clip.LocalPath, expected.RecordedPath, StringComparison.Ordinal))
                    return false;
            }
            catch (StoryClipCheckException) { return false; }
        }
        return true;
    }

    internal static bool MatchesSingleStoryClipSelection(Conversation chat, Storyboard before, int number,
        StoryClipManifest manifest, long imageLimit)
    {
        if (!LocalStoryboardRenderArchive.IsCanonicalId(before.ScopeId)
            || NumberedScene(before, number) is not { } expectedScene || !MatchesRenderStoryboard(chat, before)
            || manifest.LocalSelection.Count != 1 || manifest.Clips.Count != 1) return false;
        try
        {
            SceneClipInput expected = manifest.LocalSelection[0];
            var (receipt, clip) = ReadRecordedSceneClip(chat, before, imageLimit, expectedScene, number);
            return receipt == expected.Receipt && manifest.Clips[0] == receipt && clip.Id == expected.AttachmentId
                && string.Equals(clip.LocalPath, expected.RecordedPath, StringComparison.Ordinal);
        }
        catch (StoryClipCheckException) { return false; }
    }

    private static readonly Regex PreviewStoryboardClip = new(
        @"^(?:preview storyboard clip (?<number>[0-9]{1,2})|mostra l['’]anteprima della clip (?:dello storyboard (?<number>[0-9]{1,2})|(?<number>[0-9]{1,2}) dello storyboard))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static int? StoryClipPreviewNumber(string text)
    {
        if (text.Length > 90) return null;
        var match = PreviewStoryboardClip.Match(text.Trim().TrimEnd('.', '!').Trim());
        return match.Success && int.TryParse(match.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture,
            out int number) ? number : null;
    }

    private static readonly Regex PreviewPreviousStoryboardClip = new(
        @"^(?:preview previous storyboard clip for scene (?<number>[0-9]{1,2})|mostra l['’]anteprima della clip precedente della scena (?<number>[0-9]{1,2}) dello storyboard)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static int? StoryPreviousClipPreviewNumber(string text)
    {
        if (text.Length > 100) return null;
        var match = PreviewPreviousStoryboardClip.Match(text.Trim().TrimEnd('.', '!').Trim());
        return match.Success && int.TryParse(match.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture,
            out int number) ? number : null;
    }

    // Null means ordinary conversation; empty means an explicit but invalid
    // local preview request, which must not fall through to inference.
    internal static string? StoryClipPreviewTitle(string text)
    {
        text = text.Trim();
        int prefix = PrefixLength(text, "preview the clip for storyboard scene named",
            "mostra l’anteprima della clip della scena intitolata");
        if (prefix == 0) prefix = PrefixLength(text, "preview the clip for storyboard scene named",
            "mostra l'anteprima della clip della scena intitolata");
        if (prefix == 0 || text.Length <= prefix || !char.IsWhiteSpace(text[prefix])
            || text.EndsWith('?')) return null;
        ReadOnlySpan<char> tail = text.AsSpan(prefix).TrimStart();
        if (tail.IsEmpty || tail[0] is not ('"' or '“' or '«')) return null;
        if (tail[^1] is '.' or '!') tail = tail[..^1];
        return IsBoundedLine(text, 160) && TryReadQuotedSceneTitle(tail, out string title) ? title : string.Empty;
    }

    internal static StoryClipPreview? CaptureNamedStoryClipPreview(Conversation chat, string title,
        long imageLimit, out int[] matches)
    {
        matches = [];
        if (chat.IsIncognito || string.IsNullOrEmpty(chat.Id) || ReadStoryboard(chat) is not { } board
            || !LocalStoryboardRenderArchive.IsCanonicalId(board.ScopeId)) return null;
        matches = NamedSceneOrdinals(board, title);
        return matches is [var number] ? CaptureStoryClipPreview(chat, board, number, imageLimit) : null;
    }

    internal sealed record StoryClipPreview(string OwnerId, string Scope, string? Activation, SceneClipReceipt Receipt,
        ChatAttachment Attachment, string AttachmentId, string AttachmentPath, string AttachmentName,
        string? PreviousEdit = null, string? RenderRowId = null);

    internal static StoryClipPreview? CaptureStoryClipPreview(Conversation chat, int number, long imageLimit)
    {
        return chat.IsIncognito || string.IsNullOrEmpty(chat.Id) || ReadStoryboard(chat) is not { } board
            || !LocalStoryboardRenderArchive.IsCanonicalId(board.ScopeId)
            ? null : CaptureStoryClipPreview(chat, board, number, imageLimit);
    }

    private const int MaximumHistoricalPreviewMessages = 10_000;

    internal sealed record PriorStoryboardSceneReview(Conversation Historical, Storyboard PreviousBoard,
        Storyboard CurrentBoard, Scene PreviousScene, Scene CurrentScene, int PreviousMarker, int CurrentMarker);

    internal static PriorStoryboardSceneReview? CapturePriorStoryboardSceneReview(Conversation chat, int number)
    {
        if (chat.IsIncognito || string.IsNullOrEmpty(chat.Id) || chat.Messages.Count > MaximumHistoricalPreviewMessages
            || ReadStoryboard(chat) is not { UndoPromptEdit: { } edit } board
            || !LocalStoryboardRenderArchive.IsCanonicalId(board.ScopeId)
            || edit.Index + 1 != number || NumberedScene(board, number) != edit.Edited
            || edit.Previous.Id != edit.Edited.Id || edit.Previous.RevisionId == edit.Edited.RevisionId)
            return null;

        int cutoff = -1, opened = -1;
        for (int i = 0; i < chat.Messages.Count; i++)
        {
            ChatMessage marker = chat.Messages[i];
            if (marker.MessageId == edit.Previous.RevisionId)
            {
                if (opened >= 0 || !IsOwnedBy(chat, marker) || marker.Role != "user") return null;
                opened = i;
            }
            if (marker.MessageId != edit.Edited.RevisionId) continue;
            if (cutoff >= 0 || !IsOwnedBy(chat, marker) || marker.Role != "user"
                || marker.CharacterReferenceAction != StoryEdit || marker.CharacterStoryScopeId != board.ScopeId
                || marker.CharacterStorySceneId != edit.Previous.Id) return null;
            cutoff = i;
        }
        if (opened < 0 || cutoff <= opened) return null;

        // A later old-revision reply cannot become the clip just because it has
        // the previous ID. The exact predecessor must already be visible in
        // the same activation immediately before the single accepted edit.
        var historical = new Conversation { Id = chat.Id, Messages = chat.Messages.GetRange(0, cutoff) };
        if (ReadStoryboard(historical) is not { } previous || previous.ScopeId != board.ScopeId
            || previous.ReopenedById != board.ReopenedById || NumberedScene(previous, number) != edit.Previous)
            return null;
        return new(historical, previous, board, edit.Previous, edit.Edited, opened, cutoff);
    }

    internal static StoryClipPreview? CapturePreviousStoryClipPreview(Conversation chat, int number, long imageLimit)
    {
        if (CapturePriorStoryboardSceneReview(chat, number) is not { } review) return null;
        var historical = review.Historical;
        // The newest previous-revision clip attempt must follow that revision's
        // opening marker. A verified motion-only edit may reuse an anchored older still.
        int lastClip = historical.Messages.FindLastIndex(row => IsOwnedBy(historical, row)
            && row.CharacterStorySceneId == review.PreviousScene.RevisionId && row.CharacterReferenceAction is Video or VideoRender);
        if (lastClip <= review.PreviousMarker + 1) return null;
        if (review.PreviousScene.StillLineage is null)
        {
            int lastStill = historical.Messages.FindLastIndex(row => IsOwnedBy(historical, row)
                && row.CharacterStorySceneId == review.PreviousScene.RevisionId && row.CharacterReferenceAction is Edit or Render);
            if (lastStill <= review.PreviousMarker + 1 || lastStill >= lastClip - 1) return null;
        }
        return CaptureStoryClipPreview(historical, review.PreviousBoard, number, imageLimit, previousEdit: review.CurrentScene.RevisionId);
    }

    private static StoryClipPreview? CaptureStoryClipPreview(Conversation chat, Storyboard board, int number, long imageLimit,
        string? previousEdit = null)
    {
        if (NumberedScene(board, number) is not { } scene) return null;
        try
        {
            string? renderRowId = null;
            var (receipt, clip) = ReadRecordedSceneClip(chat, board, imageLimit, scene, number, requireScope: true,
                exactLiveHandoff: previousEdit is not null, requireCurrentClipEvent: previousEdit is null,
                observeRender: render => renderRowId = render.MessageId);
            if (receipt.MediaType != "video/mp4" || receipt.SizeBytes is < 24 or > MaximumStoryClipBytes
                || !string.Equals(Path.GetExtension(clip.LocalPath), ".mp4", StringComparison.OrdinalIgnoreCase)
                || !LocalStoryboardRenderArchive.IsCanonicalId(Path.GetFileNameWithoutExtension(clip.LocalPath)))
                return null;
            return new(chat.Id, board.ScopeId!, board.ReopenedById, receipt, clip, clip.Id, clip.LocalPath, clip.FileName,
                previousEdit, renderRowId);
        }
        catch (StoryClipCheckException) { return null; }
    }

    internal static bool MatchesSavedStoryClipPreview(StoryClipPreview selected, Conversation saved, int number,
        string? title, bool previous, long imageLimit)
    {
        if (saved.Id != selected.OwnerId || saved.IsIncognito || (previous && title is not null)) return false;
        var stored = previous ? CapturePreviousStoryClipPreview(saved, number, imageLimit)
            : title is null ? CaptureStoryClipPreview(saved, number, imageLimit)
            : CaptureNamedStoryClipPreview(saved, title, imageLimit, out _);
        // Storage reconstructs the attachment object. Match its recorded values,
        // not object reference or bytes from a different scene's receipt.
        return stored is not null && stored.OwnerId == selected.OwnerId && stored.Scope == selected.Scope
            && stored.Activation == selected.Activation && stored.PreviousEdit == selected.PreviousEdit
            && stored.RenderRowId == selected.RenderRowId
            && stored.Receipt == selected.Receipt && stored.AttachmentId == selected.AttachmentId
            && stored.AttachmentPath == selected.AttachmentPath && stored.AttachmentName == selected.AttachmentName;
    }

    internal static async Task<bool> MatchesOpenStoryClipAsync(Stream stream, long size, string digest,
        Func<bool> ownsVisit)
    {
        if (!ownsVisit() || size is < 24 or > MaximumStoryClipBytes
            || stream.Position != ChatVideoRangePolicy.Mp4InspectionBytes || stream.Length != size || !IsDigest(digest))
            return false;
        stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long remaining = size;
        while (remaining > 0)
        {
            if (!ownsVisit()) return false;
            int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)));
            if (read == 0) return false;
            hash.AppendData(buffer.AsSpan(0, read));
            remaining -= read;
        }
        return ownsVisit() && await stream.ReadAsync(buffer.AsMemory(0, 1)) == 0 && ownsVisit()
            && stream.Length == size && CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(digest));
    }

    private static async Task VerifyClipAsync(SceneClipInput clip, string managedVideoRoot, CancellationToken ct)
    {
        SceneClipReceipt receipt = clip.Receipt;
        var source = new ChatAttachment { LocalPath = clip.Path };
        if (!IsManagedSource(source, managedVideoRoot, managedVideoRoot)) throw new StoryClipCheckException("path", receipt.Order);
        await using var stream = new FileStream(clip.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length != receipt.SizeBytes) throw new StoryClipCheckException("changed", receipt.Order);
        var header = new byte[12];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        if (!(receipt.MediaType == "video/mp4" ? header.AsSpan(4, 4).SequenceEqual("ftyp"u8)
            : header.AsSpan(0, 4).SequenceEqual(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 })))
            throw new StoryClipCheckException("format", receipt.Order);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header);
        var buffer = new byte[64 * 1024];
        long remaining = receipt.SizeBytes - header.Length;
        while (remaining > 0)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ct).ConfigureAwait(false);
            if (read == 0) throw new StoryClipCheckException("changed", receipt.Order);
            hash.AppendData(buffer.AsSpan(0, read));
            remaining -= read;
        }
        if (await stream.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0
            || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(receipt.Sha256)))
            throw new StoryClipCheckException("changed", receipt.Order);
    }

    internal static string? ExactStoryboardSceneFields(string id, string? title, string? still, string? motion)
    {
        if (title is not { Length: > 0 and <= 96 } || still is not { Length: > 0 and <= 1000 }
            || motion is not { Length: > 0 and <= 1000 }
            || title.IndexOfAny(['\u2028', '\u2029']) >= 0 || still.IndexOfAny(['\u2028', '\u2029']) >= 0
            || motion.IndexOfAny(['\u2028', '\u2029']) >= 0) return null;
        string fields = string.Join('|', title, still, motion);
        return ParseScene(id, fields) is { } scene && scene.Title == title && scene.Still == still && scene.Motion == motion
            ? fields : null;
    }

    internal static Scene? ParseScene(string id, string text)
    {
        if (text.Length > MaximumSceneTextLength) return null;
        string[] fields = text.Split('|', 4, StringSplitOptions.TrimEntries);
        return fields.Length == 3 && IsBoundedLine(fields[0], 96)
            && IsBoundedLine(fields[1], 1000) && IsBoundedLine(fields[2], 1000)
            ? new Scene(id, id, fields[0], fields[1], fields[2]) : null;
    }

    private static bool IsSceneTitle(string title) => IsStoryboardRenameTitle(title) && !title.Contains('|');

    internal static bool IsStoryboardRenameTitle(string? title) =>
        IsBoundedLine(title, 96) && string.Equals(title, title!.Trim(), StringComparison.Ordinal);

    private static bool IsBoundedLine(string? value, int maximum)
    {
        if (value is not { Length: > 0 } || value.Length > maximum) return false;
        // A JSON checkpoint can replace lone surrogates, making saved text differ
        // from the scene or direction the user reviewed. Accept complete pairs only.
        for (int i = 0; i < value.Length; i++)
        {
            char current = value[i];
            if (char.IsControl(current) || char.IsLowSurrogate(current)) return false;
            if (char.IsHighSurrogate(current)
                && (++i == value.Length || !char.IsLowSurrogate(value[i]))) return false;
        }
        return true;
    }

    internal static bool IsVideoOutput(string? mediaType) => mediaType?.ToLowerInvariant() is "video/mp4" or "video/webm";

    internal static ChatAttachment? SingleVideoStill(IReadOnlyList<ChatAttachment>? input, long limit)
    {
        ChatAttachment? image = SingleImage(input, limit);
        return (image?.MediaType?.ToLowerInvariant() is "image/png" or "image/jpeg" or "image/webp") ? image : null;
    }

    internal static bool HasPin(Conversation chat) => LastPin(chat) != null;

    internal static ChatMessage? CurrentComicPin(Conversation chat) => LastPin(chat);

    internal static bool IsNumberedAttachmentPin(string command) =>
        command.StartsWith(NumberedAttachmentPinPrefix, StringComparison.Ordinal);

    internal static bool MaySetReference(Conversation chat, string command) =>
        (command != FirstAttachedPin && !IsNumberedAttachmentPin(command)) || !HasPin(chat);

    internal static ChatAttachment? SelectPinImage(string command, IReadOnlyList<ChatAttachment>? input, long limit) =>
        SelectPinAttachment(command, input) is { } attachment ? SingleImage([attachment], limit) : null;

    internal static ChatAttachment? SelectPinAttachment(string command, IReadOnlyList<ChatAttachment>? input)
    {
        if (!IsNumberedAttachmentPin(command)) return input is { Count: 1 } ? input[0] : null;
        if (input is null || !TryAttachmentIndex(command.AsSpan(NumberedAttachmentPinPrefix.Length), out int number)
            || number > input.Count) return null;
        // Count the original display order, never re-number after filtering non-images.
        return input[number - 1];
    }

    private static readonly Regex ReferenceSetSeparator = new(@" *, *| +(?:and|e) +",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static IReadOnlyList<ChatAttachment>? SelectPinImages(
        string command, IReadOnlyList<ChatAttachment>? input, long limit)
    {
        if (input is null || command.Length is < 1 or > 48 || command.Any(char.IsControl)) return null;
        string[] fields = ReferenceSetSeparator.Split(command.Trim());
        if (fields.Length is < 2 or > MaximumReferenceSetCount) return null;
        var seen = new HashSet<int>();
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var selected = new List<ChatAttachment>(fields.Length);
        foreach (string field in fields)
        {
            if (!TryAttachmentIndex(field.AsSpan(), out int number) || number > input.Count || !seen.Add(number)
                || SingleImage([input[number - 1]], limit) is not { } image || !paths.Add(image.LocalPath))
                return null;
            selected.Add(input[number - 1]); // Keep the original object for reviewed selection identity.
        }
        return selected;
    }

    internal sealed record IncomingReferenceImage(ChatAttachment Input, ChatAttachment Snapshot)
    {
        internal bool Matches(ChatAttachment image) => ReferenceEquals(Input, image)
            && Snapshot.Id == image.Id && Snapshot.FileName == image.FileName && Snapshot.LocalPath == image.LocalPath
            && Snapshot.MediaType == image.MediaType && Snapshot.SizeBytes == image.SizeBytes
            && Snapshot.MediaJobId == image.MediaJobId;
    }

    internal sealed record IncomingReferenceSet(IReadOnlyList<IncomingReferenceImage> Entries)
    {
        internal bool Matches(string command, IReadOnlyList<ChatAttachment>? input, long limit) =>
            SelectPinImages(command, input, limit) is { } selected && selected.Count == Entries.Count
            && Entries.Select((entry, i) => entry.Matches(selected[i])).All(match => match);
    }

    internal static IncomingReferenceSet? CaptureIncomingReferenceSet(
        string command, IReadOnlyList<ChatAttachment>? input, long limit)
    {
        if (SelectPinImages(command, input, limit) is not { } selected) return null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<IncomingReferenceImage>(selected.Count);
        foreach (ChatAttachment image in selected)
        {
            if (SingleImage([image], limit) is not { } snapshot || string.IsNullOrWhiteSpace(snapshot.Id)
                || !ids.Add(snapshot.Id) || !paths.Add(snapshot.LocalPath)) return null;
            entries.Add(new(image, snapshot));
        }
        return new(entries);
    }

    internal sealed record ReferenceReviewRow(int Number, string? DisplayName, bool Active);
    internal sealed record ReferenceReview(bool HasPin, IReadOnlyList<ReferenceReviewRow> Rows);

    // Saved metadata only. Never return paths, digests, attachments, or a switch grant.
    internal static ReferenceReview ReadReferenceReview(Conversation chat, long limit)
    {
        if (chat.IsIncognito || LastPin(chat) is not { } pin) return new(false, []);
        if (!IsDigest(pin.CharacterReferenceDigest) || pin.Attachments is not { Count: >= 1 and <= MaximumReferenceSetCount } images)
            return new(true, []);
        bool set = pin.CharacterReferenceDigests is not null || pin.CharacterReferenceIndex is not null;
        if (set ? !HasValidReferenceSet(pin) : images.Count != 1) return new(true, []);
        int active = set ? pin.CharacterReferenceIndex!.Value : 1;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<ReferenceReviewRow>(images.Count);
        for (int i = 0; i < images.Count; i++)
        {
            if (SingleImage([images[i]], limit) is not { } image || string.IsNullOrWhiteSpace(image.Id)
                || !paths.Add(image.LocalPath) || !ids.Add(image.Id))
                return new(true, []);
            string? name = image.FileName;
            if (name is not { Length: > 0 and <= 96 } || string.IsNullOrWhiteSpace(name)
                || name.Any(ch => !char.IsLetterOrDigit(ch) && ch is not (' ' or '.' or '-' or '_' or '(' or ')')))
                name = null;
            rows.Add(new(i + 1, name, i + 1 == active));
        }
        return new(true, rows);
    }

    internal static ChatMessage? CurrentReferenceSet(Conversation chat) =>
        LastPin(chat) is { } pin && HasValidReferenceSet(pin) ? pin : null;

    internal static bool MaySwitchReferenceSet(Conversation chat, ChatMessage marker) =>
        !chat.IsIncognito && ReferenceEquals(CurrentReferenceSet(chat), marker)
        && ReadStoryboardHistory(chat) is (null, null) && !HasActiveStoryJobs(chat);

    internal static (ChatAttachment? Image, string? Digest, int Index) SelectStoredReference(
        ChatMessage marker, string command, long limit)
    {
        if (!HasValidReferenceSet(marker) || !TryAttachmentIndex(command.Trim().AsSpan(), out int number)
            || number > marker.Attachments.Count) return default;
        return (SingleImage([marker.Attachments[number - 1]], limit), marker.CharacterReferenceDigests![number - 1], number);
    }

    internal sealed record StoredReferenceEntry(ChatAttachment Attachment, string Id, string Name, string Path,
        string MediaType, long Size, string? Job, string Digest)
    {
        internal ChatAttachment CopyAttachment() => new()
        { Id = Id, FileName = Name, LocalPath = Path, MediaType = MediaType, SizeBytes = Size, MediaJobId = Job };

        internal bool Matches(ChatAttachment image, string digest) =>
            ReferenceEquals(Attachment, image) && Id == image.Id && Name == image.FileName && Path == image.LocalPath
            && MediaType == image.MediaType && Size == image.SizeBytes && Job == image.MediaJobId && Digest == digest;
    }

    internal sealed record StoredReferenceSwitch(string OwnerId, ChatMessage Marker, string? MarkerId, int Active,
        int Target, IReadOnlyList<StoredReferenceEntry> Entries)
    {
        internal StoredReferenceEntry Selected => Entries[Target - 1];

        internal bool Matches(Conversation owner) =>
            owner.Id == OwnerId && MaySwitchReferenceSet(owner, Marker) && Marker.MessageId == MarkerId
            && Marker.CharacterReferenceIndex == Active && Marker.Attachments.Count == Entries.Count
            && Marker.CharacterReferenceDigests is { } digests
            && Entries.Select((entry, i) => entry.Matches(Marker.Attachments[i], digests[i])).All(matches => matches);
    }

    internal static StoredReferenceSwitch? CaptureStoredReferenceSwitch(Conversation owner, ChatMessage marker,
        int target, long limit)
    {
        if (string.IsNullOrEmpty(owner.Id) || !MaySwitchReferenceSet(owner, marker)
            || target < 1 || target > marker.Attachments.Count || target == marker.CharacterReferenceIndex)
            return null;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<StoredReferenceEntry>(marker.Attachments.Count);
        for (int i = 0; i < marker.Attachments.Count; i++)
        {
            if (SingleImage([marker.Attachments[i]], limit) is not { } image || string.IsNullOrWhiteSpace(image.Id)
                || !paths.Add(image.LocalPath) || !ids.Add(image.Id)) return null;
            entries.Add(new(marker.Attachments[i], image.Id, image.FileName, image.LocalPath, image.MediaType, image.SizeBytes,
                image.MediaJobId, marker.CharacterReferenceDigests![i]));
        }
        return new(owner.Id, marker, marker.MessageId, marker.CharacterReferenceIndex!.Value, target, entries);
    }

    private static bool HasValidReferenceSet(ChatMessage marker) =>
        marker.CharacterReferenceDigests is { Count: >= 2 and <= MaximumReferenceSetCount } digests
        && marker.Attachments?.Count == digests.Count && marker.CharacterReferenceIndex is int index
        && index >= 1 && index <= digests.Count && digests.All(IsDigest)
        && digests.Distinct(StringComparer.OrdinalIgnoreCase).Count() == digests.Count
        && string.Equals(marker.CharacterReferenceDigest, digests[index - 1], StringComparison.OrdinalIgnoreCase);

    internal static (ChatAttachment? Image, string? Digest) ChooseEditSource(
        Conversation chat, IReadOnlyList<ChatAttachment>? input, long limit)
    {
        // Explicit attachments are authoritative; malformed or ambiguous input
        // never falls back to the pin and never implicitly changes it.
        if (input is { Count: > 0 }) return (SingleImage(input, limit), null);
        ChatMessage? pin = LastPin(chat);
        if (pin == null || !IsDigest(pin.CharacterReferenceDigest)) return default;
        if (pin.CharacterReferenceDigests is not null || pin.CharacterReferenceIndex is not null)
        {
            if (!HasValidReferenceSet(pin)) return default;
            return (SingleImage([pin.Attachments[pin.CharacterReferenceIndex!.Value - 1]], limit), pin.CharacterReferenceDigest);
        }
        return (SingleImage(pin.Attachments, limit), pin.CharacterReferenceDigest);
    }

    private static ChatMessage? LastPin(Conversation chat)
    {
        for (int i = chat.Messages.Count - 1; i >= 0; i--)
        {
            ChatMessage message = chat.Messages[i];
            if (message.Role != "user" || !IsOwnedBy(chat, message)) continue;
            if (message.CharacterReferenceAction == Clear) return null;
            if (message.CharacterReferenceAction == Pin) return message;
        }
        return null;
    }

    internal sealed record ViewerPinSelection(Conversation Owner, string OwnerId, ChatMessage Message, string? MessageId,
        ChatAttachment Attachment, string Id, string Name, string Path, string MediaType, long Size, string? JobId,
        ChatMessage? PinEvent, string? PinDigest, int? PinIndex, ChatMessage? EditRequest, string? RequestId,
        ChatMessage? ParentPin, string? ParentPinId, string? InputDigest, string? OutputDigest)
    {
        internal ChatAttachment CopySource() => new()
        { Id = Id, FileName = Name, LocalPath = Path, MediaType = MediaType, SizeBytes = Size, MediaJobId = JobId };

        internal bool ConfirmsDigest(string digest) => IsDigest(digest)
            && (OutputDigest is null || string.Equals(OutputDigest, digest, StringComparison.OrdinalIgnoreCase));
    }

    internal static ViewerPinSelection? CaptureViewerPin(Conversation owner, ChatAttachment image, long limit)
    {
        if (owner.IsIncognito || string.IsNullOrEmpty(owner.Id) || SingleImage([image], limit) is null
            || string.IsNullOrEmpty(image.Id)) return null;
        // A new Pin event retires the storyboard's current/reopenable lifecycle.
        // Reusing a viewer result must not silently trade that history for a new reference.
        var (active, closed) = ReadStoryboardHistory(owner);
        if (active is not null || closed is not null) return null;
        var (current, digest) = ChooseEditSource(owner, null, limit);
        if (owner.Messages.LastOrDefault(m => m.Role == "assistant" && IsOwnedBy(owner, m)
            && !m.IsError && !m.IsStreaming && m.ComicStory is not null) is { } draft
            && draft.CharacterStoryLifecycleParentId == current?.Id && draft.CharacterReferenceDigest == digest)
            return null;
        ChatMessage? message = null;
        int position = -1;
        for (int i = 0; i < owner.Messages.Count; i++)
        {
            ChatMessage row = owner.Messages[i];
            int hits = row.Attachments?.Count(a => ReferenceEquals(a, image)) ?? 0;
            if (hits == 0) continue;
            if (hits != 1 || message is not null) return null;
            message = row;
            position = i;
        }
        if (message is null || message.Role is not ("user" or "assistant") || message.IsError || message.IsStreaming)
            return null;

        ChatMessage? request = null, historicalPin = null;
        string? expected = null, parent = null, inputDigest = null;
        if (HasPinnedImageEditBinding(owner, message))
        {
            if (position <= 0 || message.Role != "assistant" || !IsOwnedBy(owner, message)
                || message.CharacterStoryScopeId is not null || message.CharacterStorySceneId is not null
                || message.Attachments is not { Count: 1 } || message.MediaChainVideoPending
                || message.MediaJobKind != "edit" || message.MediaJobState != ChatMediaJobReconciler.Completed
                || !MediaJobReceiptPolicy.IsJobId(message.MediaJobId) || message.MediaJobId != image.MediaJobId
                || owner.Messages.Count(row => row.Role == "assistant" && row.MediaJobId == message.MediaJobId) != 1
                || image.MediaType != "image/png" || !IsDigest(message.CharacterReferenceDigest)
                || !LocalStoryboardRenderArchive.IsCanonicalId(message.MessageId)
                || !LocalStoryboardRenderArchive.IsCanonicalId(message.CharacterStoryLifecycleParentId))
                return null;
            request = owner.Messages[position - 1];
            if (request.Role != "user" || !IsOwnedBy(owner, request) || !IsPinnedImageEditRequest(request)
                || request.CharacterStoryScopeId is not null || request.CharacterStorySceneId is not null
                || request.CharacterStoryLifecycleParentId != message.CharacterStoryLifecycleParentId
                || !LocalStoryboardRenderArchive.IsCanonicalId(request.MessageId)
                || owner.Messages.Count(row => row.MessageId == message.MessageId) != 1
                || owner.Messages.Count(row => row.MessageId == request.MessageId) != 1)
                return null;
            expected = message.CharacterReferenceDigest;
            parent = message.CharacterStoryLifecycleParentId;
            historicalPin = owner.Messages.Take(position - 1).FirstOrDefault(row => row.MessageId == parent);
            inputDigest = request.CharacterReferenceDigest;
            if (historicalPin is null || historicalPin.Role != "user" || !IsOwnedBy(owner, historicalPin)
                || historicalPin.CharacterReferenceAction != Pin || !IsDigest(inputDigest)
                || !string.Equals(historicalPin.CharacterReferenceDigest, inputDigest, StringComparison.OrdinalIgnoreCase)
                || owner.Messages.Count(row => row.MessageId == parent) != 1)
                return null;
        }
        var pinEvent = owner.Messages.LastOrDefault(m => m.Role == "user" && IsOwnedBy(owner, m)
            && m.CharacterReferenceAction is Pin or Clear);
        return new(owner, owner.Id, message, message.MessageId, image, image.Id, image.FileName, image.LocalPath,
            image.MediaType, image.SizeBytes, image.MediaJobId, pinEvent, pinEvent?.CharacterReferenceDigest,
            pinEvent?.CharacterReferenceIndex, request, request?.MessageId, historicalPin, parent, inputDigest, expected);
    }

    internal sealed record ViewerReferenceAppend(ViewerPinSelection Viewer, ChatAttachment Primary,
        string PrimaryId, string PrimaryName, string PrimaryPath, string PrimaryType, long PrimarySize,
        string? PrimaryJobId, string PrimaryDigest)
    {
        internal ChatAttachment CopyPrimary() => new()
        {
            Id = PrimaryId, FileName = PrimaryName, LocalPath = PrimaryPath,
            MediaType = PrimaryType, SizeBytes = PrimarySize, MediaJobId = PrimaryJobId
        };

        internal bool ConfirmsDigests(string primary, string added) =>
            string.Equals(primary, PrimaryDigest, StringComparison.OrdinalIgnoreCase)
            && Viewer.ConfirmsDigest(added) && !string.Equals(primary, added, StringComparison.OrdinalIgnoreCase);
    }

    internal static ViewerReferenceAppend? CaptureViewerAppend(Conversation owner, ChatAttachment image, long limit)
    {
        if (CaptureViewerPin(owner, image, limit) is not { PinEvent: { } pin } viewer
            || pin.CharacterReferenceAction != Pin || pin.CharacterReferenceIndex is not null
            || pin.CharacterReferenceDigests is not null || !IsDigest(viewer.PinDigest)
            || !LocalStoryboardRenderArchive.IsCanonicalId(pin.MessageId)
            || owner.Messages.Count(row => row.MessageId == pin.MessageId) != 1
            || pin.Attachments is not [var primary] || SingleImage([primary], limit) is null
            || string.IsNullOrEmpty(primary.Id) || primary.Id == viewer.Id
            || string.Equals(primary.LocalPath, viewer.Path, StringComparison.OrdinalIgnoreCase))
            return null;

        // Adding to a set creates a new Pin event. Even if the active image stays
        // unchanged, do not retire an open/closed board, a comic, or render lineage.
        // Conservatively reject history carrying lineage markers, including invalid
        // or differently linked receipts that cannot establish an independent branch.
        if (owner.Messages.Any(row => row.ComicStory is not null || row.CharacterStoryScopeId is not null
            || row.CharacterStorySceneId is not null || row.CharacterStoryLifecycleParentId is not null
            || row.CharacterReferenceAction is not (null or Pin or Clear or Notice or ShowReferences)))
            return null;

        return new(viewer, primary, primary.Id, primary.FileName, primary.LocalPath, primary.MediaType,
            primary.SizeBytes, primary.MediaJobId, viewer.PinDigest!);
    }

    internal static bool IsDigest(string? value) =>
        value is { Length: 64 } && System.Linq.Enumerable.All(value, char.IsAsciiHexDigit);

    internal static bool IsManagedSource(ChatAttachment image, string attachments, string generatedImages)
    {
        try
        {
            string path = Path.GetFullPath(image.LocalPath);
            string? parent = Path.GetDirectoryName(path);
            StringComparison pathComparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (path.StartsWith(@"\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
                || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)
                || !(string.Equals(parent, Path.GetFullPath(attachments), pathComparison)
                    || string.Equals(parent, Path.GetFullPath(generatedImages), pathComparison)))
                return false;
            return (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0
                && (File.GetAttributes(parent!) & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static ChatAttachment? SingleImage(IReadOnlyList<ChatAttachment>? input, long limit)
    {
        if (input is not { Count: 1 } || input[0] is not { } image
            || !IsSupportedType(image.MediaType) || string.IsNullOrWhiteSpace(image.LocalPath)
            || image.SizeBytes <= 0 || image.SizeBytes > Math.Min(limit, MaximumBytes)) return null;

        return new ChatAttachment
        {
            Id = image.Id, FileName = image.FileName, MediaType = image.MediaType,
            LocalPath = image.LocalPath, SizeBytes = image.SizeBytes, MediaJobId = image.MediaJobId
        };
    }

    internal static async Task<string> CaptureDigestAsync(ChatAttachment image, long limit, CancellationToken ct) =>
        Convert.ToHexString(SHA256.HashData(await ReadBytesAsync(image, limit, ct).ConfigureAwait(false)));

    internal static async Task<string> ReadSourceAsync(ChatAttachment image, string? expectedDigest, long limit,
        CancellationToken ct, bool requireCompletePng = false)
    {
        if (!IsDigest(expectedDigest))
            throw new IOException("The character reference has no captured identity.");
        byte[] bytes = await ReadBytesAsync(image, limit, ct).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(expectedDigest!)))
            throw new IOException("The character reference no longer matches the original image.");
        if (requireCompletePng)
        {
            if (!IsPinnedImageEditOutput(bytes, image.MediaType)
                || !PaRuX.Server.LocalPngEnvelope.IsCompleteWithValidChecksums(bytes, MaximumBytes, ct))
                throw new IOException("The retained storyboard still is not a complete supported PNG.");
            ct.ThrowIfCancellationRequested();
        }
        return Convert.ToBase64String(bytes);
    }

    private static async Task<byte[]> ReadBytesAsync(ChatAttachment image, long limit, CancellationToken ct)
    {
        await using var input = OpenViewerPinSource(image, limit);
        return await ReadBytesAsync(input, image, limit, ct).ConfigureAwait(false);
    }

    // The viewer may hold two such handles through its checkpoint. On Windows,
    // FileShare.Read denies a new writer or delete/rename access while held.
    internal static FileStream OpenViewerPinSource(ChatAttachment image, long limit)
    {
        RequireReadableImage(image, limit);
        return new FileStream(image.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    internal static async Task<string> CaptureViewerPinDigestAsync(FileStream input, ChatAttachment image,
        long limit, CancellationToken ct) =>
        Convert.ToHexString(SHA256.HashData(await ReadBytesAsync(input, image, limit, ct).ConfigureAwait(false)));

    private static void RequireReadableImage(ChatAttachment image, long limit)
    {
        if (image.SizeBytes <= 0 || image.SizeBytes > Math.Min(limit, MaximumBytes) || !IsSupportedType(image.MediaType))
            throw new IOException("The character reference is not a supported image within the size limit.");
    }

    private static async Task<byte[]> ReadBytesAsync(FileStream input, ChatAttachment image, long limit, CancellationToken ct)
    {
        RequireReadableImage(image, limit);
        long size = image.SizeBytes;
        if (input.Length != size) throw new IOException("The character reference size changed.");
        var bytes = new byte[(int)size];
        await input.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (await input.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0 || !MatchesSignature(bytes, image.MediaType))
            throw new IOException("The character reference changed or is not a supported image.");
        return bytes;
    }

    private static bool IsSupportedType(string? type) => type?.ToLowerInvariant() is
        "image/png" or "image/jpeg" or "image/webp" or "image/bmp";

    private static bool MatchesSignature(ReadOnlySpan<byte> bytes, string type) => type.ToLowerInvariant() switch
    {
        "image/png" => bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
        "image/jpeg" => bytes.StartsWith(new byte[] { 255, 216, 255 }),
        "image/webp" => bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8),
        "image/bmp" => bytes.StartsWith("BM"u8),
        _ => false
    };
}
