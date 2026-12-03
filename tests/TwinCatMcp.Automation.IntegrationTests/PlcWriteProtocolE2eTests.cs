using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Automation.Models;
using TwinCatMcp.Source;
using Xunit;
using Xunit.Abstractions;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// The IDE write protocol in a real XAE (TWINCAT_E2E=1): a stale hash is refused, a backup of an FBD function block
/// with an action, a method and a property restores the object to the same fingerprint, and a deleted object comes
/// back from its backup. Runs in an XAE the session launches, on a scratch solution under
/// %LOCALAPPDATA%\TwinCatMcp\plc-scratch (no activation, no download, no login).
/// </summary>
public sealed class PlcWriteProtocolE2eTests : IAsyncLifetime
{
    private const string Root = "TIPC^Plc1^Plc1 Project";
    private const string Declaration = "FUNCTION_BLOCK FB_Unit\r\nVAR_INPUT\r\n\tbA : BOOL;\r\n\tbB : BOOL;\r\nEND_VAR\r\nVAR_OUTPUT\r\n\tbOut1 : BOOL;\r\n\tbOut2 : BOOL;\r\nEND_VAR\r\nVAR\r\n\tnValue : INT;\r\nEND_VAR\r\n";

    private readonly StaThreadDispatcher _dispatcher = new();
    private readonly ITestOutputHelper _output;
    private readonly string _scratch = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinCatMcp", "plc-scratch", $"h2-core-{Guid.NewGuid():N}"[..20]);
    private XaeShellSession? _session;

    public PlcWriteProtocolE2eTests(ITestOutputHelper output) => _output = output;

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

    private static string Body(string op, string target)
    {
        var b = new NwlBuilder();
        return NwlBuilder.Body("Fbd", [b.Network(b.Assign([(target, 0)], b.Operator(op, op == "AND" ? "And" : "Or", [b.Operand("bA"), b.Operand("bB")], [0, 0])), title: "logic")]);
    }

    /// <summary>Creates the scratch solution and an FBD function block with an FBD action, an ST method and an INT property.</summary>
    private async Task<IReadOnlyList<string>> CreateUnitAsync(string name, CancellationToken ct)
    {
        var session = _session!;
        Directory.CreateDirectory(_scratch);
        Assert.True((await Step(session.CreateXaeSolutionAsync(Path.Combine(_scratch, "Scratch.sln"), ct), "creating the solution")).Open);
        _output.WriteLine($"XAE launched by this test: pid {session.OwnedXaeProcessId}");
        await Step(session.AddTwinCatProjectAsync("Scratch", TwinCatProjectTemplate(), ct), "adding the TwinCAT project");
        await Step(session.AddPlcProjectAsync("Plc1", "Standard PLC Template", ct), "adding the PLC project");

        var block = $"{Root}^{name}";
        var pou = await session.CreatePlcObjectAsync(Root, name, "FunctionBlock", new PlcObjectCreateOptions(Language: "FBD"), "e2e", ct);
        Assert.True(pou.Succeeded, pou.Error);
        Assert.True((await session.WritePlcObjectCodeAsync(block, false, Declaration.Replace("FB_Unit", name), false, "e2e", ct)).Verified);
        Assert.True((await session.WritePlcObjectCodeAsync(block, true, Body("AND", "bOut1"), false, "e2e", ct)).Verified);

        var action = await session.CreatePlcObjectAsync(block, "ActFbd", "Action", new PlcObjectCreateOptions(Language: "FBD"), "e2e", ct);
        Assert.True(action.Succeeded, action.Error);
        Assert.True((await session.WritePlcObjectCodeAsync(block + "^ActFbd", true, Body("OR", "bOut2"), false, "e2e", ct)).Verified);

        var method = await session.CreatePlcObjectAsync(block, "DoIt", "Method", new PlcObjectCreateOptions(ReturnType: "BOOL", Language: "ST"), "e2e", ct);
        Assert.True(method.Succeeded, method.Error);
        Assert.True((await session.WritePlcObjectCodeAsync(block + "^DoIt", true, "DoIt := bA XOR bB;\r\n", false, "e2e", ct)).Verified);

        var property = await session.CreatePlcObjectAsync(block, "Value", "Property", new PlcObjectCreateOptions(ReturnType: "INT", Language: "ST"), "e2e", ct);
        Assert.True(property.Succeeded, property.Error);
        Assert.True((await session.WritePlcObjectCodeAsync(block + "^Value^Get", true, "Value := nValue;\r\n", false, "e2e", ct)).Verified);
        Assert.True((await session.WritePlcObjectCodeAsync(block + "^Value^Set", true, "nValue := Value;\r\n", false, "e2e", ct)).Verified);

        return [block, block + "^ActFbd", block + "^DoIt", block + "^Value", block + "^Value^Get", block + "^Value^Set"];
    }

    /// <summary>The hashes of every part, as reads return them.</summary>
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

    [XaeScratchE2eFact]
    public async Task A_stale_hash_is_refused_and_a_backup_restores_the_function_block()
    {
        var session = _session!;
        var ct = CancellationToken.None;
        try
        {
            var parts = await CreateUnitAsync("FB_Unit", ct);
            var block = parts[0];
            var original = await FingerprintAsync(parts, ct);
            _output.WriteLine("fingerprint:\n" + original);
            var read = await session.ReadPlcObjectCodeAsync(block, ct);
            Assert.NotNull(read.ImplementationHash);
            Assert.Equal(GraphicalBodyInfo.Of(read.Implementation!)?.BodyHash, read.ImplementationHash);

            // 1. A stale hash: a conflict with the current hash, and nothing written.
            var stale = await session.WritePlcObjectCodeAsync(block, true, _ => Body("OR", "bOut1"),
                new PlcCodeWriteOptions { ExpectedHash = PlcWriteProtocol.Hash(Body("XOR", "bOut1")) }, "e2e", ct);
            _output.WriteLine($"stale: conflict={stale.Conflict} error={stale.Error}");
            Assert.True(stale.Conflict);
            Assert.False(stale.Applied);
            Assert.Equal(read.ImplementationHash, stale.CurrentHash);
            Assert.Null(stale.BackupPath);
            Assert.Equal(original, await FingerprintAsync(parts, ct));

            // 2. A dry run: the diff of the view, the hashes, no backup and no change.
            var dry = await session.WritePlcObjectCodeAsync(block, true, _ => Body("OR", "bOut1"),
                new PlcCodeWriteOptions(DryRun: true) { ExpectedHash = read.ImplementationHash }, "e2e", ct);
            _output.WriteLine("dry run diff:\n" + dry.Diff);
            Assert.True(dry.Changed);
            Assert.Equal(read.ImplementationHash, dry.Sha256Before);
            Assert.Equal(PlcWriteProtocol.Hash(Body("OR", "bOut1")), dry.Sha256After);
            Assert.Contains("OR", dry.Diff);
            Assert.DoesNotContain("<NWL", dry.Diff);
            Assert.Null(dry.BackupPath);
            Assert.Equal(original, await FingerprintAsync(parts, ct));

            // 3. The write with the right hash: verified, with a backup of the object and its children.
            var written = await session.WritePlcObjectCodeAsync(block, true, _ => Body("OR", "bOut1"),
                new PlcCodeWriteOptions { ExpectedHash = read.ImplementationHash }, "e2e", ct);
            _output.WriteLine($"write: verified={written.Verified} backup={written.BackupPath} warnings={string.Join(" | ", written.Warnings ?? [])}");
            Assert.True(written.Succeeded && written.Verified, written.Error);
            Assert.Equal(read.ImplementationHash, written.Sha256Before);
            Assert.Equal(PlcWriteProtocol.Hash(Body("OR", "bOut1")), written.Sha256After);
            Assert.NotNull(written.BackupPath);
            var manifest = PlcBackupStore.ReadManifest(written.BackupPath);
            _output.WriteLine(JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            Assert.Equal("verified", manifest.Outcome);
            Assert.Equal(parts.Skip(1).Order(StringComparer.OrdinalIgnoreCase), manifest.Children.Order(StringComparer.OrdinalIgnoreCase));
            Assert.All(manifest.Parts, p => Assert.Equal(original.Split('\n').Single(l => l.StartsWith(p.TreePath + "|", StringComparison.OrdinalIgnoreCase)),
                $"{p.TreePath}|{p.DeclarationHash}|{p.ImplementationHash}"));

            // More changes after the backup: the action body and the method body.
            Assert.True((await session.WritePlcObjectCodeAsync(block + "^ActFbd", true, Body("AND", "bOut2"), false, "e2e", ct)).Verified);
            Assert.True((await session.WritePlcObjectCodeAsync(block + "^DoIt", true, "DoIt := bA AND bB;\r\n", false, "e2e", ct)).Verified);
            Assert.NotEqual(original, await FingerprintAsync(parts, ct));

            // 4. The restore: a dry run lists the parts to write, then the restore gives back the same fingerprint.
            var plan = await session.RestorePlcObjectBackupAsync(written.BackupPath, dryRun: true, "e2e", ct);
            _output.WriteLine("restore plan: " + JsonSerializer.Serialize(plan));
            Assert.Equal("bodies", plan.Route);
            Assert.Equal(3, plan.Parts.Count(p => p.State == "Write"));
            Assert.All(plan.Parts, p => Assert.Contains(p.State, new[] { "Write", "Unchanged" }));

            var restored = await session.RestorePlcObjectBackupAsync(written.BackupPath, dryRun: false, "e2e", ct);
            _output.WriteLine("restore: " + JsonSerializer.Serialize(restored));
            Assert.True(restored.Succeeded, restored.Error);
            Assert.All(restored.Parts, p => Assert.Equal("Restored", p.State));
            Assert.NotNull(restored.PreRestoreBackupPath);
            Assert.Equal(original, await FingerprintAsync(parts, ct));
        }
        catch
        {
            await EndOwnedXaeAsync();
            throw;
        }
    }

    [XaeScratchE2eFact]
    public async Task A_deleted_function_block_comes_back_from_its_backup()
    {
        var session = _session!;
        var ct = CancellationToken.None;
        try
        {
            var parts = await CreateUnitAsync("FB_Gone", ct);
            var block = parts[0];
            Assert.True((await session.SaveAllAsync("e2e", ct)).Succeeded);
            var original = await FingerprintAsync(parts, ct);
            var read = await session.ReadPlcObjectCodeAsync(block, ct);
            var file = Directory.GetFiles(_scratch, "FB_Gone.TcPOU", SearchOption.AllDirectories).Single();
            var guid = PlcObjectFile.Find(file, ["FB_Gone"])?.Id;
            _output.WriteLine($"file {file}, guid {guid}");

            // A delete with a stale hash is a conflict.
            var stale = await session.DeletePlcObjectAsync(block, new PlcDeleteOptions(ExpectedImplementationHash: new string('0', 64)), "e2e", ct);
            Assert.True(stale.Conflict);
            Assert.False(stale.Applied);
            Assert.True((await session.ReadPlcObjectCodeAsync(block, ct)).Succeeded);

            var deleted = await session.DeletePlcObjectAsync(block,
                new PlcDeleteOptions(ExpectedDeclarationHash: read.DeclarationHash, ExpectedImplementationHash: read.ImplementationHash), "e2e", ct);
            _output.WriteLine("delete: " + JsonSerializer.Serialize(deleted));
            Assert.True(deleted.Succeeded, deleted.Error);
            Assert.True(deleted.Restorable);
            Assert.NotNull(deleted.BackupPath);
            Assert.False((await session.ReadPlcObjectCodeAsync(block, ct)).Succeeded);
            var manifest = PlcBackupStore.ReadManifest(deleted.BackupPath);
            Assert.Equal("delete", manifest.Operation);
            Assert.True(manifest.FileOwner);
            Assert.NotNull(manifest.NativeFile);
            Assert.Equal(guid, manifest.Guid);
            _output.WriteLine($"PLCopen export: {manifest.PlcOpenExport?.File ?? "(none)"}; notes: {string.Join(" | ", manifest.Notes ?? [])}");

            var plan = await session.RestorePlcObjectBackupAsync(deleted.BackupPath, dryRun: true, "e2e", ct);
            _output.WriteLine("restore plan: " + JsonSerializer.Serialize(plan));
            Assert.Equal("native-import", plan.Route);

            var restored = await session.RestorePlcObjectBackupAsync(deleted.BackupPath, dryRun: false, "e2e", ct);
            _output.WriteLine("restore: " + JsonSerializer.Serialize(restored));
            var now = await session.ReadPlcObjectCodeAsync(block, ct);
            var tree = await session.GetProjectTreeAsync(Root, 2, ct);
            _output.WriteLine("tree after the restore: " + JsonSerializer.Serialize(tree));
            var files = Directory.GetFiles(_scratch, "FB_Gone.TcPOU", SearchOption.AllDirectories);
            _output.WriteLine("FB_Gone.TcPOU files: " + string.Join(" | ", files));
            Assert.True(restored.Succeeded, restored.Error);
            Assert.True(now.Succeeded, now.Error);
            Assert.True(restored.GuidRestored);
            Assert.Equal(original, await FingerprintAsync(parts, ct));
        }
        catch
        {
            await EndOwnedXaeAsync();
            throw;
        }
    }

    [XaeScratchE2eFact]
    public async Task A_deleted_folder_or_member_is_reported_as_not_restorable_and_keeps_the_native_files()
    {
        var session = _session!;
        var ct = CancellationToken.None;
        try
        {
            var parts = await CreateUnitAsync("FB_Kept", ct);
            var folder = await session.CreatePlcObjectAsync(Root, "OldParts", "Folder", new PlcObjectCreateOptions(), "e2e", ct);
            Assert.True(folder.Succeeded, folder.Error);
            var inner = await session.CreatePlcObjectAsync(folder.TreePath!, "FB_Inner", "FunctionBlock", new PlcObjectCreateOptions(Language: "ST"), "e2e", ct);
            Assert.True(inner.Succeeded, inner.Error);
            Assert.True((await session.WritePlcObjectCodeAsync(inner.TreePath!, true, "bOut := TRUE;\r\n", false, "e2e", ct)).Succeeded);
            Assert.True((await session.SaveAllAsync("e2e", ct)).Succeeded);

            // A member: the backup holds its texts, but the restore has no proven route.
            var member = await session.DeletePlcObjectAsync(parts[0] + "^DoIt", new PlcDeleteOptions(DryRun: true), "e2e", ct);
            _output.WriteLine("member dry run: " + JsonSerializer.Serialize(member));
            Assert.True(member.Succeeded, member.Error);
            Assert.False(member.Restorable);
            Assert.Contains("cannot bring it back", member.Detail);

            var dry = await session.DeletePlcObjectAsync(folder.TreePath!, new PlcDeleteOptions(DryRun: true), "e2e", ct);
            _output.WriteLine("folder dry run: " + JsonSerializer.Serialize(dry));
            Assert.False(dry.Restorable);
            Assert.Contains("cannot bring it back", dry.Detail);

            var deleted = await session.DeletePlcObjectAsync(folder.TreePath!, new PlcDeleteOptions(), "e2e", ct);
            _output.WriteLine("folder delete: " + JsonSerializer.Serialize(deleted));
            Assert.True(deleted.Succeeded, deleted.Error);
            Assert.False(deleted.Restorable);
            Assert.DoesNotContain("brings it back", deleted.Detail);
            var manifest = PlcBackupStore.ReadManifest(deleted.BackupPath!);
            Assert.Equal("Folder", manifest.Kind);
            var child = Assert.Single(manifest.ChildNativeFiles!);
            Assert.EndsWith("FB_Inner.TcPOU", child.File);
            Assert.True(File.Exists(Path.Combine(deleted.BackupPath!, child.File)));

            var plan = await session.RestorePlcObjectBackupAsync(deleted.BackupPath!, dryRun: true, "e2e", ct);
            _output.WriteLine("restore plan: " + JsonSerializer.Serialize(plan));
            Assert.Equal("refused", plan.Route);
            Assert.Contains("folder", plan.Error);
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
