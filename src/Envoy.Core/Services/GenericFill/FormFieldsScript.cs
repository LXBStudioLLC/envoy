namespace Envoy.Core.Services;

/// <summary>
/// The DOM enumeration script (APP-09). Walks the main document, same-origin
/// iframes (recursively; cross-origin frames cannot be read from one JS world
/// and are honestly skipped), and open shadow roots; finds visible form
/// widgets and returns them as an array of JSON objects
/// (see <see cref="CdpFormFieldEnumerator"/> for the parse). Threaded through
/// <see cref="IBrowserQuery.EvaluateJsAsync"/>.
///
/// <para>Deliberately conservative for precision: password/hidden/date-class
/// inputs and any disabled / aria-hidden / invisible widget are never
/// surfaced (file inputs are exempt — they are actuated via
/// DOM.setFileInputFiles, which never needs the widget on screen); a
/// label-resolution chain (label[for] → closest(label) → aria-label →
/// placeholder → title → name/id) feeds the mapper.</para>
///
/// <para>Audit fix (wave 9): widgets inside same-origin iframes and open
/// shadow roots are no longer enumerated-but-unactuable. Each such widget's
/// selector is a JSON handle carrying the frame/shadow STEP path
/// (<c>'{"steps":[["frame","#envoy-frame-1"],["shadow","#envoy-host-2"]],"id":"#envoy-…"}'</c>)
/// which the actuator resolves step by step from the main document; main
/// document widgets keep plain <c>#id</c> selectors. The embedded file-input
/// corner is honest instead of broken: a file input behind a frame or shadow
/// boundary is enumerated (so it shows up as needs-human with a hand-off
/// reason) but cannot be uploaded via the frame-less CDP call.</para>
/// </summary>
public static class FormFieldsScript
{
    public const string Enumerate = @"
(() => {
  const ban = new Set(['password', 'hidden', 'submit', 'button', 'image', 'reset']);
  const out = [];
  let seq = 0;
  let frameSeq = 0;
  let hostSeq = 0;

  function labelFor(el, doc) {
    if (el.id) {
      // label[for] with an escaped id + safeQuery: an id with selector-hostile
      // characters costs one missed label, not the whole snapshot walk.
      const escaped = el.id.replace(/""/g, '\\\""');
      const l = safeQuery(doc, 'label[for=""' + escaped.replace(/'/g, '\\\'') + '""]');
      if (l) {
        const t = (l.innerText || l.textContent || '').trim();
        if (t) return t.slice(0, 160);
      }
    }
    const wrap = el.closest ? el.closest('label') : null;
    if (wrap) {
      const t = (wrap.innerText || '').trim();
      if (t) return t.slice(0, 160);
    }
    const aria = el.getAttribute('aria-label') || '';
    if (aria.trim()) return aria.trim().slice(0, 160);
    const ph = el.getAttribute('placeholder') || '';
    if (ph.trim()) return ph.trim().slice(0, 160);
    const title = el.getAttribute('title') || '';
    if (title.trim()) return title.trim().slice(0, 160);
    return (el.name || el.id || '').slice(0, 160);
  }

  // Audit fix: visually-hidden native file inputs behind styled attach-resume
  // buttons are the standard ATS upload pattern — and the one mandatory
  // artifact of the whole flow. Visibility is irrelevant to them
  // (DOM.setFileInputFiles never needs the input on screen), so they are
  // exempt from the visibility gate instead of forcing a human handoff on
  // every custom-styled uploader.
  function isVisible(el, wtype) {
    if (wtype === 'file') return true;
    const b = el.getBoundingClientRect ? el.getBoundingClientRect() : null;
    if (b && (b.width <= 0 || b.height <= 0)) return false;
    const style = el.ownerDocument && el.ownerDocument.defaultView
      ? el.ownerDocument.defaultView.getComputedStyle(el) : null;
    if (style && (style.visibility === 'hidden' || style.display === 'none')) return false;
    return true;
  }

  function widgetTypeOf(el) {
    const t = el.tagName ? el.tagName.toLowerCase() : 'input';
    if (t === 'textarea') return 'textarea';
    if (t === 'select') return 'select';
    if (t === 'input') return (el.getAttribute('type') || 'text').toLowerCase();
    return t;
  }

  function safeQuery(doc, sel) {
    if (!doc) return null;
    try { return doc.querySelector(sel); } catch (e) { return null; } // an invalid selector must never abort the whole enumeration
  }

  function collectWidget(el, steps) {
    const wtype = widgetTypeOf(el);
    if (ban.has(wtype)) return;
    if (el.disabled || el.readOnly) return;
    if (el.getAttribute('aria-hidden') === 'true') return;
    if (!isVisible(el, wtype)) return;

    let options = [];
    if (wtype === 'select') {
      const opts = Array.prototype.slice.call(el.options || [])
        .map((o) => (o.text || '').trim())
        .filter((t) => t);
      options = opts.slice(0, 40);
    }

    // A stable actuator handle: id wins; a sequentially stamped handle is
    // embedded for everything else so actuator and enumerator always agree.
    // The stamp namespace is unique per enumeration (audit fix): re-running
    // the scan used to find already-stamped ids and stamp a DUPLICATE on a
    // different element after the form mutated, silently retargeting later
    // actuations. CSS.escape keeps ids with colons, dots and brackets
    // (routine on enterprise ATS) valid and intact.
    let id;
    if (el.id) {
      id = '#' + CSS.escape(el.id);
    } else {
      try {
        const stamped = 'envoy-' + Math.random().toString(36).slice(2, 10) + '-' + (++seq);
        el.id = stamped;
        id = '#' + CSS.escape(stamped);
      } catch (e) { return; /* detached or sealed: cannot be actuated honestly */ }
    }

    const label = labelFor(el, el.ownerDocument);
    if (!label && !el.name && options.length === 0) return;

    // Wave 9: main-document widgets keep a plain selector (back-compat);
    // framed/shadow widgets get a JSON handle the actuator resolves.
    const selector = (steps && steps.length > 0)
      ? JSON.stringify({ steps: steps, id: id })
      : id;

    out.push({
      type: wtype,
      label: label,
      selector: selector,
      required: !!(el.required || el.getAttribute('aria-required') === 'true'),
      options: options,
      // Checkboxes/radios: the checked STATE, not the ambient value string
      // (its ambient value is just a fixed flag word). Selects: the OPTION
      // TEXT (not the raw value attribute) — what the answer bank stores and
      // what SelectOptionAsync matches on.
      currentValue: (wtype === 'checkbox' || wtype === 'radio')
        ? ((el.checked ? 'checked' : 'unchecked') + (el.value ? ' | ' + String(el.value) : '')).slice(0, 160)
        : (wtype === 'select'
          ? ((el.selectedIndex >= 0 && el.options && el.options[el.selectedIndex])
            ? String(el.options[el.selectedIndex].text || '').slice(0, 160)
            : '')
          : String(el.value || '').slice(0, 160))
    });
  }

  function walk(rootEl, steps) {
    if (!rootEl || !rootEl.querySelectorAll) return;
    const els = rootEl.querySelectorAll('input, textarea, select');
    Array.prototype.slice.call(els).forEach((el) => collectWidget(el, steps));

    // Wave 16 (honest surfacing): custom dropdowns (listbox/combobox roles)
    // are enumerated so the need for a human hand is VISIBLE — with their in-
    // widget option texts when the widget carries them. The filler maps any
    // plan for them to needs-human by type, never guesses.
    const customs = rootEl.querySelectorAll('[role=' + JSON.stringify('listbox') + '], [role=' + JSON.stringify('combobox') + ']');
    Array.prototype.slice.call(customs).forEach((box) => {
      try {
        if (box.disabled || box.getAttribute('aria-hidden') === 'true') return;
        const b = box.getBoundingClientRect ? box.getBoundingClientRect() : null;
        if (b && (b.width <= 0 || b.height <= 0)) return;

        let id;
        if (box.id) { id = '#' + CSS.escape(box.id); }
        else { try { id = 'envoy-' + Math.random().toString(36).slice(2, 10) + '-' + (++seq); box.id = id; id = '#' + CSS.escape(id); } catch (e) { return; } }

        const optionEls = Array.prototype.slice.call(box.querySelectorAll('[role=' + JSON.stringify('option') + ']'))
          .slice(0, 40)
          .map((o) => (o.innerText || o.textContent || '').trim())
          .filter((t) => t);
        const selectedEl = box.querySelector('[role=' + JSON.stringify('option') + '][aria-selected=' + JSON.stringify('true') + ']');
        const currentValue = selectedEl ? String(selectedEl.innerText || '').trim().slice(0, 160) : '';

        const label = labelFor(box, box.ownerDocument);
        out.push({
          type: 'custom_select',
          label: label || box.getAttribute('aria-label') || '',
          selector: (steps && steps.length > 0) ? JSON.stringify({ steps: steps, id: id }) : id,
          required: box.getAttribute('aria-required') === 'true' || !!box.getAttribute('required'),
          options: optionEls,
          currentValue: currentValue
        });
      } catch (e) { /* one weird widget must not abort the walk */ }
    });

    // Same-origin iframes: recurse into their document (real doc, not a
    // clone), carrying a frame step for the actuator's path. The frame
    // element itself gets a stamped id so the step selector is exact.
    const frames = rootEl.querySelectorAll('iframe');
    Array.prototype.slice.call(frames).forEach((fr) => {
      try {
        if (!fr.contentDocument) return; // cross-origin or not-loaded
        let frameId = fr.id;
        if (!frameId) {
          try { frameId = 'envoy-frame-' + (++frameSeq); fr.id = frameId; } catch (e) { frameId = fr.id; }
        }
        if (!frameId) return;
        walk(fr.contentDocument, (steps || []).concat([['frame', '#' + CSS.escape(frameId)]]));
      } catch (e) { /* cross-origin: honestly skipped */ }
    });

    // Open shadow roots: their widgets label from inside the shadow tree;
    // walk explicitly and carry a shadow step (the host is stamped like the
    // frames are).
    const hosts = rootEl.querySelectorAll('*');
    Array.prototype.slice.call(hosts).forEach((host) => {
      try {
        if (!host.shadowRoot) return;
        let hostId = host.id;
        if (!hostId) {
          try { hostId = 'envoy-host-' + (++hostSeq); host.id = hostId; } catch (e) { hostId = host.id; }
        }
        if (!hostId) return;
        walk(host.shadowRoot, (steps || []).concat([['shadow', '#' + CSS.escape(hostId)]]));
      } catch (e) { /* sealed shadow */ }
    });
  }

  walk(document, []);
  return JSON.stringify(out);
})();";
}
