namespace Envoy.Core.Services;

/// <summary>
/// One interactive widget on an application form, enumerated by the DOM scan
/// (APP-09). Selector is the stable handle every later step uses.
/// </summary>
public sealed record FormFieldInfo(
    int Index,
    string Type,
    string Label,
    string Selector,
    bool Required,
    IReadOnlyList<string> Options,
    string CurrentValue)
{
    /// <summary>Text-like fields that the Fill action may target.</summary>
    public static readonly HashSet<string> FillableTypes = new(StringComparer.OrdinalIgnoreCase)
        { "text", "email", "tel", "url", "number", "textarea" };

    /// <summary>
    /// Fields the engine surfaces but never automates (wave 16): native date
    /// pickers can't be verified (what format does the site want?), custom
    /// dropdowns (listbox/combobox roles) have site-specific DOM — both land
    /// needs-human with a hand-off reason instead of being invisible.
    /// </summary>
    public static readonly HashSet<string> HumanOnlyTypes = new(StringComparer.OrdinalIgnoreCase)
        { "date", "datetime-local", "month", "time", "week", "custom_select" };

    /// <summary>The plain-language hand-off reason for a human-only widget (empty when automatable).</summary>
    public string HandOffNote => Type.ToLowerInvariant() switch
    {
        "date" or "datetime-local" or "month" or "week" or "time" => "a native date field — choose by hand",
        "custom_select" => "a custom dropdown — pick by hand",
        _ => string.Empty
    };
}

/// <summary>What the mapper wants done with a field.</summary>
public enum FieldPlanAction
{
    Fill,
    Select,
    Toggle,
    Upload,
    Skip,
    NeedsHuman
}

/// <summary>
/// One mapped field. VALUE IS STRUCTURALLY CONSTRAINED: it must be
/// "<c>pf:</c>{key}" (a whitelisted profile key) or "<c>#</c>{id}" (an answer-bank
/// entry id handed to the mapper as a candidate). Free-form invented values in
/// the plan are rejected at validation — the invention ban is enforced by
/// shape, not by trusting the model.
/// </summary>
public sealed record FieldPlan(int Index, FieldPlanAction Action, string? ValueSource, string? Note);

/// <summary>Honest outcome of a generic fill run (APP-05 discipline applies here too).</summary>
public sealed class GenericFillResult
{
    public int FieldCount { get; init; }
    public int FilledCount { get; init; }
    /// <summary>Fields the mapper could not safely answer; the user fills these by hand.</summary>
    public IReadOnlyList<string> NeedsHuman { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Wave 14 (learning loop): the actual FormFieldInfo of the needs-human
    /// fields, so the orchestrator can re-enumerate the page after the user's
    /// pass and harvest what they typed into the answer bank.
    /// </summary>
    public IReadOnlyList<FormFieldInfo> NeedsHumanFields { get; init; } = Array.Empty<FormFieldInfo>();
}
