using Envoy.Core.Models;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Envoy.Core.Services;

public class Fingerprint
{
    public string? Tag { get; set; }
    public Dictionary<string, string>? Attributes { get; set; }
    [JsonPropertyName("label_text")]
    public string? LabelText { get; set; }
    [JsonPropertyName("text_content")]
    public string? TextContent { get; set; }
    [JsonPropertyName("ancestor_chain")]
    public List<string>? AncestorChain { get; set; }
    [JsonPropertyName("siblings_before")]
    public List<string>? SiblingsBefore { get; set; }
    [JsonPropertyName("siblings_after")]
    public List<string>? SiblingsAfter { get; set; }
    [JsonPropertyName("position_index")]
    public int? PositionIndex { get; set; }
}

public class TemplateStep
{
    public string Action { get; set; } = string.Empty;
    public string? Selector { get; set; }
    [JsonPropertyName("field_id")]
    public string? FieldId { get; set; }
    [JsonPropertyName("value_from")]
    public string? ValueFrom { get; set; }
    [JsonPropertyName("fallback_selector")]
    public string? FallbackSelector { get; set; }
    [JsonPropertyName("require_confirmation")]
    public bool RequireConfirmation { get; set; }

    /// <summary>
    /// APP-05: a required fill/upload that ends up skipped (element missing or
    /// no resolvable value) makes the whole run fail honestly instead of
    /// reporting a Completed application that sent nothing.
    /// </summary>
    [JsonPropertyName("required")]
    public bool Required { get; set; }

    public int Timeout { get; set; } = 5000;
    public string? Description { get; set; }
    public Fingerprint? Fingerprint { get; set; }
}

/// <summary>
/// POST-05 (APP-14 will carry the evidence): after the submit click, the engine
/// can verify the application actually went through — a URL fragment, an
/// on-page text, or an element that only exists on the post-submission page.
/// Conditions are AND-ed; every condition absent stays unverified.
/// </summary>
public class TemplateVerify
{
    [JsonPropertyName("url_contains")]
    public string? UrlContains { get; set; }
    [JsonPropertyName("text_contains")]
    public string? TextContains { get; set; }
    [JsonPropertyName("selector_present")]
    public string? SelectorPresent { get; set; }
}

public class SiteTemplate
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    [JsonPropertyName("url_match")]
    public string UrlMatch { get; set; } = string.Empty;
    public string Version { get; set; } = "1.0.0";
    public List<TemplateStep> Steps { get; set; } = new();
    [JsonPropertyName("verify")]
    public TemplateVerify? Verify { get; set; }
}

/// <summary>
/// Honest per-run accounting (APP-05): what the engine attempted, what it
/// actually filled, whether the submit click happened (SubmitClicked), and
/// whether the post-submit verify block passed. The orchestrator turns
/// required-missing skips and missing submit clicks into a Failed application
/// and verify into a Completed-with-verification evidence.
/// </summary>
public sealed class TemplateRunResult
{
    public int AttemptedCount { get; internal set; }
    public int FilledCount { get; internal set; }
    public int SkippedCount { get; internal set; }
    public int RequiredTotal { get; internal set; }
    public int RequiredMissing { get; internal set; }
    /// <summary>Total characters actually typed across fills (0 → suspicious).</summary>
    public int TypedCharacters { get; internal set; }
    public bool? VerifyPassed { get; internal set; }
    public string? VerifyNote { get; internal set; }

    /// <summary>
    /// APP-05 audit fix: evidence that the template's send actually clicked —
    /// set only by steps whose words read submit-like ("submit", "send
    /// application", "finalize", "finish application") (review pass 4: words
    /// only — `Required` was a bad proxy; a required mid-form "Continue" is
    /// gated but manufactures no evidence), or by a send-capable plain click
    /// inside the structured send window (after form data began, or in a
    /// click-only template). False means such a step was attempted but its
    /// element was missing — the orchestrator refuses "Completed" for that
    /// (the old path recorded a phantom submission). Sticky: once true, a
    /// later skipped/declined step does not erase it. Null: no send-capable
    /// step ever clicked (or the user declined the FIRST such gate, which
    /// returns before any click).
    /// </summary>
    public bool? SubmitClicked { get; internal set; }
}

public class TemplateEngine
{
    private readonly List<SiteTemplate> _templates = new();
    private readonly string _templatesPath;
    private readonly IElementLocator? _elementLocator;
    private readonly ILogger<TemplateEngine>? _log;

    public TemplateEngine(string templatesPath, IElementLocator? elementLocator = null, ILogger<TemplateEngine>? logger = null)
    {
        _templatesPath = templatesPath;
        _elementLocator = elementLocator;
        _log = logger;
        LoadTemplates();
    }

    public SiteTemplate? MatchTemplate(string url)
    {
        return _templates.FirstOrDefault(t => UrlMatchesGlob(url, t.UrlMatch));
    }

    // Glob-to-regex matching anchored at the start of the URL so that the
    // pattern 'linkedin.com/jobs/*' matches https://www.linkedin.com/jobs/...
    // but NOT notlinkedin.com/jobs/... — the old substring approach matched
    // both. Templates may omit or include the http(s):// prefix; we strip
    // it before regex-escaping so both forms work.
    private static bool UrlMatchesGlob(string url, string glob)
    {
        if (string.IsNullOrWhiteSpace(glob)) return false;
        var normalizedGlob = Regex.Replace(glob, @"^https?://", "", RegexOptions.IgnoreCase);
        var escaped = Regex.Escape(normalizedGlob).Replace("\\*", ".*");
        var pattern = $"^(?:https?://)?(?:www\\.)?{escaped}$";
        return Regex.IsMatch(url, pattern, RegexOptions.IgnoreCase);
    }

    public async Task<TemplateRunResult> ExecuteTemplateAsync(
        SiteTemplate template,
        IPageInteractor browser,
        TailoredProfile profile,
        Func<string, Task<bool>> onConfirmationRequired,
        CancellationToken ct = default)
    {
        var result = new TemplateRunResult();

        // Review pass 4 (#2/#3): the terminal-interaction rule from the last
        // delta was unsound — any interaction AFTER the send (a share click,
        // a declined "Done", a missing element) moved terminality off the
        // real send, and a template that opens a form and just FILLS it
        // booked a phantom Completed. The send window is instead defined by
        // the form data:
        //   • from the first fill/upload/select step onward, a plain click
        //     can be the send (it goes through the gate) — UNLESS its text
        //     reads as safe navigation (Continue/Next/Skip, the FormStepNav
        //     list);
        //   • in a template with NO form-data steps at all (click-only), a
        //     plain click may be sending a form the human already had open —
        //     same rule applies;
        //   • submit-worded steps (any action) are always gated+evidenced;
        //   • conditional_click steps are ALWAYS gated (they are, and are
        //     documented as, a deliberate send/open decision by the template
        //     author) but produce evidence only when word-submit-like.
        // Mid-form clicks in bundled-shaped templates (Indeed:
        // "Apply now"→fills→"Continue…"→submit) stay ungated; a template
        // that merely OPENS a form and fills it without any send step falls
        // to the honest "unconfirmed submit" failure instead of a phantom
        // Completed.
        var firstDataStepIndex = template.Steps.FindIndex(s =>
            s.Action is not null &&
            (s.Action.Equals("fill", StringComparison.OrdinalIgnoreCase)
             || s.Action.Equals("upload", StringComparison.OrdinalIgnoreCase)
             || s.Action.Equals("select", StringComparison.OrdinalIgnoreCase)));
        var hasDataSteps = firstDataStepIndex >= 0;
        var hasInteraction = template.Steps.Exists(s =>
            s.Action is not null &&
            (s.Action.Equals("click", StringComparison.OrdinalIgnoreCase)
             || s.Action.Equals("conditional_click", StringComparison.OrdinalIgnoreCase)));
        var clickOnlyTemplate = hasInteraction && !hasDataSteps;

        for (var stepIndex = 0; stepIndex < template.Steps.Count; stepIndex++)
        {
            var step = template.Steps[stepIndex];
            ct.ThrowIfCancellationRequested();

            switch (step.Action.ToLowerInvariant())
            {
                case "wait_for":
                    await WaitForElementAsync(browser, step, ct);
                    break;

                case "click":
                    result.RequiredTotal += step.Required ? 1 : 0;
                    var clickNode = await FindElementAsync(browser, step, template.Id, ct);
                    result.AttemptedCount++;

                    // Review pass 4 (#1): the send window. Words first; then
                    // any plain click that comes after form data began (or in
                    // a click-only template) is treated as send-capable
                    // unless it reads as safe navigation (Continue/Next/Skip).
                    var inSendWindow = hasDataSteps && stepIndex >= firstDataStepIndex;
                    var safeNavigation =
                        FormStepNav.IsSafeNavigationText(step.Description)
                        || FormStepNav.IsSafeNavigationText(step.Selector);
                    var isSendCapableClick =
                        IsSubmitLike(step) || ((inSendWindow || clickOnlyTemplate) && !safeNavigation);

                    if (clickNode != null)
                    {
                        if (isSendCapableClick)
                        {
                            var clickApproved = await onConfirmationRequired(step.Description ?? "Submit application?");
                            if (!clickApproved)
                                return result;
                        }
                        await browser.ClickAsync(clickNode, ct);
                        result.FilledCount++;
                        if (isSendCapableClick)
                            result.SubmitClicked = true;
                    }
                    else
                    {
                        result.SkippedCount++;
                        if (step.Required)
                            result.RequiredMissing++;
                        if (isSendCapableClick && result.SubmitClicked != true)
                            result.SubmitClicked = false;
                        _log?.LogWarning("[{Template}] click step skipped: element not found ({Selector})", template.Id, step.Selector);
                    }
                    break;

                case "fill":
                    result.RequiredTotal += step.Required ? 1 : 0;
                    var fillNode = await FindElementAsync(browser, step, template.Id, ct);
                    result.AttemptedCount++;
                    if (fillNode == null)
                    {
                        result.SkippedCount++;
                        if (step.Required)
                            result.RequiredMissing++;
                        _log?.LogWarning("[{Template}] fill step skipped: element not found ({Selector})", template.Id, step.Selector);
                        break;
                    }

                    var value = GetValueFromProfile(profile, step.ValueFrom ?? step.FieldId ?? "");
                    if (string.IsNullOrEmpty(value))
                    {
                        result.SkippedCount++;
                        if (step.Required)
                            result.RequiredMissing++;
                        _log?.LogWarning(
                            "[{Template}] fill step skipped: no value for profile field '{Field}'",
                            template.Id, step.ValueFrom ?? step.FieldId);
                        break;
                    }

                    await browser.TypeTextAsync(fillNode, value, ct);
                    result.FilledCount++;
                    result.TypedCharacters += value.Length;
                    break;

                case "upload":
                    result.RequiredTotal += step.Required ? 1 : 0;
                    var uploadNode = await FindElementAsync(browser, step, template.Id, ct);
                    result.AttemptedCount++;
                    if (uploadNode == null)
                    {
                        result.SkippedCount++;
                        if (step.Required)
                            result.RequiredMissing++;
                        _log?.LogWarning("[{Template}] upload step skipped: file input not found ({Selector})", template.Id, step.Selector);
                        break;
                    }

                    var filePath = GetValueFromProfile(profile, step.ValueFrom ?? "");
                    if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                    {
                        result.SkippedCount++;
                        if (step.Required)
                            result.RequiredMissing++;
                        _log?.LogWarning("[{Template}] upload step skipped: file missing ({Path})", template.Id, filePath);
                        break;
                    }

                    await UploadFileAsync(browser, uploadNode, filePath, ct);
                    result.FilledCount++;
                    break;

                case "select":
                    // Wave 11: the documented template action now actually runs.
                    // The value is resolved from the profile (same grammar as
                    // fill); the offered option must match EXACTLY at execution
                    // (ambiguity beats a wrong answer).
                    result.RequiredTotal += step.Required ? 1 : 0;
                    var selectValue = GetValueFromProfile(profile, step.ValueFrom ?? step.FieldId ?? "");
                    result.AttemptedCount++;

                    // Review pass 4 (#4): a select whose change event triggers
                    // the form's submit() is an ungated send path — detect the
                    // navigation and stop the run honestly instead of filling
                    // on as if only a dropdown changed.
                    var selectUrlBefore = await SafePageUrlAsync(browser, ct);
                    var selected = false;
                    if (!string.IsNullOrWhiteSpace(selectValue))
                    {
                        if (!string.IsNullOrEmpty(step.Selector))
                            selected = await browser.SelectOptionByCssAsync(step.Selector!, selectValue, ct);
                        if (!selected && !string.IsNullOrEmpty(step.FallbackSelector))
                            selected = await browser.SelectOptionByCssAsync(step.FallbackSelector!, selectValue, ct);
                    }
                    var selectUrlAfter = selected ? await SafePageUrlAsync(browser, ct) : selectUrlBefore;
                    var selectNavigated = !string.Equals(selectUrlAfter, selectUrlBefore, StringComparison.OrdinalIgnoreCase);

                    if (selected && !selectNavigated)
                    {
                        result.FilledCount++;
                    }
                    else
                    {
                        result.SkippedCount++;
                        if (selected && selectNavigated)
                        {
                            // The page submitted or navigated itself upon the
                            // change: the send state is unknown and the engine
                            // must not carry on filling a page that may no
                            // longer be the form. Evidence stays unset — the
                            // orchestrator's "unconfirmed submit" failure asks
                            // the human to check before anything is re-run.
                            _log?.LogWarning("[{Template}] select step triggered a navigation ({Url}); stopping the run for human verification", template.Id, selectUrlAfter);
                            await onConfirmationRequired("Changing a dropdown (re)loaded the page — the form may have been submitted or moved on. Check the browser; nothing further was filled.");
                            return result;
                        }
                        if (step.Required)
                            result.RequiredMissing++;
                        _log?.LogWarning(
                            "[{Template}] select step skipped: no exact option '{Option}' for ({Selector}) or value missing",
                            template.Id, selectValue, step.Selector);
                    }
                    break;

                case "conditional_click":
                    result.RequiredTotal += step.Required ? 1 : 0;

                    // The submit gate is enforced HERE, in code — not left to
                    // template data. The gate callback decides: the human-gated
                    // paths prompt the user; the Full-Auto wrapper auto-approves
                    // only when the policy allows this posting (aggregators and
                    // unknown hosts fail closed inside it). A template's
                    // `require_confirmation` flag stays advisory — a community
                    // template that forgets it can no longer auto-submit.
                    var approved = await onConfirmationRequired(step.Description ?? "Submit application?");
                    if (!approved)
                    {
                        // Verification is meaningless without a submission; the
                        // declined run is recorded as-is (no verify).
                        return result;
                    }

                    var submitNode = await FindElementAsync(browser, step, template.Id, ct);
                    result.AttemptedCount++;
                    if (submitNode != null)
                    {
                        await browser.ClickAsync(submitNode, ct);
                        result.FilledCount++;

                        // Review fix (#5): only a SUBMIT decision sets the
                        // evidence flag. A conditional_click used for a
                        // mid-form "Continue" must never satisfy the
                        // orchestrator's Completed invariant — and once true,
                        // the flag is sticky (an earlier real submit is not
                        // erased by a later skipped step).
                        if (IsSubmitStep(step))
                            result.SubmitClicked = true;

                        // APP-05: post-submit verification lives here because this
                        // is the only place that knows a submit click happened.
                        if (template.Verify != null)
                        {
                            var (passed, note) = await VerifySubmissionAsync(template.Verify, browser, ct);
                            result.VerifyPassed = passed;
                            result.VerifyNote = note;
                        }
                    }
                    else
                    {
                        result.SkippedCount++;
                        result.SubmitClicked =
                            IsSubmitStep(step) && result.SubmitClicked != true
                                ? false
                                : result.SubmitClicked;
                        if (step.Required)
                            result.RequiredMissing++;
                        _log?.LogWarning("[{Template}] conditional_click skipped: element not found ({Selector})", template.Id, step.Selector);
                    }
                    break;
            }
        }

        _log?.LogInformation(
            "Template {Id} run: attempted {Attempted}, filled {Filled}, skipped {Skipped}, required-missing {Missing}, typed {Chars} chars, verify {Verify}",
            template.Id, result.AttemptedCount, result.FilledCount, result.SkippedCount, result.RequiredMissing,
            result.TypedCharacters,
            result.VerifyPassed is null ? "n/a" : result.VerifyPassed.Value ? "passed" : "failed");

        return result;
    }

    /// <summary>Review pass 4 (#4): the page url for the select-navigate
    /// guard — never breaks the run on a transport hiccup (a null-safe blank
    /// makes the before/after comparison treat the step as non-navigating,
    /// which is the conservative fallback for an unmeasurable page).</summary>
    private static async Task<string> SafePageUrlAsync(IPageInteractor browser, CancellationToken ct)
    {
        try
        {
            return await browser.GetPageUrlAsync(ct) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Review fix (pass 2, refined pass 4): the gate cannot depend on the
    /// action name alone. A step is submit-like when its
    /// selector/description/fingerprint reads one of the final-send wordings
    /// ("submit", "send application", "finalize", "finish application");
    /// the STRUCTURAL close for wordless sends is the fill-window /
    /// click-only gate in ExecuteTemplateAsync. Conservative by design:
    /// a false "submit-like" costs one gate prompt; a false negative would
    /// be an ungated submission.
    /// </summary>
    internal static bool IsSubmitLike(TemplateStep step)
    {
        var haystack = string.Join(' ',
            step.Selector, step.FallbackSelector, step.Description,
            step.Fingerprint?.LabelText, step.Fingerprint?.TextContent,
            step.Fingerprint?.Attributes is { } attrs && attrs.TryGetValue("type", out var t) ? t : null,
            step.Fingerprint?.Attributes is { } attrs2 && attrs2.TryGetValue("id", out var idEl) ? idEl : null)
            ?? string.Empty;

        // Word list review pass 2 (#1): the obvious "submit" plus the other
        // common final-send wordings. A false positive costs one gate prompt;
        // a miss would be an ungated submission.
        return haystack.Contains("submit", StringComparison.OrdinalIgnoreCase)
            || haystack.Contains("send application", StringComparison.OrdinalIgnoreCase)
            || haystack.Contains("finalize", StringComparison.OrdinalIgnoreCase)
            || haystack.Contains("finish application", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Review pass 2 (#5): a conditional_click represents the SUBMIT decision
    /// ONLY when its words read submit-like. `Required` is a data-quality
    /// expectation for submit steps (TemplateShippingTests pins it for the
    /// bundled templates) but is NOT submit evidence — a required mid-form
    /// "Continue" must never manufacture submit evidence, and a wordless
    /// submit falls to the honest "unconfirmed" failure instead of a fake
    /// Completed. The gate still prompts on EVERY conditional_click (that is
    /// the decision step); the flag tracks only the send.
    /// </summary>
    internal static bool IsSubmitStep(TemplateStep step) => IsSubmitLike(step);

    private async Task<(bool Passed, string Note)> VerifySubmissionAsync(TemplateVerify verify, IPageInteractor browser, CancellationToken ct)
    {
        try
        {
            var checks = new List<string>();

            if (!string.IsNullOrWhiteSpace(verify.UrlContains))
            {
                var url = await browser.GetPageUrlAsync(ct) ?? string.Empty;
                var ok = url.Contains(verify.UrlContains, StringComparison.OrdinalIgnoreCase);
                checks.Add(ok ? $"url contains '{verify.UrlContains}'" : $"url no longer contains '{verify.UrlContains}'");
                if (!ok)
                    return (false, "submission could not be verified: " + string.Join("; ", checks));
            }

            if (!string.IsNullOrWhiteSpace(verify.TextContains))
            {
                var text = await browser.GetPageTextAsync(ct);
                var ok = text.Contains(verify.TextContains, StringComparison.OrdinalIgnoreCase);
                checks.Add(ok ? $"page shows '{verify.TextContains}'" : $"'{verify.TextContains}' not found on the page");
                if (!ok)
                    return (false, "submission could not be verified: " + string.Join("; ", checks));
            }

            if (!string.IsNullOrWhiteSpace(verify.SelectorPresent))
            {
                var node = await browser.QuerySelectorAsync(verify.SelectorPresent, ct);
                var ok = node != null;
                checks.Add(ok ? $"element '{verify.SelectorPresent}' present" : $"element '{verify.SelectorPresent}' absent");
                if (!ok)
                    return (false, "submission could not be verified: " + string.Join("; ", checks));
            }

            return (true, "verified: " + string.Join("; ", checks));
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Submission verification failed");
            return (false, "verification could not run: " + ex.Message);
        }
    }

    private async Task WaitForElementAsync(IPageInteractor browser, TemplateStep step, CancellationToken ct)
    {
        var timeout = TimeSpan.FromMilliseconds(step.Timeout);
        var start = DateTime.UtcNow;

        while (DateTime.UtcNow - start < timeout)
        {
            var node = await browser.QuerySelectorAsync(step.Selector ?? "", ct);
            if (node != null) return;
            await Task.Delay(500, ct);
        }
    }

    private async Task<string?> FindElementAsync(IPageInteractor browser, TemplateStep step, string templateId, CancellationToken ct)
    {
        if (_elementLocator != null)
        {
            var result = await _elementLocator.LocateAsync(step, templateId, ct);
            return result.NodeId;
        }

        if (!string.IsNullOrEmpty(step.Selector))
        {
            var node = await browser.QuerySelectorAsync(step.Selector, ct);
            if (node != null) return node;
        }

        if (!string.IsNullOrEmpty(step.FallbackSelector))
        {
            var node = await browser.QuerySelectorAsync(step.FallbackSelector, ct);
            if (node != null) return node;
        }

        return null;
    }

    private string GetValueFromProfile(TailoredProfile profile, string field)
    {
        var data = profile.TailoredData;
        var name = data.Name ?? "";
        var nameParts = name.Split(' ', 2);
        var key = (field ?? "").ToLowerInvariant();

        switch (key)
        {
            case "name": return name;
            case "first_name": return nameParts.Length > 0 ? nameParts[0] : name;
            case "last_name": return nameParts.Length > 1 ? nameParts[1] : "";
            case "email": return data.Email ?? "";
            case "contact_email": return data.Email ?? "";
            case "phone": return data.Phone ?? "";
            case "location": return data.Location ?? "";
            case "linkedin": return data.LinkedIn ?? "";
            case "linkedin_url": return data.LinkedIn ?? "";
            case "website": return data.Website ?? "";
            case "portfolio_url": return data.Website ?? "";
            case "summary": return data.Summary ?? "";
            case "org":
            case "company":
            case "current_company": return data.Experience.FirstOrDefault()?.Company ?? "";
            case "current_title": return data.Experience.FirstOrDefault()?.JobTitle ?? "";
            case "years_experience": return FormProfileCatalog.Resolve("years_experience", data) ?? "";
            case "city": return ParseLocation(data.Location, "city") ?? "";
            case "state": return ParseLocation(data.Location, "state") ?? "";
            case "zip": return ""; // no postal-code data in the model yet; falls to the human
            case "cover_letter": return profile.CoverLetterText ?? "";
            case "resume_file":
            case "generated_pdf_path":
                // Same sanitized path the PDF was written to, so the upload always finds
                // it and untrusted Company/JobTitle can't inject a traversal.
                return ResumeFilePath.For(name, profile.Company, profile.JobTitle);
        }

        // Unknown field — a real ILogger line so Release builds are debuggable
        // (Debug.WriteLine never reached a user or a log file), and an empty
        // value MUST not be typed into a live form.
        _log?.LogWarning(
            "Unknown profile field '{Field}' requested by template; the fill is skipped and counted as missing",
            field);
        return "";
    }

    /// <summary>Splits classic "City, ST" location strings (APP-10, documented field ids).</summary>
    internal static string? ParseLocation(string? location, string want)
    {
        if (string.IsNullOrWhiteSpace(location)) return null;
        var parts = location.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        if (parts.Length >= 2)
            return want == "city" ? parts[0] : parts[^1];
        return want == "city" ? parts[0] : null;
    }

    private static async Task UploadFileAsync(IPageInteractor browser, string nodeId, string filePath, CancellationToken ct)
    {
        await browser.SetFileInputAsync(nodeId, filePath, ct);
    }

    private static readonly JsonSerializerOptions TemplateJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private void LoadTemplates()
    {
        if (!Directory.Exists(_templatesPath))
            return;

        foreach (var file in Directory.GetFiles(_templatesPath, "*.json"))
        {
            try
            {
                var json = File.ReadAllText(file);
                var template = JsonSerializer.Deserialize<SiteTemplate>(json, TemplateJsonOptions);
                if (template != null)
                    _templates.Add(template);
            }
            catch (Exception ex)
            {
                _log?.LogWarning(ex, "Failed to load template {File}", file);
            }
        }
    }
}
