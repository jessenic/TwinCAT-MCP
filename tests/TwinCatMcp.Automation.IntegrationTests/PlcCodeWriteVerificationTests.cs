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

    private static WrittenObjectTracker Tracker(string? file = @"C:\scratch\PRG_Main.TcPOU")
    {
        var tracker = new WrittenObjectTracker();
        tracker.Record(Action, implementation: true, Body, file, ["PRG_Main", "ActSafety"]);
        return tracker;
    }

    [Fact]
    public void Nothing_is_reported_while_IDE_and_file_hold_the_written_text()
    {
        var tracker = Tracker();
        Assert.Empty(tracker.Check(_ => "bQ := bA;", _ => "bQ := bA;\n"));
        Assert.Empty(tracker.Check(_ => Body, null));
        Assert.Equal(1, tracker.Count);
    }

    [Fact]
    public void A_body_that_became_empty_in_the_IDE_is_loud_and_stays_reported()
    {
        var tracker = Tracker();
        for (var round = 0; round < 2; round++)
        {
            var finding = Assert.Single(tracker.Check(_ => "", _ => ""));
            Assert.True(finding.Loud);
            Assert.Equal(("IDE", "empty", "implementation"), (finding.Where, finding.State, finding.Aspect));
            Assert.Contains("EMPTY", finding.Message);
            Assert.Contains(Action, finding.Message);
        }

        // Once the text is back the object is fine again.
        Assert.Empty(tracker.Check(_ => Body, _ => Body));
    }

    [Fact]
    public void A_changed_body_is_a_warning_once_and_becomes_the_new_reference()
    {
        var tracker = Tracker();
        var finding = Assert.Single(tracker.Check(_ => "bQ := bB;", null));
        Assert.False(finding.Loud);
        Assert.Equal("different", finding.State);
        Assert.Empty(tracker.Check(_ => "bQ := bB;", _ => "bQ := bB;"));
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

        // Without a known file only the IDE is compared.
        Assert.Empty(Tracker(file: null).Check(_ => Body, _ => ""));
    }

    [Fact]
    public void A_deleted_object_is_reported_once_and_forgotten()
    {
        var tracker = Tracker();
        var finding = Assert.Single(tracker.Check(_ => null, null));
        Assert.Equal((false, "missing"), (finding.Loud, finding.State));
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
        _session = new XaeShellSession(_dispatcher, Options.Create(new AutomationOptions { ShowIde = false }), NullLogger<XaeShellSession>.Instance);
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
