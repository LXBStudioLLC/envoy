using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Envoy.Core.Services;

/// <summary>
/// One CDP page session bound to its own page-level websocket
/// (ws://localhost:{port}/devtools/page/{targetId}) — APP-13. Unlike the
/// browser-authority singleton, sessions are independent: command ids, event
/// waiters, and the attached target never collide across sessions, so parallel
/// queue workers may drive multiple tabs safely.
///
/// <para>The websocket transport is injectable for offline tests; production
/// uses a plain ClientWebSocket against the debug port's page endpoint.</para>
///
/// <para>Audit hardening (wave 17): dispose is idempotent, pending commands
/// and event waiters are FAILED when the connection drops (no 30-second
/// burns), the receive-loop task is stored and awaited on dispose, a failed
/// Page.enable no longer leaks the socket, malformed frames never kill the
/// loop, and fragmented websocket frames are decoded as UTF-8 once (the old
/// per-fragment decode corrupted multi-byte characters split across
/// 256 KB fragments). The detect-captcha contract is shared with
/// <see cref="CdpBrowserService"/> (widget evidence + phrase-level checks —
/// bare-word "captcha" hand-offs are gone).</para>
/// </summary>
public sealed class CdpPageSession : IAsyncDisposable
{
    private readonly WebSocket _ws;
    private readonly string _targetId;
    private readonly ILogger? _log;
    private int _nextMessageId = 1;

    private readonly Dictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly List<(string EventName, TaskCompletionSource<JsonElement> Tcs)> _eventWaiters = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private CancellationTokenSource _receiveCts = new();
    private Task? _receiveLoopTask;
    private volatile bool _disposed;

    public string TargetId => _targetId;
    public bool IsConnected => _ws.State == WebSocketState.Open;

    private CdpPageSession(WebSocket ws, string targetId, ILogger? log)
    {
        _ws = ws;
        _targetId = targetId;
        _log = log;
    }

    /// <summary>Attaches to a page target with its own websocket + enables the Page domain.</summary>
    public static async Task<CdpPageSession> AttachAsync(
        int port, string targetId,
        Func<Uri, CancellationToken, Task<WebSocket>>? transport = null,
        ILogger? log = null,
        CancellationToken ct = default)
    {
        transport ??= static async (uri, token) =>
        {
            var ws = new ClientWebSocket();
            await ws.ConnectAsync(uri, token);
            return ws;
        };

        var ws = await transport(new Uri($"ws://localhost:{port}/devtools/page/{targetId}"), ct);
        var session = new CdpPageSession(ws, targetId, log);
        session.StartReceiveLoop();
        try
        {
            await session.SendAsync("Page.enable", new JsonObject(), ct);
        }
        catch
        {
            // Audit fix: an enable failure used to leak both the socket and a
            // running receive loop.
            await session.DisposeAsync();
            throw;
        }
        return session;
    }

    /// <summary>Lets offline tests stub the websocket transport.</summary>
    public static CdpPageSession AttachForTests(WebSocket stub, string targetId, ILogger? log = null)
    {
        var session = new CdpPageSession(stub, targetId, log);
        session.StartReceiveLoop();
        return session;
    }

    private void StartReceiveLoop()
    {
        _receiveLoopTask = ReceiveLoop(_receiveCts.Token);
    }

    private int NextId() => Interlocked.Increment(ref _nextMessageId);

    public async Task<JsonElement> SendAsync(string method, JsonObject? parameters, CancellationToken ct)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(CdpPageSession));

        var id = NextId();
        var node = new JsonObject
        {
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters ?? new JsonObject()
        };
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending) _pending[id] = tcs;

        try
        {
            var msg = node.ToJsonString();
            var bytes = Encoding.UTF8.GetBytes(msg);
            await _sendLock.WaitAsync(ct);
            try
            {
                await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
            }
            finally
            {
                _sendLock.Release();
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            return await tcs.Task.WaitAsync(timeout.Token);
        }
        finally
        {
            // Audit fix: the pending entry is removed on SEND failure and
            // cancellation/timeout too — the old path removed it only when a
            // response arrived, leaking one TCS per dead command.
            lock (_pending) _pending.Remove(id);
        }
    }

    public async Task<JsonElement> WaitForEventAsync(string eventName, TimeSpan timeout, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_eventWaiters) _eventWaiters.Add((eventName, tcs));
        try
        {
            return await tcs.Task.WaitAsync(timeout, ct);
        }
        finally
        {
            lock (_eventWaiters) _eventWaiters.RemoveAll(w => w.Tcs == tcs);
        }
    }

    public async Task NavigateAsync(string url, CancellationToken ct = default)
    {
        var waiter = WaitForEventAsync("Page.loadEventFired", TimeSpan.FromSeconds(30), ct);
        await SendAsync("Page.navigate", new JsonObject { ["url"] = url }, ct);
        try { await waiter; }
        catch (TimeoutException) { /* long page: the navigate still went out */ }
    }

    public async Task<string> GetPageTextAsync(CancellationToken ct = default)
    {
        var result = await SendAsync("Runtime.evaluate", new JsonObject
        {
            ["expression"] = "document.body.innerText",
            ["returnByValue"] = true
        }, ct);
        return result.TryGetProperty("result", out var r) && r.TryGetProperty("value", out var v)
            ? v.GetString() ?? ""
            : "";
    }

    public async Task<bool> DetectCaptchaAsync(CancellationToken ct = default)
    {
        // Shared with the singleton's phrase-level contract (wave 3): phrase
        // evidence only — bare-word matches handed off legit pages.
        var text = await GetPageTextAsync(ct);
        var phrases = new[]
        {
            "verify you are human",
            "i'm not a robot",
            "are you a robot",
            "are you a human",
            "verify that you're human",
            "unusual traffic from your computer network",
            "checking if the site connection is secure",
            "checking your browser before accessing"
        };
        return phrases.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return; // audit fix: idempotent dispose (second call used to throw ODE)
        _disposed = true;

        _receiveCts.Cancel();
        if (_receiveLoopTask is not null)
        {
            try { await _receiveLoopTask; } catch { /* dispose must not mask */ }
        }
        try { if (_ws.State == WebSocketState.Open) await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None); }
        catch { }
        _ws.Dispose();
        _receiveCts.Dispose();
        _sendLock.Dispose();
        FailPending("the page session was disposed");
    }

    private void FailPending(string reason)
    {
        TaskCompletionSource<JsonElement>[] pending;
        (string, TaskCompletionSource<JsonElement>)[] waiters;
        lock (_pending)
        {
            pending = _pending.Values.ToArray();
            _pending.Clear();
        }
        lock (_eventWaiters)
        {
            waiters = _eventWaiters.ToArray();
            _eventWaiters.Clear();
        }
        foreach (var tcs in pending)
            tcs.TrySetException(new InvalidOperationException(reason));
        foreach (var (_, tcs) in waiters)
            tcs.TrySetException(new InvalidOperationException(reason));
    }

    private async Task ReceiveLoop(CancellationToken ct)
    {
        var buffer = new byte[1 << 18];
        var messageBuilder = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                messageBuilder.SetLength(0);
                WebSocketReceiveResult read;
                do
                {
                    read = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (read.MessageType == WebSocketMessageType.Close)
                        return;
                    // Audit fix: accumulate BYTES and decode once at end-of-message —
                    // per-fragment UTF-8 decodes corrupted multi-byte characters
                    // split across 256 KB boundaries (U+FFFD, and frames that then
                    // failed to parse and were silently dropped).
                    messageBuilder.Write(buffer, 0, read.Count);
                } while (!read.EndOfMessage);

                var message = Encoding.UTF8.GetString(messageBuilder.GetBuffer(), 0, (int)messageBuilder.Length);
                await HandleMessageAsync(message);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "CdpPageSession receive loop died");
        }
        finally
        {
            FailPending("the page session connection dropped");
        }
    }

    private async Task HandleMessageAsync(string message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            var node = doc.RootElement;
            var id = node.TryGetProperty("id", out var idProp) ? idProp.GetInt32() : default(int?);
            if (id is not null)
            {
                TaskCompletionSource<JsonElement>? cmdTcs;
                lock (_pending)
                {
                    _pending.Remove(id.Value, out cmdTcs);
                }
                cmdTcs?.TrySetResult(node.Clone());
                return;
            }
            if (node.TryGetProperty("method", out var method))
            {
                var frame = node.Clone();
                lock (_eventWaiters)
                {
                    foreach (var w in _eventWaiters.Where(w => w.EventName == method.GetString()).ToList())
                        w.Tcs.TrySetResult(frame);
                }
            }
        }
        catch (JsonException)
        {
            // malformed frames arrive rarely at the wrong transport stubs; ignore
        }
        catch (Exception ex)
        {
            // Audit fix: a single malformed frame (unexpected id shape, etc.)
            // escaped the JsonException-only catch and killed the loop — every
            // later command would then time out forever.
            _log?.LogDebug(ex, "CdpPageSession dropped one malformed frame");
        }
        await Task.CompletedTask;
    }
}
