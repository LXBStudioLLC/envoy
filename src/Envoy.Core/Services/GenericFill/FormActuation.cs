using System.Text.Json;

namespace Envoy.Core.Services;

/// <summary>Enumerates visible form widgets of the current page (APP-09).</summary>
public interface IFormFieldEnumerator
{
    Task<List<FormFieldInfo>> EnumerateAsync(CancellationToken ct = default);
}

/// <summary>CDP-backed enumerator: runs <see cref="FormFieldsScript.Enumerate"/> and parses the result.</summary>
public sealed class CdpFormFieldEnumerator : IFormFieldEnumerator
{
    private readonly IBrowserQuery _browser;

    public CdpFormFieldEnumerator(IBrowserQuery browser)
    {
        _browser = browser;
    }

    public async Task<List<FormFieldInfo>> EnumerateAsync(CancellationToken ct = default)
    {
        var json = await _browser.EvaluateJsAsync(FormFieldsScript.Enumerate, ct);

        try
        {
            var raw = JsonSerializer.Deserialize<List<RawField>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (raw is null) return new List<FormFieldInfo>();

            // Audit fix (index identity): Index is assigned AFTER selector-less
            // entries are dropped, so identity is contiguous and equals the
            // list position everywhere (prompt, validation, filler). The old
            // enumerate-then-filter order left gaps, and the gap numbers were
            // used positionally — values could be applied to the wrong widget.
            return raw
                .Where(r => !string.IsNullOrWhiteSpace(r.Selector))
                .Select((r, i) => new FormFieldInfo(
                    Index: i,
                    Type: (r.Type ?? "text").ToLowerInvariant(),
                    Label: r.Label ?? string.Empty,
                    Selector: r.Selector!,
                    Required: r.Required,
                    Options: r.Options ?? Array.Empty<string>(),
                    CurrentValue: r.CurrentValue ?? string.Empty))
                .ToList();
        }
        catch (JsonException)
        {
            return new List<FormFieldInfo>(); // enumeration failed → generic fill honestly does nothing
        }
    }

    private sealed record RawField(
        string? Type, string? Label, string? Selector, bool Required, string[]? Options, string? CurrentValue);
}

/// <summary>Per-field DOM actions used by the generic fill (APP-09).</summary>
public interface IFormFieldActuator
{
    /// <summary>Types into a text-like element (framework-safe value-semantics; keys stay Stealth's job).</summary>
    Task<bool> FillTextAsync(string selector, string value, CancellationToken ct = default);

    /// <summary>Picks the matching option (exact match only); false when nothing matches.</summary>
    Task<bool> SelectOptionAsync(string selector, string optionText, CancellationToken ct = default);

    /// <summary>Sets a checkbox state.</summary>
    Task<bool> SetCheckedAsync(string selector, bool isChecked, CancellationToken ct = default);

    /// <summary>Attaches a resume file to a file input by selector.</summary>
    Task<bool> UploadFileAsync(string selector, string filePath, CancellationToken ct = default);

    /// <summary>True when an element matching the selector exists and is visible.</summary>
    Task<bool> ExistsAsync(string selector, CancellationToken ct = default);

    /// <summary>Wave 15 (multi-step forms): candidate navigation buttons on
    /// the page (text + handle). The CALLER filters them against the safe
    /// navigation word list (<see cref="FormStepNav.IsSafeNavigationText"/>)
    /// — actuation must never guess a Submit-adjacent button as a Continue.</summary>
    Task<IReadOnlyList<(string Text, string Selector)>> FindNavigationButtonsAsync(CancellationToken ct = default);

    /// <summary>Wave 15: clicks a (already safety-filtered) navigation button.
    /// JS click via the same handle resolver; false when the element is gone.</summary>
    Task<bool> ClickByCssAsync(string selector, CancellationToken ct = default);
}

/// <summary>
/// Wave 15: the SAFE navigation word list for multi-step forms. A Continue
/// button is only ever a button whose text reads as Continue/Next/Skip —
/// anything carrying submit/apply/send wording is never navigated (the final
/// send stays the human's, exactly as before).
/// </summary>
public static class FormStepNav
{
    private static readonly string[] SafePrefixes = { "continue", "next", "skip this step", "save and continue", "save & continue" };

    public static bool IsSafeNavigationText(string? text)
    {
        var t = (text ?? "").Trim().ToLowerInvariant();
        if (t.Length == 0 || t.Length > 60)
            return false;
        if (t.Contains("submit") || t.Contains("apply") || t.Contains("send"))
            return false;
        return SafePrefixes.Any(p => t.StartsWith(p, StringComparison.Ordinal));
    }
}

/// <summary>
/// CDP-backed actuator. All typing goes through page-level JS with native
/// value setters + input/change events (works on framework-managed inputs),
/// deliberately separate from Stealth's keystroke emulation: the generic path
/// runs in Safe mode only and its speed is not a stealth signature.
///
/// <para>Audit fixes baked in: JS expressions are rendered in ONE pass so
/// substituted values are never re-scanned for the next placeholder (a stored
/// answer containing the literal "{sel}" used to splice a JSON-quoted
/// selector into the script — a syntax error at best, page-controlled
/// injection at worst), and every action verifies the DOM really took the
/// value instead of counting a run setter as "filled".</para>
///
/// <para>Wave 9: the selector may be a framed/shadow handle (see
/// <see cref="FormFieldsScript"/>) — a JSON object with a frame/shadow step
/// path and the widget id. Every action resolves the path from the main
/// document before touching the widget; plain selectors behave exactly as
/// before. The CDP file-upload command cannot cross a frame boundary, so
/// handles with steps honestly report false there (needs-human with a
/// hand-off reason in the filler).</para>
/// </summary>
public sealed class CdpFormFieldActuator : IFormFieldActuator
{
    private readonly ICdpCommandExecutor _cdp;

    public CdpFormFieldActuator(ICdpCommandExecutor cdp)
    {
        _cdp = cdp;
    }

    /// <summary>
    /// One-pass token substitution over the RAW template. Both tokens are
    /// replaced in a single left-to-right scan; substituted text is never
    /// re-scanned, so no user data can ever reshape the expression.
    /// </summary>
    internal static string Render(string template, string selectorJs, string? valueJs = null, string? boolJs = null)
    {
        var sb = new System.Text.StringBuilder(template.Length + (valueJs?.Length ?? 0) + selectorJs.Length + 16);
        for (var i = 0; i < template.Length; )
        {
            var nextSel = template.IndexOf("{sel}", i, StringComparison.Ordinal);
            var nextVjs = valueJs is null ? -1 : template.IndexOf("{vjs}", i, StringComparison.Ordinal);
            var nextBool = boolJs is null ? -1 : template.IndexOf("{vbool}", i, StringComparison.Ordinal);

            var candidates = new[] { nextSel, nextVjs, nextBool }.Where(n => n >= i).ToArray();
            if (candidates.Length == 0)
            {
                sb.Append(template[i..]);
                break;
            }
            var next = candidates.Min();

            sb.Append(template[i..next]);
            if (next == nextSel) { sb.Append(selectorJs); i = next + 5; }
            else if (next == nextVjs) { sb.Append(valueJs); i = next + 5; }
            else { sb.Append(boolJs); i = next + 7; }
        }
        return sb.ToString();
    }

    // The scope resolver: H is {id, steps[["frame"|"shadow", selector]]}. With
    // no steps the scope is the main document (plain-selector back-compat);
    // each step drills one frame (.contentDocument) or one shadowRoot deep.
    private const string ScopeResolverJs = @"
  const resolveScope = () => {
    if (!H.steps || H.steps.length === 0) return document;
    let scope = document;
    for (const step of H.steps) {
      let el = null;
      try { el = scope.querySelector(step[1]); } catch (e) { return null; }
      if (!el) return null;
      if (step[0] === 'frame') { scope = el.contentDocument; if (!scope) return null; }
      else { scope = el.shadowRoot; if (!scope) return null; }
    }
    return scope;
  };";

    /// <summary>
    /// Emits a JS string literal (for JSON.parse in the expression) holding
    /// the handle. Handles are always wrapped as a quoted string — never a raw
    /// object literal — because CSS-escaped ids can legally contain
    /// backslashes ('application\:') that must survive as data, not be
    /// interpreted as JS escape sequences.
    /// </summary>
    private static string HandleJs(string selector) =>
        JsonSerializer.Serialize(
            selector.StartsWith('{')
                ? selector
                : JsonSerializer.Serialize(new { id = selector, steps = Array.Empty<string[]>() }));

    private static string SelJs(string selector) => HandleJs(selector);

    private static bool IsTrue(JsonElement? v) => v is JsonElement e && e.ValueKind == JsonValueKind.True;

    private async Task<JsonElement?> Eval(string expression, CancellationToken ct)
    {
        var result = await _cdp.SendCommandAsync("Runtime.evaluate", new
        {
            expression,
            returnByValue = true
        }, ct);

        return result.TryGetProperty("result", out var r) && r.TryGetProperty("value", out var v)
            ? v
            : null;
    }

    public async Task<bool> FillTextAsync(string selector, string value, CancellationToken ct = default)
    {
        // The value is JSON-encoded so multiline answers and quotes survive as
        // a single valid JS string literal (textareas are real targets). The
        // final return is a read-back: truth means "the DOM really took the
        // value", not "the setter ran" — a framework revert, a masked input,
        // or an expando .value on a contenteditable div now reports honestly.
        var expression = Render(
            """
            (() => {
              const H = JSON.parse({sel});
              const T = resolveScope();
              if (!T) return false;
              let el = null;
              try { el = (H.steps && H.steps.length > 0) ? T.querySelector(H.id) : document.querySelector(H.id); } catch (e) { el = null; }
              if (!el) return false;
              if (el.tagName !== 'INPUT' && el.tagName !== 'TEXTAREA') return false;
              const proto = Object.getPrototypeOf(el);
              const desc = Object.getOwnPropertyDescriptor(proto, 'value');
              if (desc && desc.set) desc.set.call(el, {vjs});
              else el.value = {vjs};
              el.dispatchEvent(new Event('input', { bubbles: true }));
              el.dispatchEvent(new Event('change', { bubbles: true }));
              return String(el.value) === {vjs};
            })()
            """,
            SelJs(selector),
            JsonSerializer.Serialize(value));

        // The resolver must live inside every expression (each evaluate is its
        // own world): splice it right after the opener.
        expression = InjectResolver(expression);
        return IsTrue(await Eval(expression, ct));
    }

    public async Task<bool> SelectOptionAsync(string selector, string optionText, CancellationToken ct = default)
    {
        var expression = Render(
            """
            (() => {
              const H = JSON.parse({sel});
              const T = resolveScope();
              if (!T) return false;
              let el = null;
              try { el = (H.steps && H.steps.length > 0) ? T.querySelector(H.id) : document.querySelector(H.id); } catch (e) { el = null; }
              if (!el || el.tagName !== 'SELECT') return false;
              const wanted = {vjs}.trim().toLowerCase();
              const opts = Array.prototype.filter.call(el.options || [], (o) => !o.disabled);
              let chosen = opts.find((o) => (o.text || '').trim().toLowerCase() === wanted);
              if (!chosen) return false; // ambiguity beats a wrong answer: exact match only
              const desc = Object.getOwnPropertyDescriptor(Object.getPrototypeOf(el), 'value');
              if (desc && desc.set) desc.set.call(el, chosen.value);
              else el.value = chosen.value;
              el.dispatchEvent(new Event('input', { bubbles: true }));
              el.dispatchEvent(new Event('change', { bubbles: true }));
              return String(el.value) === String(chosen.value);
            })()
            """,
            SelJs(selector),
            JsonSerializer.Serialize(optionText));
        expression = InjectResolver(expression);
        return IsTrue(await Eval(expression, ct));
    }

    public async Task<bool> SetCheckedAsync(string selector, bool isChecked, CancellationToken ct = default)
    {
        // Audit fixes: (1) a bare synthetic `change` was deduplicated by
        // React-style value tracking and the box silently reverted — the click
        // path (with the native-setter descriptor) is what frameworks observe,
        // and the read-back confirms the state stuck; (2) wave 16: a "No"
        // answer can still mean a radio GROUP — if the pointed-at radio is no
        // and must be deselected, the group's *labeled* "No" member is clicked
        // instead, so the group ends in a truthful state; a blind "other
        // member" click is refused (needs-human) rather than guessed.
        var expression = Render(
            """
            (() => {
              const H = JSON.parse({sel});
              const T = resolveScope();
              if (!T) return false;
              let el = null;
              try { el = (H.steps && H.steps.length > 0) ? T.querySelector(H.id) : document.querySelector(H.id); } catch (e) { el = null; }
              if (!el || (el.type !== 'checkbox' && el.type !== 'radio')) return false;
              const want = {vbool};

              // Review fixes (#7/#8): the old sequence nativeSet(want) then
              // click() RE-TOGGLED the control to the opposite value while the
              // read-back compared against want and failed every time. The
              // correct sequence is click-driven: toggle only when the state
              // differs; radio deselection clicks the group's labeled "No"
              // member; success is verified on the control actually acted on.
              const textOf = (m) => {
                const lbl = m.closest ? m.closest('label') : null;
                const direct = lbl ? (lbl.innerText || lbl.textContent || '') : '';
                let forText = '';
                if (m.id) { try { const l = (m.ownerDocument || document).querySelector('label[for=' + JSON.stringify(m.id) + ']'); forText = l ? (l.innerText || '') : ''; } catch (e) {} }
                return ((direct || forText) + ' ' + (m.getAttribute('aria-label') || '') + ' ' + (m.value || '')).trim().toLowerCase();
              };
              const dispatch = (input) => {
                input.dispatchEvent(new Event('input', { bubbles: true }));
                input.dispatchEvent(new Event('change', { bubbles: true }));
              };

              let acted = el;
              let ok;
              if (el.type === 'radio') {
                if (want) {
                  if (!el.checked) el.click(); // click selects; a click on an already-selected member would do nothing truthful
                  ok = el.checked === true;
                } else {
                  // deselection is a GROUP move, not an in-place uncheck
                  if (!el.name) return false;
                  const members = Array.prototype.filter.call(
                    T.querySelectorAll('input[type=' + JSON.stringify('radio') + ']'),
                    (m) => m.name === el.name && m !== el);
                  const noish = members.find((m) => { const t = textOf(m); return t === 'no' || t.startsWith('no ') || t.startsWith('no,') || t.startsWith('no-') || t.startsWith('none'); });
                  if (!noish) return false; // ambiguity beats a wrong answer: needs-human
                  if (!noish.checked) noish.click(); // click selects "No"
                  acted = noish;
                  ok = noish.checked === true; // the group ends with "No" SELECTED — the truthful answer
                }
              } else {
                if (el.checked !== want) el.click();
                ok = el.checked === want;
              }
              dispatch(acted);
              return ok;
            })()
            """,
            SelJs(selector),
            null,
            isChecked ? "true" : "false");
        expression = InjectResolver(expression);
        return IsTrue(await Eval(expression, ct));
    }

    /// <summary>Splices the scope resolver into an expression whose body opens
    /// with the H/T prelude (every evaluate runs in its own JS world).</summary>
    private static string InjectResolver(string expression)
    {
        // The expression starts "(() => {" and the action body begins with
        // "const H = <json>;" — put the resolver right after that line so
        // resolveScope is in scope for the body.
        const string marker = "const H = ";
        var start = expression.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return expression;
        var lineEnd = expression.IndexOf('\n', start);
        return expression.Insert(lineEnd + 1, ScopeResolverJs);
    }

    public async Task<bool> UploadFileAsync(string selector, string filePath, CancellationToken ct = default)
    {
        // Wave 9: CDP DOM.setFileInputFiles resolves nodes in the MAIN frame
        // document only. A framed/shadow file input cannot be reached from
        // here — honest false (the filler surfaces "upload by hand"), never a
        // blind cross-frame attempt.
        if (selector.StartsWith('{'))
            return false;

        try
        {
            var doc = await _cdp.SendCommandAsync("DOM.getDocument", new { depth = 0 }, ct);
            var nodeId = doc.TryGetProperty("root", out var root) && root.TryGetProperty("nodeId", out var rid)
                ? rid.GetInt32()
                : 0;
            if (nodeId == 0) return false;

            var node = await _cdp.SendCommandAsync("DOM.querySelector", new { nodeId, selector }, ct);
            if (!node.TryGetProperty("nodeId", out var found) || found.GetInt32() == 0)
                return false;

            await _cdp.SendCommandAsync("DOM.setFileInputFiles", new { nodeId = found.GetInt32(), files = new[] { filePath } }, ct);
            // Best-effort read-back: the input's FileList should carry the file.
            return IsTrue(await Eval(Render(
                "(() => { const el = document.querySelector({sel}); " +
                "return el && el.files && el.files.length > 0; })()",
                JsonSerializer.Serialize(selector)), ct));
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> ExistsAsync(string selector, CancellationToken ct = default)
    {
        // Contract says "exists AND is visible" — including widgets inside
        // frames/shadow trees (wave 9), where the old existence-only main-doc
        // check lied both ways.
        var expression = (Render(
            """
            (() => {
              const H = JSON.parse({sel});
              const T = resolveScope();
              if (!T) return false;
              let el = null;
              try { el = (H.steps && H.steps.length > 0) ? T.querySelector(H.id) : document.querySelector(H.id); } catch (e) { el = null; }
              if (!el) return false;
              const style = el.ownerDocument && el.ownerDocument.defaultView
                ? el.ownerDocument.defaultView.getComputedStyle(el) : null;
              if (style && (style.visibility === 'hidden' || style.display === 'none')) return false;
              const b = el.getBoundingClientRect ? el.getBoundingClientRect() : null;
              if (b && (b.width <= 0 || b.height <= 0)) return false;
              return true;
            })()
            """,
            SelJs(selector)));
        expression = InjectResolver(expression);
        return IsTrue(await Eval(expression, ct));
    }

    public async Task<IReadOnlyList<(string Text, string Selector)>> FindNavigationButtonsAsync(CancellationToken ct = default)
    {
        var json = await _cdp.SendCommandAsync("Runtime.evaluate", new
        {
            expression = NavigationScript,
            returnByValue = true
        }, ct);

        var results = new List<(string, string)>();
        if (!json.TryGetProperty("result", out var r) || !r.TryGetProperty("value", out var v) || v.ValueKind != JsonValueKind.String)
            return results;

        try
        {
            using var doc = JsonDocument.Parse(v.GetString() ?? "[]");
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var b in doc.RootElement.EnumerateArray())
                {
                    var text = b.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                    var selector = b.TryGetProperty("selector", out var s) ? s.GetString() ?? "" : "";
                    if (text.Length > 0 && selector.Length > 0)
                        results.Add((text, selector));
                }
            }
        }
        catch
        {
            // a malformed nav probe is a "no navigation available", never a throw
        }
        return results;
    }

    public async Task<bool> ClickByCssAsync(string selector, CancellationToken ct = default)
    {
        var expression = InjectResolver(Render(
            """
            (() => {
              const H = JSON.parse({sel});
              const T = resolveScope();
              if (!T) return false;
              let el = null;
              try { el = (H.steps && H.steps.length > 0) ? T.querySelector(H.id) : document.querySelector(H.id); } catch (e) { el = null; }
              if (!el) return false;
              el.click();
              return true;
            })()
            """,
            SelJs(selector)));
        return IsTrue(await Eval(expression, ct));
    }

    /// <summary>Wave 15: candidate button-like widgets the C# filter scores
    /// against the safe word list. type=submit inputs are NEVER surfaced — a
    /// Continue is picked by text among explicit button roles only.</summary>
    private const string NavigationScript = @"
(() => {
  const out = [];
  let seq = 0;
  function walk(root, steps) {
    if (!root || !root.querySelectorAll) return;
    const els = root.querySelectorAll('button, input[type=' + JSON.stringify('button') + '], a[role=' + JSON.stringify('button') + '], div[role=' + JSON.stringify('button') + ']');
    Array.prototype.slice.call(els).forEach((el) => {
      try {
        if (el.disabled) return;
        if (el.getAttribute('aria-hidden') === 'true') return;
        const b = el.getBoundingClientRect ? el.getBoundingClientRect() : null;
        if (b && (b.width <= 0 || b.height <= 0)) return;
        const text = (el.innerText || el.textContent || el.value || el.getAttribute('aria-label') || '').trim().slice(0, 60);
        if (!text) return;
        let id;
        if (el.id) { id = '#' + CSS.escape(el.id); }
        else { try { const s = 'envoy-nav-' + (++seq); el.id = s; id = '#' + CSS.escape(s); } catch (e) { return; } }
        out.push({ text: text, selector: (steps && steps.length > 0) ? JSON.stringify({ steps: steps, id: id }) : id });
        if (out.length > 30) return; // cap the probe list
      } catch (e) { /* skip one weird element */ }
    });

    Array.prototype.slice.call(root.querySelectorAll('iframe')).forEach((fr) => {
      try {
        if (!fr.contentDocument) return;
        let fid = fr.id;
        if (!fid) { try { fid = 'envoy-frame-' + Math.random().toString(36).slice(2, 10); fr.id = fid; } catch (e) { fid = fr.id; } }
        if (!fid) return;
        walk(fr.contentDocument, (steps || []).concat([['frame', '#' + CSS.escape(fid)]]));
      } catch (e) { /* cross-origin: honestly skipped */ }
    });

    Array.prototype.slice.call(root.querySelectorAll('*')).forEach((host) => {
      try {
        if (!host.shadowRoot) return;
        let hid = host.id;
        if (!hid) { try { hid = 'envoy-host-' + Math.random().toString(36).slice(2, 10); host.id = hid; } catch (e) { hid = host.id; } }
        if (!hid) return;
        walk(host.shadowRoot, (steps || []).concat([['shadow', '#' + CSS.escape(hid)]]));
      } catch (e) { /* sealed shadow */ }
    });
  }
  walk(document, []);
  return JSON.stringify(out);
})();";
}
