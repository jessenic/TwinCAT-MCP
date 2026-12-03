using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Automation;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Safety;
using TwinCatMcp.Source;
using Xunit;
using Xunit.Abstractions;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>The bookkeeping behind save_project/build_project's "written objects" check, with fake readers.</summary>
public sealed class WrittenObjectTrackerTests
{
    private const string Action = "TIPC^Plc1^Plc1 Project^PRG_Main^ActSafety";
    private const string Body = "bQ := bA;\r\n";

    private const string Before = "bQ := FALSE;";

    private static WrittenObjectTracker Tracker(string? file = @"C:\scratch\PRG_Main.TcPOU", string? previous = Before)
    {
        var tracker = new WrittenObjectTracker();
        tracker.Record(Action, implementation: true, Body, file, ["PRG_Main", "ActSafety"], previous);
        return tracker;
    }

    [Fact]
    public void Nothing_is_reported_while_IDE_and_file_hold_the_written_text()
    {
        var tracker = Tracker();
        Assert.Empty(tracker.Check(_ => "bQ := bA;", _ => "bQ := bA;\n"));
        Assert.Empty(tracker.Check(_ => Body, null, acknowledge: true));
        Assert.Equal(1, tracker.Count);
    }

    [Fact]
    public void A_body_that_became_empty_in_the_IDE_is_loud_every_time_until_a_save_acknowledges_it()
    {
        var tracker = Tracker();
        // build_project looks (twice here): nothing is used up.
        for (var round = 0; round < 2; round++)
        {
            var finding = Assert.Single(tracker.Check(_ => "", _ => ""));
            Assert.True(finding.Loud);
            Assert.Equal(("IDE", "empty", "implementation"), (finding.Where, finding.State, finding.Aspect));
            Assert.Contains("EMPTY", finding.Message);
            Assert.Contains(Action, finding.Message);
        }

        // save_project reports it once more and takes the empty body as the new state: a body somebody emptied
        // on purpose does not fail every later save.
        Assert.True(Assert.Single(tracker.Check(_ => "", _ => "", acknowledge: true)).Loud);
        Assert.Empty(tracker.Check(_ => "", _ => "", acknowledge: true));
    }

    [Fact]
    public void A_body_that_reverted_to_the_text_from_before_the_write_is_loud()
    {
        // An edit of an existing action that went back to its previous, non-empty text.
        var finding = Assert.Single(Tracker().Check(_ => Before, _ => Before, acknowledge: true));
        Assert.Equal((true, "IDE", "reverted"), (finding.Loud, finding.Where, finding.State));
        Assert.Contains("BEFORE", finding.Message);
    }

    [Fact]
    public void A_reverted_body_still_fails_the_save_after_a_build_has_looked_at_it()
    {
        var tracker = Tracker();
        Assert.True(Assert.Single(tracker.Check(_ => Before, _ => Before)).Loud);                     // build_project
        Assert.True(Assert.Single(tracker.Check(_ => Before, _ => Before, acknowledge: true)).Loud);  // save_project
        Assert.Empty(tracker.Check(_ => Before, _ => Before, acknowledge: true));                     // reported once by a save
    }

    [Fact]
    public void A_body_changed_to_other_text_is_a_warning_and_a_save_takes_it_as_the_new_reference()
    {
        var tracker = Tracker();
        var finding = Assert.Single(tracker.Check(_ => "bQ := bB;", null));
        Assert.False(finding.Loud);
        Assert.Equal("different", finding.State);
        Assert.Single(tracker.Check(_ => "bQ := bB;", null));                                          // not acknowledged yet
        Assert.Single(tracker.Check(_ => "bQ := bB;", _ => "bQ := bB;", acknowledge: true));
        Assert.Empty(tracker.Check(_ => "bQ := bB;", _ => "bQ := bB;"));

        // Without a known previous text, the old text coming back is only "different".
        Assert.False(Assert.Single(Tracker(previous: null).Check(_ => Before, null)).Loud);
    }

    [Fact]
    public void A_file_that_does_not_hold_the_IDE_text_after_a_save_is_loud()
    {
        var empty = Assert.Single(Tracker().Check(_ => Body, _ => ""));
        Assert.Equal((true, "disk", "empty"), (empty.Loud, empty.Where, empty.State));
        Assert.Contains("do not commit or download", empty.Message);

        var stale = Assert.Single(Tracker().Check(_ => Body, _ => "old;"));
        Assert.Equal((true, "disk", "not saved"), (stale.Loud, stale.Where, stale.State));

        var missing = Assert.Single(Tracker().Check(_ => Body, _ => null));
        Assert.Equal((true, "disk", "missing"), (missing.Loud, missing.Where, missing.State));
    }

    [Fact]
    public void An_object_whose_file_is_unknown_is_named_when_the_disk_is_checked()
    {
        var unknown = Assert.Single(Tracker(file: null).Check(_ => Body, _ => ""));
        Assert.Equal((false, "disk", "unknown"), (unknown.Loud, unknown.Where, unknown.State));
        Assert.Empty(Tracker(file: null).Check(_ => Body, null));
    }

    [Fact]
    public void A_written_object_that_vanished_is_loud_and_forgotten_by_the_save()
    {
        var tracker = Tracker();
        var atBuild = Assert.Single(tracker.Check(_ => null, null));
        Assert.Equal((true, "missing"), (atBuild.Loud, atBuild.State));
        Assert.Equal(1, tracker.Count);

        Assert.True(Assert.Single(tracker.Check(_ => null, _ => null, acknowledge: true)).Loud);
        Assert.Equal(0, tracker.Count);
        Assert.Empty(tracker.Check(_ => null, null));
    }
    [Fact]
    public void Entries_are_keyed_by_path_and_aspect_and_forgotten_with_their_parent()
    {
        var tracker = Tracker();
        tracker.Record(Action.ToUpperInvariant(), implementation: true, "bQ := bC;", null, null);
        tracker.Record("TIPC^Plc1^Plc1 Project^PRG_Main", implementation: false, "PROGRAM PRG_Main", null, null);
        tracker.Record("TIPC^Plc1^Plc1 Project^PRG_Main2", implementation: true, "x;", null, null);
        Assert.Equal(3, tracker.Count);

        tracker.Forget("TIPC^Plc1^Plc1 Project^PRG_Main");
        Assert.Equal("TIPC^Plc1^Plc1 Project^PRG_Main2", Assert.Single(tracker.Entries).TreePath);
        tracker.Clear();
        Assert.Equal(0, tracker.Count);
    }

    [Fact]
    public void Graphical_bodies_are_compared_as_models_not_as_text()
    {
        const string body = """<NWL><XmlArchive><Data><o xml:space="preserve" t="NWLImplementationObject"><v n="NetworkListComment">""</v></o></Data></XmlArchive></NWL>""";
        var tracker = new WrittenObjectTracker();
        tracker.Record("TIPC^Plc1^Plc1 Project^PRG_Main^ActFbd1", true, body, @"C:\scratch\PRG_Main.TcPOU", ["PRG_Main", "ActFbd1"]);

        var indented = body.Replace("><", ">\r\n  <");
        Assert.Empty(tracker.Check(_ => indented, _ => indented));
        Assert.Single(tracker.Check(_ => indented, _ => indented.Replace("\"\"", "\"x\"")));
    }
}

public sealed class PlcCodeSessionLogicTests
{
    [Theory]
    [InlineData(@"C:\scratch\Plc1\PRG_Main.TcPOU", true)]
    [InlineData(@"c:\SCRATCH\plc1\prg_main.tcpou", true)]
    [InlineData(@"C:\scratch\Plc1\PRG_Main.TcPOU;PRG_Main.ActSafety", true)]
    [InlineData(@"C:\scratch\Plc1\Sub\..\PRG_Main.TcPOU;PRG_Main", true)]
    [InlineData(@"C:\scratch\Plc1\PRG_Main2.TcPOU", false)]
    [InlineData(@"C:\scratch\Plc1\PRG_Main.TcPOU.bak;PRG_Main", false)]
    [InlineData(@"C:\scratch\Other\PRG_Main.TcPOU;PRG_Main.ActSafety", false)]
    public void A_document_belongs_to_a_file_by_its_path_in_front_of_the_member_suffix(string documentName, bool expected)
        => Assert.Equal(expected, XaeShellSession.DocumentBelongsTo(documentName, @"C:\scratch\Plc1\PRG_Main.TcPOU"));

    [Fact]
    public void Generate_mappings_is_tried_on_the_mappings_node_before_the_project()
        => Assert.Equal(
            [@"Scratch\Machine\I/O\Mappings", @"Scratch\Machine"],
            XaeShellSession.MappingCommandSelections("Scratch", "Machine", checkOnly: false));

    [Fact]
    public void The_link_check_is_tried_on_the_nodes_that_hold_links_and_ends_with_the_project()
    {
        var selections = XaeShellSession.MappingCommandSelections("Scratch", "Machine", checkOnly: true);
        Assert.Equal(@"Scratch\Machine", selections[^1]);
        Assert.Contains(@"Scratch\Machine\I/O\Mappings", selections);
    }

    [Theory]
    [InlineData(true, "match")]      // a normal write
    [InlineData(true, "unknown")]    // set, but the read-back failed
    [InlineData(false, null)]        // a dry run
    public void The_text_from_before_a_write_is_kept_as_a_file_whatever_the_outcome(bool applied, string? state)
    {
        var result = new PlcCodeWriteResult(applied, Succeeded: state != "unknown", "TIPC^Plc1^Plc1 Project^PRG_Main^ActSafety", "bQ := FALSE;", "test",
            Error: state == "unknown" ? "verifying it failed" : null, StoredState: state);

        var shaped = AutomationTools.PreviousToFile(result, result.TreePath, "implementation", toFile: true);
        try
        {
            Assert.Null(shaped.PreviousText);
            Assert.NotNull(shaped.PreviousTextFile);
            Assert.Equal("bQ := FALSE;", File.ReadAllText(shaped.PreviousTextFile!.Path));
        }
        finally
        {
            if (shaped.PreviousTextFile is { } file) File.Delete(file.Path);
        }

        // Inline callers get it inline; a refusal has no previous text and gets no file.
        Assert.Equal("bQ := FALSE;", AutomationTools.PreviousToFile(result, result.TreePath, "implementation", toFile: false).PreviousText);
        var refused = AutomationTools.PreviousToFile(result with { PreviousText = null }, result.TreePath, "implementation", toFile: true);
        Assert.Null(refused.PreviousTextFile);
    }

    private const int Pou = PlcObjectKinds.FunctionBlock, Folder = PlcObjectKinds.Folder, Method = PlcObjectKinds.Method,
        Property = PlcObjectKinds.Property, Getter = PlcObjectKinds.PropertyGet, Act = PlcObjectKinds.Action;

    /// <summary>The names that address an object in its file, derived from the tree (item first, then parents).</summary>
    [Fact]
    public void File_element_names_skip_folders_inside_a_pou()
    {
        // A POU in a project folder is the file's own element.
        Assert.Equal(("FB_Latch", 0), Names(("FB_Latch", Pou)));
        // A member directly under its POU.
        Assert.Equal(("PRG_Main/ActSafety", 1), Names(("ActSafety", Act), ("PRG_Main", Pou)));
        // A method in a folder of the function block: the file stores it as a child of the POU (FolderPath attribute).
        Assert.Equal(("FB_Latch/DoIt", 2), Names(("DoIt", Method), ("Helpers", Folder), ("FB_Latch", Pou)));
        // Nested folders, and a property accessor inside one.
        Assert.Equal(("FB_Latch/Value/Get", 4),
            Names(("Get", Getter), ("Value", Property), ("Inner", Folder), ("Helpers", Folder), ("FB_Latch", Pou)));

        static (string, int) Names(params (string Name, int ItemType)[] chain)
        {
            var (names, owner) = XaeShellSession.FileElementNames(chain);
            return (string.Join('/', names), owner);
        }
    }

    [Fact]
    public void A_member_in_a_pou_folder_is_found_in_the_file_by_those_names()
    {
        const string file = """
            <?xml version="1.0" encoding="utf-8"?>
            <TcPlcObject Version="1.1.0.1">
              <POU Name="FB_Latch" Id="{11111111-1111-1111-1111-111111111111}" SpecialFunc="None">
                <Declaration><![CDATA[FUNCTION_BLOCK FB_Latch]]></Declaration>
                <Implementation><ST><![CDATA[]]></ST></Implementation>
                <Folder Name="Helpers" Id="{22222222-2222-2222-2222-222222222222}" />
                <Method Name="DoIt" Id="{33333333-3333-3333-3333-333333333333}" FolderPath="Helpers\">
                  <Declaration><![CDATA[METHOD DoIt]]></Declaration>
                  <Implementation><ST><![CDATA[bQ := bA;]]></ST></Implementation>
                </Method>
              </POU>
            </TcPlcObject>
            """;
        var (names, _) = XaeShellSession.FileElementNames([("DoIt", Method), ("Helpers", Folder), ("FB_Latch", Pou)]);
        Assert.Equal("bQ := bA;", PlcObjectFile.FindInText(file, names)?.Implementation);
    }

    [Fact]
    public async Task A_failed_variable_link_check_never_claims_a_possible_change()
    {
        if (!OperatingSystem.IsWindows()) return;
        var audit = Path.Combine(Path.GetTempPath(), $"plc-code-audit-{Guid.NewGuid():N}.jsonl");
        try
        {
            using var dispatcher = new StaThreadDispatcher();
            await using var session = new XaeShellSession(dispatcher, Options.Create(new AutomationOptions()), NullLogger<XaeShellSession>.Instance);
            var gate = new SafetyGate(Options.Create(new SafetyOptions()), new OperationAuditLog(audit, NullLogger<OperationAuditLog>.Instance));

            // No solution is open: the check fails before any command runs.
            using var json = JsonDocument.Parse(await ConfigurationTools.CheckXaeVariableLinks(session, gate));

            Assert.False(json.RootElement.GetProperty("Succeeded").GetBoolean());
            Assert.False(json.RootElement.GetProperty("Applied").GetBoolean());
            Assert.False(json.RootElement.GetProperty("MayHaveApplied").GetBoolean());
        }
        finally { File.Delete(audit); }
    }
}

/// <summary>Marks a test that launches its own XAE Shell and works only in a scratch solution it creates and deletes.</summary>
public sealed class XaeScratchE2eFactAttribute : FactAttribute
{
    public XaeScratchE2eFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("TWINCAT_E2E") != "1")
            Skip = "Set TWINCAT_E2E=1 to run XAE Shell tests on a scratch solution the test creates under %LOCALAPPDATA%\\TwinCatMcp\\plc-scratch.";
    }
}

/// <summary>
/// Replays the sequence that lost code: an FBD program with FBD actions, a new ST action, an immediate write of
/// its body, a graphical write to a sibling action, build, save, close and reopen. After every step the body must
/// be in the IDE and in the POU's file. Runs in an XAE the session launches, on a new scratch solution (no
/// activation, no download, no login).
/// </summary>
public sealed class PlcCodeWriteSequenceE2eTests : IAsyncLifetime
{
    private const string StBody = "// interlock handling\r\nIF bStop THEN\r\n\tbRun := FALSE;\r\nELSIF bStart THEN\r\n\tbRun := TRUE;\r\nEND_IF\r\n";
    private const string ProgramDeclaration = "PROGRAM PRG_Main\r\nVAR\r\n\tbStart : BOOL;\r\n\tbStop : BOOL;\r\n\tbRun : BOOL;\r\nEND_VAR\r\n";

    private readonly StaThreadDispatcher _dispatcher = new();
    private readonly ITestOutputHelper _output;
    private readonly string _scratch = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "plc-scratch", $"e2e-write-verify-{Guid.NewGuid():N}"[..28]);
    private XaeShellSession? _session;

    public PlcCodeWriteSequenceE2eTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync()
    {
        // TWINCAT_E2E_PROGID picks the shell (TcXaeShell.DTE.15.0 = 32-bit, 17.0 = 64-bit); default: the newest one.
        _session = new XaeShellSession(_dispatcher, Options.Create(new AutomationOptions { ShowIde = false, DteProgId = Environment.GetEnvironmentVariable("TWINCAT_E2E_PROGID"), PlcBackupRoot = Path.Combine(_scratch, "backups") }),
            NullLogger<XaeShellSession>.Instance);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_session is not null)
            await _session.DisposeAsync();
        _dispatcher.Dispose();
        for (var attempt = 0; attempt < 10 && Directory.Exists(_scratch); attempt++)
        {
            try { Directory.Delete(_scratch, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(1000); }
        }
    }

    [XaeScratchE2eFact]
    public async Task New_st_action_keeps_its_body_through_sibling_fbd_write_build_save_close_and_reopen()
    {
        var session = _session!;
        var none = CancellationToken.None;
        var template = TwinCatProjectTemplate();
        var solution = Path.Combine(_scratch, "Scratch.sln");
        Directory.CreateDirectory(_scratch);

        Assert.True((await Step(session.CreateXaeSolutionAsync(solution, none), "creating the solution")).Open);
        await Step(session.AddTwinCatProjectAsync("Scratch", template, none), "adding the TwinCAT project");
        await Step(session.AddPlcProjectAsync("Plc1", "Standard PLC Template", none), "adding the PLC project");
        const string root = "TIPC^Plc1^Plc1 Project";
        const string program = root + "^PRG_Main";
        const string action = program + "^ActSafety";
        const string sibling = program + "^ActFbd1";

        var pou = await session.CreatePlcObjectAsync(root, "PRG_Main", "Pou", new PlcObjectCreateOptions(PouType: "Program", Language: "FBD"), "e2e", none);
        Assert.True(pou.Succeeded, pou.Error);
        Assert.False(string.IsNullOrEmpty(pou.Guid), "A created POU reports its GUID.");
        Assert.True(File.Exists(pou.File), $"The POU file is reported and exists: '{pou.File}'.");
        var file = pou.File!;
        var declared = await session.WritePlcObjectCodeAsync(program, implementation: false, ProgramDeclaration, dryRun: false, "e2e", none);
        Assert.True(declared.Succeeded && declared.Verified, declared.Error);

        foreach (var name in new[] { "ActFbd1", "ActFbd2" })
        {
            var fbd = await session.CreatePlcObjectAsync(program, name, "Action", new PlcObjectCreateOptions(Language: "FBD"), "e2e", none);
            Assert.True(fbd.Succeeded, fbd.Error);
            Assert.Equal(PlcObjectFile.Find(file, ["PRG_Main", name])?.Id, fbd.Guid);
        }

        // 1. Create the ST action: it has a GUID and exists in the file at once.
        var created = await session.CreatePlcObjectAsync(program, "ActSafety", "Action", new PlcObjectCreateOptions(Language: "ST"), "e2e", none);
        Assert.True(created.Succeeded, created.Error);
        Assert.False(string.IsNullOrEmpty(created.Guid), "A created action reports its GUID.");
        Assert.Equal(file, created.File, ignoreCase: true);
        Assert.Equal(created.Guid, PlcObjectFile.Find(file, ["PRG_Main", "ActSafety"])?.Id);

        // 2. Write its body immediately: verified in the IDE and in the file.
        var written = await session.WritePlcObjectCodeAsync(action, implementation: true, StBody, dryRun: false, "e2e", none);
        _output.WriteLine($"write: state={written.StoredState} onDisk={written.OnDisk} attempts={written.Attempts} warnings={string.Join(" | ", written.Warnings ?? [])}");
        Assert.True(written.Succeeded, written.Error);
        Assert.True(written.Verified);
        Assert.Equal("match", written.StoredState);
        Assert.True(written.OnDisk);
        await AssertBodyAsync("after the write");

        // 3. A graphical write to a sibling action of the same POU file (this reloaded the file and dropped the text).
        var fbdBefore = (await session.ReadPlcObjectCodeAsync(sibling, none)).Implementation!;
        Assert.StartsWith("<NWL", fbdBefore.TrimStart());
        var fbdNew = fbdBefore.Replace("<v n=\"NetworkListComment\">\"\"</v>", "<v n=\"NetworkListComment\">\"e2e\"</v>");
        var siblingWrite = await session.WritePlcObjectCodeAsync(sibling, implementation: true, fbdNew, dryRun: false, "e2e", none);
        Assert.True(siblingWrite.Succeeded, siblingWrite.Error);
        Assert.True(siblingWrite.Verified);
        await AssertBodyAsync("after the sibling FBD write");
        Assert.True(PlcCodeComparison.Same(ProgramDeclaration, (await session.ReadPlcObjectCodeAsync(program, none)).Declaration));

        // 4. Build and save: neither reports a written object as lost.
        var build = await session.BuildAsync(null, none);
        _output.WriteLine($"build: succeeded={build.Succeeded} errors={build.ErrorCount} {string.Join(" | ", build.Errors.Select(e => e.Description))}");
        Assert.Null(build.WrittenObjectWarnings);
        await AssertBodyAsync("after the build");

        var save = await session.SaveAllAsync("e2e", none);
        Assert.True(save.Succeeded, save.Error);
        Assert.Null(save.Warnings);
        await AssertBodyAsync("after the save");

        // 5. Close (nothing unsaved, so no discard is needed) and reopen.
        var closed = await session.CloseProjectAsync(discardUnsaved: false, none);
        Assert.False(closed.Open, $"{closed.Error} {string.Join(" | ", closed.Unsaved ?? [])}");
        AssertDisk("after the close");

        Assert.True((await session.OpenProjectAsync(solution, none)).Open);
        await AssertBodyAsync("after reopening");
        Assert.Contains("\"e2e\"", (await session.ReadPlcObjectCodeAsync(sibling, none)).Implementation);
        await session.CloseProjectAsync(discardUnsaved: false, none);

        async Task AssertBodyAsync(string when)
        {
            var ide = await session.ReadPlcObjectCodeAsync(action, none);
            Assert.True(ide.Succeeded, $"{when}: {ide.Error}");
            Assert.True(PlcCodeComparison.Same(StBody, ide.Implementation), $"{when}: the IDE holds {ide.Implementation?.Length ?? 0} characters instead of the written body.");
            AssertDisk(when);
        }

        void AssertDisk(string when)
        {
            var disk = PlcObjectFile.Find(file, ["PRG_Main", "ActSafety"]);
            Assert.True(disk is not null, $"{when}: the action is not in '{file}'.");
            Assert.True(PlcCodeComparison.Same(StBody, disk!.Implementation), $"{when}: the file holds {disk.Implementation?.Length ?? 0} characters instead of the written body.");
        }
    }

    /// <summary>
    /// Members kept in a folder inside a function block: the tree has the folder as a level, the file does not
    /// (FolderPath attribute). ST and graphical writes to such members, and a graphical write to a sibling, must
    /// find them in the file; a minified network put into a laid-out body must be stored as the same model.
    /// </summary>
    [XaeScratchE2eFact]
    public async Task Members_in_a_folder_of_a_function_block_are_written_verified_and_protected()
    {
        var session = _session!;
        var none = CancellationToken.None;
        var solution = Path.Combine(_scratch, "Scratch.sln");
        Directory.CreateDirectory(_scratch);

        Assert.True((await Step(session.CreateXaeSolutionAsync(solution, none), "creating the solution")).Open);
        await Step(session.AddTwinCatProjectAsync("Scratch", TwinCatProjectTemplate(), none), "adding the TwinCAT project");
        await Step(session.AddPlcProjectAsync("Plc1", "Standard PLC Template", none), "adding the PLC project");
        const string root = "TIPC^Plc1^Plc1 Project";
        const string block = root + "^FB_Latch";
        const string folder = block + "^Helpers";
        const string method = folder + "^DoIt";
        const string fbdMethod = folder + "^DoFbd";
        const string action = block + "^ActFbd";
        const string body = "bQ := bA AND NOT bB;\r\n";

        var pou = await session.CreatePlcObjectAsync(root, "FB_Latch", "FunctionBlock", new PlcObjectCreateOptions(Language: "ST"), "e2e", none);
        Assert.True(pou.Succeeded, pou.Error);
        var file = pou.File!;
        var declared = await session.WritePlcObjectCodeAsync(block, implementation: false,
            "FUNCTION_BLOCK FB_Latch\r\nVAR\r\n\tbA : BOOL;\r\n\tbB : BOOL;\r\n\tbQ : BOOL;\r\nEND_VAR\r\n", dryRun: false, "e2e", none);
        Assert.True(declared.Succeeded, declared.Error);

        var helpers = await session.CreatePlcObjectAsync(block, "Helpers", "Folder", new PlcObjectCreateOptions(), "e2e", none);
        Assert.True(helpers.Succeeded, helpers.Error);
        var tree = await session.GetProjectTreeAsync(block, 3, none);
        _output.WriteLine("tree: " + JsonSerializer.Serialize(tree));

        var created = await session.CreatePlcObjectAsync(folder, "DoIt", "Method", new PlcObjectCreateOptions(Language: "ST"), "e2e", none);
        _output.WriteLine($"create in folder: guid={created.Guid} file={created.File} warnings={string.Join(" | ", created.Warnings ?? [])}");
        Assert.True(created.Succeeded, created.Error);
        Assert.Equal(file, created.File, ignoreCase: true);
        Assert.Equal(PlcObjectFile.Find(file, ["FB_Latch", "DoIt"])?.Id, created.Guid);
        Assert.False(string.IsNullOrEmpty(created.Guid), "A method created in a folder reports its GUID.");

        // An ST write to the member in the folder: verified in the IDE and found in the file.
        var written = await session.WritePlcObjectCodeAsync(method, implementation: true, body, dryRun: false, "e2e", none);
        _output.WriteLine($"st write in folder: state={written.StoredState} onDisk={written.OnDisk} warnings={string.Join(" | ", written.Warnings ?? [])}");
        Assert.True(written.Succeeded && written.Verified, written.Error);
        Assert.True(written.OnDisk);
        Assert.Null(written.Warnings);
        AssertMethodOnDisk("after the write");

        // A graphical member in the same folder, and a graphical action beside the folder.
        foreach (var (parent, name, kind) in new[] { (folder, "DoFbd", "Method"), (block, "ActFbd", "Action") })
        {
            var fbd = await session.CreatePlcObjectAsync(parent, name, kind, new PlcObjectCreateOptions(Language: "FBD"), "e2e", none);
            Assert.True(fbd.Succeeded, fbd.Error);
            Assert.Equal(PlcObjectFile.Find(file, ["FB_Latch", name])?.Id, fbd.Guid);
        }

        // Graphical write to the member in the folder (this was refused: the folder counted as "not in the file").
        var before = (await session.ReadPlcObjectCodeAsync(fbdMethod, none)).Implementation!;
        var inFolder = await session.WritePlcObjectCodeAsync(fbdMethod, implementation: true,
            before.Replace("<v n=\"NetworkListComment\">\"\"</v>", "<v n=\"NetworkListComment\">\"e2e\"</v>"), dryRun: false, "e2e", none);
        _output.WriteLine($"fbd write in folder: state={inFolder.StoredState} onDisk={inFolder.OnDisk} error={inFolder.Error} warnings={string.Join(" | ", inFolder.Warnings ?? [])}");
        Assert.True(inFolder.Succeeded && inFolder.Verified, inFolder.Error);
        Assert.True(inFolder.OnDisk);
        await AssertMethodAsync("after the graphical write in the folder");

        // Graphical write to the sibling action: a network without any layout (a minified copy of the stored one,
        // with its own Id and a title) goes into the laid-out body XAE stores. It is given line breaks element by
        // element and must come back as the same model; the method in the folder is snapshotted and keeps its text.
        var actionBody = (await session.ReadPlcObjectCodeAsync(action, none)).Implementation!;
        var network = NwlNetworks.Get(actionBody, "1", minify: true)
            .Replace("<v n=\"Id\">1L</v>", "<v n=\"Id\">2L</v>").Replace("<v n=\"Title\">\"\"</v>", "<v n=\"Title\">\"e2e\"</v>");
        Assert.DoesNotContain("\n", network);
        var mixed = NwlNetworks.Insert(actionBody, 0, network);
        var sibling = await session.WritePlcObjectCodeAsync(action, implementation: true, mixed, dryRun: false, "e2e", none);
        _output.WriteLine($"mixed-layout fbd write: state={sibling.StoredState} onDisk={sibling.OnDisk} error={sibling.Error} warnings={string.Join(" | ", sibling.Warnings ?? [])}");
        Assert.True(sibling.Succeeded && sibling.Verified, sibling.Error);
        var stored = (await session.ReadPlcObjectCodeAsync(action, none)).Implementation!;
        Assert.True(GraphicalXml.SameModel(mixed, stored), "XAE stores the body with the minified network as the same model.");
        var storedNetwork = NwlNetworks.Get(stored, "e2e");
        _output.WriteLine($"stored as written: {NwlNetworks.Get(GraphicalXml.PrepareForWrite(mixed), "e2e") == storedNetwork}; stored network: {storedNetwork}");
        Assert.Contains("<l2 n=\"ILLines\" />", storedNetwork);
        Assert.Contains("\n", storedNetwork);        await AssertMethodAsync("after the sibling graphical write");

        var build = await session.BuildAsync(null, none);
        _output.WriteLine($"build: succeeded={build.Succeeded} errors={build.ErrorCount} {string.Join(" | ", build.Errors.Select(e => e.Description))}");
        Assert.Null(build.WrittenObjectWarnings);

        // Created objects are not in the project file until a save: the close is refused, then allowed.
        var refused = await session.CloseProjectAsync(discardUnsaved: false, none);
        Assert.True(refused.Open);
        Assert.Contains(refused.Unsaved!, u => u.Contains("created") && u.Contains("DoIt"));

        var save = await session.SaveAllAsync("e2e", none);
        Assert.True(save.Succeeded, save.Error);
        Assert.Null(save.Warnings);
        var closed = await session.CloseProjectAsync(discardUnsaved: false, none);
        Assert.False(closed.Open, $"{closed.Error} {string.Join(" | ", closed.Unsaved ?? [])}");
        AssertMethodOnDisk("after the close");
        Assert.Contains("FolderPath=\"Helpers\\\"", File.ReadAllText(file));

        async Task AssertMethodAsync(string when)
        {
            var ide = await session.ReadPlcObjectCodeAsync(method, none);
            Assert.True(ide.Succeeded, $"{when}: {ide.Error}");
            Assert.True(PlcCodeComparison.Same(body, ide.Implementation), $"{when}: the IDE holds {ide.Implementation?.Length ?? 0} characters instead of the written body.");
            AssertMethodOnDisk(when);
        }

        void AssertMethodOnDisk(string when)
        {
            var disk = PlcObjectFile.Find(file, ["FB_Latch", "DoIt"]);
            Assert.True(disk is not null, $"{when}: the method is not in '{file}'.");
            Assert.True(PlcCodeComparison.Same(body, disk!.Implementation), $"{when}: the file holds {disk.Implementation?.Length ?? 0} characters instead of the written body.");
        }
    }

    /// <summary>A hidden XAE can stall on start; fail the test (and end the XAE this session launched) instead of hanging.</summary>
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
