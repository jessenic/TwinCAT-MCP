using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Automation.Models;
using Xunit;
using Xunit.Abstractions;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// edit_plc_object in a real XAE (TWINCAT_E2E=1): a failed body write restores the declaration, a second failure
/// during the restore returns the state per part and blocks the object, and a check or build reports only the new
/// errors of the object and rolls the edit back. Runs in an XAE the session launches, on a scratch solution under
/// %LOCALAPPDATA%\TwinCatMcp\plc-scratch (no activation, no download, no login).
/// </summary>
public sealed class PlcEditTransactionE2eTests : IAsyncLifetime
{
    private const string Root = "TIPC^Plc1^Plc1 Project";
    private const string Pou = Root + "^POUs^PRG_Edit";
    private const string Declaration = "PROGRAM PRG_Edit\r\nVAR\r\n\tbA : BOOL;\r\n\tbOut : BOOL;\r\nEND_VAR\r\n";
    private const string Body = "bOut := bA;\r\n";

    private readonly StaThreadDispatcher _dispatcher = new();
    private readonly ITestOutputHelper _output;
    private readonly string _scratch = E2eScratch.Folder("h2-core", 20);
    private XaeShellSession? _session;

    public PlcEditTransactionE2eTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync()
    {
        _session = new XaeShellSession(_dispatcher, Options.Create(new AutomationOptions
        {
            ShowIde = false,
            DteProgId = Environment.GetEnvironmentVariable("TWINCAT_E2E_PROGID"),
            PlcBackupRoot = Path.Combine(_scratch, "backups"),
        }), NullLogger<XaeShellSession>.Instance);
        // The raw messages XAE showed at each moment, so a run documents the Error List shape of its build.
        _session.MessagesReadForTests = (moment, snapshot) =>
        {
            _output.WriteLine($"[{DateTime.Now:HH:mm:ss.fff} {moment}] Error List: {snapshot.ErrorList.Count} item(s); panes: " +
                              string.Join(", ", snapshot.Panes.Select(p => $"'{p.Key}' {p.Value.Length} chars")));
            if (Environment.GetEnvironmentVariable("TWINCAT_E2E_PANE_TAIL") == "1")
                foreach (var (pane, text) in snapshot.Panes)
                    _output.WriteLine($"  tail of '{pane}': {text[Math.Max(0, text.Length - 400)..].Replace("\r", "").Replace("\n", " / ")}");
            foreach (var e in snapshot.ErrorList)
                _output.WriteLine($"  {JsonSerializer.Serialize(e)}");
            foreach (var (pane, text) in snapshot.Panes)
                foreach (var line in PlcEditTransaction.ErrorLines(text))
                    _output.WriteLine($"  pane '{pane}': {line}");
        };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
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

    /// <summary>The scratch solution with PRG_Edit and PRG_Other (which already has an error), both called from MAIN so they compile.</summary>
    private async Task SetUpAsync(bool otherWithError, CancellationToken ct)
    {
        var session = _session!;
        Directory.CreateDirectory(_scratch);
        Assert.True((await Step(session.CreateXaeSolutionAsync(Path.Combine(_scratch, "Scratch.sln"), ct), "creating the solution")).Open);
        _output.WriteLine($"XAE launched by this test: pid {session.OwnedXaeProcessId}");
        await Step(session.AddTwinCatProjectAsync("Scratch", E2eScratch.Template(_scratch), ct), "adding the TwinCAT project");
        await Step(E2eScratch.AddPlcProjectAsync(() => session.AddPlcProjectAsync("Plc1", "Standard PLC Template", ct), ct), "adding the PLC project");

        foreach (var (name, declaration, body) in new[]
                 {
                     ("PRG_Edit", Declaration, Body),
                     ("PRG_Other", "PROGRAM PRG_Other\r\nVAR\r\n\tbB : BOOL;\r\nEND_VAR\r\n", otherWithError ? "bB := bMissing;\r\n" : "bB := NOT bB;\r\n"),
                 })
        {
            var created = await session.CreatePlcObjectAsync(Root + "^POUs", name, "Program", new PlcObjectCreateOptions(Language: "ST"), "e2e", ct);
            Assert.True(created.Succeeded, created.Error);
            Assert.True((await session.WritePlcObjectCodeAsync(Root + "^POUs^" + name, false, declaration, false, "e2e", ct)).Verified);
            Assert.True((await session.WritePlcObjectCodeAsync(Root + "^POUs^" + name, true, body, false, "e2e", ct)).Verified);
        }
        Assert.True((await session.WritePlcObjectCodeAsync(Root + "^POUs^MAIN", true, "PRG_Edit();\r\nPRG_Other();\r\n", false, "e2e", ct)).Verified);
    }

    private async Task<(string Declaration, string Implementation)> HashesAsync(CancellationToken ct)
    {
        var read = await _session!.ReadPlcObjectCodeAsync(Pou, ct);
        Assert.True(read.Succeeded, read.Error);
        return (read.DeclarationHash!, read.ImplementationHash!);
    }

    private void Log(string what, object value) => _output.WriteLine($"{what}: {JsonSerializer.Serialize(value)}");

    [XaeScratchE2eFact]
    public async Task A_failed_body_write_restores_the_declaration_and_a_failed_restore_blocks_the_object()
    {
        var session = _session!;
        var ct = CancellationToken.None;
        try
        {
            await SetUpAsync(otherWithError: false, ct);
            var original = await HashesAsync(ct);
            var newDeclaration = Declaration.Replace("\tbOut : BOOL;", "\tbOut : BOOL;\r\n\tbExtra : BOOL;");
            PlcEditRequest Edit() => new()
            {
                Declaration = newDeclaration,
                Implementation = _ => "bOut := bA AND bExtra;\r\n",
                ExpectedDeclarationHash = original.Declaration,
                ExpectedImplementationHash = original.Implementation,
            };

            // 1. The body write fails after the declaration was written: the declaration is written back.
            session.FailEditStepForTests = step => step == "implementation";
            var failed = await Step(session.EditPlcObjectAsync(Pou, Edit(), "e2e", ct), "the edit");
            Log("failed body write", failed);
            Assert.False(failed.Succeeded);
            Assert.True(failed.Declaration!.Succeeded, failed.Declaration.Error);
            Assert.False(failed.Implementation!.Succeeded);
            Assert.True(failed.RolledBack);
            Assert.Equal("Restored", failed.Rollback!.Single(p => p.Aspect == "declaration").State);
            Assert.False(failed.ObjectBlocked);
            Assert.False(failed.Applied);
            Assert.NotNull(failed.BackupPath);
            Assert.Equal(original, await HashesAsync(ct));

            // 2. The body write fails and so does the restore of the declaration: the state per part, and the object is blocked.
            session.FailEditStepForTests = step => step is "implementation" or "restore-declaration";
            var stuck = await Step(session.EditPlcObjectAsync(Pou, Edit(), "e2e", ct), "the edit");
            Log("failed restore", stuck);
            Assert.False(stuck.Succeeded);
            Assert.True(stuck.RolledBack);
            Assert.Equal("NotRestored", stuck.Rollback!.Single(p => p.Aspect == "declaration").State);
            Assert.True(stuck.ObjectBlocked);
            Assert.True(stuck.Applied);
            Assert.NotEqual(original.Declaration, stuck.DeclarationHash);
            session.FailEditStepForTests = null;

            // Further writes, edits and deletes of the object are refused.
            var refused = await session.WritePlcObjectCodeAsync(Pou, true, "bOut := FALSE;\r\n", false, "e2e", ct);
            _output.WriteLine("write while blocked: " + refused.Error);
            Assert.False(refused.Applied);
            Assert.Contains("blocked", refused.Error);
            var refusedEdit = await session.EditPlcObjectAsync(Pou, new PlcEditRequest { Declaration = Declaration }, "e2e", ct);
            Assert.Contains("blocked", refusedEdit.Error);
            var refusedDelete = await session.DeletePlcObjectAsync(Pou, new PlcDeleteOptions(), "e2e", ct);
            Assert.False(refusedDelete.Applied);
            Assert.Contains("blocked", refusedDelete.Error);

            // restore_plc_object_backup brings the backup back and lifts the block.
            var restored = await session.RestorePlcObjectBackupAsync(stuck.BackupPath!, dryRun: false, "e2e", ct);
            Log("restore", restored);
            Assert.True(restored.Succeeded, restored.Error);
            Assert.Equal(original, await HashesAsync(ct));
            var allowed = await session.WritePlcObjectCodeAsync(Pou, true, _ => Body, new PlcCodeWriteOptions { ExpectedHash = original.Implementation }, "e2e", ct);
            Assert.True(allowed.Succeeded, allowed.Error);

            // A fresh read lifts a block too.
            session.FailEditStepForTests = step => step is "implementation" or "restore-declaration";
            var again = await Step(session.EditPlcObjectAsync(Pou, Edit(), "e2e", ct), "the edit");
            session.FailEditStepForTests = null;
            Assert.True(again.ObjectBlocked);
            Assert.Contains("blocked", (await session.WritePlcObjectCodeAsync(Pou, false, Declaration, false, "e2e", ct)).Error);
            var read = await session.ReadPlcObjectCodeAsync(Pou, ct);
            var afterRead = await session.WritePlcObjectCodeAsync(Pou, false, _ => Declaration, new PlcCodeWriteOptions { ExpectedHash = read.DeclarationHash }, "e2e", ct);
            Assert.True(afterRead.Succeeded, afterRead.Error);
            Assert.Equal(original, await HashesAsync(ct));
        }
        catch
        {
            await EndOwnedXaeAsync();
            throw;
        }
    }

    [XaeScratchE2eFact]
    public async Task A_check_or_build_reports_only_the_new_errors_of_the_object_and_rolls_back()
    {
        var session = _session!;
        var ct = CancellationToken.None;
        try
        {
            await SetUpAsync(otherWithError: true, ct);
            var original = await HashesAsync(ct);
            var newDeclaration = Declaration.Replace("\tbOut : BOOL;", "\tbOut : BOOL;\r\n\tbExtra : BOOL;");

            // 1. verify=check: the undeclared identifier in PRG_Edit is a new error of the object; the old error of PRG_Other is not new.
            var bad = await Step(session.EditPlcObjectAsync(Pou, new PlcEditRequest
            {
                Declaration = newDeclaration,
                Implementation = _ => "bOut := bExtra AND bUndeclared;\r\n",
                ExpectedDeclarationHash = original.Declaration,
                ExpectedImplementationHash = original.Implementation,
                Verify = PlcVerifyMode.Check,
            }, "e2e", ct), "the edit with a check");
            Log("check with an error", bad);
            Assert.True(bad.Declaration!.Succeeded && bad.Implementation!.Succeeded);
            Assert.True(bad.Verification!.Ran);
            Assert.False(bad.Verification.Passed);
            Assert.Contains(bad.Verification.NewErrors, e => e.Description.Contains("bUndeclared", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(bad.Verification.NewErrors, e => e.Description.Contains("bMissing", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(bad.Verification.OtherNewErrors, e => e.Description.Contains("bMissing", StringComparison.OrdinalIgnoreCase));
            Assert.False(bad.Verification.Saved);
            Assert.Null(bad.Verification.PossiblyPreExistingErrors);
            Assert.True(bad.RolledBack);
            Assert.All(bad.Rollback!, p => Assert.Equal("Restored", p.State));
            Assert.False(bad.ObjectBlocked);
            Assert.False(bad.Succeeded);
            Assert.Equal(original, await HashesAsync(ct));

            // 2. A good edit with a check: no new errors of the object, although the project still has PRG_Other's error.
            var good = await Step(session.EditPlcObjectAsync(Pou, new PlcEditRequest
            {
                Declaration = newDeclaration,
                Implementation = _ => "bOut := bA AND bExtra;\r\n",
                ExpectedDeclarationHash = original.Declaration,
                ExpectedImplementationHash = original.Implementation,
                Verify = PlcVerifyMode.Check,
            }, "e2e", ct), "the good edit");
            Log("good edit", good);
            Assert.True(good.Succeeded, good.Error);
            Assert.True(good.Verification!.Passed);
            Assert.Empty(good.Verification.NewErrors);
            Assert.False(good.RolledBack);
            var edited = await HashesAsync(ct);
            Assert.NotEqual(original, edited);

            // 3. verify=build with an error: the build saved first, the edit is rolled back, and Persistence says so.
            var built = await Step(session.EditPlcObjectAsync(Pou, new PlcEditRequest
            {
                Implementation = _ => "bOut := bA AND bAlsoUndeclared;\r\n",
                ExpectedImplementationHash = edited.Implementation,
                Verify = PlcVerifyMode.Build,
                Save = true,
            }, "e2e", ct), "the edit with a build");
            Log("build with an error", built);
            Assert.True(built.Verification!.Ran);
            Assert.True(built.Verification.Saved);
            Assert.Equal("a check before the write", built.Verification.Baseline);
            Assert.Contains(built.Verification.NewErrors, e => e.Description.Contains("bAlsoUndeclared", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(built.Verification.NewErrors, e => e.Description.Contains("bMissing", StringComparison.OrdinalIgnoreCase));
            Assert.True(built.RolledBack);
            Assert.All(built.Rollback!, p => Assert.Equal("Restored", p.State));
            Assert.Contains("persisted before the rollback", built.Persistence);
            Assert.NotNull(built.Save);
            Assert.Equal(edited, await HashesAsync(ct));
            var file = Directory.GetFiles(_scratch, "PRG_Edit.TcPOU", SearchOption.AllDirectories).Single();
            Assert.DoesNotContain("bAlsoUndeclared", File.ReadAllText(file));
        }
        catch
        {
            await EndOwnedXaeAsync();
            throw;
        }
    }

    [XaeScratchE2eFact]
    public async Task A_build_does_not_call_an_old_error_of_a_same_named_object_in_another_plc_project_new()
    {
        var session = _session!;
        var ct = CancellationToken.None;
        try
        {
            await SetUpAsync(otherWithError: false, ct);
            // A second PLC project whose MAIN has an error from before. The check before the write covers Plc1 only.
            const string root2 = "TIPC^Plc2^Plc2 Project";
            await Step(E2eScratch.AddPlcProjectAsync(() => session.AddPlcProjectAsync("Plc2", "Standard PLC Template", ct), ct), "adding the second PLC project");
            Assert.True((await session.WritePlcObjectCodeAsync(root2 + "^POUs^MAIN", true, "bOldError := TRUE;\r\n", false, "e2e", ct)).Verified);
            Assert.True((await session.SaveAllAsync("e2e", ct)).Succeeded);

            const string main = Root + "^POUs^MAIN";
            var read = await session.ReadPlcObjectCodeAsync(main, ct);
            Assert.True(read.Succeeded, read.Error);
            var result = await Step(session.EditPlcObjectAsync(main, new PlcEditRequest
            {
                Implementation = _ => "PRG_Edit();\r\nPRG_Other();\r\n// edited\r\n",
                ExpectedImplementationHash = read.ImplementationHash,
                Verify = PlcVerifyMode.Build,
            }, "e2e", ct), "the edit of Plc1's MAIN with a build");
            Log("build with an old error in Plc2", result);
            Assert.True(result.Verification!.Ran);
            Assert.Equal(false, result.Verification.CompilerVerdict);
            Assert.True(result.Verification.Passed);
            Assert.Empty(result.Verification.NewErrors);
            Assert.Contains(result.Verification.OtherNewErrors, e => e.Description.Contains("bOldError", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("other PLC projects", result.Verification.Note);
            Assert.False(result.RolledBack);
            Assert.Contains("// edited", (await session.ReadPlcObjectCodeAsync(main, ct)).Implementation);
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

    /// <summary>A hidden XAE can stall; fail the test (and end the XAE this session launched) instead of hanging.</summary>
    private async Task<T> Step<T>(Task<T> task, string what)
    {
        try { return await task.WaitAsync(TimeSpan.FromMinutes(6)); }
        catch (TimeoutException)
        {
            string ended;
            try { ended = await _session!.TerminateOwnedXaeAsync(CancellationToken.None); }
            catch (Exception ex) { ended = ex.Message; }
            throw new TimeoutException($"XAE did not finish {what} within 6 minutes. {ended}");
        }
    }
}
