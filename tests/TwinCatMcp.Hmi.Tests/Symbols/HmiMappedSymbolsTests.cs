using System.Reflection;
using TwinCatMcp.Hmi.Symbols;

namespace TwinCatMcp.Hmi.Tests.Symbols;

public class HmiMappedSymbolsTests
{
    [Fact]
    public void Reads_the_top_level_SYMBOLS_object()
    {
        var symbols = HmiMappedSymbols.Read(SymbolFixtures.FakeHmiProject);

        Assert.Equal(
            ["ADS.ListSymbols", "ListSymbols", "PLC1.MAIN.bStart", "PLC1.Recipe1.Value", "PLC1.GVL.stOuter", "PLC1.Stale", "PLC1.GVL.stOuter.aTable.0", "PLC1.MAIN.fbMotor.eMode"],
            symbols.Select(s => s.Name));

        var start = symbols.Single(s => s.Name == "PLC1.MAIN.bStart");
        Assert.Equal("ADS", start.Domain);
        Assert.Equal("PLC1::MAIN::bStart", start.Mapping);
        Assert.Equal("PLC1", start.Runtime);
        Assert.Equal("MAIN.bStart", start.PlcPath);
        Assert.Equal("tchmi:general#/definitions/BOOL", start.SchemaRef);
        Assert.Equal("BOOL", start.SchemaTypeName);
        Assert.Equal(3, start.Access);
        Assert.False(start.Hidden);
        Assert.Null(start.Comment);
    }

    [Fact]
    public void Reads_ref_and_comment_from_allOf_and_converts_the_mapping_to_a_PLC_path()
    {
        var recipe = HmiMappedSymbols.Read(SymbolFixtures.FakeHmiProject).Single(s => s.Name == "PLC1.Recipe1.Value");

        Assert.Equal("GVL.aRecipes[1].stInner.rValue", recipe.PlcPath);
        Assert.Equal("tchmi:general#/definitions/REAL", recipe.SchemaRef);
        Assert.Equal("Recipe 1 value\n from the PLC", recipe.Comment);
        Assert.Equal(1, recipe.Access);
    }

    [Fact]
    public void Server_functions_have_no_PLC_path_and_are_hidden()
    {
        var symbols = HmiMappedSymbols.Read(SymbolFixtures.FakeHmiProject);

        var listSymbols = symbols.Single(s => s.Name == "ListSymbols");
        Assert.True(listSymbols.Hidden);
        Assert.Null(listSymbols.Runtime);
        Assert.Null(listSymbols.PlcPath);
        // An ADS function's MAPPING has no runtime prefix either.
        Assert.Null(symbols.Single(s => s.Name == "ADS.ListSymbols").PlcPath);
        Assert.Equal("ST_Outer", symbols.Single(s => s.Name == "PLC1.GVL.stOuter").SchemaTypeName);
    }

    [Fact]
    public void Never_surfaces_anything_outside_the_symbol_fields()
    {
        var symbols = HmiMappedSymbols.Read(SymbolFixtures.FakeHmiProject);

        // The fixture marks every value the reader must not return (keys, certificates, password hashes, salts,
        // CUSTOMERDATA, OPTIONS, schema descriptions, a nested SYMBOLS object) with FAKE-SECRET.
        var strings = symbols.SelectMany(StringValues).ToList();
        Assert.NotEmpty(strings);
        Assert.DoesNotContain(strings, s => s.Contains("FAKE-SECRET", StringComparison.Ordinal));
        Assert.DoesNotContain(strings, s => s.Contains("PRIVATE KEY", StringComparison.Ordinal));
        Assert.All(symbols, s => Assert.DoesNotContain("FAKE-SECRET", s.ToString(), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("tchmi:general#/definitions/BOOL", "BOOL")]
    [InlineData("tchmi:server#/definitions/ADS-PLC1.ST_Recipe", "ST_Recipe")]     // 14.x
    [InlineData("tchmi:server#/definitions/PLC1.ST_Recipe", "ST_Recipe")]         // 1.12: no "ADS-" prefix
    [InlineData("tchmi:general#/definitions/STRING%2880%29", "STRING(80)")]       // the ref is URI-escaped
    [InlineData("tchmi:server#/definitions/ADS-PLC1.ARRAY_0..9_OF-ST_Item", "ARRAY_0..9_OF-ST_Item")]
    [InlineData("tchmi:server#/definitions/Other.ST_Recipe", "Other.ST_Recipe")]  // not this runtime's prefix
    public void SchemaTypeName_drops_the_runtime_prefix_and_unescapes(string schemaRef, string expected)
    {
        var symbol = new HmiMappedSymbol("PLC1.x", "ADS", "PLC1::GVL::x", schemaRef, null, false, 3);
        Assert.Equal(expected, symbol.SchemaTypeName);
    }

    [Fact]
    public void Reads_a_config_with_a_BOM_and_CRLF_from_a_path_with_spaces_and_non_ASCII()
    {
        var project = Path.Combine(Path.GetTempPath(), $"hmi symbols Motor Übersicht {Guid.NewGuid():N}");
        var config = Path.Combine(project, "Server", "TcHmiSrv", "TcHmiSrv.Config.default.json");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        var json = File.ReadAllText(Path.Combine(SymbolFixtures.FakeHmiProject, "Server", "TcHmiSrv", "TcHmiSrv.Config.default.json"))
            .ReplaceLineEndings("\r\n");
        File.WriteAllText(config, json, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        try
        {
            Assert.Equal(HmiMappedSymbols.Read(SymbolFixtures.FakeHmiProject).Select(s => s.Name), HmiMappedSymbols.Read(project).Select(s => s.Name));
        }
        finally
        {
            Directory.Delete(project, recursive: true);
        }
    }

    [Fact]
    public void A_project_without_a_server_config_has_no_mapped_symbols()
    {
        Assert.Empty(HmiMappedSymbols.Read(SymbolFixtures.Directory));
    }

    [Fact]
    public void Rejects_a_file_that_is_not_an_object()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hmi-symbols-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, "[1,2,3]");
        try
        {
            Assert.Throws<InvalidDataException>(() => HmiMappedSymbols.ReadFile(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static IEnumerable<string> StringValues(HmiMappedSymbol symbol)
        => typeof(HmiMappedSymbol).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(string))
            .Select(p => (string?)p.GetValue(symbol))
            .OfType<string>();
}
