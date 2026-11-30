using System.Text.RegularExpressions;
using TwinCatMcp.Hmi.Preview;

namespace TwinCatMcp.Hmi.Tests.PreviewGuard;

/// <summary>The guard script, its options and the shipped allow-list, without a browser.</summary>
public sealed class HmiPreviewGuardScriptTests
{
    // Names that would make a server function a writer. None of them may be on a read list.
    private static readonly Regex WriterName = new(
        "^(Set|Write|Add|Remove|Delete|Create|Update|Clear|Reset|Import|Upload|Rename|Change|Login|Logout|Restart|Shutdown|Publish|Acknowledge|Confirm)",
        RegexOptions.CultureInvariant);

    [Fact]
    public void Script_HasItsConfiguration_AndBlocksByDefault()
    {
        var script = HmiPreviewGuard.Script;

        Assert.DoesNotContain("__TCMCP_GUARD_CONFIG__", script, StringComparison.Ordinal);
        Assert.Contains("\"mode\":\"block\"", script, StringComparison.Ordinal);
        Assert.Contains("\"dataSymbolPrefixes\":[]", script, StringComparison.Ordinal);
        Assert.Contains("GetServerInformation", script, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildScript_CarriesPrefixesAndMonitorMode()
    {
        var script = HmiPreviewGuard.BuildScript(new HmiPreviewGuardOptions { BlockWrites = false, DataSymbolPrefixes = ["PLC1", "Plc_2"], MaxRecords = 7 });

        Assert.Contains("\"mode\":\"monitor\"", script, StringComparison.Ordinal);
        Assert.Contains("\"dataSymbolPrefixes\":[\"PLC1\",\"Plc_2\"]", script, StringComparison.Ordinal);
        Assert.Contains("\"maxRecords\":7", script, StringComparison.Ordinal);
        Assert.Contains("\"recordFrames\":false", script, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildScript_EscapesAllowListNames()
    {
        var allow = new HmiPreviewAllowList(["ReadWrite"], [], ["</script><script>alert(1)//"], ["a'b\"c\u2028"]);
        var script = HmiPreviewGuard.BuildScript(new HmiPreviewGuardOptions { AllowList = allow });

        Assert.DoesNotContain("</script>", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\u2028", script, StringComparison.Ordinal);
        Assert.Contains("\\u003C/script\\u003E", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("PLC1.MAIN")]
    [InlineData("PLC1::x")]
    [InlineData("1PLC")]
    [InlineData("PLC 1")]
    [InlineData("TcHmiSrv.Config")]
    public void InvalidPrefixes_AreRefused(string prefix)
        => Assert.Throws<ArgumentException>(() => HmiPreviewGuard.BuildScript(new HmiPreviewGuardOptions { DataSymbolPrefixes = [prefix] }));

    [Theory]
    [InlineData(0)]
    [InlineData(100_001)]
    public void MaxRecords_IsBounded(int max)
        => Assert.Throws<ArgumentOutOfRangeException>(() => HmiPreviewGuard.BuildScript(new HmiPreviewGuardOptions { MaxRecords = max }));

    [Fact]
    public void DefaultAllowList_HasOnlyReadsAndTheRecordedFramework()
    {
        var allow = HmiPreviewGuard.DefaultAllowList;

        Assert.Equal(["ReadWrite", "Subscription"], allow.RequestTypes);
        Assert.Contains("GetServerInformation", allow.ReadOnlyFunctions);
        Assert.Contains("__FrameworkHandshake", allow.QueryFunctions);
        Assert.DoesNotContain(allow.ReadOnlyFunctions.Concat(allow.QueryFunctions), name => WriterName.IsMatch(name));
        // Command options that change what a command does (Add, Delete, Replace ...) are never read options.
        Assert.DoesNotContain(allow.ReadCommandOptions, o => WriterName.IsMatch(o) || o is "Replace" or "Insert");
        // The designer channel only registers and asks for page content; it can never edit the page in the IDE.
        var engineering = Assert.IsType<HmiPreviewEngineeringEvent>(allow.EngineeringEvent);
        Assert.Equal(("CreateEvent", "TcHmiSrv", "ENGINEERING_FRAMEWORK_COMMAND"), (engineering.Symbol, engineering.Domain, engineering.Name));
        Assert.Contains("RegisterSyncView", engineering.Commands);
        Assert.All(engineering.Commands, c => Assert.Matches("^(RegisterSyncView|Request[A-Za-z]+|IsViewAvailable)$", c));
        Assert.DoesNotContain(engineering.Commands, c => c.Contains("Sync", StringComparison.Ordinal) && c != "RegisterSyncView");
    }

    [Fact]
    public void AllowListParse_RefusesMissingListsAndNonNames()
    {
        Assert.Throws<FormatException>(() => HmiPreviewAllowList.Parse("""{"requestTypes":[],"readCommandOptions":[],"readOnlyFunctions":[]}"""));
        Assert.Throws<FormatException>(() => HmiPreviewAllowList.Parse("""{"requestTypes":[1],"readCommandOptions":[],"readOnlyFunctions":[],"queryFunctions":[]}"""));
        Assert.Throws<FormatException>(() => HmiPreviewAllowList.Parse("""{"requestTypes":[""],"readCommandOptions":[],"readOnlyFunctions":[],"queryFunctions":[]}"""));
        Assert.Throws<FormatException>(() => HmiPreviewAllowList.Parse(
            """{"requestTypes":[],"readCommandOptions":[],"readOnlyFunctions":[],"queryFunctions":[],"engineeringEvent":{"symbol":"CreateEvent","commands":[]}}"""));

        var parsed = HmiPreviewAllowList.Parse("""
            // comments and notes are allowed
            { "note": "x", "requestTypes": ["ReadWrite"], "readCommandOptions": [], "readOnlyFunctions": ["A"], "queryFunctions": [], }
            """);
        Assert.Equal(["A"], parsed.ReadOnlyFunctions);
        Assert.Null(parsed.EngineeringEvent);
    }

    [Fact]
    public void ReadAdsRuntimeNames_ReadsKeyNamesOnly()
    {
        var dir = Directory.CreateTempSubdirectory("tcmcp-guard-").FullName;
        try
        {
            Assert.Empty(HmiPreviewGuard.ReadAdsRuntimeNames(dir));
            Directory.CreateDirectory(Path.Combine(dir, "Server", "ADS"));
            File.WriteAllText(Path.Combine(dir, "Server", "ADS", "ADS.Config.default.json"), """
                {
                  "RUNTIMES": {
                    "PLC1": { "NETID": "5.1.2.3.1.1", "PORT": 851, "READ_ONLY": true },
                    "Second_Plc": { "NETID": "5.1.2.3.1.1", "PORT": 852 },
                    "bad.name": { }
                  },
                  "TIMEOUT": "PT5S"
                }
                """);

            var names = HmiPreviewGuard.ReadAdsRuntimeNames(dir);

            Assert.Equal(["PLC1", "Second_Plc"], names);
            File.WriteAllText(Path.Combine(dir, "Server", "ADS", "ADS.Config.default.json"), "{ not json");
            Assert.Empty(HmiPreviewGuard.ReadAdsRuntimeNames(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ParseReport_ReadsTheRecord()
    {
        var report = HmiPreviewGuard.ParseReport("""
            {"mode":"block",
             "blocked":[{"channel":"websocket","kind":"write","symbol":"PLC1.MAIN.x","requestType":"ReadWrite","requestId":4,"value":"7","detail":null,"time":1795786218319,"passed":false},
                        {"channel":"http","kind":"httpMethod","symbol":null,"requestType":null,"requestId":null,"value":null,"detail":"POST /x","time":1795786218320,"passed":false}],
             "redirects":[{"from":"ws://127.0.0.1:3004","to":"ws://127.0.0.1:3005","time":1795786218000}],
             "counters":{"allowed":12,"blocked":2,"dropped":0}}
            """);

        Assert.True(report.BlockWrites);
        Assert.Equal((12, 2, 0), (report.AllowedFrames, report.BlockedRequests, report.DroppedRecords));
        Assert.Equal(new HmiBlockedWrite("websocket", "write", "PLC1.MAIN.x", "ReadWrite", "4", "7", null, false,
            DateTimeOffset.FromUnixTimeMilliseconds(1795786218319)), report.Blocked[0]);
        Assert.Equal("POST /x", report.Blocked[1].Detail);
        Assert.Equal(("ws://127.0.0.1:3004", "ws://127.0.0.1:3005"), (report.Redirects[0].From, report.Redirects[0].To));
    }
}
