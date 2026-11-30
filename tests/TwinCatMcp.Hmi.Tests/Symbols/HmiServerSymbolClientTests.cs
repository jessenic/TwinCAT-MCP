using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TwinCatMcp.Hmi.Symbols;
using Xunit.Abstractions;

namespace TwinCatMcp.Hmi.Tests.Symbols;

public class HmiServerSymbolClientTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("AddSymbol")]
    [InlineData("TcHmiSrv.Config")]
    [InlineData("ADS.Config")]
    [InlineData("GetConfiguration")]
    [InlineData("PLC1.MAIN.bStart")]
    [InlineData("listsymbols")]
    [InlineData("")]
    public async Task Refuses_commands_outside_the_allow_list_before_connecting(string symbol)
    {
        // Port 9 (discard) on loopback: nothing should even try to connect.
        var client = new HmiServerSymbolClient("http://127.0.0.1:9", TimeSpan.FromMilliseconds(200));

        var error = await Assert.ThrowsAsync<ArgumentException>(() => client.ReadAsync(symbol));
        Assert.Contains("not an allowed read-only", error.Message);
        Assert.Throws<ArgumentException>(() => HmiServerSymbolClient.BuildRequest(1, symbol));
    }

    [Fact]
    public void Builds_the_documented_request_without_a_write_value()
    {
        var request = Encoding.UTF8.GetString(HmiServerSymbolClient.BuildRequest(7, "ListSymbols"));

        Assert.Equal("""{"requestType":"ReadWrite","id":7,"commands":[{"symbol":"ListSymbols","commandOptions":["SendErrorMessage"]}]}""", request);
        Assert.DoesNotContain("writeValue", request);
    }

    [Theory]
    [InlineData("http://127.0.0.1:3003", "ws://127.0.0.1:3003/")]
    [InlineData("ws://127.0.0.1:3003/", "ws://127.0.0.1:3003/")]
    [InlineData("127.0.0.1:3004", "ws://127.0.0.1:3004/")]
    [InlineData("http://localhost:3003/engineering.html?x=1", "ws://127.0.0.1:3003/")]
    [InlineData("ws://user:pw@127.0.0.1:3003", "ws://127.0.0.1:3003/")]
    [InlineData("https://[::1]:3443", "wss://[::1]:3443/")]
    public void Normalises_the_endpoint_to_a_websocket_uri(string endpoint, string expected)
    {
        Assert.Equal(expected, HmiServerSymbolClient.ToWebSocketUri(endpoint).ToString());
    }

    [Theory]
    [InlineData("http://10.0.0.5:3003")]
    [InlineData("http://plc.example.com:3003")]
    [InlineData("ftp://127.0.0.1:3003")]
    [InlineData("not a uri")]
    public void Refuses_non_loopback_endpoints(string endpoint)
    {
        Assert.Throws<ArgumentException>(() => new HmiServerSymbolClient(endpoint));
    }

    [Fact]
    public void Parses_a_ListSymbols_answer()
    {
        using var response = JsonDocument.Parse("""
            {"id":1,"requestType":"ReadWrite","apiVersion":22.0,"commands":[{"symbol":"ListSymbols","readValue":{
              "PLC1.MAIN.bStart":{"ACCESS":3,"DOMAIN":"ADS","HIDDEN":false,"MAPPING":"PLC1::MAIN::bStart","OPTIONS":{},"SCHEMA":{"$ref":"tchmi:general#/definitions/BOOL"},"USEMAPPING":true,"VERSIONS":[1.0]},
              "ListDomains":{"ACCESS":3,"DOMAIN":"TcHmiSrv","HIDDEN":true,"MAPPING":"ListDomains","SCHEMA":{"function":true}}
            }}]}
            """);
        using var value = HmiServerSymbolClient.ExtractReadValue(response.RootElement, "ListSymbols");

        var symbols = HmiServerSymbolClient.ParseSymbols(value.RootElement);
        Assert.Equal(["PLC1.MAIN.bStart", "ListDomains"], symbols.Select(s => s.Name));
        Assert.Equal("MAIN.bStart", symbols[0].PlcPath);
        Assert.Equal("tchmi:general#/definitions/BOOL", symbols[0].SchemaRef);
        Assert.True(symbols[1].Hidden);
    }

    [Theory]
    [InlineData("""{"id":1.0,"commands":[]}""", 1, true)] // what TcHmiSrv 14.x actually sends
    [InlineData("""{"id":1,"commands":[]}""", 1, true)]
    [InlineData("""{"id":2.0,"commands":[]}""", 1, false)]
    [InlineData("""{"id":"1","commands":[]}""", 1, false)]
    [InlineData("""{"commands":[]}""", 1, false)]
    public void Matches_the_response_id_as_a_number(string json, int id, bool expected)
    {
        using var response = JsonDocument.Parse(json);
        Assert.Equal(expected, HmiServerSymbolClient.IsResponseTo(response.RootElement, id));
    }

    [Theory]
    [InlineData("""{"id":1,"commands":[{"symbol":"ListSymbols","error":{"code":513,"message":"ERROR_ACCESS_DENIED","reason":"Not allowed"}}]}""", "ERROR_ACCESS_DENIED")]
    [InlineData("""{"id":1,"error":{"code":1,"message":"Invalid request"}}""", "Invalid request")]
    [InlineData("""{"id":1,"commands":[]}""", "no commands")]
    public void Turns_server_errors_into_exceptions(string json, string expected)
    {
        using var response = JsonDocument.Parse(json);
        var error = Assert.Throws<InvalidOperationException>(() => HmiServerSymbolClient.ExtractReadValue(response.RootElement, "ListSymbols"));
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public async Task Times_out_when_the_server_never_answers()
    {
        // A listener that accepts the TCP connection but never completes the WebSocket handshake.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var client = new HmiServerSymbolClient($"http://127.0.0.1:{port}", TimeSpan.FromMilliseconds(300));

        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => client.ListSymbolsAsync());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task Honours_cancellation()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var client = new HmiServerSymbolClient($"http://127.0.0.1:{port}", TimeSpan.FromSeconds(30));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ListSymbolsAsync(cancel.Token));
    }

    [Fact]
    public async Task Round_trips_ListSymbols_skips_other_messages_and_does_not_wait_for_the_close_handshake()
    {
        using var server = new FakeHmiServer(request => [
            """{"id":99.0,"commands":[{"symbol":"Heartbeat"}]}""",
            """{"id":1.0,"requestType":"ReadWrite","commands":[{"symbol":"ListSymbols","readValue":{"PLC1.MAIN.bStart":{"DOMAIN":"ADS","MAPPING":"PLC1::MAIN::bStart","SCHEMA":{"$ref":"tchmi:general#/definitions/BOOL"},"CUSTOMERDATA":"x"}}}]}""",
        ]);
        var client = new HmiServerSymbolClient(server.Endpoint, TimeSpan.FromSeconds(5));

        var watch = Stopwatch.StartNew();
        var symbols = await client.ListSymbolsAsync();
        watch.Stop();

        Assert.Equal("PLC1.MAIN.bStart", Assert.Single(symbols).Name);
        Assert.Equal("MAIN.bStart", symbols[0].PlcPath);
        var request = Assert.Single(server.Requests);
        Assert.Contains("\"symbol\":\"ListSymbols\"", request);
        Assert.DoesNotContain("writeValue", request);
        // The fake server never answers the close frame; a client waiting for it would stop only at its 1 s close timeout.
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(900), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task Reports_a_non_JSON_answer_as_not_an_HMI_server()
    {
        using var server = new FakeHmiServer(_ => ["<html>not an HMI server</html>"]);
        var client = new HmiServerSymbolClient(server.Endpoint, TimeSpan.FromSeconds(5));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ListDomainsAsync());
        Assert.Contains("not JSON", error.Message);
    }

    [HmiLiveServerFact]
    public async Task Lists_symbols_from_a_running_engineering_server()
    {
        var client = new HmiServerSymbolClient(Environment.GetEnvironmentVariable(HmiLiveServerFactAttribute.Variable)!);

        var watch = Stopwatch.StartNew();
        var symbols = await client.ListSymbolsAsync();
        var domains = await client.ListDomainsAsync();
        watch.Stop();

        var plc = symbols.Where(s => s.Runtime is not null).ToList();
        output.WriteLine($"ListSymbols: {symbols.Count} symbols, {symbols.Count(s => !s.Hidden)} visible, {plc.Count} PLC symbols " +
            $"({string.Join(", ", plc.GroupBy(s => s.Runtime).Select(g => $"{g.Key}: {g.Count()}"))}); domains: {string.Join(", ", domains)}; {watch.ElapsedMilliseconds} ms");
        foreach (var symbol in plc.Take(5))
            output.WriteLine($"  {symbol.Name} -> {symbol.PlcPath} ({symbol.SchemaTypeName})");

        Assert.NotEmpty(symbols);
        Assert.Contains("ADS", domains);
        Assert.Contains(symbols, s => s.Name.StartsWith("PLC1.", StringComparison.Ordinal) && s.Domain == "ADS" && s.PlcPath is not null);
        Assert.All(plc, s => Assert.False(string.IsNullOrEmpty(s.SchemaRef)));
    }
}
