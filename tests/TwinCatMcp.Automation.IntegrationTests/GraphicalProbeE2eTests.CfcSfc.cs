using System.Xml.Linq;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Source;
using Xunit;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// CFC and SFC probes (results in docs/GRAPHICAL_PROBES.md, sections 10 to 12): the archive types of the CFC composer,
/// selector and connection marks, and XAE's reaction to changes of a CFC body and of the structure of an SFC chart.
/// Every mutation is written (through the server, else with the bare setter), read back, built, exported and checked.
/// </summary>
public sealed partial class GraphicalProbeE2eTests
{
    private const string PairType =
        "TYPE ST_Pair :\r\nSTRUCT\r\n\ta : BOOL;\r\n\tb : INT;\r\nEND_STRUCT\r\nEND_TYPE\r\n";

    /// <summary>A fixture body of the build this probe runs on (tests/TwinCatMcp.Source.Tests/Fixtures/Graphical).</summary>
    private static string Fixture(string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "tests", "TwinCatMcp.Source.Tests", "Fixtures", "Graphical", CfcBuilder.FixtureBuild, name);
            if (File.Exists(file))
                return File.ReadAllText(file);
        }
        throw new FileNotFoundException("fixture not found: " + name);
    }

    private sealed record BodyMutation(string Name, Func<string, string> Apply);

    /// <summary>The stored body, or null when the object does not exist (an import the server reported as failed may still have created it).</summary>
    private async Task<string?> TryRawReadAsync(string treePath, CancellationToken ct)
    {
        try { return await RawReadAsync(treePath, ct); }
        catch (Exception ex) when (ex is not XaeDialogBlockedException) { Log($"read {treePath}: {ex.Message}"); return null; }
    }

    private static string Verdict(PlcCodeWriteResult dry) =>
        dry.Succeeded
            ? "accepted" + (dry.Repairs is { Count: > 0 } r ? " (repaired: " + string.Join(" | ", r) + ")" : "") + (dry.Warnings is { Count: > 0 } w ? " (warnings: " + string.Join(" | ", w) + ")" : "")
            : "refused: " + dry.Error;

    private static string WriteText(PlcCodeWriteResult write) =>
        write.Succeeded ? $"ok ({write.StoredState})" : $"{(write.Applied ? "applied" : "not applied")}, {write.StoredState}: {write.Error}";

    /// <summary>
    /// Writes <paramref name="sent"/> (the server first, then the bare setter when the server did not apply it), and
    /// records what XAE stored, whether the item stays bound, the build, the export and the check.
    /// </summary>
    private async Task<(string Stored, string? Export)> TryBodyAsync(string pou, string name, string sent, string? baseLogic, Func<string, string, string> logicOf, CancellationToken ct)
    {
        var session = _session!;
        var path = Root + "^" + pou;
        Save($"{name}.sent.xml", sent);
        var dry = await session.WritePlcObjectCodeAsync(path, true, _ => sent, new PlcCodeWriteOptions(DryRun: true), "probe", ct);
        var write = await session.WritePlcObjectCodeAsync(path, true, _ => sent,
            new PlcCodeWriteOptions(AllowInputMismatch: true, AllowRemoval: dry.RemovalCount is > 0 ? dry.RemovalCount : null), "probe", ct);
        var raw = write.Applied ? "-" : await RawWriteAsync(path, sent, ct);
        var stored = await RawReadAsync(path, ct) ?? "";
        Save($"{name}.stored.xml", stored);
        var storedText = stored == sent ? "as sent" : Safe(() => GraphicalXml.SameModel(sent, stored) ? "same model, other layout" : "CHANGED by XAE");
        var read = await session.ReadPlcObjectCodeAsync(path, ct);
        Save($"{name}.view.txt", read.ImplementationView);
        var bound = read.Succeeded ? "yes" : "no: " + read.Error;
        await CallFromMainAsync(ct, pou);
        var build = await BuildProbeAsync(ct);
        var errors = build.Errors.Where(e => e.Severity == "Error").Select(e => e.Description).ToList();
        if (!build.Succeeded && errors.Count == 0)
            errors.Add(CompilerLines(await BuildOutputErrorsAsync(ct)));
        var export = await ExportAsync(pou, name, ct);
        var logic = export is null ? "" : Safe(() => logicOf(export, pou));
        Row(name, Verdict(dry), WriteText(write), raw, storedText, bound,
            $"{(build.Succeeded ? "ok" : "failed")} {errors.Count} {string.Join(" | ", errors)}".Trim(),
            export is null ? "failed" : logic.Length == 0 ? "ok, but the POU is missing from the file" : "ok",
            logic.Length == 0 ? "-" : baseLogic is null ? logic : logic == baseLogic ? "same" : "CHANGED: " + logic,
            await CheckAsync(ct));
        return (stored, export);
    }

    private async Task ReactionRowsAsync(string pou, string baseline, string baseLogic, IEnumerable<BodyMutation> mutations, Func<string, string, string> logicOf, CancellationToken ct)
    {
        Row("mutation", "server dry run (default options)", "server write", "bare setter", "stored", "item bound", "build", "export", "logic vs base", "check all objects");
        foreach (var mutation in mutations)
        {
            string sent;
            try { sent = mutation.Apply(baseline); }
            catch (Exception ex) { Row(mutation.Name, "not applicable: " + ex.Message); continue; }
            await TryBodyAsync(pou, mutation.Name, sent, baseLogic, logicOf, ct);
            await RestoreBodyAsync(pou, baseline, mutation.Name, ct);
        }
    }

    /// <summary>Back to the base: the server (removals allowed), else the bare setter (an unbound item needs it).</summary>
    private async Task RestoreBodyAsync(string pou, string baseline, string after, CancellationToken ct)
    {
        var path = Root + "^" + pou;
        var dry = await _session!.WritePlcObjectCodeAsync(path, true, _ => baseline, new PlcCodeWriteOptions(DryRun: true), "probe", ct);
        var restore = await _session!.WritePlcObjectCodeAsync(path, true, _ => baseline,
            new PlcCodeWriteOptions(AllowInputMismatch: true, AllowRemoval: dry.RemovalCount is > 0 ? dry.RemovalCount : null), "probe", ct);
        if (!restore.Succeeded)
            Log($"restore after {after}: {restore.Error}; bare setter: {await RawWriteAsync(path, baseline, ct)}");
        if (await RawReadAsync(path, ct) != baseline)
            Log($"after {after} the stored body differs from the base");
    }

    // ---- CFC logic from XAE's PLCopen export --------------------------------------------------------------------

    /// <summary>
    /// The logic of a CFC body in XAE's PLCopen export: the ordered elements in execution order, each with what feeds
    /// its inputs; then the elements without an order (labels, comments, vendor elements). Positions are left out.
    /// </summary>
    private static string CfcLogic(string export, string pou)
    {
        var doc = XDocument.Parse(export);
        var body = doc.Descendants().FirstOrDefault(p => p.Name.LocalName == "pou" && (string?)p.Attribute("name") == pou)?.Elements().FirstOrDefault(e => e.Name.LocalName == "body");
        var cfc = body?.Descendants().FirstOrDefault(e => e.Name.LocalName == "CFC");
        if (cfc is null) return "";
        var items = cfc.Elements().Where(e => e.Attribute("localId") is not null).ToDictionary(e => (string)e.Attribute("localId")!);
        // XAE's export writes each connection as an unnamed connector between source and sink; it is followed to the source.
        string Short(XElement e) => e.Name.LocalName switch
        {
            "inVariable" => Child(e, "expression")?.Value ?? "?",
            "connector" => e.Descendants().FirstOrDefault(d => d.Name.LocalName == "connection") is { } via ? Source(via) : "?",
            "block" => $"{(string?)e.Attribute("typeName")}#{(string?)e.Attribute("executionOrderId")}",
            "vendorElement" => $"{VendorKind(e)}#{(string?)e.Attribute("executionOrderId")}",
            _ => $"{e.Name.LocalName}#{(string?)e.Attribute("executionOrderId")}",
        };
        string Source(XElement c) =>
            (items.TryGetValue((string?)c.Attribute("refLocalId") ?? "", out var from) ? Short(from) : "?" + (string?)c.Attribute("refLocalId")) +
            ((string?)c.Attribute("formalParameter") is { Length: > 0 } fp && from?.Name.LocalName is not ("inVariable" or "connector") ? "." + fp : "");
        string Sources(XElement e) => string.Join(",", e.Descendants().Where(d => d.Name.LocalName == "connection").Select(c =>
            ((string?)c.Ancestors().FirstOrDefault(a => a.Name.LocalName == "variable")?.Attribute("formalParameter") is { } pin ? pin + "<-" : "") + Source(c)));
        string Mods(XElement e) => string.Concat(e.DescendantsAndSelf().Where(d => (string?)d.Attribute("negated") == "true").Select(d => $" neg:{(string?)d.Attribute("formalParameter") ?? "out"}")) +
                                   ((string?)e.Attribute("storage") is { } s && s != "none" ? " " + s : "");
        string Describe(XElement e) => e.Name.LocalName switch
        {
            "block" => $"{(string?)e.Attribute("typeName")}{((string?)e.Attribute("instanceName") is { Length: > 0 } i ? " " + i : "")}[{Sources(e)}]{Mods(e)}",
            "outVariable" => $"out {Child(e, "expression")?.Value}[{Sources(e)}]{Mods(e)}",
            "jump" => $"jump {(string?)e.Attribute("label")}[{Sources(e)}]",
            "label" => $"label {(string?)e.Attribute("label")}",
            "return" => $"return[{Sources(e)}]",
            "vendorElement" => $"{VendorKind(e)}[{Sources(e)}]",
            "comment" => "comment",
            _ => e.Name.LocalName + $"[{Sources(e)}]",
        };
        var ordered = items.Values.Where(e => e.Attribute("executionOrderId") is not null).OrderBy(e => int.Parse((string)e.Attribute("executionOrderId")!))
            .Select(e => $"{(string?)e.Attribute("executionOrderId")}:{Describe(e)}");
        var other = items.Values.Where(e => e.Attribute("executionOrderId") is null && e.Name.LocalName is not ("inVariable" or "comment" or "connector")).Select(Describe).OrderBy(s => s, StringComparer.Ordinal);
        return string.Join(" ", ordered.Concat(other));

        static XElement? Child(XElement e, string name) => e.Elements().FirstOrDefault(c => c.Name.LocalName == name);
        static string VendorKind(XElement e) =>
            e.Descendants().FirstOrDefault(d => d.Name.LocalName == "ElementType")?.Value is { Length: > 0 } kind ? kind
            : e.Descendants().FirstOrDefault(d => d.Name.LocalName == "alternativeText")?.Value.Trim() ?? "vendor";
    }

    // ---- probe 9: archive types of the CFC composer, selector and connection marks ------------------------------

    [XaeScratchE2eFact]
    public async Task Cfc_new_element_types()
    {
        await RunProbeAsync("cfc-types", async (session, ct) =>
        {
            var legacy = CfcBuilder.LegacyBuild;
            var shell = Fixture("cfc-elements.xml");
            var dut = await session.CreatePlcObjectAsync(Root, "ST_Pair", "Struct", new PlcObjectCreateOptions(), "probe", ct);
            Assert.True(dut.Succeeded, dut.Error);
            Assert.True((await session.WritePlcObjectCodeAsync(Root + "^ST_Pair", false, PairType, false, "probe", ct)).Succeeded);
            const string extra = "\tnB : INT;\r\n\tnY : INT;\r\n\tstIn : ST_Pair;\r\n\tstOut : ST_Pair;\r\n";
            string[] vars = ["bA", "bX", "bOut1"];

            Row("case", "server dry run (default options)", "server write", "bare setter", "stored", "item bound", "build", "export", "logic", "check all objects");
            var cases = new List<(string Pou, Func<CfcBuilder, List<CfcElement>> Items)>
            {
                // Composer: the texts are the member names and the type (variant A), with an empty output text (B), or the type first (C).
                ("PRG_CompA", b => Composer(b, ["a", "b", "ST_Pair"])),
                ("PRG_CompB", b => Composer(b, ["a", "b", "", "ST_Pair"])),
                ("PRG_CompC", b => Composer(b, ["ST_Pair", "a", "b"])),
                ("PRG_SelA", b => Selector(b, ["a", "b", "ST_Pair"])),
                ("PRG_SelB", b => Selector(b, ["", "a", "b", "ST_Pair"])),
                ("PRG_SelC", b => Selector(b, ["ST_Pair", "a", "b"])),
                ("PRG_Mark", b =>
                {
                    var input = b.Input("bA", 0, 0);
                    var source = b.SourceMark("m1", 100, 0);
                    var sink = b.SinkMark("m1", 0, 80);
                    var output = b.Output("bOut1", 100, 80);
                    return [input, source, sink, output, b.Connection(input.Out(), source.In()), b.Connection(sink.Out(), output.In())];
                }),
            };
            var exports = new Dictionary<string, string>();
            foreach (var (pou, makeItems) in cases)
            {
                await CreatePouAsync(pou, "CFC", vars, ct, extra);
                var initial = await RawReadAsync(Root + "^" + pou, ct);
                Save($"{pou}.default.xml", initial);
                var body = CfcBuilder.Body(shell, makeItems(new CfcBuilder(legacy)));
                var (_, export) = await TryBodyAsync(pou, pou, body, null, CfcLogic, ct);
                if (export is not null)
                    exports[pou] = export;
            }

            // XAE's own form: its export of each case imported again under a new name, and the stored element compared.
            Row("re-import of XAE's export", "import", "stored types", "element fields: sent", "element fields: XAE", "build");
            foreach (var (pou, export) in exports)
            {
                var copy = pou + "X";
                var file = Path.Combine(OutDir(), copy + ".import.xml");
                File.WriteAllText(file, export.Replace($"name=\"{pou}\"", $"name=\"{copy}\""));
                var imported = await session.ImportPlcObjectAsync(Root, file, "probe", ct);
                var stored = await TryRawReadAsync(Root + "^" + copy, ct);
                Save(copy + ".stored.xml", stored);
                var build = "-";
                if (stored is not null)
                {
                    await CallFromMainAsync(ct, copy);
                    var b = await BuildProbeAsync(ct);
                    build = b.Succeeded ? "ok" : "failed " + string.Join(" | ", b.Errors.Where(e => e.Severity == "Error").Select(e => e.Description));
                }
                var sent = File.Exists(Path.Combine(OutDir(), pou + ".sent.xml")) ? File.ReadAllText(Path.Combine(OutDir(), pou + ".sent.xml")) : "";
                Row(copy, imported.Succeeded ? "ok" : "failed: " + imported.Error, stored is null ? "-" : Safe(() => TypeNames(stored)),
                    Safe(() => NewElementFields(sent)), stored is null ? "-" : Safe(() => NewElementFields(stored)), build);
            }

            // CFCInOutPin: a box with a VAR_IN_OUT, created by XAE from a PLCopen import.
            var fb = await session.CreatePlcObjectAsync(Root, "FB_InOut", "Pou", new PlcObjectCreateOptions(PouType: "FunctionBlock", Language: "ST"), "probe", ct);
            Assert.True(fb.Succeeded, fb.Error);
            Assert.True((await session.WritePlcObjectCodeAsync(Root + "^FB_InOut", false, "FUNCTION_BLOCK FB_InOut\r\nVAR_IN_OUT\r\n\tnRef : INT;\r\nEND_VAR\r\n", false, "probe", ct)).Succeeded);
            Assert.True((await session.WritePlcObjectCodeAsync(Root + "^FB_InOut", true, "nRef := nRef + 1;\r\n", false, "probe", ct)).Succeeded);
            var items =
                $"<inVariable localId=\"1\">{PlcOpen.Pos(0, 0)}<connectionPointOut /><expression>nB</expression></inVariable>" +
                $"<block localId=\"2\" typeName=\"FB_InOut\" instanceName=\"fbIo\" executionOrderId=\"0\">{PlcOpen.Pos(100, 0)}<inputVariables /><inOutVariables>" +
                "<variable formalParameter=\"nRef\"><connectionPointIn><connection refLocalId=\"1\" /></connectionPointIn><connectionPointOut /></variable></inOutVariables><outputVariables /></block>";
            var inout = PlcOpen.Program("PRG_InOut", vars, "<ST><xhtml xmlns=\"http://www.w3.org/1999/xhtml\" /></ST><addData><data name=\"http://www.3s-software.com/plcopenxml/cfc\" handleUnknown=\"implementation\"><CFC>" + items + "</CFC></data></addData>",
                PlcOpen.Var("nB", "INT") + PlcOpen.Var("fbIo", "FB_InOut"));
            var inoutFile = Path.Combine(OutDir(), "PRG_InOut.import.xml");
            File.WriteAllText(inoutFile, PlcOpen.Project(inout));
            var inoutImport = await session.ImportPlcObjectAsync(Root, inoutFile, "probe", ct);
            var inoutStored = await TryRawReadAsync(Root + "^PRG_InOut", ct);
            Save("PRG_InOut.stored.xml", inoutStored);
            var inoutBuild = "-";
            if (inoutStored is not null)
            {
                await CallFromMainAsync(ct, "PRG_InOut");
                var b = await BuildProbeAsync(ct);
                inoutBuild = b.Succeeded ? "ok" : "failed " + CompilerLines(await BuildOutputErrorsAsync(ct));
                // The stored body written back through the server: the catalog must know every type it names.
                var identity = await session.WritePlcObjectCodeAsync(Root + "^PRG_InOut", true, _ => inoutStored, new PlcCodeWriteOptions(DryRun: true), "probe", ct);
                Log("PRG_InOut identity dry run: " + Verdict(identity));
            }
            Row("PRG_InOut (PLCopen import)", inoutImport.Succeeded ? "ok" : "failed: " + inoutImport.Error, inoutStored is null ? "-" : TypeNames(inoutStored), "-",
                inoutStored is null ? "-" : Safe(() => string.Join(",", XElement.Parse(inoutStored).Descendants("Type").Where(t => (string?)t.Attribute("n") == "CFCInOutPin").Select(t => t.Value))), inoutBuild);
        });

        static List<CfcElement> Composer(CfcBuilder b, string[] texts)
        {
            var a = b.Input("bA", 0, 0);
            var n = b.Input("nB", 0, 40);
            var composer = b.Composer(["a", "b"], texts, 100, 0);
            var output = b.Output("stOut", 250, 0);
            return [a, n, composer, output, b.Connection(a.Out(), composer.In(0)), b.Connection(n.Out(), composer.In(1)), b.Connection(composer.Out(), output.In())];
        }

        static List<CfcElement> Selector(CfcBuilder b, string[] texts)
        {
            var input = b.Input("stIn", 0, 0);
            var selector = b.Selector(["a", "b"], texts, 100, 0);
            var x = b.Output("bX", 250, 0);
            var y = b.Output("nY", 250, 40);
            return [input, selector, x, y, b.Connection(input.Out(), selector.In()), b.Connection(selector.Out(0), x.In()), b.Connection(selector.Out(1), y.In())];
        }
    }

    /// <summary>The field names of the first composer, selector or connection mark in a body, in stored order.</summary>
    private static string NewElementFields(string body)
    {
        if (body.Length == 0) return "-";
        var element = XElement.Parse(body).Descendants("o").FirstOrDefault(o =>
            (string?)o.Attribute("t") is "CFCComposerElement" or "CFCSelectorElement" or "CFCSourceConnectionMark" or "CFCSinkConnectionMark");
        if (element is null) return "(none)";
        return (string)element.Attribute("t")! + ": " + string.Join(",", element.Elements().Select(e =>
        {
            var name = (string?)e.Attribute("n") ?? "?";
            if (name == "Texts")
                return "Texts[" + string.Join("|", e.Descendants("v").Where(v => (string?)v.Attribute("n") == "Text").Select(v => v.Value.Trim('"'))) + "]";
            return name + ((string?)e.Attribute("t") is { } t ? ":" + t : "");
        }));
    }

    // ---- probe 10: XAE's reaction to changes of a compiling CFC body ----------------------------------------------

    [XaeScratchE2eFact]
    public async Task Cfc_reactions()
    {
        await RunProbeAsync("cfc-reactions", async (session, ct) =>
        {
            const string pou = "PRG_CfcReact";
            var legacy = CfcBuilder.LegacyBuild;
            string[] vars = ["bA", "bB", "bC", "bD", "bOut1", "bOut2", "bOut3", "bQ"];
            var dut = await session.CreatePlcObjectAsync(Root, "ST_Pair", "Struct", new PlcObjectCreateOptions(), "probe", ct);
            Assert.True(dut.Succeeded, dut.Error);
            Assert.True((await session.WritePlcObjectCodeAsync(Root + "^ST_Pair", false, PairType, false, "probe", ct)).Succeeded);
            await CreatePouAsync(pou, "CFC", vars, ct, "\tfbT : TON;\r\n\ttEt : TIME;\r\n\tnB : INT;\r\n\tstOut : ST_Pair;\r\n");
            Save("default.xml", await RawReadAsync(Root + "^" + pou, ct));

            // bOut1 := bA AND bB; fbT(IN := bC, PT := T#1S); bQ := fbT.Q; tEt := fbT.ET. Connections last.
            var b = new CfcBuilder(legacy);
            var inA = b.Input("bA", 0, 0);
            var inB = b.Input("bB", 0, 40);
            var inC = b.Input("bC", 0, 120);
            var inPt = b.Input("T#1S", 0, 160);
            var and = b.Box("AND", "", ["", ""], [""], "Operator", 100, 0);
            var out1 = b.Output("bOut1", 250, 0);
            var ton = b.Box("TON", "fbT", ["IN", "PT"], ["Q", "ET"], "FunctionBlock", 100, 120);
            var outQ = b.Output("bQ", 250, 120);
            var outEt = b.Output("tEt", 250, 160);
            var elements = new List<CfcElement>
            {
                inA, inB, inC, inPt, and, out1, ton, outQ, outEt,
                b.Connection(inA.Out(), and.In(0)), b.Connection(inB.Out(), and.In(1)), b.Connection(and.Out(), out1.In()),
                b.Connection(inC.Out(), ton.In(0)), b.Connection(inPt.Out(), ton.In(1)), b.Connection(ton.Out(0), outQ.In()), b.Connection(ton.Out(1), outEt.In()),
            };
            var shell = Fixture("cfc-elements.xml");
            var sent = CfcBuilder.Body(shell, elements);
            Row("base", "server dry run (default options)", "server write", "bare setter", "stored", "item bound", "build", "export", "logic", "check all objects");
            var (baseline, baseExport) = await TryBodyAsync(pou, "base", sent, null, CfcLogic, ct);
            var baseLogic = baseExport is null ? "" : CfcLogic(baseExport, pou);
            Log("base logic: " + baseLogic);
            Log("base stored as sent: " + (baseline == sent));
            var next = 1000L;
            CfcElement Fresh(Func<CfcBuilder, CfcElement> make) => make(new CfcBuilder(legacy, next += 100));

            string AddItems(string body, params CfcElement[] add) => CfcEdit(body, root => { foreach (var e in add) CfcItems(root).Add(XElement.Parse(e.Xml)); });

            var mutations = new List<BodyMutation>
            {
                new("identity", s => s),
                new("add-element", s => AddItems(s, Fresh(x => x.Input("bD", 0, 240)))),
                new("add-element-and-connection", s =>
                {
                    var output = Fresh(x => x.Output("bOut2", 250, 40));
                    return AddItems(s, output, Fresh(x => x.Connection(and.Out(), output.In())));
                }),
                new("remove-connection", s => CfcEdit(s, root => CfcItems(root).Elements("o").First(o => CfcField(o, "DestPinId") == $"{and.In(1)}L").Remove())),
                new("duplicate-id", s => CfcEdit(s, root =>
                    // The text of input bB takes the Id of input bA's element.
                    CfcById(root, inB.Id + 2).Elements("v").First(v => (string?)v.Attribute("n") == "Id").Value = $"{inA.Id}L")),
                new("id-above-max", s => AddItems(s, new CfcBuilder(legacy, 900000).Input("bD", 0, 240))),
                new("pin-and-text-bounds-nonzero", s => CfcEdit(s, root =>
                {
                    SetBounds(CfcById(root, and.In(0)), "\"10, 10, 5, 5\"");
                    SetBounds(CfcById(root, inA.Id + 2), "\"3, 4, 20, 10\"");
                })),
                new("texts-one-short", s => CfcEdit(s, root => CfcTexts(CfcById(root, ton.Id)).Elements("o").Last().Remove())),
                new("texts-one-long", s => CfcEdit(s, root =>
                {
                    var texts = CfcTexts(CfcById(root, ton.Id));
                    var copy = new XElement(texts.Elements("o").Last());
                    copy.Elements("v").First(v => (string?)v.Attribute("n") == "Id").Value = "950000L";
                    texts.Add(copy);
                })),
                // Execution order: the output bOut1 before the AND that feeds it, and the TON before the AND.
                new("reorder-output-before-box", s => CfcEdit(s, root =>
                {
                    var output = CfcById(root, out1.Id);
                    output.Remove();
                    CfcById(root, and.Id).AddBeforeSelf(output);
                })),
                new("reorder-boxes", s => CfcEdit(s, root =>
                {
                    var box = CfcById(root, ton.Id);
                    box.Remove();
                    CfcById(root, and.Id).AddBeforeSelf(box);
                })),
                new("instance-not-declared", s => CfcEdit(s, root => CfcTexts(CfcById(root, ton.Id)).Elements("o").Last().Elements("v").First(v => (string?)v.Attribute("n") == "Text").Value = "\"fbUndeclared\"")),
                new("box-type-unknown", s => CfcEdit(s, root =>
                {
                    var texts = CfcTexts(CfcById(root, ton.Id)).Elements("o").ToList();
                    texts[^2].Elements("v").First(v => (string?)v.Attribute("n") == "Text").Value = "\"FB_DoesNotExist\"";
                })),
                new("archive-type-unknown", s => CfcEdit(s, root =>
                {
                    var element = CfcById(root, inA.Id);
                    element.SetAttributeValue("t", "CFCProbeElement");
                }, keepUnknown: "{00000000-0000-0000-0000-00000000c0de}")),
                new("overlapping-elements", s => CfcEdit(s, root => SetBounds(CfcById(root, inB.Id), CfcField(CfcById(root, inA.Id), "Bounds")!))),
                new("jump-label-return", s =>
                {
                    var bx = new CfcBuilder(legacy, 960000);
                    var cond = bx.Input("bD", 0, 240);
                    var jump = bx.Jump("lblEnd", 100, 240);
                    var label = bx.Label("lblEnd", 0, 320);
                    var retIn = bx.Input("bD", 0, 360);
                    var ret = bx.Return(100, 360);
                    return CfcEdit(s, root =>
                    {
                        var list = CfcItems(root);
                        // Jump first in execution order, label and return after the outputs.
                        CfcById(root, inA.Id).AddBeforeSelf(XElement.Parse(cond.Xml), XElement.Parse(jump.Xml));
                        CfcById(root, outEt.Id).AddAfterSelf(XElement.Parse(label.Xml), XElement.Parse(retIn.Xml), XElement.Parse(ret.Xml));
                        list.Add(XElement.Parse(bx.Connection(cond.Out(), jump.In()).Xml), XElement.Parse(bx.Connection(retIn.Out(), ret.In()).Xml));
                    });
                }),
                new("composer-added", s =>
                {
                    var bx = new CfcBuilder(legacy, 970000);
                    var a = bx.Input("bD", 0, 440);
                    var n = bx.Input("nB", 0, 480);
                    var composer = bx.Composer(["a", "b"], ["a", "b", "ST_Pair"], 100, 440);
                    var output = bx.Output("stOut", 250, 440);
                    return AddItems(s, a, n, composer, output, bx.Connection(a.Out(), composer.In(0)), bx.Connection(n.Out(), composer.In(1)), bx.Connection(composer.Out(), output.In()));
                }),
                new("selector-added", s =>
                {
                    // The selector's texts are the type first, then the members (probe 9).
                    var bx = new CfcBuilder(legacy, 975000);
                    var input = bx.Input("stOut", 0, 560);
                    var selector = bx.Selector(["a", "b"], ["ST_Pair", "a", "b"], 100, 560);
                    var x = bx.Output("bOut3", 250, 560);
                    var y = bx.Output("nB", 250, 600);
                    return AddItems(s, input, selector, x, y, bx.Connection(input.Out(), selector.In()), bx.Connection(selector.Out(0), x.In()), bx.Connection(selector.Out(1), y.In()));
                }),
                new("connection-marks-added", s =>
                {
                    var bx = new CfcBuilder(legacy, 980000);
                    var source = bx.SourceMark("m1", 350, 0);
                    var sink = bx.SinkMark("m1", 0, 520);
                    var output = bx.Output("bOut3", 100, 520);
                    return AddItems(s, source, sink, output, bx.Connection(and.Out(), source.In()), bx.Connection(sink.Out(), output.In()));
                }),
            };
            await ReactionRowsAsync(pou, baseline, baseLogic, mutations, CfcLogic, ct);
        });

        static void SetBounds(XElement o, string value) => o.Elements("v").First(v => (string?)v.Attribute("n") == "Bounds").Value = value;
    }

    private static XElement CfcItems(XElement root) =>
        root.Element("XmlArchive")!.Element("Data")!.Element("o")!.Elements("o").First(e => (string?)e.Attribute("n") == "Items").Elements("l2").First();

    private static XElement CfcById(XElement root, long id) =>
        root.Element("XmlArchive")!.Element("Data")!.Descendants("o").First(o => o.Elements("v").Any(v => (string?)v.Attribute("n") == "Id" && v.Value == $"{id}L"));

    private static string? CfcField(XElement o, string name) => o.Elements("v").FirstOrDefault(v => (string?)v.Attribute("n") == name)?.Value;

    private static XElement CfcTexts(XElement box) => box.Elements("o").First(e => (string?)e.Attribute("n") == "Texts").Elements("l2").First();

    /// <summary>Edits a CFC body and rebuilds its TypeList; <paramref name="keepUnknown"/> is the GUID for a type no catalog knows.</summary>
    private static string CfcEdit(string body, Action<XElement> change, string? keepUnknown = null)
    {
        var root = GraphicalXml.Parse(body);
        change(root);
        CfcBuilder.RebuildTypeList(root);
        if (keepUnknown is not null)
        {
            foreach (var type in root.Element("XmlArchive")!.Element("TypeList")!.Elements("Type").Where(t => t.Value == "{00000000-0000-0000-0000-000000000000}"))
                type.Value = keepUnknown;
        }
        return GraphicalXml.Serialize(root);
    }

    // ---- probe 11: XAE's reaction to structural changes of an SFC chart -------------------------------------------

    /// <summary>
    /// The chart in XAE's PLCopen export: each element in document order with its predecessors. Steps show their
    /// name (* for the initial step), transitions their condition, jumps their target, actions qualifier, time and name.
    /// </summary>
    private static string SfcLogic(string export, string pou)
    {
        var doc = XDocument.Parse(export);
        var body = doc.Descendants().FirstOrDefault(p => p.Name.LocalName == "pou" && (string?)p.Attribute("name") == pou)?.Elements().FirstOrDefault(e => e.Name.LocalName == "body");
        var sfc = body?.Elements().FirstOrDefault(e => e.Name.LocalName == "SFC");
        if (sfc is null) return "";
        var items = sfc.Elements().Where(e => e.Attribute("localId") is not null).ToDictionary(e => (string)e.Attribute("localId")!);
        string Label(XElement e) => e.Name.LocalName switch
        {
            "step" => $"S:{(string?)e.Attribute("name")}{((string?)e.Attribute("initialStep") == "true" ? "*" : "")}",
            "transition" => "T:" + (e.Descendants().FirstOrDefault(d => d.Name.LocalName == "condition")?.Descendants().FirstOrDefault(d => d.Name.LocalName == "connection") is { } c
                && items.TryGetValue((string?)c.Attribute("refLocalId") ?? "", out var cond) ? cond.Descendants().FirstOrDefault(d => d.Name.LocalName == "expression")?.Value
                : e.Descendants().FirstOrDefault(d => d.Name.LocalName is "ST" or "inline")?.Value.Trim() ?? "?"),
            "jumpStep" => "J:" + (string?)e.Attribute("targetName"),
            "selectionDivergence" => "altDiv",
            "selectionConvergence" => "altConv",
            "simultaneousDivergence" => "parDiv",
            "simultaneousConvergence" => "parConv",
            "actionBlock" => "A:" + string.Join("+", e.Elements().Where(a => a.Name.LocalName == "action").Select(a =>
                $"{(string?)a.Attribute("qualifier")}{((string?)a.Attribute("duration") is { } d ? " " + d : "")} {(string?)a.Elements().FirstOrDefault(r => r.Name.LocalName == "reference")?.Attribute("name")}")),
            _ => e.Name.LocalName,
        };
        var parts = new List<string>();
        foreach (var e in items.Values.Where(e => e.Name.LocalName != "inVariable"))
        {
            var from = e.Elements().Where(c => c.Name.LocalName == "connectionPointIn").SelectMany(c => c.Elements().Where(x => x.Name.LocalName == "connection"))
                .Select(c => items.TryGetValue((string?)c.Attribute("refLocalId") ?? "", out var p) ? Label(p) : "?").ToList();
            parts.Add(Label(e) + (from.Count > 0 ? "<-" + string.Join("|", from) : ""));
        }
        return string.Join(" ", parts);
    }

    [XaeScratchE2eFact]
    public async Task Sfc_reactions()
    {
        await RunProbeAsync("sfc-reactions", async (session, ct) =>
        {
            string[] vars = ["bA", "bB", "bC", "bD", "bOut1", "bOut2", "bOut3"];
            const string extra = "\tfbT : TON;\r\n\ttEt : TIME;\r\n";
            var chain = Fixture("sfc-step-transition-jump.xml");
            var alternative = Fixture("sfc-alternative-branch.xml");
            var parallel = Fixture("sfc-parallel-branch.xml");
            var withAction = Fixture("sfc-action-association.xml");
            Log("list typing kept by an empty edit: " + (SfcEdit.Apply(chain, _ => { }) == GraphicalXml.Serialize(GraphicalXml.Parse(chain))) +
                ", " + (SfcEdit.Apply(alternative, _ => { }) == GraphicalXml.Serialize(GraphicalXml.Parse(alternative))) +
                ", " + (SfcEdit.Apply(parallel, _ => { }) == GraphicalXml.Serialize(GraphicalXml.Parse(parallel))));

            // The chain: Init*, T(bA), Run, T(bB), jump Init.
            const string pou = "PRG_SfcReact";
            await CreatePouAsync(pou, "SFC", vars, ct, extra);
            Save("default.xml", await RawReadAsync(Root + "^" + pou, ct));
            Row("base", "server dry run (default options)", "server write", "bare setter", "stored", "item bound", "build", "export", "logic", "check all objects");
            var (baseline, baseExport) = await TryBodyAsync(pou, "base-chain", chain, null, SfcLogic, ct);
            var baseLogic = baseExport is null ? "" : SfcLogic(baseExport, pou);
            Log("chain base logic: " + baseLogic);

            var mutations = new List<BodyMutation>
            {
                new("identity", s => s),
                new("add-step-transition-after-step", s => SfcEdit.Apply(s, root =>
                {
                    var top = SfcEdit.Top(root);
                    var next = SfcEdit.MaxId(root) + 1;
                    var segment = SfcEdit.IdOf(SfcEdit.RootSegment(root));
                    var transition = SfcEdit.Clone(top[1], ref next, segment);
                    SfcEdit.SetAttribute(transition, SfcEdit.NameAttribute, "\"bC\"");
                    var step = SfcEdit.Clone(top[2], ref next, segment);
                    SfcEdit.SetAttribute(step, SfcEdit.NameAttribute, "\"Run2\"");
                    top[2].AddAfterSelf(transition, step);
                })),
                new("add-alternative-branch", s => SfcEdit.Apply(s, root =>
                {
                    // Run is followed by an alternative branch: [T(bB)] or [T(bC), Run3, T(bD)], then the jump.
                    var top = SfcEdit.Top(root);
                    var next = SfcEdit.MaxId(root) + 1;
                    var template = GraphicalXml.Parse(alternative);
                    SfcEdit.Explicit(template);
                    var branch = SfcEdit.Clone(SfcEdit.Top(template).First(e => SfcEdit.TypeOf(e) == "SFCBranch"), ref next, SfcEdit.IdOf(SfcEdit.RootSegment(root)));
                    var segments = SfcEdit.List(branch).Elements("o").ToList();
                    var left = SfcEdit.List(segments[0]);
                    var right = SfcEdit.List(segments[1]);
                    left.RemoveNodes();
                    right.RemoveNodes();
                    left.Add(Into(SfcEdit.Clone(top[3], ref next, 0), segments[0]));
                    right.Add(Into(Named(SfcEdit.Clone(top[1], ref next, 0), "bC"), segments[1]), Into(Named(SfcEdit.Clone(top[2], ref next, 0), "Run3"), segments[1]),
                        Into(Named(SfcEdit.Clone(top[3], ref next, 0), "bD"), segments[1]));
                    top[3].ReplaceWith(branch);
                })),
                new("add-parallel-branch", s => SfcEdit.Apply(s, root =>
                {
                    // T(bA) is followed by a parallel branch [Run] and [Run4], then T(bB).
                    var top = SfcEdit.Top(root);
                    var next = SfcEdit.MaxId(root) + 1;
                    var template = GraphicalXml.Parse(parallel);
                    SfcEdit.Explicit(template);
                    var branch = SfcEdit.Clone(SfcEdit.Top(template).First(e => SfcEdit.TypeOf(e) == "SFCBranch"), ref next, SfcEdit.IdOf(SfcEdit.RootSegment(root)));
                    var segments = SfcEdit.List(branch).Elements("o").ToList();
                    var left = SfcEdit.List(segments[0]);
                    var right = SfcEdit.List(segments[1]);
                    left.RemoveNodes();
                    right.RemoveNodes();
                    var run = top[2];
                    run.Remove();
                    left.Add(Into(run, segments[0]));
                    right.Add(Into(Named(SfcEdit.Clone(run, ref next, 0), "Run4"), segments[1]));
                    top[1].AddAfterSelf(branch);
                })),
                new("delete-step-and-transition", s => SfcEdit.Apply(s, root =>
                {
                    var top = SfcEdit.Top(root);
                    top[2].Remove();
                    top[3].Remove();
                })),
                new("rename-step-and-jump", s => SfcEdit.Apply(s, root =>
                {
                    SfcEdit.SetAttribute(SfcEdit.Named(root, "SFCStep", "Init"), SfcEdit.NameAttribute, "\"Start\"");
                    SfcEdit.SetAttribute(SfcEdit.Named(root, "SFCJump", "Init"), SfcEdit.NameAttribute, "\"Start\"");
                })),
                new("rename-step-only", s => SfcEdit.Apply(s, root => SfcEdit.SetAttribute(SfcEdit.Named(root, "SFCStep", "Init"), SfcEdit.NameAttribute, "\"Start\""))),
                new("change-initial-step", s => SfcEdit.Apply(s, root =>
                {
                    SfcEdit.SetAttribute(SfcEdit.Named(root, "SFCStep", "Init"), SfcEdit.InitStepAttribute, "\"FALSE\"");
                    SfcEdit.SetAttribute(SfcEdit.Named(root, "SFCStep", "Run"), SfcEdit.InitStepAttribute, "\"TRUE\"");
                })),
                new("two-initial-steps", s => SfcEdit.Apply(s, root => SfcEdit.SetAttribute(SfcEdit.Named(root, "SFCStep", "Run"), SfcEdit.InitStepAttribute, "\"TRUE\""))),
                new("no-initial-step", s => SfcEdit.Apply(s, root => SfcEdit.SetAttribute(SfcEdit.Named(root, "SFCStep", "Init"), SfcEdit.InitStepAttribute, "\"FALSE\""))),
                new("empty-transition-condition", s => SfcEdit.Apply(s, root => SfcEdit.SetAttribute(SfcEdit.Named(root, "SFCTransition", "bA"), SfcEdit.NameAttribute, "\"\""))),
                new("jump-to-missing-step", s => SfcEdit.Apply(s, root => SfcEdit.SetAttribute(SfcEdit.Named(root, "SFCJump", "Init"), SfcEdit.NameAttribute, "\"Nowhere\""))),
                new("two-steps-in-a-row", s => SfcEdit.Apply(s, root =>
                {
                    var top = SfcEdit.Top(root);
                    var next = SfcEdit.MaxId(root) + 1;
                    top[2].AddAfterSelf(Named(SfcEdit.Clone(top[2], ref next, SfcEdit.IdOf(SfcEdit.RootSegment(root))), "Run5"));
                })),
            };
            await ReactionRowsAsync(pou, baseline, baseLogic, mutations, SfcLogic, ct);

            // Action associations: Init has N ActRun; a second association with a time qualifier is added.
            const string actionPou = "PRG_SfcAct";
            await CreatePouAsync(actionPou, "SFC", vars, ct, extra);
            foreach (var action in new[] { "ActRun", "ActTwo" })
            {
                var created = await session.CreatePlcObjectAsync(Root + "^" + actionPou, action, "Action", new PlcObjectCreateOptions(Language: "ST"), "probe", ct);
                Assert.True(created.Succeeded, created.Error);
                Assert.True((await session.WritePlcObjectCodeAsync(Root + "^" + actionPou + "^" + action, true, $"bOut{(action == "ActRun" ? 1 : 2)} := TRUE;\r\n", false, "probe", ct)).Succeeded);
            }
            Row("base", "server dry run (default options)", "server write", "bare setter", "stored", "item bound", "build", "export", "logic", "check all objects");
            var (actionBase, actionExport) = await TryBodyAsync(actionPou, "base-action", withAction, null, SfcLogic, ct);
            var actionLogic = actionExport is null ? "" : SfcLogic(actionExport, actionPou);
            BodyMutation AddAssociation(string name, string qualifier) => new(name, s => SfcEdit.Apply(s, root =>
            {
                var init = SfcEdit.Named(root, "SFCStep", "Init");
                var existing = SfcEdit.List(init).Elements("o").First();
                var next = SfcEdit.MaxId(root) + 1;
                var copy = SfcEdit.Clone(existing, ref next, SfcEdit.IdOf(init));
                SfcEdit.SetAttribute(copy, SfcEdit.NameAttribute, "\"ActTwo\"");
                SfcEdit.SetAttribute(copy, SfcEdit.QualifierAttribute, qualifier);
                existing.AddAfterSelf(copy);
            }));
            await ReactionRowsAsync(actionPou, actionBase, actionLogic,
            [
                AddAssociation("add-action-N", "\"N\""),
                AddAssociation("add-action-L-comma-time", "\"L, T#2S\""),
                AddAssociation("add-action-L-space-time", "\"L T#2S\""),
                AddAssociation("add-action-L-no-time", "\"L\""),
                AddAssociation("add-action-unknown-qualifier", "\"Q\""),
                new("action-unknown-name", s => SfcEdit.Apply(s, root =>
                    SfcEdit.SetAttribute(SfcEdit.List(SfcEdit.Named(root, "SFCStep", "Init")).Elements("o").First(), SfcEdit.NameAttribute, "\"ActMissing\""))),
            ], SfcLogic, ct);

            // XAE's own form of a timed qualifier: a PLCopen import with qualifier L and a duration.
            var step = $"<step localId=\"1\" name=\"Init\" initialStep=\"true\">{PlcOpen.Pos(0, 40)}<connectionPointIn /><connectionPointOut formalParameter=\"sfc\" /></step>" +
                       $"<actionBlock localId=\"2\">{PlcOpen.Pos(100, 40)}<connectionPointIn><connection refLocalId=\"1\" /></connectionPointIn>" +
                       "<action localId=\"0\" qualifier=\"L\" duration=\"T#2S\"><relPosition x=\"0\" y=\"0\" /><reference name=\"ActRun\" /></action></actionBlock>" +
                       $"<inVariable localId=\"103\">{PlcOpen.Pos(-60, 120)}<connectionPointOut /><expression>bA</expression></inVariable>" +
                       $"<transition localId=\"3\">{PlcOpen.Pos(0, 120)}<connectionPointIn><connection refLocalId=\"1\" /></connectionPointIn><condition><connectionPointIn><connection refLocalId=\"103\" /></connectionPointIn></condition></transition>" +
                       $"<jumpStep localId=\"4\" targetName=\"Init\">{PlcOpen.Pos(0, 160)}<connectionPointIn><connection refLocalId=\"3\" /></connectionPointIn></jumpStep>";
            var xml = PlcOpen.Program("PRG_SfcTimed", vars, "<SFC>" + step + "</SFC>", PlcOpen.Var("fbT", "TON") + PlcOpen.Var("tEt", "TIME"))
                .Replace("<body><SFC>", "<actions><action name=\"ActRun\"><body><ST><xhtml xmlns=\"http://www.w3.org/1999/xhtml\">bOut1 := TRUE;</xhtml></ST></body></action></actions><body><SFC>");
            var file = Path.Combine(OutDir(), "PRG_SfcTimed.import.xml");
            File.WriteAllText(file, PlcOpen.Project(xml));
            var imported = await session.ImportPlcObjectAsync(Root, file, "probe", ct);
            var stored = await TryRawReadAsync(Root + "^PRG_SfcTimed", ct);
            Save("PRG_SfcTimed.stored.xml", stored);
            var qualifiers = stored is null ? "-" : Safe(() => string.Join(", ", GraphicalXml.Parse(stored).Descendants("o")
                .Where(o => SfcEdit.TypeOf(o) == "SFCActionAssociation").Select(o => SfcEdit.Attribute(o, SfcEdit.QualifierAttribute) ?? "?")));
            var timedBuild = "-";
            if (stored is not null)
            {
                await CallFromMainAsync(ct, "PRG_SfcTimed");
                var build = await BuildProbeAsync(ct);
                timedBuild = build.Succeeded ? "ok" : "failed " + CompilerLines(await BuildOutputErrorsAsync(ct));
            }
            Row("PLCopen import: qualifier L, duration T#2S", imported.Succeeded ? "ok" : "failed: " + imported.Error, "stored qualifier: " + qualifiers, timedBuild);
        });

        // A clone moved into a segment: its IdParent is the segment's Id.
        static XElement Into(XElement element, XElement container)
        {
            SfcEdit.Reparent(element, container);
            return element;
        }

        static XElement Named(XElement element, string name)
        {
            SfcEdit.SetAttribute(element, SfcEdit.NameAttribute, $"\"{name}\"");
            return element;
        }
    }
}
