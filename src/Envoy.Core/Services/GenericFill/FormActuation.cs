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

    private static string SelJs(string selector) => JsonSerializer.Serialize(selector);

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
              const el = document.querySelector({sel});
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
        return IsTrue(await Eval(expression, ct));
    }

    public async Task<bool> SelectOptionAsync(string selector, string optionText, CancellationToken ct = default)
    {
        var expression = Render(
            """
            (() => {
              const el = document.querySelector({sel});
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
        return IsTrue(await Eval(expression, ct));
    }

    public async Task<bool> SetCheckedAsync(string selector, bool isChecked, CancellationToken ct = default)
    {
        // Audit fixes: (1) a bare synthetic `change` was deduplicated by
        // React-style value tracking and the box silently reverted — the click
        // path (with the native-setter descriptor) is what frameworks observe,
        // and the read-back confirms the state stuck; (2) a "No" answer can no
        // longer "uncheck" a radio in place (that lies about the group) —
        // it reports false so the field lands with a human, who picks the
        // group's actual "No" member.
        var expression = Render(
            """
            (() => {
              const el = document.querySelector({sel});
              if (!el || (el.type !== 'checkbox' && el.type !== 'radio')) return false;
              const want = {vbool};
              if (el.type === 'radio' && !want) return false;
              const desc = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'checked');
              if (desc && desc.set) desc.set.call(el, want);
              else el.checked = want;
              el.click();
              el.dispatchEvent(new Event('input', { bubbles: true }));
              el.dispatchEvent(new Event('change', { bubbles: true }));
              return el.checked === want;
            })()
            """,
            SelJs(selector),
            null,
            isChecked ? "true" : "false");
        return IsTrue(await Eval(expression, ct));
    }

    public async Task<bool> UploadFileAsync(string selector, string filePath, CancellationToken ct = default)
    {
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
                SelJs(selector)), ct));
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> ExistsAsync(string selector, CancellationToken ct = default)
    {
        // Contract says "exists AND is visible" — the hidden leftovers the old
        // existence-only check counted as live now land needs-human honestly.
        return IsTrue(await Eval(Render(
            """
            (() => {
              const el = document.querySelector({sel});
              if (!el) return false;
              const style = el.ownerDocument && el.ownerDocument.defaultView
                ? el.ownerDocument.defaultView.getComputedStyle(el) : null;
              if (style && (style.visibility === 'hidden' || style.display === 'none')) return false;
              const b = el.getBoundingClientRect ? el.getBoundingClientRect() : null;
              if (b && (b.width <= 0 || b.height <= 0)) return false;
              return true;
            })()
            """,
            SelJs(selector)), ct));
    }
}
