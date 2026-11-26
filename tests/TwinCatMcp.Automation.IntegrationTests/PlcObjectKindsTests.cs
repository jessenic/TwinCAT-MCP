using TwinCatMcp.Automation;
using Xunit;
using K = TwinCatMcp.Automation.PlcObjectKinds;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// The vInfo shapes asserted here are the ones verified against TwinCAT 3.1.4026 (32-bit and 64-bit XAE Shell);
/// changing them needs another live check, not just a test update.
/// </summary>
public sealed class PlcObjectKindsTests
{
    private static readonly PlcObjectCreateOptions None = new();

    [Theory]
    [InlineData("Folder", null, 0, K.Folder)]
    [InlineData("Pou", null, 0, K.Program)]
    [InlineData("Pou", "FunctionBlock", 0, K.FunctionBlock)]
    [InlineData("function_block", null, 0, K.FunctionBlock)]
    [InlineData("Dut", null, 0, K.Struct)]
    [InlineData("Enum", null, 0, K.Enum)]
    [InlineData("Alias", null, 0, K.Alias)]
    [InlineData("Interface", null, 0, K.Interface)]
    [InlineData("ParameterList", null, 0, K.ParameterList)]
    [InlineData("Method", null, K.FunctionBlock, K.Method)]
    [InlineData("Method", null, K.Interface, K.InterfaceMethod)]
    [InlineData("Property", null, K.Program, K.Property)]
    [InlineData("Property", null, K.Interface, K.InterfaceProperty)]
    [InlineData("Get", null, K.Property, K.PropertyGet)]
    [InlineData("PropertySet", null, K.InterfaceProperty, K.InterfacePropertySet)]
    [InlineData("Action", null, K.Program, K.Action)]
    public void Kinds_resolve_against_their_parent(string kind, string? pouType, int parentType, int expected)
        => Assert.Equal(expected, K.Resolve(kind, pouType, parentType));

    [Fact]
    public void Unknown_kind_lists_the_valid_ones()
    {
        var ex = Assert.Throws<ArgumentException>(() => K.Resolve("Widget", null, 0));
        Assert.Contains("Method", ex.Message);
    }

    [Fact]
    public void Method_vinfo_is_language_return_type_access()
    {
        var call = Assert.Single(K.Plan(K.Method, "M_Start", new(ReturnType: "BOOL", AccessModifier: "private")));
        Assert.Equal(new object[] { K.StructuredText, "BOOL", "PRIVATE" }, (object[])call.VInfo!);
    }

    [Fact]
    public void Method_without_return_type_or_access_passes_no_vinfo()
        => Assert.Null(Assert.Single(K.Plan(K.Method, "M_Reset", None)).VInfo);

    [Fact]
    public void Method_with_access_only_has_empty_return_type()
        => Assert.Equal(new object[] { K.StructuredText, "", "PROTECTED" },
            (object[])Assert.Single(K.Plan(K.Method, "M_X", new(AccessModifier: "Protected"))).VInfo!);

    [Fact]
    public void Property_adds_get_and_set_by_default()
    {
        var plan = K.Plan(K.Property, "P_Speed", new(ReturnType: "LREAL"));

        Assert.Equal(3, plan.Count);
        Assert.Equal(new object[] { K.StructuredText, "LREAL", "PUBLIC" }, (object[])plan[0].VInfo!);
        Assert.Equal(("Get", K.PropertyGet), (plan[1].Name, plan[1].SubType));
        Assert.Equal(("Set", K.PropertySet), (plan[2].Name, plan[2].SubType));
        Assert.Null(plan[1].VInfo);
    }

    [Fact]
    public void Property_accessors_can_be_limited()
    {
        Assert.Equal([K.Property, K.PropertyGet], K.Plan(K.Property, "P", new(ReturnType: "INT", Accessors: "Get")).Select(c => c.SubType));
        Assert.Single(K.Plan(K.Property, "P", new(ReturnType: "INT", Accessors: "None")));
    }

    [Fact]
    public void Interface_property_gets_interface_accessors()
        => Assert.Equal([K.InterfaceProperty, K.InterfacePropertyGet, K.InterfacePropertySet],
            K.Plan(K.InterfaceProperty, "P", new(ReturnType: "INT")).Select(c => c.SubType));

    [Fact]
    public void Property_needs_a_type()
        => Assert.Throws<ArgumentException>(() => K.Plan(K.Property, "P", None));

    [Fact]
    public void Function_block_with_extends_and_implements_uses_a_string_array()
        => Assert.Equal(new object[] { "1", "Extends", "FB_Base", "Implements", "I_Motor, I_Diag" },
            (object[])Assert.Single(K.Plan(K.FunctionBlock, "FB_Motor", new(Extends: "FB_Base", Implements: "I_Motor, I_Diag"))).VInfo!);

    [Fact]
    public void Plain_function_block_passes_the_language_only()
        => Assert.Equal(K.StructuredText, Assert.Single(K.Plan(K.FunctionBlock, "FB", None)).VInfo);

    [Fact]
    public void Alias_builds_its_declaration_from_the_base_type()
        => Assert.Equal("TYPE T_Name : STRING(80);\r\nEND_TYPE\r\n",
            Assert.Single(K.Plan(K.Alias, "T_Name", new(BaseType: "STRING(80)"))).VInfo);

    [Fact]
    public void Alias_needs_a_base_type_or_declaration()
        => Assert.Throws<ArgumentException>(() => K.Plan(K.Alias, "T", None));

    [Fact]
    public void Declarations_and_interface_extends_are_plain_strings()
    {
        Assert.Equal("TYPE E : (a, b); END_TYPE", Assert.Single(K.Plan(K.Enum, "E", new(Declaration: "TYPE E : (a, b); END_TYPE"))).VInfo);
        Assert.Equal("I_Base", Assert.Single(K.Plan(K.Interface, "I_X", new(Extends: "I_Base"))).VInfo);
        Assert.Null(Assert.Single(K.Plan(K.Struct, "ST", None)).VInfo);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("ST", 1)]
    [InlineData("il", 2)]
    [InlineData("SFC", 3)]
    [InlineData("FBD", 4)]
    [InlineData("CFC", 5)]
    [InlineData("Ladder", 6)]
    [InlineData("LD", 6)]
    public void Languages_map_to_iec_language_types(string? language, int expected)
        => Assert.Equal(expected, K.ResolveLanguage(language));

    [Fact]
    public void Language_is_used_for_every_code_kind()
    {
        Assert.Equal(4, Assert.Single(K.Plan(K.FunctionBlock, "FB", new(Language: "FBD"))).VInfo);
        Assert.Equal(new object[] { "6", "Extends", "FB_Base" }, (object[])Assert.Single(K.Plan(K.FunctionBlock, "FB", new(Language: "LD", Extends: "FB_Base"))).VInfo!);
        Assert.Equal(new object[] { 6, "", "PUBLIC" }, (object[])Assert.Single(K.Plan(K.Method, "M", new(Language: "LD"))).VInfo!);
        Assert.Equal(new object[] { 5, "INT", "PUBLIC" }, (object[])K.Plan(K.Property, "P", new(ReturnType: "INT", Language: "CFC"))[0].VInfo!);
        Assert.Equal(3, Assert.Single(K.Plan(K.Action, "A", new(Language: "SFC"))).VInfo);
    }

    [Fact]
    public void Unknown_language_is_rejected()
        => Assert.Throws<ArgumentException>(() => K.Plan(K.Program, "P", new(Language: "Python")));

    [Fact]
    public void Invalid_access_modifier_is_rejected()
        => Assert.Throws<ArgumentException>(() => K.Plan(K.Method, "M", new(AccessModifier: "FRIEND")));
}
