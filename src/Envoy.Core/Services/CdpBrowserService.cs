using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Envoy.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace Envoy.Core.Services;

public class CdpBrowserService : ICdpCommandExecutor, IPageInteractor, IBrowserLifecycle, IAsyncDisposable, IDisposable
{
    private ClientWebSocket? _webSocket;
    private int _messageId = 0;
    private string? _sessionId;
    private readonly Dictionary<int, TaskCompletionSource<JsonElement>> _pendingCommands = new();
    // Multiple callers may legitimately wait for the same event (e.g. concurrent
    // multi-step nav). Store a list of TCSs and complete-all on arrival.
    private readonly Dictionary<string, List<TaskCompletionSource<JsonElement>>> _pendingEvents = new();
    private readonly HumanizationService _humanization;
    private readonly EnvoySettings _settings;
    private readonly ILogger<CdpBrowserService> _log;
    private readonly object _lock = new();
    // ClientWebSocket.SendAsync is not thread-safe; serialize concurrent sends.
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    // Connect/Close are mutually exclusive (audit fix: two concurrent connect
    // callers used to pass the open-check together, orphaning one socket).
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private Task? _receiveLoopTask;
    // A fresh CTS per connection (audit fix: a single shared CTS meant any
    // ConnectAsync after dispose started a loop on an already-cancelled token
    // where every command timed out forever).
    private CancellationTokenSource? _receiveCts = new();
    private bool _disposed;
    private int? _connectedPort;
    // Stealth mouse paths resume from the last known cursor position instead
    // of teleporting from the origin every click (a detectable signature).
    private (double X, double Y)? _lastMousePosition;

    public bool IsConnected => _webSocket?.State == WebSocketState.Open;

    public CdpBrowserService(HumanizationService humanization, EnvoySettings settings, ILogger<CdpBrowserService> log)
    {
        _humanization = humanization;
        _settings = settings;
        _log = log;
    }

    public async Task<bool> ConnectAsync(int port = 9222, CancellationToken ct = default)
    {
        if (_disposed)
        {
            _log.LogWarning("ConnectAsync ignored: the CDP service is disposed");
            return false;
        }

        await _connectLock.WaitAsync(ct);
        try
        {
            if (_webSocket?.State == WebSocketState.Open)
            {
                // Audit fix: "already open" on a DIFFERENT port used to return
                // success, silently driving the wrong browser.
                return _connectedPort == port;
            }

            await CloseCoreAsync(CancellationToken.None);

            // Awaiting the old receive loop must happen before a new socket is
            // created; with the connect lock held, exactly one caller rebuilds.
            if (_receiveLoopTask != null)
            {
                try { await _receiveLoopTask; } catch { }
                _receiveLoopTask = null;
            }

            _receiveCts?.Cancel();
            _receiveCts?.Dispose();
            _receiveCts = new CancellationTokenSource();

            var socket = new ClientWebSocket();
            await socket.ConnectAsync(new Uri($"ws://localhost:{port}/devtools/browser"), ct);

            _webSocket = socket;
            _connectedPort = port;
            _receiveLoopTask = ReceiveLoop(_receiveCts.Token);
            _log.LogInformation("Connected to Chrome CDP on port {Port}", port);
            return true;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to connect to Chrome CDP on port {Port}", port);
            try
            {
                await CloseCoreAsync(CancellationToken.None);
            }
            catch { /* cleanup must not mask the connect failure */ }
            return false;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public async Task<string?> CreatePageAsync(CancellationToken ct = default)
    {
        var result = await SendCommandAsync("Target.createTarget", new { url = "about:blank" }, ct);
        return result.TryGetProperty("targetId", out var tid) ? tid.GetString() : null;
    }

    public async Task<bool> AttachToPageAsync(string targetId, CancellationToken ct = default)
    {
        var result = await SendCommandAsync("Target.attachToTarget", new { targetId, flatten = true }, ct);
        if (result.TryGetProperty("sessionId", out var sid))
        {
            _sessionId = sid.GetString();
            _log.LogInformation("Attached to page session {SessionId}", _sessionId);
            // Enable the Page domain so navigation lifecycle events (Page.loadEventFired)
            // are dispatched. Without this, NavigateAsync's wait always times out.
            await SendCommandAsync("Page.enable", new { }, ct);
            return true;
        }
        _log.LogWarning("Failed to attach to page - no sessionId in response");
        return false;
    }

    public async Task CloseAsync(CancellationToken ct = default)
    {
        await _connectLock.WaitAsync(ct);
        try
        {
            await CloseCoreAsync(ct);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    /// <summary>The lock-free close path — callers hold <see cref="_connectLock"/> (or are the constructor of a failing connect).</summary>
    private async Task CloseCoreAsync(CancellationToken ct = default)
    {
        _sessionId = null;
        _connectedPort = null;
        if (_webSocket != null)
        {
            try
            {
                if (_webSocket.State == WebSocketState.Open)
                    await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", ct);
            }
            catch { }
            _webSocket.Dispose();
            _webSocket = null;
        }
        if (_receiveLoopTask != null)
        {
            try { await _receiveLoopTask; } catch { }
            _receiveLoopTask = null;
        }

        // Audit fix: every in-flight command/event waiter used to burn its
        // full 30 s timeout when the connection went away — fail them now so
        // callers surface the disconnect instead of hanging.
        FailPending("the CDP connection was closed before a reply arrived");
    }

    private void FailPending(string reason)
    {
        lock (_lock)
        {
            foreach (var pending in _pendingCommands.Values)
                pending.TrySetException(new InvalidOperationException(reason));
            _pendingCommands.Clear();

            foreach (var waiters in _pendingEvents.Values)
                foreach (var waiter in waiters)
                    waiter.TrySetException(new InvalidOperationException(reason));
            _pendingEvents.Clear();
        }
    }

    /// <summary>
    /// Closes one page target and detaches from it, keeping the browser and
    /// the CDP connection alive (APP-03). Used after a prepared page has been
    /// consumed or abandoned; never on a captcha hand-off, where the user
    /// needs the live page.
    /// </summary>
    public async Task ClosePageAsync(string targetId, CancellationToken ct = default)
    {
        try
        {
            await SendCommandAsync("Target.closeTarget", new { targetId }, ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to close CDP page {TargetId}", targetId);
        }
        finally
        {
            _sessionId = null;
        }
    }

    /// <summary>
    /// Wave 11 (template `select` action): exact-match option picking through
    /// the same framework-safe evaluator the generic fill uses (delegates to
    /// <see cref="CdpFormFieldActuator.SelectOptionAsync"/> — this service IS
    /// its command executor).
    /// </summary>
    public async Task<bool> SelectOptionByCssAsync(string selector, string optionText, CancellationToken ct = default)
        => await (_selectHelper ??= new CdpFormFieldActuator(this)).SelectOptionAsync(selector, optionText, ct);

    private CdpFormFieldActuator? _selectHelper;

    public async Task NavigateAsync(string url, CancellationToken ct = default)
    {        // Register the load-event waiter BEFORE navigating so a fast page load can't
        // fire Page.loadEventFired between the navigate ack and the wait registration.
        // (The Page domain is enabled in AttachToPageAsync so the event is dispatched.)
        var loaded = WaitForEventAsync("Page.loadEventFired", TimeSpan.FromSeconds(30), ct);
        await SendCommandAsync("Page.navigate", new { url }, ct);
        try
        {
            await loaded;
        }
        catch (Exception ex) when ((ex is TimeoutException || ex is OperationCanceledException) && !ct.IsCancellationRequested)
        {
            // Audit fix: the navigate ACC succeeded here — a page that simply
            // took longer than the load-event window must not throw out of
            // navigation (the singleton used to throw where the per-page
            // session deliberately swallowed, so slow pages arrived as a
            // scraped-empty job description). Log and proceed; the caller
            // reads whatever the page has rendered.
            _log.LogWarning(ex, "Page.loadEventFired not observed for {Url} within the window; continuing with the current page", url);
        }
    }

    public async Task<string?> QuerySelectorAsync(string selector, CancellationToken ct = default)
    {
        var documentResult = await SendCommandAsync("DOM.getDocument", new { }, ct);
        int rootNodeId = 1;
        if (documentResult.TryGetProperty("root", out var root) && root.TryGetProperty("nodeId", out var rid))
            rootNodeId = rid.GetInt32();

        var result = await SendCommandAsync("DOM.querySelector", new { nodeId = rootNodeId, selector }, ct);
        if (result.TryGetProperty("nodeId", out var nodeId))
        {
            var id = nodeId.GetInt32();
            return id == 0 ? null : id.ToString();
        }
        return null;
    }

    public async Task<List<string>> QuerySelectorAllAsync(string selector, CancellationToken ct = default)
    {
        var documentResult = await SendCommandAsync("DOM.getDocument", new { }, ct);
        int rootNodeId = 1;
        if (documentResult.TryGetProperty("root", out var root) && root.TryGetProperty("nodeId", out var rid))
            rootNodeId = rid.GetInt32();

        var result = await SendCommandAsync("DOM.querySelectorAll", new { nodeId = rootNodeId, selector }, ct);
        var ids = new List<string>();
        if (result.TryGetProperty("nodeIds", out var nodeIds))
        {
            foreach (var id in nodeIds.EnumerateArray())
            {
                ids.Add(id.GetInt32().ToString());
            }
        }
        return ids;
    }

    public async Task FocusAsync(string nodeId, CancellationToken ct = default)
    {
        await SendCommandAsync("DOM.focus", new { nodeId = int.Parse(nodeId) }, ct);
    }

    public async Task TypeTextAsync(string nodeId, string text, CancellationToken ct = default)
    {
        await FocusAsync(nodeId, ct);

        // Audit fix (keystroke emulation): the old per-char key events were
        // wrong for uppercase (no Shift / inconsistent key+code), '@' (no
        // shift state), non-ASCII (bogus code — international names were
        // silently ignored), and mapped '\n'/'\t' to Enter/Tab — which could
        // submit the form or jump to the NEXT field mid-fill. Now:
        //   • default path: one Input.insertText per chunk (framework-safe,
        //     one round-trip instead of two per character — a 2000-char cover
        //     letter was 4000 CDP calls)
        //   • stealth path (opt-in): corrected key metadata for ASCII, and
        //     insertText for anything key events cannot express
        if (!_settings.StealthModeEnabled)
        {
            if (text.Length == 0) return;
            await SendCommandAsync("Input.insertText", new { text }, ct);
            return;
        }

        foreach (var ch in text)
        {
            await Task.Delay(_humanization.GetTypingDelay(), ct);

            if (TryBuildKeyEvent(ch, out var keyDown, out var keyMeta))
            {
                await SendCommandAsync("Input.dispatchKeyEvent", keyDown, ct);
                await SendCommandAsync("Input.dispatchKeyEvent", new
                {
                    type = "keyUp",
                    code = keyMeta.Code,
                    key = keyMeta.Key,
                    windowsVirtualKeyCode = keyMeta.Vk,
                    nativeVirtualKeyCode = keyMeta.Vk
                }, ct);
            }
            else
            {
                // Non-ASCII / anything unkeyable: synthetic text insertion
                // (what IMEs produce), never a fabricated bogus key.
                await SendCommandAsync("Input.insertText", new { text = ch.ToString() }, ct);
            }
        }
    }

    /// <summary>CDP key metadata for one keystroke.</summary>
    internal readonly record struct KeyEventMeta(string Code, string Key, int Vk, bool NeedsShift, string Text);

    /// <summary>CDP key metadata for ASCII input: correct key/code/Shift/VK
    /// tuples (uppercase and shifted symbols carry the Shift modifier and the
    /// shifted char as text). Returns false for characters that key events
    /// cannot express — the caller inserts them as text instead. Newlines and
    /// tabs are intentionally NOT key events here: during a fill they must
    /// never submit the form or blur into the next field.</summary>
    internal static bool TryBuildKeyEvent(char ch, out object keyDown, out KeyEventMeta meta)
    {
        const int Shift = 8;
        keyDown = new object();
        meta = default;

        if (ch is '\n' or '\r' or '\t')
            return false;

        string code, key, text;
        int vk;
        bool shifted;

        if (char.IsAsciiLetter(ch))
        {
            var upper = char.ToUpperInvariant(ch);
            code = "Key" + upper;
            // `key` reflects the SHIFTED state: Shift+letter produces the upper
            // char, an unshifted stroke produces the lower one.
            key = (char.IsUpper(ch) ? upper : char.ToLowerInvariant(upper)).ToString();
            text = ch.ToString();
            vk = (int)upper;
            shifted = char.IsUpper(ch);
        }
        else if (char.IsAsciiDigit(ch))
        {
            code = "Digit" + ch;
            key = ch.ToString();
            text = ch.ToString();
            vk = 48 + (ch - '0');
            shifted = false;
        }
        else if (ch == ' ')
        {
            code = "Space";
            key = " ";
            text = " ";
            vk = 32;
            shifted = false;
        }
        else
        {
            // Shifted then plain ASCII symbols: (code, key-text, VK, needsShift).
            (code, key, vk, shifted) = ch switch
            {
                '!' => ("Digit1", "!", 49, true),      '@' => ("Digit2", "@", 50, true),
                '#' => ("Digit3", "#", 51, true),      '$' => ("Digit4", "$", 52, true),
                '%' => ("Digit5", "%", 53, true),      '^' => ("Digit6", "^", 54, true),
                '&' => ("Digit7", "&", 55, true),      '*' => ("Digit8", "*", 56, true),
                '(' => ("Digit9", "(", 57, true),      ')' => ("Digit0", ")", 48, true),
                '_' => ("Minus", "_", 189, true),      '+' => ("Equal", "+", 187, true),
                ':' => ("Semicolon", ":", 186, true),  '"' => ("Quote", "\"", 222, true),
                '<' => ("Comma", "<", 188, true),      '>' => ("Period", ">", 190, true),
                '?' => ("Slash", "?", 191, true),      '~' => ("Backquote", "~", 192, true),
                '|' => ("Backslash", "|", 220, true),  '{' => ("BracketLeft", "{", 219, true),
                '}' => ("BracketRight", "}", 221, true),
                '.' => ("Period", ".", 190, false),    ',' => ("Comma", ",", 188, false),
                '-' => ("Minus", "-", 189, false),     '=' => ("Equal", "=", 187, false),
                ';' => ("Semicolon", ";", 186, false), '\'' => ("Quote", "'", 222, false),
                '/' => ("Slash", "/", 191, false),     '\\' => ("Backslash", "\\", 220, false),
                '[' => ("BracketLeft", "[", 219, false), ']' => ("BracketRight", "]", 221, false),
                '`' => ("Backquote", "`", 192, false),
                _ => ("", "", 0, false)
            };
            if (code.Length == 0)
                return false;
            text = key;
        }

        meta = new KeyEventMeta(code, key, vk, shifted, text);
        keyDown = new
        {
            type = "keyDown",
            text,
            unmodifiedText = text,
            code,
            key,
            windowsVirtualKeyCode = vk,
            nativeVirtualKeyCode = vk,
            modifiers = shifted ? Shift : 0
        };
        return true;
    }

    public async Task ClickAsync(string nodeId, CancellationToken ct = default)
    {
        // Audit fix: clicks were dispatched at document coordinates of an
        // UNSCROLLED element — a Submit below the fold silently missed
        // (nothing clicked) while the run counted it as filled. Bring the
        // element into the viewport first, then read its (now fresh) box.
        try
        {
            await SendCommandAsync("DOM.scrollIntoViewIfNeeded", new { nodeId = int.Parse(nodeId) }, ct);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "scrollIntoViewIfNeeded unavailable for node {NodeId}; continuing", nodeId);
        }

        var box = await GetBoundingBoxAsync(nodeId, ct);
        if (box == null) return;

        if (!_settings.StealthModeEnabled)
        {
            // Plain click at the element center — no synthetic human movement or jitter.
            var px = box.Value.x + box.Value.width / 2;
            var py = box.Value.y + box.Value.height / 2;
            await SendCommandAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x = px, y = py }, ct);
            await SendCommandAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x = px, y = py, button = "left", clickCount = 1 }, ct);
            await SendCommandAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x = px, y = py, button = "left", clickCount = 1 }, ct);
            _lastMousePosition = (px, py);
            return;
        }

        // Stealth (gated by StealthModeEnabled): human-cadence movement along a Bezier path.
        // The path starts from the previous mouse position instead of always
        // teleporting from the viewport origin (a trivially detectable signature).
        var (x, y) = _humanization.GetClickTarget(box.Value.x, box.Value.y, box.Value.width, box.Value.height);
        var path = _humanization.GenerateMousePath(_lastMousePosition?.X ?? 0, _lastMousePosition?.Y ?? 0, x, y);

        foreach (var point in path)
        {
            await SendCommandAsync("Input.dispatchMouseEvent", new
            {
                type = "mouseMoved",
                x = point.X,
                y = point.Y
            }, ct);
            await Task.Delay(_humanization.GetMicroDelay(), ct);
        }

        await Task.Delay(_humanization.GetClickDelay(), ct);

        await SendCommandAsync("Input.dispatchMouseEvent", new
        {
            type = "mousePressed",
            x = path.Last().X,
            y = path.Last().Y,
            button = "left",
            clickCount = 1
        }, ct);

        await Task.Delay(_humanization.GetMicroDelay(), ct);

        await SendCommandAsync("Input.dispatchMouseEvent", new
        {
            type = "mouseReleased",
            x = path.Last().X,
            y = path.Last().Y,
            button = "left",
            clickCount = 1
        }, ct);
        _lastMousePosition = (path.Last().X, path.Last().Y);
    }

    public async Task SetFileInputAsync(string nodeId, string filePath, CancellationToken ct = default)
    {
        await SendCommandAsync("DOM.setFileInputFiles", new
        {
            nodeId = int.Parse(nodeId),
            files = new[] { filePath }
        }, ct);
    }

    public async Task<string> GetPageTextAsync(CancellationToken ct = default)
    {
        var result = await SendCommandAsync("Runtime.evaluate", new
        {
            expression = "document.body.innerText",
            returnByValue = true
        }, ct);

        if (result.TryGetProperty("result", out var res) && res.TryGetProperty("value", out var val))
        {
            return val.GetString() ?? "";
        }
        return "";
    }

    public async Task<string?> GetPageUrlAsync(CancellationToken ct = default)
    {
        var result = await SendCommandAsync("Runtime.evaluate", new
        {
            expression = "location.href",
            returnByValue = true
        }, ct);

        if (result.TryGetProperty("result", out var res) && res.TryGetProperty("value", out var val))
            return val.GetString();

        return null;
    }

    public async Task<byte[]> CaptureScreenshotAsync(CancellationToken ct = default)
    {
        var result = await SendCommandAsync("Page.captureScreenshot", new { format = "png" }, ct);
        if (result.TryGetProperty("data", out var data))
        {
            return Convert.FromBase64String(data.GetString() ?? "");
        }
        return Array.Empty<byte>();
    }

    public async Task<bool> DetectCaptchaAsync(CancellationToken ct = default)
    {
        // Constraint: on a bot-check, hand off — never fight. Precision is the
        // point of this detector: a false positive hands the user every
        // Greenhouse page (their invisible-badge iframe + badge text), which
        // quietly caps all Full-Auto throughput.
        //
        // Widget evidence must be a CHALLENGE widget, not the never-solved
        // passive badge: the invisible reCAPTCHA badge renders a tiny iframe
        // (~256x60), while an actual challenge iframe/card is tall. Review
        // fix (#2): the old DOM.getBoxModel path passed a string nodeId
        // (BINDINGS error → swallowed → the check never ran) and its quad
        // scan computed the LARGER dimension, which would have passed the
        // badge itself. One JS pass does it correctly: height-only, plus the
        // tallest iframe descendant (the .g-recaptcha container is often a
        // zero-height wrapper around the real iframe).
        var challengeSelectors = new[]
        {
            "iframe[src*='recaptcha'][height]",
            "iframe[src*='hcaptcha'][height]",
            ".g-recaptcha",
            ".h-captcha",
            "input[name*='captcha']",
            "#captcha",
            "[data-automation-id*='captcha']"
        };
        var selectorsJson = JsonSerializer.Serialize(challengeSelectors);

        var result = await SendCommandAsync("Runtime.evaluate", new
        {
            expression = $$"""
                (() => {
                  const selectors = {{selectorsJson}};
                  const minHeight = 120;
                  const isShown = (el) => {
                    const style = el.ownerDocument && el.ownerDocument.defaultView
                      ? el.ownerDocument.defaultView.getComputedStyle(el) : null;
                    if (!style) return true;
                    return style.display !== 'none' && style.visibility !== 'hidden';
                  };
                  const tall = (el) => {
                    try {
                      const r = el.getBoundingClientRect();
                      if (isShown(el) && r.height >= minHeight) return true;
                      // container wrappers (#g-recaptcha divs) often have no box
                      // of their own — judge the iframes they wrap instead:
                      for (const frame of el.querySelectorAll('iframe')) {
                        const fr = frame.getBoundingClientRect();
                        if (isShown(frame) && fr.height >= minHeight) return true;
                      }
                    } catch (e) { /* unmeasurable: not evidence */ }
                    return false;
                  };
                  for (const s of selectors) {
                    let el = null;
                    try { el = document.querySelector(s); } catch (e) { continue; } // an invalid selector is not evidence
                    if (el && tall(el)) return true;
                  }
                  return false;
                })()
                """,
            returnByValue = true
        }, ct);

        if (result.TryGetProperty("result", out var r) && r.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.True)
            return true;

        var pageText = await GetPageTextAsync(ct);

        // Phrase-level evidence only (audit fix: the bare words "captcha" and
        // "security check" matched the badge text and job descriptions that
        // merely discuss security checks). An invisible-badge page never says
        // these; a real wall always does.
        var captchaPhrases = new[]
        {
            "verify you are human",
            "i'm not a robot",
            "are you a robot",
            "are you a human",
            "verify that you're human",
            "unusual traffic from your computer network",
            "enable javascript and cookies to continue",
            "checking your browser before accessing",
            "checking if the site connection is secure"
        };
        foreach (var phrase in captchaPhrases)
        {
            if (pageText.Contains(phrase, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Constraint-3 audit fix: rate limits are a hand-off, not a fight — the
    /// same contract as a CAPTCHA. Detected from what the interstitial page
    /// actually says. Also consulted BEFORE the fill, and re-checked after a
    /// submit click by the orchestrator.
    /// </summary>
    public async Task<bool> DetectRateLimitAsync(CancellationToken ct = default)
    {
        var pageText = await GetPageTextAsync(ct);
        foreach (var phrase in RateLimitPhrases)
        {
            if (pageText.Contains(phrase, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static readonly string[] RateLimitPhrases =
    {
        "too many requests",
        "please try again later",
        "rate limit",
        "you have exceeded",
        "unusual traffic from your computer network",
        "access denied",
        "temporarily blocked"
    };

    public async Task<JsonElement> SendCommandAsync(string method, object? parameters, CancellationToken ct = default)
    {
        if (_webSocket == null || _webSocket.State != WebSocketState.Open)
            throw new InvalidOperationException("WebSocket not connected");

        var id = Interlocked.Increment(ref _messageId);
        var tcs = new TaskCompletionSource<JsonElement>();

        lock (_lock)
        {
            _pendingCommands[id] = tcs;
        }

        var messageDict = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters
        };
        if (!string.IsNullOrEmpty(_sessionId))
            messageDict["sessionId"] = _sessionId;

        var json = JsonSerializer.Serialize(messageDict);
        var bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync(ct);
        try
        {
            await _webSocket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _sendLock.Release();
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            return await tcs.Task.WaitAsync(cts.Token);
        }
        finally
        {
            lock (_lock)
            {
                _pendingCommands.Remove(id);
            }
        }
    }

    public async Task<T?> SendCommandAsync<T>(string method, object? parameters, CancellationToken ct = default)
    {
        var result = await SendCommandAsync(method, parameters, ct);
        return JsonSerializer.Deserialize<T>(result.GetRawText());
    }

    public async Task WaitForEventAsync(string eventName, TimeSpan timeout, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<JsonElement>();

        lock (_lock)
        {
            if (!_pendingEvents.TryGetValue(eventName, out var list))
            {
                list = new List<TaskCompletionSource<JsonElement>>();
                _pendingEvents[eventName] = list;
            }
            list.Add(tcs);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        try
        {
            await tcs.Task.WaitAsync(cts.Token);
        }
        finally
        {
            lock (_lock)
            {
                if (_pendingEvents.TryGetValue(eventName, out var list))
                {
                    list.Remove(tcs);
                    if (list.Count == 0) _pendingEvents.Remove(eventName);
                }
            }
        }
    }

    private async Task<(double x, double y, double width, double height)?> GetBoundingBoxAsync(string nodeId, CancellationToken ct)
    {
        var result = await SendCommandAsync("DOM.getBoxModel", new { nodeId = int.Parse(nodeId) }, ct);
        if (result.TryGetProperty("model", out var model) && model.TryGetProperty("content", out var content))
        {
            var coords = content.EnumerateArray().Select(v => v.GetDouble()).ToArray();
            if (coords.Length >= 8)
            {
                var x = coords[0];
                var y = coords[1];
                var width = coords[2] - coords[0];
                var height = coords[5] - coords[1];
                return (x, y, width, height);
            }
        }
        return null;
    }

    private async Task ReceiveLoop(CancellationToken ct)
    {
        var buffer = new byte[131072];
        using var messageBuilder = new MemoryStream();

        while (!ct.IsCancellationRequested && _webSocket?.State == WebSocketState.Open)
        {
            try
            {
                messageBuilder.SetLength(0);
                WebSocketReceiveResult result;

                do
                {
                    result = await _webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;
                    messageBuilder.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                var message = Encoding.UTF8.GetString(messageBuilder.GetBuffer(), 0, (int)messageBuilder.Length);
                JsonDocument doc;
                try { doc = JsonDocument.Parse(message); } catch { continue; }
                try
                {
                    var root = doc.RootElement;

                    if (root.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out var msgId))
                    {
                        lock (_lock)
                        {
                            if (_pendingCommands.TryGetValue(msgId, out var tcs))
                            {
                                if (root.TryGetProperty("result", out var res))
                                    tcs.TrySetResult(res.Clone()); // Clone: callers keep the value after the pooled document is disposed
                                else if (root.TryGetProperty("error", out var err))
                                    tcs.TrySetException(new InvalidOperationException(err.ToString()));
                            }
                        }
                    }
                    else if (root.TryGetProperty("method", out var methodProp))
                    {
                        var method = methodProp.GetString() ?? "";

                        // Audit fix: events carry the session they belong to; with
                        // flatten-attach, a stale load event from a previously
                        // attached target used to complete the new page's waiter
                        // before it actually navigated. Only route events whose
                        // session matches the one we think we're attached to.
                        if (_sessionId is not null &&
                            root.TryGetProperty("sessionId", out var eventSession) &&
                            !string.Equals(eventSession.GetString(), _sessionId, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        List<TaskCompletionSource<JsonElement>>? waiters = null;
                        lock (_lock)
                        {
                            if (_pendingEvents.TryGetValue(method, out var list) && list.Count > 0)
                            {
                                waiters = new List<TaskCompletionSource<JsonElement>>(list);
                                // WaitForEventAsync's finally clause will remove the entries
                                // it owns; we only consume the snapshot here.
                            }
                        }
                        if (waiters != null)
                        {
                            foreach (var w in waiters)
                                w.TrySetResult(root.Clone()); // Clone: see above
                        }
                    }
                }
                finally
                {
                    doc.Dispose(); // audit fix: every parsed frame leaked its pooled buffer for the process lifetime
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                // Audit fix: a persistent non-fatal receive error used to spin
                // a tight loop; back off briefly so the loop yields (and any
                // pending callers observe their own timeouts).
                _log.LogDebug(ex, "CDP receive loop error");
                try { await Task.Delay(250, ct); } catch (OperationCanceledException) { break; }
            }
        }

        // Audit fix: on disconnect, fail every pending call now instead of
        // letting each one burn its full 30 s timeout against a dead socket.
        FailPending("the CDP connection dropped");
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _receiveCts?.Cancel();
        if (_receiveLoopTask != null)
        {
            try { await _receiveLoopTask; } catch { }
        }
        await CloseAsync(CancellationToken.None);
        _receiveCts?.Dispose();
        _sendLock.Dispose();
    }

    // Synchronous disposal for DI containers that don't honor IAsyncDisposable
    // (Microsoft.Extensions.DependencyInjection does, but defense in depth).
    // Runs the async path with GetAwaiter().GetResult(); safe at app shutdown
    // when no SynchronizationContext is captured.
    public void Dispose()
    {
        if (_disposed) return;
        try
        {
            // Run on the thread pool so DisposeAsync's continuations don't marshal back
            // to a blocked UI thread (App.OnExit disposes this on the WPF dispatcher).
            Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "CdpBrowserService synchronous dispose failed");
        }
    }
}