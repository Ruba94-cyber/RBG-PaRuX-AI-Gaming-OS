using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class WorkflowStepEditor
{
    // The Core remains authoritative. Match its existing limits for inline feedback.
    internal const int MaximumSteps = 64;
    internal const int MaximumGoalCharacters = WorkflowRunExpansion.MaximumGoalCharacters;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // JSON can replace an unmatched surrogate. Save and both queue paths must
    // send the reviewed text without replacing any characters, or send nothing.
    private static bool CanEncodeLiteralText(string input)
    {
        try { _ = StrictUtf8.GetByteCount(input); return true; }
        catch (EncoderFallbackException) { return false; }
    }

    /// <summary>Validate the exact literal edit before the text box inserts the run-input marker.</summary>
    internal static bool CanInsertRunInput(string goal, int start, int length)
    {
        if (start < 0 || length < 0 || start > goal.Length || length > goal.Length - start
            || goal.Length - length > MaximumGoalCharacters - WorkflowRunExpansion.InputPlaceholder.Length)
            return false;
        string edited = goal[..start] + WorkflowRunExpansion.InputPlaceholder + goal[(start + length)..];
        return CanEncodeLiteralText(edited);
    }

    internal sealed record DraftGoalSample(string Goal, int Substitutions);

    // Check one editable goal using the same literal expansion and size rules as Core.
    // The sample is separate from the draft and is never part of a save or queue request.
    internal static DraftGoalSample? PreviewDraftGoal(string goal, string? sample)
    {
        if (goal.Length > MaximumGoalCharacters || string.IsNullOrWhiteSpace(goal) || !CanEncodeLiteralText(goal))
            return null;
        try
        {
            string input = WorkflowRunExpansion.NormalizeInput(sample);
            if (!CanEncodeLiteralText(input)) return null;
            string expanded = WorkflowRunExpansion.ExpandGoal(goal, input, out int substitutions);
            return string.IsNullOrWhiteSpace(expanded) ? null : new(expanded, substitutions);
        }
        catch (System.IO.InvalidDataException) { return null; }
    }

    internal static List<WorkflowStepTemplate> Copy(IEnumerable<WorkflowStepTemplate> source) =>
        source.Select(step => new WorkflowStepTemplate
        {
            Name = step.Name, Goal = step.Goal, Role = step.Role,
            DependsOnStepIndexes = new List<int>(step.DependsOnStepIndexes)
        }).ToList();

    internal sealed class StarterReplacement
    {
        private List<WorkflowStepTemplate>? _prior;
        private readonly WorkflowStepTemplate[] _appliedCards;
        private readonly List<WorkflowStepTemplate> _appliedFields;

        internal StarterReplacement(IReadOnlyList<WorkflowStepTemplate> prior,
            IReadOnlyList<WorkflowStepTemplate> applied)
        {
            _prior = Copy(prior);
            _appliedCards = applied.ToArray();
            _appliedFields = Copy(applied);
        }

        internal bool CanUndo(IReadOnlyList<WorkflowStepTemplate> draft)
        {
            if (_prior is null) return false;
            if (draft.SequenceEqual(_appliedCards, ReferenceEqualityComparer.Instance)
                && HasCanonicalEdges(draft) && SameStarterFields(draft, _appliedFields)) return true;
            _prior = null;
            return false;
        }

        internal List<WorkflowStepTemplate>? TryUndo(IReadOnlyList<WorkflowStepTemplate> draft)
        {
            if (!CanUndo(draft)) return null;
            var prior = _prior;
            _prior = null;
            return prior;
        }
    }

    internal static (List<WorkflowStepTemplate> Draft, StarterReplacement Undo)? ReplaceWithStarter(
        IReadOnlyList<WorkflowStepTemplate> draft, IReadOnlyList<WorkflowStepTemplate> starter)
    {
        // Blank/incomplete user steps are still valuable draft text. Only require
        // their graph shape here; the existing Save validation stays independent.
        if (!HasCanonicalEdges(draft) || !HasCanonicalEdges(starter)
            || !HasBoundedSavedSteps(starter) || SameStarterFields(draft, starter)) return null;

        var applied = Copy(starter);
        return (applied, new(draft, applied));
    }

    private static bool SameStarterFields(IReadOnlyList<WorkflowStepTemplate> a, IReadOnlyList<WorkflowStepTemplate> b) =>
        a.Count == b.Count && a.Select((step, i) => step.Name == b[i].Name && step.Goal == b[i].Goal
            && step.Role == b[i].Role && step.DependsOnStepIndexes.SequenceEqual(b[i].DependsOnStepIndexes)).All(same => same);

    internal static string StepLabel(WorkflowStepTemplate step, int index, bool italian)
    {
        string number = (italian ? "Passaggio " : "Step ") + (index + 1);
        string? title = step.Name?.Trim();
        return string.IsNullOrEmpty(title) ? number : number + ": " + title;
    }

    internal static IReadOnlyList<string> EditableDraftRoles { get; } =
        Array.AsReadOnly(new[] { "planner", "research", "documentation", "review", "coding", "testing" });

    private static bool IsEditableDraftRole(string? role) =>
        role is null || EditableDraftRoles.Contains(role, StringComparer.Ordinal);

    internal sealed record DraftRoleRow(int Index, string? Before);

    internal static ReviewedDraftRoleRange? ReviewDraftRoleRange(IReadOnlyList<WorkflowStepTemplate> steps,
        int first, int last, string? role, long epoch)
    {
        if (first < 0 || last < first || last >= steps.Count || !IsEditableDraftRole(role)
            || !HasCanonicalEdges(steps))
            return null;
        var selected = Enumerable.Range(first, last - first + 1).Select(index =>
            new DraftRoleRow(index, steps[index].Role)).ToArray();
        if (selected.Any(row => !IsEditableDraftRole(row.Before))) return null;
        var changed = selected.Where(row => row.Before != role).ToArray();
        return changed.Length == 0 ? null : new(steps, selected, changed, role, epoch);
    }

    internal sealed class ReviewedDraftRoleRange
    {
        private readonly ReconnectDraftEdges _graph;
        private readonly DraftRoleRow[] _selected;
        private readonly long _epoch;
        private bool _applied;
        internal IReadOnlyList<DraftRoleRow> Changes { get; }
        internal string? Role { get; }

        internal ReviewedDraftRoleRange(IReadOnlyList<WorkflowStepTemplate> steps, DraftRoleRow[] selected,
            DraftRoleRow[] changes, string? role, long epoch)
        {
            _graph = new(steps);
            _selected = selected;
            Changes = Array.AsReadOnly(changes);
            Role = role;
            _epoch = epoch;
        }

        internal DraftRoleUndo? TryApply(IReadOnlyList<WorkflowStepTemplate> steps, bool ownsEditor, long epoch)
        {
            if (_applied || !ownsEditor || _epoch != epoch || !_graph.Matches(steps)
                || _selected.Any(row => steps[row.Index].Role != row.Before)) return null;
            foreach (var row in Changes) steps[row.Index].Role = Role;
            _applied = true;
            return new(steps, Changes, Role);
        }
    }

    internal sealed class DraftRoleUndo
    {
        private readonly WorkflowStepTemplate[] _cards;
        private readonly IReadOnlyList<DraftRoleRow> _rows;
        private readonly string? _appliedRole;
        private bool _restored;
        internal int FirstChanged => _rows[0].Index;

        internal DraftRoleUndo(IReadOnlyList<WorkflowStepTemplate> steps, IReadOnlyList<DraftRoleRow> rows, string? appliedRole)
        {
            _cards = steps.ToArray();
            _rows = rows;
            _appliedRole = appliedRole;
        }

        internal bool CanUndo(IReadOnlyList<WorkflowStepTemplate> steps) => !_restored
            && steps.SequenceEqual(_cards, ReferenceEqualityComparer.Instance)
            && _rows.All(row => steps[row.Index].Role == _appliedRole);

        internal bool TryUndo(IReadOnlyList<WorkflowStepTemplate> steps)
        {
            if (!CanUndo(steps)) return false;
            foreach (var row in _rows) steps[row.Index].Role = row.Before;
            _restored = true;
            return true;
        }
    }

    // A role is the draft's request, not a resolved provider or model.
    internal static string? ReviewDraftRoles(IReadOnlyList<WorkflowStepTemplate> steps, bool italian)
    {
        if (steps.Count is < 1 or > MaximumSteps) return null;

        var rows = new List<string>(steps.Count);
        var reviewedCards = new HashSet<WorkflowStepTemplate>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not { Name: { } name } step || !reviewedCards.Add(step)
                || !ValidDraftRoleReviewLabel(name)
                || (step.Role is { } role && !ValidDraftRoleReviewLabel(role)))
                return null;

            string requested = string.IsNullOrEmpty(step.Role)
                ? (italian ? "ruolo predefinito" : "default role")
                : step.Role;
            rows.Add(StepLabel(step, i, italian) + " — " + requested);
        }
        return string.Join("\n", rows);
    }

    private static bool HasReviewLabelControl(string text) =>
        text.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is
            System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
            or System.Globalization.UnicodeCategory.ParagraphSeparator);

    private static bool ValidDraftRoleReviewLabel(string text) => text.Length <= 256 && CanEncodeLiteralText(text)
        && !HasReviewLabelControl(text);

    // Keep an authored label on one review line. Ordinary labels and literal
    // multiline goal text retain their existing presentation.
    private static string EscapeReviewHeader(string value) =>
        HasReviewLabelControl(value) ? System.Text.Json.JsonSerializer.Serialize(value) : value;

    // A snapshot preview is literal text, never an editable draft or a rendered prompt.
    internal static string? InspectSavedSteps(IReadOnlyList<WorkflowStepTemplate>? steps, bool italian)
    {
        if (steps is null || !HasBoundedSavedSteps(steps, allowLegacyRunDuplicates: true)) return null;

        string StepNumber(int index) => (italian ? "Passaggio " : "Step ") + (index + 1);
        var text = new StringBuilder();
        for (int i = 0; i < steps.Count; i++)
        {
            WorkflowStepTemplate step = steps[i];
            if (!CanEncodeLiteralText(step.Name) || !CanEncodeLiteralText(step.Goal)
                || (step.Role is { } role && !CanEncodeLiteralText(role))) return null;
            if (i > 0) text.AppendLine().AppendLine();
            text.Append(StepNumber(i)).Append(": ").AppendLine(EscapeReviewHeader(step.Name));
            text.Append(italian ? "Ruolo agente: " : "Agent role: ")
                .AppendLine(string.IsNullOrEmpty(step.Role) ? (italian ? "Predefinito" : "Default") : EscapeReviewHeader(step.Role));
            var savedDependencies = step.DependsOnStepIndexes;
            int[] effectiveDependencies = savedDependencies.Distinct().ToArray();
            bool hasLegacyRepeats = effectiveDependencies.Length != savedDependencies.Count;
            text.Append(hasLegacyRepeats
                    ? (italian ? "Dipendenze salvate (con ripetizioni): " : "Saved dependencies (with repeats): ")
                    : (italian ? "Dipende da: " : "Depends on: "))
                .AppendLine(savedDependencies.Count == 0 ? (italian ? "Nessuno" : "None") :
                    string.Join(", ", savedDependencies.Select(StepNumber)));
            if (hasLegacyRepeats)
                text.Append(italian ? "Ordine effettivo (ripetizioni ignorate): " : "Effective order (repeats ignored): ")
                    .AppendLine(string.Join(", ", effectiveDependencies.Select(StepNumber)));
            text.AppendLine(italian ? "Obiettivo salvato:" : "Saved goal:").Append(step.Goal);
        }
        return text.ToString();
    }

    // Versions do not have stable step IDs. Compare by saved position rather
    // than guessing whether an item was edited, inserted or moved.
    internal static string? CompareSavedVersions(WorkflowDto newer, WorkflowDto previous, bool italian,
        bool showValues = false) =>
        Guid.TryParseExact(newer.Id, "N", out var nextId) && nextId != Guid.Empty
        && Guid.TryParseExact(previous.Id, "N", out var priorId) && priorId != Guid.Empty && nextId != priorId
        && string.Equals(newer.PreviousVersionId, previous.Id, StringComparison.Ordinal)
        && previous.VersionNumber is >= 1 and < int.MaxValue && newer.VersionNumber == previous.VersionNumber + 1
            ? CompareVerifiedVersions(newer, previous, italian, showValues) : null;

    internal static IReadOnlyList<WorkflowDto> ComparablePreviousVersions(IReadOnlyList<WorkflowDto> snapshot,
        WorkflowDto newer) => FindPreviousVersions(snapshot, newer, requireHead: false)
            .OrderByDescending(v => v.VersionNumber).ToArray();

    internal static string? CompareSavedAncestorVersions(IReadOnlyList<WorkflowDto> snapshot, WorkflowDto newer,
        WorkflowDto previous, bool italian, bool showValues = false) =>
        FindPreviousVersions(snapshot, newer, requireHead: false).Contains(previous)
            ? CompareVerifiedVersions(newer, previous, italian, showValues) : null;

    private static string? CompareVerifiedVersions(WorkflowDto newer, WorkflowDto previous, bool italian, bool showValues)
    {
        if (newer.Steps is not { } after || previous.Steps is not { } before
            || !HasBoundedSavedSteps(before, allowLegacyRunDuplicates: true)
            || !HasBoundedSavedSteps(after))
            return null;

        string T(string en, string it) => italian ? it : en;
        var text = new StringBuilder(T(
            "Compared by saved position. Moved steps may affect more than one position.",
            "Confronto per posizione salvata. Uno spostamento può cambiare più posizioni."));
        const int maximumDetailCharacters = 32_768;
        const int maximumFieldCharacters = 4_096;
        var values = new StringBuilder();
        bool omittedValues = false;
        void AddValue(string label, string? oldValue, string? newValue,
            bool oldStepExists = true, bool newStepExists = true)
        {
            if (!showValues) return;
            if (oldValue?.Length > maximumFieldCharacters || newValue?.Length > maximumFieldCharacters
                || (oldValue != null && !CanEncodeLiteralText(oldValue))
                || (newValue != null && !CanEncodeLiteralText(newValue)))
            {
                omittedValues = true;
                return;
            }

            // JSON string literals keep whitespace, empty/missing and line breaks unambiguous in plain text.
            string Render(string? value, bool stepExists) => stepExists
                ? System.Text.Json.JsonSerializer.Serialize(value)
                : T("[no step]", "[nessun passaggio]");
            string pair = label + Environment.NewLine
                + T("  Previous: ", "  Precedente: ") + Render(oldValue, oldStepExists) + Environment.NewLine
                + T("  Newer: ", "  Più recente: ") + Render(newValue, newStepExists);
            if (values.Length + pair.Length + Environment.NewLine.Length > maximumDetailCharacters)
            {
                omittedValues = true;
                return;
            }
            values.AppendLine().Append(pair);
        }

        if (!string.Equals(newer.Name, previous.Name, StringComparison.Ordinal))
        {
            text.AppendLine().Append(T("Workflow name changed.", "Nome del workflow modificato."));
            AddValue(T("Workflow name", "Nome del workflow"), previous.Name, newer.Name);
        }
        if (!string.Equals(newer.Description, previous.Description, StringComparison.Ordinal))
        {
            text.AppendLine().Append(T("Description changed.", "Descrizione modificata."));
            AddValue(T("Description", "Descrizione"), previous.Description, newer.Description);
        }

        ulong[] previousPrerequisites = SavedPrerequisiteMasks(before);
        ulong[] newerPrerequisites = SavedPrerequisiteMasks(after);
        ulong changedSteps = 0;
        for (int i = 0; i < Math.Min(before.Count, after.Count); i++)
            if (!SameSavedText(before[i], after[i])
                || !SameEffectiveInputs(before[i], after[i]))
                changedSteps |= 1UL << i;

        int reported = text.Length;
        for (int i = 0; i < Math.Max(before.Count, after.Count); i++)
        {
            string position = T("Step ", "Passaggio ") + (i + 1);
            string? summary = null;
            string? unchangedReferenceNotice = null;
            string? unchangedWiringNotice = null;
            string? indirectPrerequisiteNotice = null;
            if (i >= before.Count || i >= after.Count)
            {
                bool newStepExists = i < after.Count;
                summary = newStepExists
                    ? T("Only in the newer version", "Solo nella versione più recente")
                    : T("Only in the previous version", "Solo nella versione precedente");
                if (showValues)
                {
                    WorkflowStepTemplate step = newStepExists ? after[i] : before[i];
                    void AddUnmatchedField(string field, string? value) =>
                        AddValue(position + " · " + field, newStepExists ? null : value,
                            newStepExists ? value : null, oldStepExists: !newStepExists, newStepExists: newStepExists);
                    AddUnmatchedField(T("name", "nome"), step.Name);
                    AddUnmatchedField(T("goal", "obiettivo"), step.Goal);
                    AddUnmatchedField(T("role", "ruolo"), step.Role);
                    AddUnmatchedField(T("dependency positions or order", "posizioni o ordine delle dipendenze"),
                        FormatDependencies(step));
                }
            }
            else
            {
                var fields = new List<string>(4);
                void AddChangedField(string field, string? oldValue, string? newValue)
                {
                    if (string.Equals(oldValue, newValue, StringComparison.Ordinal)) return;
                    fields.Add(field);
                    AddValue(position + " · " + field, oldValue, newValue);
                }

                AddChangedField(T("name", "nome"), before[i].Name, after[i].Name);
                AddChangedField(T("goal", "obiettivo"), before[i].Goal, after[i].Goal);
                AddChangedField(T("role", "ruolo"), before[i].Role, after[i].Role);
                bool sameEffectiveInputs = SameEffectiveInputs(before[i], after[i]);
                if (!before[i].DependsOnStepIndexes.SequenceEqual(after[i].DependsOnStepIndexes))
                {
                    string field = sameEffectiveInputs
                        ? T("saved input repetitions changed; effective order unchanged",
                            "ripetizioni degli input salvati modificate; ordine effettivo invariato")
                        : T("dependency positions or order", "posizioni o ordine delle dipendenze");
                    fields.Add(field);
                    if (showValues)
                        AddValue(position + " · " + field,
                            FormatDependencies(before[i]), FormatDependencies(after[i]));
                }
                if (sameEffectiveInputs)
                {
                    // Compare saved positional structure, not runtime outputs
                    // or persistent step identity.
                    unchangedReferenceNotice = DescribeChangedInputTargets(after[i].DependsOnStepIndexes.Distinct(),
                        target => !SameSavedText(before[target], after[target]), T(
                            "dependency positions and order unchanged; saved text changed at input steps: ",
                            "posizioni e ordine delle dipendenze invariati; testo salvato modificato nei passaggi di input: "));
                    unchangedWiringNotice = DescribeChangedInputTargets(after[i].DependsOnStepIndexes.Distinct(),
                        target => !SameEffectiveInputs(before[target], after[target]), T(
                            "dependency positions and order unchanged; input steps changed their own dependency positions or order: ",
                            "posizioni e ordine delle dipendenze invariati; i passaggi di input hanno cambiato le proprie posizioni o il proprio ordine delle dipendenze: "));
                    ulong indirectChanges = (previousPrerequisites[i] | newerPrerequisites[i]) & changedSteps;
                    foreach (int direct in after[i].DependsOnStepIndexes)
                        indirectChanges &= ~(1UL << direct);
                    if (indirectChanges != 0)
                        indirectPrerequisiteNotice = DescribeChangedInputTargets(Enumerable.Range(0, i),
                            target => (indirectChanges & (1UL << target)) != 0, T(
                                "direct input positions and order unchanged; saved text or wiring changed at indirect prerequisites: ",
                                "posizioni e ordine degli input diretti invariati; testo salvato o dipendenze modificati nei prerequisiti indiretti: "));
                }
                if (fields.Count > 0) summary = string.Join(", ", fields);
            }
            if (summary != null)
                text.AppendLine().Append(position).Append(": ").Append(summary);
            if (i < before.Count && i < after.Count)
            {
                ulong directPositions = 0;
                foreach (int index in before[i].DependsOnStepIndexes) directPositions |= 1UL << index;
                foreach (int index in after[i].DependsOnStepIndexes) directPositions |= 1UL << index;
                // Describe saved positional reachability only. Exclude inputs
                // directly consumed in either version; their changes are listed separately.
                ulong gained = newerPrerequisites[i] & ~previousPrerequisites[i] & ~directPositions;
                ulong lost = previousPrerequisites[i] & ~newerPrerequisites[i] & ~directPositions;
                AppendChangedReachability(gained, T(
                    "newly reachable indirect prerequisite positions: ",
                    "posizioni dei prerequisiti indiretti ora raggiungibili: "));
                AppendChangedReachability(lost, T(
                    "no longer reachable indirect prerequisite positions: ",
                    "posizioni dei prerequisiti indiretti non più raggiungibili: "));

                void AppendChangedReachability(ulong mask, string label)
                {
                    if (mask == 0) return;
                    string? notice = DescribeChangedInputTargets(Enumerable.Range(0, i),
                        index => (mask & (1UL << index)) != 0, label);
                    if (notice is not null)
                        text.AppendLine().Append(position).Append(": ").Append(notice);
                }
            }
            // Work strictly from saved goals: never expand input, show its
            // contents, or imply any effect on a run. Show changed literal use
            // in the default comparison without revealing either goal.
            int? previousMarkers = i < before.Count ? WorkflowRunExpansion.CountInputPlaceholders(before[i].Goal) : null;
            int? newerMarkers = i < after.Count ? WorkflowRunExpansion.CountInputPlaceholders(after[i].Goal) : null;
            if (previousMarkers != newerMarkers && (previousMarkers > 0 || newerMarkers > 0))
            {
                string MissingOrCount(int? count) => count?.ToString() ?? T("[no step]", "[nessun passaggio]");
                text.AppendLine().Append(position).Append(T(": shared-input markers in the saved goal: ",
                        ": segnaposto per l’input condiviso nell’obiettivo salvato: "))
                    .Append(MissingOrCount(previousMarkers)).Append(" → ").Append(MissingOrCount(newerMarkers)).Append('.');
            }
            if (unchangedReferenceNotice != null)
                text.AppendLine().Append(position).Append(": ").Append(unchangedReferenceNotice);
            if (unchangedWiringNotice != null)
                text.AppendLine().Append(position).Append(": ").Append(unchangedWiringNotice);
            if (indirectPrerequisiteNotice != null)
                text.AppendLine().Append(position).Append(": ").Append(indirectPrerequisiteNotice);
        }
        if (text.Length == reported)
            text.AppendLine().Append(T("No step fields changed.", "Nessun campo dei passaggi è cambiato."));
        if (values.Length > 0)
            text.AppendLine().AppendLine().Append(T(
                "Changed values by saved position (quoted and escaped; null means not set):",
                "Valori modificati per posizione salvata (tra virgolette e con escape; null indica un valore non impostato):"))
                .Append(values);
        if (omittedValues)
            text.AppendLine().AppendLine().Append(T(
                "Some value pairs could not be shown safely within the comparison limits. Inspect each saved version to review its steps.",
                "Alcune coppie di valori non possono essere mostrate in sicurezza entro i limiti del confronto. Ispeziona ogni versione salvata per controllarne i passaggi."));
        return text.ToString();

        string? DescribeChangedInputTargets(IEnumerable<int> targets, Func<int, bool> changed, string prefix)
        {
            int[] changedTargets = targets.Where(changed).ToArray();
            if (changedTargets.Length == 0) return null;
            const int shownTargets = 8;
            string numbers = string.Join(", ", changedTargets.Take(shownTargets).Select(index => index + 1));
            if (changedTargets.Length > shownTargets)
                numbers += T(" and ", " e ") + (changedTargets.Length - shownTargets) + T(" more", " altri");
            return prefix + numbers + ".";
        }

        // A validated workflow has at most 64 positions, all inputs point
        // backward, and a shared prerequisite must appear only once.
        static ulong[] SavedPrerequisiteMasks(IReadOnlyList<WorkflowStepTemplate> steps)
        {
            var masks = new ulong[steps.Count];
            for (int i = 0; i < steps.Count; i++)
                foreach (int direct in steps[i].DependsOnStepIndexes)
                    masks[i] |= (1UL << direct) | masks[direct];
            return masks;
        }

        static bool SameSavedText(WorkflowStepTemplate first, WorkflowStepTemplate second) =>
            string.Equals(first.Name, second.Name, StringComparison.Ordinal)
            && string.Equals(first.Goal, second.Goal, StringComparison.Ordinal)
            && string.Equals(first.Role, second.Role, StringComparison.Ordinal);

        // Older saved templates can repeat inputs. Core keeps first occurrences
        // in order; record raw changes without treating repeat cleanup as rewiring.
        static bool SameEffectiveInputs(WorkflowStepTemplate first, WorkflowStepTemplate second) =>
            first.DependsOnStepIndexes.Distinct().SequenceEqual(second.DependsOnStepIndexes.Distinct());

        static string FormatDependencies(WorkflowStepTemplate step) =>
            "[" + string.Join(", ", step.DependsOnStepIndexes.Select(index => index + 1)) + "]";
    }

    internal static bool HasBoundedSavedSteps(IReadOnlyList<WorkflowStepTemplate> steps, bool allowLegacyRunDuplicates = false)
    {
        if (steps.Count is < 1 or > MaximumSteps) return false;
        const int maximumLabelLength = 4096;
        for (int i = 0; i < steps.Count; i++)
        {
            WorkflowStepTemplate step = steps[i];
            if (step is null || step.Name is null || step.Name.Length > maximumLabelLength ||
                step.Role is { Length: > maximumLabelLength } ||
                string.IsNullOrWhiteSpace(step.Goal) || step.Goal.Length > MaximumGoalCharacters ||
                !ValidRunDependencies(step.DependsOnStepIndexes, i) ||
                (!allowLegacyRunDuplicates && (step.DependsOnStepIndexes.Count > i ||
                    step.DependsOnStepIndexes.Distinct().Count() != step.DependsOnStepIndexes.Count)))
                return false;
        }

        return true;
    }

    // The Core normalizes legacy duplicate edges in first-occurrence order; every
    // dependency in the saved graph must still refer to a preceding step.
    // Bound the raw legacy list before scanning it, even when all entries repeat.
    private static bool ValidRunDependencies(List<int>? dependencies, int stepIndex) =>
        dependencies is { Count: <= MaximumSteps } && dependencies.All(index => index >= 0 && index < stepIndex);

    // A restoration only seeds an editable draft whose parent stays the current head.
    // Use exact snapshot objects and verify every edge from that head; do not guess
    // across a missing version, another family, or a branched snapshot.
    internal static IReadOnlySet<WorkflowDto> RestorablePreviousVersions(IReadOnlyList<WorkflowDto> snapshot,
        WorkflowDto head) => FindPreviousVersions(snapshot, head, requireHead: true);

    private static IReadOnlySet<WorkflowDto> FindPreviousVersions(IReadOnlyList<WorkflowDto> snapshot,
        WorkflowDto head, bool requireHead)
    {
        var restorable = new HashSet<WorkflowDto>(ReferenceEqualityComparer.Instance);
        if (!ValidIdentity(head) || head.VersionNumber <= 1 || (requireHead && head.VersionNumber == int.MaxValue))
            return restorable;

        var rows = new Dictionary<string, WorkflowDto?>(StringComparer.OrdinalIgnoreCase);
        var successors = new Dictionary<string, WorkflowDto?>(StringComparer.OrdinalIgnoreCase);
        foreach (WorkflowDto? row in snapshot)
        {
            if (row?.Id is null) return restorable;
            if (!rows.TryAdd(row.Id, row)) rows[row.Id] = null;
            if (row.PreviousVersionId is { Length: > 0 } parent && !successors.TryAdd(parent, row))
                successors[parent] = null;
        }
        if (!rows.TryGetValue(head.Id, out var recordedHead) || !ReferenceEquals(recordedHead, head)
            || (requireHead && successors.ContainsKey(head.Id)))
            return restorable;

        var child = head;
        while (child.VersionNumber > 1 && child.PreviousVersionId is { Length: 32 } parentId
            && rows.TryGetValue(parentId, out var predecessor) && predecessor is not null
            && string.Equals(predecessor.Id, parentId, StringComparison.Ordinal)
            && ValidIdentity(predecessor) && predecessor.VersionNumber == child.VersionNumber - 1
            && successors.TryGetValue(predecessor.Id, out var onlyChild) && ReferenceEquals(onlyChild, child))
        {
            if (predecessor.Steps is { } steps && HasBoundedSavedSteps(steps, allowLegacyRunDuplicates: !requireHead))
                restorable.Add(predecessor);
            child = predecessor;
        }
        return restorable;

        static bool ValidIdentity(WorkflowDto row) => Guid.TryParseExact(row.Id, "N", out var id) && id != Guid.Empty;
    }

    internal static bool CanRestorePreviousSteps(IReadOnlyList<WorkflowDto> snapshot, WorkflowDto head, WorkflowDto source) =>
        RestorablePreviousVersions(snapshot, head).Contains(source);

    // Copy template fields only. An independent draft cannot inherit lineage,
    // a task ID or an execution receipt from the original saved version.
    internal static List<WorkflowStepTemplate>? CopySavedStepsAsNewDraft(WorkflowDto source) =>
        Guid.TryParseExact(source.Id, "N", out var id) && id != Guid.Empty
        && source.VersionNumber > 0 && source.Steps is { } steps && HasBoundedSavedSteps(steps)
            ? Copy(steps) : null;

    internal static bool ConfirmsIndependentCopy(CreateWorkflowRequest submitted, string sourceVersionId, WorkflowDto? receipt) =>
        receipt is not null && !string.Equals(receipt.Id, sourceVersionId, StringComparison.OrdinalIgnoreCase)
        && ConfirmsSavedVersion(submitted, previous: null, receipt);

    internal const int MaximumStepFinderQuery = 80;
    private const int MaximumFinderTitle = 4096;

    // Labels are hints for the existing ordinal-based read-only preview.
    internal static string RunPreviewStepLabel(WorkflowStepTemplate? step, int index, bool italian)
    {
        string number = (italian ? "Passaggio " : "Step ") + (index + 1);
        if (step?.Name is not { Length: > 0 and <= MaximumFinderTitle } name || !CanEncodeLiteralText(name))
            return number;
        string title = OneLineStepTitle(name);
        return title.Length == 0 ? number : number + " · " + title;
    }

    private static string OneLineStepTitle(string title)
    {
        const int limit = 100;
        // The finder prefixes this label with the trusted step ordinal and may
        // append a role. Keep literal titles from introducing another visual row
        // or changing the direction of those adjacent fields.
        string display = string.Create(title.Length, title, static (target, source) =>
        {
            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                target[i] = char.IsControl(c) || c is '\u061c' or '\u200e' or '\u200f'
                    or >= '\u2028' and <= '\u202e' or >= '\u2066' and <= '\u2069' ? ' ' : c;
            }
        }).Trim();
        if (display.Length <= limit) return display;
        int cut = char.IsHighSurrogate(display[limit - 1]) ? limit - 1 : limit;
        return display[..cut] + "…";
    }

    internal sealed record DraftStepMatch(int Index, WorkflowStepTemplate Step, string Title, string? RequestedRole = null)
    {
        internal string DisplayTitle => OneLineStepTitle(Title);

        internal bool IsCurrent(IReadOnlyList<WorkflowStepTemplate> steps) => Index >= 0 && Index < steps.Count
            && ReferenceEquals(steps[Index], Step) && string.Equals(steps[Index].Name ?? string.Empty, Title, StringComparison.Ordinal)
            && (RequestedRole is null || string.Equals(steps[Index].Role ?? string.Empty, RequestedRole, StringComparison.Ordinal))
            && steps.Count(card => ReferenceEquals(card, Step)) == 1;
    }

    // Search this draft's title/ordinal, or its requested role when explicitly selected.
    // Never inspect goals, model assignments, saved/queued runs or another workflow.
    internal static IReadOnlyList<DraftStepMatch> FindDraftSteps(IReadOnlyList<WorkflowStepTemplate> steps, string query,
        bool searchRoles = false)
    {
        if (steps.Count is < 1 or > MaximumSteps || query.Length > MaximumStepFinderQuery || !CanEncodeLiteralText(query))
            return [];
        string term = query.Trim();
        int? ordinal = null;
        if (searchRoles && !ValidDraftRoleReviewLabel(query)) return [];
        if (!searchRoles && term.StartsWith('#'))
        {
            var digits = term.AsSpan(1);
            if (digits.Length is < 1 or > 2 || digits.IndexOfAnyExceptInRange('0', '9') >= 0
                || !int.TryParse(digits, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int requested)
                || requested <= 0 || requested > steps.Count)
                return [];
            ordinal = requested;
        }
        else term = term.Normalize(NormalizationForm.FormC);

        var matches = new List<DraftStepMatch>();
        var counts = new Dictionary<WorkflowStepTemplate, int>(ReferenceEqualityComparer.Instance);
        foreach (var step in steps)
            if (step is not null) counts[step] = counts.GetValueOrDefault(step) + 1;
        for (int i = 0; i < steps.Count; i++)
        {
            if (ordinal is int selected && selected != i + 1 || steps[i] is not { } step || counts[step] != 1)
                continue;
            string title = step.Name ?? string.Empty;
            if (title.Length > MaximumFinderTitle || !CanEncodeLiteralText(title)) continue;
            string? role = searchRoles ? step.Role ?? string.Empty : null;
            if (role is not null && !ValidDraftRoleReviewLabel(role)) continue;
            string candidate = role ?? title;
            if (ordinal is null && term.Length != 0
                && !candidate.Normalize(NormalizationForm.FormC).Contains(term, StringComparison.OrdinalIgnoreCase))
                continue;
            matches.Add(new(i, step, title, role));
        }
        return matches;
    }

    internal sealed record ExpandedStepReview(string Name, string Goal, string? RequestedRole, IReadOnlyList<int> Dependencies,
        int InputSubstitutions);

    // Literal local preview only. Core still validates executable roles and applies its
    // normal task admission and scheduling policy after an explicit run.
    internal static ExpandedStepReview? PreviewRunStep(WorkflowDto workflow, int index, string? runInput)
    {
        if (workflow.Steps is not { } steps || index < 0 || index >= steps.Count || !HasBoundedSavedSteps(steps, allowLegacyRunDuplicates: true))
            return null;
        try
        {
            var step = steps[index];
            string input = WorkflowRunExpansion.NormalizeInput(runInput);
            if (!CanEncodeLiteralText(input) || !CanEncodeLiteralText(step.Goal)
                || !CanEncodeLiteralText(step.Name)
                || (step.Role is { } role && !CanEncodeLiteralText(role))) return null;
            string expanded = WorkflowRunExpansion.ExpandGoal(step.Goal, input, out int substitutions).Trim();
            return expanded.Length == 0 ? null
                : new(EscapeReviewHeader(step.Name), expanded,
                    string.IsNullOrWhiteSpace(step.Role) ? step.Role : EscapeReviewHeader(step.Role),
                    Array.AsReadOnly(step.DependsOnStepIndexes.Distinct().ToArray()), substitutions);
        }
        catch (System.IO.InvalidDataException) { return null; }
    }

    // Preflight the complete saved graph, not just the selected preview. Core
    // remains authoritative for role eligibility, queue admission and receipts.
    internal static string? ReviewRunInputIssue(WorkflowDto workflow, string? runInput, bool italian) =>
        ReviewRunInputIssue(workflow, runInput, italian, out _);

    internal static string? ReviewRunInputIssue(WorkflowDto workflow, string? runInput, bool italian, out int? stepsUsingInput) =>
        ReviewRunInputIssue(workflow.Steps, runInput, italian, out stepsUsingInput, Span<int>.Empty, draft: false);

    // An overview reports only ordinal and actual literal replacement counts.
    // It does not expose input, expanded goal text or possible runtime effects.
    internal static string ReviewRunInputOverview(WorkflowDto workflow, string? runInput, bool italian) =>
        ReviewInputOverview(workflow.Steps, runInput, italian, draft: false);

    internal static string ReviewDraftInputOverview(IReadOnlyList<WorkflowStepTemplate> steps, string? sample, bool italian) =>
        ReviewInputOverview(steps, sample, italian, draft: true);

    private static string ReviewInputOverview(IReadOnlyList<WorkflowStepTemplate>? steps, string? runInput,
        bool italian, bool draft)
    {
        if (steps is not { Count: > 0 and <= MaximumSteps })
            return draft ? (italian ? "La bozza contiene passaggi non validi." : "The draft contains invalid steps.")
                : (italian ? "Il workflow salvato contiene passaggi non validi."
                    : "The saved workflow contains invalid steps.");
        Span<int> substitutions = stackalloc int[steps.Count];
        if (ReviewRunInputIssue(steps, runInput, italian, out int? usingInput, substitutions, draft) is { } issue)
            return issue;

        string summary = string.IsNullOrEmpty(runInput)
            ? (italian ? "Nessun input fornito; i segnaposto restano invariati."
                : "No input provided; placeholders are left as written.")
            : usingInput == 0
                ? (italian ? "Nessun passaggio usa l’input inserito." : "No step uses the entered input.")
                : (italian ? $"Passaggi che usano l’input inserito: {usingInput}/{steps.Count}."
                    : $"Steps using the entered input: {usingInput}/{steps.Count}.");
        var lines = new string[steps.Count + 1];
        lines[0] = summary;
        for (int i = 0; i < substitutions.Length; i++)
        {
            int count = substitutions[i];
            lines[i + 1] = italian
                ? $"Passaggio {i + 1}: {count} {(count == 1 ? "sostituzione" : "sostituzioni")}."
                : $"Step {i + 1}: {count} {(count == 1 ? "substitution" : "substitutions")}.";
        }
        return string.Join("\n", lines);
    }

    // Dependency levels are structural only, never a queue or concurrency estimate.
    internal static string ReviewRunDependencyOrder(WorkflowDto workflow, bool italian) =>
        ReviewDependencyOrder(workflow.Steps, italian, draft: false);

    internal static string ReviewDraftDependencyOrder(IReadOnlyList<WorkflowStepTemplate> steps, bool italian) =>
        ReviewDependencyOrder(steps, italian, draft: true);

    private static string ReviewDependencyOrder(IReadOnlyList<WorkflowStepTemplate>? steps, bool italian, bool draft)
    {
        if (steps is not { Count: > 0 and <= MaximumSteps })
            return draft
                ? (italian ? "La bozza contiene passaggi non validi." : "The draft contains invalid steps.")
                : (italian ? "Il workflow salvato contiene passaggi non validi." : "The saved workflow contains invalid steps.");

        Span<int> levels = stackalloc int[steps.Count];
        Span<bool> consumed = stackalloc bool[steps.Count];
        consumed.Clear();
        int highest = 0;
        var draftCards = draft ? new HashSet<WorkflowStepTemplate>(ReferenceEqualityComparer.Instance) : null;
        for (int i = 0; i < steps.Count; i++)
        {
            if (draftCards is not null && (steps[i] is not { } card || !draftCards.Add(card)))
                return DraftCardIssue(i, italian);
            if (steps[i] is not { } step || !ValidRunDependencies(step.DependsOnStepIndexes, i)
                || (draft && step.DependsOnStepIndexes.Distinct().Count() != step.DependsOnStepIndexes.Count))
                return draft
                    ? (italian ? $"Il passaggio {i + 1} contiene una dipendenza della bozza non valida o ripetuta."
                        : $"Step {i + 1} has an invalid or repeated draft dependency.")
                    : (italian ? $"Il passaggio {i + 1} contiene una dipendenza salvata non valida."
                        : $"Step {i + 1} has an invalid saved dependency.");

            int level = 1;
            foreach (int predecessor in step.DependsOnStepIndexes)
            {
                level = Math.Max(level, levels[predecessor] + 1);
                consumed[predecessor] = true;
            }
            levels[i] = level;
            highest = Math.Max(highest, level);
        }

        var groups = new List<int>[highest];
        var outputs = new List<int>();
        for (int i = 0; i < steps.Count; i++)
        {
            (groups[levels[i] - 1] ??= []).Add(i + 1);
            if (!consumed[i]) outputs.Add(i + 1);
        }

        var lines = new List<string>(highest + 2)
        {
            draft
                ? (italian ? "Solo dipendenze della bozza: i livelli non indicano esecuzione in parallelo o tempi."
                    : "Draft dependencies only: levels do not indicate parallel execution or timings.")
                : (italian ? "Solo dipendenze salvate: i livelli non indicano esecuzione in parallelo o tempi."
                    : "Saved dependencies only: levels do not indicate parallel execution or timings.")
        };
        for (int i = 0; i < groups.Length; i++)
            lines.Add((italian ? $"Livello {i + 1}: " : $"Level {i + 1}: ") + string.Join(", ", groups[i]));
        lines.Add((italian ? "Passaggi senza successori: " : "Steps with no downstream consumers: ") + string.Join(", ", outputs));
        return string.Join("\n", lines);
    }

    // Show the upstream and downstream closure for one saved step, not a partial execution plan.
    // Walk backward because every admitted dependency refers to an earlier position.
    internal static string? ReviewRunInputChain(WorkflowDto workflow, int index, bool italian)
    {
        if (workflow.Steps is not { Count: > 0 and <= MaximumSteps } steps || index < 0 || index >= steps.Count)
            return null;
        for (int i = 0; i < steps.Count; i++)
            if (steps[i] is not { } row || !ValidRunDependencies(row.DependsOnStepIndexes, i))
                return null;

        Span<bool> required = stackalloc bool[steps.Count];
        required.Clear();
        required[index] = true;
        for (int i = index; i >= 0; i--)
        {
            if (!required[i]) continue;
            foreach (int predecessor in steps[i].DependsOnStepIndexes)
                required[predecessor] = true;
        }

        int[] direct = steps[index].DependsOnStepIndexes.Distinct().ToArray();
        var indirect = new List<int>();
        for (int i = 0; i < index; i++)
            if (required[i] && Array.IndexOf(direct, i) < 0) indirect.Add(i);

        string T(string en, string it) => italian ? it : en;
        string Ordinals(IEnumerable<int> indices) => string.Join(", ", indices.Select(i => i + 1));
        var lines = new List<string>
        {
            T($"Saved input chain for Step {index + 1}", $"Catena degli input salvati per il passaggio {index + 1}"),
            T("Direct inputs (saved order): ", "Input diretti (ordine salvato): ")
                + (direct.Length == 0 ? T("None", "Nessuno") : Ordinals(direct)),
            T("Indirect prerequisites (saved order): ", "Prerequisiti indiretti (ordine salvato): ")
                + (indirect.Count == 0 ? T("None", "Nessuno") : Ordinals(indirect))
        };
        if (direct.Length != 0)
        {
            lines.Add(T("Input connections in this chain:", "Collegamenti degli input in questa catena:"));
            for (int i = 0; i <= index; i++)
            {
                if (!required[i] || steps[i].DependsOnStepIndexes.Count == 0) continue;
                lines.Add(T($"Step {i + 1} receives: ", $"Il passaggio {i + 1} riceve: ")
                    + Ordinals(steps[i].DependsOnStepIndexes.Distinct()));
            }
        }
        var consumers = CollectDownstreamImpact(steps, index);
        if (consumers.Direct.Count != 0)
        {
            lines.Add(T("Direct consumers (saved order): ", "Passaggi che usano direttamente l’output (ordine salvato): ")
                + Ordinals(consumers.Direct));
            lines.Add(T("Indirect consumers (saved order): ", "Passaggi che usano indirettamente l’output (ordine salvato): ")
                + (consumers.IndirectOnly.Count == 0 ? T("None", "Nessuno") : Ordinals(consumers.IndirectOnly)));
        }
        lines.Add(T("This is not a partial run: Queue still submits the whole saved workflow.",
            "Non è un’esecuzione parziale: Accoda invia comunque l’intero workflow salvato."));
        return string.Join("\n", lines);
    }

    private static string DraftCardIssue(int index, bool italian) =>
        italian ? $"La scheda del passaggio {index + 1} è mancante o riutilizzata."
            : $"Step {index + 1} has a missing or reused draft card.";

    private static string? ReviewRunInputIssue(IReadOnlyList<WorkflowStepTemplate>? steps, string? runInput, bool italian, out int? stepsUsingInput,
        Span<int> stepSubstitutions, bool draft)
    {
        stepsUsingInput = null;
        int usingInput = 0;
        if (steps is not { Count: > 0 and <= MaximumSteps })
            return italian ? "Il workflow salvato contiene passaggi non validi."
                : "The saved workflow contains invalid steps.";

        string input;
        try { input = WorkflowRunExpansion.NormalizeInput(runInput); }
        catch (System.IO.InvalidDataException)
        {
            return italian ? "L’input supera il limite consentito."
                : "The input exceeds the allowed length.";
        }
        if (!CanEncodeLiteralText(input))
            return italian ? "L’input contiene testo Unicode non valido."
                : "The input contains invalid Unicode text.";

        var draftCards = draft ? new HashSet<WorkflowStepTemplate>(ReferenceEqualityComparer.Instance) : null;
        for (int i = 0; i < steps.Count; i++)
        {
            if (draftCards is not null && (steps[i] is not { } card || !draftCards.Add(card)))
                return DraftCardIssue(i, italian);
            if (steps[i] is not { Goal: { Length: <= MaximumGoalCharacters } goal } ||
                string.IsNullOrWhiteSpace(goal) || !CanEncodeLiteralText(goal))
                return draft ? (italian ? $"Controlla l’obiettivo del passaggio {i + 1}." : $"Check the goal for step {i + 1}.")
                    : (italian ? $"L’obiettivo salvato del passaggio {i + 1} non è valido."
                        : $"Step {i + 1} has an invalid saved goal.");

            if (!ValidRunDependencies(steps[i].DependsOnStepIndexes, i)
                || (draft && steps[i].DependsOnStepIndexes.Distinct().Count() != steps[i].DependsOnStepIndexes.Count))
                return draft ? (italian ? $"Controlla gli input del passaggio {i + 1}." : $"Check the inputs for step {i + 1}.")
                    : (italian ? $"Il passaggio {i + 1} contiene una dipendenza salvata non valida."
                        : $"Step {i + 1} has an invalid saved dependency.");

            try
            {
                if (!string.IsNullOrWhiteSpace(WorkflowRunExpansion.ExpandGoal(goal, input, out int substitutions)))
                {
                    if (substitutions > 0) usingInput++;
                    if (!stepSubstitutions.IsEmpty) stepSubstitutions[i] = substitutions;
                    continue;
                }
            }
            catch (System.IO.InvalidDataException)
            {
                return italian ? $"L’obiettivo del passaggio {i + 1} è troppo lungo dopo l’espansione."
                    : $"Step {i + 1} has a goal that is too long after expansion.";
            }

            return italian ? $"L’obiettivo del passaggio {i + 1} è vuoto dopo l’espansione."
                : $"Step {i + 1} has an empty goal after expansion.";
        }

        stepsUsingInput = usingInput;
        return null;
    }

    // A parseable success response is not enough to confirm the submitted revision.
    internal static bool ConfirmsSavedVersion(CreateWorkflowRequest submitted, WorkflowDto? previous, WorkflowDto? receipt)
    {
        if (receipt is null || !IsCanonicalWorkflowId(receipt.Id)
            || previous is { VersionNumber: < 1 or int.MaxValue } || (previous is not null && string.IsNullOrWhiteSpace(previous.Id))
            || string.Equals(receipt.Id, previous?.Id, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(submitted.PreviousVersionId, previous?.Id, StringComparison.Ordinal)
            || !string.Equals(receipt.PreviousVersionId, submitted.PreviousVersionId, StringComparison.Ordinal)
            || receipt.VersionNumber != (previous is null ? 1 : previous.VersionNumber + 1)
            || !string.Equals(receipt.Name, submitted.Name, StringComparison.Ordinal)
            || !string.Equals(receipt.Description, submitted.Description, StringComparison.Ordinal)
            || submitted.Steps is not { Count: > 0 and <= MaximumSteps } input
            || receipt.Steps is not { } output || output.Count != input.Count)
            return false;
        for (int i = 0; i < input.Count; i++)
        {
            if (input[i] is not { DependsOnStepIndexes: { } original } step
                || output[i] is not { DependsOnStepIndexes: { } saved } version
                || !ValidRunDependencies(original, i) || !ValidRunDependencies(saved, i)
                || string.IsNullOrWhiteSpace(step.Goal) || step.Goal.Length > MaximumGoalCharacters
                || !string.Equals(step.Name, version.Name, StringComparison.Ordinal)
                || !string.Equals(step.Goal, version.Goal, StringComparison.Ordinal)
                || !string.Equals(step.Role, version.Role, StringComparison.Ordinal)
                || !original.Distinct().SequenceEqual(saved))
                return false;
        }
        return true;
    }

    // The legacy endpoint has no nonce. Check the returned graph without
    // treating the body as proof of execution or enabling a second submission.
    internal static bool ConfirmsLegacyQueue(string workflowId, int expectedSteps, WorkflowRunResult? receipt)
    {
        if (expectedSteps is < 1 or > MaximumSteps || !IsCanonicalWorkflowId(workflowId)
            || receipt is null || !string.Equals(receipt.WorkflowId, workflowId, StringComparison.Ordinal)
            || receipt.CreatedTaskIds is not { } ids || ids.Count != expectedSteps)
            return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return ids.All(id => IsCanonicalWorkflowId(id) && seen.Add(id));
    }

    private static bool IsCanonicalWorkflowId(string? id) =>
        Guid.TryParseExact(id, "N", out var value) && value != Guid.Empty && id == value.ToString("N");

    internal static IReadOnlyList<int> DirectDependentIndexes(IReadOnlyList<WorkflowStepTemplate> steps, int index)
    {
        if (index < 0 || index >= steps.Count) return Array.Empty<int>();

        var dependents = new List<int>();
        for (int i = 0; i < steps.Count; i++)
            if (steps[i].DependsOnStepIndexes.Contains(index)) dependents.Add(i);
        return dependents;
    }

    internal enum DraftConnectionKind { DirectInput, IndirectInput, DirectConsumer, IndirectConsumer }

    internal sealed record DraftConnectionChoice(int Index, WorkflowStepTemplate Step, DraftConnectionKind Kind);

    internal sealed class DraftConnectionReview
    {
        private readonly ReconnectDraftEdges _graph;
        internal DraftPrerequisites Prerequisites { get; }
        internal DownstreamImpact Consumers { get; }
        internal IReadOnlyList<DraftConnectionChoice> Choices { get; }

        internal DraftConnectionReview(IReadOnlyList<WorkflowStepTemplate> steps, DraftPrerequisites prerequisites,
            DownstreamImpact consumers)
        {
            _graph = new(steps);
            Prerequisites = prerequisites;
            Consumers = consumers;
            Choices = Array.AsReadOnly(
                Select(prerequisites.Direct, DraftConnectionKind.DirectInput)
                .Concat(Select(prerequisites.IndirectOnly, DraftConnectionKind.IndirectInput))
                .Concat(Select(consumers.Direct, DraftConnectionKind.DirectConsumer))
                .Concat(Select(consumers.IndirectOnly, DraftConnectionKind.IndirectConsumer)).ToArray());

            IEnumerable<DraftConnectionChoice> Select(IReadOnlyList<int> positions, DraftConnectionKind kind) =>
                positions.Select(position => new DraftConnectionChoice(position, steps[position], kind));
        }

        internal bool Matches(IReadOnlyList<WorkflowStepTemplate> steps) => _graph.Matches(steps);

        internal bool CanNavigate(IReadOnlyList<WorkflowStepTemplate> steps, DraftConnectionChoice choice) =>
            Matches(steps) && Choices.Any(candidate => ReferenceEquals(candidate, choice));
    }

    internal static DraftConnectionReview? CaptureDraftConnections(IReadOnlyList<WorkflowStepTemplate> steps,
        int index, WorkflowStepTemplate expected)
    {
        if (InspectDraftPrerequisites(steps, index, expected) is not { } prerequisites) return null;
        return new(steps, prerequisites, CollectDownstreamImpact(steps, index));
    }

    internal sealed record DownstreamImpact(IReadOnlyList<int> Direct, IReadOnlyList<int> IndirectOnly);

    internal static DownstreamImpact? InspectDownstreamImpact(IReadOnlyList<WorkflowStepTemplate> steps,
        int index, WorkflowStepTemplate expected)
    {
        if (index < 0 || index >= steps.Count || !ReferenceEquals(steps[index], expected)
            || !HasCanonicalEdges(steps)) return null;
        return CollectDownstreamImpact(steps, index);
    }

    private static DownstreamImpact CollectDownstreamImpact(IReadOnlyList<WorkflowStepTemplate> steps, int index)
    {
        var direct = new List<int>();
        var indirect = new List<int>();
        Span<bool> reachable = stackalloc bool[MaximumSteps];
        reachable.Clear();
        reachable[index] = true;
        // Every edge points backwards. One forward pass sees each earlier result
        // before any consumer, and lists each step exactly once in workflow order.
        for (int consumer = index + 1; consumer < steps.Count; consumer++)
        {
            bool usesRoot = false;
            bool usesDescendant = false;
            foreach (int upstream in steps[consumer].DependsOnStepIndexes)
            {
                usesRoot |= upstream == index;
                usesDescendant |= reachable[upstream];
            }
            if (!usesDescendant) continue;
            reachable[consumer] = true;
            (usesRoot ? direct : indirect).Add(consumer);
        }
        return new(direct.AsReadOnly(), indirect.AsReadOnly());
    }

    internal sealed record DraftPrerequisites(IReadOnlyList<int> Direct, IReadOnlyList<int> IndirectOnly);

    internal static DraftPrerequisites? InspectDraftPrerequisites(IReadOnlyList<WorkflowStepTemplate> steps,
        int index, WorkflowStepTemplate expected)
    {
        if (index < 0 || index >= steps.Count || !ReferenceEquals(steps[index], expected)
            || !HasCanonicalEdges(steps)) return null;

        var direct = steps[index].DependsOnStepIndexes.ToArray();
        Span<bool> required = stackalloc bool[steps.Count];
        required.Clear();
        foreach (int upstream in direct) required[upstream] = true;
        // Every input precedes its consumer. Walking backward visits a
        // prerequisite only after every possible downstream path to it.
        for (int step = index - 1; step >= 0; step--)
        {
            if (!required[step]) continue;
            foreach (int upstream in steps[step].DependsOnStepIndexes) required[upstream] = true;
        }

        foreach (int upstream in direct) required[upstream] = false;
        var indirect = new List<int>();
        for (int step = 0; step < index; step++)
            if (required[step]) indirect.Add(step);
        return new(Array.AsReadOnly(direct), indirect.AsReadOnly());
    }

    // Remove only after the user has cleared the edges targeting this step.
    // Later indexes shift, but the dependencies still refer to the same steps.
    internal static bool TryRemove(List<WorkflowStepTemplate> steps, int index)
    {
        if (steps.Count <= 1 || index < 0 || index >= steps.Count ||
            DirectDependentIndexes(steps, index).Count != 0) return false;
        steps.RemoveAt(index);
        foreach (WorkflowStepTemplate step in steps)
            for (int i = 0; i < step.DependsOnStepIndexes.Count; i++)
                if (step.DependsOnStepIndexes[i] > index)
                    step.DependsOnStepIndexes[i]--;
        return true;
    }

    internal sealed class RemovedStep
    {
        internal RemovedStep(int position, WorkflowStepTemplate card, IReadOnlyList<WorkflowStepTemplate> survivors)
        {
            Position = position;
            Card = card;
            Survivors = survivors;
        }

        internal int Position { get; }
        internal WorkflowStepTemplate Card { get; }
        internal IReadOnlyList<WorkflowStepTemplate> Survivors { get; }
    }

    internal static RemovedStep? RemoveWithUndo(List<WorkflowStepTemplate> steps, int index)
    {
        if (steps.Count <= 1 || index < 0 || index >= steps.Count
            || !HasCanonicalEdges(steps) || DirectDependentIndexes(steps, index).Count != 0)
            return null;
        var card = Copy(new[] { steps[index] })[0];
        var survivors = steps.Where((_, position) => position != index).ToArray();
        var remapped = survivors.Select(step => step.DependsOnStepIndexes
            .Select(dependency => dependency > index ? dependency - 1 : dependency).ToList()).ToArray();
        steps.RemoveAt(index);
        for (int i = 0; i < survivors.Length; i++) survivors[i].DependsOnStepIndexes = remapped[i];
        return new RemovedStep(index, card, Array.AsReadOnly(survivors));
    }

    internal static bool MatchesRemovalDraft(IReadOnlyList<WorkflowStepTemplate> steps, RemovedStep removal) =>
        steps.SequenceEqual(removal.Survivors, ReferenceEqualityComparer.Instance);

    internal static bool TryUndoRemoval(List<WorkflowStepTemplate> steps, RemovedStep removal)
    {
        if (!MatchesRemovalDraft(steps, removal) || steps.Count >= MaximumSteps
            || removal.Position < 0 || removal.Position > steps.Count || !HasCanonicalEdges(steps)
            || removal.Card.DependsOnStepIndexes.Any(index => index < 0 || index >= removal.Position))
            return false;

        // Preserve edits to existing cards. Only indexes are remapped, so even new
        // surviving dependency edges still target the exact cards chosen by the user.
        var remapped = steps.Select(card => card.DependsOnStepIndexes
            .Select(index => index >= removal.Position ? index + 1 : index).ToList()).ToArray();
        var restored = Copy(new[] { removal.Card })[0];
        for (int i = 0; i < steps.Count; i++) steps[i].DependsOnStepIndexes = remapped[i];
        steps.Insert(removal.Position, restored);
        return true;
    }

    internal sealed record ReconnectConsumer(int Position, int InputOrdinal, string Label);

    // Reconnect only the unambiguous single-predecessor case. A duplicate
    // input would implicitly change priority, so no part of that plan is admitted.
    internal static ReconnectRemovalReview? ReviewReconnectRemoval(IReadOnlyList<WorkflowStepTemplate> steps,
        int position, WorkflowStepTemplate expected, bool italian)
    {
        if (!HasCanonicalEdges(steps) || position <= 0 || position >= steps.Count ||
            !ReferenceEquals(steps[position], expected) || expected.DependsOnStepIndexes.Count != 1) return null;
        int source = expected.DependsOnStepIndexes[0];
        var consumers = new List<ReconnectConsumer>();
        for (int i = position + 1; i < steps.Count; i++)
        {
            var inputs = steps[i].DependsOnStepIndexes;
            int input = inputs.IndexOf(position);
            if (input < 0) continue;
            if (inputs.Contains(source)) return null;
            consumers.Add(new(i, input, StepLabel(steps[i], i, italian)));
        }
        return consumers.Count == 0 ? null : new(steps, position, source, consumers, italian);
    }

    private sealed class ReconnectDraftEdges
    {
        internal readonly WorkflowStepTemplate[] Cards;
        internal readonly int[][] Inputs;
        internal ReconnectDraftEdges(IReadOnlyList<WorkflowStepTemplate> steps)
        {
            Cards = steps.ToArray();
            Inputs = Cards.Select(card => card.DependsOnStepIndexes.ToArray()).ToArray();
        }

        internal bool Matches(IReadOnlyList<WorkflowStepTemplate> steps) =>
            HasCanonicalEdges(steps) && steps.SequenceEqual(Cards, ReferenceEqualityComparer.Instance) &&
            Cards.Select((card, index) => card.DependsOnStepIndexes.SequenceEqual(Inputs[index])).All(current => current);
    }

    internal sealed class ReconnectRemovalReview
    {
        private readonly ReconnectDraftEdges _before;
        private readonly (string Name, string Goal, string? Role)[] _fields;
        private readonly int _source;
        internal ReconnectRemovalReview(IReadOnlyList<WorkflowStepTemplate> steps, int position, int source,
            List<ReconnectConsumer> consumers, bool italian)
        {
            _before = new(steps);
            _fields = steps.Select(card => (card.Name, card.Goal, card.Role)).ToArray();
            Position = position;
            _source = source;
            RemovedLabel = StepLabel(steps[position], position, italian);
            SourceLabel = StepLabel(steps[source], source, italian);
            Consumers = consumers.AsReadOnly();
        }

        internal int Position { get; }
        internal string RemovedLabel { get; }
        internal string SourceLabel { get; }
        internal IReadOnlyList<ReconnectConsumer> Consumers { get; }

        internal ReconnectedRemoval? TryApply(List<WorkflowStepTemplate> steps)
        {
            if (!_before.Matches(steps) || !steps.Select(card => (card.Name, card.Goal, card.Role)).SequenceEqual(_fields))
                return null;

            // Stage every remap before touching the live draft. Survivors retain
            // object identity and all fields; their input slots never change order.
            var planned = _before.Inputs.Where((_, index) => index != Position)
                .Select(inputs => inputs.Select(input =>
                {
                    int replacement = input == Position ? _source : input;
                    return replacement > Position ? replacement - 1 : replacement;
                }).ToList()).ToArray();
            var receipt = new ReconnectedRemoval(steps, Position, planned);
            steps.RemoveAt(Position);
            for (int index = 0; index < steps.Count; index++)
                steps[index].DependsOnStepIndexes = planned[index];
            return receipt;
        }
    }

    internal sealed class ReconnectedRemoval
    {
        private readonly ReconnectDraftEdges _before;
        private readonly WorkflowStepTemplate _removed;
        private readonly WorkflowStepTemplate[] _survivors;
        private readonly int[][] _expectedInputs;
        internal ReconnectedRemoval(IReadOnlyList<WorkflowStepTemplate> steps, int position, List<int>[] planned)
        {
            _before = new(steps);
            _removed = Copy([steps[position]])[0];
            _survivors = _before.Cards.Where((_, index) => index != position).ToArray();
            _expectedInputs = planned.Select(input => input.ToArray()).ToArray();
            Position = position;
        }

        internal int Position { get; }

        internal bool CanUndo(IReadOnlyList<WorkflowStepTemplate> steps) =>
            HasCanonicalEdges(steps) && steps.SequenceEqual(_survivors, ReferenceEqualityComparer.Instance) &&
            _survivors.Select((card, index) => card.DependsOnStepIndexes.SequenceEqual(_expectedInputs[index])).All(current => current);

        internal bool TryUndo(List<WorkflowStepTemplate> steps)
        {
            if (!CanUndo(steps)) return false;
            var remapped = _before.Inputs.Select(inputs => inputs.ToList()).ToArray();
            var original = Copy([_removed])[0];
            steps.Insert(Position, original);
            for (int index = 0; index < steps.Count; index++)
                steps[index].DependsOnStepIndexes = remapped[index];
            return true;
        }
    }

    private static bool HasCanonicalEdges(IReadOnlyList<WorkflowStepTemplate> steps)
    {
        if (steps.Count is < 1 or > MaximumSteps) return false;
        var seen = new HashSet<WorkflowStepTemplate>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < steps.Count; i++)
            if (steps[i]?.DependsOnStepIndexes is not { } deps || !seen.Add(steps[i])
                || deps.Count > i || deps.Distinct().Count() != deps.Count
                || deps.Any(index => index < 0 || index >= i))
                return false;
        return true;
    }

    internal sealed record MalformedInput(int Position, int StoredIndex, bool Duplicate);

    internal static bool MayNeedInputRepair(List<int>? inputs, int consumer) =>
        inputs is null || inputs.Count > MaximumSteps || inputs.Any(input => input < 0 || input >= consumer)
        || inputs.Distinct().Count() != inputs.Count;

    internal static DraftInputRepairReview? ReviewDraftInputRepair(IReadOnlyList<WorkflowStepTemplate> steps,
        int consumer, WorkflowStepTemplate expected)
    {
        if (steps.Count is < 1 or > MaximumSteps || consumer < 0 || consumer >= steps.Count
            || !ReferenceEquals(steps[consumer], expected) || !MayNeedInputRepair(expected.DependsOnStepIndexes, consumer))
            return null;
        var identities = new HashSet<WorkflowStepTemplate>(ReferenceEqualityComparer.Instance);
        foreach (WorkflowStepTemplate step in steps)
            if (step?.DependsOnStepIndexes is not { Count: <= MaximumSteps } || !identities.Add(step))
                return null;

        var kept = new List<int>();
        var removed = new List<MalformedInput>();
        var seen = new HashSet<int>();
        for (int position = 0; position < expected.DependsOnStepIndexes.Count; position++)
        {
            int input = expected.DependsOnStepIndexes[position];
            if (input < 0 || input >= consumer) removed.Add(new(position, input, Duplicate: false));
            else if (!seen.Add(input)) removed.Add(new(position, input, Duplicate: true));
            else kept.Add(input);
        }
        return removed.Count == 0 ? null : new(steps, consumer, kept, removed);
    }

    internal sealed class DraftInputRepairReview
    {
        private readonly WorkflowStepTemplate[] _order;
        private readonly List<int>[] _lists;
        private readonly int[][] _raw;
        private readonly int _consumer;
        private bool _applied;
        internal IReadOnlyList<int> Kept { get; }
        internal IReadOnlyList<MalformedInput> Removed { get; }

        internal DraftInputRepairReview(IReadOnlyList<WorkflowStepTemplate> steps, int consumer,
            List<int> kept, List<MalformedInput> removed)
        {
            _order = steps.ToArray();
            _lists = steps.Select(step => step.DependsOnStepIndexes).ToArray();
            _raw = _lists.Select(inputs => inputs.ToArray()).ToArray();
            _consumer = consumer;
            Kept = kept.AsReadOnly();
            Removed = removed.AsReadOnly();
        }

        internal bool TryApply(IReadOnlyList<WorkflowStepTemplate> steps)
        {
            // Other cards may still have bad entries; do not repair or remap
            // them. Their exact order and raw values must nevertheless be current.
            if (_applied || !steps.SequenceEqual(_order, ReferenceEqualityComparer.Instance)) return false;
            for (int index = 0; index < _order.Length; index++)
                if (!ReferenceEquals(_order[index].DependsOnStepIndexes, _lists[index])
                    || !_lists[index].SequenceEqual(_raw[index]))
                    return false;
            _order[_consumer].DependsOnStepIndexes = Kept.ToList();
            _applied = true;
            return true;
        }
    }

    internal sealed class RemovedInput
    {
        private readonly WorkflowStepTemplate[] _cards;
        private readonly List<int> _remaining;
        private readonly int[] _expected;
        private readonly int[] _prior;
        private bool _restored;
        internal int Consumer { get; }
        internal int Predecessor { get; }

        internal RemovedInput(IReadOnlyList<WorkflowStepTemplate> steps, int consumer,
            int predecessor, List<int> remaining, int[] prior)
        {
            _cards = steps.ToArray();
            _remaining = remaining;
            _expected = remaining.ToArray();
            _prior = prior;
            Consumer = consumer;
            Predecessor = predecessor;
        }

        internal bool CanUndo(IReadOnlyList<WorkflowStepTemplate> steps) => !_restored
            && steps.SequenceEqual(_cards, ReferenceEqualityComparer.Instance)
            && ReferenceEquals(steps[Consumer].DependsOnStepIndexes, _remaining)
            && _remaining.SequenceEqual(_expected);

        internal bool TryUndo(IReadOnlyList<WorkflowStepTemplate> steps)
        {
            if (!CanUndo(steps)) return false;
            steps[Consumer].DependsOnStepIndexes = new List<int>(_prior);
            _restored = true;
            return true;
        }
    }

    internal static bool TryRemoveDependency(IReadOnlyList<WorkflowStepTemplate> steps, int consumerIndex,
        int predecessorIndex, WorkflowStepTemplate expectedConsumer, WorkflowStepTemplate expectedPredecessor,
        out RemovedInput? undo)
    {
        undo = null;
        if (predecessorIndex < 0 || consumerIndex <= predecessorIndex || consumerIndex >= steps.Count
            || !ReferenceEquals(steps[consumerIndex], expectedConsumer)
            || !ReferenceEquals(steps[predecessorIndex], expectedPredecessor)
            || expectedConsumer.DependsOnStepIndexes is not { } inputs || !inputs.Contains(predecessorIndex))
            return false;
        var remaining = inputs.Where(index => index != predecessorIndex).ToList();
        // Existing legacy repairs may remove duplicated or malformed input data, but
        // restoring it is not allowed. An undo only puts back an exact valid order.
        if (HasCanonicalEdges(steps))
            undo = new RemovedInput(steps, consumerIndex, predecessorIndex, remaining, inputs.ToArray());
        expectedConsumer.DependsOnStepIndexes = remaining;
        return true;
    }

    // Change input priority only; no edge or step is added, removed or remapped.
    internal static bool TryPrioritizeDependency(IReadOnlyList<WorkflowStepTemplate> steps, int consumerIndex,
        int predecessorIndex, WorkflowStepTemplate expectedConsumer, WorkflowStepTemplate expectedPredecessor)
    {
        if (predecessorIndex < 0 || consumerIndex <= predecessorIndex || consumerIndex >= steps.Count
            || !ReferenceEquals(steps[consumerIndex], expectedConsumer)
            || !ReferenceEquals(steps[predecessorIndex], expectedPredecessor)
            || !HasCanonicalEdges(steps)) return false;
        List<int> dependencies = expectedConsumer.DependsOnStepIndexes;
        int position = dependencies.IndexOf(predecessorIndex);
        if (position <= 0) return false;
        var reordered = new List<int>(dependencies);
        reordered.RemoveAt(position);
        reordered.Insert(0, predecessorIndex);
        expectedConsumer.DependsOnStepIndexes = reordered;
        return true;
    }

    // Swap adjacent inputs on the same consumer without moving the cards or remapping edges.
    internal static bool TryMoveDependency(IReadOnlyList<WorkflowStepTemplate> steps, int consumerIndex,
        int predecessorIndex, int direction, WorkflowStepTemplate expectedConsumer, WorkflowStepTemplate expectedPredecessor)
    {
        if (direction is not (-1 or 1) || predecessorIndex < 0 || consumerIndex <= predecessorIndex || consumerIndex >= steps.Count
            || !ReferenceEquals(steps[consumerIndex], expectedConsumer)
            || !ReferenceEquals(steps[predecessorIndex], expectedPredecessor)
            || !HasCanonicalEdges(steps)) return false;
        List<int> dependencies = expectedConsumer.DependsOnStepIndexes;
        int position = dependencies.IndexOf(predecessorIndex);
        int target = position + direction;
        if (position < 0 || target < 0 || target >= dependencies.Count) return false;
        var reordered = new List<int>(dependencies);
        (reordered[position], reordered[target]) = (reordered[target], reordered[position]);
        expectedConsumer.DependsOnStepIndexes = reordered;
        return true;
    }

    internal sealed class InputPriorityChange
    {
        private readonly WorkflowStepTemplate[] _cards;
        private readonly int[][] _after;
        private readonly int[] _before;
        internal int Consumer { get; }
        internal int Predecessor { get; }

        internal InputPriorityChange(IReadOnlyList<WorkflowStepTemplate> steps, int consumer,
            int predecessor, int[] before)
        {
            _cards = steps.ToArray();
            _after = steps.Select(card => card.DependsOnStepIndexes.ToArray()).ToArray();
            _before = before;
            Consumer = consumer;
            Predecessor = predecessor;
        }

        internal bool Matches(IReadOnlyList<WorkflowStepTemplate> steps) =>
            steps.SequenceEqual(_cards, ReferenceEqualityComparer.Instance)
            && steps.Select((card, index) => card.DependsOnStepIndexes is { } inputs
                && inputs.SequenceEqual(_after[index])).All(matches => matches);

        internal bool TryUndo(IReadOnlyList<WorkflowStepTemplate> steps)
        {
            if (!Matches(steps)) return false;
            steps[Consumer].DependsOnStepIndexes = new List<int>(_before);
            return true;
        }
    }

    // Direction zero means explicitly promote to first; other values are adjacent moves.
    internal static InputPriorityChange? ChangeDependencyPriorityWithUndo(IReadOnlyList<WorkflowStepTemplate> steps,
        int consumerIndex, int predecessorIndex, int direction, WorkflowStepTemplate expectedConsumer,
        WorkflowStepTemplate expectedPredecessor)
    {
        if (expectedConsumer.DependsOnStepIndexes is not { Count: > 1 and <= MaximumSteps } current)
            return null;
        int[] before = current.ToArray();
        bool changed = direction == 0
            ? TryPrioritizeDependency(steps, consumerIndex, predecessorIndex, expectedConsumer, expectedPredecessor)
            : TryMoveDependency(steps, consumerIndex, predecessorIndex, direction, expectedConsumer, expectedPredecessor);
        return changed ? new InputPriorityChange(steps, consumerIndex, predecessorIndex, before) : null;
    }

    // Replace one direct upstream edge without moving cards or changing its input priority.
    internal static bool TryReplaceDependency(IReadOnlyList<WorkflowStepTemplate> steps, int consumerIndex,
        int predecessorIndex, int replacementIndex, WorkflowStepTemplate expectedConsumer,
        WorkflowStepTemplate expectedPredecessor, WorkflowStepTemplate expectedReplacement,
        IReadOnlyList<int> reviewedEdges)
    {
        if (predecessorIndex < 0 || replacementIndex < 0 || predecessorIndex == replacementIndex
            || consumerIndex <= predecessorIndex || consumerIndex <= replacementIndex || consumerIndex >= steps.Count
            || !ReferenceEquals(steps[consumerIndex], expectedConsumer)
            || !ReferenceEquals(steps[predecessorIndex], expectedPredecessor)
            || !ReferenceEquals(steps[replacementIndex], expectedReplacement)
            || !HasCanonicalEdges(steps)) return false;
        List<int> dependencies = expectedConsumer.DependsOnStepIndexes;
        if (!dependencies.SequenceEqual(reviewedEdges) || dependencies.Contains(replacementIndex)) return false;
        int position = dependencies.IndexOf(predecessorIndex);
        if (position < 0) return false;
        var replacement = new List<int>(dependencies);
        replacement[position] = replacementIndex;
        expectedConsumer.DependsOnStepIndexes = replacement;
        return true;
    }

    internal sealed class ReplacedInput
    {
        private readonly WorkflowStepTemplate[] _order;
        private readonly int[][] _edges;
        private readonly int _replacement;

        internal int Consumer { get; }
        internal int Original { get; }

        internal ReplacedInput(IReadOnlyList<WorkflowStepTemplate> steps, int consumer, int original, int replacement)
        {
            _order = steps.ToArray();
            _edges = steps.Select(step => step.DependsOnStepIndexes.ToArray()).ToArray();
            Consumer = consumer;
            Original = original;
            _replacement = replacement;
        }

        internal bool Matches(IReadOnlyList<WorkflowStepTemplate> steps)
        {
            if (!steps.SequenceEqual(_order, ReferenceEqualityComparer.Instance)) return false;
            for (int i = 0; i < _order.Length; i++)
                if (steps[i].DependsOnStepIndexes is not { } inputs || !inputs.SequenceEqual(_edges[i]))
                    return false;
            return true;
        }

        internal bool TryUndo(IReadOnlyList<WorkflowStepTemplate> steps) => Matches(steps)
            && TryReplaceDependency(steps, Consumer, _replacement, Original,
                _order[Consumer], _order[_replacement], _order[Original], _edges[Consumer]);
    }

    internal static ReplacedInput? TryReplaceDependencyWithUndo(IReadOnlyList<WorkflowStepTemplate> steps,
        int consumerIndex, int predecessorIndex, int replacementIndex, WorkflowStepTemplate expectedConsumer,
        WorkflowStepTemplate expectedPredecessor, WorkflowStepTemplate expectedReplacement, IReadOnlyList<int> reviewedEdges) =>
        TryReplaceDependency(steps, consumerIndex, predecessorIndex, replacementIndex, expectedConsumer,
            expectedPredecessor, expectedReplacement, reviewedEdges)
            ? new ReplacedInput(steps, consumerIndex, predecessorIndex, replacementIndex) : null;

    // Splice one reviewed edge, leaving its position in the consumer's input order unchanged.
    internal static bool TryInsertBetween(List<WorkflowStepTemplate> steps, int consumerIndex, int predecessorIndex,
        WorkflowStepTemplate expectedConsumer, WorkflowStepTemplate expectedPredecessor)
    {
        if (predecessorIndex < 0 || consumerIndex <= predecessorIndex || consumerIndex >= steps.Count
            || !ReferenceEquals(steps[consumerIndex], expectedConsumer)
            || !ReferenceEquals(steps[predecessorIndex], expectedPredecessor)
            || !HasCanonicalEdges(steps)) return false;
        int edge = expectedConsumer.DependsOnStepIndexes.IndexOf(predecessorIndex);
        if (edge < 0 || !TryInsertBlank(steps, consumerIndex)) return false;
        steps[consumerIndex].DependsOnStepIndexes.Add(predecessorIndex);
        expectedConsumer.DependsOnStepIndexes[edge] = consumerIndex;
        return true;
    }

    internal sealed record SplicedStep(int Position, int Predecessor, int InputOrdinal,
        IReadOnlyList<WorkflowStepTemplate> CurrentOrder, IReadOnlyList<int>[] CurrentEdges);

    internal static SplicedStep? TryInsertBetweenWithUndo(List<WorkflowStepTemplate> steps, int consumerIndex,
        int predecessorIndex, WorkflowStepTemplate expectedConsumer, WorkflowStepTemplate expectedPredecessor)
    {
        if (!TryInsertBetween(steps, consumerIndex, predecessorIndex, expectedConsumer, expectedPredecessor))
            return null;
        return new(consumerIndex, predecessorIndex, expectedConsumer.DependsOnStepIndexes.IndexOf(consumerIndex),
            Array.AsReadOnly(steps.ToArray()),
            steps.Select(step => (IReadOnlyList<int>)Array.AsReadOnly(step.DependsOnStepIndexes.ToArray())).ToArray());
    }

    // Undo must not lose entered work or restore links into a subsequently edited graph.
    internal static bool MatchesSpliceDraft(IReadOnlyList<WorkflowStepTemplate> steps, SplicedStep splice)
    {
        if (!steps.SequenceEqual(splice.CurrentOrder, ReferenceEqualityComparer.Instance)) return false;
        WorkflowStepTemplate inserted = steps[splice.Position];
        if (inserted.Name != string.Empty || inserted.Goal != string.Empty || inserted.Role is not null) return false;
        for (int i = 0; i < steps.Count; i++)
            if (steps[i].DependsOnStepIndexes is not { } inputs || !inputs.SequenceEqual(splice.CurrentEdges[i]))
                return false;
        return true;
    }

    internal static bool TryUndoSplice(List<WorkflowStepTemplate> steps, SplicedStep splice)
    {
        if (!MatchesSpliceDraft(steps, splice)) return false;

        // Compute all final edges before applying. Other cards' text is not restored or replaced.
        int position = splice.Position;
        var remapped = new List<int>[steps.Count - 1];
        for (int current = 0; current < steps.Count; current++)
        {
            if (current == position) continue;
            var inputs = steps[current].DependsOnStepIndexes.Select(index => index > position ? index - 1 : index).ToList();
            if (current == position + 1) inputs[splice.InputOrdinal] = splice.Predecessor;
            remapped[current > position ? current - 1 : current] = inputs;
        }
        steps.RemoveAt(position);
        for (int i = 0; i < steps.Count; i++) steps[i].DependsOnStepIndexes = remapped[i];
        return true;
    }

    // A blank card has no implied dependencies, including on the preceding card.
    internal static bool TryInsertBlank(List<WorkflowStepTemplate> steps, int position) =>
        TryInsert(steps, position, duplicateIndex: null);

    internal static AddedDraftStep? InsertBlankWithUndo(List<WorkflowStepTemplate> steps, int position) =>
        TryInsertBlank(steps, position) ? new AddedDraftStep(steps, position) : null;

    // A new follow-up uses this exact source once, without changing which
    // existing consumers use it. It remains a blank, unsaved draft step.
    internal static int? AppendDependentDraftStep(List<WorkflowStepTemplate> steps, int sourceIndex,
        WorkflowStepTemplate expectedSource) =>
        InsertDependentDraftStep(steps, sourceIndex, expectedSource, steps.Count);

    internal static int? InsertNextDependentDraftStep(List<WorkflowStepTemplate> steps, int sourceIndex,
        WorkflowStepTemplate expectedSource)
    {
        // The appended action already covers the last card.
        if (sourceIndex < 0 || sourceIndex >= steps.Count - 1) return null;
        return InsertDependentDraftStep(steps, sourceIndex, expectedSource, sourceIndex + 1);
    }

    private static int? InsertDependentDraftStep(List<WorkflowStepTemplate> steps, int sourceIndex,
        WorkflowStepTemplate expectedSource, int position)
    {
        if (sourceIndex < 0 || sourceIndex >= steps.Count
            || !ReferenceEquals(steps[sourceIndex], expectedSource) || !TryInsertBlank(steps, position))
            return null;
        steps[position].DependsOnStepIndexes = [sourceIndex];
        return position;
    }

    // Copy only the source card's own dependencies; other cards continue to target
    // the originals after their numeric indexes have been shifted.
    internal static bool TryDuplicate(List<WorkflowStepTemplate> steps, int index) =>
        index >= 0 && index < steps.Count && TryInsert(steps, index + 1, duplicateIndex: index);

    internal class AddedDraftStep
    {
        private readonly WorkflowStepTemplate[] _order;
        private readonly WorkflowStepTemplate _copy;

        internal AddedDraftStep(IReadOnlyList<WorkflowStepTemplate> steps, int position)
        {
            Position = position;
            _order = steps.ToArray();
            _copy = Copy(new[] { steps[position] })[0];
        }

        internal int Position { get; }

        internal bool CanUndo(IReadOnlyList<WorkflowStepTemplate> steps)
        {
            if (!steps.SequenceEqual(_order, ReferenceEqualityComparer.Instance) || !HasCanonicalEdges(steps))
                return false;

            WorkflowStepTemplate added = steps[Position];
            return added.Name == _copy.Name && added.Goal == _copy.Goal && added.Role == _copy.Role
                && added.DependsOnStepIndexes.SequenceEqual(_copy.DependsOnStepIndexes)
                && DirectDependentIndexes(steps, Position).Count == 0;
        }

        internal bool TryUndo(List<WorkflowStepTemplate> steps)
        {
            if (!CanUndo(steps)) return false;
            var survivors = steps.Where((_, position) => position != Position).ToArray();
            // Build each list independently before touching the draft. Imported
            // aliases cannot be shifted twice or change another object's edges.
            var remapped = survivors.Select(card => card.DependsOnStepIndexes
                .Select(index => index > Position ? index - 1 : index).ToList()).ToArray();
            steps.RemoveAt(Position);
            for (int i = 0; i < survivors.Length; i++) survivors[i].DependsOnStepIndexes = remapped[i];
            return true;
        }
    }

    internal sealed class DuplicatedStep(IReadOnlyList<WorkflowStepTemplate> steps, int position)
        : AddedDraftStep(steps, position);

    internal sealed record FollowUpInsertion(int Source, AddedDraftStep Added);

    internal static FollowUpInsertion? AddFollowUpWithUndo(List<WorkflowStepTemplate> steps, int source,
        WorkflowStepTemplate expectedSource, bool immediatelyAfter)
    {
        var inserted = immediatelyAfter ? InsertNextDependentDraftStep(steps, source, expectedSource)
            : AppendDependentDraftStep(steps, source, expectedSource);
        return inserted is int position ? new(source, new AddedDraftStep(steps, position)) : null;
    }

    // Join exactly the reviewed output cards, in the chosen priority
    // order. This adds only a blank draft card; no existing edges are changed.
    internal static FollowUpInsertion? JoinOutputsWithUndo(List<WorkflowStepTemplate> steps,
        int primary, WorkflowStepTemplate expectedPrimary, int secondary, WorkflowStepTemplate expectedSecondary) =>
        JoinOutputsWithUndo(steps, [(primary, expectedPrimary), (secondary, expectedSecondary)]);

    internal static FollowUpInsertion? JoinOutputsWithUndo(List<WorkflowStepTemplate> steps,
        IReadOnlyList<(int Index, WorkflowStepTemplate Card)> sources)
    {
        if (ReadJoinOrder(steps, sources) is not { } ordered) return null;
        int position = steps.Count;
        steps.Add(new WorkflowStepTemplate { DependsOnStepIndexes = ordered });
        return new(ordered[0], new AddedDraftStep(steps, position));
    }

    internal static FollowUpInsertion? InsertJoinAfterLastSourceWithUndo(List<WorkflowStepTemplate> steps,
        IReadOnlyList<(int Index, WorkflowStepTemplate Card)> sources)
    {
        if (ReadJoinOrder(steps, sources) is not { } ordered) return null;
        int position = ordered.Max() + 1;
        // The separate append action covers this position already.
        if (position == steps.Count || !TryInsertBlank(steps, position)) return null;
        steps[position].DependsOnStepIndexes = ordered;
        return new(ordered[0], new AddedDraftStep(steps, position));
    }

    // Reorder only the unsent selection; the draft and its dependency lists
    // are untouched until the user separately confirms adding a blank card.
    internal static bool TryMoveJoinOutput(IReadOnlyList<WorkflowStepTemplate> steps,
        List<(int Index, WorkflowStepTemplate Card)> sources, int slot,
        int expectedIndex, WorkflowStepTemplate expectedCard, int offset)
    {
        if (offset is not (-1 or 1) || slot < 0 || slot >= sources.Count
            || slot + offset < 0 || slot + offset >= sources.Count
            || sources[slot].Index != expectedIndex || !ReferenceEquals(sources[slot].Card, expectedCard)
            || ReadJoinOrder(steps, sources, needsNewCard: false) is null)
            return false;
        int target = slot + offset;
        (sources[slot], sources[target]) = (sources[target], sources[slot]);
        return true;
    }

    private static List<int>? ReadJoinOrder(IReadOnlyList<WorkflowStepTemplate> steps,
        IReadOnlyList<(int Index, WorkflowStepTemplate Card)> sources, bool needsNewCard = true)
    {
        if ((needsNewCard ? steps.Count >= MaximumSteps : steps.Count > MaximumSteps) || sources.Count < 2 || sources.Count > steps.Count)
            return null;

        var seen = new HashSet<int>();
        var ordered = new List<int>(sources.Count);
        foreach (var (index, card) in sources)
        {
            if (index < 0 || index >= steps.Count || !seen.Add(index) || !ReferenceEquals(steps[index], card))
                return null;
            ordered.Add(index);
        }
        return HasCanonicalEdges(steps) ? ordered : null;
    }

    internal static ReviewedJoinedInputs? ReviewJoinedInputs(IReadOnlyList<WorkflowStepTemplate> steps,
        IReadOnlyList<(int Index, WorkflowStepTemplate Card)> sources, int consumer,
        WorkflowStepTemplate expectedConsumer, bool italian, bool appendMissing = false)
    {
        if (consumer < 2 || consumer >= steps.Count || !ReferenceEquals(steps[consumer], expectedConsumer)
            || ReadJoinOrder(steps, sources, needsNewCard: false) is not { } ordered
            || ordered.Any(input => input >= consumer)) return null;

        var prior = expectedConsumer.DependsOnStepIndexes;
        if (appendMissing)
        {
            // Keep the entire old priority order. A selected predecessor
            // already present must neither appear twice nor move.
            var seen = prior.ToHashSet();
            ordered = prior.Concat(ordered.Where(seen.Add)).ToList();
        }
        if (ordered.SequenceEqual(prior)) return null;
        return new(steps, consumer, ordered, italian, appendMissing);
    }

    internal sealed class ReviewedJoinedInputs
    {
        private readonly ReconnectDraftEdges _before;
        private readonly int[] _inputs;
        private readonly Dictionary<int, (string Name, string Goal, string? Role)> _texts;
        internal int Consumer { get; }
        internal bool AppendMissing { get; }
        internal string TargetLabel { get; }
        internal IReadOnlyList<string> Before { get; }
        internal IReadOnlyList<string> After { get; }

        internal ReviewedJoinedInputs(IReadOnlyList<WorkflowStepTemplate> steps, int consumer,
            List<int> inputs, bool italian, bool appendMissing)
        {
            _before = new(steps);
            Consumer = consumer;
            AppendMissing = appendMissing;
            _inputs = inputs.ToArray();
            int[] prior = _before.Inputs[consumer];
            _texts = prior.Concat(_inputs).Append(consumer).Distinct()
                .ToDictionary(index => index, index => (steps[index].Name, steps[index].Goal, steps[index].Role));
            TargetLabel = StepLabel(steps[consumer], consumer, italian);
            Before = Array.AsReadOnly(prior.Select(index => StepLabel(steps[index], index, italian)).ToArray());
            After = Array.AsReadOnly(_inputs.Select(index => StepLabel(steps[index], index, italian)).ToArray());
        }

        // The confirmation belongs to the active editor render and review
        // epoch. Recheck the exact graph and named/goal/role cards before
        // changing only the consumer list, with no possible forward edge.
        internal JoinedInputChange? TryApply(List<WorkflowStepTemplate> steps, bool ownsEditor,
            long reviewedEpoch, long currentEpoch)
        {
            if (!ownsEditor || reviewedEpoch != currentEpoch || !_before.Matches(steps)
                || _texts.Any(pair => pair.Value != (steps[pair.Key].Name, steps[pair.Key].Goal, steps[pair.Key].Role)))
                return null;
            steps[Consumer].DependsOnStepIndexes = _inputs.ToList();
            return new(steps, Consumer, _before.Inputs[Consumer]);
        }
    }

    internal sealed class JoinedInputChange
    {
        private readonly ReconnectDraftEdges _after;
        private readonly int[] _prior;
        private bool _restored;
        internal int Consumer { get; }

        internal JoinedInputChange(IReadOnlyList<WorkflowStepTemplate> steps, int consumer, int[] prior)
        {
            _after = new(steps);
            Consumer = consumer;
            _prior = prior.ToArray();
        }

        internal bool CanUndo(IReadOnlyList<WorkflowStepTemplate> steps) => !_restored && _after.Matches(steps);

        internal bool TryUndo(List<WorkflowStepTemplate> steps)
        {
            if (!CanUndo(steps)) return false;
            steps[Consumer].DependsOnStepIndexes = _prior.ToList();
            _restored = true;
            return true;
        }
    }

    internal static DuplicatedStep? DuplicateWithUndo(List<WorkflowStepTemplate> steps, int index) =>
        TryDuplicate(steps, index) ? new DuplicatedStep(steps, index + 1) : null;

    // Append an exact, independent copy without redirecting the original's
    // existing consumers. Its inputs keep their stored priority.
    internal static DuplicatedStep? DuplicateAtEndWithUndo(List<WorkflowStepTemplate> steps, int index)
    {
        int position = steps.Count;
        return TryInsert(steps, position, duplicateIndex: index) ? new DuplicatedStep(steps, position) : null;
    }

    internal sealed class DuplicatedDraftRange
    {
        private readonly WorkflowStepTemplate[] _order;
        private readonly List<WorkflowStepTemplate> _copies;
        internal int FirstCopy { get; }

        internal DuplicatedDraftRange(IReadOnlyList<WorkflowStepTemplate> steps, int firstCopy, int length)
        {
            FirstCopy = firstCopy;
            _order = steps.ToArray();
            _copies = Copy(steps.Skip(firstCopy).Take(length));
        }

        private bool IsCopy(int index) => index >= FirstCopy && index - FirstCopy < _copies.Count;

        internal bool CanUndo(IReadOnlyList<WorkflowStepTemplate> steps)
        {
            if (!steps.SequenceEqual(_order, ReferenceEqualityComparer.Instance) || !HasCanonicalEdges(steps))
                return false;
            for (int i = 0; i < _copies.Count; i++)
            {
                var current = steps[FirstCopy + i];
                var before = _copies[i];
                if (current.Name != before.Name || current.Goal != before.Goal || current.Role != before.Role
                    || !current.DependsOnStepIndexes.SequenceEqual(before.DependsOnStepIndexes))
                    return false;
            }
            // A later original card may have been edited to consume a copy.
            // Undo must not quietly remove or retarget that new edge.
            for (int i = FirstCopy + _copies.Count; i < steps.Count; i++)
                if (steps[i].DependsOnStepIndexes.Any(IsCopy)) return false;
            return true;
        }

        internal bool TryUndo(List<WorkflowStepTemplate> steps)
        {
            if (!CanUndo(steps)) return false;
            int firstSurvivor = FirstCopy + _copies.Count;
            var revised = steps.Skip(firstSurvivor).Select(card => card.DependsOnStepIndexes.Any(input => input >= firstSurvivor)
                ? card.DependsOnStepIndexes.Select(input => input >= firstSurvivor ? input - _copies.Count : input).ToList()
                : null).ToArray();
            // Values are converted only when the corresponding original
            // shifts back. Unrelated new edits and literal fields survive.
            steps.RemoveRange(FirstCopy, _copies.Count);
            for (int i = 0; i < revised.Length; i++)
                if (revised[i] is { } inputs) steps[FirstCopy + i].DependsOnStepIndexes = inputs;
            return true;
        }
    }

    internal sealed class DraftRangeCopyReview
    {
        private readonly ReconnectDraftEdges _before;
        private readonly (string Name, string Goal, string? Role)[] _fields;
        private readonly int _first, _last;
        internal int Destination { get; }

        internal DraftRangeCopyReview(IReadOnlyList<WorkflowStepTemplate> steps, int first, int last, int destination)
        {
            _before = new(steps);
            _first = first;
            _last = last;
            Destination = destination;
            _fields = steps.Skip(first).Take(last - first + 1).Select(card => (card.Name, card.Goal, card.Role)).ToArray();
        }

        internal DuplicatedDraftRange? TryApply(List<WorkflowStepTemplate> steps) =>
            _before.Matches(steps) && steps.Skip(_first).Take(_fields.Length)
                .Select(card => (card.Name, card.Goal, card.Role)).SequenceEqual(_fields)
                ? DuplicateRange(steps, _first, _last, Destination) : null;
    }

    internal static DraftRangeCopyReview? ReviewRangeCopy(IReadOnlyList<WorkflowStepTemplate> steps,
        int first, int last, bool immediatelyAfter)
    {
        int destination = immediatelyAfter ? last + 1 : steps.Count;
        return CanCopyRange(steps, first, last, destination) ? new(steps, first, last, destination) : null;
    }

    internal static DuplicatedDraftRange? DuplicateRangeAtEndWithUndo(List<WorkflowStepTemplate> steps,
        int first, int last) => DuplicateRange(steps, first, last, steps.Count);

    private static bool CanCopyRange(IReadOnlyList<WorkflowStepTemplate> steps, int first, int last, int destination) =>
        first >= 0 && last > first && last < steps.Count && destination > last && destination <= steps.Count
        && last - first + 1 <= MaximumSteps - steps.Count && HasCanonicalEdges(steps);

    private static DuplicatedDraftRange? DuplicateRange(List<WorkflowStepTemplate> steps, int first, int last, int destination)
    {
        if (!CanCopyRange(steps, first, last, destination)) return null;

        int length = last - first + 1;
        var copies = Copy(steps.Skip(first).Take(length));
        foreach (var copy in copies)
            copy.DependsOnStepIndexes = copy.DependsOnStepIndexes
                .Select(input => input >= first ? destination + input - first : input).ToList();

        // Still the same original input cards, with unchanged order. Only
        // ordinals at or after the insertion point shift by the copy length.
        var suffix = steps.Skip(destination).Select(card => card.DependsOnStepIndexes.Any(input => input >= destination)
            ? card.DependsOnStepIndexes.Select(input => input >= destination ? input + length : input).ToList()
            : null).ToArray();
        steps.InsertRange(destination, copies);
        for (int i = 0; i < suffix.Length; i++)
            if (suffix[i] is { } inputs) steps[destination + length + i].DependsOnStepIndexes = inputs;

        return new DuplicatedDraftRange(steps, destination, length);
    }

    private static bool TryInsert(List<WorkflowStepTemplate> steps, int position, int? duplicateIndex)
    {
        if (steps.Count is < 1 or >= MaximumSteps || position < 0 || position > steps.Count
            || (duplicateIndex is { } sourceIndex && (sourceIndex < 0 || sourceIndex >= position)))
            return false;

        var seenSteps = new HashSet<WorkflowStepTemplate>(ReferenceEqualityComparer.Instance);
        var remapped = new List<int>[steps.Count];
        for (int old = 0; old < steps.Count; old++)
        {
            WorkflowStepTemplate step = steps[old];
            if (step?.DependsOnStepIndexes is not { } dependencies
                || dependencies.Count > old || !seenSteps.Add(step))
                return false;

            var seenEdges = new HashSet<int>();
            var revised = new List<int>(dependencies.Count);
            foreach (int dependency in dependencies)
            {
                if (dependency < 0 || dependency >= old || !seenEdges.Add(dependency))
                    return false;
                revised.Add(dependency >= position ? dependency + 1 : dependency);
            }
            remapped[old] = revised;
        }

        WorkflowStepTemplate insertion = new();
        if (duplicateIndex is { } sourcePosition)
        {
            WorkflowStepTemplate source = steps[sourcePosition];
            insertion.Name = source.Name;
            insertion.Goal = source.Goal;
            insertion.Role = source.Role;
            insertion.DependsOnStepIndexes = new List<int>(source.DependsOnStepIndexes);
        }

        // No validation refusal can leave a partly remapped draft.
        steps.Insert(position, insertion);
        for (int old = position; old < remapped.Length; old++)
            steps[old + 1].DependsOnStepIndexes = remapped[old];
        return true;
    }

    internal static DraftRangeRemovalReview? ReviewRangeRemoval(IReadOnlyList<WorkflowStepTemplate> steps,
        int first, int last)
    {
        if (first < 0 || last <= first || last >= steps.Count || last - first + 1 >= steps.Count
            || !HasCanonicalEdges(steps))
            return null;
        if (steps.Skip(last + 1).Any(card => card.DependsOnStepIndexes.Any(input => input >= first && input <= last)))
            return null;
        return new(steps, first, last);
    }

    internal sealed class DraftRangeRemovalReview
    {
        private readonly ReconnectDraftEdges _before;
        private readonly WorkflowStepTemplate[] _cards;
        internal int First { get; }
        internal int Last { get; }

        internal DraftRangeRemovalReview(IReadOnlyList<WorkflowStepTemplate> steps, int first, int last)
        {
            _before = new(steps);
            First = first;
            Last = last;
            _cards = Copy(steps.Skip(first).Take(last - first + 1)).ToArray();
        }

        internal RemovedDraftRange? TryApply(List<WorkflowStepTemplate> steps)
        {
            if (!_before.Matches(steps) || !_cards.Select((card, i) =>
                SameDraftCardText(card, steps[First + i])).All(matches => matches))
                return null;
            int length = _cards.Length;
            var remapped = steps.Skip(Last + 1).Select(card => card.DependsOnStepIndexes
                .Select(input => input > Last ? input - length : input).ToList()).ToArray();
            steps.RemoveRange(First, length);
            for (int i = 0; i < remapped.Length; i++)
                steps[First + i].DependsOnStepIndexes = remapped[i];
            return new(steps, First, _cards);
        }

        private static bool SameDraftCardText(WorkflowStepTemplate left, WorkflowStepTemplate right) =>
            string.Equals(left.Name, right.Name, StringComparison.Ordinal)
            && string.Equals(left.Goal, right.Goal, StringComparison.Ordinal)
            && string.Equals(left.Role, right.Role, StringComparison.Ordinal);
    }

    internal sealed class RemovedDraftRange
    {
        private readonly ReconnectDraftEdges _after;
        private readonly WorkflowStepTemplate[] _removed;
        private bool _restored;
        internal int OriginalPosition { get; }

        internal RemovedDraftRange(IReadOnlyList<WorkflowStepTemplate> steps, int position, WorkflowStepTemplate[] removed)
        {
            _after = new(steps);
            OriginalPosition = position;
            _removed = removed;
        }

        internal bool CanUndo(IReadOnlyList<WorkflowStepTemplate> steps) => !_restored && _after.Matches(steps);

        internal bool TryUndo(List<WorkflowStepTemplate> steps)
        {
            if (!CanUndo(steps)) return false;
            int length = _removed.Length;
            int first = OriginalPosition;
            var remapped = steps.Skip(first).Select(card => card.DependsOnStepIndexes
                .Select(input => input >= first ? input + length : input).ToList()).ToArray();
            // Surviving text was never replaced, and a removed card is restored
            // only from the exact pre-removal copy held by this one-use ticket.
            steps.InsertRange(first, Copy(_removed));
            for (int i = 0; i < remapped.Length; i++)
                steps[first + length + i].DependsOnStepIndexes = remapped[i];
            _restored = true;
            return true;
        }
    }

    internal sealed class DraftRangeMoveReview
    {
        private readonly ReconnectDraftEdges _before;
        internal int First { get; }
        internal int Last { get; }
        internal IReadOnlyList<int> Destinations { get; }

        internal DraftRangeMoveReview(IReadOnlyList<WorkflowStepTemplate> steps, int first, int last)
        {
            _before = new(steps);
            First = first;
            Last = last;
            Destinations = Array.AsReadOnly(Enumerable.Range(0, steps.Count - (last - first))
                .Where(target => PlanRangeMove(steps, first, last, target) is not null).ToArray());
        }

        internal MovedDraftRange? TryApply(List<WorkflowStepTemplate> steps, int target)
        {
            if (!Destinations.Contains(target) || !_before.Matches(steps)
                || PlanRangeMove(steps, First, Last, target) is not { } after) return null;
            ApplyRangeMove(steps, after);
            return new(steps, First, target, Last - First + 1);
        }
    }

    internal sealed class MovedDraftRange
    {
        private readonly ReconnectDraftEdges _after;
        private readonly int _target;
        private readonly int _length;
        private bool _restored;
        internal int OriginalPosition { get; }

        internal MovedDraftRange(IReadOnlyList<WorkflowStepTemplate> steps, int original, int target, int length)
        {
            _after = new(steps);
            OriginalPosition = original;
            _target = target;
            _length = length;
        }

        internal bool CanUndo(IReadOnlyList<WorkflowStepTemplate> steps) => !_restored && _after.Matches(steps);

        internal bool TryUndo(List<WorkflowStepTemplate> steps)
        {
            if (!CanUndo(steps) || PlanRangeMove(steps, _target, _target + _length - 1, OriginalPosition) is not { } before)
                return false;
            ApplyRangeMove(steps, before);
            _restored = true;
            return true;
        }
    }

    internal static DraftRangeMoveReview? ReviewRangeMove(IReadOnlyList<WorkflowStepTemplate> steps, int first, int last) =>
        first >= 0 && last > first && last < steps.Count && HasCanonicalEdges(steps)
            ? new(steps, first, last) : null;

    // Target is the first position of the range in the final order, not an
    // insertion position in the old order. Preserve identity and input priority.
    private static (WorkflowStepTemplate[] Cards, List<int>[] Inputs)? PlanRangeMove(
        IReadOnlyList<WorkflowStepTemplate> steps, int first, int last, int target)
    {
        int length = last - first + 1;
        if (target < 0 || target == first || target > steps.Count - length) return null;
        var order = Enumerable.Range(0, steps.Count).Where(i => i < first || i > last).ToList();
        order.InsertRange(target, Enumerable.Range(first, length));
        int[] positions = new int[steps.Count];
        for (int i = 0; i < order.Count; i++) positions[order[i]] = i;
        var inputs = new List<int>[steps.Count];
        for (int i = 0; i < order.Count; i++)
        {
            var remapped = steps[order[i]].DependsOnStepIndexes.Select(index => positions[index]).ToList();
            if (remapped.Any(index => index >= i)) return null;
            inputs[i] = remapped;
        }
        return (order.Select(index => steps[index]).ToArray(), inputs);
    }

    private static void ApplyRangeMove(List<WorkflowStepTemplate> steps,
        (WorkflowStepTemplate[] Cards, List<int>[] Inputs) plan)
    {
        for (int i = 0; i < steps.Count; i++)
        {
            steps[i] = plan.Cards[i];
            steps[i].DependsOnStepIndexes = plan.Inputs[i];
        }
    }

    internal sealed record MovedStep(int OriginalPosition, int NewPosition,
        IReadOnlyList<WorkflowStepTemplate> CurrentOrder);

    internal static MovedStep? MoveWithUndo(List<WorkflowStepTemplate> steps, int index, int target, bool direct)
    {
        if (!HasCanonicalEdges(steps) || !(direct ? TryMoveTo(steps, index, target) : TryMoveAdjacent(steps, index, target)))
            return null;
        return new(index, target, Array.AsReadOnly(steps.ToArray()));
    }

    internal static bool MatchesMoveDraft(IReadOnlyList<WorkflowStepTemplate> steps, MovedStep moved) =>
        steps.SequenceEqual(moved.CurrentOrder, ReferenceEqualityComparer.Instance);

    internal static bool TryUndoMove(List<WorkflowStepTemplate> steps, MovedStep moved) =>
        MatchesMoveDraft(steps, moved) && HasCanonicalEdges(steps)
        && TryMoveTo(steps, moved.NewPosition, moved.OriginalPosition);

    internal static bool TryMoveAdjacent(List<WorkflowStepTemplate> steps, int index, int target) =>
        Math.Abs((long)target - index) == 1 && TryMoveTo(steps, index, target);

    // Insert at the final target index, keeping the intervening cards in order. Validate
    // all remapped edges before applying anything; no partial move or dependency loss.
    internal static bool TryMoveTo(List<WorkflowStepTemplate> steps, int index, int target)
    {
        if (steps.Count is < 2 or > MaximumSteps || index < 0 || target < 0
            || index >= steps.Count || target >= steps.Count || index == target)
            return false;

        int Remap(int value)
        {
            if (value == index) return target;
            if (index < target && value > index && value <= target) return value - 1;
            if (target < index && value >= target && value < index) return value + 1;
            return value;
        }

        var remapped = new List<int>[steps.Count];
        for (int old = 0; old < steps.Count; old++)
        {
            if (steps[old]?.DependsOnStepIndexes is not { } dependencies) return false;
            int destination = Remap(old);
            var revised = new List<int>(dependencies.Count);
            foreach (int dependency in dependencies)
            {
                if (dependency < 0 || dependency >= old || Remap(dependency) >= destination)
                    return false;
                revised.Add(Remap(dependency));
            }
            remapped[destination] = revised;
        }

        WorkflowStepTemplate moved = steps[index];
        steps.RemoveAt(index);
        steps.Insert(target, moved);
        for (int i = 0; i < steps.Count; i++)
            steps[i].DependsOnStepIndexes = remapped[i];
        return true;
    }

    internal static string? ValidateForSave(string name, string? description,
        IReadOnlyList<WorkflowStepTemplate> steps, bool italian)
    {
        if (Validate(name, steps, italian) is { } problem) return problem;
        string Invalid(string en, string it) => italian
            ? it + " contiene testo Unicode non valido. Correggilo prima di salvare."
            : en + " contains invalid Unicode text. Correct it before saving.";
        if (!CanEncodeLiteralText(name))
            return Invalid("The workflow name", "Il nome del workflow");
        if (description is not null && !CanEncodeLiteralText(description))
            return Invalid("The description", "La descrizione");
        for (int i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            int number = i + 1;
            if (step.Name is { } title && !CanEncodeLiteralText(title))
                return Invalid($"Step {number} name", $"Il nome del passaggio {number}");
            if (!CanEncodeLiteralText(step.Goal))
                return Invalid($"Step {number} goal", $"L’obiettivo del passaggio {number}");
            if (step.Role is { } role && !CanEncodeLiteralText(role))
                return Invalid($"Step {number} role", $"Il ruolo del passaggio {number}");
        }
        return null;
    }

    internal static string? Validate(string? name, IReadOnlyList<WorkflowStepTemplate> steps, bool italian)
    {
        string Text(string en, string it) => italian ? it : en;
        if (string.IsNullOrWhiteSpace(name)) return Text("Enter a workflow name.", "Inserisci il nome del workflow.");
        if (steps.Count is < 1 or > MaximumSteps)
            return Text("A workflow needs between 1 and 64 steps.", "Un workflow deve contenere da 1 a 64 passaggi.");
        var cards = new HashSet<WorkflowStepTemplate>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < steps.Count; i++)
        {
            string label = Text("Step ", "Passaggio ") + (i + 1) + ": ";
            if (steps[i] is not { } step || !cards.Add(step))
                return label + Text("the draft card is missing or reused. Restore this step before saving.",
                    "la scheda è mancante o riutilizzata. Ripristina il passaggio prima di salvare.");
            if (string.IsNullOrWhiteSpace(step.Goal))
                return label + Text("enter a goal.", "inserisci un obiettivo.");
            if (step.Goal.Length > MaximumGoalCharacters)
                return label + Text("the goal exceeds 16,000 characters.", "l’obiettivo supera i 16.000 caratteri.");
            if (step.DependsOnStepIndexes is not { Count: <= MaximumSteps } inputs)
                return label + Text("the input list is missing or too large. Restore the inputs before saving.",
                    "l’elenco degli input è mancante o troppo grande. Ripristina gli input prima di salvare.");
            var unique = new HashSet<int>();
            foreach (int dependency in inputs)
            {
                if (dependency < 0 || dependency >= i)
                    return label + Text("dependency ", "la dipendenza ") + ((long)dependency + 1)
                        + Text(" must point to an earlier step.", " deve indicare un passaggio precedente.");
                if (!unique.Add(dependency))
                    return label + Text("an input is repeated. Review and remove the repeated entry before saving.",
                        "un input è ripetuto. Verifica e rimuovi la voce ripetuta prima di salvare.");
            }
        }
        return null;
    }
}
