using System.Text;
using System.Xml.Linq;
using Xunit;

namespace TwinCatMcp.Source.Tests;

/// <summary>
/// Negations on an LD box input that another box feeds (docs/GRAPHICAL_PROBES.md, section 14.1): found in the bodies
/// XAE stored and in PLCopen files, refused by the import plan on 3.1.4024 and unknown builds.
/// </summary>
public sealed class LdBoxFedNegationTests : IDisposable
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Graphical");
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "TwinCatMcpTests", Guid.NewGuid().ToString("N"));

    public LdBoxFedNegationTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static string Fixture(string build, string name) => File.ReadAllText(Path.Combine(Folder, build, name));

    public static TheoryData<string> Builds() => new() { "3.1.4024.78", "3.1.4026.27" };

    [Theory]
    [MemberData(nameof(Builds))]
    public void Both_encodings_in_a_stored_ld_body_are_found(string build)
    {
        Assert.Equal(["network 1: AND input 1"], LdBoxFedNegations.InNwl(Fixture(build, "ld-negated-box-input-feeder.xml")));
        Assert.Equal(["network 1: AND input 1"], LdBoxFedNegations.InNwl(Fixture(build, "ld-negated-box-input-slot.xml")));
    }

    [Fact]
    public void A_body_without_such_a_negation_has_none()
    {
        // What the 3.1.4024 LD import stored from a file with the negation: no negation left.
        Assert.Empty(LdBoxFedNegations.InNwl(Fixture("3.1.4024.78", "ld-import-negated-box-input.xml")));
        Assert.Empty(LdBoxFedNegations.InNwl("<ST>x</ST>"));
        Assert.Empty(LdBoxFedNegations.InNwl(null));
    }

    [Fact]
    public void An_fbd_body_is_not_affected()
    {
        // The same network shown in FBD: the FBD export keeps the negation on both builds.
        var fbd = Fixture("3.1.4026.27", "ld-negated-box-input-slot.xml").Replace("<v n=\"DefaultViewMode\">\"Ld\"</v>", "<v n=\"DefaultViewMode\">\"Fbd\"</v>");
        Assert.Empty(LdBoxFedNegations.InNwl(fbd));
    }

    [Fact]
    public void The_4026_ld_export_shows_the_negation_and_the_4024_ld_export_loses_it()
    {
        Assert.Equal(["OR output"], Ld("3.1.4026.27", "ld-negated-box-input-feeder.plcopen.xml"));
        Assert.Equal(["AND In1"], Ld("3.1.4026.27", "ld-negated-box-input-slot.plcopen.xml"));
        Assert.Empty(Ld("3.1.4024.78", "ld-negated-box-input-feeder.plcopen.xml"));
        Assert.Empty(Ld("3.1.4024.78", "ld-negated-box-input-slot.plcopen.xml"));

        static IReadOnlyList<string> Ld(string build, string name)
            => XDocument.Parse(Fixture(build, name)).Descendants().Where(e => e.Name.LocalName == "pou")
                .SelectMany(LdBoxFedNegations.InPlcOpenElement).ToList();
    }

    private static string Program(string name, string body) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <project xmlns="http://www.plcopen.org/xml/tc6_0200">
          <types><dataTypes /><pous>
            <pou name="{name}" pouType="program">
              <interface><localVars>
                <variable name="bA"><type><BOOL /></type></variable><variable name="bB"><type><BOOL /></type></variable>
                <variable name="bC"><type><BOOL /></type></variable><variable name="bOut1"><type><BOOL /></type></variable>
              </localVars></interface>
              <body>{body}</body>
            </pou>
          </pous></types>
          <instances><configurations /></instances>
        </project>
        """;

    private static string In(int id, string name) => $"<inVariable localId=\"{id}\"><connectionPointOut /><expression>{name}</expression></inVariable>";

    private static string Block(int id, string type, params (string Pin, int From, bool Negated)[] inputs) =>
        $"<block localId=\"{id}\" typeName=\"{type}\"><inputVariables>" +
        string.Concat(inputs.Select(i => $"<variable formalParameter=\"{i.Pin}\" negated=\"{(i.Negated ? "true" : "false")}\"><connectionPointIn><connection refLocalId=\"{i.From}\" /></connectionPointIn></variable>")) +
        "</inputVariables><inOutVariables /><outputVariables><variable formalParameter=\"Out1\"><connectionPointOut /></variable></outputVariables></block>";

    private static string Contact(int id, string name, int from) =>
        $"<contact localId=\"{id}\"><connectionPointIn><connection refLocalId=\"{from}\" /></connectionPointIn><connectionPointOut /><variable>{name}</variable></contact>";

    private static string Coil(int id, string name, int from) =>
        $"<coil localId=\"{id}\"><connectionPointIn><connection refLocalId=\"{from}\" /></connectionPointIn><connectionPointOut /><variable>{name}</variable></coil>";

    // bOut1 := AND(NOT OR(bA, bB), bC) in LD: the case the 3.1.4024 import stores without the negation.
    private static readonly string NegatedBoxFed = "<LD><leftPowerRail localId=\"1\"><connectionPointOut formalParameter=\"\" /></leftPowerRail>" +
        In(2, "bA") + In(3, "bB") + Block(4, "OR", ("In1", 2, false), ("In2", 3, false)) + Contact(5, "bC", 1) +
        Block(6, "AND", ("In1", 4, true), ("In2", 5, false)) + Coil(7, "bOut1", 6) + "</LD>";

    // The same with the negation on the contact-fed input: not a box-fed negation.
    private static readonly string NegatedContactFed = "<LD><leftPowerRail localId=\"1\"><connectionPointOut formalParameter=\"\" /></leftPowerRail>" +
        In(2, "bA") + In(3, "bB") + Block(4, "OR", ("In1", 2, false), ("In2", 3, false)) + Contact(5, "bC", 1) +
        Block(6, "AND", ("In1", 4, false), ("In2", 5, true)) + Coil(7, "bOut1", 6) + "</LD>";

    private PlcOpenManifest Manifest(string name, string body)
    {
        var path = Path.Combine(_directory, name + ".xml");
        File.WriteAllText(path, Program(name, body), new UTF8Encoding(false));
        return PlcOpenManifest.Read(path);
    }

    private static PlcTreeSnapshot EmptyProject()
        => new("TIPC^Plc^Plc Project", [new PlcTreeEntry("TIPC^Plc^Plc Project", "", "Plc Project", "PlcProject")]);

    [Theory]
    [InlineData(null, true)]
    [InlineData("3.1.4024.78", true)]
    [InlineData("3.1.4026.27", false)]
    public void The_import_plan_refuses_a_box_fed_ld_negation_unless_the_build_is_4026(string? version, bool refused)
    {
        var manifest = Manifest("PRG_ImpNegLd", NegatedBoxFed);
        Assert.Equal(["AND In1"], manifest.Objects.Single().LdBoxFedNegations);
        var plan = PlcOpenImportPlanner.Plan(manifest, EmptyProject(), "fail", version, ruleBuild: TwinCatBuilds.Parse(version));
        Assert.Equal(refused, plan.Refused);
        if (refused)
        {
            var refusal = Assert.Single(plan.Refusals);
            Assert.Contains("PRG_ImpNegLd", refusal);
            Assert.Contains("AND In1", refusal);
            Assert.Contains(TwinCatBuilds.Describe(TwinCatBuilds.Parse(version)), refusal);
        }
    }

    [Fact]
    public void A_negation_on_a_contact_fed_input_or_in_fbd_is_not_refused()
    {
        var contact = Manifest("PRG_Contact", NegatedContactFed);
        Assert.Null(contact.Objects.Single().LdBoxFedNegations);
        Assert.False(PlcOpenImportPlanner.Plan(contact, EmptyProject(), "fail", null).Refused);

        var fbd = Manifest("PRG_Fbd", "<FBD>" + In(1, "bA") + In(2, "bB") + Block(3, "OR", ("In1", 1, false), ("In2", 2, false)) + In(4, "bC") +
                                      Block(5, "AND", ("In1", 3, true), ("In2", 4, false)) + "</FBD>");
        Assert.Null(fbd.Objects.Single().LdBoxFedNegations);
    }

    [Fact]
    public void A_negated_block_output_counts()
    {
        var body = NegatedBoxFed.Replace("<block localId=\"4\" typeName=\"OR\">", "<block localId=\"4\" typeName=\"OR\">")
            .Replace("negated=\"true\"", "negated=\"false\"")
            .Replace("<outputVariables><variable formalParameter=\"Out1\"><connectionPointOut /></variable></outputVariables></block>" + Contact(5, "bC", 1),
                     "<outputVariables><variable formalParameter=\"Out1\" negated=\"true\"><connectionPointOut /></variable></outputVariables></block>" + Contact(5, "bC", 1));
        Assert.Equal(["OR output Out1"], Manifest("PRG_Out", body).Objects.Single().LdBoxFedNegations);
    }
}
