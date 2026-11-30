using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TwinCatMcp.Hmi.Preview;

/// <summary>A CDP command that the browser answered with an error, or that could not be delivered.</summary>
public class CdpException : Exception
{
    public CdpException(string message, Exception? inner = null) : base(message, inner) { }

    /// <summary>The CDP error code (for example -32000), when the browser sent one.</summary>
    public int? Code { get; init; }
}

/// <summary>
/// The DevTools connection is gone (the browser exited, crashed or was disposed). Every call that was waiting and
/// every later call fails with this at once, so a tool never sits out its full timeout on a dead browser.
/// </summary>
public sealed class CdpConnectionClosedException : CdpException
{
    public CdpConnectionClosedException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>One CDP event. <see cref="SessionId"/> is null for browser-level events.</summary>
public readonly record struct CdpEvent(string Method, string? SessionId, JsonElement Params);

/// <summary>
/// A minimal Chrome DevTools Protocol client over one browser-level WebSocket, with flat sessions
/// (<c>Target.attachToTarget flatten:true</c>): every page is addressed by a <c>sessionId</c> on the same socket.
/// Written on <see cref="ClientWebSocket"/> and System.Text.Json so the server does not carry Playwright or
/// Puppeteer (and their own browser downloads) for what is a handful of commands.
/// </summary>
/// <remarks>
/// <para>Commands get increasing ids and complete when the matching answer arrives; events are dispatched by
/// method and sessionId on the receive loop, so handlers must be quick and must not wait for a command answer
/// (start the command and let it run instead).</para>
/// <para>The connection refuses <c>Input.*</c> methods outright: the preview never clicks, types or touches a
/// page, because an HMI page can write to a real PLC when a control is operated.</para>
/// </remarks>
public sealed class CdpConnection : IAsyncDisposable
{
    /// <summary>Command timeout when the caller gives none.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private const int RetainedBufferBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ClientWebSocket _socket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<long, PendingCall> _pending = new();
    private readonly ConcurrentDictionary<string, byte> _sentMethods = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _subscriptionsLock = new();
    private Subscription[] _subscriptions = [];
    private readonly Task _receiveLoop;
    private long _nextId;
    private Exception? _closeReason;

    private sealed record PendingCall(string Method, TaskCompletionSource<JsonElement> Completion);

    private sealed class Subscription(string? method, string? sessionId, bool anySession, Action<CdpEvent> handler)
    {
        public Action<CdpEvent> Handler { get; } = handler;

        public bool Matches(in CdpEvent e)
            => (method is null || string.Equals(method, e.Method, StringComparison.Ordinal))
               && (anySession || string.Equals(sessionId, e.SessionId, StringComparison.Ordinal));
    }

    private CdpConnection(ClientWebSocket socket)
    {
        _socket = socket;
        _receiveLoop = Task.Run(ReceiveLoopAsync);
    }

    /// <summary>
    /// Connects to a browser's DevTools WebSocket (<c>ws://127.0.0.1:&lt;port&gt;/devtools/browser/&lt;id&gt;</c>).
    /// Only loopback endpoints are accepted: the preview drives a browser this process started, never a remote one.
    /// </summary>
    public static async Task<CdpConnection> ConnectAsync(Uri endpoint, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.Scheme is not ("ws" or "wss") || !PreviewNetworkPolicy.IsLoopbackHost(endpoint.Host))
            throw new ArgumentException($"'{endpoint}' is not a loopback DevTools WebSocket endpoint.", nameof(endpoint));

        var socket = new ClientWebSocket();
        // CDP answers can be several MB (screenshots); the loop reassembles fragments, so the buffer only sets chunk size.
        socket.Options.SetBuffer(64 * 1024, 64 * 1024);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout ?? DefaultTimeout);
        try
        {
            await socket.ConnectAsync(endpoint, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            socket.Dispose();
            if (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                throw new TimeoutException($"Could not connect to the DevTools endpoint {endpoint} in time.", ex);
            throw;
        }
        return new CdpConnection(socket);
    }

    /// <summary>True once the socket is gone; every pending and later call then fails.</summary>
    public bool IsClosed => Volatile.Read(ref _closeReason) is not null;

    /// <summary>Completes when the connection closes for any reason.</summary>
    public Task Completion => _closed.Task;

    /// <summary>Raised once, on a thread-pool thread, when the connection closes.</summary>
    public event Action<Exception>? Closed;

    /// <summary>Every method name sent on this connection (a trace for the "no Input.*" safety test).</summary>
    public IReadOnlyCollection<string> SentMethods => _sentMethods.Keys.ToArray();

    /// <summary>
    /// Sends a command and waits for its result. <paramref name="parameters"/> is serialized with System.Text.Json
    /// (anonymous objects with camelCase members; null members are left out). Throws <see cref="CdpException"/>
    /// for a CDP error, <see cref="CdpConnectionClosedException"/> when the browser goes away and
    /// <see cref="TimeoutException"/> when no answer arrives in time.
    /// </summary>
    public async Task<JsonElement> SendAsync(
        string method,
        object? parameters = null,
        string? sessionId = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(method);
        if (method.StartsWith("Input.", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The HMI preview never sends {method}: input events could operate controls that write to a PLC.");
        ThrowIfClosed(method);

        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = new PendingCall(method, completion);
        // Close() may have drained _pending between the check above and the insert; fail this call the same way.
        if (IsClosed && _pending.TryRemove(id, out _))
            ThrowIfClosed(method);

        ReadOnlyMemory<byte> payload;
        try
        {
            payload = Serialize(id, method, parameters, sessionId);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
        _sentMethods.TryAdd(method, 0);

        var limit = timeout ?? DefaultTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(limit);

        // The timeout covers the whole call: waiting behind another command's send counts too, so a browser that
        // stopped reading cannot hold every caller past its timeout.
        try
        {
            await _sendLock.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _pending.TryRemove(id, out _);
            if (cancellationToken.IsCancellationRequested)
                throw;
            throw new TimeoutException($"{method} could not be sent within {limit.TotalSeconds:0.#} s: an earlier command is still being written.");
        }
        try
        {
            // Never pass the caller's token to the socket: cancelling a ClientWebSocket send aborts the socket.
            var send = _socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, _shutdown.Token).AsTask();
            try
            {
                await send.WaitAsync(limit).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The browser stopped reading. A half-written frame leaves the socket unusable, so end the connection:
                // every caller then fails at once instead of queueing behind this send.
                _pending.TryRemove(id, out _);
                Close(new CdpConnectionClosedException($"The browser stopped reading DevTools commands ({method} could not be written within {limit.TotalSeconds:0.#} s)."));
                try
                {
                    await send.ConfigureAwait(false);
                }
                catch
                {
                    // Aborted by Close().
                }
                throw new TimeoutException($"{method} could not be written within {limit.TotalSeconds:0.#} s; the DevTools connection was closed.");
            }
        }
        catch (Exception ex) when (ex is not TimeoutException)
        {
            _pending.TryRemove(id, out _);
            ThrowIfClosed(method);
            throw new CdpConnectionClosedException($"Could not send {method}: {ex.Message}", ex);
        }
        finally
        {
            _sendLock.Release();
        }

        try
        {
            return await completion.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _pending.TryRemove(id, out _);
            throw new TimeoutException($"{method} did not answer within {limit.TotalSeconds:0.#} s.");
        }
        catch (OperationCanceledException)
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    /// <summary>
    /// Calls <paramref name="handler"/> for events of <paramref name="method"/> (any method when null) on
    /// <paramref name="sessionId"/> (browser-level events when null). Dispose the result to unsubscribe.
    /// </summary>
    public IDisposable Subscribe(string? method, string? sessionId, Action<CdpEvent> handler)
        => AddSubscription(new Subscription(method, sessionId, anySession: false, handler));

    /// <summary>Like <see cref="Subscribe"/>, for events of <paramref name="method"/> on every session.</summary>
    public IDisposable SubscribeAnySession(string? method, Action<CdpEvent> handler)
        => AddSubscription(new Subscription(method, null, anySession: true, handler));

    /// <summary>
    /// Waits for the next event of <paramref name="method"/> on <paramref name="sessionId"/> that passes
    /// <paramref name="predicate"/>. The subscription is in place when this method returns its task, so start the
    /// wait first and then send the command that causes the event.
    /// </summary>
    public Task<CdpEvent> WaitForEventAsync(
        string method,
        string? sessionId,
        TimeSpan timeout,
        Func<CdpEvent, bool>? predicate = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfClosed(method);
        var tcs = new TaskCompletionSource<CdpEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscription = Subscribe(method, sessionId, e =>
        {
            if (predicate is null || predicate(e))
                tcs.TrySetResult(e);
        });
        return AwaitAsync();

        async Task<CdpEvent> AwaitAsync()
        {
            using var _ = subscription;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            try
            {
                // A dead browser ends the wait at once instead of after the timeout.
                await Task.WhenAny(tcs.Task, _closed.Task).WaitAsync(cts.Token).ConfigureAwait(false);
                if (tcs.Task.IsCompleted)
                    return await tcs.Task.ConfigureAwait(false);
                ThrowIfClosed(method);
                throw new CdpConnectionClosedException($"{method} was abandoned: the DevTools connection closed.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"{method} did not arrive within {timeout.TotalSeconds:0.#} s.");
            }
        }
    }

    /// <summary>Attaches to a target as a flat session and returns its sessionId.</summary>
    public async Task<string> AttachToTargetAsync(string targetId, CancellationToken cancellationToken = default)
    {
        var result = await SendAsync("Target.attachToTarget", new { targetId, flatten = true }, cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.GetProperty("sessionId").GetString()
               ?? throw new CdpException($"Target.attachToTarget returned no sessionId for {targetId}.");
    }

    public async ValueTask DisposeAsync()
    {
        Close(new CdpConnectionClosedException("The DevTools connection was disposed."));
        try
        {
            await _receiveLoop.ConfigureAwait(false);
        }
        catch
        {
            // The loop reports through Close(); nothing more to observe here.
        }
        _socket.Dispose();
        _shutdown.Dispose();
    }

    private IDisposable AddSubscription(Subscription subscription)
    {
        lock (_subscriptionsLock)
            _subscriptions = [.. _subscriptions, subscription];
        return new Unsubscriber(this, subscription);
    }

    private void RemoveSubscription(Subscription subscription)
    {
        lock (_subscriptionsLock)
            _subscriptions = _subscriptions.Where(s => !ReferenceEquals(s, subscription)).ToArray();
    }

    private sealed class Unsubscriber(CdpConnection owner, Subscription subscription) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.RemoveSubscription(subscription);
        }
    }

    private static ReadOnlyMemory<byte> Serialize(long id, string method, object? parameters, string? sessionId)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", id);
            writer.WriteString("method", method);
            if (parameters is not null)
            {
                writer.WritePropertyName("params");
                if (parameters is JsonElement element)
                    element.WriteTo(writer);
                else
                    JsonSerializer.Serialize(writer, parameters, parameters.GetType(), SerializerOptions);
            }
            if (sessionId is not null)
                writer.WriteString("sessionId", sessionId);
            writer.WriteEndObject();
        }
        return buffer.WrittenMemory;
    }

    private async Task ReceiveLoopAsync()
    {
        var chunk = new byte[64 * 1024];
        var message = new ArrayBufferWriter<byte>(64 * 1024);
        Exception reason;
        try
        {
            while (true)
            {
                message.ResetWrittenCount();
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(chunk.AsMemory(), _shutdown.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        reason = new CdpConnectionClosedException("The browser closed the DevTools connection.");
                        goto closed;
                    }
                    message.Write(chunk.AsSpan(0, result.Count));
                }
                while (!result.EndOfMessage);

                Dispatch(message.WrittenSpan);
                // A full-page screenshot can grow the buffer to tens of MB; do not keep that for the browser's life.
                if (message.Capacity > RetainedBufferBytes)
                    message = new ArrayBufferWriter<byte>(64 * 1024);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            reason = new CdpConnectionClosedException("The DevTools connection was disposed.");
        }
        catch (Exception ex)
        {
            reason = new CdpConnectionClosedException($"The DevTools connection was lost: {ex.Message}", ex);
        }
    closed:
        Close(reason);
    }

    private void Dispatch(ReadOnlySpan<byte> utf8)
    {
        JsonElement root;
        try
        {
            // Deserialize<JsonElement> gives an element that owns its memory, so handlers may keep it.
            root = JsonSerializer.Deserialize<JsonElement>(utf8);
        }
        catch (JsonException)
        {
            return;
        }
        try
        {
            DispatchMessage(root);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or KeyNotFoundException)
        {
            // A message of an unexpected shape is dropped; it must not end the connection for every page.
        }
    }

    private void DispatchMessage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return;

        if (root.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt64(out var id))
        {
            if (!_pending.TryRemove(id, out var call))
                return;
            if (root.TryGetProperty("error", out var error))
            {
                var isObject = error.ValueKind == JsonValueKind.Object;
                var text = isObject && error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : error.GetRawText();
                if (isObject && error.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String)
                    text += $" ({data.GetString()})";
                call.Completion.TrySetException(new CdpException($"{call.Method} failed: {text}")
                {
                    Code = isObject && error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var code) ? code : null,
                });
            }
            else
            {
                call.Completion.TrySetResult(root.TryGetProperty("result", out var r) ? r : default);
            }
            return;
        }

        if (!root.TryGetProperty("method", out var methodElement) || methodElement.ValueKind != JsonValueKind.String
            || methodElement.GetString() is not { } method)
            return;
        var sessionId = root.TryGetProperty("sessionId", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        var e = new CdpEvent(method, sessionId, root.TryGetProperty("params", out var p) ? p : default);
        foreach (var subscription in Volatile.Read(ref _subscriptions))
        {
            if (!subscription.Matches(e))
                continue;
            try
            {
                subscription.Handler(e);
            }
            catch
            {
                // A faulty handler must not stop the receive loop for every other page and call.
            }
        }
    }

    private void Close(Exception reason)
    {
        if (Interlocked.CompareExchange(ref _closeReason, reason, null) is not null)
            return;
        try
        {
            _shutdown.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        try
        {
            _socket.Abort();
        }
        catch
        {
        }
        foreach (var id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out var call))
                call.Completion.TrySetException(new CdpConnectionClosedException(
                    $"{call.Method} was abandoned: {reason.Message}", reason));
        }
        _closed.TrySetResult();
        var handlers = Closed;
        if (handlers is not null)
            ThreadPool.QueueUserWorkItem(_ => handlers(reason));
    }

    private void ThrowIfClosed(string method)
    {
        if (Volatile.Read(ref _closeReason) is { } reason)
            throw new CdpConnectionClosedException($"Cannot run {method}: {reason.Message}", reason);
    }
}
