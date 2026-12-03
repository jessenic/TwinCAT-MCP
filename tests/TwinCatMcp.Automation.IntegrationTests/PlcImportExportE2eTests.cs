using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Source;
using Xunit;
using Xunit.Abstractions;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// The import and export protocol in a real XAE (TWINCAT_E2E=1): the export holds every child, each supported
/// onConflict mode does what the plan says, a native batch is itemised per file, and a failed replace of an FBD
/// function block with children is restored to the same fingerprint and GUID. Runs in an XAE the session launches,
/// on a scratch solution under %LOCALAPPDATA%\TwinCatMcp\plc-scratch (no activation, no download, no login).
/// </summary>
public sealed class PlcImportExportE2eTests : IAsyncLifetime
{
    private const string Root = "TIPC^Plc1^Plc1 Project";
    private static readonly XNamespace Tc6 = "http://www.plcopen.org/xml/tc6_0200";

    private readonly StaThreadDispatcher _dispatcher = new();
    private readonly ITestOutputHelper _output;
    private readonly string _scratch = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "plc-scratch", $"h2-core-io-{Guid.NewGuid():N}"[..20]);
    private XaeShellSession? _session;

    public PlcImportExportE2eTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync()
    {
        _session = new XaeShellSession(_dispatcher, Options.Create(new AutomationOptions
        {
            ShowIde = false,
            DteProgId = Environment.GetEnvironmentVariable("TWINCAT_E2E_PROGID"),
            PlcBackupRoot = Path.Combine(_scratch, "backups"),
        }), NullLogger<XaeShellSession>.Instance);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        XaeShellSession.ImportCheckHook = null;
        if (_session is not null)
        {
            try { await _session.CloseProjectAsync(discardUnsaved: true, CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(2)); }
            catch (Exception ex) { _output.WriteLine("close: " + ex.Message); }
            await _session.DisposeAsync();
        }
        _dispatcher.Dispose();
        for (var attempt = 0; attempt < 10 && Directory.Exists(_scratch); attempt++)
        {
            try { Directory.Delete(_scratch, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(1000); }
        }
    }

    private string Out(string name)
    {
        var folder = Path.Combine(_scratch, "out");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, name);
    }

    private static string Body(string op, string target)
    {
        var b = new NwlBuilder();
        return NwlBuilder.Body("Fbd", [b.Network(b.Assign([(target, 0)], b.Operator(op, op == "AND" ? "And" : "Or", [b.Operand("bA"), b.Operand("bB")], [0, 0])), title: "logic")]);
    }

    private async Task NewSolutionAsync(CancellationToken ct)
    {
        var session = _session!;
        Directory.CreateDirectory(_scratch);
        Assert.True((await Step(session.CreateXaeSolutionAsync(Path.Combine(_scratch, "Scratch.sln"), ct), "creating the solution")).Open);
        _output.WriteLine($"XAE launched by this test: pid {session.OwnedXaeProcessId}");
        await Step(session.AddTwinCatProjectAsync("Scratch", TwinCatProjectTemplate(), ct), "adding the TwinCAT project");
        await Step(session.AddPlcProjectAsync("Plc1", "Standard PLC Template", ct), "adding the PLC project");
    }

    /// <summary>An FBD function block with an FBD action, an ST method and an INT property with Get and Set.</summary>
    private async Task<IReadOnlyList<string>> CreateUnitAsync(string name, CancellationToken ct, string language = "FBD")
    {
        var session = _session!;
        var block = $"{Root}^{name}";
        var pou = await session.CreatePlcObjectAsync(Root, name, "FunctionBlock", new PlcObjectCreateOptions(Language: language), "e2e", ct);
        Assert.True(pou.Succeeded, pou.Error);
        var declaration = $"FUNCTION_BLOCK {name}\r\nVAR_INPUT\r\n\tbA : BOOL;\r\n\tbB : BOOL;\r\nEND_VAR\r\nVAR_OUTPUT\r\n\tbOut1 : BOOL;\r\n\tbOut2 : BOOL;\r\nEND_VAR\r\nVAR\r\n\tnValue : INT;\r\nEND_VAR\r\n";
        Assert.True((await session.WritePlcObjectCodeAsync(block, false, declaration, false, "e2e", ct)).Verified);
        Assert.True((await session.WritePlcObjectCodeAsync(block, true, language == "FBD" ? Body("AND", "bOut1") : "bOut1 := bA AND bB; // v1\r\n", false, "e2e", ct)).Verified);

        var action = await session.CreatePlcObjectAsync(block, "ActOne", "Action", new PlcObjectCreateOptions(Language: language), "e2e", ct);
        Assert.True(action.Succeeded, action.Error);
        Assert.True((await session.WritePlcObjectCodeAsync(block + "^ActOne", true, language == "FBD" ? Body("OR", "bOut2") : "bOut2 := bA OR bB; // v1\r\n", false, "e2e", ct)).Verified);

        var method = await session.CreatePlcObjectAsync(block, "DoIt", "Method", new PlcObjectCreateOptions(ReturnType: "BOOL", Language: "ST"), "e2e", ct);
        Assert.True(method.Succeeded, method.Error);
        Assert.True((await session.WritePlcObjectCodeAsync(block + "^DoIt", true, "DoIt := bA XOR bB; // v1\r\n", false, "e2e", ct)).Verified);

        var property = await session.CreatePlcObjectAsync(block, "Value", "Property", new PlcObjectCreateOptions(ReturnType: "INT", Language: "ST"), "e2e", ct);
        Assert.True(property.Succeeded, property.Error);
        Assert.True((await session.WritePlcObjectCodeAsync(block + "^Value^Get", true, "Value := nValue;\r\n", false, "e2e", ct)).Verified);
        Assert.True((await session.WritePlcObjectCodeAsync(block + "^Value^Set", true, "nValue := Value;\r\n", false, "e2e", ct)).Verified);
        return [block, block + "^ActOne", block + "^DoIt", block + "^Value", block + "^Value^Get", block + "^Value^Set"];
    }

    private async Task<string> FingerprintAsync(IReadOnlyList<string> parts, CancellationToken ct)
    {
        var lines = new List<string>();
        foreach (var path in parts)
        {
            var read = await _session!.ReadPlcObjectCodeAsync(path, ct);
            lines.Add(read.Succeeded ? $"{path}|{read.DeclarationHash}|{read.ImplementationHash}" : $"{path}|missing");
        }
        return string.Join("\n", lines);
    }

    private string? PouGuid(string name) =>
        Directory.GetFiles(_scratch, name + ".TcPOU", SearchOption.AllDirectories).Where(f => !f.Contains("backups", StringComparison.OrdinalIgnoreCase))
            .Select(f => PlcObjectFile.Find(f, [name])?.Id).FirstOrDefault();

    private void Log(string what, object value) => _output.WriteLine($"{what}: {JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true })}");

    // ---- export ---------------------------------------------------------------------------------------------

    [XaeScratchE2eFact]
    public async Task The_export_holds_every_child_and_never_writes_an_incomplete_file()
    {
        var session = _session!;
        var ct = CancellationToken.None;
        try
        {
            await NewSolutionAsync(ct);
            await CreateUnitAsync("FB_Exp", ct);
            var gvl = await session.CreatePlcObjectAsync(Root + "^GVLs", "GVL_Exp", "Gvl", new PlcObjectCreateOptions(), "e2e", ct);
            Assert.True(gvl.Succeeded, gvl.Error);
            Assert.True((await session.SaveAllAsync("e2e", ct)).Succeeded);

            var file = Out("fb.xml");
            var dry = await session.ExportPlcObjectAsync(Root + "^FB_Exp", file, overwrite: false, dryRun: true, "e2e", ct);
            Log("dry run", dry);
            Assert.True(dry.Succeeded, dry.Error);
            Assert.Contains("Method DoIt", dry.Detail);
            Assert.False(File.Exists(file));

            var exported = await session.ExportPlcObjectAsync(Root + "^FB_Exp", file, overwrite: false, dryRun: false, "e2e", ct);
            Log("export", exported);
            Assert.True(exported.Succeeded, exported.Error);
            var fb = exported.Manifest!.Objects.Single(o => o.Name == "FB_Exp");
            Assert.Equal(new[] { "Action ActOne", "Method DoIt", "Property Value" }, fb.Children.Order());
            Assert.Equal("FBD", fb.Language);
            Assert.True(exported.Check!.Complete);
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp*"));

            // An existing file: refused without overwrite (unchanged), replaced with it (XAE alone refuses, measured).
            var again = await session.ExportPlcObjectAsync(Root + "^FB_Exp", file, overwrite: false, dryRun: false, "e2e", ct);
            Assert.False(again.Succeeded);
            Assert.Contains("overwrite=true", again.Error);
            File.WriteAllText(file, "old content");
            var replaced = await session.ExportPlcObjectAsync(Root + "^FB_Exp", file, overwrite: true, dryRun: false, "e2e", ct);
            Assert.True(replaced.Succeeded, replaced.Error);
            Assert.Equal(replaced.Manifest!.Sha256, PlcBackupStore.FileHash(file));

            // Several tree paths joined with ';'.
            var both = await session.ExportPlcObjectAsync($"{Root}^FB_Exp;{Root}^GVLs^GVL_Exp", Out("both.xml"), overwrite: false, dryRun: false, "e2e", ct);
            Log("two objects", both.Manifest!.Objects.Select(o => $"{o.Kind} {o.LandingPath}"));
            Assert.True(both.Succeeded, both.Error);
            Assert.Contains(both.Manifest.Objects, o => o.Kind == "globalVars" && o.Name == "GVL_Exp");

            // The whole project only on request.
            var whole = await session.ExportPlcObjectAsync(Root, Out("whole.xml"), overwrite: false, dryRun: false, "e2e", ct);
            Assert.False(whole.Succeeded);
            Assert.Contains("exportWholeProject=true", whole.Error);
            whole = await session.ExportPlcObjectAsync(Root, Out("whole.xml"), overwrite: false, dryRun: false, "e2e", ct, exportWholeProject: true);
            Log("whole project", new { whole.Succeeded, whole.Error, Objects = whole.Manifest?.Objects.Select(o => $"{o.Kind} {o.LandingPath}"), whole.Manifest?.Libraries, whole.Warnings });
            Assert.True(whole.Succeeded, whole.Error);
            Assert.Contains(whole.Manifest!.Objects, o => o.Name == "MAIN");
        }
        catch
        {
            await EndOwnedXaeAsync();
            throw;
        }
    }

    // ---- PLCopen import, onConflict --------------------------------------------------------------------------

    /// <summary>The export with every "v1" marker turned into "v2", the method removed and a new action added.</summary>
    private static string MakeV2(string v1, string removeMethod)
    {
        var doc = XDocument.Parse(v1);
        foreach (var text in doc.DescendantNodes().OfType<XText>().Where(t => t.Value.Contains("v1")).ToList())
            text.Value = text.Value.Replace("v1", "v2");
        foreach (var method in doc.Descendants().Where(e => (string?)e.Attribute("name") == removeMethod).ToList())
            (method.Ancestors().FirstOrDefault(a => a.Name.LocalName == "data") ?? method).Remove();
        foreach (var entry in doc.Descendants().Where(e => e.Name.LocalName == "Object" && (string?)e.Attribute("Name") == removeMethod).ToList())
            entry.Remove();
        if (doc.Descendants(Tc6 + "actions").FirstOrDefault()?.Elements(Tc6 + "action").FirstOrDefault() is { } first)
        {
            var copy = new XElement(first);
            copy.SetAttributeValue("name", "ActNew");
            var id = Guid.NewGuid().ToString();
            foreach (var objectId in copy.Descendants().Where(e => e.Name.LocalName == "ObjectId"))
                objectId.Value = id;
            first.Parent!.Add(copy);
            var listed = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Object" && (string?)e.Attribute("Name") == (string?)first.Attribute("name"));
            listed?.AddAfterSelf(new XElement(listed.Name, new XAttribute("Name", "ActNew"), new XAttribute("ObjectId", id)));
        }
        return doc.Declaration + "\r\n" + doc;
    }

    [XaeScratchE2eFact]
    public async Task Each_supported_conflict_mode_does_what_the_plan_says()
    {
        var session = _session!;
        var ct = CancellationToken.None;
        try
        {
            await NewSolutionAsync(ct);
            var parts = await CreateUnitAsync("FB_Conf", ct, language: "ST");
            Assert.True((await session.SaveAllAsync("e2e", ct)).Succeeded);
            var original = await FingerprintAsync(parts, ct);
            var guid = PouGuid("FB_Conf");
            var v1 = Out("conf-v1.xml");
            Assert.True((await session.ExportPlcObjectAsync(parts[0], v1, overwrite: false, dryRun: false, "e2e", ct)).Succeeded);
            var v2 = Out("conf-v2.xml");
            File.WriteAllText(v2, MakeV2(File.ReadAllText(v1), "DoIt"));

            // fail: refused before XAE, in the dry run and for real.
            var failDry = await session.ImportPlcObjectAsync(Root, v2, new PlcImportOptions(DryRun: true), "e2e", ct);
            Log("fail, dry run", failDry.Plan!);
            Assert.False(failDry.Succeeded);
            Assert.Contains("onConflict=fail", failDry.Error);
            var fail = await session.ImportPlcObjectAsync(Root, v2, new PlcImportOptions(), "e2e", ct);
            Assert.False(fail.Applied);
            Assert.Equal(original, await FingerprintAsync(parts, ct));

            // skip: nothing changes, and the post-check says so.
            var skip = await session.ImportPlcObjectAsync(Root, v2, new PlcImportOptions(OnConflict: "skip"), "e2e", ct);
            Log("skip", new { skip.Succeeded, skip.Error, skip.Check });
            Assert.True(skip.Succeeded, skip.Error);
            Assert.Equal("Skipped", skip.Check!.Objects.Single().State);
            Assert.Equal(original, await FingerprintAsync(parts, ct));

            // rename: a copy FB_Conf_1 with the file's content; the original stays.
            var rename = await session.ImportPlcObjectAsync(Root, v2, new PlcImportOptions(OnConflict: "rename"), "e2e", ct);
            Log("rename", new { rename.Succeeded, rename.Error, rename.Check });
            if (!rename.Succeeded)
            {
                Log("stored body of the copy", (await session.ReadPlcObjectCodeAsync(Root + "^FB_Conf_1", ct)).Implementation ?? "(null)");
                Log("stored Get of the copy", (await session.ReadPlcObjectCodeAsync(Root + "^FB_Conf_1^Value^Get", ct)).Implementation ?? "(null)");
                Log("file", File.ReadAllText(v2));
            }
            Assert.True(rename.Succeeded, rename.Error);
            Assert.Equal($"FB_Conf_1", rename.Check!.Objects.Single().TreePath!.Split('^')[^1]);
            Assert.Equal(original, await FingerprintAsync(parts, ct));
            Assert.True((await session.DeletePlcObjectAsync(Root + "^FB_Conf_1", "e2e", ct)).Succeeded);

            // replace: refused until the removal of DoIt is accepted; then exact on 4026, refused on 4024.
            var refused = await session.ImportPlcObjectAsync(Root, v2, new PlcImportOptions(OnConflict: "replace"), "e2e", ct);
            Log("replace without consent", new { refused.Error, refused.XaeVersion });
            Assert.False(refused.Applied);
            var replace = await session.ImportPlcObjectAsync(Root, v2, new PlcImportOptions(OnConflict: "replace", AllowChildRemoval: true), "e2e", ct);
            Log("replace", new { replace.Succeeded, replace.Error, replace.XaeVersion, replace.Check, replace.Backups, replace.Warnings });
            if (PlcOpenConflictModes.ParseBuild(replace.XaeVersion) is not >= 4026)
            {
                Assert.False(replace.Applied);
                Assert.Contains("replace", replace.Error);
                Assert.Equal(original, await FingerprintAsync(parts, ct));
                return;
            }
            Assert.True(replace.Succeeded, replace.Error);
            var state = replace.Check!.Objects.Single();
            Assert.Equal("Replaced", state.State);
            Assert.Equal(new[] { "Method DoIt" }, state.RemovedChildren);
            Assert.Contains("v2", (await session.ReadPlcObjectCodeAsync(parts[0], ct)).Implementation);
            Assert.True((await session.ReadPlcObjectCodeAsync(parts[0] + "^ActNew", ct)).Succeeded);
            Assert.False((await session.ReadPlcObjectCodeAsync(parts[2], ct)).Succeeded);
            Assert.Single(replace.Backups!);
            Assert.NotNull(PlcBackupStore.ReadManifest(replace.Backups![0].BackupPath).NativeFile);
            Assert.True((await session.SaveAllAsync("e2e", ct)).Succeeded);
            Assert.Equal(guid, PouGuid("FB_Conf"));
        }
        catch
        {
            await EndOwnedXaeAsync();
            throw;
        }
    }

    // ---- replace with restore -------------------------------------------------------------------------------

    [XaeScratchE2eFact]
    public async Task A_failed_replace_of_an_fbd_function_block_is_restored()
    {
        var session = _session!;
        var ct = CancellationToken.None;
        try
        {
            await NewSolutionAsync(ct);
            var parts = await CreateUnitAsync("FB_Back", ct);
            Assert.True((await session.SaveAllAsync("e2e", ct)).Succeeded);
            var original = await FingerprintAsync(parts, ct);
            var guid = PouGuid("FB_Back");
            var v1 = Out("back-v1.xml");
            Assert.True((await session.ExportPlcObjectAsync(parts[0], v1, overwrite: false, dryRun: false, "e2e", ct)).Succeeded);
            var v2 = Out("back-v2.xml");
            File.WriteAllText(v2, MakeV2(File.ReadAllText(v1), "no such method"));

            var dry = await session.ImportPlcObjectAsync(Root, v2, new PlcImportOptions(DryRun: true, OnConflict: "replace"), "e2e", ct);
            if (PlcOpenConflictModes.ParseBuild(dry.XaeVersion) is not >= 4026)
            {
                Assert.False(dry.Succeeded);
                _output.WriteLine($"replace refused on {dry.XaeVersion}: {dry.Error}");
                return;
            }
            Assert.True(dry.Succeeded, dry.Error);

            // The post-check is made to fail, so the server must restore the replaced object from its backup.
            XaeShellSession.ImportCheckHook = check => check with { Succeeded = false, Problems = [.. check.Problems, "forced by the test"] };
            var replace = await session.ImportPlcObjectAsync(Root, v2, new PlcImportOptions(OnConflict: "replace"), "e2e", ct);
            XaeShellSession.ImportCheckHook = null;
            Log("replace with forced failure", new { replace.Succeeded, replace.Error, replace.Check, replace.Restore, replace.Backups });
            Assert.False(replace.Succeeded);
            Assert.True(replace.Applied);
            Assert.NotNull(replace.Restore);
            Assert.All(replace.Restore!, r => Assert.Equal("Restored", r.State));
            Assert.Equal(original, await FingerprintAsync(parts, ct));
            Assert.False((await session.ReadPlcObjectCodeAsync(parts[0] + "^ActNew", ct)).Succeeded);
            Assert.Equal(guid, PouGuid("FB_Back"));
            Assert.True((await session.SaveAllAsync("e2e", ct)).Succeeded);
            Assert.Equal(guid, PouGuid("FB_Back"));
            Assert.Equal(original, await FingerprintAsync(parts, ct));
        }
        catch
        {
            await EndOwnedXaeAsync();
            throw;
        }
        finally
        {
            XaeShellSession.ImportCheckHook = null;
        }
    }

    // ---- native import --------------------------------------------------------------------------------------

    [XaeScratchE2eFact]
    public async Task A_partial_native_batch_is_itemised_and_rolled_back()
    {
        var session = _session!;
        var ct = CancellationToken.None;
        try
        {
            await NewSolutionAsync(ct);
            await CreateUnitAsync("FB_Src", ct, language: "ST");
            Assert.True((await session.SaveAllAsync("e2e", ct)).Succeeded);
            var source = File.ReadAllText(Directory.GetFiles(_scratch, "FB_Src.TcPOU", SearchOption.AllDirectories).Single());
            var sourceId = System.Text.RegularExpressions.Regex.Match(source, "<POU Name=\"FB_Src\" Id=\"(\\{[^}]+\\})\"").Groups[1].Value;
            string Make(string name, bool bogus = false)
            {
                var text = source.Replace("FB_Src", name).Replace(sourceId, "{" + Guid.NewGuid() + "}");
                // Fresh member Ids, so no Id is used twice.
                text = System.Text.RegularExpressions.Regex.Replace(text, "(<(?:Action|Method|Property|Get|Set) Name=\"[^\"]+\" Id=\")\\{[^}]+\\}", m => m.Groups[1].Value + "{" + Guid.NewGuid() + "}");
                if (bogus)
                    text = text.Replace("<POU ", "<Bogus ").Replace("</POU>", "</Bogus>");
                var path = Out(name + ".TcPOU");
                File.WriteAllText(path, text, new System.Text.UTF8Encoding(true));
                return path;
            }

            // One good file: created, with the file's GUID, children and texts.
            var single = Make("FB_One");
            var one = await session.ImportPlcFilesCheckedAsync(Root, [single], rollbackOnFailure: false, "e2e", ct);
            Log("single", one);
            Assert.True(one.Succeeded, one.Error);
            var file = one.Check!.Files.Single();
            Assert.Equal("Created", file.State);
            Assert.Equal(file.FileGuid, file.Guid);
            Assert.Contains("Method DoIt", file.Children);

            // [ok, unknown object element, ok]: XAE throws and imports the first and the third file (measured).
            var batch = new[] { Make("FB_Ok1"), Make("FB_Bad", bogus: true), Make("FB_Ok2") };
            var partial = await session.ImportPlcFilesCheckedAsync(Root, batch, rollbackOnFailure: false, "e2e", ct);
            Log("partial batch", partial);
            Assert.False(partial.Succeeded);
            Assert.Equal(3, partial.Check!.Files.Count);
            Assert.Equal("NotCreated", partial.Check.Files[1].State);
            var created = partial.Check.CreatedPaths;
            _output.WriteLine("created: " + string.Join(", ", created));

            // The same batch again under new names, with rollback: whatever it created is deleted.
            var batch2 = new[] { Make("FB_Ok3"), Make("FB_Bad2", bogus: true), Make("FB_Ok4") };
            var rolled = await session.ImportPlcFilesCheckedAsync(Root, batch2, rollbackOnFailure: true, "e2e", ct);
            Log("rolled back", rolled);
            Assert.False(rolled.Succeeded);
            Assert.Null(rolled.RollbackFailures);
            foreach (var name in new[] { "FB_Ok3", "FB_Ok4", "FB_Bad2" })
                Assert.False((await session.ReadPlcObjectCodeAsync($"{Root}^{name}", ct)).Succeeded, $"{name} is still there");
            Assert.Equal(rolled.Check!.CreatedPaths.Order(), (rolled.RolledBack ?? []).Order());
        }
        catch
        {
            await EndOwnedXaeAsync();
            throw;
        }
    }

    private async Task EndOwnedXaeAsync()
    {
        try { _output.WriteLine(await _session!.TerminateOwnedXaeAsync(CancellationToken.None)); }
        catch (Exception ex) { _output.WriteLine("not terminated: " + ex.Message); }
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
        candidates.Add(@"C:\TwinCAT\3.1\Components\Base\PrjTemplate\TwinCAT Project.tsproj");
        return candidates.FirstOrDefault(File.Exists)
               ?? throw new FileNotFoundException("TwinCAT Project.tsproj template not found; looked in: " + string.Join("; ", candidates));
    }
}
