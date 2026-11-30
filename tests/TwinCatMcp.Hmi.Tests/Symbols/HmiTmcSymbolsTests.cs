using TwinCatMcp.Hmi.Symbols;

namespace TwinCatMcp.Hmi.Tests.Symbols;

public class HmiTmcSymbolsTests
{
    private static HmiTmcSymbols Load(int maxDepth = 3) => HmiTmcSymbols.Load(SymbolFixtures.Tmc, "PLC1", maxDepth);

    [Fact]
    public void Names_symbols_with_the_root_namespace_and_keeps_type_and_comment()
    {
        var tmc = Load();

        var start = tmc.Find("PLC1.MAIN.bStart")!;
        Assert.Equal("PLC1.MAIN.bStart", start.Name);
        Assert.Equal("MAIN.bStart", start.PlcPath);
        Assert.Equal("BOOL", start.Type);
        Assert.Equal("Start button\n from the panel", start.Comment);
        Assert.Equal(0, start.Depth);
        Assert.False(start.HasMembers);
        Assert.Equal(6, tmc.TopLevelCount);
        Assert.Equal(8, tmc.DataTypeCount);
    }

    [Fact]
    public void Expands_struct_and_nested_struct_members()
    {
        var tmc = Load();
        var names = tmc.Symbols.Select(s => s.PlcPath).ToList();

        Assert.Contains("GVL.stOuter", names);
        Assert.Contains("GVL.stOuter.stInner", names);
        Assert.Contains("GVL.stOuter.stInner.rValue", names);
        Assert.Contains("GVL.stOuter.nCount", names);

        var inner = tmc.Find("GVL.stOuter.stInner")!;
        Assert.Equal("ST_Inner", inner.Type);
        Assert.Equal("Nested struct", inner.Comment);
        Assert.True(inner.HasMembers);
        Assert.Equal(1, inner.Depth);

        var value = tmc.Find("GVL.stOuter.stInner.rValue")!;
        Assert.Equal("REAL", value.Type);
        Assert.Equal("Measured value, °C", value.Comment);
        Assert.Equal(2, value.Depth);

        // An alias is shown by its own name and has no members.
        Assert.Equal("T_Count", tmc.Find("GVL.stOuter.nCount")!.Type);
        Assert.False(tmc.Find("GVL.stOuter.nCount")!.HasMembers);
    }

    [Fact]
    public void Summarises_arrays_instead_of_listing_elements()
    {
        var tmc = Load();

        var recipes = tmc.Find("GVL.aRecipes")!;
        Assert.Equal("ARRAY [0..2] OF ST_Outer", recipes.Type);
        Assert.True(recipes.IsArray);
        Assert.False(recipes.HasMembers);
        Assert.DoesNotContain(tmc.Symbols, s => s.PlcPath.StartsWith("GVL.aRecipes", StringComparison.Ordinal) && s.PlcPath != "GVL.aRecipes");

        Assert.Equal("ARRAY [0..4] OF INT", tmc.Find("GVL.stOuter.aValues")!.Type);
        Assert.Equal("ARRAY [1..2, 1..3] OF INT", tmc.Find("GVL.aGrid")!.Type);
        // An array type (T_Table = ARRAY [1..2] OF ST_Inner) is an array too.
        Assert.True(tmc.Find("GVL.stOuter.aTable")!.IsArray);
    }

    [Fact]
    public void Includes_inherited_members_and_library_types()
    {
        var tmc = Load();

        var members = tmc.Symbols.Where(s => s.PlcPath.StartsWith("MAIN.fbMotor.", StringComparison.Ordinal) && s.Depth == 1).Select(s => s.PlcPath).ToList();
        Assert.Equal(["MAIN.fbMotor.bEnable", "MAIN.fbMotor.stOuter", "MAIN.fbMotor.tonDelay", "MAIN.fbMotor.eMode", "MAIN.fbMotor.pInner", "MAIN.fbMotor.refInner"], members);
        Assert.Equal("Inherited input", tmc.Find("MAIN.fbMotor.bEnable")!.Comment);
        Assert.Equal("TON", tmc.Find("MAIN.fbMotor.tonDelay")!.Type);
        Assert.Equal("BOOL", tmc.Find("MAIN.fbMotor.tonDelay.Q")!.Type);
        Assert.Equal("E_Mode", tmc.Find("MAIN.fbMotor.eMode")!.Type);
        Assert.False(tmc.Find("MAIN.fbMotor.eMode")!.HasMembers);
    }

    [Fact]
    public void Lists_each_PLC_path_once_and_skips_hidden_variables()
    {
        var tmc = Load();

        // MAIN.fbMotor.nSpeed is both an FB member and its own IO symbol.
        Assert.Single(tmc.Symbols, s => s.PlcPath == "MAIN.fbMotor.nSpeed");
        Assert.Equal(tmc.Symbols.Count, tmc.Symbols.Select(s => s.PlcPath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain(tmc.Symbols, s => s.PlcPath.EndsWith("_internal", StringComparison.Ordinal));
        Assert.DoesNotContain(tmc.Symbols, s => s.PlcPath == "GVL.nHidden");
    }

    [Fact]
    public void MaxDepth_limits_the_expansion()
    {
        var shallow = Load(maxDepth: 1);
        Assert.Contains(shallow.Symbols, s => s.PlcPath == "GVL.stOuter.stInner");
        Assert.DoesNotContain(shallow.Symbols, s => s.PlcPath == "GVL.stOuter.stInner.rValue");
        Assert.True(shallow.Symbols.Single(s => s.PlcPath == "GVL.stOuter.stInner").HasMembers);
        Assert.All(shallow.Symbols, s => Assert.InRange(s.Depth, 0, 1));

        var topOnly = Load(maxDepth: 0);
        Assert.Equal(6, topOnly.Symbols.Count);
        Assert.Equal(3, Load().Symbols.Max(s => s.Depth));
    }

    [Fact]
    public void Resolves_paths_through_arrays_and_beyond_maxDepth()
    {
        var tmc = Load(maxDepth: 0);

        var element = tmc.Resolve("GVL.aRecipes[1].stInner.rValue")!;
        Assert.Equal("PLC1.GVL.aRecipes[1].stInner.rValue", element.Name);
        Assert.Equal("REAL", element.Type);
        Assert.Equal("Measured value, °C", element.Comment);

        Assert.Equal("ST_Outer", tmc.Resolve("gvl.arecipes[2]")!.Type);
        Assert.Equal("ST_Inner", tmc.Resolve("GVL.stOuter.aTable[2]")!.Type);
        Assert.Equal("BOOL", tmc.Resolve("GVL.stOuter.aTable[1].bValid")!.Type);
        Assert.Equal("INT", tmc.Resolve("GVL.aGrid[2,3]")!.Type);
        Assert.Equal("INT", tmc.Resolve("MAIN.fbMotor.nSpeed")!.Type);
    }

    [Theory]
    [InlineData("GVL.aRecipes[3].nCount")] // out of bounds
    [InlineData("GVL.aRecipes.nCount")]    // member of an array without an index
    [InlineData("GVL.aGrid[1]")]           // too few indices
    [InlineData("GVL.stOuter.nMissing")]
    [InlineData("MAIN.bStart[0]")]
    [InlineData("Nope.x")]
    [InlineData("GVL..stOuter")]
    [InlineData("GVL.aRecipes[x]")]
    public void Resolve_returns_null_for_paths_that_do_not_exist(string path)
    {
        Assert.Null(Load().Resolve(path));
    }

    [Fact]
    public void Shows_pointers_and_references_and_does_not_expand_them()
    {
        var tmc = Load();

        // The TMC writes POINTER TO / REFERENCE TO as attributes on <Type>; the text is only the target type.
        var pointer = tmc.Find("MAIN.fbMotor.pInner")!;
        Assert.Equal("POINTER TO ST_Inner", pointer.Type);
        Assert.False(pointer.HasMembers);
        Assert.Equal("REFERENCE TO ST_Inner", tmc.Find("MAIN.fbMotor.refInner")!.Type);
        Assert.DoesNotContain(tmc.Symbols, s => s.PlcPath.StartsWith("MAIN.fbMotor.pInner.", StringComparison.Ordinal));
        Assert.DoesNotContain(tmc.Symbols, s => s.PlcPath.StartsWith("MAIN.fbMotor.refInner.", StringComparison.Ordinal));
        Assert.Null(tmc.Resolve("MAIN.fbMotor.pInner.rValue"));
    }

    [Theory]
    [InlineData("GVL.stOuter.aTable[0]", "GVL.stOuter.aTable[1]", "ST_Inner")]     // ARRAY [1..2]: offset 0 is element 1
    [InlineData("GVL.stOuter.aTable[1].bValid", "GVL.stOuter.aTable[2].bValid", "BOOL")]
    [InlineData("GVL.aGrid[1,2]", "GVL.aGrid[2,3]", "INT")]                        // [1..2, 1..3]: per dimension
    [InlineData("GVL.aRecipes[2].stInner", "GVL.aRecipes[2].stInner", "ST_Inner")] // 0-based array: unchanged
    public void ResolveMapping_reads_array_indices_as_zero_based_offsets(string mapped, string plcPath, string type)
    {
        var symbol = Load().ResolveMapping(mapped)!;

        Assert.Equal(plcPath, symbol.PlcPath);
        Assert.Equal("PLC1." + plcPath, symbol.Name);
        Assert.Equal(type, symbol.Type);
    }

    [Theory]
    [InlineData("GVL.stOuter.aTable[2]")] // ARRAY [1..2] has offsets 0 and 1
    [InlineData("GVL.aGrid[2,0]")]
    [InlineData("GVL.aRecipes[3]")]
    public void ResolveMapping_rejects_offsets_past_the_end(string mapped)
    {
        Assert.Null(Load().ResolveMapping(mapped));
    }

    [Fact]
    public void Reports_load_time()
    {
        Assert.True(Load().LoadTime > TimeSpan.Zero);
    }
}
