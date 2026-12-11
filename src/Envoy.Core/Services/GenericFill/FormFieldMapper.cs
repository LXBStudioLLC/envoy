using Envoy.Core.Models;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Envoy.Core.Services;

/// <summary>
/// Maps enumerated form fields to (action, value-source) using the LLM
/// (APP-09). The plan's values are constrained to references:
/// "<c>pf:</c>{key}" for profile-catalog keys and "<c>#</c>{id}" for
/// answer-bank candidate ids — free-form invented strings in the plan are
/// rejected at validation, which is what turns "an LLM fills your form" from
/// a trust problem into a structurally-bounded one.
/// </summary>
public sealed class FormFieldMapper
{
    /// <summary>Maximum fields sent in ONE mapping call (keeps the prompt bounded).</summary>
    public const int MaxFieldsPerCall = 80;

    private readonly OllamaService _llm;
    private readonly IAnswerBankRepository _bank;
    private readonly ILogger<FormFieldMapper>? _log;

    public FormFieldMapper(OllamaService llm, IAnswerBankRepository bank, ILogger<FormFieldMapper>? log = null)
    {
        _llm = llm;
        _bank = bank;
        _log = log;
    }

    /// <summary>Validate + normalize a raw plan coming from the model. The
    /// offered candidates carry theresolved answer text / toggle truth so a
    /// plan can only reference slots that were actually pre-validated.</summary>
    public static List<FieldPlan> Validate(
        IReadOnlyList<FormFieldInfo> fields,
        IReadOnlyList<RawPlanItem> rawPlans,
        IReadOnlyList<SlotCandidate> candidates)
    {
        var bankCount = candidates.Count;
        var plans = new List<FieldPlan>();
        var seen = new HashSet<int>();

        foreach (var raw in rawPlans)
        {
            if (raw.Index < 0 || raw.Index >= fields.Count)
                continue; // out-of-range index: ignore, the field itself gets a needs-human default below

            if (!seen.Add(raw.Index))
                continue; // duplicate plan for one field: first-wins

            var field = fields[raw.Index];
            var action = ParseAction(raw.Action);
            var valueSource = raw.ValueSource?.Trim();

            if (action is FieldPlanAction.Skip or FieldPlanAction.NeedsHuman)
            {
                plans.Add(new FieldPlan(raw.Index, action, null, raw.Note));
                continue;
            }

            // Action must match the widget type.
            var typeOk = action switch
            {
                FieldPlanAction.Fill => FormFieldInfo.FillableTypes.Contains(field.Type),
                FieldPlanAction.Select => field.Type == "select",
                FieldPlanAction.Toggle => field.Type is "checkbox" or "radio",
                FieldPlanAction.Upload => field.Type == "file",
                _ => false
            };

            if (!typeOk)
            {
                var note = field.HandOffNote.Length > 0
                    ? field.HandOffNote
                    : "action/type mismatch";
                plans.Add(new FieldPlan(raw.Index, FieldPlanAction.NeedsHuman, null, note));
                continue;
            }

            // ── Per-action value-source checks (each action decides its own grammar) ──

            if (action == FieldPlanAction.Select)
            {
                // Audit fix: the raw-option-text loophole is closed. The value
                // source must be bound to real data — a stored bank slot whose
                // text was pre-matched to this question, or a whitelisted
                // profile key — never a free option text the model picked.
                // Membership against the offered options is checked at
                // execution (SelectOptionAsync is exact-match-only).
                var acceptable = (valueSource?.StartsWith("pf:", StringComparison.OrdinalIgnoreCase) == true
                                 && FormProfileCatalog.IsKnownKey(valueSource[3..]))
                                || IsBoundSource(valueSource, field, candidates);
                if (!acceptable)
                {
                    plans.Add(new FieldPlan(raw.Index, FieldPlanAction.NeedsHuman, null,
                        "select must come from a stored answer (#bank) or profile field (pf:), never invented option text"));
                    continue;
                }
                plans.Add(new FieldPlan(raw.Index, action, valueSource, raw.Note));
                continue;
            }

            if (action == FieldPlanAction.Toggle)
            {
                // pf:true / pf:false directly, or a bank candidate slot whose
                // stored answer normalized to a truth value at candidate
                // build time AND which was built for THIS field (binding,
                // audit fix: slots were addressable across fields, so a
                // sponsorship-question slot could click an authorization
                // box). Prose-answered toggles were never offered, so a
                // model cannot click prose — the grammar blocks it.
                var acceptable = valueSource?.ToLowerInvariant() is "pf:true" or "pf:false"
                    || IsBoundSource(valueSource, field, candidates);

                if (!acceptable)
                {
                    plans.Add(new FieldPlan(raw.Index, FieldPlanAction.NeedsHuman, null, "toggle must be pf:true / pf:false / #bank"));
                    continue;
                }
                plans.Add(new FieldPlan(raw.Index, action, valueSource, raw.Note));
                continue;
            }

            if (string.IsNullOrWhiteSpace(valueSource))
            {
                plans.Add(new FieldPlan(raw.Index, FieldPlanAction.NeedsHuman, null, "empty value"));
                continue;
            }

            if (valueSource.StartsWith("pf:", StringComparison.OrdinalIgnoreCase))
            {
                var key = valueSource[3..];
                if (!FormProfileCatalog.IsKnownKey(key))
                {
                    plans.Add(new FieldPlan(raw.Index, FieldPlanAction.NeedsHuman, null, "unknown profile key"));
                    continue;
                }
                plans.Add(new FieldPlan(raw.Index, action, valueSource, raw.Note));
                continue;
            }

            if (valueSource.StartsWith("#", StringComparison.Ordinal) &&
                int.TryParse(valueSource[1..], out var bankId) &&
                bankId >= 0 && bankId < bankCount &&
                candidates[bankId].Text is not null &&
                candidates[bankId].FieldIndex == field.Index)   // audit fix: slots address only the field they were matched for
            {
                plans.Add(new FieldPlan(raw.Index, action, "#" + bankId, raw.Note));
                continue;
            }

            // Anything else — free text, invented profile keys, phantom bank
            // ids — is an invention attempt: refuse to a human hand.
            plans.Add(new FieldPlan(raw.Index, FieldPlanAction.NeedsHuman, null, "invented value refused"));
        }

        // Fields with NO plan default to needs-human (never silently left).
        foreach (var field in fields.Take(MaxFieldsPerCall))
        {
            if (!seen.Contains(field.Index))
                plans.Add(new FieldPlan(field.Index, FieldPlanAction.NeedsHuman, null, "unmapped"));
        }

        return plans;
    }

    /// <summary>
    /// A "#bank" reference is bound when the slot exists, carries data, and was
    /// built for this exact field (the matcher ran per field label). Used by
    /// the fill, select and toggle grammars so a slot matched for one question
    /// can never answer another field's question with similar wording.
    /// </summary>
    private static bool IsBoundSource(string? valueSource, FormFieldInfo field, IReadOnlyList<SlotCandidate> candidates) =>
        valueSource is not null
        && valueSource.StartsWith("#", StringComparison.Ordinal)
        && int.TryParse(valueSource[1..], out var slot)
        && slot >= 0 && slot < candidates.Count
        && candidates[slot].FieldIndex == field.Index
        && (candidates[slot].Text is not null || candidates[slot].Truth is not null);

    private static FieldPlanAction ParseAction(string? action) => action?.Trim().ToLowerInvariant() switch
    {
        "fill" => FieldPlanAction.Fill,
        "select" => FieldPlanAction.Select,
        "toggle" => FieldPlanAction.Toggle,
        "upload" => FieldPlanAction.Upload,
        "skip" => FieldPlanAction.Skip,
        "needs_human" => FieldPlanAction.NeedsHuman,
        _ => FieldPlanAction.NeedsHuman
    };

    /// <summary>Real implementation: prompt + parse + validate.</summary>
    public async Task<(List<FieldPlan> Plans, IReadOnlyList<SlotCandidate> Slots, string? Error)> MapAsync(
        IReadOnlyList<FormFieldInfo> fields,
        MasterProfile profile,
        CancellationToken ct = default)
    {
        var boundedFields = fields.Take(MaxFieldsPerCall).ToList();
        if (boundedFields.Count == 0)
            return (new List<FieldPlan>(), Array.Empty<SlotCandidate>(), null);

        var bankEntries = await _bank.GetAllAsync(ct);

        // Match live question labels to the bank BEFORE the model: the only
        // bank candidates offered are ones the fuzzy matcher already trusts.
        // Checkbox/radio labels are offered only when the stored answer
        // normalizes to a truth value — prose-answered toggles get no slot,
        // so the model literally cannot reference them.
        var slots = new List<SlotCandidate>();
        foreach (var field in boundedFields)
        {
            if (!FormFieldPrompts.QuestionLikely(field.Label, field.Type))
                continue;

            if (AnswerBankMatcher.FindBest(bankEntries, field.Label, out _) is not { } hit)
                continue;

            if (field.Type is "checkbox" or "radio")
            {
                var truth = NormalizeTruth(hit.Answer);
                if (truth is null)
                    continue; // prose answer: no slot → no way to reference it
                slots.Add(new SlotCandidate(slots.Count, bankEntries.IndexOf(hit), hit, field.Label, null, truth, field.Index));
            }
            else
            {
                slots.Add(new SlotCandidate(slots.Count, bankEntries.IndexOf(hit), hit, field.Label, hit.Answer, null, field.Index));
            }
        }

        var (prompt, system) = FormFieldPrompts.BuildPrompt(boundedFields, profile, slots);

        try
        {
            var response = await _llm.CompleteJsonAsync<MapperPayload>(prompt, system, ct: ct);
            if (response?.Plans is not { Count: > 0 })
            {
                _log?.LogWarning("Field mapping returned no plan; fields fall back to needs-human");
                return (Validate(boundedFields, new List<RawPlanItem>(), slots), slots, null);
            }

            return (Validate(boundedFields, response.Plans, slots), slots, null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Field mapping failed");
            return (new List<FieldPlan>(), Array.Empty<SlotCandidate>(), ex.Message);
        }
    }

    /// <summary>
    /// Read-through normalization of a stored answer to a checkbox truth
    /// value. Unambiguous yes/no affirmatives/denials only; anything else is
    /// null — prose never becomes a click.
    /// </summary>
    /// <remarks>
    /// Audit fix (question-blind polarity): the old rules hard-coded
    /// "requires sponsorship" as false (right for "are you authorized…",
    /// backwards for "do you require sponsorship?") and treated anything
    /// starting with "no" as a definite No — so "none", "not sure" and "not
    /// applicable" clicked checkboxes. Without the question in hand, polarity
    /// comes only from an unambiguous yes/no word.
    /// </remarks>
    public static bool? NormalizeTruth(string? answerText)
    {
        var answer = answerText?.Trim().ToLowerInvariant() ?? string.Empty;
        if (answer.Length == 0) return null;

        if (answer is "yes" or "y" or "true" or "1" or "checked" or "agree" or "i agree" or "confirmed" or "eligible")
            return true;
        if (answer is "no" or "n" or "false" or "0" or "unchecked" or "disagree" or "declined")
            return false;

        // Prefixes ("Yes (US citizen)", "No - not over 18") read only on the
        // FIRST word, stripped of trailing punctuation — and only against the
        // same unambiguous words, so "none"/"not sure" never click.
        var first = answer.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0].TrimEnd('.', ',', '!', ';', ':', '-');
        if (first is "yes" or "y" or "true" or "confirmed" or "agree")
            return true;
        if (first is "no" or "n" or "false" or "declined" or "disagree")
            return false;

        return null;
    }

    /// <summary>One offered bank candidate: the slot the plan may reference,
    /// the field it was matched for, plus the pre-resolved text (fills) or
    /// truth (toggles) it carries. <see cref="FieldIndex"/> is the binding
    /// that keeps a slot matched for one question from answering another.</summary>
    public sealed record SlotCandidate(
        int Slot,
        int BankId,
        AnswerBankEntry Entry,
        string LiveLabel,
        string? Text,
        bool? Truth,
        int FieldIndex);

    /// <summary>What the model must produce; permissive on the wire, strict at validation.</summary>
    public sealed class MapperPayload
    {
        [JsonPropertyName("fields")]
        public List<RawPlanItem> Plans { get; set; } = new();
    }

    public sealed record RawPlanItem(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("action")] string? Action,
        [property: JsonPropertyName("value_source")] string? ValueSource,
        [property: JsonPropertyName("note")] string? Note);
}

