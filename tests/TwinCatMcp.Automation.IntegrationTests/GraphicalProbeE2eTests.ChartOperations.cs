using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;
using Xunit;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// edit_cfc_elements and edit_sfc_chart against a real XAE (TWINCAT_E2E=1): each case is written through the tool
/// (or edit_plc_object with a declaration), the project is built with no new errors, and the logic in XAE's PLCopen
/// export after the edit must differ from the one before exactly as the case says. Every case starts from the same
/// stored base body.
/// </summary>
public sealed partial class GraphicalProbeE2eTests
{
    /// <summary>A chart case: one or more tool calls (each built from the current body), and the check of the logic after.</summary>
    /// <summary>One case; with <paramref name="Refused"/> the server must refuse the edit with an error that contains it.</summary>
    private sealed record ChartCase(string Name, Func<ChartContext, Task<string>> Run, Func<string, string, string?> Check, string? Refused = null);

    /// <summary>What a case needs to call the tools.</summary>
    private sealed record ChartContext(XaeShellSession Session, SafetyGate Safety, PlcProjectIndex Index, string Path, Func<Task<string>> Body);

    /// <summary>The logic after the edit holds every token of <paramref name="present"/> and none of <paramref name="absent"/>, and is not the base.</summary>
    private static Func<string, string, string?> Logic(string[] present, string[]? absent = null) => (before, after) =>
    {
        if (after == before) return "the logic did not change: " + after;
        foreach (var token in present)
            if (!after.Contains(token, StringComparison.Ordinal)) return $"the logic lacks '{token}': {after}";
        foreach (var token in absent ?? [])
            if (after.Contains(token, StringComparison.Ordinal)) return $"the logic still holds '{token}': {after}";
        return null;
    };

    /// <summary>The logic after the edit is the base logic (a layout change, or an order put back).</summary>
    private static string? SameLogic(string before, string after) => before == after ? null : $"the logic changed: {before} -> {after}";

    private static string CfcId(string body, string kind, string text) =>
        CfcEditor.ListElements(body).First(e => e.Kind == kind && (e.Text == text || e.Instance == text)).Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string SfcId(string body, string kind, string name) =>
        SfcEditor.ListElements(body).First(e => e.Kind == kind && e.Name == name).Id;

    private static CfcElementOperation Cfc(string operation) => new(operation);

    private static SfcOperation Sfc(string operation) => new(operation);

    private static string CfcElementDeclaration(bool second) =>
        "PROGRAM PRG_ElemCfc\r\nVAR\r\n" + string.Concat(new[] { "bA", "bB", "bC", "bD", "bOut1", "bOut2", "bOut3", "bQ" }.Select(v => $"\t{v} : BOOL;\r\n")) +
        "\tfbT : TON;\r\n" + (second ? "\tfbT2 : TON;\r\n" : "") + "\ttEt : TIME;\r\nEND_VAR\r\n";

    /// <summary>bOut1 := bA AND bB; fbT(IN := bC, PT := T#1S); bQ := fbT.Q; tEt := fbT.ET (the base of the CFC reaction probe).</summary>
    private static string CfcElementBase()
    {
        var b = new CfcBuilder(CfcBuilder.LegacyBuild);
        var inA = b.Input("bA", 0, 0);
        var inB = b.Input("bB", 0, 40);
        var inC = b.Input("bC", 0, 120);
        var inPt = b.Input("T#1S", 0, 160);
        var and = b.Box("AND", "", ["", ""], [""], "Operator", 100, 0);
        var out1 = b.Output("bOut1", 250, 0);
        var ton = b.Box("TON", "fbT", ["IN", "PT"], ["Q", "ET"], "FunctionBlock", 100, 120);
        var outQ = b.Output("bQ", 250, 120);
        var outEt = b.Output("tEt", 250, 160);
        return CfcBuilder.Body(Fixture("cfc-elements.xml"),
        [
            inA, inB, inC, inPt, and, out1, ton, outQ, outEt,
            b.Connection(inA.Out(), and.In(0)), b.Connection(inB.Out(), and.In(1)), b.Connection(and.Out(), out1.In()),
            b.Connection(inC.Out(), ton.In(0)), b.Connection(inPt.Out(), ton.In(1)), b.Connection(ton.Out(0), outQ.In()), b.Connection(ton.Out(1), outEt.In()),
        ]);
    }

    private static async Task<string> CfcTool(ChartContext c, CfcElementOperation[] ops, int? allowRemoval = null)
    {
        c.Index.Invalidate();
        return await PlcChartElementTools.EditCfcElements(c.Session, c.Safety, c.Index, c.Path, ops, allowRemoval: allowRemoval);
    }

    private static async Task<string> SfcTool(ChartContext c, SfcOperation[] ops, int? allowRemoval = null)
    {
        c.Index.Invalidate();
        return await PlcChartElementTools.EditSfcChart(c.Session, c.Safety, c.Index, c.Path, ops, allowRemoval: allowRemoval);
    }

    private IEnumerable<ChartCase> CfcCases() =>
    [
        new("cfc_add_box operator with input and output", async c => await CfcTool(c,
            [
                Cfc("cfc_add_box") with { BoxType = "OR" },
                Cfc("cfc_add_input") with { Text = "bD", DestElementId = "@1", DestPin = "1" },
                Cfc("cfc_add_input") with { Text = "bA", DestElementId = "@1", DestPin = "2" },
                Cfc("cfc_add_output") with { Text = "bOut2", SourceElementId = "@1" },
            ]), Logic(["OR[", "<-bD", "out bOut2[OR#"])),
        new("cfc_disconnect and cfc_connect", async c =>
        {
            var body = await c.Body();
            var and = CfcId(body, "box", "AND");
            return await CfcTool(c,
            [
                Cfc("cfc_disconnect") with { DestElementId = and, DestPin = "2" },
                Cfc("cfc_connect") with { SourceElementId = CfcId(body, "input", "bC"), DestElementId = and, DestPin = "2" },
            ]);
        }, Logic(["<-bC]"], ["<-bB"])),
        new("cfc_delete_element", async c => await CfcTool(c, [Cfc("cfc_delete_element") with { ElementId = CfcId(await c.Body(), "output", "bOut1") }], allowRemoval: 2),
            Logic(["out bQ"], ["out bOut1"])),
        new("cfc_set_pin negated", async c => await CfcTool(c, [Cfc("cfc_set_pin") with { ElementId = CfcId(await c.Body(), "box", "AND"), Pin = "1", Negated = true }]),
            Logic([" neg:"])),
        new("cfc_set_pin set", async c => await CfcTool(c, [Cfc("cfc_set_pin") with { ElementId = CfcId(await c.Body(), "output", "bQ"), Pin = "1", SetReset = "set" }]),
            Logic(["set"]),
            // 4024 stores the output pin as CFCInputPin and built a set written there as a plain assignment.
            Refused: CfcBuilder.LegacyBuild ? "plain assignment" : null),
        new("cfc_set_text", async c => await CfcTool(c, [Cfc("cfc_set_text") with { ElementId = CfcId(await c.Body(), "output", "bOut1"), Text = "bOut3" }]),
            Logic(["out bOut3"], ["out bOut1"])),
        new("cfc_move", async c => await CfcTool(c, [Cfc("cfc_move") with { ElementId = CfcId(await c.Body(), "box", "AND"), X = 30, Y = 30 }]),
            SameLogic),
        new("cfc_set_execution_order", async c => await CfcTool(c, [Cfc("cfc_set_execution_order") with { ElementId = CfcId(await c.Body(), "box", "fbT"), Order = 1 }]),
            Logic(["1:TON fbT"])),
        new("cfc_set_execution_order byDataFlow", async c =>
        {
            var body = await c.Body();
            return await CfcTool(c,
            [
                Cfc("cfc_set_execution_order") with { ElementId = CfcId(body, "output", "bOut1"), Order = 1 },
                Cfc("cfc_set_execution_order") with { ByDataFlow = true },
            ]);
        }, SameLogic),
        new("cfc_clean", async c =>
        {
            // A dangling connection put in with the bare setter, as TwinCAT itself sometimes stores one; cfc_clean removes it.
            var body = await c.Body();
            var dangling = CfcEdit(body, root => CfcItems(root).Add(System.Xml.Linq.XElement.Parse(new CfcBuilder(CfcBuilder.LegacyBuild, 990000).Connection(990900, 990901).Xml)));
            var raw = await RawWriteAsync(c.Path, dangling, CancellationToken.None);
            if (raw != "ok") return $"{{\"Succeeded\":false,\"Error\":\"bare setter: {raw}\"}}";
            return await CfcTool(c, [Cfc("cfc_clean") with { Confirm = true }], allowRemoval: 1);
        }, SameLogic),
        new("cfc_add_box with a new instance (edit_plc_object)", async c =>
        {
            c.Index.Invalidate();
            return await AutomationTools.EditPlcObject(c.Session, c.Safety, c.Index, c.Path,
                newDeclarationText: CfcElementDeclaration(second: true),
                cfcOperations:
                [
                    Cfc("cfc_add_box") with { BoxType = "TON", Instance = "fbT2" },
                    Cfc("cfc_add_input") with { Text = "bD", DestElementId = "@1", DestPin = "IN" },
                    Cfc("cfc_add_input") with { Text = "T#2S", DestElementId = "@1", DestPin = "PT" },
                    Cfc("cfc_add_output") with { Text = "bOut2", SourceElementId = "@1", SourcePin = "Q" },
                ]);
        }, Logic(["TON fbT2[IN<-bD,PT<-T#2S]", "out bOut2[TON#"])),
    ];

    private IEnumerable<ChartCase> SfcCases() =>
    [
        new("sfc_rename_step", async c => await SfcTool(c, [Sfc("sfc_rename_step") with { Step = "Run", NewName = "Work" }]),
            Logic(["S:Work"], ["S:Run"])),
        new("sfc_rename_step with jump", async c => await SfcTool(c, [Sfc("sfc_rename_step") with { Step = "Init", NewName = "Start" }]),
            Logic(["S:Start*", "J:Start"], ["S:Init", "J:Init"])),
        new("sfc_add_step_transition", async c => await SfcTool(c, [Sfc("sfc_add_step_transition") with { Step = "Run", NewName = "Run2", Condition = "bC" }]),
            Logic(["S:Run2", "T:bC"])),
        new("sfc_set_transition", async c => await SfcTool(c, [Sfc("sfc_set_transition") with { Step = "Init", Condition = "bC" }]),
            Logic(["T:bC"], ["T:bA"])),
        new("sfc_add_branch alternative", async c => await SfcTool(c, [Sfc("sfc_add_branch") with { Step = "Run", Kind = "alternative", Branches = ["bC"] }]),
            Logic(["altDiv", "T:bC", "altConv"])),
        new("sfc_add_branch parallel", async c => await SfcTool(c, [Sfc("sfc_add_branch") with { Step = "Init", Kind = "parallel", Branches = ["Run4"] }]),
            Logic(["parDiv", "S:Run4", "parConv"])),
        new("sfc_add_jump", async c =>
        {
            var first = await SfcTool(c, [Sfc("sfc_add_branch") with { Step = "Run", Kind = "alternative", Branches = ["bC"] }]);
            if (!JsonDocument.Parse(first).RootElement.GetProperty("Succeeded").GetBoolean()) return first;
            var transition = SfcId(await c.Body(), "Transition", "bC");
            return await SfcTool(c, [Sfc("sfc_add_jump") with { ElementId = transition, Target = "Init" }]);
        }, Logic(["altDiv", "T:bC", "J:Init<-T:bC"])),
        new("sfc_delete_step", async c => await SfcTool(c, [Sfc("sfc_delete_step") with { Step = "Run", ConfirmRemovals = true }]),
            Logic(["S:Init*", "T:bA"], ["S:Run", "T:bB"])),
        new("sfc_delete_step with allowRemoval", async c => await SfcTool(c, [Sfc("sfc_delete_step") with { Step = "Run" }], allowRemoval: 2),
            Logic(["S:Init*", "T:bA"], ["S:Run", "T:bB"])),
        new("sfc_set_action_association N", async c => await SfcTool(c, [Sfc("sfc_set_action_association") with { Step = "Init", Action = "ActRun" }]),
            Logic(["A:N  ActRun"])),
        new("sfc_set_action_association L with time", async c => await SfcTool(c, [Sfc("sfc_set_action_association") with { Step = "Init", Action = "ActRun", Qualifier = "L", Time = "T#2S" }]),
            Logic(["A:L T#2S ActRun"])),
        new("sfc_set_initial_step", async c => await SfcTool(c, [Sfc("sfc_set_initial_step") with { Step = "Run" }]),
            Logic(["S:Run*"], ["S:Init*"])),
    ];

    [XaeScratchE2eFact]
    public async Task Cfc_operations_write_build_and_export()
    {
        await ChartOperationsAsync("cfc-operations", "PRG_ElemCfc", "CFC", CfcElementDeclaration(second: false), CfcElementBase(), [], CfcCases(), CfcLogic,
            restoreDeclaration: CfcElementDeclaration(second: false));
    }

    private const string ComposerDeclaration =
        "PROGRAM PRG_ElemStruct\r\nVAR\r\n\tbA : BOOL;\r\n\tbX : BOOL;\r\n\tnB : INT;\r\n\tnY : INT;\r\n\tnOther : INT;\r\n\tstIn : ST_Pair;\r\n\tstOut : ST_Pair;\r\nEND_VAR\r\n";

    /// <summary>stOut := ST_Pair(a := bA, b := nB); bX := stIn.a; nY := stIn.b (a composer and a selector, as probe 9 stored them).</summary>
    private static string ComposerBase()
    {
        var b = new CfcBuilder(CfcBuilder.LegacyBuild);
        var a = b.Input("bA", 0, 0);
        var n = b.Input("nB", 0, 40);
        var composer = b.Composer(["a", "b"], ["a", "b", "ST_Pair"], 100, 0);
        var stOut = b.Output("stOut", 250, 0);
        var stIn = b.Input("stIn", 0, 120);
        var selector = b.Selector(["a", "b"], ["ST_Pair", "a", "b"], 100, 120);
        var x = b.Output("bX", 250, 120);
        var y = b.Output("nY", 250, 160);
        return CfcBuilder.Body(Fixture("cfc-elements.xml"),
        [
            a, n, composer, stOut, stIn, selector, x, y,
            b.Connection(a.Out(), composer.In(0)), b.Connection(n.Out(), composer.In(1)), b.Connection(composer.Out(), stOut.In()),
            b.Connection(stIn.Out(), selector.In()), b.Connection(selector.Out(0), x.In()), b.Connection(selector.Out(1), y.In()),
        ]);
    }

    /// <summary>The operations on composers and selectors, and new outputs on a body that has no output element left.</summary>
    private IEnumerable<ChartCase> ComposerCases() =>
    [
        new("cfc_clean keeps composer and selector connections", async c => await CfcTool(c, [Cfc("cfc_clean") with { Confirm = true }]), SameLogic),
        // An output with nothing at its input does not build, so the output goes with the composer or selector.
        new("cfc_delete_element composer", async c =>
        {
            var body = await c.Body();
            return await CfcTool(c,
            [
                Cfc("cfc_delete_element") with { ElementId = CfcId(body, "composer", "ST_Pair") },
                Cfc("cfc_delete_element") with { ElementId = CfcId(body, "output", "stOut") },
            ], allowRemoval: 5);
        }, Logic(["stIn"], ["bA", "nB", "stOut"])),
        new("cfc_delete_element selector", async c =>
        {
            var body = await c.Body();
            return await CfcTool(c,
            [
                Cfc("cfc_delete_element") with { ElementId = CfcId(body, "selector", "ST_Pair") },
                Cfc("cfc_delete_element") with { ElementId = CfcId(body, "output", "bX") },
                Cfc("cfc_delete_element") with { ElementId = CfcId(body, "output", "nY") },
            ], allowRemoval: 6);
        }, Logic(["bA"], ["stIn", "bX", "nY"])),
        new("cfc_disconnect and cfc_add_input on a composer member", async c =>
        {
            var composer = CfcId(await c.Body(), "composer", "ST_Pair");
            return await CfcTool(c,
            [
                Cfc("cfc_disconnect") with { DestElementId = composer, DestPin = "b" },
                Cfc("cfc_add_input") with { Text = "nOther", DestElementId = composer, DestPin = "b" },
            ]);
        }, Logic(["nOther"], ["nB"])),
        new("cfc_set_execution_order byDataFlow after the selector", async c =>
        {
            var body = await c.Body();
            var running = CfcEditor.ListElements(body).Count(e => e.Order > 0);
            return await CfcTool(c,
            [
                Cfc("cfc_set_execution_order") with { ElementId = CfcId(body, "selector", "ST_Pair"), Order = running },
                Cfc("cfc_set_execution_order") with { ByDataFlow = true },
            ]);
        }, SameLogic),
        new("cfc_add_output on a body without outputs", async c =>
        {
            var body = await c.Body();
            return await CfcTool(c,
            [
                Cfc("cfc_delete_element") with { ElementId = CfcId(body, "output", "stOut") },
                Cfc("cfc_delete_element") with { ElementId = CfcId(body, "output", "bX") },
                Cfc("cfc_delete_element") with { ElementId = CfcId(body, "output", "nY") },
                Cfc("cfc_add_output") with { Text = "bX", SourceElementId = CfcId(body, "selector", "ST_Pair"), SourcePin = "a" },
            ], allowRemoval: 4);
        }, Logic(["out bX"], ["out nY", "out stOut"])),
        new("cfc_add_output set on a body without outputs", async c =>
        {
            var body = await c.Body();
            return await CfcTool(c,
            [
                Cfc("cfc_delete_element") with { ElementId = CfcId(body, "output", "stOut") },
                Cfc("cfc_delete_element") with { ElementId = CfcId(body, "output", "bX") },
                Cfc("cfc_delete_element") with { ElementId = CfcId(body, "output", "nY") },
                Cfc("cfc_add_output") with { Text = "bX", SourceElementId = CfcId(body, "selector", "ST_Pair"), SourcePin = "a", SetReset = "set" },
            ], allowRemoval: 4);
        }, Logic(["out bX", "set"], ["out nY", "out stOut"]),
            // A 4024 body shows no build: the output pin is CFCInputPin, where XAE builds a set as a plain assignment.
            Refused: CfcBuilder.LegacyBuild ? "CFCInputPinWithSetReset" : null),
    ];

    [XaeScratchE2eFact]
    public async Task Cfc_composer_operations_write_build_and_export()
    {
        await ChartOperationsAsync("cfc-composer-operations", "PRG_ElemStruct", "CFC", ComposerDeclaration, ComposerBase(), [], ComposerCases(), CfcLogic,
            restoreDeclaration: null, setup: async (session, ct) =>
            {
                var dut = await session.CreatePlcObjectAsync(Root, "ST_Pair", "Struct", new PlcObjectCreateOptions(), "e2e", ct);
                Assert.True(dut.Succeeded, dut.Error);
                Assert.True((await session.WritePlcObjectCodeAsync(Root + "^ST_Pair", false, PairType, false, "e2e", ct)).Succeeded);
            });
    }

    [XaeScratchE2eFact]
    public async Task Sfc_operations_write_build_and_export()
    {
        const string declaration = "PROGRAM PRG_ElemSfc\r\nVAR\r\n\tbA : BOOL;\r\n\tbB : BOOL;\r\n\tbC : BOOL;\r\n\tbOut1 : BOOL;\r\nEND_VAR\r\n";
        await ChartOperationsAsync("sfc-operations", "PRG_ElemSfc", "SFC", declaration, Fixture("sfc-step-transition-jump.xml"), ["ActRun"], SfcCases(), SfcLogic,
            restoreDeclaration: null);
    }

    private async Task ChartOperationsAsync(string probe, string pou, string language, string declaration, string baseBody, string[] actions,
        IEnumerable<ChartCase> cases, Func<string, string, string> logicOf, string? restoreDeclaration, Func<XaeShellSession, CancellationToken, Task>? setup = null)
    {
        var failures = new List<string>();
        var completed = false;
        await RunProbeAsync(probe, async (session, ct) =>
        {
            var path = Root + "^" + pou;
            if (setup is not null)
                await setup(session, ct);
            var created = await session.CreatePlcObjectAsync(Root, pou, "Pou", new PlcObjectCreateOptions(PouType: "Program", Language: language), "e2e", ct);
            Assert.True(created.Succeeded, created.Error);
            Assert.True((await session.WritePlcObjectCodeAsync(path, false, declaration, false, "e2e", ct)).Succeeded);
            foreach (var action in actions)
            {
                var made = await session.CreatePlcObjectAsync(path, action, "Action", new PlcObjectCreateOptions(Language: "ST"), "e2e", ct);
                Assert.True(made.Succeeded, made.Error);
                Assert.True((await session.WritePlcObjectCodeAsync(path + "^" + action, true, "bOut1 := TRUE;\r\n", false, "e2e", ct)).Succeeded);
            }
            await CallFromMainAsync(ct, pou);
            await ChartResetAsync(path, baseBody, "the base", ct);
            Assert.True((await session.SaveAllAsync("e2e", ct)).Succeeded);
            var baseBuild = await BuildProbeAsync(ct);
            Assert.True(baseBuild.Succeeded, $"the base of {pou} does not build: {CompilerLines(await BuildOutputErrorsAsync(ct))}");
            var baseErrors = baseBuild.Errors.Where(e => e.Severity == "Error").Select(e => e.Description).ToHashSet();
            var baseRaw = await ExportAsync(pou, $"{pou}-base", ct) ?? throw new InvalidOperationException($"export of {pou} failed");
            var baseLogic = logicOf(baseRaw, pou);
            Log($"{pou} base logic: {baseLogic}");
            var stored = (await RawReadAsync(path, ct))!;

            using var index = new PlcProjectIndex(_scratch);
            var safety = new SafetyGate(Options.Create(new SafetyOptions()), new OperationAuditLog(Path.Combine(_scratch, "audit.log"), NullLogger<OperationAuditLog>.Instance));
            var context = new ChartContext(session, safety, index, path, async () => (await RawReadAsync(path, ct))!);
            Row("pou", "case", "write", "build", "export", "notes");
            foreach (var c in cases)
            {
                if (restoreDeclaration is not null)
                    Assert.True((await session.WritePlcObjectCodeAsync(path, false, restoreDeclaration, false, "e2e", ct)).Succeeded);
                await ChartResetAsync(path, stored, c.Name, ct);
                string json;
                try { json = await c.Run(context); }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { json = JsonSerializer.Serialize(new { Succeeded = false, Error = ex.Message }); }
                var outcome = c.Refused is null
                    ? await CheckChartCaseAsync(pou, c.Name, json, c.Check, baseLogic, baseErrors, logicOf, ct)
                    : CheckRefusal(pou, c.Name, json, c.Refused);
                if (outcome is not null)
                    failures.Add($"{pou} {c.Name}: {outcome}");
            }
            if (restoreDeclaration is not null)
                Assert.True((await session.WritePlcObjectCodeAsync(path, false, restoreDeclaration, false, "e2e", ct)).Succeeded);
            await ChartResetAsync(path, stored, "the end", ct);
            completed = true;
        });
        Assert.True(completed, "the run ended early (a dialog or a crash); see log.txt");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// Puts a body back with the bare setter: a reset is test setup, not an edit, and the server refuses the structural
    /// changes no probe has shown (removing a branch, for example), which a reset after a case makes.
    /// </summary>
    private async Task ChartResetAsync(string path, string body, string before, CancellationToken ct)
    {
        var written = await RawWriteAsync(path, body, ct);
        Assert.True(written == "ok", $"reset before {before}: {written}");
    }

    private string? CheckRefusal(string pou, string name, string json, string expected)
    {
        var result = JsonDocument.Parse(json).RootElement;
        var error = result.TryGetProperty("Error", out var e) ? e.GetString() ?? "" : "";
        var refused = !(result.TryGetProperty("Succeeded", out var s) && s.GetBoolean()) && error.Contains(expected, StringComparison.Ordinal);
        Row(pou, name, refused ? "refused as expected" : "NOT refused", "-", "-", error.Length > 300 ? error[..300] : error);
        return refused ? null : $"expected a refusal containing '{expected}': {json}";
    }

    private async Task<string?> CheckChartCaseAsync(string pou, string name, string json, Func<string, string, string?> check, string baseLogic,
        HashSet<string> baseErrors, Func<string, string, string> logicOf, CancellationToken ct)
    {
        var result = JsonDocument.Parse(json).RootElement;
        var succeeded = result.TryGetProperty("Succeeded", out var s) && s.GetBoolean();
        var notes = result.TryGetProperty("Notes", out var n) && n.ValueKind == JsonValueKind.Array ? string.Join(" | ", n.EnumerateArray().Select(x => x.GetString())) : "";
        // Short file names: XAE's export fails on paths near 260 characters.
        var slug = new string(name.Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray());
        var file = $"{pou}-{(slug.Length > 28 ? slug[..28] : slug)}";
        Save($"{file}.result.json", json);
        if (!succeeded)
        {
            Row(pou, name, "failed", "-", "-", json.Length > 600 ? json[..600] : json);
            return "write failed: " + (result.TryGetProperty("Error", out var e) ? e.GetString() : json);
        }
        var build = await BuildProbeAsync(ct);
        var errors = build.Errors.Where(x => x.Severity == "Error").Select(x => x.Description).Where(d => !baseErrors.Contains(d)).ToList();
        var buildText = build.Succeeded && errors.Count == 0 ? "ok" : $"failed: {string.Join(" | ", errors)} {(build.Succeeded ? "" : CompilerLines(await BuildOutputErrorsAsync(ct)))}";
        var afterRaw = await ExportAsync(pou, file, ct);
        string? exportText;
        if (afterRaw is null)
        {
            exportText = "export failed";
        }
        else
        {
            var logic = logicOf(afterRaw, pou);
            Log($"{pou} {name} logic: {logic}");
            exportText = logic.Length == 0 ? "the POU is missing from the export" : check(baseLogic, logic);
        }
        Row(pou, name, "ok", buildText, exportText ?? "as expected", notes);
        if (buildText != "ok") return "build: " + buildText;
        return exportText;
    }
}
