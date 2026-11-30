using System.Net;
using System.Net.WebSockets;
using System.Text.Json;

namespace TwinCatMcp.Hmi.Symbols;

/// <summary>
/// A read-only client for a running HMI engineering server (TcHmiSrv started by XAE, ws://127.0.0.1:&lt;port&gt;/).
///
/// The loopback endpoint accepts an unauthenticated connection as "__SystemUser", which is allowed to do anything:
/// add symbols, change the server config, write PLC variables. This client therefore sends only the commands in
/// <see cref="AllowedCommands"/>, never a writeValue, and only to a loopback host. The request is the server's
/// IMessage format: {"requestType":"ReadWrite","id":N,"commands":[{"symbol":"ListSymbols","commandOptions":["SendErrorMessage"]}]}.
/// Each call opens its own connection, which on loopback costs a few milliseconds and leaves no session to clean up.
/// </summary>
public sealed class HmiServerSymbolClient
{
    /// <summary>
    /// Server functions that only read. Config reads (TcHmiSrv.Config, ADS.Config, GetConfiguration) are left out on
    /// purpose: they return the server's key material and user data.
    /// </summary>
    public static readonly IReadOnlySet<string> AllowedCommands = new HashSet<string>(StringComparer.Ordinal)
    {
        "ListSymbols", "ListDomains", "Diagnostics", "GetCurrentUser", "GetServerInformation", "Heartbeat", "IsAuthRequired",
    };

    /// <summary>ListSymbols on a real project is about 150 KB; anything far beyond this is not a symbol list.</summary>
    private const int MaxResponseBytes = 64 * 1024 * 1024;

    private int _nextId;

    /// <param name="endpoint">"http://127.0.0.1:3003", "ws://127.0.0.1:3003/" or "127.0.0.1:3003"; the host must be loopback.</param>
    /// <param name="timeout">Per call, connect to last byte; default 10 s.</param>
    public HmiServerSymbolClient(string endpoint, TimeSpan? timeout = null)
    {
        Endpoint = ToWebSocketUri(endpoint);
        Timeout = timeout ?? TimeSpan.FromSeconds(10);
    }

    public Uri Endpoint { get; }
    public TimeSpan Timeout { get; }

    /// <summary>The server's symbol table (mapped PLC symbols and server functions), in the shape of the config's SYMBOLS.</summary>
    public async Task<IReadOnlyList<HmiMappedSymbol>> ListSymbolsAsync(CancellationToken cancellationToken = default)
    {
        using var value = await ReadAsync("ListSymbols", cancellationToken).ConfigureAwait(false);
        return ParseSymbols(value.RootElement);
    }

    /// <summary>The server extensions ("ADS", "TcHmiSrv", ...) by name.</summary>
    public async Task<IReadOnlyList<string>> ListDomainsAsync(CancellationToken cancellationToken = default)
    {
        using var value = await ReadAsync("ListDomains", cancellationToken).ConfigureAwait(false);
        return value.RootElement.ValueKind == JsonValueKind.Object ? value.RootElement.EnumerateObject().Select(p => p.Name).ToList() : [];
    }

    /// <summary>
    /// Sends one allow-listed read command and returns its readValue. Throws <see cref="ArgumentException"/> for any other
    /// symbol before anything is sent, <see cref="TimeoutException"/> after <see cref="Timeout"/>, and
    /// <see cref="InvalidOperationException"/> when the server answers with an error.
    /// </summary>
    public async Task<JsonDocument> ReadAsync(string commandSymbol, CancellationToken cancellationToken = default)
    {
        EnsureAllowed(commandSymbol);
        var id = Interlocked.Increment(ref _nextId);
        var request = BuildRequest(id, commandSymbol);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        using var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(Endpoint, timeout.Token).ConfigureAwait(false);
            await socket.SendAsync(request, WebSocketMessageType.Text, endOfMessage: true, timeout.Token).ConfigureAwait(false);
            while (true)
            {
                var message = await ReceiveAsync(socket, timeout.Token).ConfigureAwait(false);
                if (message is null) throw new InvalidOperationException($"The HMI server at {Endpoint} closed the connection before answering {commandSymbol}.");
                using var response = JsonDocument.Parse(message);
                // The server may push other messages (e.g. subscriptions) on a shared session; wait for our id.
                if (!IsResponseTo(response.RootElement, id)) continue;
                var result = ExtractReadValue(response.RootElement, commandSymbol);
                await CloseQuietlyAsync(socket).ConfigureAwait(false);
                return result;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The HMI server at {Endpoint} did not answer {commandSymbol} within {Timeout.TotalSeconds:0.#} s.");
        }
        catch (WebSocketException ex)
        {
            throw new InvalidOperationException($"Cannot reach the HMI engineering server at {Endpoint}: {ex.Message}", ex);
        }
        catch (JsonException ex)
        {
            // Something else listens on the port (or a proxy answered); say so instead of leaking a parser error.
            throw new InvalidOperationException($"The answer from {Endpoint} to {commandSymbol} is not JSON; is this a TwinCAT HMI server?", ex);
        }
    }

    internal static void EnsureAllowed(string commandSymbol)
    {
        if (!AllowedCommands.Contains(commandSymbol))
            throw new ArgumentException($"'{commandSymbol}' is not an allowed read-only HMI server command. Allowed: {string.Join(", ", AllowedCommands)}.", nameof(commandSymbol));
    }

    internal static byte[] BuildRequest(int id, string commandSymbol)
    {
        EnsureAllowed(commandSymbol);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("requestType", "ReadWrite");
            writer.WriteNumber("id", id);
            writer.WriteStartArray("commands");
            writer.WriteStartObject();
            writer.WriteString("symbol", commandSymbol);
            writer.WriteStartArray("commandOptions");
            writer.WriteStringValue("SendErrorMessage");
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    /// <summary>The server echoes the id as a double ("id":1.0), so it is compared as a number, not parsed as an Int32.</summary>
    internal static bool IsResponseTo(JsonElement response, int id)
        => response.TryGetProperty("id", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && number == id;

    /// <summary>The command's readValue, or the server's error (top-level or per command) as an exception.</summary>
    internal static JsonDocument ExtractReadValue(JsonElement response, string commandSymbol)
    {
        if (response.TryGetProperty("error", out var topError)) throw ServerError(commandSymbol, topError);
        if (!response.TryGetProperty("commands", out var commands) || commands.ValueKind != JsonValueKind.Array || commands.GetArrayLength() == 0)
            throw new InvalidOperationException($"The HMI server's answer to {commandSymbol} has no commands.");
        var command = commands[0];
        if (command.TryGetProperty("error", out var error)) throw ServerError(commandSymbol, error);
        return JsonDocument.Parse(command.TryGetProperty("readValue", out var value) ? value.GetRawText() : "null");
    }

    internal static IReadOnlyList<HmiMappedSymbol> ParseSymbols(JsonElement readValue)
        => readValue.ValueKind == JsonValueKind.Object
            ? readValue.EnumerateObject().Select(p => HmiMappedSymbol.FromJson(p.Name, p.Value)).ToList()
            : [];

    private static InvalidOperationException ServerError(string commandSymbol, JsonElement error)
    {
        string? Text(string name) => error.ValueKind == JsonValueKind.Object && error.TryGetProperty(name, out var v) ? v.ToString() : null;
        var message = Text("message") ?? Text("reason") ?? error.ToString();
        var reason = Text("reason") is { } r && r != message ? $" ({r})" : "";
        return new InvalidOperationException($"The HMI server refused {commandSymbol}: {message}{reason} [code {Text("code") ?? "?"}].");
    }

    private static async Task<byte[]?> ReceiveAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        using var message = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, result.Count);
            if (message.Length > MaxResponseBytes) throw new InvalidOperationException($"The HMI server's answer exceeded {MaxResponseBytes / (1024 * 1024)} MB.");
            if (result.EndOfMessage) return message.ToArray();
        }
    }

    /// <summary>
    /// Sends the close frame without waiting for the server's: TcHmiSrv 14.x answers a close handshake only after about
    /// 500 ms, which made every call ten times slower than the request itself (measured on a real engineering server).
    /// </summary>
    private static async Task CloseQuietlyAsync(ClientWebSocket socket)
    {
        try
        {
            using var close = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, close.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            // The answer is already read; a slow close handshake is not the caller's problem.
        }
    }

    /// <summary>
    /// Normalises an endpoint to ws://host:port/ and refuses any host that is not loopback. "localhost" becomes
    /// 127.0.0.1: the engineering server listens on IPv4 loopback only, and Windows spends about 2 s on the refused
    /// ::1 attempt before falling back (measured: 2.5 s per call against 0.5 s).
    /// </summary>
    internal static Uri ToWebSocketUri(string endpoint)
    {
        var text = endpoint.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "ws://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            throw new ArgumentException($"'{endpoint}' is not a valid HMI server endpoint.", nameof(endpoint));
        var scheme = uri.Scheme switch
        {
            "http" or "ws" => "ws",
            "https" or "wss" => "wss",
            _ => throw new ArgumentException($"'{endpoint}' is not an http(s) or ws(s) endpoint.", nameof(endpoint)),
        };
        var loopback = uri.IsLoopback || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));
        if (!loopback)
            throw new ArgumentException($"'{endpoint}' is not a loopback address. Only the local engineering server is read (127.0.0.1, ::1 or localhost).", nameof(endpoint));
        var host = string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1" : uri.Host;
        return new UriBuilder(uri) { Scheme = scheme, Host = host, Path = "/", Query = "", Fragment = "", UserName = "", Password = "" }.Uri;
    }
}
