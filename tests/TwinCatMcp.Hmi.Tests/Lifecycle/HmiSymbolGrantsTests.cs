using System.Text;
using TwinCatMcp.Hmi.Lifecycle;

namespace TwinCatMcp.Hmi.Tests.Lifecycle;

public sealed class HmiSymbolGrantsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hmi-grants-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private const string Config = """
        {
          // a comment
          "PASSWORD_HASH": { "USERGROUPS": { "Hidden": { "SYMBOLS": { "PLC1.MAIN.bStart": 3 } } } },
          "USERGROUPS": {
            "__SystemUsers": {
              "ENABLED": true,
              "SYMBOLS": { "PLC1.MAIN.nCount": 3, "plc1.main.bstart": 1, "ListSymbols": 1 },
              "FILES": { "PLC1.MAIN.bStart": 1 }
            },
            "Operators": { "SYMBOLS": { "PLC1.MAIN.bStart": 1 } },
            "Viewers": { "SYMBOLS": [ "PLC1.MAIN.bStart" ] },
            "Broken": 5
          },
          "SYMBOLS": { "PLC1.MAIN.bStart": 1 }
        }
        """;

    [Fact]
    public void Scan_lists_the_groups_whose_symbol_access_names_the_symbol()
    {
        var bytes = Encoding.UTF8.GetBytes(Config);
        Assert.Equal(["__SystemUsers", "Operators"], HmiSymbolGrants.Scan(bytes, "PLC1.MAIN.bStart"));
        Assert.Equal(["__SystemUsers"], HmiSymbolGrants.Scan(bytes, "PLC1.MAIN.nCount"));
        Assert.Empty(HmiSymbolGrants.Scan(bytes, "PLC1.MAIN.bStop"));
    }

    [Fact]
    public void GroupsGranting_reads_the_server_config_and_tolerates_a_missing_or_broken_file()
    {
        Assert.Empty(HmiSymbolGrants.GroupsGranting(_root, "PLC1.MAIN.bStart"));
        var path = Path.Combine(_root, "Server", "TcHmiSrv", "TcHmiSrv.Config.default.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(Config)]);
        Assert.Equal(["__SystemUsers", "Operators"], HmiSymbolGrants.GroupsGranting(_root, "PLC1.MAIN.bStart"));
        File.WriteAllText(path, "{ \"USERGROUPS\": { \"__SystemUsers\": { \"SYMBOLS\": { ");
        Assert.Empty(HmiSymbolGrants.GroupsGranting(_root, "PLC1.MAIN.bStart"));
    }
}
