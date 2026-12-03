using System.Text.RegularExpressions;
using System.Xml.Linq;
using TwinCatMcp.Source;
using Xunit;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// Import, export, delete and restore probes (plan section 9: Q8, Q12, Q13, Q15 and the native import route).
/// Results in docs/GRAPHICAL_PROBES.md, sections 7 to 11. Same rules as the other probes: own XAE, scratch
/// solution, a dialog is recorded and never answered, nothing is activated or downloaded.
/// </summary>
public sealed partial class GraphicalProbeE2eTests
{
    private const int ImportNone = 0, ImportReplace = 1, ImportRename = 2, ImportSkip = 3;

    // ---- Q8: what the PLCopen export writes for a POU with children, the third argument, an existing file -------

    [XaeScratchE2eFact]
    public async Task Export_children_and_overwrite()
    {
        await RunProbeAsync("export", async (session, ct) =>
        {
            await CreateFbWithChildrenAsync("FB_Exp", "FBD", ct);
            Log($"save: {(await session.SaveAllAsync("probe", ct)).Succeeded}");
            Row("call", "selection", "result", "pous", "children in the file", "markers", "bytes");

            async Task ExportRow(string call, string selection, Func<object, string, object?> invoke, string? existing = null)
            {
                var file = Path.Combine(OutDir(), $"{call}-{selection.Replace('.', '_')}.plcopen.xml");
                if (File.Exists(file)) { File.SetAttributes(file, FileAttributes.Normal); File.Delete(file); }
                if (existing is not null)
                {
                    File.WriteAllText(file, existing);
                    if (call.Contains("readonly")) File.SetAttributes(file, FileAttributes.ReadOnly);
                }
                var result = await IecAsync(call, iec => { invoke(iec, file); return "ok"; }, ct);
                var text = File.Exists(file) ? File.ReadAllText(file) : null;
                if (File.Exists(file)) File.SetAttributes(file, FileAttributes.Normal);
                var rewritten = existing is null ? "" : text == existing ? " (file unchanged)" : " (file rewritten)";
                Row(call, selection, result + rewritten, ExportPous(text), ExportChildren(text), Markers(text), (text?.Length ?? 0).ToString());
            }

            await ExportRow("PlcOpenExport", "FB_Exp", (iec, f) => XaeShellSession.ProbeInvoke(iec, "PlcOpenExport", f, "FB_Exp"));
            await ExportRow("PlcOpenExport2-subtree-true", "FB_Exp", (iec, f) => XaeShellSession.ProbeInvoke(iec, "PlcOpenExport2", f, "FB_Exp", true));
            await ExportRow("PlcOpenExport2-subtree-false", "FB_Exp", (iec, f) => XaeShellSession.ProbeInvoke(iec, "PlcOpenExport2", f, "FB_Exp", false));
            await ExportRow("PlcOpenExport-3-args", "FB_Exp", (iec, f) => XaeShellSession.ProbeInvoke(iec, "PlcOpenExport", f, "FB_Exp", true));
            await ExportRow("PlcOpenExport", "FB_Exp.ActA", (iec, f) => XaeShellSession.ProbeInvoke(iec, "PlcOpenExport", f, "FB_Exp.ActA"));
            await ExportRow("PlcOpenExport", "FB_Exp.MethA", (iec, f) => XaeShellSession.ProbeInvoke(iec, "PlcOpenExport", f, "FB_Exp.MethA"));
            await ExportRow("PlcOpenExport", "FB_Exp;POUs.MAIN", (iec, f) => XaeShellSession.ProbeInvoke(iec, "PlcOpenExport", f, "FB_Exp;POUs.MAIN"));
            await ExportRow("PlcOpenExport2-subtree-true", "FB_Exp.ActA", (iec, f) => XaeShellSession.ProbeInvoke(iec, "PlcOpenExport2", f, "FB_Exp.ActA", true));
            await ExportRow("PlcOpenExport-over-existing", "FB_Exp", (iec, f) => XaeShellSession.ProbeInvoke(iec, "PlcOpenExport", f, "FB_Exp"), "not an export\r\n");
            await ExportRow("PlcOpenExport-over-readonly", "FB_Exp", (iec, f) => XaeShellSession.ProbeInvoke(iec, "PlcOpenExport", f, "FB_Exp"), "read-only file\r\n");
            await ExportRow("PlcOpenExport2-over-existing", "FB_Exp", (iec, f) => XaeShellSession.ProbeInvoke(iec, "PlcOpenExport2", f, "FB_Exp", true), "not an export\r\n");
            // The server's export (two-argument call, overwrite refused by default).
            var serverFile = Path.Combine(OutDir(), "server.plcopen.xml");
            File.WriteAllText(serverFile, "existing\r\n");
            var server = await session.ExportPlcObjectAsync(Root + "^FB_Exp", serverFile, overwrite: false, dryRun: false, "probe", ct);
            Row("server export, existing file, overwrite=false", "FB_Exp", $"{server.Succeeded} {server.Error}", "", "", File.ReadAllText(serverFile) == "existing\r\n" ? "file unchanged" : "file rewritten", "");
        });
    }

    // ---- Q13: PlcOpenImport on a name conflict, per PLCIMPORTOPTIONS value ------------------------------------

    [XaeScratchE2eFact]
    public async Task Import_options_on_conflict()
    {
        await RunProbeAsync("import-options", async (session, ct) =>
        {
            Row("option", "call", "objects at the root after", "children after", "body after", "ActOld after", "GUIDs before", "GUIDs after", "check all objects");
            foreach (var option in new[] { ImportNone, ImportReplace, ImportRename, ImportSkip, 4 })
            {
                var name = $"FB_Conf{option}";
                try
                {
                    await OneImportOptionAsync(option, name, ct);
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("shows a dialog"))
                {
                    Row(option.ToString(), "dialog: " + DialogTitle(ex.Message));
                    Log($"option {option}: DIALOG {ex.Message}");
                    try { Log(await session.TerminateOwnedXaeAsync(ct)); } catch (Exception kill) { Log("not terminated: " + kill.Message); }
                    await NewSolutionAsync(ct);
                }
                Flush();
            }
        });
    }

    private async Task OneImportOptionAsync(int option, string name, CancellationToken ct)
    {
        var session = _session!;
        // The object in the project: ST body "v1", an action and a method.
        await CreateFbAsync(name, "ST", ct);
        await WriteAsync(Root + "^" + name, true, "bOut := bIn; // v1\r\n", ct);
        await CreateChildAsync(name, "ActOld", "Action", new PlcObjectCreateOptions(Language: "ST"), "bOut := FALSE; // ActOld v1\r\n", ct);
        await CreateChildAsync(name, "MethOld", "Method", new PlcObjectCreateOptions(ReturnType: "BOOL", Language: "ST"), $"MethOld := bIn; // MethOld v1\r\n", ct);
        await session.SaveAllAsync("probe", ct);
        var file = PouFile(name)!;
        var idsBefore = FileIds(file);

        // The file to import: the same POU, body "v2", the action changed, the method left out, a new action added.
        var v1 = Path.Combine(OutDir(), $"{name}-v1.plcopen.xml");
        if (File.Exists(v1)) File.Delete(v1);
        var exported = await IecAsync("export", iec => { XaeShellSession.ProbeInvoke(iec, "PlcOpenExport", v1, name); return "ok"; }, ct);
        Log($"{name} export v1: {exported}");
        var v2Text = MakeV2(File.ReadAllText(v1));
        var v2 = Path.Combine(OutDir(), $"{name}-v2.plcopen.xml");
        File.WriteAllText(v2, v2Text);

        var call = await IecAsync($"PlcOpenImport option {option}", iec => { XaeShellSession.ProbeInvoke(iec, "PlcOpenImport", v2, option, "", true); return "ok"; }, ct);
        var save = await session.SaveAllAsync("probe", ct);
        var roots = await RootNamesAsync(name, ct);
        var children = await ChildNamesAsync(Root + "^" + name, ct);
        var body = await ReadTextAsync(Root + "^" + name, true, ct);
        var act = await ReadTextAsync(Root + "^" + name + "^ActOld", true, ct);
        var after = PouFile(name) is { } f ? FileIds(f) : "(no file)";
        var others = string.Join("; ", Directory.GetFiles(_scratch, name + "*.TcPOU", SearchOption.AllDirectories)
            .Where(p => !string.Equals(Path.GetFileName(p), name + ".TcPOU", StringComparison.OrdinalIgnoreCase))
            .Select(p => $"{Path.GetFileName(p)}: {FileIds(p)}"));
        // An FB compiles only through an instance, so CheckAllObjects stands in for the build here.
        Row(option.ToString(), call + (save.Succeeded ? "" : " (save failed: " + save.Error + ")"), roots, children, Marker(body), Marker(act), idsBefore,
            after + (others.Length > 0 ? " | other files: " + others : ""), await CheckAsync(ct));
    }

    /// <summary>The v1 export turned into v2: markers changed, the method removed, a new action added.</summary>
    private static string MakeV2(string v1)
    {
        var doc = XDocument.Parse(v1);
        foreach (var text in doc.DescendantNodes().OfType<XText>().Where(t => t.Value.Contains("v1")).ToList())
            text.Value = text.Value.Replace("v1", "v2");
        foreach (var method in doc.Descendants().Where(e => (string?)e.Attribute("name") == "MethOld").ToList())
            (method.Ancestors().FirstOrDefault(a => a.Name.LocalName == "data") ?? method).Remove();
        // The project structure lists the method too (Object Name=...); it goes with it.
        foreach (var entry in doc.Descendants().Where(e => e.Name.LocalName == "Object" && (string?)e.Attribute("Name") == "MethOld").ToList())
            entry.Remove();
        var actions = doc.Descendants(Tc6 + "actions").FirstOrDefault();
        if (actions?.Elements(Tc6 + "action").FirstOrDefault() is { } first)
        {
            var copy = new XElement(first);
            copy.SetAttributeValue("name", "ActNew");
            foreach (var text in copy.DescendantNodes().OfType<XText>().Where(t => t.Value.Contains("ActOld")))
                text.Value = text.Value.Replace("ActOld", "ActNew");
            // A copied ObjectId would make two actions with one GUID (an attribute on methods, an element on actions).
            var newId = Guid.NewGuid().ToString();
            foreach (var id in copy.Descendants().Where(e => e.Name.LocalName == "ObjectId"))
                id.Value = newId;
            actions.Add(copy);
            var structure = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Object" && (string?)e.Attribute("Name") == "ActOld");
            structure?.AddAfterSelf(new XElement(structure.Name, new XAttribute("Name", "ActNew"), new XAttribute("ObjectId", newId)));
        }
        return doc.Declaration + "\r\n" + doc.ToString();
    }

    // ---- Q12: delete an FB with children and a linked %I* variable, then restore it ---------------------------

    [XaeScratchE2eFact]
    public async Task Delete_and_restore()
    {
        await RunProbeAsync("restore", async (session, ct) =>
        {
            const string name = "FB_Rest";
            const string path = Root + "^" + name;
            var task = await session.CreateRealtimeTaskAsync("ProbeTask", true, ct);
            // A PLC input (%I*) links to an output of the task image (an input of the image does not match).
            var taskVar = await session.AddTaskImageVariableAsync(task.TreePath, "bTaskOut", "BOOL", true, ct);
            Log($"task image variable: {taskVar.TreePath}");
            await CreateFbWithChildrenAsync(name, "FBD", ct, "\tbLinked AT %I* : BOOL;\r\n");
            await WriteAsync(Root + "^POUs^MAIN", false, "PROGRAM MAIN\r\nVAR\r\n\tfbRest : FB_Rest;\r\nEND_VAR\r\n", ct);
            await WriteAsync(Root + "^POUs^MAIN", true, "fbRest();\r\nfbRest.ActA();\r\n", ct);
            var build = await BuildProbeAsync(ct);
            Log($"first build: {build.Succeeded} {(build.Succeeded ? "" : CompilerLines(await BuildOutputErrorsAsync(ct)))}");
            var plcVar = await FindInstanceVariableAsync("MAIN.fbRest.bLinked", ct);
            Log($"PLC instance variable: {plcVar}");

            Row("route", "build between", "step", "result", "object", "GUIDs", "children", "body fingerprint", "declaration", "link");
            var routes = new (string Route, bool Build)[] { ("native", false), ("native", true), ("plcopen", false), ("plcopen", true) };
            foreach (var (route, buildBetween) in routes)
            {
                // Every route starts from a linked, saved object; the snapshot is the reference.
                if (!await LinkedAsync(ct))
                    Log($"link before {route}/{buildBetween}: {await LinkAsync(plcVar, taskVar.TreePath, ct)}");
                await session.SaveAllAsync("probe", ct);
                var reference = await SnapshotAsync(name, ct);
                var backup = Path.Combine(OutDir(), $"{route}-{buildBetween}-{name}.TcPOU");
                File.Copy(PouFile(name)!, backup, overwrite: true);
                var export = Path.Combine(OutDir(), $"{route}-{buildBetween}-{name}.plcopen.xml");
                if (File.Exists(export)) File.Delete(export);
                Log($"export: {await IecAsync("export", iec => { XaeShellSession.ProbeInvoke(iec, "PlcOpenExport", export, name); return "ok"; }, ct)}");
                Row(route, buildBetween.ToString(), "before", "", reference.Exists, reference.Ids, reference.Children, reference.Fingerprint, reference.Declaration, await LinkStateAsync(ct));

                var deleted = await session.DeletePlcObjectAsync(path, "probe", ct);
                Row(route, buildBetween.ToString(), "delete", $"{deleted.Succeeded} {deleted.Error}; file left on disk: {PouFile(name) is not null}", "", "", "", "", "", await LinkStateAsync(ct));
                if (buildBetween)
                {
                    var between = await BuildProbeAsync(ct);
                    Row(route, "True", "build after delete", between.Succeeded ? "ok" : CompilerLines(await BuildOutputErrorsAsync(ct)), "", "", "", "", "", await LinkStateAsync(ct));
                }

                string result;
                if (route == "native")
                {
                    result = await IecAsync("native import", root =>
                    {
                        XaeShellSession.ProbeInvoke(root, "CreateChild", null!, 58, null!, backup);
                        return "ok";
                    }, ct);
                }
                else
                {
                    result = await IecAsync("PLCopen import", iec => { XaeShellSession.ProbeInvoke(iec, "PlcOpenImport", export, ImportNone, "", true); return "ok"; }, ct);
                }
                var restored = await SnapshotAsync(name, ct);
                Row(route, buildBetween.ToString(), "import", result, restored.Exists, Same(reference.Ids, restored.Ids), Same(reference.Children, restored.Children),
                    Same(reference.Fingerprint, restored.Fingerprint), Same(reference.Declaration, restored.Declaration), await LinkStateAsync(ct));
                var after = await BuildProbeAsync(ct);
                Row(route, buildBetween.ToString(), "build after import", after.Succeeded ? "ok" : CompilerLines(await BuildOutputErrorsAsync(ct)), "", "", "", "", "", await LinkStateAsync(ct));
                await session.SaveAllAsync("probe", ct);
                var saved = await SnapshotAsync(name, ct);
                Row(route, buildBetween.ToString(), "save", "", saved.Exists, Same(reference.Ids, saved.Ids), Same(reference.Children, saved.Children),
                    Same(reference.Fingerprint, saved.Fingerprint), Same(reference.Declaration, saved.Declaration), await LinkStateAsync(ct) + "; in .tsproj/.xti: " + LinkOnDisk());
                Save($"{route}-{buildBetween}-after.TcPOU", PouFile(name) is { } f ? File.ReadAllText(f) : null);
                Flush();

                if (!saved.Exists.StartsWith("yes"))
                {
                    // The route did not bring the object back: recreate it, so the next route has something to delete.
                    await CreateFbWithChildrenAsync(name, "FBD", ct, "\tbLinked AT %I* : BOOL;\r\n");
                    var rebuilt = await BuildProbeAsync(ct);
                    Log($"recreated {name}: build {rebuilt.Succeeded}");
                }
            }
        });
    }

    private sealed record Snapshot(string Exists, string Ids, string Children, string Fingerprint, string Declaration);

    private async Task<Snapshot> SnapshotAsync(string name, CancellationToken ct)
    {
        var path = Root + "^" + name;
        var read = await _session!.ReadPlcObjectCodeAsync(path, ct);
        if (!read.Succeeded)
            return new("no: " + read.Error, "", "", "", "");
        string fingerprint;
        try { fingerprint = Hash(GraphicalBody.Parse(read.Implementation).SemanticFingerprint()); }
        catch (Exception ex) { fingerprint = "(" + ex.Message + ")"; }
        var declarations = new List<string> { read.Declaration ?? "" };
        foreach (var child in new[] { "ActA", "MethA", "PropA^Get", "PropA^Set" })
        {
            var c = await _session.ReadPlcObjectCodeAsync(path + "^" + child, ct);
            declarations.Add(c.Succeeded ? $"{child}:{c.Declaration}|{c.Implementation}" : $"{child}:missing");
        }
        var file = PouFile(name);
        return new($"yes ({read.ImplementationLanguage})", file is null ? "(no file)" : FileIds(file), await ChildNamesAsync(path, ct), fingerprint,
            Hash(string.Join("\n", declarations).Replace("\r\n", "\n")));
    }

    private static string Same(string before, string after) => before == after ? "same" : $"changed: {after}";

    private static string Hash(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..16];

    /// <summary>Finds the PLC instance variable by name under the instance's process images.</summary>
    private async Task<string> FindInstanceVariableAsync(string symbol, CancellationToken ct)
    {
        foreach (var image in new[] { "PlcTask Inputs", "PlcTask Outputs" })
        {
            var candidate = $"TIPC^Plc1^Plc1 Instance^{image}^{symbol}";
            var found = await _session!.ProbeAsync<bool>((dte, sys) =>
            {
                try { XaeShellSession.ProbeLookup(sys, candidate); return true; }
                catch (Exception ex) when (!IsBusy(ex)) { return false; }
            }, "looking up the instance variable", ct);
            if (found) return candidate;
        }
        Log("instance tree: " + Shorten(await _session!.GetXaeTreeXmlAsync("TIPC^Plc1^Plc1 Instance", ct), 3000));
        return $"TIPC^Plc1^Plc1 Instance^PlcTask Inputs^{symbol}";
    }

    private async Task<string> LinkAsync(string plcVar, string taskVar, CancellationToken ct)
    {
        try { return "linked: " + await _session!.LinkVariablesAsync(plcVar, taskVar, false, ct); }
        catch (Exception ex) { return "link failed: " + ex.Message; }
    }

    private async Task<bool> LinkedAsync(CancellationToken ct) => (await LinkStateAsync(ct)).StartsWith("linked");

    /// <summary>Whether the mapping XAE produces holds a link of the FB's variable.</summary>
    private async Task<string> LinkStateAsync(CancellationToken ct)
    {
        try
        {
            var mapping = await _session!.GetMappingInfoAsync(ct);
            var m = Regex.Match(mapping, "fbRest\\.bLinked", RegexOptions.IgnoreCase);
            return m.Success ? "linked" : "no link";
        }
        catch (Exception ex) { return "mapping not readable: " + ex.Message; }
    }

    private string LinkOnDisk()
    {
        var hits = Directory.GetFiles(_scratch, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".tsproj", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".xti", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".tmc", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".tpy", StringComparison.OrdinalIgnoreCase))
            .Where(f => !f.EndsWith("Pinned.tsproj"))
            .Where(f => File.ReadAllText(f).Contains("fbRest.bLinked", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileName);
        return string.Join(",", hits) is { Length: > 0 } s ? s : "none";
    }

    // ---- Q15: a body and a declaration stored as several CDATA nodes ------------------------------------------

    [XaeScratchE2eFact]
    public async Task Several_cdata_nodes()
    {
        await RunProbeAsync("cdata", async (session, ct) =>
        {
            const string decl1 = "PROGRAM PRG_Cdata\r\nVAR\r\n\tbA : BOOL;\r\n";
            const string decl2 = "\tbB : BOOL;\r\n\tarr : ARRAY[0..2] OF INT;\r\n\tidx : ARRAY[0..2] OF INT;\r\nEND_VAR\r\n";
            // "arr[idx[1]]>0" holds "]]>", so an XML writer must split it: the first node ends inside the expression.
            const string body1 = "bA := arr[idx[1]]";
            const string body2 = "> 0;\r\nbB := bA; // tail of the body\r\n";
            await CreatePouAsync("PRG_Cdata", "ST", ["bA"], ct);
            await CreatePouAsync("PRG_CdataText", "ST", ["bA"], ct);
            await CallFromMainAsync(ct, "PRG_Cdata", "PRG_CdataText");
            await session.SaveAllAsync("probe", ct);
            var solution = Directory.GetFiles(_scratch, "*.sln", SearchOption.AllDirectories).Single();
            var file = PouFile("PRG_Cdata")!;
            var fileText = PouFile("PRG_CdataText")!;
            await session.CloseProjectAsync(discardUnsaved: true, ct);

            // Two CDATA nodes; and CDATA, a plain text node, CDATA.
            SplitCdata(file, [new XCData(decl1), new XCData(decl2)], [new XCData(body1), new XCData(body2)]);
            SplitCdata(fileText, [new XCData(decl1.Replace("PRG_Cdata", "PRG_CdataText")), new XText("\tbB : BOOL; (* text node *)\r\n"), new XCData(decl2.Replace("\tbB : BOOL;\r\n", ""))],
                [new XCData("bA := idx[0] "), new XText("< 1; (* text & node *)\r\n"), new XCData("bB := bA;\r\n")]);
            Save("PRG_Cdata.split.TcPOU", File.ReadAllText(file));
            Save("PRG_CdataText.split.TcPOU", File.ReadAllText(fileText));

            Log($"reopen: {(await session.OpenProjectAsync(solution, ct)).Open}");
            Row("object", "aspect", "stored nodes", "XAE text", "equals concatenation", "equals first node");
            foreach (var (pou, decl, body) in new[]
            {
                ("PRG_Cdata", decl1 + decl2, body1 + body2),
                ("PRG_CdataText", decl1.Replace("PRG_Cdata", "PRG_CdataText") + "\tbB : BOOL; (* text node *)\r\n" + decl2.Replace("\tbB : BOOL;\r\n", ""), "bA := idx[0] < 1; (* text & node *)\r\nbB := bA;\r\n"),
            })
            {
                foreach (var implementation in new[] { false, true })
                {
                    var text = await RawReadAsync2(Root + "^" + pou, implementation, ct) ?? "(null)";
                    var expected = implementation ? body : decl;
                    var first = implementation ? (pou == "PRG_Cdata" ? body1 : "bA := idx[0] ") : decl1.Replace("PRG_Cdata", pou);
                    Row(pou, implementation ? "implementation" : "declaration", "split", text.Replace("\r\n", "\\n"),
                        Norm(text) == Norm(expected) ? "yes" : "no", Norm(text) == Norm(first) ? "yes" : "no");
                }
            }
            var build = await BuildProbeAsync(ct);
            Row("build", "", "", build.Succeeded ? "ok" : CompilerLines(await BuildOutputErrorsAsync(ct)), "", "");

            // How XAE writes the file again: the same text through the setter, then save.
            Log($"rewrite: {await RawWriteAsync(Root + "^PRG_Cdata", body1 + body2 + "// touched\r\n", ct)}");
            await session.SaveAllAsync("probe", ct);
            var stored = XDocument.Load(file).Descendants("ST").Select(st => $"{st.Parent?.Name.LocalName}: {string.Join(" + ", st.Nodes().Select(n => n.NodeType.ToString()))}");
            Row("PRG_Cdata after a write and a save", "", string.Join("; ", stored), "", "", "");
            Save("PRG_Cdata.resaved.TcPOU", File.ReadAllText(file));
            var storedText = XDocument.Load(fileText).Descendants("ST").Select(st => $"{st.Parent?.Name.LocalName}: {string.Join(" + ", st.Nodes().Select(n => n.NodeType.ToString()))}");
            Row("PRG_CdataText after a save (not written)", "", string.Join("; ", storedText), "", "", "");
        });

        static string Norm(string s) => s.Replace("\r\n", "\n").TrimEnd();
    }

    private static void SplitCdata(string file, XNode[] declaration, XNode[] implementation)
    {
        var doc = XDocument.Load(file, LoadOptions.PreserveWhitespace);
        var pou = doc.Root!.Element("POU")!;
        pou.Element("Declaration")!.ReplaceNodes(declaration.Cast<object>().ToArray());
        pou.Element("Implementation")!.Element("ST")!.ReplaceNodes(implementation.Cast<object>().ToArray());
        using var writer = System.Xml.XmlWriter.Create(file, new System.Xml.XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(true), Indent = false });
        doc.Save(writer);
    }

    private async Task<string?> RawReadAsync2(string treePath, bool implementation, CancellationToken ct) =>
        await _session!.ProbeAsync<string?>((dte, sys) =>
        {
            try { return XaeShellSession.ProbeRead(XaeShellSession.ProbeLookup(sys, treePath), implementation); }
            catch (Exception ex) when (!IsBusy(ex)) { return "(read failed: " + ex.Message + ")"; }
        }, "a read", ct);

    // ---- native import (CreateChild 58): duplicate GUID, name and file name differ, a partial batch -----------

    [XaeScratchE2eFact]
    public async Task Native_import_defects()
    {
        await RunProbeAsync("native-import", async (session, ct) =>
        {
            await CreateFbAsync("FB_Src", "ST", ct);
            await WriteAsync(Root + "^FB_Src", true, "bOut := bIn; // FB_Src body\r\n", ct);
            await session.SaveAllAsync("probe", ct);
            var source = File.ReadAllText(PouFile("FB_Src")!);
            var sourceId = Regex.Match(source, "<POU Name=\"FB_Src\" Id=\"(\\{[^}]+\\})\"").Groups[1].Value;
            var staging = Path.Combine(OutDir(), "staging");
            Directory.CreateDirectory(staging);
            string Make(string fileName, string name, string? id, string marker, bool withId = true)
            {
                var text = source.Replace("FB_Src", name).Replace(sourceId, id ?? "{" + Guid.NewGuid() + "}").Replace($"{name} body", marker);
                if (!withId) text = Regex.Replace(text, "(<POU Name=\"[^\"]+\") Id=\"\\{[^}]+\\}\"", "$1");
                var path = Path.Combine(staging, fileName);
                File.WriteAllText(path, text, new System.Text.UTF8Encoding(true));
                return path;
            }
            var known = new List<KnownPlcObject> { new("FB_Src", sourceId, "project", true), new("MAIN", null, "project", false) };

            Row("case", "files", "server pre-check", "XAE call", "objects at the root after", "files in the project", "GUIDs after save", "build");
            async Task Case(string label, string[] files)
            {
                var check = NativeImportCheck.Check(files, known);
                var precheck = check.Passed ? "passes" : "refuses: " + check.Error;
                // A dialog ends the probe in RunProbeAsync (recorded, own XAE ended); the risky cases come last.
                Row(label, string.Join(",", files.Select(Path.GetFileName)), precheck, "(calling)");
                Flush();
                var call = await IecAsync("native import " + label, root =>
                {
                    XaeShellSession.ProbeInvoke(root, "CreateChild", null!, 58, null!, files.Length == 1 ? files[0] : files);
                    return "ok";
                }, ct);
                _rows.RemoveAt(_rows.Count - 1);
                var save = await session.SaveAllAsync("probe", ct);
                var projectFiles = string.Join(",", Directory.GetFiles(_scratch, "FB_*.TcPOU", SearchOption.AllDirectories).Select(Path.GetFileName).Order());
                var ids = string.Join(" ; ", Directory.GetFiles(_scratch, "FB_*.TcPOU", SearchOption.AllDirectories).Order().Select(f => $"{Path.GetFileName(f)} {FileIds(f)}"));
                var build = await BuildProbeAsync(ct);
                Row(label, string.Join(",", files.Select(Path.GetFileName)), precheck, call + (save.Succeeded ? "" : " (save: " + save.Error + ")"),
                    await RootNamesAsync("FB_", ct), projectFiles, ids, build.Succeeded ? "ok" : CompilerLines(await BuildOutputErrorsAsync(ct)));
                Flush();
            }

            await Case("duplicate GUID", [Make("FB_DupId.TcPOU", "FB_DupId", sourceId, "dup id")]);
            await Case("Name differs from the file name", [Make("FB_FileName.TcPOU", "FB_InnerName", null, "inner name")]);
            await Case("batch, second has no Id", [Make("FB_Ok1.TcPOU", "FB_Ok1", null, "ok1"), Make("FB_NoId.TcPOU", "FB_NoId", null, "no id", withId: false), Make("FB_Ok2.TcPOU", "FB_Ok2", null, "ok2")]);
            var malformed = Make("FB_Bad.TcPOU", "FB_Bad", null, "bad");
            File.WriteAllText(malformed, File.ReadAllText(malformed).Replace("</Implementation>", "</Implementation"));
            await Case("batch, second is not well-formed", [Make("FB_Ok3.TcPOU", "FB_Ok3", null, "ok3"), malformed, Make("FB_Ok4.TcPOU", "FB_Ok4", null, "ok4")]);
            var wrongRoot = Make("FB_Root.TcPOU", "FB_Root", null, "root");
            File.WriteAllText(wrongRoot, File.ReadAllText(wrongRoot).Replace("<POU ", "<Bogus ").Replace("</POU>", "</Bogus>"));
            await Case("batch, second has an unknown object element", [Make("FB_Ok5.TcPOU", "FB_Ok5", null, "ok5"), wrongRoot, Make("FB_Ok6.TcPOU", "FB_Ok6", null, "ok6")]);
            // A file whose Name and file name match, but the Name is used by an object of the project: the name conflict.
            await Case("Name of an existing object", [Make("FB_SrcCopy.TcPOU", "FB_Src", null, "same name").Let(p =>
            {
                var target = Path.Combine(Path.GetDirectoryName(p)!, "same-name", "FB_Src.TcPOU");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(p, target, overwrite: true);
                return target;
            })]);
        });
    }

    // ---- shared helpers for these probes --------------------------------------------------------------------

    /// <summary>A function block (language of the body as given) with bIn/bOut/bA.</summary>
    private async Task CreateFbAsync(string name, string language, CancellationToken ct, string extraVars = "")
    {
        var created = await _session!.CreatePlcObjectAsync(Root, name, "Pou", new PlcObjectCreateOptions(PouType: "FunctionBlock", Language: language), "probe", ct);
        Assert.True(created.Succeeded, created.Error);
        await WriteAsync(Root + "^" + name, false,
            $"FUNCTION_BLOCK {name}\r\nVAR_INPUT\r\n\tbIn : BOOL;\r\nEND_VAR\r\nVAR_OUTPUT\r\n\tbOut : BOOL;\r\nEND_VAR\r\nVAR\r\n\tbA : BOOL;\r\n{extraVars}END_VAR\r\n", ct);
    }

    /// <summary>An FB with an FBD (or other) body, an ST action, an ST method and a property with Get and Set; each body holds a marker.</summary>
    private async Task CreateFbWithChildrenAsync(string name, string language, CancellationToken ct, string extraVars = "")
    {
        await CreateFbAsync(name, language, ct, extraVars);
        if (language == "FBD")
        {
            var b = new NwlBuilder();
            await WriteAsync(Root + "^" + name, true, NwlBuilder.Body("Fbd", [b.Network(b.Assign([("bOut", 0)], b.Operator("AND", "And", [b.Operand("bIn"), b.Operand("bA")], [0, 0])), title: "body marker")]), ct);
        }
        await CreateChildAsync(name, "ActA", "Action", new PlcObjectCreateOptions(Language: "ST"), "bA := TRUE; // ActA marker\r\n", ct);
        await CreateChildAsync(name, "MethA", "Method", new PlcObjectCreateOptions(ReturnType: "BOOL", Language: "ST"), "MethA := bIn; // MethA marker\r\n", ct);
        await CreateChildAsync(name, "PropA", "Property", new PlcObjectCreateOptions(ReturnType: "INT", Language: "ST"), null, ct);
        await WriteAsync(Root + "^" + name + "^PropA^Get", true, "PropA := 7; // PropA Get marker\r\n", ct);
        await WriteAsync(Root + "^" + name + "^PropA^Set", true, "bA := PropA > 0; // PropA Set marker\r\n", ct);
    }

    private async Task CreateChildAsync(string parent, string name, string kind, PlcObjectCreateOptions options, string? body, CancellationToken ct)
    {
        var created = await _session!.CreatePlcObjectAsync(Root + "^" + parent, name, kind, options, "probe", ct);
        Assert.True(created.Succeeded, $"{kind} {name}: {created.Error}");
        if (body is not null)
            await WriteAsync(Root + "^" + parent + "^" + name, true, body, ct);
    }

    private async Task WriteAsync(string treePath, bool implementation, string text, CancellationToken ct)
    {
        var written = await _session!.WritePlcObjectCodeAsync(treePath, implementation, text, false, "probe", ct);
        Assert.True(written.Succeeded, $"{treePath}: {written.Error}");
    }

    private async Task<string> ReadTextAsync(string treePath, bool implementation, CancellationToken ct)
    {
        var read = await _session!.ReadPlcObjectCodeAsync(treePath, ct);
        return read.Succeeded ? (implementation ? read.Implementation : read.Declaration) ?? "" : "(missing)";
    }

    /// <summary>Runs a call on the IEC project item (or, for CreateChild, the same item as the parent). A COM error is returned as text.</summary>
    private Task<string> IecAsync(string what, Func<object, string> call, CancellationToken ct) =>
        WatchOwnerlessDialogsAsync(_session!.ProbeAsync<string>((dte, sys) =>
        {
            try { return call(XaeShellSession.ProbeLookup(sys, Root)); }
            catch (Exception ex) when (!IsBusy(ex)) { return "threw: " + Flat(Inner(ex).Message); }
        }, what, ct), what);

    /// <summary>
    /// The session's dialog watch looks for windows whose owner is disabled. With the IDE hidden, XAE's message box
    /// for a native import name conflict has no such owner and was missed (4026). This watch looks for any visible
    /// dialog window (#32770) of the probe's own XAE and fails the same way. It reads the dialog; it never answers it.
    /// </summary>
    private async Task<T> WatchOwnerlessDialogsAsync<T>(Task<T> call, string what)
    {
        while (!call.IsCompleted)
        {
            await Task.WhenAny(call, Task.Delay(2000));
            if (call.IsCompleted) break;
            if (_session!.OwnedXaeProcessId is { } pid && ProbeDialogs.Find(pid) is { Length: > 0 } found)
                throw new InvalidOperationException($"XAE (process {pid}) shows a dialog during {what}: {found}. The server never answers IDE dialogs.");
        }
        return await call;
    }

    private static Exception Inner(Exception ex)
    {
        while (ex is System.Reflection.TargetInvocationException { InnerException: { } inner }) ex = inner;
        return ex;
    }

    private static bool IsBusy(Exception ex) =>
        Inner(ex) is System.Runtime.InteropServices.COMException c && (c.HResult == unchecked((int)0x80010001) || c.HResult == unchecked((int)0x8001010A));

    private static string Flat(string s) => s.Replace("\r", " ").Replace("\n", " ").Trim();

    private static string DialogTitle(string message) =>
        Regex.Match(message, "shows a dialog during .*?: (.*?)\\. The server never") is { Success: true } m ? m.Groups[1].Value : message;

    private string? PouFile(string name) =>
        Directory.GetFiles(_scratch, name + ".TcPOU", SearchOption.AllDirectories).FirstOrDefault();

    /// <summary>Name=Id of every element of a native file that has both (POU, Action, Method, Property, Get, Set).</summary>
    private static string FileIds(string file)
    {
        try
        {
            var doc = XDocument.Load(file);
            return string.Join(", ", doc.Root!.Descendants().Where(e => e.Attribute("Id") is not null)
                .Select(e => $"{e.Name.LocalName}:{(string?)e.Attribute("Name") ?? ""}={((string)e.Attribute("Id")!).Trim('{', '}')[..8]}"));
        }
        catch (Exception ex) { return "(" + ex.Message + ")"; }
    }

    private async Task<string> ChildNamesAsync(string treePath, CancellationToken ct)
    {
        try
        {
            var node = await _session!.GetProjectTreeAsync(treePath, 2, ct);
            return node is null ? "(missing)" : string.Join(",", node.Children.Select(c => c.Name + (c.Children.Count > 0 ? "{" + string.Join(",", c.Children.Select(g => g.Name)) + "}" : "")));
        }
        catch (Exception ex) { return "(missing: " + Flat(ex.Message) + ")"; }
    }

    private async Task<string> RootNamesAsync(string prefix, CancellationToken ct)
    {
        try
        {
            var node = await _session!.GetProjectTreeAsync(Root, 1, ct);
            return node is null ? "(none)" : string.Join(",", node.Children.Select(c => c.Name).Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex) { return "(" + Flat(ex.Message) + ")"; }
    }

    private static string Marker(string? text) =>
        text is null ? "(null)" : Regex.Matches(text, "//[^\\r\\n]*|\"[^\"]*marker[^\"]*\"").Select(m => m.Value.Trim()).DefaultIfEmpty("(no marker)").Aggregate((a, b) => a + " " + b);

    private static string ExportPous(string? xml)
    {
        if (xml is null) return "(no file)";
        try { return string.Join(",", XDocument.Parse(xml).Descendants(Tc6 + "pou").Select(p => (string?)p.Attribute("name"))); }
        catch (Exception ex) { return "(not XML: " + ex.Message + ")"; }
    }

    /// <summary>Actions, methods, properties and accessors the export holds, by element name.</summary>
    private static string ExportChildren(string? xml)
    {
        if (xml is null) return "";
        try
        {
            return string.Join(",", XDocument.Parse(xml).Descendants()
                .Where(e => e.Name.LocalName is "action" or "Action" or "Method" or "method" or "Property" or "property" or "transition" or "Get" or "Set" or "GetAccessor" or "SetAccessor")
                .Select(e => $"{e.Name.LocalName}{((string?)e.Attribute("name") is { } n ? " " + n : "")}{(e.Attribute("ObjectId") is { } id ? " #" + id.Value[..8] : "")}"));
        }
        catch { return ""; }
    }

    private static string Markers(string? xml) =>
        xml is null ? "" : string.Join(",", new[] { "body marker", "ActA marker", "MethA marker", "PropA Get marker", "PropA Set marker" }.Where(xml.Contains));

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}

/// <summary>Visible dialog windows (#32770) of one process, as "title: texts [buttons]". Reading only.</summary>
internal static class ProbeDialogs
{
    private delegate bool EnumProc(nint window, nint parameter);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, nint parameter);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumProc proc, nint parameter);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern int GetWindowText(nint window, System.Text.StringBuilder text, int max);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern int GetClassName(nint window, System.Text.StringBuilder text, int max);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);

    public static string Find(int processId)
    {
        var found = new List<string>();
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var pid);
            if (pid != processId || !IsWindowVisible(window) || Text(window, GetClassName) != "#32770") return true;
            var parts = new List<string>();
            EnumChildWindows(window, (child, _) => { if (Text(child, GetWindowText) is { Length: > 0 } t) parts.Add(t.Replace("&", "")); return true; }, 0);
            found.Add($"'{Text(window, GetWindowText)}' ({string.Join(" / ", parts)})");
            return true;
        }, 0);
        return string.Join("; ", found);
    }

    private static string Text(nint window, Func<nint, System.Text.StringBuilder, int, int> get)
    {
        var buffer = new System.Text.StringBuilder(1024);
        get(window, buffer, buffer.Capacity);
        return buffer.ToString();
    }
}

internal static class ProbeExtensions
{
    public static TOut Let<TIn, TOut>(this TIn value, Func<TIn, TOut> f) => f(value);
}
