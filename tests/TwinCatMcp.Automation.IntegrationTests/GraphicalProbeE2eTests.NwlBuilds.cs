using TwinCatMcp.Source;
using Xunit;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// Probes for two FBD/LD shapes whose result differs between TwinCAT builds (docs/GRAPHICAL_PROBES.md, section 14):
/// a negated box input that another box feeds, and a function block output operand with no name. Each body is
/// written with the bare setter, read back, built and exported. Nothing goes online.
/// </summary>
public sealed partial class GraphicalProbeE2eTests
{
    private const string NegationVars = "\trA : REAL;\r\n\trB : REAL;\r\n\trC : REAL;\r\n";

    /// <summary>
    /// The cases of the negation probe. "feeder" puts the negation in the feeding box's Flags (what the server
    /// writes), "slot" in the consuming box's InputFlags entry (what the XAE editor stores, seen in the corpus). The
    /// REAL cases are the compiler's witness: NOT on a REAL value does not compile, so an error there shows that the
    /// compiled code holds the negation, and no error shows that it does not.
    /// </summary>
    private static IEnumerable<(string Name, Func<string, string> Body)> NegationCases() =>
    [
        ("bool-none", mode => NegationBody(mode, real: false, feeder: 0, slot: 0)),
        ("bool-feeder", mode => NegationBody(mode, real: false, feeder: 1, slot: 0)),
        ("bool-slot", mode => NegationBody(mode, real: false, feeder: 0, slot: 1)),
        ("real-operand-negated", mode =>
        {
            var b = new NwlBuilder();
            return NwlBuilder.Body(mode, [b.Network(b.Assign([("bOut1", 0)],
                b.Operator("GT", "Gt", [b.Operand("rA", 1, "REAL"), b.Operand("rC", type: "REAL")], [0, 0])))]);
        }),
        ("real-none", mode => NegationBody(mode, real: true, feeder: 0, slot: 0)),
        ("real-feeder", mode => NegationBody(mode, real: true, feeder: 1, slot: 0)),
        ("real-slot", mode => NegationBody(mode, real: true, feeder: 0, slot: 1)),
    ];

    /// <summary>bOut1 := AND(OR(bA, bB), bC), or with REAL: bOut1 := GT(ADD(rA, rB), rC). The first input of the outer box is negated as given.</summary>
    private static string NegationBody(string mode, bool real, int feeder, int slot)
    {
        var b = new NwlBuilder();
        var inner = real
            ? b.Operator("ADD", "Add", [b.Operand("rA", type: "REAL"), b.Operand("rB", type: "REAL")], [0, 0], boxFlags: feeder, outputType: "REAL")
            : b.Operator("OR", "Or", [b.Operand("bA"), b.Operand("bB")], [0, 0], boxFlags: feeder);
        var outer = real
            ? b.Operator("GT", "Gt", [inner, b.Operand("rC", type: "REAL")], [slot, 0])
            : b.Operator("AND", "And", [inner, b.Operand("bC")], [slot, 0]);
        return NwlBuilder.Body(mode, [b.Network(b.Assign([("bOut1", 0)], outer))]);
    }

    [XaeScratchE2eFact]
    public async Task Negated_box_fed_input_by_build()
    {
        await RunProbeAsync("negated-box-input", async (session, ct) =>
        {
            Log($"TwinCAT build read by the session: {await session.TwinCatBuildAsync(ct) ?? "unknown"}");
            string[] boolVars = ["bA", "bB", "bC", "bOut1", "bOut2"];
            var pous = new[] { ("PRG_NegFbd", "FBD", "Fbd"), ("PRG_NegLd", "LD", "Ld"), ("PRG_NegLd2", "LD", "Ld") };
            foreach (var (pou, language, _) in pous)
                await CreatePouAsync(pou, language, boolVars, ct, NegationVars);
            await CallFromMainAsync(ct, pous.Select(p => p.Item1).ToArray());
            Assert.True((await session.SaveAllAsync("probe", ct)).Succeeded);

            Row("pou", "case", "write", "stored flags", "build", "export");
            foreach (var (pou, _, mode) in pous.Take(2))
            {
                foreach (var (name, body) in NegationCases())
                    await NegationCaseAsync(pou, name, body(mode), server: false, ct);
                // Back to a body that builds, so the next POU's build shows only its own errors.
                Assert.Equal("ok", await RawWriteAsync(Root + "^" + pou, NegationBody(mode, real: false, feeder: 0, slot: 0), ct));
            }
            // (c) The two encodings written through the server's write path, in LD.
            foreach (var (name, feeder, slot) in new[] { ("server-bool-feeder", 1, 0), ("server-bool-slot", 0, 1), ("server-real-slot", 0, 1) })
                await NegationCaseAsync("PRG_NegLd", name, NegationBody("Ld", real: name.Contains("real"), feeder, slot), server: true, ct);

            // Save, close and reopen: does the stored LD body keep each encoding?
            Assert.Equal("ok", await RawWriteAsync(Root + "^PRG_NegLd", NegationBody("Ld", real: false, feeder: 1, slot: 0), ct));
            Assert.Equal("ok", await RawWriteAsync(Root + "^PRG_NegLd2", NegationBody("Ld", real: false, feeder: 0, slot: 1), ct));
            Assert.True((await session.SaveAllAsync("probe", ct)).Succeeded);
            var solution = Path.Combine(_scratch, "Scratch.sln");
            await session.CloseProjectAsync(discardUnsaved: true, ct);
            var reopened = await Step(session.OpenProjectAsync(solution, ct), "reopening the solution");
            Log($"reopen: open={reopened.Open} {reopened.Error}");
            foreach (var pou in new[] { "PRG_NegLd", "PRG_NegLd2" })
            {
                var stored = await RawReadAsync(Root + "^" + pou, ct);
                Save($"{pou}-reopened.xml", stored);
                Row(pou, "after reopen", "-", stored is null ? "unreadable" : FlagsIn(Networks(GraphicalXml.Parse(stored)).First()), "-", "-");
            }
            var build = await BuildProbeAsync(ct);
            Row("all", "build after reopen", "-", "-", build.Succeeded ? "ok" : CompilerLines(await BuildOutputErrorsAsync(ct)), "-");

            // export_plc_object names the box-fed LD negations the 3.1.4024 LD export loses, and only on 3.1.4024.
            foreach (var pou in new[] { "PRG_NegLd", "PRG_NegLd2" })
            {
                var file = Path.Combine(OutDir(), pou + "-warned.plcopen.xml");
                if (File.Exists(file)) File.Delete(file);
                var exported = await session.ExportPlcObjectAsync(Root + "^" + pou, file, "probe", ct);
                var warning = exported.Warnings?.FirstOrDefault(w => w.Contains("network 1: AND input 1", StringComparison.Ordinal));
                Row(pou, "export warning", exported.Succeeded ? "ok" : "failed: " + exported.Error, "-", "-", warning ?? "none");
                Assert.True(exported.Succeeded, exported.Error);
                if (CfcBuilder.LegacyBuild)
                    Assert.NotNull(warning);
                else
                    Assert.Null(warning);
            }

            // (b) What XAE stores for the construct when it imports it from PLCopen.
            await NegationImportsAsync(session, ct);
        });
    }

    private async Task NegationCaseAsync(string pou, string name, string body, bool server, CancellationToken ct)
    {
        var path = Root + "^" + pou;
        string write;
        if (server)
        {
            var result = await _session!.WritePlcObjectCodeAsync(path, true, _ => body, new PlcCodeWriteOptions(), "probe", ct);
            write = result.Succeeded ? "server ok" + (result.Warnings is { Count: > 0 } w ? ": " + string.Join(" | ", w) : "") : "server refused: " + result.Error;
        }
        else
        {
            write = await RawWriteAsync(path, body, ct);
        }
        var stored = await RawReadAsync(path, ct);
        Save($"{pou}-{name}.xml", stored);
        var flags = stored is null ? "unreadable" : FlagsIn(Networks(GraphicalXml.Parse(stored)).First());
        var build = await BuildProbeAsync(ct);
        var errors = build.Errors.Where(e => e.Severity == "Error").Select(e => e.Description).ToList();
        var buildText = build.Succeeded && errors.Count == 0 ? "ok" : "failed: " + string.Join(" | ", errors) + " " + CompilerLines(await BuildOutputErrorsAsync(ct));
        Log($"{pou} {name} build: {buildText}");
        if (buildText != "ok")
        {
            // Only the lines of this POU (and MAIN, which names a POU that dropped out of the compile).
            var own = buildText.Split(" | ").Where(l => l.Contains(pou + ".TcPOU") || l.Contains("MAIN") || l.Contains("'" + pou + "'")).ToList();
            buildText = own.Count == 0 ? "ok (other POUs failed)" : "failed: " + string.Join(" | ", own.Select(l => l.Replace("failed: ", "").Trim()));
        }
        var export = await ExportAsync(pou, $"{pou}-{name}", ct);
        var exportText = export is null ? "export failed" : ExportNetworks(export, pou) is { Count: > 0 } nets ? string.Join(" / ", nets.Values) : "POU missing from the export";
        Row(pou, name, write, flags, buildText, exportText);
    }

    private async Task NegationImportsAsync(XaeShellSession session, CancellationToken ct)
    {
        string[] vars = ["bA", "bB", "bC", "bOut1", "bOut2"];
        var extra = PlcOpen.Var("rA", "REAL") + PlcOpen.Var("rB", "REAL") + PlcOpen.Var("rC", "REAL");
        var fbd = "<FBD>" +
                  In(1, "bA") + In(2, "bB") + Block(3, "OR", [("In1", 1, ""), ("In2", 2, "")]) + In(4, "bC") +
                  Block(5, "AND", [("In1", 3, "negated=\"true\""), ("In2", 4, "")]) + Out(6, "bOut1", 5) +
                  "</FBD>";
        var ld = "<LD>" + Rail(1) +
                 In(2, "bA") + In(3, "bB") + Block(4, "OR", [("In1", 2, ""), ("In2", 3, "")]) + Contact(5, "bC", 1) +
                 Block(6, "AND", [("In1", 4, "negated=\"true\""), ("In2", 5, "")]) + Coil(7, "bOut1", 6) +
                 $"<rightPowerRail localId=\"8\">{PlcOpen.Pos(900, 0)}<connectionPointIn><connection refLocalId=\"7\" /></connectionPointIn></rightPowerRail>" +
                 "</LD>";
        var ldPlain = "<LD>" + Rail(1) + Contact(2, "bA", 1) + Coil(3, "bOut1", 2) +
                      $"<rightPowerRail localId=\"4\">{PlcOpen.Pos(900, 0)}<connectionPointIn><connection refLocalId=\"3\" /></connectionPointIn></rightPowerRail>" +
                      "</LD>";
        var imported = new List<string>();
        foreach (var (name, body) in new[] { ("PRG_ImpNegFbd", fbd), ("PRG_ImpNegLd", ld), ("PRG_ImpPlainLd", ldPlain) })
        {
            var file = Path.Combine(OutDir(), name + ".import.xml");
            File.WriteAllText(file, PlcOpen.Project(PlcOpen.Program(name, vars, body, extra)));
            var result = await session.ImportPlcObjectAsync(Root, file, "probe", ct);
            if (name == "PRG_ImpNegLd")
            {
                // The 3.1.4024 LD import stores this POU without the negation, so the server refuses it there. On 3.1.4026
                // the plan lets it through (what the post-check says about the LADDER body it stores is logged).
                Log($"{name} import: applied={result.Applied} succeeded={result.Succeeded} {result.Error}");
                if (CfcBuilder.LegacyBuild)
                {
                    Assert.False(result.Applied);
                    Assert.Contains("AND In1", result.Error);
                    Assert.Contains("Nothing was imported", result.Error);
                }
                else
                {
                    Assert.True(result.Applied, result.Error);
                    Assert.False(result.Plan!.Refused);
                }
            }
            var read = await session.ReadPlcObjectCodeAsync(Root + "^" + name, ct);
            var stored = read.Succeeded ? read.Implementation : null;
            Save(name + ".stored.xml", stored);
            Save(name + ".view.txt", read.ImplementationView);
            var root = GraphicalRoot(stored);
            var flags = root == "NWL" ? string.Join(" ; ", Networks(GraphicalXml.Parse(stored!)).Select(FlagsIn)) : $"stored as <{root}>";
            Row(name, "PLCopen import", result.Succeeded ? "ok" : "failed: " + result.Error, flags, "-", (read.ImplementationView ?? "").Replace("\r", "").Replace("\n", " "));
            if (read.Succeeded)
                imported.Add(name);
        }
        if (imported.Count == 0)
            return;
        await CallFromMainAsync(ct, ["PRG_NegFbd", "PRG_NegLd", "PRG_NegLd2", .. imported]);
        var build = await BuildProbeAsync(ct);
        Row("imports", "build", "-", "-", build.Succeeded ? "ok" : CompilerLines(await BuildOutputErrorsAsync(ct)), "-");
        foreach (var name in imported)
        {
            var export = await ExportAsync(name, name + ".export", ct);
            Row(name, "export", "-", "-", "-", export is null ? "export failed" : string.Join(" / ", ExportNetworks(export, name).Values));
        }

        static string In(int id, string name) =>
            $"<inVariable localId=\"{id}\">{PlcOpen.Pos(0, id * 40)}<connectionPointOut /><expression>{name}</expression></inVariable>";
        static string Out(int id, string name, int from) =>
            $"<outVariable localId=\"{id}\">{PlcOpen.Pos(300, id * 40)}<connectionPointIn><connection refLocalId=\"{from}\" /></connectionPointIn><expression>{name}</expression></outVariable>";
        static string Block(int id, string type, (string Pin, int From, string Attrs)[] inputs) =>
            $"<block localId=\"{id}\" typeName=\"{type}\">{PlcOpen.Pos(150, id * 40)}<inputVariables>" +
            string.Concat(inputs.Select(i => $"<variable formalParameter=\"{i.Pin}\" {i.Attrs}><connectionPointIn><connection refLocalId=\"{i.From}\" /></connectionPointIn></variable>")) +
            "</inputVariables><inOutVariables /><outputVariables><variable formalParameter=\"Out1\"><connectionPointOut /></variable></outputVariables></block>";
        static string Rail(int id) => $"<leftPowerRail localId=\"{id}\">{PlcOpen.Pos(0, 0)}<connectionPointOut formalParameter=\"\" /></leftPowerRail>";
        static string Contact(int id, string name, int from) =>
            $"<contact localId=\"{id}\">{PlcOpen.Pos(100 * id, 0)}<connectionPointIn><connection refLocalId=\"{from}\" /></connectionPointIn><connectionPointOut /><variable>{name}</variable></contact>";
        static string Coil(int id, string name, int from) =>
            $"<coil localId=\"{id}\">{PlcOpen.Pos(100 * id, 0)}<connectionPointIn><connection refLocalId=\"{from}\" /></connectionPointIn><connectionPointOut /><variable>{name}</variable></coil>";
    }

    // ---- a function block output operand with no name ---------------------------------------------------------

    /// <summary>The shapes of TON's ET output in bOut1 := TON fbT (IN bA, PT T#1S).Q. Null is &lt;n n="Operand" /&gt;.</summary>
    private static IEnumerable<(string Name, Func<NwlBuilder, string?> Et)> UnnamedOutputShapes() =>
    [
        ("named tEt", b => b.Target("tEt", 0, "TIME")),
        ("null name, LValue true", b => b.OperandFields(null, "", lvalue: true)),
        ("null name, LValue false", b => b.OperandFields(null, "", lvalue: false)),
        ("empty name, Type null, LValue true (editor)", b => UnnamedOperand(b, "<n n=\"Type\" />", lvalue: true)),
        ("empty name, Type empty, LValue false (import)", b => UnnamedOperand(b, "<v n=\"Type\">\"\"</v>", lvalue: false)),
        ("empty name, Type empty, LValue true", b => UnnamedOperand(b, "<v n=\"Type\">\"\"</v>", lvalue: true)),
        ("null entry", _ => null),
    ];

    private static string UnnamedOperand(NwlBuilder b, string type, bool lvalue) =>
        "<v n=\"Operand\">\"\"</v>" + type + "<v n=\"Comment\">\"\"</v><v n=\"SymbolComment\">\"\"</v><v n=\"Address\">\"\"</v>" + NwlBuilder.Flags(0) +
        $"<v n=\"LValue\">{(lvalue ? "true" : "false")}</v><v n=\"Boolean\">false</v><v n=\"IsInstance\">false</v><v n=\"Id\">{b.NextId()}</v>";

    private static string UnnamedOutputBody(string mode, Func<NwlBuilder, string?> et, bool direct)
    {
        var b = new NwlBuilder();
        var etOperand = et(b);
        var box = b.FunctionBlock("TON", "fbT", [("IN", "BOOL"), ("PT", "TIME")], [b.Operand("bA"), b.Operand("T#1S", type: "TIME")],
            [("Q", "BOOL"), ("ET", "TIME")], [null, etOperand], [0, 0]);
        // direct: the box is the network item and Q continues to nothing (what add_fb_call writes without a Q target).
        return NwlBuilder.Body(mode, [b.Network(direct ? box : b.Assign([("bOut1", 0)], box))]);
    }

    [XaeScratchE2eFact]
    public async Task Unnamed_fb_output_by_build()
    {
        await RunProbeAsync("unnamed-fb-output", async (session, ct) =>
        {
            Log($"TwinCAT build read by the session: {await session.TwinCatBuildAsync(ct) ?? "unknown"}");
            var pous = new[] { ("PRG_OutFbd", "FBD", "Fbd"), ("PRG_OutLd", "LD", "Ld") };
            foreach (var (pou, language, _) in pous)
                await CreatePouAsync(pou, language, ["bA", "bOut1"], ct, "\tfbT : TON;\r\n\ttEt : TIME;\r\n");
            await CallFromMainAsync(ct, pous.Select(p => p.Item1).ToArray());
            Assert.True((await session.SaveAllAsync("probe", ct)).Succeeded);

            Row("pou", "shape", "server dry run", "write", "build", "export");
            foreach (var (pou, _, mode) in pous)
            {
                var path = Root + "^" + pou;
                foreach (var direct in new[] { false, true })
                {
                    foreach (var (name, et) in UnnamedOutputShapes())
                    {
                        var body = UnnamedOutputBody(mode, et, direct);
                        var label = (direct ? "direct, " : "") + name;
                        var dry = await session.WritePlcObjectCodeAsync(path, true, _ => body, new PlcCodeWriteOptions(DryRun: true, AllowRemoval: 50), "probe", ct);
                        var dryText = dry.Succeeded ? "accepted" + (dry.Warnings is { Count: > 0 } w ? ": " + string.Join(" | ", w) : "") : "refused: " + dry.Error;
                        var write = await RawWriteAsync(path, body, ct);
                        var stored = await RawReadAsync(path, ct);
                        Save($"{pou}-{label.Replace(' ', '-').Replace(",", "").Replace("(", "").Replace(")", "")}.xml", stored);
                        var build = await BuildProbeAsync(ct);
                        var errors = build.Errors.Where(e => e.Severity == "Error").Select(e => e.Description).ToList();
                        var buildText = build.Succeeded && errors.Count == 0 ? "ok" : "failed: " + string.Join(" | ", errors) + " " + CompilerLines(await BuildOutputErrorsAsync(ct));
                        var export = await ExportAsync(pou, $"{pou}-{(direct ? "direct-" : "")}{UnnamedOutputShapes().Select(s => s.Name).ToList().IndexOf(name)}", ct);
                        var exportText = export is null ? "export failed" : ExportNetworks(export, pou) is { Count: > 0 } nets ? string.Join(" / ", nets.Values) : "POU missing from the export";
                        Row(pou, label, dryText, write + (stored is not null && GraphicalXml.SameModel(stored, body) ? ", stored as sent" : ", stored differently"), buildText, exportText);
                    }
                }
            }
        });
    }
}
