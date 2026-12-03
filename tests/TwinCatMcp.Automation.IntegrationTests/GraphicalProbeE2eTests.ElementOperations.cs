using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;
using Xunit;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// edit_plc_network_elements against a real XAE (TWINCAT_E2E=1): each operation is written through the tool, the
/// project is built, and XAE's PLCopen export before and after must differ only where the operation says. FBD runs
/// every operation; LD runs the ones whose storage differs from FBD. The base body is written before each case, so
/// every case starts from the same stored body.
/// </summary>
public sealed partial class GraphicalProbeE2eTests
{
    private const string FbCount =
        "FUNCTION_BLOCK FB_Count\r\nVAR_INPUT\r\n\tbUp : BOOL;\r\n\tnMax : INT;\r\nEND_VAR\r\nVAR_OUTPUT\r\n\tbFull : BOOL;\r\n\tnCount : INT;\r\nEND_VAR\r\n";

    private const string FbCount2 = "FUNCTION_BLOCK FB_Count2 EXTENDS FB_Count\r\nVAR_INPUT\r\n\tbReset : BOOL;\r\nEND_VAR\r\n";

    private static string ElementDeclaration(string name, string counterType) =>
        $"PROGRAM {name}\r\nVAR\r\n" + string.Concat(new[] { "bA", "bB", "bC", "bD", "bE", "bF", "bOut1", "bOut2", "bOut3", "bOut4", "bOut5", "bOut6", "bQ" }.Select(v => $"\t{v} : BOOL;\r\n")) +
        $"\tfbT : TON;\r\n\tfbT2 : TON;\r\n\tfbC : {counterType};\r\n\ttEt : TIME;\r\n\tnC : INT;\r\nEND_VAR\r\n";

    /// <summary>
    /// 1 jump to lblEnd when bF; 2 bOut1 := bA AND bB; 3 bOut2 := (bC OR bD) AND bE; 4 bOut3 S= bA;
    /// 5 bOut4 := TON fbT (IN bA, PT T#1S); 6 label lblEnd, bOut5 := bB.
    /// </summary>
    private static string ElementBase(string mode)
    {
        var b = new NwlBuilder();
        return NwlBuilder.Body(mode, [
            b.Network(b.Assign([("lblEnd", 4)], b.Operand("bF"))),
            b.Network(b.Assign([("bOut1", 0)], b.Operator("AND", "And", [b.Operand("bA"), b.Operand("bB")], [0, 0]))),
            b.Network(b.Assign([("bOut2", 0)], b.Operator("AND", "And", [b.Operator("OR", "Or", [b.Operand("bC"), b.Operand("bD")], [0, 0]), b.Operand("bE")], [0, 0]))),
            b.Network(b.Assign([("bOut3", 2)], b.Operand("bA"))),
            b.Network(b.Assign([("bOut4", 0)], b.FunctionBlock("TON", "fbT", [("IN", "BOOL"), ("PT", "TIME")], [b.Operand("bA"), b.Operand("T#1S", type: "TIME")],
                // ET unconnected as XAE's editor stores it: an empty name. A null name keeps the POU out of the 4024 compile
                // (docs/GRAPHICAL_PROBES.md, section 14).
                [("Q", "BOOL"), ("ET", "TIME")], [null, UnnamedOperand(b, "<n n=\"Type\" />", lvalue: true)], [0, 0]))),
            b.Network(b.Assign([("bOut5", 0)], b.Operand("bB")), label: "lblEnd"),
        ]);
    }

    /// <summary>One case: the operations (built from the stored body's elements), the removals they may make, and the check of the export.</summary>
    /// <param name="LegacyLd">The export check for LD on 3.1.4024, when its LD export does not show the change.</param>
    /// <param name="Stored">A check of the stored body after the write (null when it is fine), run on every build.</param>
    private sealed record ElementCase(string Name, Func<string, NwlElementOperation[]> Operations, int? AllowRemoval, ExportCheck Check, bool Ld = true,
        ExportCheck? LegacyLd = null, Func<string, string?>? Stored = null);

    /// <summary>Returns null when the export after the edit differs from the one before exactly as expected, otherwise what is wrong.</summary>
    private delegate string? ExportCheck(Dictionary<int, string> before, Dictionary<int, string> after, string beforeRaw, string afterRaw);

    private static NwlElementOperation Op(string operation) => new(operation);

    private static string Id(string body, int network, string kind, string name)
        => NwlEditor.ListElements(body).First(e => e.Network == network && e.Kind == kind && e.Name == name).Id;

    private static string NetworkId(string body, int network) => NwlEditor.ListElements(body).First(e => e.Network == network).NetworkId!;

    private static IEnumerable<ElementCase> ElementCases() =>
    [
        new("rename_operand one", s => [Op("rename_operand") with { ElementId = Id(s, 2, "operand", "bA"), NewName = "bF" }], null,
            Changed([2], (2, "bF"))),
        new("rename_operand body", s => [Op("rename_operand") with { OldName = "bB", NewName = "bE" }], null,
            Changed([2, 6], (2, "bE"), (6, "bE"))),
        new("set_operand_text", s => [Op("set_operand_text") with { ElementId = Id(s, 5, "operand", "T#1S"), Text = "T#2S" }], null,
            Changed([5], (5, "T#2S"))),
        new("set_pin_modifier operand", s => [Op("set_pin_modifier") with { ElementId = Id(s, 2, "box", "AND"), Pin = 1, Modifier = "negated" }], null,
            Changed([2], (2, "negated"))),
        new("set_pin_modifier edge", s => [Op("set_pin_modifier") with { ElementId = Id(s, 2, "box", "AND"), Pin = 2, Modifier = "rising" }], null,
            Changed([2], (2, "rising"))),
        // In LD, 3.1.4024.78 compiles this negation but its PLCopen export does not show it (docs/GRAPHICAL_PROBES.md, section 14):
        // there the other networks must stay the same, and the stored body must hold the negation.
        new("set_pin_modifier box", s => [Op("set_pin_modifier") with { ElementId = Id(s, 3, "box", "AND"), Pin = 1, Modifier = "negated" }], null,
            Changed([3], (3, "negated")), LegacyLd: OthersUnchanged(3),
            Stored: s => NwlEditor.ListElements(s).Any(e => e is { Network: 3, Kind: "box", Name: "OR" } && e.Detail.Contains("negated")) ? null : "the OR box of network 3 is not negated in the stored body"),
        new("set_coil_kind reset", s => [Op("set_coil_kind") with { ElementId = Id(s, 4, "coil (set)", "bOut3"), Kind = "reset" }], null,
            Changed([4], (4, "reset"))),
        new("set_coil_kind negated", s => [Op("set_coil_kind") with { ElementId = Id(s, 2, "coil", "bOut1"), Kind = "negated" }], null,
            Changed([2], (2, "negated"))),
        new("set_network_title", s => [Op("set_network_title") with { NetworkId = NetworkId(s, 2), Text = "Output one" }], null,
            Raw([], "Output one")),
        new("set_network_comment", s => [Op("set_network_comment") with { NetworkId = NetworkId(s, 2), Text = "First line\nSecond line" }], null,
            Raw([], "Second line")),
        new("set_network_label", s => [Op("set_network_label") with { NetworkId = NetworkId(s, 6), Text = "lblDone", UpdateJumps = true }], null,
            Raw(null, "lblDone", "lblEnd")),
        new("set_network_commented_out", s => [Op("set_network_commented_out") with { NetworkId = NetworkId(s, 2), CommentedOut = true }], null,
            Raw(null, null)),
        new("move_network", s => [Op("move_network") with { NetworkId = NetworkId(s, 2), Position = 4 }], null,
            Mapped(6, new() { [1] = 1, [2] = 3, [3] = 4, [4] = 2, [5] = 5, [6] = 6 })),
        new("duplicate_network", s => [Op("duplicate_network") with { NetworkId = NetworkId(s, 2) }], null,
            Mapped(7, new() { [1] = 1, [2] = 2, [3] = 2, [4] = 3, [5] = 4, [6] = 5, [7] = 6 })),
        new("delete_network", s => [Op("delete_network") with { NetworkId = NetworkId(s, 2) }], null,
            Mapped(5, new() { [1] = 1, [2] = 3, [3] = 4, [4] = 5, [5] = 6 })),
        new("add_operator_input", s => [Op("add_operator_input") with { ElementId = Id(s, 2, "box", "AND"), Text = "bC" }], null,
            Changed([2], (2, "bC"))),
        new("append_coil", s => [Op("append_coil") with { NetworkId = NetworkId(s, 2), Text = "bOut6" }], null,
            Changed([2], (2, "bOut6"))),
        new("add_fb_call standard", s => [Op("add_fb_call") with
            {
                BoxType = "TON", Instance = "fbT2", Inputs = new() { ["IN"] = "bA", ["PT"] = "T#3S" }, Outputs = new() { ["Q"] = "bQ", ["ET"] = "tEt" },
            }], null, Added(7, "fbT2")),
        new("add_fb_call project", s => [Op("add_fb_call") with
            {
                BoxType = "FB_Count", Instance = "fbC", Inputs = new() { ["bUp"] = "bA", ["nMax"] = "5" }, Outputs = new() { ["nCount"] = "nC" },
            }], null, Added(7, "fbC")),
    ];

    /// <summary>Only <paramref name="changed"/> networks differ; each listed network now holds the token.</summary>
    private static ExportCheck Changed(int[] changed, params (int Network, string Token)[] tokens) => (before, after, _, _) =>
    {
        if (after.Count != before.Count) return $"{before.Count} networks before, {after.Count} after";
        foreach (var (n, text) in before)
        {
            var now = after.GetValueOrDefault(n);
            if (changed.Contains(n) && now == text) return $"network {n} did not change: {text}";
            if (!changed.Contains(n) && now != text) return $"network {n} changed: {text} -> {now}";
        }
        foreach (var (n, token) in tokens)
        {
            if (!after.GetValueOrDefault(n, "").Contains(token, StringComparison.OrdinalIgnoreCase))
                return $"network {n} lacks '{token}': {after.GetValueOrDefault(n)}";
        }
        return null;
    };

    /// <summary>Every network but <paramref name="network"/> is the same; that one is not checked.</summary>
    private static ExportCheck OthersUnchanged(int network) => (before, after, _, _) =>
    {
        if (after.Count != before.Count) return $"{before.Count} networks before, {after.Count} after";
        foreach (var (n, text) in before)
        {
            if (n != network && after.GetValueOrDefault(n) != text) return $"network {n} changed: {text} -> {after.GetValueOrDefault(n)}";
        }
        return null;
    };

    /// <summary>The logic is the same in every network (null: not checked), the raw export holds <paramref name="present"/> and not <paramref name="absent"/>.</summary>
    private static ExportCheck Raw(int[]? changed, string? present, string? absent = null) => (before, after, beforeRaw, afterRaw) =>
    {
        if (changed is not null && Changed(changed)(before, after, beforeRaw, afterRaw) is { } logic) return logic;
        if (present is not null && !afterRaw.Contains(present)) return $"the export lacks '{present}'";
        if (absent is not null && afterRaw.Contains(absent)) return $"the export still holds '{absent}'";
        if (StripVolatile(beforeRaw) == StripVolatile(afterRaw)) return "the export did not change";
        return null;
    };

    /// <summary>The networks after the edit are the networks before, in the order <paramref name="map"/> gives (after -> before).</summary>
    private static ExportCheck Mapped(int count, Dictionary<int, int> map) => (before, after, _, _) =>
    {
        if (after.Count != count) return $"{count} networks expected, {after.Count} found";
        foreach (var (n, from) in map)
        {
            if (after.GetValueOrDefault(n) != before.GetValueOrDefault(from))
                return $"network {n} should be network {from} from before: {before.GetValueOrDefault(from)} -> {after.GetValueOrDefault(n)}";
        }
        return null;
    };

    /// <summary>One network added at <paramref name="at"/> holding <paramref name="token"/>; the others unchanged.</summary>
    private static ExportCheck Added(int at, string token) => (before, after, _, _) =>
    {
        if (after.Count != before.Count + 1) return $"{before.Count + 1} networks expected, {after.Count} found";
        foreach (var (n, text) in before)
        {
            var now = after.GetValueOrDefault(n < at ? n : n + 1);
            if (now != text) return $"network {n} changed: {text} -> {now}";
        }
        return after.GetValueOrDefault(at, "").Contains(token) ? null : $"network {at} lacks '{token}': {after.GetValueOrDefault(at)}";
    };

    /// <summary>The export without its creation time and content header (they change on every export).</summary>
    private static string StripVolatile(string export) =>
        System.Text.RegularExpressions.Regex.Replace(export, "(creationDateTime|modificationDateTime)=\"[^\"]*\"", "");

    [XaeScratchE2eFact]
    public async Task Element_operations_write_build_and_export()
    {
        var failures = new List<string>();
        var completed = false;
        await RunProbeAsync("element-operations", async (session, ct) =>
        {
            var created = await session.CreatePlcObjectAsync(Root, "FB_Count", "Pou", new PlcObjectCreateOptions(PouType: "FunctionBlock", Language: "ST"), "e2e", ct);
            Assert.True(created.Succeeded, created.Error);
            Assert.True((await session.WritePlcObjectCodeAsync(Root + "^FB_Count", false, FbCount, false, "e2e", ct)).Succeeded);
            Assert.True((await session.WritePlcObjectCodeAsync(Root + "^FB_Count", true, "IF bUp THEN\r\n\tnCount := nCount + 1;\r\nEND_IF\r\nbFull := nCount >= nMax;\r\n", false, "e2e", ct)).Succeeded);
            created = await session.CreatePlcObjectAsync(Root, "FB_Count2", "Pou", new PlcObjectCreateOptions(PouType: "FunctionBlock", Language: "ST"), "e2e", ct);
            Assert.True(created.Succeeded, created.Error);
            Assert.True((await session.WritePlcObjectCodeAsync(Root + "^FB_Count2", false, FbCount2, false, "e2e", ct)).Succeeded);

            var pous = new[] { ("PRG_ElemFbd", "FBD", "Fbd"), ("PRG_ElemLd", "LD", "Ld") };
            foreach (var (pou, language, _) in pous)
            {
                created = await session.CreatePlcObjectAsync(Root, pou, "Pou", new PlcObjectCreateOptions(PouType: "Program", Language: language), "e2e", ct);
                Assert.True(created.Succeeded, created.Error);
                Assert.True((await session.WritePlcObjectCodeAsync(Root + "^" + pou, false, ElementDeclaration(pou, "FB_Count"), false, "e2e", ct)).Succeeded);
            }
            await CallFromMainAsync(ct, pous.Select(p => p.Item1).ToArray());
            Assert.True((await session.SaveAllAsync("e2e", ct)).Succeeded);

            using var index = new PlcProjectIndex(_scratch);
            var safety = new SafetyGate(Options.Create(new SafetyOptions()), new OperationAuditLog(Path.Combine(_scratch, "audit.log"), NullLogger<OperationAuditLog>.Instance));
            Row("pou", "case", "write", "build", "export", "notes");

            foreach (var (pou, _, mode) in pous)
            {
                var path = Root + "^" + pou;
                var baseWrite = await session.WritePlcObjectCodeAsync(path, true, ElementBase(mode), false, "e2e", ct);
                Assert.True(baseWrite.Succeeded, baseWrite.Error);
                var baseBuild = await BuildProbeAsync(ct);
                Assert.True(baseBuild.Succeeded, $"the base of {pou} does not build: {CompilerLines(await BuildOutputErrorsAsync(ct))}");
                var baseErrors = baseBuild.Errors.Where(e => e.Severity == "Error").Select(e => e.Description).ToHashSet();
                var baseRaw = await ExportAsync(pou, $"{pou}-base", ct) ?? throw new InvalidOperationException($"export of {pou} failed");
                var baseNets = ExportNetworks(baseRaw, pou);
                Log($"{pou} base export: {string.Join(" / ", baseNets.Select(n => $"{n.Key}: {n.Value}"))}");
                Assert.Equal(6, baseNets.Count);
                var stored = (await RawReadAsync(path, ct))!;

                foreach (var c in ElementCases().Where(c => mode == "Fbd" || c.Ld))
                {
                    await ResetAsync(session, path, stored, c.Name, ct);
                    var outcome = await RunElementCaseAsync(session, safety, index, pou, path, c, baseNets, baseRaw, baseErrors, ct);
                    if (outcome is not null)
                        failures.Add($"{pou} {c.Name}: {outcome}");
                }

                // change_fb_type with the new declaration in one transaction (edit_plc_object), from the body with the FB_Count call.
                await ResetAsync(session, path, stored, "change_fb_type", ct);
                var changeType = await RunChangeFbTypeAsync(session, safety, index, pou, path, ct);
                if (changeType is not null)
                    failures.Add($"{pou} change_fb_type: {changeType}");
                // Back to the FB_Count declaration for the next language.
                Assert.True((await session.WritePlcObjectCodeAsync(path, false, ElementDeclaration(pou, "FB_Count"), false, "e2e", ct)).Succeeded);
                await ResetAsync(session, path, stored, "the end", ct);
            }
            completed = true;
        });
        Assert.True(completed, "the run ended early (a dialog or a crash); see log.txt");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    /// <summary>Writes the base body back. Going back from a case can drop what the case added, so the dry run's removal count is allowed.</summary>
    private static async Task ResetAsync(XaeShellSession session, string path, string stored, string before, CancellationToken ct)
    {
        var dry = await session.WritePlcObjectCodeAsync(path, true, _ => stored, new PlcCodeWriteOptions(DryRun: true), "e2e", ct);
        var reset = await session.WritePlcObjectCodeAsync(path, true, _ => stored, new PlcCodeWriteOptions(AllowRemoval: dry.RemovalCount is > 0 ? dry.RemovalCount : null), "e2e", ct);
        Assert.True(reset.Succeeded, $"reset before {before}: {reset.Error}");
    }

    private async Task<string?> RunElementCaseAsync(XaeShellSession session, SafetyGate safety, PlcProjectIndex index, string pou, string path, ElementCase c,
        Dictionary<int, string> baseNets, string baseRaw, HashSet<string> baseErrors, CancellationToken ct)
    {
        var body = (await RawReadAsync(path, ct))!;
        NwlElementOperation[] ops;
        try { ops = c.Operations(body); }
        catch (Exception ex) { return "operations not built: " + ex.Message; }
        index.Invalidate();
        var json = await PlcNetworkElementTools.EditPlcNetworkElements(session, safety, index, path, ops, allowRemoval: c.AllowRemoval, cancellationToken: ct);
        var check = CfcBuilder.LegacyBuild && pou.EndsWith("Ld", StringComparison.Ordinal) && c.LegacyLd is not null ? c.LegacyLd : c.Check;
        if (await CheckCaseAsync(pou, c.Name, json, check, baseNets, baseRaw, baseErrors, ct) is { } wrong)
            return wrong;
        return c.Stored is null ? null : c.Stored((await RawReadAsync(path, ct))!);
    }

    private async Task<string?> RunChangeFbTypeAsync(XaeShellSession session, SafetyGate safety, PlcProjectIndex index, string pou, string path, CancellationToken ct)
    {
        index.Invalidate();
        var added = await PlcNetworkElementTools.EditPlcNetworkElements(session, safety, index, path,
            [Op("add_fb_call") with { BoxType = "FB_Count", Instance = "fbC", Inputs = new() { ["bUp"] = "bA", ["nMax"] = "5" }, Outputs = new() { ["nCount"] = "nC" } }],
            cancellationToken: ct);
        if (!JsonDocument.Parse(added).RootElement.GetProperty("Succeeded").GetBoolean())
            return "add_fb_call before the type change failed: " + added;
        var build = await BuildProbeAsync(ct);
        if (!build.Succeeded) return "the FB_Count call does not build";
        var beforeErrors = build.Errors.Where(e => e.Severity == "Error").Select(e => e.Description).ToHashSet();
        var beforeRaw = (await ExportAsync(pou, $"{pou}-change_fb_type-before", ct))!;
        var beforeNets = ExportNetworks(beforeRaw, pou);
        var body = (await RawReadAsync(path, ct))!;
        var boxId = NwlEditor.ListElements(body).First(e => e.Kind == "box" && e.Name == "FB_Count fbC").Id;
        index.Invalidate();
        var json = await AutomationTools.EditPlcObject(session, safety, index, path,
            newDeclarationText: ElementDeclaration(pou, "FB_Count2"),
            elementOperations: [Op("change_fb_type") with { ElementId = boxId, BoxType = "FB_Count2", Inputs = new() { ["bReset"] = "bB" } }],
            cancellationToken: ct);
        return await CheckCaseAsync(pou, "change_fb_type", json, (before, after, _, afterRaw) =>
            Changed([7], (7, "FB_Count2"))(before, after, beforeRaw, afterRaw) is { } wrong ? wrong
            : afterRaw.Contains("bReset") ? null : "the export lacks the bReset pin", beforeNets, beforeRaw, beforeErrors, ct);
    }

    private async Task<string?> CheckCaseAsync(string pou, string name, string json, ExportCheck check, Dictionary<int, string> beforeNets, string beforeRaw,
        HashSet<string> beforeErrors, CancellationToken ct)
    {
        var result = JsonDocument.Parse(json).RootElement;
        var succeeded = result.TryGetProperty("Succeeded", out var s) && s.GetBoolean();
        var notes = result.TryGetProperty("Notes", out var n) && n.ValueKind == JsonValueKind.Array ? string.Join(" | ", n.EnumerateArray().Select(x => x.GetString())) : "";
        Save($"{pou}-{name.Replace(' ', '-')}.result.json", json);
        if (!succeeded)
        {
            Row(pou, name, "failed", "-", "-", json.Length > 600 ? json[..600] : json);
            return "write failed: " + (result.TryGetProperty("Error", out var e) ? e.GetString() : json);
        }
        var build = await BuildProbeAsync(ct);
        var errors = build.Errors.Where(x => x.Severity == "Error").Select(x => x.Description).Where(d => !beforeErrors.Contains(d)).ToList();
        var buildText = build.Succeeded && errors.Count == 0 ? "ok" : $"failed: {string.Join(" | ", errors)} {(build.Succeeded ? "" : CompilerLines(await BuildOutputErrorsAsync(ct)))}";
        var afterRaw = await ExportAsync(pou, $"{pou}-{name.Replace(' ', '-')}", ct);
        string? exportText;
        if (afterRaw is null)
        {
            exportText = "export failed";
        }
        else
        {
            var afterNets = ExportNetworks(afterRaw, pou);
            Log($"{pou} {name} export: {string.Join(" / ", afterNets.Select(x => $"{x.Key}: {x.Value}"))}");
            exportText = check(beforeNets, afterNets, beforeRaw, afterRaw);
        }
        Row(pou, name, "ok", buildText, exportText ?? "as expected", notes);
        if (buildText != "ok") return "build: " + buildText;
        return exportText;
    }
}
