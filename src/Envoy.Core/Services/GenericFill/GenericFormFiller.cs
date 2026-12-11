using Envoy.Core.Models;
using Microsoft.Extensions.Logging;

namespace Envoy.Core.Services;

/// <summary>
/// The generic auto-fill pipeline (APP-09): enumerate → map → actuate. The
/// orchestrator falls back to this when no hand template matches the page, so
/// any mainstream ATS becomes fillable; per-field results are honest and
/// unmapped/unsafe fields surface for human hands (never invented).
/// </summary>
public sealed class GenericFormFiller
{
    private readonly IFormFieldEnumerator _enumerator;
    private readonly IFormFieldActuator _actuator;
    private readonly FormFieldMapper _mapper;
    private readonly ILogger<GenericFormFiller>? _log;
    private IReadOnlyList<FormFieldMapper.SlotCandidate> _slots = Array.Empty<FormFieldMapper.SlotCandidate>();

    public GenericFormFiller(IFormFieldEnumerator enumerator, IFormFieldActuator actuator,
        FormFieldMapper mapper, ILogger<GenericFormFiller>? log = null)
    {
        _enumerator = enumerator;
        _actuator = actuator;
        _mapper = mapper;
        _log = log;
    }

    /// <summary>
    /// Fill what can be filled. The resume upload is handled here (when the
    /// tailored PDF exists at the shared sanitized path); everything else comes
    /// from the mapped plan. Returns an honest result summary for the
    /// confirmation gate.
    /// </summary>
    public async Task<GenericFillResult> FillAsync(
        TailoredProfile tailored,
        MasterProfile profile,
        CancellationToken ct = default)
    {
        // Wave 15 (multi-step forms): a fill is now a LOOP — fill the visible
        // step, click a SAFE Continue/Next (never anything submit-adjacent,
        // never the same button twice, at most 4 passes), wait for the step
        // to mount, and repeat. Later steps (cover letter sections, review
        // preambles) fill themselves; the final send stays the human's.
        var totalFilled = 0;
        var totalFieldCount = 0;
        var needsHuman = new List<string>();
        var needsHumanFields = new List<FormFieldInfo>();
        var notes = new List<string>();
        var clickedNav = new HashSet<string>();
        const int MaxPasses = 4;

        for (var pass = 1; pass <= MaxPasses; pass++)
        {
            ct.ThrowIfCancellationRequested();

            var fields = await _enumerator.EnumerateAsync(ct);
            if (fields.Count == 0)
            {
                if (pass == 1)
                    return new GenericFillResult { FieldCount = 0, FilledCount = 0, Notes = new[] { "No fillable form fields were found on this page." } };
                totalFieldCount += 0;
                break;
            }

            List<FieldPlan> plans;
            IReadOnlyList<FormFieldMapper.SlotCandidate> slots;
            string? error;

            try
            {
                (plans, slots, error) = await _mapper.MapAsync(fields, profile, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // A bank/LLM hiccup must degrade to the honest needs-human result,
                // not abort the whole fill out of the loop.
                _log?.LogWarning(ex, "Generic fill aborted: mapping threw ({Error})", ex.Message);
                (plans, slots, error) = (new List<FieldPlan>(), Array.Empty<FormFieldMapper.SlotCandidate>(), ex.Message);
            }

            if (error is not null)
            {
                _log?.LogWarning("Generic fill aborted: mapping failed ({Error})", error);
                // Audit fix: a mapping failure reported ZERO needs-human fields,
                // so anything keyed on NeedsHuman.Count believed nothing needed a
                // human on a page where everything does. Every field is owed to
                // the human here, honestly.
                totalFieldCount += fields.Count;
                needsHuman.AddRange(fields.Select(f => string.IsNullOrWhiteSpace(f.Label) ? $"field {f.Index} (mapping failed)" : f.Label + " (mapping failed)"));
                needsHumanFields.AddRange(fields);
                notes.Add($"Mapping failed: {error}");
                break;
            }

            var plansByIndex = plans.ToDictionary(p => p.Index);
            var filledIndexes = new HashSet<int>();
            var passFilled = 0;
            totalFieldCount += fields.Count;

            foreach (var field in fields)
            {
                ct.ThrowIfCancellationRequested();

                var plan = plansByIndex.TryGetValue(field.Index, out var p)
                    ? p
                    : new FieldPlan(field.Index, FieldPlanAction.NeedsHuman, null, "unmapped");

                // Per-field containment (audit fix): one throwing actuation — an
                // invalid selector, a dead tab, one slow CDP command — used to
                // abort the whole run, discarding every already-filled field and
                // the needs-human list. A failed field is a needs-human field.
                try
                {
                    switch (plan.Action)
                    {
                        case FieldPlanAction.Fill:
                            {
                                string? value;
                                if (plan.ValueSource is not null && plan.ValueSource.StartsWith("#", StringComparison.Ordinal)
                                    && int.TryParse(plan.ValueSource[1..], out var fillSlot)
                                    && fillSlot >= 0 && fillSlot < slots.Count)
                                    value = slots[fillSlot].Text; // stored answer text, pre-matched to the question label
                                else
                                    value = FormProfileCatalog.Resolve(ExtractSource(plan.ValueSource), profile);

                                if (value is not null)
                                {
                                    if (await _actuator.FillTextAsync(field.Selector, value, ct))
                                    {
                                        passFilled++;
                                        filledIndexes.Add(field.Index);
                                    }
                                    else
                                    {
                                        needsHuman.Add(field.Label + " (element not found or the value did not stick)");
                                        notes.Add($"fill failed: {field.Label}");
                                    }
                                }
                                else
                                {
                                    needsHuman.Add(field.Label + $" (profile has no '{ExtractSource(plan.ValueSource)}' value)");
                                }
                                break;
                            }

                        case FieldPlanAction.Select:
                            {
                                // Audit fix: select plans are now bound sources (pf: or
                                // #bank). The resolved text must still hit an exact
                                // offered option at execution (SelectOptionAsync is
                                // exact-match-only); a null resolution or a miss is
                                // needs-human, never a wrong pick.
                                string? option = plan.ValueSource?.StartsWith("pf:", StringComparison.OrdinalIgnoreCase) == true
                                    ? FormProfileCatalog.Resolve(plan.ValueSource[3..], profile)
                                    : plan.ValueSource is not null
                                        && plan.ValueSource.StartsWith("#", StringComparison.Ordinal)
                                        && int.TryParse(plan.ValueSource[1..], out var selSlot)
                                        && selSlot >= 0 && selSlot < slots.Count
                                        ? slots[selSlot].Text
                                        : null;

                                if (option is not null && option.Length > 0
                                    && await _actuator.SelectOptionAsync(field.Selector, option, ct))
                                {
                                    passFilled++;
                                    filledIndexes.Add(field.Index);
                                }
                                else
                                {
                                    needsHuman.Add(field.Label + " (option missing at execution time)");
                                }
                                break;
                            }

                        case FieldPlanAction.Toggle:
                            {
                                // pf:true / pf:false directly, or a bank slot whose
                                // stored answer pre-normalized to a truth value at
                                // candidate build. Prose answers were never slotted,
                                // so prose never clicks.
                                bool? want;
                                if (plan.ValueSource?.ToLowerInvariant() is "pf:true" or "pf:false")
                                {
                                    want = plan.ValueSource.EndsWith("true", StringComparison.OrdinalIgnoreCase);
                                }
                                else if (plan.ValueSource is not null
                                    && plan.ValueSource.StartsWith("#", StringComparison.Ordinal)
                                    && int.TryParse(plan.ValueSource[1..], out var toggleSlot)
                                    && toggleSlot >= 0 && toggleSlot < slots.Count)
                                {
                                    want = slots[toggleSlot].Truth;
                                }
                                else
                                {
                                    want = null;
                                }

                                if (want is null)
                                {
                                    needsHuman.Add(field.Label + " (stored answer does not read as yes/no)");
                                    notes.Add($"toggle unresolved: {field.Label}");
                                    break;
                                }

                                if (await _actuator.SetCheckedAsync(field.Selector, want.Value, ct))
                                {
                                    passFilled++;
                                    filledIndexes.Add(field.Index);
                                }
                                else
                                    needsHuman.Add(field.Label + " (control not found)");
                                break;
                            }

                        case FieldPlanAction.Upload:
                            {
                                var pdfPath = ResumeFilePath.For(tailored.TailoredData.Name, tailored.Company, tailored.JobTitle);
                                if (File.Exists(pdfPath) && await _actuator.UploadFileAsync(field.Selector, pdfPath, ct))
                                {
                                    passFilled++;
                                    filledIndexes.Add(field.Index);
                                }
                                else if (field.Selector.StartsWith('{'))
                                    needsHuman.Add(field.Label + " (the file input lives inside an iframe or shadow tree — attach the resume by hand)");
                                else
                                    needsHuman.Add(field.Label + " (resume file not found or upload rejected)");
                                break;
                            }

                        case FieldPlanAction.Skip:
                            break;

                        case FieldPlanAction.NeedsHuman:
                        default:
                            // Wave 16: a human-only widget type says so in plain
                            // language (native date field / custom dropdown),
                            // whether or not the model produced a note.
                            var handOff = field.HandOffNote;
                            needsHuman.Add(field.Label +
                                (handOff.Length > 0 ? $" ({handOff})" : "") +
                                (plan.Note is null ? "" : $" ({plan.Note})"));
                            break;                    }
                }
                catch (Exception ex)
                {
                    needsHuman.Add(field.Label + " (actuation error: " + ex.Message + ")");
                    notes.Add($"actuation error: {field.Label}");
                    _log?.LogWarning(ex, "Generic fill actuation failed for {Label}", field.Label);
                }
            }

            totalFilled += passFilled;
            needsHumanFields.AddRange(fields.Where(f =>
                !filledIndexes.Contains(f.Index)
                && (!plansByIndex.TryGetValue(f.Index, out var passPlan) || passPlan.Action != FieldPlanAction.Skip)));

            _log?.LogInformation("Generic fill pass {Pass}: {Fields} fields, {Filled} filled", pass, fields.Count, passFilled);

            // Multi-step navigation (wave 15): a SAFE continue button only.
            var navs = await _actuator.FindNavigationButtonsAsync(ct);
            var candidate = navs.FirstOrDefault(n =>
                FormStepNav.IsSafeNavigationText(n.Text) && clickedNav.Add(n.Selector));
            var target = (Text: candidate.Text, Selector: candidate.Selector);
            if (string.IsNullOrEmpty(target.Text) || string.IsNullOrEmpty(target.Selector))
                break;

            var advanced = await _actuator.ClickByCssAsync(target.Selector, ct);
            if (!advanced)
                break;

            // Give the next step time to mount before the next enumeration.
            try { await Task.Delay(1200, ct); } catch (OperationCanceledException) { throw; }
        }

        _log?.LogInformation(
            "Generic fill done: {Count} fields across {Passes} step(s), {Filled} filled, {Human} need a human",
            totalFieldCount, 4 /*informational cap*/, totalFilled, needsHuman.Count);

        return new GenericFillResult
        {
            FieldCount = totalFieldCount,
            FilledCount = totalFilled,
            NeedsHuman = needsHuman,
            NeedsHumanFields = needsHumanFields,
            Notes = notes
        };
    }

    /// <summary>
    /// Wave 14 (the learning loop): after the user's hand-off pass on a
    /// generic fill, re-enumerate the page and read back what they typed into
    /// the needs-human fields. Returns (question, answer) pairs ready for the
    /// answer bank — the next application with the same questions maps itself.
    /// Toggles read back as Yes/No from the checked state; selects read the
    /// option text. Nothing the user left empty is harvested.
    /// </summary>
    public async Task<List<(string Question, string Answer)>> HarvestUserAnswersAsync(
        IReadOnlyList<FormFieldInfo> needsHumanFields,
        CancellationToken ct = default)
    {
        var results = new List<(string, string)>();
        if (needsHumanFields.Count == 0)
            return results;

        var after = await _enumerator.EnumerateAsync(ct);

        foreach (var beforeField in needsHumanFields)
        {
            var label = beforeField.Label.Trim();
            if (label.Length < 4)
                continue; // too thin to ever bank-match; skip noise

            // Re-enumeration can reorder (dynamic forms): match by question label.
            var afterField = after.FirstOrDefault(a =>
                string.Equals(a.Label.Trim(), label, StringComparison.OrdinalIgnoreCase));
            if (afterField is null)
                continue;

            var answer = afterField.CurrentValue?.Trim() ?? string.Empty;
            if (answer.Length == 0)
                continue; // the user skipped it too — nothing to learn

            if (beforeField.Type is "checkbox" or "radio")
            {
                if (answer.StartsWith("checked", StringComparison.OrdinalIgnoreCase))
                    answer = "Yes";
                else if (answer.StartsWith("unchecked", StringComparison.OrdinalIgnoreCase))
                    answer = "No";
                else
                    continue;
            }

            if (answer.Length > 2000) answer = answer[..2000];
            results.Add((label, answer));
        }

        _log?.LogInformation("Answer harvest: {Count} answer(s) learned from the page", results.Count);
        return results;
    }

    private static string ExtractSource(string? valueSource) =>
        valueSource?.StartsWith("pf:", StringComparison.OrdinalIgnoreCase) == true
            ? valueSource[3..]
            : valueSource ?? string.Empty;
}
