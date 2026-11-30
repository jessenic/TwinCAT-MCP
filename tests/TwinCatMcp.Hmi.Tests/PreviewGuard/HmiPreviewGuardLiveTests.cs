using System.Text;
using System.Text.Json;
using TwinCatMcp.Hmi.Preview;
using Xunit.Abstractions;

namespace TwinCatMcp.Hmi.Tests.PreviewGuard;

/// <summary>
/// Opt-in live test of the write guard against a running engineering server of a scratch copy whose ADS extension is
/// READ_ONLY: set TWINCAT_HMI_PREVIEW_ENDPOINT to its loopback origin, and TWINCAT_HMI_PREVIEW_PROJECT to the HMI
/// project folder of that copy to load every view, content and user control (else only Desktop.view). Never point
/// it at a server wired to a real PLC. TWINCAT_HMI_PREVIEW_PAGES=a.view,b.content limits the pages. TWINCAT_HMI_GUARD_RECORD=&lt;file&gt; also writes every frame the pages tried to
/// send, and the frames they received, as JSON lines (the recording the allow-list is built from).
/// </summary>
public sealed class HmiPreviewGuardLiveTests(ITestOutputHelper output)
{
    private const string EndpointVariable = "TWINCAT_HMI_PREVIEW_ENDPOINT";
    private const string ProjectVariable = "TWINCAT_HMI_PREVIEW_PROJECT";
    private const string RecordVariable = "TWINCAT_HMI_GUARD_RECORD";
    private const string PagesVariable = "TWINCAT_HMI_PREVIEW_PAGES";

    private const string ReadyExpression =
        "(typeof TcHmi !== 'undefined' && TcHmi.Server && TcHmi.Server.isWebsocketReady && TcHmi.Server.isWebsocketReady())"
        + " && document.querySelectorAll('[data-tchmi-type]').length > 0"
        + " ? document.querySelectorAll('[data-tchmi-type]').length : false";

    public sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EndpointVariable)))
                Skip = $"Set {EndpointVariable} to a scratch engineering server origin to run the live guard test.";
            else if (HmiPreviewBrowser.LocateBrowser() is null)
                Skip = "No Microsoft Edge or Google Chrome is installed.";
        }
    }

    [LiveFact]
    public async Task EveryPage_LoadsUnderTheGuard_AndNoWriteLeavesTheBrowser()
    {
        var endpoint = Environment.GetEnvironmentVariable(EndpointVariable)!.TrimEnd('/');
        var origin = PreviewNetworkPolicy.GetPageOrigin(endpoint + "/");
        // 3003 is the IDE's default engineering server port, which may serve a real project wired to a real PLC: never preview it from a test.
        Assert.False(new Uri(origin).Port == 3003, "The live guard test refuses port 3003.");
        var project = Environment.GetEnvironmentVariable(ProjectVariable);
        var pages = Environment.GetEnvironmentVariable(PagesVariable) is { Length: > 0 } only
            ? only.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            : project is { Length: > 0 } ? ListPages(project) : ["Desktop.view"];
        var prefixes = project is { Length: > 0 } ? HmiPreviewGuard.ReadAdsRuntimeNames(project) : ["PLC1"];
        var recordPath = Environment.GetEnvironmentVariable(RecordVariable);
        output.WriteLine($"{pages.Count} pages, data symbol prefixes [{string.Join(", ", prefixes)}]");

        var classification = new SortedDictionary<string, SymbolStats>(StringComparer.Ordinal);
        var recording = new StringBuilder();
        await using var browser = new HmiPreviewBrowser();
        foreach (var pagePath in pages)
        {
            var url = endpoint + "/engineering.html?TargetPartial=" + Uri.EscapeDataString(pagePath).Replace("%2F", "/");
            await using var lease = await browser.AcquirePageAsync(url, new PreviewViewport(1366, 768));
            await HmiPreviewGuard.InstallAsync(lease.Page, new HmiPreviewGuardOptions { DataSymbolPrefixes = prefixes, RecordFrames = true });
            await lease.Page.NavigateAsync(url, TimeSpan.FromSeconds(30));
            var wait = await lease.Page.WaitForAsync(ReadyExpression, TimeSpan.FromMilliseconds(1000), TimeSpan.FromSeconds(20));
            // Triggers and subscriptions keep running after the controls settle; give them a moment.
            await Task.Delay(2000);

            var report = await HmiPreviewGuard.ReadReportAsync(lease.Page);
            var attempted = await HmiPreviewGuard.ReadFramesAsync(lease.Page);
            var wire = lease.Page.WebSocketFrames;
            var sentOnWire = wire.Where(f => f.Sent).ToArray();

            foreach (var (passed, data) in attempted)
            {
                Classify(data, passed, classification);
                if (recordPath is { Length: > 0 })
                    recording.AppendLine(JsonSerializer.Serialize(new { page = pagePath, dir = "sent", passed, data }));
            }
            if (recordPath is { Length: > 0 })
            {
                foreach (var f in wire.Where(f => !f.Sent))
                    recording.AppendLine(JsonSerializer.Serialize(new { page = pagePath, dir = "received", passed = true, data = f.Payload.Length > 1500 ? f.Payload[..1500] : f.Payload }));
            }

            var kinds = string.Join(", ", report.Blocked.GroupBy(b => b.Kind).Select(g => $"{g.Key} {g.Count()}"));
            output.WriteLine($"{pagePath}: settled {wait.Satisfied} ({wait.LastValue}), attempted {attempted.Count}, passed {report.AllowedFrames},"
                + $" blocked {report.BlockedRequests} [{kinds}], on wire {sentOnWire.Length}, redirects {report.Redirects.Count}, errors {lease.Page.PageErrors.Count}");
            foreach (var b in report.Blocked.Take(20))
                output.WriteLine($"    blocked {b.Channel}/{b.Kind}: {b.Symbol} {b.Value} {b.Detail}");

            // Nothing the guard dropped reached the server: on the wire, only query functions and the designer
            // registration carry a write value, and no data symbol does.
            var allowedWithValue = HmiPreviewGuard.DefaultAllowList.QueryFunctions.Append(HmiPreviewGuard.DefaultAllowList.EngineeringEvent?.Symbol ?? "").ToHashSet();
            Assert.All(sentOnWire, f => Assert.Empty(WriteValueSymbols(f.Payload).Where(s => !allowedWithValue.Contains(s))));
            Assert.True(sentOnWire.Length <= report.AllowedFrames, $"{pagePath}: {sentOnWire.Length} frames on the wire, but the guard passed {report.AllowedFrames}.");
            Assert.True(report.BlockWrites);
        }

        output.WriteLine("");
        output.WriteLine("symbol | class | passed | blocked | options");
        foreach (var (symbol, stats) in classification)
            output.WriteLine($"{symbol} | {stats.Class} | {stats.Passed} | {stats.Blocked} | {string.Join(" ", stats.Options)}");
        if (recordPath is { Length: > 0 })
            await File.WriteAllTextAsync(recordPath, recording.ToString());
    }

    /// <summary>
    /// A write through TcHmi's own API (what a trigger, a function or code-behind would do in the runtime look) is
    /// dropped, its callback gets the guard's error, and the request queue keeps going: a read sent after it is
    /// answered by the server. The symbol is not mapped, so even a leaked write would be refused by the server.
    /// </summary>
    [LiveFact]
    public async Task FrameworkWrite_IsDropped_AndTheRequestQueueKeepsGoing()
    {
        var endpoint = Environment.GetEnvironmentVariable(EndpointVariable)!.TrimEnd('/');
        Assert.False(new Uri(PreviewNetworkPolicy.GetPageOrigin(endpoint + "/")).Port == 3003, "The live guard test refuses port 3003.");
        var url = endpoint + "/engineering.html?TargetPartial=Desktop.view";

        await using var browser = new HmiPreviewBrowser();
        await using var lease = await browser.AcquirePageAsync(url, new PreviewViewport(1366, 768));
        await HmiPreviewGuard.InstallAsync(lease.Page, new HmiPreviewGuardOptions { DataSymbolPrefixes = ["PLC1"] });
        await lease.Page.NavigateAsync(url, TimeSpan.FromSeconds(30));
        Assert.True((await lease.Page.WaitForAsync(ReadyExpression, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(20))).Satisfied);

        var result = await lease.Page.EvaluateAsync("""
            new Promise(function (resolve) {
              TcHmi.Server.writeSymbol('PLC1.McpGuardProbe.notMapped', 4545, function (w) {
                var cmd = w.response && w.response.commands && w.response.commands[0];
                TcHmi.Server.readSymbol('GetCurrentUser', function (r) {
                  resolve({ writeError: w.error, writeMessage: cmd && cmd.error ? cmd.error.message : null, readError: r.error });
                });
              });
            })
            """, TimeSpan.FromSeconds(15));
        output.WriteLine(result.GetRawText());

        Assert.NotEqual(0, result.GetProperty("writeError").GetInt32());
        Assert.Equal("BLOCKED_BY_PREVIEW_GUARD", result.GetProperty("writeMessage").GetString());
        Assert.Equal(0, result.GetProperty("readError").GetInt32());
        Assert.DoesNotContain(lease.Page.WebSocketFrames, f => f.Sent && f.Payload.Contains("McpGuardProbe", StringComparison.Ordinal));
        var blocked = Assert.Single(await HmiPreviewGuard.ReadBlockedAsync(lease.Page));
        Assert.Equal(("write", "PLC1.McpGuardProbe.notMapped", "4545"), (blocked.Kind, blocked.Symbol, blocked.Value));
    }

    private sealed class SymbolStats
    {
        public string Class = "";
        public int Passed;
        public int Blocked;
        public SortedSet<string> Options { get; } = new(StringComparer.Ordinal);
    }

    private static IEnumerable<string> WriteValueSymbols(string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        if (!doc.RootElement.TryGetProperty("commands", out var commands) || commands.ValueKind != JsonValueKind.Array)
            return [];
        return commands.EnumerateArray()
            .Where(c => c.TryGetProperty("writeValue", out _))
            .Select(c => c.TryGetProperty("symbol", out var s) ? s.GetString() ?? "" : "")
            .ToArray();
    }

    private static void Classify(string data, bool passed, SortedDictionary<string, SymbolStats> table)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(data);
        }
        catch (JsonException)
        {
            return;
        }
        using (doc)
        {
            var root = doc.RootElement;
            var type = root.TryGetProperty("requestType", out var t) ? t.GetString() : null;
            if (!root.TryGetProperty("commands", out var commands) || commands.ValueKind != JsonValueKind.Array)
                return;
            foreach (var c in commands.EnumerateArray())
            {
                var symbol = c.TryGetProperty("symbol", out var s) ? s.GetString() ?? "" : "";
                // Group data symbols by their first two parts so the table stays readable.
                var key = symbol.StartsWith("PLC1.", StringComparison.Ordinal) ? string.Join('.', symbol.Split('.').Take(2)) + ".*" : symbol;
                var write = c.TryGetProperty("writeValue", out _);
                var cls = (type, write, key.EndsWith(".*", StringComparison.Ordinal)) switch
                {
                    ("Subscription", false, true) => "data subscription",
                    ("Subscription", false, false) => "function subscription",
                    (_, false, true) => "data read",
                    (_, false, false) => "function call (no writeValue)",
                    (_, true, true) => "data write",
                    (_, true, false) => "function call (writeValue)",
                };
                var k = key + " [" + type + "]";
                if (!table.TryGetValue(k, out var stats))
                    table[k] = stats = new SymbolStats { Class = cls };
                if (passed)
                    stats.Passed++;
                else
                    stats.Blocked++;
                if (c.TryGetProperty("commandOptions", out var options) && options.ValueKind == JsonValueKind.Array)
                {
                    foreach (var o in options.EnumerateArray())
                        stats.Options.Add(o.ToString());
                }
            }
        }
    }

    private static List<string> ListPages(string project)
        => Directory.EnumerateFiles(project, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".view", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".content", StringComparison.OrdinalIgnoreCase)
                || f.EndsWith(".usercontrol", StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(project, f).Replace('\\', '/'))
            .Where(p => !p.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) && !p.StartsWith("obj/", StringComparison.OrdinalIgnoreCase)
                && !p.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase) && !p.StartsWith(".", StringComparison.Ordinal))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
