using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Automation;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Source;
using Xunit;
using Xunit.Abstractions;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// Probes that record how XAE treats graphical bodies (plan WP B; results in docs/GRAPHICAL_PROBES.md). Each probe
/// launches its own hidden XAE (TWINCAT_E2E=1; TWINCAT_E2E_PROGID picks the shell), works in a new scratch solution
/// under %LOCALAPPDATA%\TwinCatMcp\plc-scratch\hardening-probes and deletes it afterwards. TWINCAT_E2E_TCVERSION
/// (for example 3.1.4024.22) pins the TwinCAT build of the scratch project. Results go to TWINCAT_PROBE_OUT (default
/// %TEMP%\TwinCatMcp-graphical-probes), one folder per shell, build and probe: results.tsv, log.txt and the bodies
/// and PLCopen exports. The probes record; they assert only what they need to continue. No activation, download or
/// login. A modal dialog is recorded with its title and ends the probe's own XAE by its process id.
/// </summary>
public sealed partial class GraphicalProbeE2eTests : IAsyncLifetime
{
    private const string Root = "TIPC^Plc1^Plc1 Project";
    private static readonly XNamespace Tc6 = "http://www.plcopen.org/xml/tc6_0200";

    private readonly StaThreadDispatcher _dispatcher = new();
    private readonly ITestOutputHelper _output;
    private readonly string _scratch = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "plc-scratch",
        Environment.GetEnvironmentVariable("TWINCAT_PROBE_SCRATCH") is { Length: > 0 } scratch ? scratch : "hardening-probes", $"p-{Guid.NewGuid():N}"[..10]);
    private readonly string _out;
    private readonly StringBuilder _log = new();
    private readonly List<string> _rows = [];
    private XaeShellSession? _session;
    private string _probe = "probe";
    private int _solutions;

    public GraphicalProbeE2eTests(ITestOutputHelper output)
    {
        _output = output;
        _out = Environment.GetEnvironmentVariable("TWINCAT_PROBE_OUT") is { Length: > 0 } o ? o : Path.Combine(Path.GetTempPath(), "TwinCatMcp-graphical-probes");
    }

    public Task InitializeAsync()
    {
        _session = new XaeShellSession(_dispatcher, Options.Create(new AutomationOptions { ShowIde = false, DteProgId = Environment.GetEnvironmentVariable("TWINCAT_E2E_PROGID"), PlcBackupRoot = Path.Combine(_scratch, "backups") }),
            NullLogger<XaeShellSession>.Instance);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_session is not null)
        {
            try { await _session.DisposeAsync(); } catch (Exception ex) { Log("dispose: " + ex.Message); }
        }
        _dispatcher.Dispose();
        Flush();
        for (var attempt = 0; attempt < 10 && Directory.Exists(_scratch); attempt++)
        {
            try { Directory.Delete(_scratch, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(1000); }
        }
    }

    // ---- probe 1: flag bits written in each position, read through XAE's PLCopen export and its compiler ----------

    private static readonly int[] FlagValues = [1, 2, 3, 4, 8, 16, 32, 64];

    private static readonly string[] Positions =
        ["operand", "inputFlags", "boxNode", "assignNode", "coil", "fbOutputOperand", "fbInputFlags"];

    [XaeScratchE2eFact]
    public async Task Flag_bits_in_each_position()
    {
        await RunProbeAsync("flags", async (session, ct) =>
        {
            Row("lang", "value", "position", "write", "stored flag", "export (this network)", "build errors");
            var vars = new List<string>();
            for (var p = 1; p <= Positions.Length; p++)
                vars.AddRange([$"bA{p}", $"bB{p}", $"bOut{p}"]);
            const string extra = "\tfbT6 : TON;\r\n\tfbT7 : TON;\r\n\ttEt6 : TIME;\r\n\ttEt7 : TIME;\r\n";
            await CreatePouAsync("PRG_FlagFbd", "FBD", vars, ct, extra);
            await CreatePouAsync("PRG_FlagLd", "LD", vars, ct, extra);
            await CallFromMainAsync(ct, "PRG_FlagFbd", "PRG_FlagLd");
            foreach (var (lang, mode) in new[] { ("FBD", "Fbd"), ("LD", "Ld") })
            {
                var name = "PRG_Flag" + mode;
                foreach (var value in FlagValues)
                {
                    var b = new NwlBuilder();
                    var body = NwlBuilder.Body(mode, Enumerable.Range(1, Positions.Length).Select(p => FlagNetwork(b, p, value)));
                    var write = await session.WritePlcObjectCodeAsync(Root + "^" + name, true, body, false, "probe", ct);
                    var stored = await RawReadAsync(Root + "^" + name, ct) ?? "";
                    Save($"{mode}-{value}.stored.xml", stored);
                    var build = await BuildProbeAsync(ct);
                    if (!build.Succeeded)
                        Log($"{lang} {value} compiler: {CompilerLines(await BuildOutputErrorsAsync(ct))}");
                    var export = await ExportAsync(name, $"{mode}-{value}", ct);
                    var networks = export is null ? [] : ExportNetworks(export, name);
                    for (var p = 1; p <= Positions.Length; p++)
                    {
                        var errors = build.Errors.Where(e => e.Severity == "Error" && (e.Description.Contains($"bOut{p}") || e.Description.Contains($"bA{p}") || e.Description.Contains($"fbT{p}") || e.Description.Contains($"tEt{p}"))).Select(e => e.Description);
                        Row(lang, value.ToString(), Positions[p - 1],
                            write.Succeeded ? $"ok ({write.StoredState})" : $"failed: {write.Error}",
                            StoredFlag(stored, p) ?? "?",
                            networks.TryGetValue(p, out var sig) ? sig : "(missing)",
                            string.Join(" | ", errors));
                    }
                    Log($"{lang} {value}: write={write.Succeeded} {write.StoredState} build {(build.Succeeded ? "ok" : "failed")} errors={build.ErrorCount}; check all objects: {await CheckAsync(ct)};{string.Join(" | ", build.Errors.Select(e => $"{e.Description} ({e.FileName}:{e.Line})"))}");
                }
                // Leave this POU with no flags, so its errors do not mix with the next language's.
                var clean = new NwlBuilder();
                await session.WritePlcObjectCodeAsync(Root + "^" + name, true, NwlBuilder.Body(mode, Enumerable.Range(1, Positions.Length).Select(p => FlagNetwork(clean, p, 0))), false, "probe", ct);
            }
        });
    }

    /// <summary>One network per position; the flag value <paramref name="v"/> goes into position <paramref name="p"/>.</summary>
    private static string FlagNetwork(NwlBuilder b, int p, int v)
    {
        string a = $"bA{p}", bb = $"bB{p}", o = $"bOut{p}";
        return p switch
        {
            1 => b.Network(b.Assign([(o, 0)], b.Operator("AND", "And", [b.Operand(a, v), b.Operand(bb)], [0, 0]))),
            2 => b.Network(b.Assign([(o, 0)], b.Operator("AND", "And", [b.Operand(a), b.Operand(bb)], [v, 0]))),
            3 => b.Network(b.Assign([(o, 0)], b.Operator("AND", "And", [b.Operand(a), b.Operand(bb)], [0, 0], boxFlags: v))),
            4 => b.Network(b.Assign([(o, 0)], b.Operator("AND", "And", [b.Operand(a), b.Operand(bb)], [0, 0]), assignFlags: v)),
            5 => b.Network(b.Assign([(o, v)], b.Operator("AND", "And", [b.Operand(a), b.Operand(bb)], [0, 0]))),
            6 => b.Network(b.Assign([("tEt6", 0, "TIME")], b.FunctionBlock("TON", "fbT6", [("IN", "BOOL"), ("PT", "TIME")], [b.Operand(a), b.Operand("T#1S", type: "TIME")],
                [("Q", "BOOL"), ("ET", "TIME")], [b.Target(o, v), null], [0, 0]))),
            _ => b.Network(b.Assign([(o, 0)], b.FunctionBlock("TON", "fbT7", [("IN", "BOOL"), ("PT", "TIME")], [b.Operand(a), b.Operand("T#1S", type: "TIME")],
                [("Q", "BOOL"), ("ET", "TIME")], [null, b.Target("tEt7", 0, "TIME")], [v, 0]))),
        };
    }

    /// <summary>The flag value stored at the probed position of network <paramref name="p"/>.</summary>
    private static string? StoredFlag(string body, int p)
    {
        try
        {
            var network = Networks(GraphicalXml.Parse(body)).ElementAtOrDefault(p - 1);
            var assign = network is null ? null : Field(network, "NetworkItems")?.Elements().FirstOrDefault();
            if (assign is null) return null;
            var box = Field(assign, "RValue");
            XElement? flags = p switch
            {
                1 => Field(Field(Field(box!, "InputItems")!.Elements().First(), "Operand")!, "Flags"),
                2 or 7 => Field(box!, "InputFlags")?.Elements().FirstOrDefault(),
                3 => Field(box!, "Flags"),
                4 => Field(assign, "Flags"),
                5 => Field(Field(assign, "OutputItems")!, "OutputItems")!.Elements().First() is var t ? Field(t, "Flags") : null,
                6 => Field(Field(Field(box!, "OutputItems")!, "OutputItems")!.Elements().First(), "Flags"),
                _ => null,
            };
            return flags is null ? "(none)" : Field(flags, "Flags")?.Value ?? "(null)";
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or NullReferenceException or InvalidOperationException)
        {
            return "(unreadable)";
        }
    }

    // ---- probe 2: what XAE builds from PLCopen negation, edge and storage (the reverse direction) ------------------

    [XaeScratchE2eFact]
    public async Task Flags_from_plcopen_import()
    {
        await RunProbeAsync("flag-import", async (session, ct) =>
        {
            string[] vars = ["bA", "bB", "bC", "bD", "bE", "bF", "bOut1", "bOut2", "bOut3", "bOut4", "bOut5", "bOut6", "bOut7"];
            var extra = PlcOpen.Var("fbT", "TON");
            var fbd = "<FBD>" +
                // 1: negated input variable, rising edge input variable, AND
                In(1, "bA", "negated=\"true\"") + In(2, "bB", "edge=\"rising\"") + Block(3, "AND", [("In1", 1, ""), ("In2", 2, "")], "") + Out(4, "bOut1", 3, "") +
                // 2: negation and edges on block inputs, negated block output, set coil
                In(5, "bC") + In(6, "bD") + Block(7, "OR", [("In1", 5, "edge=\"falling\""), ("In2", 6, "negated=\"true\"")], "negated=\"true\"") + Out(8, "bOut2", 7, "storage=\"set\"") +
                // 3: reset coil, negated coil
                In(9, "bE") + Out(10, "bOut3", 9, "storage=\"reset\"") + In(11, "bF") + Out(12, "bOut4", 11, "negated=\"true\"") +
                // 4: a negated block input fed by another block (where the negation of a new pin lands)
                In(13, "bA") + In(14, "bB") + Block(15, "OR", [("In1", 13, ""), ("In2", 14, "")], "") + In(16, "bC") +
                Block(17, "AND", [("In1", 15, "negated=\"true\""), ("In2", 16, "")], "") + Out(18, "bOut5", 17, "") +
                // 5: a function block with EN/ENO, a negated and a rising-edge input
                In(19, "bD") + In(20, "T#1S") + In(21, "bE") +
                $"<block localId=\"22\" typeName=\"TON\" instanceName=\"fbT\">{PlcOpen.Pos(150, 880)}<inputVariables>" +
                "<variable formalParameter=\"EN\"><connectionPointIn><connection refLocalId=\"21\" /></connectionPointIn></variable>" +
                "<variable formalParameter=\"IN\" negated=\"true\"><connectionPointIn><connection refLocalId=\"19\" /></connectionPointIn></variable>" +
                "<variable formalParameter=\"PT\"><connectionPointIn><connection refLocalId=\"20\" /></connectionPointIn></variable></inputVariables><inOutVariables />" +
                "<outputVariables><variable formalParameter=\"ENO\"><connectionPointOut /></variable><variable formalParameter=\"Q\"><connectionPointOut /></variable><variable formalParameter=\"ET\"><connectionPointOut /></variable></outputVariables></block>" +
                Out(23, "bOut6", 22, "", "Q") +
                // 6: one AND output feeding a coil and another box (a shared rung condition)
                In(24, "bA") + In(25, "bB") + Block(26, "AND", [("In1", 24, ""), ("In2", 25, "")], "") + Out(27, "bOut7", 26, "") +
                In(28, "bF") + Block(29, "OR", [("In1", 26, ""), ("In2", 28, "")], "") + Out(30, "bOut1", 29, "") +
                "</FBD>";
            var ld = "<LD>" +
                $"<leftPowerRail localId=\"1\">{PlcOpen.Pos(0, 0)}<connectionPointOut formalParameter=\"\" /></leftPowerRail>" +
                Contact(2, "bA", 1, "negated=\"true\"") + Contact(3, "bB", 2, "edge=\"rising\"") + Coil(4, "bOut1", 3, "") +
                Contact(5, "bC", 1, "edge=\"falling\"") + Coil(6, "bOut2", 5, "storage=\"set\"") +
                Contact(7, "bD", 1, "") + Coil(8, "bOut3", 7, "storage=\"reset\"") +
                Contact(9, "bE", 1, "") + Coil(10, "bOut4", 9, "negated=\"true\"") +
                Contact(11, "bF", 1, "") + Coil(12, "bOut5", 11, "edge=\"rising\"") +
                Contact(13, "bA", 1, "") + Coil(14, "bOut6", 13, "edge=\"falling\"") +
                $"<rightPowerRail localId=\"20\">{PlcOpen.Pos(900, 0)}<connectionPointIn><connection refLocalId=\"4\" /><connection refLocalId=\"6\" /><connection refLocalId=\"8\" /><connection refLocalId=\"10\" /><connection refLocalId=\"12\" /><connection refLocalId=\"14\" /></connectionPointIn></rightPowerRail>" +
                "</LD>";
            Row("pou", "network", "stored (view)", "stored flags (operand / InputFlags / box / assign / coil)");
            foreach (var (name, body) in new[] { ("PRG_ImpFbd", fbd), ("PRG_ImpLd", ld) })
            {
                var file = Path.Combine(OutDir(), name + ".import.xml");
                File.WriteAllText(file, PlcOpen.Project(PlcOpen.Program(name, vars, body, extra)));
                var imported = await session.ImportPlcObjectAsync(Root, file, "probe", ct);
                Log($"import {name}: {imported.Succeeded} {imported.Error}");
                var read = await session.ReadPlcObjectCodeAsync(Root + "^" + name, ct);
                Save(name + ".stored.xml", read.Implementation);
                Save(name + ".view.txt", read.ImplementationView);
                await ExportAsync(name, name, ct);
                var root = GraphicalRoot(read.Implementation);
                Log($"{name}: stored as {root}");
                if (root != "NWL")
                {
                    Row(name, "-", $"stored as <{root}>", "-");
                    continue;
                }
                var views = (read.ImplementationView ?? "").Split("// ---- Network ", StringSplitOptions.RemoveEmptyEntries);
                var nets = Networks(GraphicalXml.Parse(read.Implementation!)).ToList();
                for (var i = 0; i < nets.Count; i++)
                    Row(name, (i + 1).ToString(), i < views.Length ? views[i].Replace("\r", "").Replace("\n", " ").Trim() : "", FlagsIn(nets[i]));
            }
            var build = await BuildProbeAsync(ct);
            Log($"build: {build.Succeeded} errors={build.ErrorCount} {string.Join(" | ", build.Errors.Select(e => e.Description))}");
        });

        static string In(int id, string name, string attrs = "") =>
            $"<inVariable localId=\"{id}\" {attrs}>{PlcOpen.Pos(0, id * 40)}<connectionPointOut /><expression>{name}</expression></inVariable>";
        static string Out(int id, string name, int from, string attrs, string? pin = null) =>
            $"<outVariable localId=\"{id}\" {attrs}>{PlcOpen.Pos(300, id * 40)}<connectionPointIn><connection refLocalId=\"{from}\"{(pin is null ? "" : $" formalParameter=\"{pin}\"")} /></connectionPointIn><expression>{name}</expression></outVariable>";
        static string Block(int id, string type, (string Pin, int From, string Attrs)[] inputs, string outAttrs) =>
            $"<block localId=\"{id}\" typeName=\"{type}\">{PlcOpen.Pos(150, id * 40)}<inputVariables>" +
            string.Concat(inputs.Select(i => $"<variable formalParameter=\"{i.Pin}\" {i.Attrs}><connectionPointIn><connection refLocalId=\"{i.From}\" /></connectionPointIn></variable>")) +
            $"</inputVariables><inOutVariables /><outputVariables><variable formalParameter=\"Out1\" {outAttrs}><connectionPointOut /></variable></outputVariables></block>";
        static string Contact(int id, string name, int from, string attrs) =>
            $"<contact localId=\"{id}\" {attrs}>{PlcOpen.Pos(100 * id, 0)}<connectionPointIn><connection refLocalId=\"{from}\" /></connectionPointIn><connectionPointOut /><variable>{name}</variable></contact>";
        static string Coil(int id, string name, int from, string attrs) =>
            $"<coil localId=\"{id}\" {attrs}>{PlcOpen.Pos(100 * id, 0)}<connectionPointIn><connection refLocalId=\"{from}\" /></connectionPointIn><connectionPointOut /><variable>{name}</variable></coil>";
    }

    /// <summary>Every non-zero flag of a network, with its position.</summary>
    private static string FlagsIn(XElement network)
    {
        var found = new List<string>();
        foreach (var flags in network.Descendants().Where(e => (string?)e.Attribute("n") == "Flags" && e.Name == "o" || e.Parent is { } p && (string?)p.Attribute("n") == "InputFlags"))
        {
            var value = Field(flags, "Flags")?.Value;
            if (value is null or "0") continue;
            var owner = flags.Parent!;
            var where = (string?)owner.Attribute("n") == "InputFlags" ? $"InputFlags[{owner.Elements().ToList().IndexOf(flags)}]"
                : (string?)owner.Attribute("n") == "Operand" || Field(owner, "Operand") is { Name.LocalName: "v" } ? $"operand {Field(owner, "Operand")?.Value}"
                : Field(owner, "BoxType") is { } type ? $"box {type.Value}"
                : Field(owner, "RValue") is not null ? "assign"
                : "other";
            found.Add($"{where}={value}");
        }
        return found.Count == 0 ? "(none)" : string.Join(", ", found);
    }

    // ---- probe 3: XAE's reaction to faults in a written NWL body -------------------------------------------------

    [XaeScratchE2eFact]
    public async Task Reactions_to_body_faults()
    {
        await RunProbeAsync("reactions", async (session, ct) =>
        {
            const string name = "PRG_React";
            const string path = Root + "^" + name;
            string[] vars = ["bA", "bB", "bC", "bD", "bE", "bF", "bOut1", "bOut2", "bOut3", "bOut4", "bOut5"];
            // The base is built here (a PLCopen FBD import differs between TwinCAT builds, and on 4024.78 it gave a
            // body that did not compile): an InputFlags list on the first box, a shared rung condition (BoxTreeDemux)
            // used by two items as network 3, an FB call, a jump, a label and a return. XAE then stores it.
            await CreatePouAsync(name, "FBD", vars, ct, "\tfbT : TON;\r\n");
            await CallFromMainAsync(ct, name);
            var b = new NwlBuilder();
            var withFlags = NwlBuilder.Body("Fbd", [
                b.Network(b.Assign([("bOut1", 0)], b.Operator("AND", "And", [b.Operand("bA"), b.Operand("bB")], [0, 0]))),
                b.Network(b.Assign([("bOut2", 0)], b.Operator("AND", "And", [b.Operand("bC"), b.Operand("bD")]))),
                b.Network(
                    b.DemuxDefinition(1, b.Operator("AND", "And", [b.Operand("bC"), b.Operand("bD")])) +
                    b.Assign([("bOut2", 0)], b.Operator("AND", "And", [b.DemuxReference(1), b.Operand("bA")])) +
                    b.Assign([("bOut3", 0)], b.Operator("OR", "Or", [b.DemuxReference(1), b.Operand("bE")]))),
                b.Network(b.Assign([("bOut4", 0)], b.FunctionBlock("TON", "fbT", [("IN", "BOOL"), ("PT", "TIME")], [b.Operand("bA"), b.Operand("T#2S", type: "TIME")],
                    // ET unconnected as XAE's editor stores it: an empty name. Two null (continuing) outputs are refused by
                    // the server, and a null name keeps the POU out of the 4024 compile (docs/GRAPHICAL_PROBES.md, section 14).
                    [("Q", "BOOL"), ("ET", "TIME")], [null, UnnamedOperand(b, "<n n=\"Type\" />", lvalue: true)], [0, 0]))),
                b.Network(b.Assign([("lblEnd", 4)], b.Operand("bF"))),
                b.Network(b.Assign([("bOut5", 0)], b.Operand("bA"))),
                b.Network(b.Assign([("RETURN", 8)], b.Operand("bB")), label: "lblEnd"),
            ], branchCounter: 2).Replace("<Type n=\"BoxTreeOperand\">", NwlBuilder.DemuxType + "<Type n=\"BoxTreeOperand\">");
            Save("base.sent.xml", withFlags);
            var baseWrite = await session.WritePlcObjectCodeAsync(path, true, withFlags, false, "probe", ct);
            Log($"base write (InputFlags list and a shared rung condition added): {baseWrite.Succeeded} {baseWrite.StoredState} {baseWrite.Error}");
            Assert.True(baseWrite.Succeeded, baseWrite.Error);
            var baseline = (await RawReadAsync(path, ct))!;
            Save("base.xml", baseline);
            Log($"InputFlags list kept by XAE: {Field(Field(Items(XElement.Parse(baseline), 0).First(), "RValue")!, "InputFlags")!.Name.LocalName == "l2"}");
            var baseBuild = await BuildProbeAsync(ct);
            var baseExport = await ExportAsync(name, "base", ct);
            var baseLogic = baseExport is null ? "" : string.Join(" / ", ExportNetworks(baseExport, name).Values);
            Log($"base build {(baseBuild.Succeeded ? "ok" : "failed: " + CompilerLines(await BuildOutputErrorsAsync(ct)))}; base logic: {baseLogic}");
            Log($"demux in base: {baseline.Contains("BoxTreeDemux")}");

            Log($"base check: {await CheckAsync(ct)}");
            Row("mutation", "server dry run (default options)", "write", "raw setter", "mutated aspect sent", "mutated aspect stored",
                "ids renumbered", "TypeList order", "layout", "build errors", "export", "logic vs base", "check all objects");
            foreach (var mutation in Mutations())
            {
                string sent;
                try { sent = mutation.Apply(baseline); }
                catch (Exception ex) { Row(mutation.Name, "-", "not applicable: " + ex.Message); continue; }
                Save($"{mutation.Name}.sent.xml", sent);
                var dry = await session.WritePlcObjectCodeAsync(path, true, _ => sent, new PlcCodeWriteOptions(DryRun: true), "probe", ct);
                var write = await session.WritePlcObjectCodeAsync(path, true, _ => sent, new PlcCodeWriteOptions(AllowInputMismatch: true), "probe", ct);
                var raw = "-";
                if (!write.Applied)
                    raw = await RawWriteAsync(path, sent, ct);
                var stored = await RawReadAsync(path, ct) ?? "";
                Save($"{mutation.Name}.stored.xml", stored);
                var build = await BuildProbeAsync(ct);
                var buildErrors = build.Errors.Where(e => e.Severity == "Error").Select(e => e.Description).ToList();
                if (!build.Succeeded && buildErrors.Count == 0)
                    buildErrors.Add(CompilerLines(await BuildOutputErrorsAsync(ct)));
                var export = await ExportAsync(name, mutation.Name, ct);
                var logic = export is null ? null : string.Join(" / ", ExportNetworks(export, name).Values);
                var check = await CheckAsync(ct);
                Row(mutation.Name,
                    dry.Succeeded ? "accepted" + (dry.Warnings is { Count: > 0 } w ? " (warnings: " + string.Join(" | ", w) + ")" : "") : "refused: " + dry.Error,
                    write.Succeeded ? $"ok ({write.StoredState})" : $"{(write.Applied ? "applied" : "not applied")}, {write.StoredState}: {write.Error}",
                    raw,
                    Safe(() => mutation.Aspect(sent)), Safe(() => mutation.Aspect(stored)),
                    Safe(() => Sequence(sent, "Id") == Sequence(stored, "Id") ? "no" : "yes"),
                    Safe(() => TypeNames(sent) == TypeNames(stored) ? "same" : $"changed: {TypeNames(stored)}"),
                    Safe(() => Layout(sent, stored)),
                    $"{(build.Succeeded ? "ok" : "failed")} {buildErrors.Count} {string.Join(" | ", buildErrors)}".Trim(),
                    export is null ? "failed" : ExportNetworks(export, name).Count == 0 ? "ok, but the POU is missing from the file" : "ok",
                    logic is null ? "-" : logic == baseLogic ? "same" : "CHANGED: " + logic,
                    check);
                // Back to the base for the next mutation.
                var restore = await session.WritePlcObjectCodeAsync(path, true, _ => baseline, new PlcCodeWriteOptions(AllowInputMismatch: true), "probe", ct);
                if (!restore.Succeeded)
                {
                    Log($"restore after {mutation.Name}: {restore.Error}; raw: {await RawWriteAsync(path, baseline, ct)}");
                }
            }
        });
    }

    private sealed record Mutation(string Name, Func<string, string> Apply, Func<string, string> Aspect);

    private static IEnumerable<Mutation> Mutations()
    {
        static string N(XElement network, string field) => Field(network, field)?.Value ?? "(missing)";
        static XElement FirstBox(XElement doc) => Field(Items(doc, 0).First(), "RValue")!;
        static XElement Ton(XElement doc) => doc.Descendants().First(e => Field(e, "BoxType")?.Value == "\"TON\"");
        static string Ids(XElement doc, int network) => string.Join(",", Networks(doc).ElementAt(network).Descendants().Where(e => (string?)e.Attribute("n") == "Id").Select(e => e.Value).Take(4));
        static string Esc(string value) => value.Replace("\r", "\\r").Replace("\n", "\\n");

        yield return new("identity", s => s, s => "-");
        // Control: a fault the compiler must report, to show that the build does check the body.
        yield return new("control-undeclared-operand", s => Edit(s, doc =>
            Networks(doc).First().Descendants("v").First(v => (string?)v.Attribute("n") == "Operand" && v.Value == "\"bA\"").Value = "\"bUndeclared\""),
            s => s.Contains("bUndeclared") ? "bUndeclared" : "bA");
        yield return new("minified", GraphicalXml.Minify, s => GraphicalXml.IsMinified(GraphicalXml.Parse(s)) ? "minified" : "laid out");
        yield return new("indented-tabs", s => Reindent(s, "\t"), s => s.Contains("\n\t\t") ? "tab-indented" : "other indentation");
        yield return new("duplicate-id", s => Edit(s, doc =>
        {
            var first = Networks(doc).First().Descendants().First(e => (string?)e.Attribute("n") == "Id");
            Networks(doc).ElementAt(1).Descendants().First(e => (string?)e.Attribute("n") == "Id").Value = first.Value;
        }), s => Ids(XElement.Parse(s), 0) + " | " + Ids(XElement.Parse(s), 1));
        yield return new("missing-id", s => Edit(s, doc => Networks(doc).First().Descendants().First(e => (string?)e.Attribute("n") == "Id").Remove()),
            s => Ids(XElement.Parse(s), 0));
        yield return new("validids-false", s => Edit(s, doc => Field(doc.Element("XmlArchive")!.Element("Data")!.Element("o")!, "ValidIds")!.Value = "false"),
            s => N(XElement.Parse(s).Element("XmlArchive")!.Element("Data")!.Element("o")!, "ValidIds") + "; ids " + Ids(XElement.Parse(s), 0));
        yield return new("typelist-missing-entry", s => Edit(s, doc => doc.Descendants("Type").First(t => (string?)t.Attribute("n") == "BoxTreeOperand").Remove()),
            s => TypeNames(s).Contains("BoxTreeOperand") ? "BoxTreeOperand listed" : "BoxTreeOperand missing");
        yield return new("typelist-wrong-guid", s => Edit(s, doc => doc.Descendants("Type").First(t => (string?)t.Attribute("n") == "BoxTreeBox").Value = "{00000000-0000-0000-0000-000000000001}"),
            s => XElement.Parse(s).Descendants("Type").First(t => (string?)t.Attribute("n") == "BoxTreeBox").Value);
        yield return new("cet-t-mismatch", s => Edit(s, doc =>
        {
            // The list says its items are operands, the first item says it is a box.
            var list = doc.Descendants("l2").First(l => (string?)l.Attribute("n") == "InputItems" && l.Elements().Any() && l.Elements().All(e => (string?)e.Attribute("t") is null or "BoxTreeOperand"));
            list.SetAttributeValue("cet", "BoxTreeOperand");
            list.Elements().First().SetAttributeValue("t", "BoxTreeBox");
        }), s => XElement.Parse(s).Descendants("l2").FirstOrDefault(l => (string?)l.Attribute("n") == "InputItems") is { } l
            ? $"cet={(string?)l.Attribute("cet") ?? "-"} t={(string?)l.Elements().First().Attribute("t") ?? "-"}" : "?");
        yield return new("inputflags-short", s => Edit(s, doc => Field(FirstBox(doc), "InputFlags")!.Elements().Last().Remove()),
            s => $"{Field(FirstBox(XElement.Parse(s)), "InputFlags")?.Elements().Count()} flags for {Field(FirstBox(XElement.Parse(s)), "InputItems")?.Elements().Count()} inputs");
        yield return new("inputflags-long", s => Edit(s, doc =>
        {
            var flags = Field(FirstBox(doc), "InputFlags")!;
            flags.Add(new XElement(flags.Elements().Last()));
        }), s => $"{Field(FirstBox(XElement.Parse(s)), "InputFlags")?.Elements().Count()} flags for {Field(FirstBox(XElement.Parse(s)), "InputItems")?.Elements().Count()} inputs");
        yield return new("shifted-names", s => Edit(s, doc =>
        {
            var names = Field(Field(Ton(doc), "InputParam")!, "Names")!;
            var list = names.Elements().ToList();
            (list[0].Value, list[1].Value) = (list[1].Value, list[0].Value);
        }), s => string.Join(",", Field(Field(Ton(XElement.Parse(s)), "InputParam")!, "Names")!.Elements().Select(e => e.Value)));
        yield return new("cleared-pin-lists", s => Edit(s, doc =>
        {
            foreach (var list in Field(Ton(doc), "InputParam")!.Elements()) list.RemoveNodes();
        }), s => string.Join(",", Field(Field(Ton(XElement.Parse(s)), "InputParam")!, "Names")!.Elements().Select(e => e.Value)) is { Length: > 0 } n ? n : "(empty)");
        yield return new("dangling-varid", s => Edit(s, doc =>
        {
            var reference = doc.Descendants().First(e => (string?)e.Attribute("t") == "BoxTreeDemux" || e.Parent is { } p && (string?)p.Attribute("cet") == "BoxTreeDemux"
                ? Field(e, "Input")?.Name.LocalName == "n" : false);
            Field(reference, "VarId")!.Value = "999";
        }), s => string.Join(",", XElement.Parse(s).Descendants().Where(e => (string?)e.Attribute("n") == "VarId").Select(e => e.Value)));
        yield return new("duplicate-varid", s => Edit(s, doc =>
        {
            var network = Networks(doc).First(n => n.ToString().Contains("VarId"));
            var copy = new XElement(network);
            Field(copy, "Id")!.Value = "9999L";
            network.AddAfterSelf(copy);
        }), s => string.Join(",", XElement.Parse(s).Descendants().Where(e => (string?)e.Attribute("n") == "VarId").Select(e => e.Value)));
        yield return new("branchcounter-0", s => Edit(s, doc => Field(doc.Element("XmlArchive")!.Element("Data")!.Element("o")!, "BranchCounter")!.Value = "0"),
            s => N(XElement.Parse(s).Element("XmlArchive")!.Element("Data")!.Element("o")!, "BranchCounter"));
        yield return new("duplicate-label", s => Edit(s, doc => Field(Networks(doc).First(), "Label")!.Value = "\"lblEnd\""),
            s => string.Join(",", Networks(XElement.Parse(s)).Select(n => N(n, "Label"))));
        yield return new("comment-lf", s => Edit(s, doc => Field(Networks(doc).First(), "Comment")!.Value = "\"line one\nline two\""),
            RawComment);
        yield return new("comment-crlf", s => Edit(s, doc => Field(Networks(doc).First(), "Comment")!.Value = "\"line one\r\nline two\""),
            RawComment);
        yield return new("comment-cr", s => Edit(s, doc => Field(Networks(doc).First(), "Comment")!.Value = "\"line one\rline two\""),
            RawComment);

        // The comment as written in the file (a character reference stays visible; a raw line break shows as \r \n),
        // and as an XML reader sees it.
        static string RawComment(string s) =>
            System.Text.RegularExpressions.Regex.Match(s, "<v n=\"Comment\">(\"line one[^<]*)</v>") is { Success: true } m
                ? $"file: {Esc(m.Groups[1].Value)}; read: {Esc(N(Networks(GraphicalXml.Parse(s)).First(), "Comment"))}"
                : "?";
        yield return new("title-inner-quotes-raw", s => Edit(s, doc => Field(Networks(doc).First(), "Title")!.Value = "\"say \"hi\" now\""),
            s => N(Networks(XElement.Parse(s)).First(), "Title"));
        yield return new("title-inner-quotes-doubled", s => Edit(s, doc => Field(Networks(doc).First(), "Title")!.Value = "\"say \"\"hi\"\" now\""),
            s => N(Networks(XElement.Parse(s)).First(), "Title"));
        yield return new("operand-type-stale", s => Edit(s, doc =>
        {
            foreach (var type in Networks(doc).First().Descendants().Where(e => (string?)e.Attribute("n") == "Type" && e.Parent is { } p && Field(p, "Operand") is { Name.LocalName: "v" }))
                type.Value = "\"INT\"";
        }), s => string.Join(",", Networks(XElement.Parse(s)).First().Descendants().Where(e => (string?)e.Attribute("n") == "Type" && e.Parent is { } p && Field(p, "Operand") is { Name.LocalName: "v" }).Select(e => e.Value)));
        yield return new("operand-type-filled", s => Edit(s, doc =>
        {
            foreach (var type in Networks(doc).First().Descendants().Where(e => (string?)e.Attribute("n") == "Type" && e.Parent is { } p && Field(p, "Operand") is { Name.LocalName: "v" }))
                type.Value = "\"BOOL\"";
        }), s => string.Join(",", Networks(XElement.Parse(s)).First().Descendants().Where(e => (string?)e.Attribute("n") == "Type" && e.Parent is { } p && Field(p, "Operand") is { Name.LocalName: "v" }).Select(e => e.Value)));
        yield return new("instance-type-cleared", s => Edit(s, doc => Field(Field(Ton(doc), "Instance")!, "Type")!.Value = "\"\""),
            s => Field(Field(Ton(XElement.Parse(s)), "Instance")!, "Type")!.Value);
    }

    // ---- probe 4: does check_plc_objects save, does a build save first ------------------------------------------

    [XaeScratchE2eFact]
    public async Task Check_and_build_saving()
    {
        await RunProbeAsync("saving", async (session, ct) =>
        {
            var save = await session.SaveAllAsync("probe", ct);
            Log($"initial save: {save.Succeeded} {save.Error}");
            var plcproj = Directory.GetFiles(_scratch, "*.plcproj", SearchOption.AllDirectories).Single();
            Log("save-before-build option: " + await session.ProbeAsync<string>((dte, sys) =>
            {
                try { return XaeShellSession.ProbeRetry(() => Convert.ToString(dte.Properties["Environment", "ProjectsAndSolution"].Item("OnRunOrPreview").Value) ?? "null"); }
                catch (Exception ex) { return "unreadable: " + ex.Message; }
            }, "reading options", ct));
            Row("step", "what", "on disk before", "on disk after", "unsaved documents after");

            foreach (var (step, action) in new (string, Func<Task<string>>)[]
            {
                ("check", async () => $"CheckAllObjects={await session.CheckPlcObjectsAsync("Plc1", ct)}"),
                ("build", async () => { var b = await BuildProbeAsync(ct); return $"build errors={b.ErrorCount}"; }),
            })
            {
                // A new object: the tree change lives in the .plcproj until the project is saved.
                var pou = "PRG_" + char.ToUpperInvariant(step[0]) + step[1..];
                await CreatePouAsync(pou, "ST", ["bX"], ct);
                var before = File.ReadAllText(plcproj).Contains(pou + ".TcPOU");
                var result = await action();
                var after = File.ReadAllText(plcproj).Contains(pou + ".TcPOU");
                Row(step, $"new object in .plcproj ({result})", before ? "yes" : "no", after ? "yes" : "no", await UnsavedAsync(ct));

                // A body set with the bare setter (no save by this server).
                var pouFile = Directory.GetFiles(_scratch, pou + ".TcPOU", SearchOption.AllDirectories).Single();
                var marker = $"bX := TRUE; // {step} marker";
                Log($"bare setter on {pou}: {await RawWriteAsync(Root + "^" + pou, marker, ct)}");
                var onDiskBefore = File.ReadAllText(pouFile).Contains(marker);
                var unsavedBefore = await UnsavedAsync(ct);
                var again = await action();
                Row(step, $"body set by the bare setter ({again}); unsaved before: {unsavedBefore}", onDiskBefore ? "yes" : "no",
                    File.ReadAllText(pouFile).Contains(marker) ? "yes" : "no", await UnsavedAsync(ct));
            }
        });
    }

    private async Task<string> UnsavedAsync(CancellationToken ct) =>
        await _session!.ProbeAsync<string>((dte, sys) =>
        {
            var names = new List<string>();
            var documents = dte.Documents;
            for (var i = 1; i <= (int)documents.Count; i++)
            {
                var document = documents.Item(i);
                if (!(bool)document.Saved)
                    names.Add(Path.GetFileName((string)document.FullName));
            }
            var projects = new List<string>();
            try
            {
                foreach (var project in dte.Solution.Projects)
                    if (!(bool)project.Saved) projects.Add((string)project.Name);
            }
            catch (Exception ex) { projects.Add("? " + ex.Message); }
            return $"documents: {(names.Count == 0 ? "none" : string.Join(", ", names))}; projects: {(projects.Count == 0 ? "none" : string.Join(", ", projects))}; solution saved: {Try(() => (bool)dte.Solution.Saved)}";
        }, "listing unsaved documents", ct);

    // ---- probe 5: a graphical write while the object's editor is open ------------------------------------------

    [XaeScratchE2eFact]
    public async Task Write_with_the_editor_open()
    {
        await RunProbeAsync("editor", async (session, ct) =>
        {
            const string name = "PRG_Editor";
            const string path = Root + "^" + name;
            await CreatePouAsync(name, "FBD", ["bA", "bB", "bOut1"], ct);
            var b = new NwlBuilder();
            string Body(string title) => NwlBuilder.Body("Fbd", [b.Network(b.Assign([("bOut1", 0)], b.Operator("AND", "And", [b.Operand("bA"), b.Operand("bB")], [0, 0])), title: title)]);
            var first = await session.WritePlcObjectCodeAsync(path, true, Body("first"), false, "probe", ct);
            Log($"first write: {first.Succeeded} {first.StoredState}");
            Log($"save: {(await session.SaveAllAsync("probe", ct)).Succeeded}");
            var file = first.File!;

            Task<string> OpenAsync() => session.ProbeAsync<string>((dte, sys) =>
            {
                try
                {
                    var item = dte.Solution.FindProjectItem(file);
                    if (item is null) return "FindProjectItem returned null";
                    var window = item.Open("{00000000-0000-0000-0000-000000000000}");
                    window.Visible = true;
                    return "opened: " + (string)window.Caption;
                }
                catch (Exception ex) { return "open failed: " + ex.Message; }
            }, "opening the editor", ct);
            Row("step", "result", "model title", "file title", "documents");
            Row("open editor", await OpenAsync(), Title(await RawReadAsync(path, ct)), Title(File.ReadAllText(file)), await DocumentsAsync(ct));

            // 1. The bare setter while the editor is open: does the editor stay, and what do its save and undo do?
            var raw = await RawWriteAsync(path, Body("second"), ct);
            Row("bare setter 'second' (editor open)", raw, Title(await RawReadAsync(path, ct)), Title(File.ReadAllText(file)), await DocumentsAsync(ct));
            await EditorStepsAsync();

            // 2. The server's write while the editor is open.
            Row("open editor again", await OpenAsync(), Title(await RawReadAsync(path, ct)), Title(File.ReadAllText(file)), await DocumentsAsync(ct));
            var third = await session.WritePlcObjectCodeAsync(path, true, Body("third"), false, "probe", ct);
            Row("server write 'third' (editor open)", $"{third.Succeeded} {third.StoredState} onDisk={third.OnDisk} {third.Error} {string.Join(" | ", third.Warnings ?? [])}",
                Title(await RawReadAsync(path, ct)), Title(File.ReadAllText(file)), await DocumentsAsync(ct));
            await EditorStepsAsync();
        });

        async Task EditorStepsAsync()
        {
            var session = _session!;
            var ct = CancellationToken.None;
            const string path = Root + "^PRG_Editor";
            var file = Directory.GetFiles(_scratch, "PRG_Editor.TcPOU", SearchOption.AllDirectories).Single();
            foreach (var (step, command) in new[] { ("editor save", "save"), ("Edit.Undo in the editor", "undo"), ("editor save after undo", "save") })
            {
                var outcome = await session.ProbeAsync<string>((dte, sys) =>
                {
                    var documents = dte.Documents;
                    for (var i = 1; i <= (int)documents.Count; i++)
                    {
                        var document = documents.Item(i);
                        if (!string.Equals(Path.GetFileName((string)document.FullName), Path.GetFileName(file), StringComparison.OrdinalIgnoreCase))
                            continue;
                        try
                        {
                            if (command == "save") { document.Save(); return "saved"; }
                            document.Activate();
                            dte.ExecuteCommand("Edit.Undo");
                            return "undo ran";
                        }
                        catch (Exception ex) { return "failed: " + ex.Message; }
                    }
                    return "editor document not open";
                }, step, ct);
                Row(step, outcome, Title(await RawReadAsync(path, ct)), Title(File.ReadAllText(file)), await DocumentsAsync(ct));
            }
        }

        static string Title(string? body) =>
            body is null ? "?" : System.Text.RegularExpressions.Regex.Match(body, "<v n=\"Title\">\"([^\"]*)\"</v>") is { Success: true } m ? m.Groups[1].Value : "(none)";
    }

    private async Task<string> DocumentsAsync(CancellationToken ct) =>
        await _session!.ProbeAsync<string>((dte, sys) =>
        {
            var names = new List<string>();
            var documents = dte.Documents;
            for (var i = 1; i <= (int)documents.Count; i++)
            {
                var document = documents.Item(i);
                var full = (string)document.FullName;
                names.Add($"{Path.GetFileName(full.Split(';')[0])}{(full.Contains(';') ? ";" + full.Split(';')[1] : "")}{((bool)document.Saved ? "" : " (unsaved)")}");
            }
            return names.Count == 0 ? "none" : string.Join(", ", names);
        }, "listing documents", ct);

    // ---- probe 6: fixtures for jumps, labels, returns, CFC element kinds and SFC constructs --------------------

    [XaeScratchE2eFact]
    public async Task Capture_fixtures()
    {
        await RunProbeAsync("fixtures", async (session, ct) =>
        {
            Row("fixture", "import", "stored as", "body chars", "element kinds", "build errors");
            string[] vars = ["bA", "bB", "bC", "bD", "bOut1", "bOut2", "bOut3"];
            var extra = PlcOpen.Var("fbT", "TON") + PlcOpen.Var("tEt", "TIME");
            static string P(int x, int y) => PlcOpen.Pos(x, y);

            // FBD: a jump, a label and a return; an FB call with EN/ENO.
            var fbd = "<FBD>" +
                $"<inVariable localId=\"1\">{P(0, 0)}<connectionPointOut /><expression>bA</expression></inVariable>" +
                $"<jump localId=\"2\" label=\"lblSkip\">{P(200, 0)}<connectionPointIn><connection refLocalId=\"1\" /></connectionPointIn></jump>" +
                $"<inVariable localId=\"3\">{P(0, 80)}<connectionPointOut /><expression>bB</expression></inVariable>" +
                $"<inVariable localId=\"4\">{P(0, 120)}<connectionPointOut /><expression>bC</expression></inVariable>" +
                $"<inVariable localId=\"5\">{P(0, 160)}<connectionPointOut /><expression>T#1S</expression></inVariable>" +
                $"<block localId=\"6\" typeName=\"TON\" instanceName=\"fbT\">{P(100, 80)}<inputVariables>" +
                "<variable formalParameter=\"EN\"><connectionPointIn><connection refLocalId=\"3\" /></connectionPointIn></variable>" +
                "<variable formalParameter=\"IN\"><connectionPointIn><connection refLocalId=\"4\" /></connectionPointIn></variable>" +
                "<variable formalParameter=\"PT\"><connectionPointIn><connection refLocalId=\"5\" /></connectionPointIn></variable></inputVariables><inOutVariables />" +
                "<outputVariables><variable formalParameter=\"ENO\"><connectionPointOut /></variable><variable formalParameter=\"Q\"><connectionPointOut /></variable><variable formalParameter=\"ET\"><connectionPointOut /></variable></outputVariables></block>" +
                $"<outVariable localId=\"7\">{P(300, 80)}<connectionPointIn><connection refLocalId=\"6\" formalParameter=\"ENO\" /></connectionPointIn><expression>bOut1</expression></outVariable>" +
                $"<label localId=\"8\" label=\"lblSkip\">{P(0, 240)}</label>" +
                $"<inVariable localId=\"9\">{P(0, 280)}<connectionPointOut /><expression>bD</expression></inVariable>" +
                $"<return localId=\"10\">{P(200, 280)}<connectionPointIn><connection refLocalId=\"9\" /></connectionPointIn></return>" +
                "</FBD>";
            await ImportFixtureAsync("fbd-jump-label-return-eneno", PlcOpen.Program("PRG_FixFbd", vars, fbd, extra), "PRG_FixFbd", ct);

            // LD (stored as NWL when created through the server): jump and return coils written as flags 4 and 8.
            await CreatePouAsync("PRG_FixLd", "LD", vars, ct);
            var b = new NwlBuilder();
            var ldBody = NwlBuilder.Body("Ld", [
                b.Network(b.Assign([("lblSkip", 4)], b.Operand("bA"))),
                b.Network(b.Assign([("bOut1", 0)], b.Operator("AND", "And", [b.Operand("bB"), b.Operand("bC", 1)], [0, 0]))),
                b.Network(b.Assign([("bOut2", 2)], b.Operand("bD")), label: "lblSkip"),
                b.Network(b.Assign([("RETURN", 8)], b.Operand("bA"))),
            ]);
            var ldWrite = await session.WritePlcObjectCodeAsync(Root + "^PRG_FixLd", true, ldBody, false, "probe", ct);
            await RecordFixtureAsync("ld-jump-label-return", "PRG_FixLd", $"server write {ldWrite.Succeeded} {ldWrite.StoredState} {ldWrite.Error}", ct);

            // CFC: every element kind the PLCopen import accepts, set/reset, negated pins, EN/ENO, reordered execution order.
            var cfcItems =
                $"<inVariable localId=\"1\">{P(0, 0)}<connectionPointOut /><expression>bA</expression></inVariable>" +
                $"<inVariable localId=\"2\">{P(0, 40)}<connectionPointOut /><expression>bB</expression></inVariable>" +
                $"<block localId=\"3\" typeName=\"AND\" executionOrderId=\"2\">{P(100, 0)}<inputVariables><variable formalParameter=\"In1\" negated=\"true\"><connectionPointIn><connection refLocalId=\"1\" /></connectionPointIn></variable><variable formalParameter=\"In2\"><connectionPointIn><connection refLocalId=\"2\" /></connectionPointIn></variable></inputVariables><inOutVariables /><outputVariables><variable formalParameter=\"Out1\" negated=\"true\"><connectionPointOut /></variable></outputVariables></block>" +
                $"<outVariable localId=\"4\" storage=\"set\" executionOrderId=\"3\">{P(250, 0)}<connectionPointIn><connection refLocalId=\"3\" formalParameter=\"Out1\" /></connectionPointIn><expression>bOut1</expression></outVariable>" +
                $"<inVariable localId=\"16\">{P(0, 80)}<connectionPointOut /><expression>bB</expression></inVariable>" +
                $"<outVariable localId=\"5\" storage=\"reset\" executionOrderId=\"4\">{P(250, 40)}<connectionPointIn><connection refLocalId=\"16\" /></connectionPointIn><expression>bOut2</expression></outVariable>" +
                $"<inVariable localId=\"6\">{P(0, 120)}<connectionPointOut /><expression>bC</expression></inVariable>" +
                $"<inVariable localId=\"7\">{P(0, 160)}<connectionPointOut /><expression>T#1S</expression></inVariable>" +
                $"<block localId=\"8\" typeName=\"TON\" instanceName=\"fbT\" executionOrderId=\"0\">{P(100, 120)}<inputVariables>" +
                "<variable formalParameter=\"EN\"><connectionPointIn><connection refLocalId=\"6\" /></connectionPointIn></variable>" +
                "<variable formalParameter=\"IN\"><connectionPointIn><connection refLocalId=\"6\" /></connectionPointIn></variable>" +
                "<variable formalParameter=\"PT\"><connectionPointIn><connection refLocalId=\"7\" /></connectionPointIn></variable></inputVariables><inOutVariables />" +
                "<outputVariables><variable formalParameter=\"ENO\"><connectionPointOut /></variable><variable formalParameter=\"Q\"><connectionPointOut /></variable><variable formalParameter=\"ET\"><connectionPointOut /></variable></outputVariables></block>" +
                $"<outVariable localId=\"9\" executionOrderId=\"1\">{P(250, 120)}<connectionPointIn><connection refLocalId=\"8\" formalParameter=\"Q\" /></connectionPointIn><expression>bOut3</expression></outVariable>" +
                $"<outVariable localId=\"10\" executionOrderId=\"5\">{P(250, 160)}<connectionPointIn><connection refLocalId=\"8\" formalParameter=\"ET\" /></connectionPointIn><expression>tEt</expression></outVariable>" +
                $"<inVariable localId=\"11\">{P(0, 240)}<connectionPointOut /><expression>bD</expression></inVariable>" +
                $"<jump localId=\"12\" label=\"lblCfc\" executionOrderId=\"6\">{P(100, 240)}<connectionPointIn><connection refLocalId=\"11\" /></connectionPointIn></jump>" +
                $"<label localId=\"13\" label=\"lblCfc\" executionOrderId=\"7\">{P(0, 320)}</label>" +
                $"<inVariable localId=\"17\">{P(0, 360)}<connectionPointOut /><expression>bD</expression></inVariable>" +
                $"<return localId=\"14\" executionOrderId=\"8\">{P(100, 360)}<connectionPointIn><connection refLocalId=\"17\" /></connectionPointIn></return>" +
                $"<comment localId=\"15\" height=\"40\" width=\"200\">{P(0, 440)}<content><xhtml xmlns=\"http://www.w3.org/1999/xhtml\">a comment</xhtml></content></comment>";
            await ImportFixtureAsync("cfc-elements", PlcOpen.Program("PRG_FixCfc", vars, Cfc(cfcItems), extra), "PRG_FixCfc", ct);
            // Connection marks: the TC6 connector/continuation pair (rejected on 4026, kept as a probe).
            var marks =
                $"<inVariable localId=\"1\">{P(0, 0)}<connectionPointOut /><expression>bA</expression></inVariable>" +
                $"<connector localId=\"2\" name=\"mark1\">{P(100, 0)}<connectionPointIn><connection refLocalId=\"1\" /></connectionPointIn></connector>" +
                $"<continuation localId=\"3\" name=\"mark1\">{P(200, 0)}<connectionPointOut /></continuation>" +
                $"<outVariable localId=\"4\" executionOrderId=\"0\">{P(300, 0)}<connectionPointIn><connection refLocalId=\"3\" /></connectionPointIn><expression>bOut1</expression></outVariable>";
            await ImportFixtureAsync("cfc-connection-mark", PlcOpen.Program("PRG_FixCfcMark", vars, Cfc(marks), extra), "PRG_FixCfcMark", ct);

            // SFC: one body per construct, and one with all of them.
            string Step(int id, string n, int from, bool initial = false) =>
                $"<step localId=\"{id}\" name=\"{n}\"{(initial ? " initialStep=\"true\"" : "")}>{P(0, id * 40)}<connectionPointIn>{(from > 0 ? $"<connection refLocalId=\"{from}\" />" : "")}</connectionPointIn><connectionPointOut formalParameter=\"sfc\" /></step>";
            string Trans(int id, int from, string cond) =>
                // The condition the way XAE exports it: an inVariable wired into the condition.
                $"<inVariable localId=\"{id + 100}\">{P(-60, id * 40)}<connectionPointOut /><expression>{cond}</expression></inVariable>" +
                $"<transition localId=\"{id}\">{P(0, id * 40)}<connectionPointIn><connection refLocalId=\"{from}\" /></connectionPointIn><condition><connectionPointIn><connection refLocalId=\"{id + 100}\" /></connectionPointIn></condition></transition>";
            string Jump(int id, int from, string target) =>
                $"<jumpStep localId=\"{id}\" targetName=\"{target}\">{P(0, id * 40)}<connectionPointIn><connection refLocalId=\"{from}\" /></connectionPointIn></jumpStep>";
            string Div(string kind, int id, int from) =>
                $"<{kind} localId=\"{id}\">{P(0, id * 40)}<connectionPointIn><connection refLocalId=\"{from}\" /></connectionPointIn><connectionPointOut formalParameter=\"\" /><connectionPointOut formalParameter=\"\" /></{kind}>";
            string Conv(string kind, int id, int a, int c) =>
                $"<{kind} localId=\"{id}\">{P(0, id * 40)}<connectionPointIn><connection refLocalId=\"{a}\" /></connectionPointIn><connectionPointIn><connection refLocalId=\"{c}\" /></connectionPointIn><connectionPointOut /></{kind}>";
            var stepTransitionJump = Step(1, "Init", 0, true) + Trans(2, 1, "bA") + Step(3, "Run", 2) + Trans(4, 3, "bB") + Jump(5, 4, "Init");
            var alternative = Step(1, "Init", 0, true) + Div("selectionDivergence", 2, 1) + Trans(3, 2, "bA") + Step(4, "StepA", 3) + Trans(5, 4, "bB") +
                Trans(6, 2, "bC") + Step(7, "StepB", 6) + Trans(8, 7, "bD") + Conv("selectionConvergence", 9, 5, 8) + Jump(10, 9, "Init");
            var parallel = Step(1, "Init", 0, true) + Trans(2, 1, "bA") + Div("simultaneousDivergence", 3, 2) + Step(4, "StepA", 3) + Step(5, "StepB", 3) +
                Conv("simultaneousConvergence", 6, 4, 5) + Trans(7, 6, "bB") + Jump(8, 7, "Init");
            var action = Step(1, "Init", 0, true) +
                $"<actionBlock localId=\"2\">{P(100, 40)}<connectionPointIn><connection refLocalId=\"1\" /></connectionPointIn><action localId=\"0\" qualifier=\"N\"><relPosition x=\"0\" y=\"0\" /><reference name=\"ActRun\" /></action></actionBlock>" +
                Trans(3, 1, "bA") + Jump(4, 3, "Init");
            var all = Step(1, "Init", 0, true) +
                $"<actionBlock localId=\"2\">{P(100, 40)}<connectionPointIn><connection refLocalId=\"1\" /></connectionPointIn><action localId=\"0\" qualifier=\"N\"><relPosition x=\"0\" y=\"0\" /><reference name=\"ActRun\" /></action></actionBlock>" +
                Div("selectionDivergence", 4, 1) + Trans(5, 4, "bB") + Step(6, "StepA", 5) + Trans(7, 6, "bC") +
                Trans(8, 4, "bD") + Step(9, "StepB", 8) + Trans(10, 9, "bA") + Conv("selectionConvergence", 11, 7, 10) +
                Step(12, "StepC", 11) + Trans(13, 12, "bB") + Div("simultaneousDivergence", 14, 13) + Step(15, "StepD", 14) + Step(16, "StepE", 14) +
                Conv("simultaneousConvergence", 17, 15, 16) + Trans(18, 17, "bC") + Jump(19, 18, "Init");
            foreach (var (fixture, pou, body, withAction) in new[]
            {
                ("sfc-step-transition-jump", "PRG_FixSfc1", stepTransitionJump, false),
                ("sfc-alternative-branch", "PRG_FixSfc2", alternative, false),
                ("sfc-parallel-branch", "PRG_FixSfc3", parallel, false),
                ("sfc-action-association", "PRG_FixSfc4", action, true),
                ("sfc-all-constructs", "PRG_FixSfc5", all, true),
            })
            {
                var xml = PlcOpen.Program(pou, vars, "<SFC>" + body + "</SFC>", extra);
                if (withAction)
                    xml = xml.Replace("<body><SFC>", "<actions><action name=\"ActRun\"><body><ST><xhtml xmlns=\"http://www.w3.org/1999/xhtml\">bOut1 := TRUE;</xhtml></ST></body></action></actions><body><SFC>");
                await ImportFixtureAsync(fixture, xml, pou, ct);
            }

            string[] fixturePous = ["PRG_FixFbd", "PRG_FixLd", "PRG_FixSfc1", "PRG_FixSfc2", "PRG_FixSfc3", "PRG_FixSfc4", "PRG_FixSfc5", "PRG_FixCfc", "PRG_FixCfcMark", "PRG_FixFbd"];
            foreach (var pou in fixturePous)
            {
                // TwinCAT compiles only what MAIN reaches, so a build per POU tells which body compiles.
                await CallFromMainAsync(ct, pou);
                var one = await BuildProbeAsync(ct);
                Log($"build with only {pou} called: {(one.Succeeded ? "ok" : "failed")} errors={one.Errors.Count(e => e.Severity == "Error")} {(one.Succeeded ? "" : CompilerLines(await BuildOutputErrorsAsync(ct)))}");
            }
            await CallFromMainAsync(ct, fixturePous.Distinct().ToArray());
            var build = await BuildProbeAsync(ct);
            Log($"build: {build.Succeeded} errors={build.Errors.Count(e => e.Severity == "Error")} {string.Join(" | ", build.Errors.Where(e => e.Severity == "Error").Select(e => $"{e.Description} ({e.FileName}:{e.Line})"))}");
            Log($"check all objects: {await CheckAsync(ct)}");
        });

        static string Cfc(string items) =>
            "<ST><xhtml xmlns=\"http://www.w3.org/1999/xhtml\" /></ST><addData><data name=\"http://www.3s-software.com/plcopenxml/cfc\" handleUnknown=\"implementation\"><CFC>" + items + "</CFC></data></addData>";
    }

    private async Task ImportFixtureAsync(string fixture, string pouXml, string pou, CancellationToken ct)
    {
        var file = Path.Combine(OutDir(), fixture + ".import.xml");
        File.WriteAllText(file, PlcOpen.Project(pouXml));
        var imported = await _session!.ImportPlcObjectAsync(Root, file, "probe", ct);
        await RecordFixtureAsync(fixture, pou, imported.Succeeded ? "ok" : "failed: " + imported.Error, ct);
    }

    private async Task RecordFixtureAsync(string fixture, string pou, string import, CancellationToken ct)
    {
        var read = await _session!.ReadPlcObjectCodeAsync(Root + "^" + pou, ct);
        var body = read.Succeeded ? read.Implementation : null;
        Save(fixture + ".xml", body);
        Save(fixture + ".view.txt", read.ImplementationView);
        if (body is not null)
            await ExportAsync(pou, fixture, ct);
        var kinds = body is null ? "" : string.Join(", ", System.Text.RegularExpressions.Regex.Matches(body, "t=\"((?:CFC|SFC|BoxTree)[A-Za-z]*)\"|cet=\"((?:CFC|SFC|BoxTree)[A-Za-z]*)\"")
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).GroupBy(k => k).Select(g => $"{g.Key} x{g.Count()}"));
        Row(fixture, import, read.Succeeded ? GraphicalRoot(body) : "not created: " + read.Error, (body?.Length ?? 0).ToString(), kinds, "");
    }

    // ---- shared plumbing ----------------------------------------------------------------------------------------

    private async Task RunProbeAsync(string probe, Func<XaeShellSession, CancellationToken, Task> body)
    {
        _probe = probe;
        var session = _session!;
        var ct = CancellationToken.None;
        try
        {
            await NewSolutionAsync(ct);
            await body(session, ct);
        }
        catch (Exception ex) when (ex.Message.Contains("shows a dialog") || ex.Message.Contains("waiting for a dialog"))
        {
            // Recorded, never answered: end the XAE this probe launched, by its process id.
            Log("DIALOG: " + ex.Message);
            Row("dialog", ex.Message);
            string ended;
            try { ended = await session.TerminateOwnedXaeAsync(ct); }
            catch (Exception kill) { ended = "not terminated: " + kill.Message; }
            Log(ended);
            return;
        }
        catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult is unchecked((int)0x800706BA) or unchecked((int)0x80010108))
        {
            // The XAE process went away under the probe (it crashed): that is the finding, recorded as a row.
            var pid = session.OwnedXaeProcessId;
            var alive = pid is { } id && System.Diagnostics.Process.GetProcesses().Any(p => p.Id == id);
            Log($"XAE crashed: {ex.Message} (process {pid} still running: {alive})");
            Row("crash", $"XAE process ended during the probe: {ex.Message}");
            try { Log(await session.TerminateOwnedXaeAsync(ct)); }
            catch (Exception kill) { Log("not terminated: " + kill.Message); }
            return;
        }
        catch (Exception ex)
        {
            // Any other failure: still end the XAE this probe launched, so no instance is left behind.
            Log("FAILED: " + ex.Message);
            try { Log(await session.TerminateOwnedXaeAsync(ct)); }
            catch (Exception kill) { Log("not terminated: " + kill.Message); }
            throw;
        }
        finally
        {
            Flush();
        }
        try
        {
            var save = await session.SaveAllAsync("probe", ct);
            var tsproj = Directory.GetFiles(_scratch, "*.tsproj", SearchOption.AllDirectories).FirstOrDefault(f => !f.EndsWith("Pinned.tsproj"));
            var version = tsproj is null ? "?" : System.Text.RegularExpressions.Regex.Match(File.ReadAllText(tsproj), "TcVersion=\"([^\"]+)\"").Groups[1].Value;
            Log($"saved={save.Succeeded}; TwinCAT build of the scratch project: {version}");
            await session.CloseProjectAsync(discardUnsaved: true, ct);
        }
        catch (Exception ex) { Log("close: " + ex.Message); }
        Flush();
    }

    private async Task NewSolutionAsync(CancellationToken ct)
    {
        var session = _session!;
        Directory.CreateDirectory(_scratch);
        // A probe that ends its XAE after a dialog starts again in a new folder, so the solutions do not collide.
        var folder = _solutions++ == 0 ? _scratch : Path.Combine(_scratch, $"s{_solutions}");
        Directory.CreateDirectory(folder);
        var solution = Path.Combine(folder, "Scratch.sln");
        var template = TwinCatProjectTemplate();
        if (Environment.GetEnvironmentVariable("TWINCAT_E2E_TCVERSION") is { Length: > 0 } version)
        {
            template = Path.Combine(folder, "Pinned.tsproj");
            File.WriteAllText(template, $"<?xml version=\"1.0\"?>\r\n<TcSmProject TcSmVersion=\"1.0\" TcVersion=\"{version}\" TcVersionFixed=\"true\">\r\n\t<Project/>\r\n</TcSmProject>\r\n");
        }
        Assert.True((await Step(session.CreateXaeSolutionAsync(solution, ct), "creating the solution")).Open);
        var pid = session.OwnedXaeProcessId;
        string image = "?";
        if (pid is { } id)
        {
            try { using var process = System.Diagnostics.Process.GetProcessById(id); image = process.MainModule?.FileName ?? "?"; }
            catch (Exception ex) { image = ex.Message; }
        }
        Log($"xae pid: {pid?.ToString() ?? "unknown"} ({image}); progid {Environment.GetEnvironmentVariable("TWINCAT_E2E_PROGID") ?? "default"}; pinned {Environment.GetEnvironmentVariable("TWINCAT_E2E_TCVERSION") ?? "no"}");
        await Step(session.AddTwinCatProjectAsync("Scratch", template, ct), "adding the TwinCAT project");
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Step(session.AddPlcProjectAsync("Plc1", "Standard PLC Template", ct), "adding the PLC project");
                break;
            }
            catch (InvalidOperationException ex) when (attempt < 12 && ex.Message.Contains("no longer available"))
            {
                // A pinned TwinCAT version makes XAE switch the remote manager and reload the project; wait for it.
                Log($"adding the PLC project, attempt {attempt}: {ex.Message}");
                await Task.Delay(5000, ct);
            }
        }
        if (pid is null)
        {
            // Another XAE started at the same moment, so the session could not tell which one it launched. The
            // DTE's main window names the process; it is logged, and the session still terminates nothing it cannot prove.
            try
            {
                var fromWindow = await session.ProbeAsync<int>((dte, sys) => { GetWindowThreadProcessId((nint)(int)dte.MainWindow.HWnd, out var p); return (int)p; }, "reading the XAE process id", ct);
                Log($"xae pid from the DTE main window: {fromWindow}");
            }
            catch (Exception ex) { Log("xae pid from the DTE main window: " + ex.Message); }
        }
    }

    private async Task<T> Step<T>(Task<T> task, string what)
    {
        try { return await task.WaitAsync(TimeSpan.FromMinutes(4)); }
        catch (TimeoutException)
        {
            string ended;
            try { ended = await _session!.TerminateOwnedXaeAsync(CancellationToken.None); }
            catch (Exception ex) { ended = ex.Message; }
            throw new TimeoutException($"XAE did not finish {what} within 4 minutes. {ended}");
        }
    }

    private static string TwinCatProjectTemplate()
    {
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable("TWINCAT3DIR") is { Length: > 0 } tc3)
            candidates.Add(Path.Combine(tc3, "Components", "Base", "PrjTemplate", "TwinCAT Project.tsproj"));
        foreach (var programFiles in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
            candidates.Add(Path.Combine(Environment.GetFolderPath(programFiles), "Beckhoff", "TwinCAT", "3.1", "Components", "Base", "PrjTemplate", "TwinCAT Project.tsproj"));
        return candidates.First(File.Exists);
    }

    private async Task CreatePouAsync(string name, string language, IEnumerable<string> boolVars, CancellationToken ct, string extra = "")
    {
        var session = _session!;
        var created = await session.CreatePlcObjectAsync(Root, name, "Pou", new PlcObjectCreateOptions(PouType: "Program", Language: language), "probe", ct);
        Assert.True(created.Succeeded, created.Error);
        var declared = await session.WritePlcObjectCodeAsync(Root + "^" + name, false,
            $"PROGRAM {name}\r\nVAR\r\n{string.Concat(boolVars.Select(v => $"\t{v} : BOOL;\r\n"))}{extra}END_VAR\r\n", false, "probe", ct);
        Assert.True(declared.Succeeded, declared.Error);
    }

    /// <summary>
    /// Calls the probe programs from MAIN: TwinCAT compiles only POUs that a task reaches, so without this a build
    /// reports nothing about them.
    /// </summary>
    private async Task CallFromMainAsync(CancellationToken ct, params string[] pous)
    {
        var written = await _session!.WritePlcObjectCodeAsync(Root + "^POUs^MAIN", true, string.Concat(pous.Select(p => p + "();\r\n")), false, "probe", ct);
        Assert.True(written.Succeeded, written.Error);
    }

    /// <summary>
    /// The error lines of the Build output pane. The error list of an automation-launched shell can stay empty,
    /// while the output pane holds the compiler messages.
    /// </summary>
    private async Task<string> BuildOutputErrorsAsync(CancellationToken ct) =>
        await _session!.ProbeAsync<string>((dte, sys) =>
        {
            try
            {
                dynamic output = XaeShellSession.ProbeRetry<object>(() => dte.Windows.Item("{34E76E81-EE4A-11D0-AE2E-00A0C90FFFC3}").Object);
                dynamic panes = XaeShellSession.ProbeRetry<object>(() => output.OutputWindowPanes);
                var lines = new List<string>();
                for (var i = 1; i <= XaeShellSession.ProbeRetry<int>(() => (int)panes.Count); i++)
                {
                    var index = i;
                    dynamic pane = XaeShellSession.ProbeRetry<object>(() => panes.Item(index));
                    string paneName = XaeShellSession.ProbeRetry<string>(() => (string)pane.Name);
                    string text;
                    try
                    {
                        text = XaeShellSession.ProbeRetry<string>(() =>
                        {
                            pane.Activate();
                            dynamic doc = pane.TextDocument;
                            dynamic selection = doc.Selection;
                            selection.SelectAll();
                            return (string)selection.Text;
                        });
                    }
                    catch (Exception e)
                    {
                        lines.Add($"[{paneName}] (not readable: {e.Message})");
                        continue;
                    }
                    lines.AddRange(text.Split('\n').Select(l => l.Trim()).Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase) && !l.Contains(" 0 error", StringComparison.OrdinalIgnoreCase))
                        .Select(l => $"[{paneName}] {l}"));
                }
                return string.Join(" | ", lines.Distinct().TakeLast(8));
            }
            catch (Exception e)
            {
                return "(output pane not readable: " + e.Message + ")";
            }
        }, "read the build output", ct);

    /// <summary>The compiler error lines of <see cref="BuildOutputErrorsAsync"/>, without folders and summary lines.</summary>
    private static string CompilerLines(string output) =>
        string.Join(" | ", output.Split(" | ")
            .Where(l => l.Contains(": error", StringComparison.OrdinalIgnoreCase))
            .Select(l => System.Text.RegularExpressions.Regex.Replace(l, @"^\[[^\]]*\]\s*([A-Za-z]:\\[^|]*\\)?", "")));

    /// <summary>A build with the busy retry and the 4 minute limit (a hung build ends the XAE this probe launched).</summary>
    private async Task<BuildResult> BuildProbeAsync(CancellationToken ct)
    {
        // Clear the output panes, so the compiler lines read after this build are its own.
        await _session!.ProbeAsync<bool>((dte, sys) =>
        {
            try
            {
                dynamic panes = dte.Windows.Item("{34E76E81-EE4A-11D0-AE2E-00A0C90FFFC3}").Object.OutputWindowPanes;
                for (var i = 1; i <= (int)panes.Count; i++)
                    panes.Item(i).Clear();
                return true;
            }
            catch { return false; }
        }, "clearing the output", ct);
        return await Step(BusyRetryAsync(() => _session!.BuildAsync(null, ct)), "building");
    }

    /// <summary>Retries a call the busy IDE rejected (RPC_E_CALL_REJECTED, RPC_E_SERVERCALL_RETRYLATER).</summary>
    private static async Task<T> BusyRetryAsync<T>(Func<Task<T>> call)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await call();
            }
            catch (System.Runtime.InteropServices.COMException e) when (attempt < 15 && (e.HResult == unchecked((int)0x80010001) || e.HResult == unchecked((int)0x8001010A)))
            {
                await Task.Delay(2000);
            }
        }
    }

    /// <summary>CheckAllObjects, then the error list.</summary>
    private async Task<string> CheckAsync(CancellationToken ct)
    {
        var ok = await BusyRetryAsync(() => _session!.CheckPlcObjectsAsync("Plc1", ct));
        var list = new List<string>();
        for (var attempt = 0; attempt < 6; attempt++)
        {
            // The error list fills in after the check returns; poll briefly when the check failed.
            var errors = await BusyRetryAsync(() => _session!.GetBuildErrorsAsync(ct));
            list = errors.Errors.Where(e => e.Severity == "Error").Select(e => e.Description).ToList();
            if (ok || list.Count > 0)
                break;
            await Task.Delay(1000, ct);
        }
        return $"{(ok ? "ok" : "failed")} {list.Count} {string.Join(" | ", list)}".Trim();
    }

    private async Task<string> RawWriteAsync(string treePath, string text, CancellationToken ct) =>
        await _session!.ProbeAsync<string>((dte, sys) =>
        {
            try
            {
                XaeShellSession.ProbeWrite(XaeShellSession.ProbeLookup(sys, treePath), implementation: true, text);
                return "ok";
            }
            catch (Exception ex) { return "threw: " + ex.Message.Replace("\r", " ").Replace("\n", " "); }
        }, "a bare setter call", ct);

    private async Task<string?> RawReadAsync(string treePath, CancellationToken ct) =>
        await _session!.ProbeAsync<string?>((dte, sys) => XaeShellSession.ProbeRead(XaeShellSession.ProbeLookup(sys, treePath), implementation: true), "a read", ct);

    private async Task<string?> ExportAsync(string pou, string fileName, CancellationToken ct)
    {
        var file = Path.Combine(OutDir(), fileName + ".plcopen.xml");
        if (File.Exists(file)) File.Delete(file);
        var exported = await _session!.ExportPlcObjectAsync(Root + "^" + pou, file, "probe", ct);
        if (!exported.Succeeded)
            Log($"export {pou}: {exported.Error}");
        return File.Exists(file) ? File.ReadAllText(file) : null;
    }

    /// <summary>
    /// The logic of each network of a POU's FBD/LD body in a PLCopen export, keyed by network number: XAE numbers the
    /// elements of network n from n * 10^10. Negation, edge and storage are spelled out; positions are left out.
    /// </summary>
    private static Dictionary<int, string> ExportNetworks(string export, string pou)
    {
        var result = new Dictionary<int, string>();
        var doc = XDocument.Parse(export);
        var body = doc.Descendants(Tc6 + "pou").FirstOrDefault(p => (string?)p.Attribute("name") == pou)?.Element(Tc6 + "body");
        var language = body?.Elements().FirstOrDefault(e => e.Name.LocalName is "FBD" or "LD");
        if (language is null) return result;
        // LD: the elements are numbered through; each network starts with a comment and a "networktitle" vendor element.
        var ld = language.Name.LocalName == "LD";
        var ldNetwork = 0;
        foreach (var element in language.Elements())
        {
            if (ld && element.Name.LocalName == "vendorElement" && element.ToString().Contains(">networktitle<"))
                ldNetwork++;
            if (element.Name.LocalName is "vendorElement" or "comment" or "leftPowerRail" or "rightPowerRail" || !long.TryParse((string?)element.Attribute("localId"), out var id)) continue;
            var network = ld ? ldNetwork : (int)(id / 10_000_000_000L);
            var text = Describe(element);
            result[network] = result.TryGetValue(network, out var existing) ? existing + " " + text : text;
        }
        return result;

        static string Describe(XElement e)
        {
            var attrs = Modifiers(e);
            var expression = e.Element(Tc6 + "expression")?.Value ?? e.Element(Tc6 + "variable")?.Value;
            return e.Name.LocalName switch
            {
                "inVariable" => $"in({expression}{attrs})",
                "outVariable" => $"out({expression}{attrs})",
                "inOutVariable" => $"inout({expression}{attrs})",
                "contact" => $"contact({expression}{attrs})",
                "coil" => $"coil({expression}{attrs})",
                "jump" => $"jump({(string?)e.Attribute("label")})",
                "label" => $"label({(string?)e.Attribute("label")})",
                "return" => "return",
                "block" => $"{(string?)e.Attribute("typeName")}{((string?)e.Attribute("instanceName") is { } i ? " " + i : "")}[" +
                           string.Join(",", e.Element(Tc6 + "inputVariables")?.Elements().Select(v => (string?)v.Attribute("formalParameter") + Modifiers(v)) ?? []) + " -> " +
                           string.Join(",", e.Element(Tc6 + "outputVariables")?.Elements().Select(v => ((string?)v.Attribute("formalParameter"))?.Trim() + Modifiers(v)) ?? []) + "]",
                _ => e.Name.LocalName,
            };
        }

        static string Modifiers(XElement e)
        {
            var parts = new List<string>();
            if ((string?)e.Attribute("negated") == "true") parts.Add("negated");
            if ((string?)e.Attribute("edge") is { } edge && edge != "none") parts.Add("edge=" + edge);
            if ((string?)e.Attribute("storage") is { } storage && storage != "none") parts.Add("storage=" + storage);
            return parts.Count == 0 ? "" : " " + string.Join(" ", parts);
        }
    }

    private static IEnumerable<XElement> Networks(XElement root) =>
        Field(root.Element("XmlArchive")!.Element("Data")!.Element("o")!, "NetworkList")!.Elements();

    private static IEnumerable<XElement> Items(XElement root, int network) => Field(Networks(root).ElementAt(network), "NetworkItems")!.Elements();

    private static XElement? Field(XElement parent, string name) => parent.Elements().FirstOrDefault(e => (string?)e.Attribute("n") == name);

    private static string Edit(string body, Action<XElement> change)
    {
        var root = GraphicalXml.Parse(body);
        change(root);
        return GraphicalXml.Serialize(root);
    }

    private const string LineBreak = "¶NL¶";

    private static string Reindent(string body, string indent)
    {
        var root = GraphicalXml.Parse(GraphicalXml.Minify(body));
        void Walk(XElement e, int depth)
        {
            if (!e.HasElements) return;
            foreach (var child in e.Elements().ToList())
            {
                child.AddBeforeSelf(new XText(LineBreak + string.Concat(Enumerable.Repeat(indent, depth + 1))));
                Walk(child, depth + 1);
            }
            e.Add(new XText(LineBreak + string.Concat(Enumerable.Repeat(indent, depth))));
        }
        Walk(root, 0);
        // The serializer writes a line break in text as a character reference; the layout must be real line breaks.
        return GraphicalXml.Serialize(root).Replace(LineBreak, "\r\n");
    }

    private static string Sequence(string body, string field) =>
        string.Join(",", GraphicalXml.Parse(body).Descendants().Where(e => (string?)e.Attribute("n") == field).Select(e => e.Value));

    private static string TypeNames(string body) =>
        string.Join(",", GraphicalXml.Parse(body).Descendants("Type").Select(t => (string?)t.Attribute("n")));

    private static string Layout(string sent, string stored)
    {
        if (sent == stored) return "byte-identical";
        if (GraphicalXml.PrepareForWrite(sent) == stored) return "as prepared for the write";
        var sentMin = GraphicalXml.IsMinified(GraphicalXml.Parse(sent));
        var storedMin = GraphicalXml.IsMinified(GraphicalXml.Parse(stored));
        return $"re-laid out (sent {(sentMin ? "minified" : "laid out")}, stored {(storedMin ? "minified" : "laid out")}, same model: {GraphicalXml.SameModel(sent, stored)})";
    }

    private static string GraphicalRoot(string? body) =>
        body is null ? "(none)" : System.Text.RegularExpressions.Regex.Match(body.TrimStart(), "^<([A-Za-z]+)") is { Success: true } m ? m.Groups[1].Value : "ST";

    private static string Safe(Func<string> get)
    {
        try { return get(); }
        catch (Exception ex) { return "(" + ex.GetType().Name + ")"; }
    }

    private static string Try<T>(Func<T> get)
    {
        try { return Convert.ToString(get()) ?? "null"; }
        catch (Exception ex) { return "? " + ex.Message; }
    }

    private string OutDir()
    {
        var dir = Path.Combine(_out, Tag, _probe);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Tag =>
        (Environment.GetEnvironmentVariable("TWINCAT_E2E_PROGID") ?? "default").Replace("TcXaeShell.DTE.", "shell") + "_" +
        (Environment.GetEnvironmentVariable("TWINCAT_E2E_TCVERSION") ?? "latest");

    private void Save(string name, string? text)
    {
        if (text is not null)
            File.WriteAllText(Path.Combine(OutDir(), name), text);
    }

    private void Log(string line)
    {
        _log.AppendLine(line);
        _output.WriteLine(line);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    private void Row(params string[] cells) => _rows.Add(string.Join("\t", cells.Select(c => (c ?? "").Replace("\t", " ").Replace("\r", " ").Replace("\n", " "))));

    private void Flush()
    {
        try
        {
            File.WriteAllText(Path.Combine(OutDir(), "log.txt"), _log.ToString());
            File.WriteAllLines(Path.Combine(OutDir(), "results.tsv"), _rows);
        }
        catch (IOException) { }
    }
}
