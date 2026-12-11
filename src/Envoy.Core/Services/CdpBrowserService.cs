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

    public async Task NavigateAsync(string url, CancellationToken ct = default)
    {
        // Register the load-event waiter BEFORE navigating so a fast page load can't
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

        foreach (var ch in text)
        {
            // Per-keystroke human-cadence jitter only when stealth input is enabled.
            if (_settings.StealthModeEnabled)
                await Task.Delay(_humanization.GetTypingDelay(), ct);

            string code;
            int vkCode;
            if (char.IsLetter(ch))
            {
                code = $"Key{char.ToUpperInvariant(ch)}";
                vkCode = (int)char.ToUpperInvariant(ch);
            }
            else if (char.IsDigit(ch))
            {
                code = $"Digit{ch}";
                vkCode = (int)ch;
            }
            else
            {
                code = ch switch
                {
                    ' ' => "Space",
                    '.' => "Period",
                    ',' => "Comma",
                    '@' => "Digit2",
                    '-' => "Minus",
                    '_' => "Minus",
                    '\t' => "Tab",
                    '\n' => "Enter",
                    '\r' => "Enter",
                    _ => ch.ToString()
                };
                vkCode = (int)ch;
            }

            await SendCommandAsync("Input.dispatchKeyEvent", new
            {
                type = "keyDown",
                text = ch.ToString(),
                unmodifiedText = ch.ToString(),
                code,
                key = ch.ToString(),
                windowsVirtualKeyCode = vkCode,
                nativeVirtualKeyCode = vkCode
            }, ct);

            await SendCommandAsync("Input.dispatchKeyEvent", new
            {
                type = "keyUp",
                code,
                key = ch.ToString(),
                windowsVirtualKeyCode = vkCode,
                nativeVirtualKeyCode = vkCode
            }, ct);
        }
    }

    public async Task ClickAsync(string nodeId, CancellationToken ct = default)
    {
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
            return;
        }

        // Stealth (gated by StealthModeEnabled): human-cadence movement along a Bezier path.
        var (x, y) = _humanization.GetClickTarget(box.Value.x, box.Value.y, box.Value.width, box.Value.height);
        var path = _humanization.GenerateMousePath(0, 0, x, y);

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
        // (~256x60), while an actual challenge iframe/card is tall.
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

        foreach (var selector in challengeSelectors)
        {
            if (await HasNonTrivialElementAsync(selector, ct))
                return true;
        }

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

    /// <summary>True when the selector matches an element whose rendered box is
    /// large enough to be a real challenge widget (not the passive badge) and
    /// which is actually in the viewport tree (not display:none).</summary>
    private async Task<bool> HasNonTrivialElementAsync(string selector, CancellationToken ct)
    {
        var nodeId = await QuerySelectorAsync(selector, ct);
        if (nodeId == null) return false;

        try
        {
            var box = await SendCommandAsync("DOM.getBoxModel", new { nodeId }, ct);
            if (box.TryGetProperty("model", out var model))
            {
                double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
                foreach (var v in model.GetProperty("content").EnumerateArray())
                {
                    var n = v.GetDouble();
                    if (minX > n) minX = n; else if (maxX < n) maxX = n;
                    if (minY > n) minY = n; else if (maxY < n) maxY = n;
                }
                // Coarse parse guard: the content quad is flat [x1,y1,x2,y2,...];
                // when in doubt (unparseable), be conservative and do NOT flag.
                if (maxX > minX && maxY > minY)
                    return (maxY - minY) >= 120;
            }
        }
        catch
        {
            // Box model unavailable for iframe content etc. — without size
            // evidence, badge-sized matches must not hand off. Treat as no
            // challenge; the phrase checks below remain the safety net.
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