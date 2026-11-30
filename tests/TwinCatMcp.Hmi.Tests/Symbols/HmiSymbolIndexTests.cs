using System.Diagnostics;
using TwinCatMcp.Hmi.Symbols;
using Xunit.Abstractions;

namespace TwinCatMcp.Hmi.Tests.Symbols;

public class HmiSymbolIndexTests(ITestOutputHelper output)
{
    private static HmiSymbolIndex Build(IEnumerable<HmiMappedSymbol>? live = null, bool includeHidden = false)
        => HmiSymbolIndex.Build(
            HmiMappedSymbols.Read(SymbolFixtures.FakeHmiProject),
            live,
            [HmiTmcSymbols.Load(SymbolFixtures.Tmc, "PLC1")],
            includeHidden);

    [Fact]
    public void Merges_a_mapped_symbol_with_its_TMC_variable()
    {
        var start = Build().Get("PLC1.MAIN.bStart")!;

        Assert.Equal(HmiSymbolSources.Mapped | HmiSymbolSources.Tmc, start.Sources);
        Assert.True(start.Mapped);
        Assert.Equal("MAIN.bStart", start.PlcPath);
        Assert.Equal("BOOL", start.Type);
        Assert.Equal("Start button\n from the panel", start.Comment);
        Assert.Equal("ADS", start.Domain);
        Assert.Equal("PLC1", start.Runtime);
    }

    [Fact]
    public void Matches_TMC_by_mapping_address_not_by_name()
    {
        var index = Build();

        // Mapped under a name unrelated to its PLC path, inside an array element: resolved through the TMC types.
        var recipe = index.Get("PLC1.Recipe1.Value")!;
        Assert.Equal("GVL.aRecipes[1].stInner.rValue", recipe.PlcPath);
        Assert.Equal("REAL", recipe.Type);
        Assert.Equal("Recipe 1 value\n from the PLC", recipe.Comment); // the server's comment wins over the TMC's
        Assert.True(recipe.Sources.HasFlag(HmiSymbolSources.Tmc));

        // A mapping whose PLC variable is gone keeps the server's view of it and is not marked Tmc.
        var stale = index.Get("PLC1.Stale")!;
        Assert.Equal(HmiSymbolSources.Mapped, stale.Sources);
        Assert.Equal("INT", stale.Type);

        // The name is taken by a mapping to another address: the mapped entry wins and the TMC variable is not added twice.
        var taken = index.Get("PLC1.MAIN.fbMotor.eMode")!;
        Assert.True(taken.Mapped);
        Assert.Equal("MAIN.bStart", taken.PlcPath);
        Assert.Single(index.Entries, e => e.Name == "PLC1.MAIN.fbMotor.eMode");
    }

    [Fact]
    public void Converts_zero_based_mapping_indices_to_the_PLC_path()
    {
        // MAPPING "aTable[0]" on ARRAY [1..2] is the PLC's aTable[1] (the ADS extension counts from 0).
        var element = Build().Get("PLC1.GVL.stOuter.aTable.0")!;

        Assert.True(element.Sources.HasFlag(HmiSymbolSources.Tmc));
        Assert.Equal("GVL.stOuter.aTable[1]", element.PlcPath);
        Assert.Equal("ST_Inner", element.Type);
    }

    [Fact]
    public void Lists_unmapped_TMC_variables_as_not_mapped()
    {
        var index = Build();

        var motor = index.Get("PLC1.MAIN.fbMotor.stOuter.stInner.rValue")!;
        Assert.Equal(HmiSymbolSources.Tmc, motor.Sources);
        Assert.False(motor.Mapped);
        Assert.Null(motor.Domain);
        Assert.Equal("REAL", motor.Type);

        // A variable that is mapped is listed once, under its mapped name.
        Assert.Single(index.Entries, e => e.PlcPath == "MAIN.bStart" && e.Name == "PLC1.MAIN.bStart");
        Assert.Single(index.Entries, e => e.PlcPath == "GVL.stOuter");
        Assert.Equal("ST_Outer", index.Get("PLC1.GVL.stOuter")!.Type);
    }

    [Fact]
    public void Leaves_out_hidden_server_symbols_unless_asked()
    {
        Assert.Null(Build().Get("ListSymbols"));
        Assert.Null(Build().Get("ADS.ListSymbols"));

        var withHidden = Build(includeHidden: true).Get("ListSymbols")!;
        Assert.Equal("TcHmiSrv", withHidden.Domain);
        Assert.Null(withHidden.PlcPath);
    }

    [Fact]
    public void Adds_the_live_flag_to_known_names_and_adds_live_only_symbols()
    {
        HmiMappedSymbol[] live =
        [
            new("PLC1.MAIN.bStart", "ADS", "PLC1::MAIN::bStart", "tchmi:general#/definitions/BOOL", null, false, 3),
            new("PLC1.JustMapped", "ADS", "PLC1::GVL::stOuter::nCount", "tchmi:general#/definitions/UINT", null, false, 3),
        ];
        var index = Build(live);

        Assert.Equal(HmiSymbolSources.Mapped | HmiSymbolSources.Live | HmiSymbolSources.Tmc, index.Get("PLC1.MAIN.bStart")!.Sources);
        var justMapped = index.Get("PLC1.JustMapped")!;
        Assert.Equal(HmiSymbolSources.Live | HmiSymbolSources.Tmc, justMapped.Sources);
        Assert.Equal("T_Count", justMapped.Type);
        Assert.DoesNotContain(index.Entries, e => e.PlcPath == "GVL.stOuter.nCount" && !e.Mapped);
    }

    [Fact]
    public void Get_is_case_insensitive()
    {
        Assert.Equal("PLC1.MAIN.bStart", Build().Get("plc1.main.BSTART")!.Name);
        Assert.Null(Build().Get("PLC1.Nothing"));
    }

    [Fact]
    public void Search_by_substring_is_case_insensitive_and_puts_mapped_first()
    {
        var index = Build();

        var results = index.Search("bstart");
        Assert.Equal("PLC1.MAIN.bStart", results[0].Name);

        var recipes = index.Search("arecipes");
        // Matches the PLC path of a mapped array element as well as the unmapped array.
        Assert.Equal(["PLC1.Recipe1.Value", "PLC1.GVL.aRecipes"], recipes.Select(e => e.Name));
    }

    [Fact]
    public void Search_supports_wildcards_alternatives_and_a_limit()
    {
        var index = Build();

        // The mapped element matches through its PLC path (GVL.aRecipes[1].stInner.rValue).
        Assert.Equal(["PLC1.Recipe1.Value", "PLC1.GVL.stOuter.stInner.rValue", "PLC1.MAIN.fbMotor.stOuter.stInner.rValue"],
            index.Search("*.stinner.rvalue").Select(e => e.Name));
        Assert.Equal(["PLC1.MAIN.bStart"], index.Search("plc1.main.?start").Select(e => e.Name));
        Assert.Equal(2, index.Search("PLC1.MAIN.bStart|tonDelay.Q").Count);
        Assert.Equal(3, index.Search("PLC1", limit: 3).Count);
        Assert.Equal(index.Entries.Count, index.Search("", limit: 1000).Count);
        Assert.Empty(index.Search("no-such-symbol"));
    }

    [HmiSymbolCorpusFact]
    public void Resolves_a_real_projects_mapped_symbols_against_its_TMC()
    {
        var project = Environment.GetEnvironmentVariable("TWINCAT_MCP_HMI_PROJECT")!;
        var tmcPath = Environment.GetEnvironmentVariable("TWINCAT_MCP_HMI_TMC")!;
        var root = Environment.GetEnvironmentVariable("TWINCAT_MCP_HMI_TMC_ROOT") is { Length: > 0 } r ? r : "PLC1";

        var watch = Stopwatch.StartNew();
        var mapped = HmiMappedSymbols.Read(project);
        var mappedTime = watch.Elapsed;
        var tmc = HmiTmcSymbols.Load(tmcPath, root);
        var index = HmiSymbolIndex.Build(mapped, tmcFiles: [tmc]);

        var plc = mapped.Where(s => string.Equals(s.Runtime, root, StringComparison.OrdinalIgnoreCase)).ToList();
        var unresolved = plc.Where(s => tmc.ResolveMapping(s.PlcPath!) is null).ToList();
        output.WriteLine($"Mapped: {mapped.Count} symbols ({plc.Count} on {root}) read in {mappedTime.TotalMilliseconds:0} ms");
        output.WriteLine($"TMC: {tmc.DataTypeCount} data types, {tmc.TopLevelCount} top-level symbols, {tmc.Symbols.Count} listed to depth 3, loaded in {tmc.LoadTime.TotalMilliseconds:0} ms");
        output.WriteLine($"Resolved: {plc.Count - unresolved.Count} of {plc.Count} mapped {root} symbols resolve to a TMC symbol");
        foreach (var symbol in unresolved.Take(20)) output.WriteLine($"  unresolved: {symbol.Name} -> {symbol.Mapping}");
        output.WriteLine($"Index: {index.Entries.Count} entries, {index.Entries.Count(e => e.Mapped)} mapped, {index.Entries.Count(e => e.Sources.HasFlag(HmiSymbolSources.Tmc))} with TMC data");

        Assert.NotEmpty(plc);
        Assert.NotEmpty(tmc.Symbols);
        Assert.True(plc.Count - unresolved.Count > 0);
    }
}
