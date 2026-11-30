using System.Text.Json;
using TwinCatMcp.Hmi.Analysis;
using TwinCatMcp.Hmi.Project;
using TwinCatMcp.Hmi.Symbols;
using TwinCatMcp.Hmi.Tests.Project;
using Xunit.Abstractions;

namespace TwinCatMcp.Hmi.Tests.Symbols;

/// <summary>
/// Members of mapped structs bind through the parent ("PLC1.X::Member"), and the mapped symbols of projects with the
/// older Server/Extensions/... layout are read (review findings 28 and 30).
/// </summary>
public class HmiSymbolReviewFixTests(ITestOutputHelper output)
{
    private static string LegacyHmiProject => Path.Combine(SymbolFixtures.Directory, "LegacyHmi");

    private static HmiSymbolIndex Build(IEnumerable<HmiMappedSymbol>? mapped = null)
        => HmiSymbolIndex.Build(mapped ?? HmiMappedSymbols.Read(SymbolFixtures.FakeHmiProject), tmcFiles: [HmiTmcSymbols.Load(SymbolFixtures.Tmc, "PLC1")]);

    [Fact]
    public void A_member_of_a_mapped_struct_binds_through_the_parent_with_subsymbol_syntax()
    {
        var index = Build();

        // GVL.stOuter is mapped as "PLC1.GVL.stOuter"; its members need no mapping of their own.
        var count = index.Get("PLC1.GVL.stOuter.nCount")!;
        Assert.False(count.Mapped); // not mapped itself
        Assert.True(count.ViaMappedParent);
        Assert.True(count.Bindable);
        Assert.Equal("PLC1.GVL.stOuter::nCount", count.Binding);
        Assert.Equal("T_Count", count.Type);

        // Each further member level is another "::" (as in %s%PLC1.GVL_IO.stLine::stMotor::bRun%/s%).
        Assert.Equal("PLC1.GVL.stOuter::stInner::rValue", index.Get("PLC1.GVL.stOuter.stInner.rValue")!.Binding);
    }

    [Fact]
    public void The_parent_is_found_by_address_so_a_renamed_mapping_gives_its_own_name()
    {
        HmiMappedSymbol[] mapped = [new("PLC1.Pid", "ADS", "PLC1::MAIN::fbMotor::stOuter", "tchmi:server#/definitions/ADS-PLC1.ST_Outer", null, false, 3)];
        var index = Build(mapped);

        var valid = index.Get("PLC1.MAIN.fbMotor.stOuter.stInner.bValid")!;
        Assert.True(valid.ViaMappedParent);
        Assert.Equal("PLC1.Pid::stInner::bValid", valid.Binding);

        // A sibling outside the mapped struct still needs a mapping.
        var delay = index.Get("PLC1.MAIN.fbMotor.tonDelay.Q")!;
        Assert.False(delay.Mapped);
        Assert.False(delay.ViaMappedParent);
        Assert.Null(delay.Binding);
    }

    [Fact]
    public void Mapped_symbols_bind_by_name_and_the_subsymbol_spelling_finds_the_member()
    {
        var index = Build();

        Assert.Equal("PLC1.MAIN.bStart", index.Get("PLC1.MAIN.bStart")!.Binding);
        Assert.Equal("PLC1.GVL.stOuter.nCount", index.Get("plc1.gvl.stouter::NCOUNT")!.Name);
        // A member explicitly mapped itself stays a mapped entry, not a subsymbol.
        var element = index.Get("PLC1.GVL.stOuter.aTable.0")!;
        Assert.True(element.Mapped);
        Assert.False(element.ViaMappedParent);
    }

    [Fact]
    public void A_member_mapped_itself_below_a_mapped_parent_is_found_by_the_subsymbol_spelling_too()
    {
        // A project may map both "PLC1.GVL.stOuter" and "...stOuter.nCount" and bind
        // %s%PLC1.GVL.stOuter::nCount%/s%; that spelling must not look unknown.
        HmiMappedSymbol[] mapped =
        [
            new("PLC1.GVL.stOuter", "ADS", "PLC1::GVL::stOuter", "tchmi:server#/definitions/ADS-PLC1.ST_Outer", null, false, 3),
            new("PLC1.GVL.stOuter.nCount", "ADS", "PLC1::GVL::stOuter::nCount", "tchmi:general#/definitions/INT", null, false, 3),
        ];
        var index = Build(mapped);

        var count = index.Get("PLC1.GVL.stOuter::nCount")!;
        Assert.Equal("PLC1.GVL.stOuter.nCount", count.Name);
        Assert.True(count.Mapped);
        Assert.False(count.ViaMappedParent);
        Assert.Equal("PLC1.GVL.stOuter.nCount", count.Binding); // the name the server lists
        Assert.Same(count, index.Get("PLC1.GVL.stOuter.nCount"));
        // A mapped symbol with no mapped parent gets no alias.
        Assert.Null(index.Get("PLC1.GVL::stOuter"));
    }

    [Fact]
    public void Search_matches_the_binding_and_puts_bindable_members_before_unmapped_ones()
    {
        var index = Build();

        Assert.Equal(["PLC1.GVL.stOuter.stInner.rValue"], index.Search("*::stInner::rValue").Select(e => e.Name));
        var bValid = index.Search("stInner.bValid").ToList();
        Assert.Equal(["PLC1.GVL.stOuter.stInner.bValid", "PLC1.MAIN.fbMotor.stOuter.stInner.bValid"], bValid.Select(e => e.Name));
        Assert.True(bValid[0].ViaMappedParent);
        Assert.False(bValid[1].Bindable);
    }

    [Fact]
    public void Issues_passed_to_Build_are_kept()
    {
        var issue = new HmiProjectIssue("MISSING_SERVER_CONFIG", HmiIssueSeverity.Warning, HmiMappedSymbols.ConfigUrl, "none");
        Assert.Equal([issue], HmiSymbolIndex.Build(issues: [issue]).Issues);
        Assert.Empty(Build().Issues);
    }

    [Fact]
    public void Reads_mapped_symbols_from_the_older_Server_Extensions_layout()
    {
        var symbols = HmiMappedSymbols.Read(LegacyHmiProject);

        var speed = Assert.Single(symbols, s => s.Name == "PLC.MAIN.rSpeed");
        Assert.Equal("PLC", speed.Runtime);
        Assert.Equal("MAIN.rSpeed", speed.PlcPath);

        var result = HmiMappedSymbols.ReadWithIssues(LegacyHmiProject);
        Assert.Equal(HmiMappedSymbols.LegacyConfigUrl, result.ConfigUrl);
        Assert.Empty(result.Issues);
        Assert.Equal(symbols.Select(s => s.Name), result.Symbols.Select(s => s.Name));
        Assert.DoesNotContain("FAKE-SECRET", JsonSerializer.Serialize(result), StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_or_broken_server_config_is_an_issue_not_a_silent_empty_list()
    {
        var root = Path.Combine(Path.GetTempPath(), "hmi-symbol-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var missing = HmiMappedSymbols.ReadWithIssues(root);
            Assert.Empty(missing.Symbols);
            Assert.Null(missing.ConfigUrl);
            Assert.Equal("MISSING_SERVER_CONFIG", Assert.Single(missing.Issues).Code);

            var config = Path.Combine(root, "Server", "TcHmiSrv", "TcHmiSrv.Config.default.json");
            Directory.CreateDirectory(Path.GetDirectoryName(config)!);
            File.WriteAllText(config, "{ \"KEY\": \"FAKE-SECRET-broken-tail ");
            var broken = HmiMappedSymbols.ReadWithIssues(root);
            Assert.Empty(broken.Symbols);
            Assert.Equal(HmiMappedSymbols.ConfigUrl, broken.ConfigUrl);
            Assert.Equal("INVALID_SERVER_CONFIG", Assert.Single(broken.Issues).Code);
            Assert.DoesNotContain("FAKE-SECRET", JsonSerializer.Serialize(broken), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// A mapped struct (e.g. "PLC1.GVL_IO.stPid"): its unmapped members must bind as "stPid::rKp" through the
    /// mapped parent, not need a mapping of their own.
    /// </summary>
    [HmiCorpusFact]
    public void RealProjectStructMembersBindThroughTheMappedParent()
    {
        var workspace = HmiWorkspace.Load(HmiCorpus.Hmiproj(HmiCorpus.Project14));
        var members = workspace.Symbols.Entries.Where(e => e.ViaMappedParent).ToList();
        foreach (var e in members.Take(20))
            output.WriteLine($"{e.Name} mapped={e.Mapped} via={e.ViaMappedParent} binding={e.Binding}");

        Assert.NotEmpty(members);
        Assert.All(members, e =>
        {
            Assert.True(e.Bindable);
            Assert.Contains("::", e.Binding!, StringComparison.Ordinal);
            var parent = e.Binding![..e.Binding!.IndexOf("::", StringComparison.Ordinal)];
            Assert.Contains(workspace.Symbols.Entries, p => p.Name == parent && p.Mapped);
        });
    }

    /// <summary>Older-layout projects: the mapped symbols and ADS runtimes are found (both were empty before).</summary>
    [HmiCorpusFact(HmiCorpus.LegacyVariable)]
    public void RealOlderLayoutProjectsHaveMappedSymbolsAndRuntimes()
    {
        foreach (var project in HmiCorpus.Folders(HmiCorpus.LegacyVariable))
        {
            var symbols = HmiMappedSymbols.ReadWithIssues(project);
            var config = HmiServerConfigReader.Read(project);
            output.WriteLine($"{project}: {symbols.Symbols.Count} symbols from {symbols.ConfigUrl}, runtimes {string.Join(", ", config.AdsRuntimes.Select(r => r.Name))}, issues {config.Issues.Count}");

            Assert.Equal(HmiMappedSymbols.LegacyConfigUrl, symbols.ConfigUrl);
            Assert.NotEmpty(symbols.Symbols);
            Assert.NotEmpty(config.AdsRuntimes);
            Assert.Empty(config.Issues);
        }
    }
}
