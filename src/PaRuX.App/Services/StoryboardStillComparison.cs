using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;
using PaRuX.Contracts;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Services;

internal static class StoryboardStillComparison
{
    internal readonly record struct Selection(int First, int Second, bool WithPinnedReference = false, bool PreviewOnly = false,
        bool PreviewReference = false, bool PreviousRevision = false, int? ReferenceSlot = null, int? AdoptInto = null,
        string? AdoptTargets = null, bool PreviewAdoptedStart = false);
    internal sealed record Source(int Number, string Title, string Revision, string Id, string Name, string Path,
        string? JobId, long Size, string Sha256, bool IsReference = false, string MediaType = "image/png",
        string? RenderRowId = null, string? RequestRowId = null);
    internal sealed record Pair(string ChatId, string Scope, string? Activation, string PinId, int? PinIndex,
        string PinDigest, Source First, Source? Second, AdoptedStoryboardStartPreview? AdoptedStart = null);

    private static readonly Regex Command = new(
        @"\A(?:compare storyboard stills (?<first>[0-9]{1,2}) and (?<second>[0-9]{1,2})|confronta le immagini delle scene (?<first>[0-9]{1,2}) e (?<second>[0-9]{1,2}) dello storyboard)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex AdoptionCommand = new(
        @"\A(?:reuse the saved image from storyboard scene (?<from>[1-9][0-9]?) in scene (?<to>[1-9][0-9]?)|riusa l['’]immagine salvata della scena (?<from>[1-9][0-9]?) nella scena (?<to>[1-9][0-9]?) dello storyboard)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex AdoptionBatchCommand = new(
        @"\A(?:reuse the saved image from storyboard scene (?<from>[1-9][0-9]?) in scenes (?<targets>[0-9, ]+)|riusa l['’]immagine salvata della scena (?<from>[1-9][0-9]?) nelle scene (?<targets>[0-9, ]+) dello storyboard)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal sealed record SelectedPinSource(string Id, string Name, string Path, string MediaType, long Size, string? JobId);
    internal sealed record AdoptionBatch(string Ordinals, SelectedPinSource Pin, IReadOnlyList<SceneStillAdoption> Choices);
    private const int MaximumAdoptionHistory = 4096;

    private static readonly Regex AdoptedStartPreviewCommand = new(
        @"\A(?:preview adopted video start image for storyboard scene (?<scene>[0-9]{1,2})|mostra l['’]anteprima dell['’]immagine adottata per il video della scena (?<scene>[0-9]{1,2}) dello storyboard)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex PreviewCommand = new(
        @"\A(?:preview storyboard still (?<scene>[0-9]{1,2})|mostra l['’]anteprima dell['’]immagine della scena (?<scene>[0-9]{1,2}) dello storyboard)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ReferenceCommand = new(
        @"\A(?:compare the pinned character reference with storyboard scene (?<scene>[0-9]{1,2})|confronta il riferimento fissato del personaggio con la scena (?<scene>[0-9]{1,2}) dello storyboard)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex NumberedReferenceCommand = new(
        @"\A(?:compare pinned character reference (?<slot>[1-9]) with storyboard scene (?<scene>[0-9]{1,2})|confronta il riferimento fissato (?<slot>[1-9]) del personaggio con la scena (?<scene>[0-9]{1,2}) dello storyboard)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ReferencePreviewCommand = new(
        @"\A(?:preview pinned character reference (?<slot>[1-9][0-9]?)|mostra l['’]anteprima del riferimento fissato (?<slot>[1-9][0-9]?) del personaggio)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex CompareSceneVersions = new(
        @"\A(?:compare current and previous image for storyboard scene (?<scene>[0-9]{1,2})|confronta l['’]immagine attuale e precedente della scena (?<scene>[0-9]{1,2}) dello storyboard)[.!]?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Null means ordinary talk; a zero selection consumes a malformed explicit
    // visual command without forwarding it to a provider.
    internal static Selection? Parse(string? input)
    {
        string text = input?.Trim() ?? string.Empty;
        if (text.EndsWith('?')) return null;
        if (StartsCommand(text, "reuse the saved image from storyboard scene")
            || StartsCommand(text, "riusa l’immagine salvata della scena")
            || StartsCommand(text, "riusa l'immagine salvata della scena"))
        {
            bool plural = text.Contains(" in scenes", StringComparison.OrdinalIgnoreCase)
                || text.Contains(" nelle scene", StringComparison.OrdinalIgnoreCase);
            if (plural)
            {
                Match batch = text.Length <= 200 && input is not null && !input.Any(char.IsControl)
                    ? AdoptionBatchCommand.Match(text) : Match.Empty;
                return batch.Success && Number(batch.Groups["from"].Value, out int source)
                    && StorySceneOrder.Read(batch.Groups["targets"].Value.Trim(' ')) is { } targets
                    && !targets.Ordinals.Contains(source)
                    ? new(0, source, PreviewOnly: true, AdoptInto: targets.Ordinals[0], AdoptTargets: targets.Text)
                    : new(0, 0, PreviewOnly: true, AdoptInto: 0, AdoptTargets: string.Empty);
            }
            Match exact = text.Length <= 126 && input is not null && !input.Any(char.IsControl) ? AdoptionCommand.Match(text) : Match.Empty;
            return exact.Success && Number(exact.Groups["from"].Value, out int from)
                && Number(exact.Groups["to"].Value, out int to) && from != to
                ? new(0, from, PreviewOnly: true, AdoptInto: to)
                : new(0, 0, PreviewOnly: true, AdoptInto: 0);
        }
        if (StartsCommand(text, "compare current and previous image for storyboard scene")
            || StartsCommand(text, "confronta l’immagine attuale e precedente della scena")
            || StartsCommand(text, "confronta l'immagine attuale e precedente della scena"))
        {
            Match comparison = text.Length <= 135 && input is not null && !input.Any(char.IsControl)
                ? CompareSceneVersions.Match(text) : Match.Empty;
            return comparison.Success && Number(comparison.Groups["scene"].Value, out int scene)
                ? new(0, scene, PreviousRevision: true) : new(0, 0, PreviousRevision: true);
        }
        if (StartsCommand(text, "compare pinned character reference")
            || StartsNumberedReferenceItalian(text))
        {
            Match comparison = text.Length <= 150 && input is not null && !input.Any(char.IsControl)
                ? NumberedReferenceCommand.Match(text) : Match.Empty;
            return comparison.Success && int.TryParse(comparison.Groups["slot"].Value, out int slot)
                && slot <= MaximumReferenceSetCount && Number(comparison.Groups["scene"].Value, out int scene)
                ? new(0, scene, WithPinnedReference: true, ReferenceSlot: slot)
                : new(0, 0, WithPinnedReference: true, ReferenceSlot: 0);
        }
        if (StartsCommand(text, "preview pinned character reference")
            || StartsCommand(text, "mostra l’anteprima del riferimento fissato")
            || StartsCommand(text, "mostra l'anteprima del riferimento fissato"))
        {
            Match referencePreview = text.Length <= 130 && input?.IndexOfAny(['\r', '\n']) < 0
                ? ReferencePreviewCommand.Match(text) : Match.Empty;
            return new(0, referencePreview.Success && int.TryParse(referencePreview.Groups["slot"].Value, out int slot)
                && slot <= MaximumReferenceSetCount ? slot : 0, PreviewOnly: true, PreviewReference: true);
        }

        if (StartsCommand(text, "preview adopted video start image for storyboard scene")
            || StartsCommand(text, "mostra l’anteprima dell’immagine adottata per il video della scena")
            || StartsCommand(text, "mostra l'anteprima dell'immagine adottata per il video della scena"))
        {
            Match preview = text.Length <= 150 && input is not null && !input.Any(char.IsControl)
                ? AdoptedStartPreviewCommand.Match(text) : Match.Empty;
            return preview.Success && Number(preview.Groups["scene"].Value, out int scene)
                ? new(0, scene, PreviewOnly: true, PreviewAdoptedStart: true)
                : new(0, 0, PreviewOnly: true, PreviewAdoptedStart: true);
        }
        if (StartsCommand(text, "preview storyboard still")
            || ((StartsCommand(text, "mostra l’anteprima dell’immagine della scena")
                || StartsCommand(text, "mostra l'anteprima dell'immagine della scena"))
                && text.Contains(" dello storyboard", StringComparison.OrdinalIgnoreCase)))
        {
            Match preview = text.Length <= 135 ? PreviewCommand.Match(text) : Match.Empty;
            return preview.Success && Number(preview.Groups["scene"].Value, out int scene)
                ? new(0, scene, PreviewOnly: true) : new(0, 0, PreviewOnly: true);
        }
        if (StartsCommand(text, "compare the pinned character reference with storyboard scene")
            || StartsCommand(text, "confronta il riferimento fissato del personaggio con la scena"))
        {
            Match reference = text.Length <= 130 ? ReferenceCommand.Match(text) : Match.Empty;
            return reference.Success && Number(reference.Groups["scene"].Value, out int scene)
                ? new(0, scene, WithPinnedReference: true) : new(0, 0, WithPinnedReference: true);
        }
        if (!(StartsCommand(text, "compare storyboard stills")
            || (StartsCommand(text, "confronta le immagini delle scene")
                && text.Contains(" dello storyboard", StringComparison.OrdinalIgnoreCase)))) return null;
        if (text.Length > 100) return default(Selection);
        Match match = Command.Match(text);
        if (!match.Success || !Number(match.Groups["first"].Value, out int first)
            || !Number(match.Groups["second"].Value, out int second) || first == second) return default(Selection);
        return new(first, second);

        // A bare stem or a malformed separator still belongs to the local
        // guidance branch. A longer word (scenes, stillsheets) does not.
        static bool StartsCommand(string value, string stem) =>
            value.StartsWith(stem, StringComparison.OrdinalIgnoreCase)
            && (value.Length == stem.Length || char.IsWhiteSpace(value[stem.Length])
                || char.IsPunctuation(value[stem.Length]));

        static bool StartsNumberedReferenceItalian(string value) =>
            StartsCommand(value, "confronta il riferimento fissato")
            && !StartsCommand(value, "confronta il riferimento fissato del personaggio")
            && value.Contains(" dello storyboard", StringComparison.OrdinalIgnoreCase);

        static bool Number(string digits, out int value) => int.TryParse(digits, out value)
            && digits[0] != '0' && value is >= 1 and <= MaximumScenes;
    }

    internal static SceneStillAdoption? CaptureAdoption(Conversation owner, Selection selection, long limit) =>
        selection is { PreviewOnly: true, AdoptInto: int target } && target > 0
            ? CaptureSceneStillAdoption(owner, selection.Second, target, limit) : null;

    internal static AdoptionBatch? CaptureAdoptionBatch(Conversation owner, Selection selection, long limit)
    {
        if (owner.Messages.Count > MaximumAdoptionHistory || selection is not { PreviewOnly: true, AdoptInto: > 0, AdoptTargets: { } ordinals }
            || StorySceneOrder.Read(ordinals) is not { } order || order.Text != ordinals
            || order.Ordinals[0] != selection.AdoptInto || order.Ordinals.Contains(selection.Second)
            || ChooseEditSource(owner, null, limit).Item1 is not { } pin
            || !LocalStoryboardRenderArchive.IsCanonicalId(pin.Id)) return null;
        var selectedPin = new SelectedPinSource(pin.Id, pin.FileName, pin.LocalPath, pin.MediaType, pin.SizeBytes, pin.MediaJobId);
        var choices = new SceneStillAdoption[order.Ordinals.Count];
        for (int i = 0; i < choices.Length; i++)
        {
            if (CaptureSceneStillAdoption(owner, selection.Second, order.Ordinals[i], limit) is not { } choice
                || owner.Messages.Any(row => row.CharacterStorySceneId == choice.Target.RevisionId
                    && (row.CharacterStoryNarration is not null || row.CharacterReferenceAction is StoryNarration or StoryNarrationClear
                        || row.Attachments is not { Count: 0 }))) return null;
            if (i != 0 && choice != (choices[0] with { Target = choice.Target })) return null;
            choices[i] = choice;
        }
        return choices.Select(choice => choice.Target.RevisionId).Distinct(StringComparer.Ordinal).Count() == choices.Length
            ? new(ordinals, selectedPin, Array.AsReadOnly(choices)) : null;
    }

    internal static bool MatchesAdoptionBatch(Conversation owner, Selection selection, long limit, AdoptionBatch reviewed) =>
        CaptureAdoptionBatch(owner, selection, limit) is { } actual && actual.Ordinals == reviewed.Ordinals
        && actual.Pin == reviewed.Pin && actual.Choices.SequenceEqual(reviewed.Choices);

    internal static Pair? Capture(Conversation owner, Selection selection, long limit)
    {
        if (selection.PreviewAdoptedStart)
            return CaptureAdoptedStart(owner, selection, limit);
        if ((selection.AdoptInto is not null && CaptureAdoption(owner, selection, limit) is null)
            || (selection.AdoptTargets is not null && CaptureAdoptionBatch(owner, selection, limit) is null))
            return null;
        if (selection.ReferenceSlot is not null)
            return CaptureNumberedPair(owner, selection, limit);
        if (selection.PreviousRevision)
            return CaptureVersions(owner, selection, limit);
        if (selection.PreviewReference)
            return CaptureReferencePreview(owner, selection, limit);
        if (owner.IsIncognito || selection.First == selection.Second
            || (selection.PreviewOnly && (selection.WithPinnedReference || selection.First != 0))
            || ReadStoryboard(owner) is not { ScopeId: { } scope } board
            || CurrentComicPin(owner) is not { MessageId: { } pinId, CharacterReferenceDigest: { } pinDigest } pin
            || !LocalStoryboardRenderArchive.IsCanonicalId(pinId) || !IsDigest(pinDigest)
            || (selection.WithPinnedReference && (selection.First != 0
                || owner.Messages.Count(message => message.MessageId == pinId) != 1))
            || Read(selection.Second) is not { } selected) return null;
        if (selection.AdoptInto is not null && (CaptureAdoption(owner, selection, limit) is not { } adoption
            || selected.Revision != adoption.Source.RevisionId || selected.Id != adoption.Anchor.AttachmentId
            || selected.JobId != adoption.Anchor.MediaJobId || !string.Equals(selected.Sha256, adoption.Anchor.Sha256, StringComparison.OrdinalIgnoreCase)
            || Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(selected.Path))) != adoption.Anchor.PathSha256))
            return null;
        if (selection.PreviewOnly)
            return new(owner.Id, scope, board.ReopenedById, pinId, pin.CharacterReferenceIndex, pinDigest, selected, null);
        if ((selection.WithPinnedReference ? Reference() : Read(selection.First)) is not { } first) return null;
        return new(owner.Id, scope, board.ReopenedById, pinId, pin.CharacterReferenceIndex, pinDigest, first, selected);

        Source? Reference()
        {
            var slot = ReadReferenceReview(owner, limit).Rows.SingleOrDefault(row => row.Active);
            if (slot is null || SingleVideoStill([pin.Attachments[slot.Number - 1]], limit) is not { } image
                || !LocalStoryboardRenderArchive.IsCanonicalId(image.Id)) return null;
            return new(slot.Number, string.Empty, pinId, image.Id, image.FileName, image.LocalPath,
                image.MediaJobId, image.SizeBytes, pinDigest, IsReference: true, MediaType: image.MediaType);
        }

        Source? Read(int number)
        {
            if (NumberedScene(board, number) is not { } scene) return null;
            var (still, digest) = ReadScopedStoryboardStillForPreview(owner, board, scene, limit);
            return still is { MediaType: "image/png", MediaJobId: { } job }
                && LocalStoryboardRenderArchive.IsCanonicalId(still.Id) && LocalStoryboardRenderArchive.IsCanonicalId(job)
                && still.SizeBytes is > 0 and <= MaximumBytes && still.SizeBytes <= limit && IsDigest(digest)
                ? new(number, scene.Title, scene.RevisionId, still.Id, still.FileName, still.LocalPath,
                    job, still.SizeBytes, digest!) : null;
        }
    }

    private static Pair? CaptureAdoptedStart(Conversation owner, Selection selection, long limit)
    {
        if (selection is not { First: 0, PreviewOnly: true, PreviewReference: false, WithPinnedReference: false,
                PreviousRevision: false, ReferenceSlot: null, AdoptInto: null, AdoptTargets: null }
            || ReadStoryboard(owner) is not { ScopeId: { } scope } board
            || CurrentComicPin(owner) is not { MessageId: { } pinId, CharacterReferenceDigest: { } pinDigest,
                SwitchedToUncensored: false } pin
            || NumberedScene(board, selection.Second) is not { } target
            || CaptureAdoptedStoryboardStartPreview(owner, board, target, limit, out var image) is not { } adopted
            || image is not { MediaType: "image/png", MediaJobId: { } job, SizeBytes: > 0 and <= MaximumBytes })
            return null;
        var source = new Source(selection.Second, target.Title, target.RevisionId, image.Id, image.FileName,
            image.LocalPath, job, image.SizeBytes, adopted.Anchor.Sha256, RenderRowId: adopted.ReplyId, RequestRowId: adopted.RequestId);
        return new(owner.Id, scope, board.ReopenedById, pinId, pin.CharacterReferenceIndex, pinDigest,
            source, null, adopted);
    }

    internal static bool MatchesSavedAdoptedStart(Conversation owner, Conversation? saved,
        Selection selection, long limit, Pair expected) =>
        selection.PreviewAdoptedStart && expected.AdoptedStart is not null
        && saved is not null && saved.Id == owner.Id
        && expected == Capture(owner, selection, limit) && expected == Capture(saved, selection, limit);

    private static Pair? CaptureNumberedPair(Conversation owner, Selection selection, long limit)
    {
        if (selection is not { ReferenceSlot: int slot, First: 0, WithPinnedReference: true,
                PreviewOnly: false, PreviewReference: false, PreviousRevision: false }
            || owner.ParentConversationId is not null || owner.ParentMessageId is not null
            || CaptureReferencePreview(owner, new(0, slot, PreviewOnly: true, PreviewReference: true), limit) is not { } reference
            || CurrentComicPin(owner) is not { SwitchedToUncensored: false }
            || Capture(owner, new(0, selection.Second, PreviewOnly: true), limit) is not { } still
            || still.First.JobId is not { } job) return null;

        var records = owner.Messages.Where(row => string.Equals(row.MediaJobId, job,
            StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (records is not [var render] || render.Role != "assistant" || !IsOwnedBy(owner, render)
            || render.CharacterReferenceAction != Render || render.CharacterStoryScopeId != still.Scope
            || render.IsError || render.IsStreaming || render.SwitchedToUncensored || render.TextInterruption is not null
            || !LocalStoryboardRenderArchive.IsCanonicalId(render.MessageId)
            || owner.Messages.Count(row => string.Equals(row.MessageId, render.MessageId, StringComparison.OrdinalIgnoreCase)) != 1)
            return null;

        return still with { First = reference.First, Second = still.First with { RenderRowId = render.MessageId } };
    }

    internal static bool MatchesSavedNumberedComparison(Conversation owner, Conversation? saved,
        Selection selection, long limit, Pair expected) =>
        selection.ReferenceSlot is not null && saved is not null && saved.Id == owner.Id
        && expected == Capture(owner, selection, limit) && expected == Capture(saved, selection, limit);

    private static Pair? CaptureVersions(Conversation owner, Selection selection, long limit)
    {
        if (owner.IsIncognito || owner.ParentConversationId is not null || owner.ParentMessageId is not null
            || selection.First != 0 || selection.PreviewOnly || selection.PreviewReference || selection.WithPinnedReference
            || !LocalStoryboardRenderArchive.IsCanonicalId(owner.Id)
            || CapturePriorStoryboardSceneReview(owner, selection.Second) is not { } review
            || review is not { PreviousScene: { StillLineage: null, StillAnchor: null },
                CurrentScene: { StillLineage: null, StillAnchor: null } }
            || review.PreviousScene.Still == review.CurrentScene.Still
            || !UniqueId(review.PreviousScene.RevisionId) || !UniqueId(review.CurrentScene.RevisionId)
            || CurrentComicPin(owner) is not { MessageId: { } pinId, CharacterReferenceDigest: { } pinDigest } pin
            || !ReferenceEquals(pin, CurrentComicPin(review.Historical))
            || !ReferenceEquals(pin, owner.Messages.LastOrDefault(row => row.CharacterReferenceAction is Pin or Clear))
            || !UniqueId(pinId) || !IsDigest(pinDigest) || pin.SwitchedToUncensored
            || review.CurrentBoard.ScopeId is not { } scope
            || owner.Messages.Skip(review.CurrentMarker + 1).Any(row => row.CharacterReferenceAction is Edit or Render
                && row.CharacterStorySceneId == review.PreviousScene.RevisionId)
            || ReadDirect(review.Historical, review.PreviousScene, review.PreviousMarker, review.CurrentMarker) is not { } prior
            || ReadDirect(owner, review.CurrentScene, review.CurrentMarker, owner.Messages.Count) is not { } current
            || prior.Id == current.Id || prior.JobId == current.JobId
            || string.Equals(prior.Path, current.Path, StringComparison.OrdinalIgnoreCase)
            || string.Equals(prior.Sha256, current.Sha256, StringComparison.OrdinalIgnoreCase))
            return null;

        return new(owner.Id, scope, review.CurrentBoard.ReopenedById, pinId,
            pin.CharacterReferenceIndex, pinDigest, prior, current);

        bool UniqueId(string? id) => LocalStoryboardRenderArchive.IsCanonicalId(id)
            && owner.Messages.Count(message => string.Equals(message.MessageId, id, StringComparison.OrdinalIgnoreCase)) == 1;

        Source? ReadDirect(Conversation transcript, Scene scene, int opened, int end)
        {
            var (attachment, digest) = ChooseActiveStoryboardStill(transcript, limit, scene.RevisionId, scope);
            if (attachment is not { MediaType: "image/png", MediaJobId: { } job }
                || !LocalStoryboardRenderArchive.IsCanonicalId(attachment.Id) || !LocalStoryboardRenderArchive.IsCanonicalId(job)
                || attachment.SizeBytes is <= 0 or > MaximumBytes || attachment.SizeBytes > limit || !IsDigest(digest))
                return null;

            // Admission comes from the actual latest direct render, not an
            // attachment with a matching path on another reply or revision.
            var rows = owner.Messages.Where(row => row.Role == "assistant"
                && string.Equals(row.MediaJobId, job, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (rows is not [var render] || render.CharacterReferenceAction != Render
                || render.CharacterStoryScopeId != scope || render.CharacterStorySceneId != scene.RevisionId
                || render.IsError || render.IsStreaming || render.TextInterruption is not null || render.SwitchedToUncensored
                || render.CharacterReferenceDigest != digest || render.Attachments is not [var exact]
                || exact.Id != attachment.Id || exact.LocalPath != attachment.LocalPath
                || exact.FileName != attachment.FileName || exact.SizeBytes != attachment.SizeBytes
                || exact.MediaType != attachment.MediaType || exact.MediaJobId != job || !UniqueId(render.MessageId)) return null;
            int index = transcript.Messages.IndexOf(render);
            if (index <= opened + 1 || index >= end) return null;
            ChatMessage request = transcript.Messages[index - 1];
            if (request.CharacterReferenceAction != Edit || request.CharacterStorySceneId != scene.RevisionId
                || request.CharacterStoryScopeId != scope || request.IsError || request.IsStreaming
                || request.SwitchedToUncensored || request.TextInterruption is not null || !UniqueId(request.MessageId))
                return null;
            return new(selection.Second, scene.Title, scene.RevisionId, exact.Id, exact.FileName, exact.LocalPath,
                job, exact.SizeBytes, digest!, RenderRowId: render.MessageId, RequestRowId: request.MessageId);
        }
    }

    internal static bool MatchesSavedVersionComparison(Conversation owner, Conversation? saved,
        Selection selection, long limit, Pair expected) =>
        selection.PreviousRevision && saved is not null && saved.Id == owner.Id
        && expected == Capture(owner, selection, limit) && expected == Capture(saved, selection, limit);

    private static Pair? CaptureReferencePreview(Conversation owner, Selection selection, long limit)
    {
        if (owner.IsIncognito || !selection.PreviewOnly || selection.WithPinnedReference || selection.First != 0
            || selection.Second is < 1 or > MaximumReferenceSetCount || owner.Messages.Count > 10_000
            || !LocalStoryboardRenderArchive.IsCanonicalId(owner.Id)
            || CurrentComicPin(owner) is not { MessageId: { } pinId, CharacterReferenceDigest: { } primary } pin
            || !LocalStoryboardRenderArchive.IsCanonicalId(pinId) || !IsDigest(primary)
            || !ReferenceEquals(pin, owner.Messages.LastOrDefault(message => message.CharacterReferenceAction is Pin or Clear))
            || owner.Messages.Count(message => string.Equals(message.MessageId, pinId, StringComparison.OrdinalIgnoreCase)) != 1
            || !ReadReferenceReview(owner, limit).Rows.Any(row => row.Number == selection.Second))
            return null;

        var image = pin.Attachments[selection.Second - 1];
        string? digest = pin.CharacterReferenceDigests is { } digests ? digests[selection.Second - 1] : primary;
        if (!IsDigest(digest) || !LocalStoryboardRenderArchive.IsCanonicalId(image.Id)
            || SingleVideoStill([image], limit) is null || image.SizeBytes is <= 0 or > MaximumBytes)
            return null;
        var source = new Source(selection.Second, string.Empty, pinId, image.Id, image.FileName, image.LocalPath,
            image.MediaJobId, image.SizeBytes, digest!, IsReference: true, MediaType: image.MediaType);
        return new(owner.Id, string.Empty, null, pinId, pin.CharacterReferenceIndex, primary, source, null);
    }

    internal static bool MatchesSavedReferencePreview(Conversation owner, Conversation? saved,
        Selection selection, long limit, Pair expected) =>
        selection.PreviewReference && saved is not null && saved.Id == owner.Id
        && expected == Capture(owner, selection, limit) && expected == Capture(saved, selection, limit);

    // A copy must select a current scene, not either half of a comparison or
    // a pinned reference. The exact scoped still remains the official input.
    internal static ChatAttachment? MatchEditableStill(Conversation owner, Selection selection, long limit, Pair expected)
    {
        if (owner.IsIncognito || !selection.PreviewOnly || selection.PreviewReference || selection.PreviewAdoptedStart || selection.WithPinnedReference
            || expected.Second is not null || expected.First.IsReference || expected != Capture(owner, selection, limit)
            || owner.Messages.Count(message => string.Equals(message.MessageId, expected.PinId, StringComparison.OrdinalIgnoreCase)) != 1
            || !ReferenceEquals(CurrentComicPin(owner), owner.Messages.LastOrDefault(message => message.CharacterReferenceAction is Pin or Clear))
            || ReadStoryboard(owner) is not { } board || NumberedScene(board, selection.Second) is not { } scene)
            return null;
        var (declared, _) = ReadScopedStoryboardStillForPreview(owner, board, scene, limit);
        if (declared is null) return null;
        // The resolver supplies an immutable metadata copy, not the owning
        // attachment object. Bind back to its one exact recorded render row.
        ChatMessage[] records = owner.Messages.Where(message => message.Role == "assistant"
            && message.MediaJobId == expected.First.JobId).Take(2).ToArray();
        if (records is not [var record] || record.CharacterReferenceAction != Render
            || !IsOwnedBy(owner, record) || record.CharacterStoryScopeId != expected.Scope
            || !string.Equals(record.CharacterReferenceDigest, expected.First.Sha256, StringComparison.OrdinalIgnoreCase)
            || record.Attachments is not [var attachment]) return null;
        return attachment.Id == declared.Id && attachment.LocalPath == declared.LocalPath
            && attachment.FileName == declared.FileName && attachment.MediaType == declared.MediaType
            && attachment.SizeBytes == declared.SizeBytes && attachment.MediaJobId == declared.MediaJobId
            ? attachment : null;
    }

    internal static async Task<byte[]?> ReadVerifiedAsync(Source selected, string attachmentsRoot, string generatedImagesRoot,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string path = selected.Path;
        if (selected.Size is <= 0 or > MaximumBytes || !IsDigest(selected.Sha256)
            || !AllowsExtension(selected, Path.GetExtension(path))
            || !CharacterReferenceFileReview.IsOrdinaryManagedReference(new ChatAttachment { LocalPath = path },
                attachmentsRoot, generatedImagesRoot)) return null;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ReadVerifiedStreamAsync(selected, file, ct).ConfigureAwait(false);
    }

    internal sealed class HeldAdoptedStart(FileStream stream, byte[] bytes) : IDisposable
    {
        internal byte[] Bytes { get; } = bytes;
        public void Dispose() => stream.Dispose();
    }

    internal static async Task<HeldAdoptedStart?> ReadVerifiedAdoptedStartAsync(Pair reviewed,
        string generatedImagesRoot, Func<bool> ownsView, CancellationToken ct, Func<string, FileStream>? open = null)
    {
        if (!Current() || reviewed is not { AdoptedStart: { } adoption, Second: null,
                First: { MediaType: "image/png", IsReference: false } source }
            || source.Revision != adoption.Target.RevisionId || source.Id != adoption.Anchor.AttachmentId
            || source.JobId != adoption.Anchor.MediaJobId || source.RenderRowId != adoption.ReplyId
            || source.RequestRowId != adoption.RequestId || source.Sha256 != adoption.Anchor.Sha256
            || Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source.Path))) != adoption.Anchor.PathSha256
            || !Managed()) return null;

        FileStream? stream = null;
        try
        {
            if (!Current()) return null;
            stream = (open ?? StoryNarrationWav.OpenOrdinaryWindowsStageRead)(source.Path);
            if (!Current() || await ReadVerifiedStreamAsync(source, stream, ct) is not { } bytes
                || !PaRuX.Server.LocalPngEnvelope.IsCompleteWithValidChecksums(bytes, MaximumBytes, ct)
                || !Current() || !Managed()) return null;
            var held = new HeldAdoptedStart(stream, bytes);
            stream = null;
            return held;
        }
        finally { stream?.Dispose(); }

        bool Current() => !ct.IsCancellationRequested && ownsView();
        bool Managed() => AllowsExtension(source, Path.GetExtension(source.Path))
            && CharacterReferenceFileReview.IsOrdinaryManagedReference(new ChatAttachment { LocalPath = source.Path },
                generatedImagesRoot, generatedImagesRoot);
    }

    internal sealed class HeldVersionPair(FileStream previous, FileStream current, byte[] priorBytes, byte[] currentBytes)
        : IDisposable
    {
        internal byte[] Previous { get; } = priorBytes;
        internal byte[] Current { get; } = currentBytes;

        public void Dispose()
        {
            try { previous.Dispose(); }
            finally { current.Dispose(); }
        }
    }

    internal static async Task<HeldVersionPair?> ReadVerifiedVersionsAsync(Pair selected, string generatedImagesRoot,
        Func<bool> ownsView, CancellationToken ct, Func<string, FileStream>? open = null)
    {
        if (!Current() || selected.Second is not { RenderRowId: not null, RequestRowId: not null } current
            || selected.First is not { RenderRowId: not null, RequestRowId: not null } prior
            || prior.IsReference || current.IsReference || prior.Revision == current.Revision
            || !Managed(prior) || !Managed(current)) return null;

        FileStream? first = null, second = null;
        try
        {
            if (!Current()) return null;
            first = (open ?? StoryNarrationWav.OpenOrdinaryWindowsStageRead)(prior.Path);
            if (!Current() || await ReadVerifiedStreamAsync(prior, first, ct) is not { } before
                || !PaRuX.Server.LocalPngEnvelope.IsCompleteWithValidChecksums(before, MaximumBytes, ct)
                || !Current() || !Managed(current)) return null;
            second = (open ?? StoryNarrationWav.OpenOrdinaryWindowsStageRead)(current.Path);
            if (!Current() || await ReadVerifiedStreamAsync(current, second, ct) is not { } after
                || !PaRuX.Server.LocalPngEnvelope.IsCompleteWithValidChecksums(after, MaximumBytes, ct)
                || !Current() || !Managed(prior) || !Managed(current)) return null;
            var held = new HeldVersionPair(first, second, before, after);
            first = second = null;
            return held;
        }
        finally
        {
            try { first?.Dispose(); }
            finally { second?.Dispose(); }
        }

        bool Current() => !ct.IsCancellationRequested && ownsView();
        bool Managed(Source source) => source.MediaType == "image/png" && AllowsExtension(source, Path.GetExtension(source.Path))
            && CharacterReferenceFileReview.IsOrdinaryManagedReference(new ChatAttachment { LocalPath = source.Path },
                generatedImagesRoot, generatedImagesRoot);
    }

    internal static async Task<byte[]?> ReadVerifiedStreamAsync(Source selected, FileStream file, CancellationToken ct)
    {
        if (selected.Size is <= 0 or > MaximumBytes || !IsDigest(selected.Sha256)) return null;
        if (file.Length != selected.Size) return null;
        var bytes = new byte[(int)selected.Size];
        await file.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (await file.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0 || file.Length != selected.Size
            || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(selected.Sha256))
            || ReadDimensions(selected, bytes) is null) return null;
        ct.ThrowIfCancellationRequested();
        return bytes;
    }
    private static bool AllowsExtension(Source selected, string extension) => selected.MediaType.ToLowerInvariant() switch
    {
        "image/png" => extension.Equals(".png", StringComparison.OrdinalIgnoreCase),
        "image/jpeg" when selected.IsReference => extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase),
        "image/webp" when selected.IsReference => extension.Equals(".webp", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    internal static (int Width, int Height)? ReadDimensions(Source selected, byte[] bytes)
    {
        string mime = selected.MediaType.ToLowerInvariant();
        if (mime == "image/png" && !IsPinnedImageEditOutput(bytes, mime)) return null;
        if (mime != "image/png" && !selected.IsReference) return null;
        if (VideoStartImageHeader.TryReadInfo(bytes) is not { } image || mime != "image/" + image.Format
            || !ChatImageCropGeometry.IsSupportedSize(image.Width, image.Height)) return null;
        return (image.Width, image.Height);
    }
}
