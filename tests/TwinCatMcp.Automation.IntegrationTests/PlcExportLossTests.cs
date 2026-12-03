using Xunit;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// The export warning for LD negations on a box input that another box feeds, which the 3.1.4024 LD PLCopen export
/// drops or moves (docs/GRAPHICAL_PROBES.md, section 14.1). No IDE is needed.
/// </summary>
public sealed class PlcExportLossTests
{
    // bOut1 := AND(NOT OR(bA, bB), bC), with the negation in the encoding given.
    private static string Body(string mode, bool feeder, bool negated = true)
    {
        var b = new NwlBuilder();
        var or = b.Operator("OR", "Or", [b.Operand("bA"), b.Operand("bB")], boxFlags: negated && feeder ? 1 : 0);
        var and = b.Operator("AND", "And", [or, b.Operand("bC")], inputFlags: [negated && !feeder ? 1 : 0, 0]);
        return NwlBuilder.Body(mode, [b.Network(b.Assign([("bOut1", 0)], and))]);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(4024, true)]
    [InlineData(4026, false)]
    public void An_ld_box_fed_negation_is_named_unless_the_build_is_4026(int? build, bool warned)
    {
        foreach (var feeder in new[] { true, false })
        {
            var warning = XaeShellSession.LdExportLossWarning(new Dictionary<string, string> { ["POUs^PRG_Ld"] = Body("Ld", feeder) }, build);
            Assert.Equal(warned, warning is not null);
            if (warning is not null)
            {
                Assert.Contains("POUs^PRG_Ld network 1: AND input 1", warning);
                Assert.Contains("import_plc_source_files", warning);
            }
        }
    }

    [Fact]
    public void Fbd_bodies_and_ld_bodies_without_such_a_negation_get_no_warning()
    {
        var bodies = new Dictionary<string, string>
        {
            ["PRG_Fbd"] = Body("Fbd", feeder: true),
            ["PRG_Plain"] = Body("Ld", feeder: true, negated: false),
            ["PRG_St"] = "x := TRUE;",
        };
        Assert.Null(XaeShellSession.LdExportLossWarning(bodies, 4024));
    }
}
