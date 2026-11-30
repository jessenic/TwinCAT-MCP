namespace TwinCatMcp.Hmi.Tests.Symbols;

internal static class SymbolFixtures
{
    public static string Directory => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Symbols");
    public static string FakeHmiProject => Path.Combine(Directory, "FakeHmi");
    public static string Tmc => Path.Combine(Directory, "Test.tmc");
}

/// <summary>Opt-in: TWINCAT_MCP_HMI_ENDPOINT=http://127.0.0.1:3003 points at a running engineering server (read-only use).</summary>
public sealed class HmiLiveServerFactAttribute : FactAttribute
{
    public const string Variable = "TWINCAT_MCP_HMI_ENDPOINT";

    public HmiLiveServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
            Skip = $"Set {Variable}=http://127.0.0.1:<port> to read symbols from a running TwinCAT HMI engineering server (read-only).";
    }
}

/// <summary>
/// Opt-in: TWINCAT_MCP_HMI_PROJECT=&lt;HMI project folder&gt; and TWINCAT_MCP_HMI_TMC=&lt;PLC .tmc&gt; (optionally
/// TWINCAT_MCP_HMI_TMC_ROOT, default PLC1) run the symbol readers against a real project, read-only.
/// </summary>
public sealed class HmiSymbolCorpusFactAttribute : FactAttribute
{
    public HmiSymbolCorpusFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TWINCAT_MCP_HMI_PROJECT"))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TWINCAT_MCP_HMI_TMC")))
            Skip = "Set TWINCAT_MCP_HMI_PROJECT=<HMI project folder> and TWINCAT_MCP_HMI_TMC=<PLC .tmc> to check a real project's symbols (read-only).";
    }
}
