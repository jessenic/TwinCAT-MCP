using System.Text.Json;
using TwinCatMcp.Source;
using Xunit;

namespace TwinCatMcp.Automation.IntegrationTests;

/// <summary>
/// Unit tests of the IDE write protocol (hardening plan, section 2): preconditions, the dry-run preview, backups,
/// pruning, restore planning and the write lock. No IDE is needed.
/// </summary>
public sealed class PlcWriteProtocolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "twincat-mcp-plc-backup-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static string AndNetwork(NwlBuilder b, string a, string c, string target, string id, string title = "")
        => b.Network(b.Assign([(target, 0)], b.Operator("AND", "And", [b.Operand(a), b.Operand(c)], [0, 0])), title: title, id: id);

    private static string TwoNetworks(string secondInput = "bC", string secondType = "BOOL")
    {
        var b = new NwlBuilder();
        return NwlBuilder.Body("Fbd", [
            AndNetwork(b, "bA", "bB", "bOut1", "4L", "first"),
            b.Network(b.Assign([("bOut2", 0)], b.Operand(secondInput, type: secondType)), title: "second", id: "5L"),
        ]);
    }

    // ---- preconditions ----

    [Fact]
    public void A_matching_or_missing_expected_hash_passes()
    {
        const string text = "x := 1;\r\ny := 2;\r\n";
        Assert.Null(PlcWriteProtocol.CheckExpected(text, null, "implementation"));
        Assert.Null(PlcWriteProtocol.CheckExpected(text, PlcWriteProtocol.Hash(text).ToUpperInvariant(), "implementation"));
        // The text hash ignores line-end style and trailing line breaks.
        Assert.Equal(PlcWriteProtocol.Hash(text), PlcWriteProtocol.Hash("x := 1;\ny := 2;"));
    }

    [Fact]
    public void A_stale_expected_hash_is_a_conflict_with_the_current_hash_and_view()
    {
        var stale = PlcWriteProtocol.Hash("x := 1;");
        var conflict = PlcWriteProtocol.CheckExpected("x := 2;", stale, "implementation");
        Assert.NotNull(conflict);
        Assert.Equal(PlcWriteProtocol.Hash("x := 2;"), conflict.CurrentHash);
        Assert.Equal("x := 2;", conflict.CurrentView);
        Assert.Contains("Nothing was written", conflict.Message);
    }

    [Fact]
    public void A_graphical_conflict_shows_the_rendered_view_not_the_xml()
    {
        var body = TwoNetworks();
        var conflict = PlcWriteProtocol.CheckExpected(body, new string('0', 64), "implementation");
        Assert.NotNull(conflict);
        Assert.Equal(GraphicalBodyInfo.Of(body)!.BodyHash, conflict.CurrentHash);
        Assert.DoesNotContain("<NWL>", conflict.CurrentView);
        Assert.Contains("bOut1", conflict.CurrentView);
    }

    [Fact]
    public void A_network_is_found_by_id_and_its_hash_is_checked()
    {
        var body = TwoNetworks();
        var hash = NwlNetworks.NetworkHash(body, 2);

        var (index, conflict) = PlcWriteProtocol.CheckNetwork(body, "5L", hash);
        Assert.Equal(2, index);
        Assert.Null(conflict);

        (index, conflict) = PlcWriteProtocol.CheckNetwork(body, "5", null);
        Assert.Equal(2, index);
        Assert.Null(conflict);

        (index, conflict) = PlcWriteProtocol.CheckNetwork(body, "5L", "ffffffffffffffff");
        Assert.Equal(2, index);
        Assert.NotNull(conflict);
        Assert.Equal(hash, conflict.CurrentHash);
        Assert.Contains("bOut2", conflict.CurrentView);
    }

    [Fact]
    public void A_missing_or_duplicated_network_id_is_a_conflict()
    {
        var body = TwoNetworks();
        var (index, conflict) = PlcWriteProtocol.CheckNetwork(body, "99L", null);
        Assert.Null(index);
        Assert.NotNull(conflict);
        Assert.Contains("99L", conflict.Message);

        var b = new NwlBuilder();
        var twice = NwlBuilder.Body("Fbd", [AndNetwork(b, "bA", "bB", "bOut1", "7L"), AndNetwork(b, "bA", "bB", "bOut2", "7L")]);
        (index, conflict) = PlcWriteProtocol.CheckNetwork(twice, "7L", null);
        Assert.Null(index);
        Assert.NotNull(conflict);
    }

    [Fact]
    public void Network_ids_are_compared_without_the_trailing_L()
    {
        Assert.Equal("4", NwlNetworks.NormalizeId(" 4L "));
        Assert.Equal("4", NwlNetworks.NormalizeId("4"));
        Assert.Null(NwlNetworks.NormalizeId(null));
    }

    [Fact]
    public void Body_and_text_hashes_merge_into_one_expected_hash()
    {
        Assert.Null(AutomationTools.OneExpectedHash(null, " "));
        Assert.Equal("ab", AutomationTools.OneExpectedHash("ab", null));
        Assert.Equal("ab", AutomationTools.OneExpectedHash(null, "ab"));
        Assert.Equal("ab", AutomationTools.OneExpectedHash("ab", "AB"));
        Assert.Throws<ArgumentException>(() => AutomationTools.OneExpectedHash("ab", "cd"));
    }

    // ---- dry-run preview ----

    [Fact]
    public void A_changed_network_gets_its_own_diff_and_counts()
    {
        var before = TwoNetworks();
        var after = TwoNetworks(secondInput: "bD");

        var preview = PlcWriteProtocol.Preview(before, after, "MAIN");
        Assert.True(preview.Changed);
        Assert.Equal(PlcWriteProtocol.Hash(before), preview.Sha256Before);
        Assert.Equal(PlcWriteProtocol.Hash(after), preview.Sha256After);
        Assert.Equal(new PlcChangeCounts("networks", 0, 0, 1), preview.Counts);
        Assert.NotNull(preview.Diff);
        Assert.Contains("MAIN/network 5", preview.Diff);
        Assert.DoesNotContain("MAIN/network 4", preview.Diff);
        Assert.Contains("bD", preview.Diff);
        Assert.DoesNotContain("<NWL>", preview.Diff);
        Assert.False(preview.XmlChangedOutsideView);
        Assert.Null(preview.ChangedOutsideView);
    }

    [Fact]
    public void Added_and_removed_networks_are_counted()
    {
        var b = new NwlBuilder();
        var before = NwlBuilder.Body("Fbd", [AndNetwork(b, "bA", "bB", "bOut1", "4L"), AndNetwork(b, "bA", "bB", "bOut2", "5L")]);
        var c = new NwlBuilder();
        var after = NwlBuilder.Body("Fbd", [AndNetwork(c, "bA", "bB", "bOut1", "4L"), AndNetwork(c, "bE", "bF", "bOut3", "6L"), AndNetwork(c, "bG", "bH", "bOut4", "7L")]);

        var preview = PlcWriteProtocol.Preview(before, after, "MAIN");
        Assert.Equal(new PlcChangeCounts("networks", 2, 1, 0), preview.Counts);
        Assert.Contains("(added)", preview.Diff);
        Assert.Contains("(removed)", preview.Diff);
    }

    [Fact]
    public void The_same_body_is_not_a_change()
    {
        var body = TwoNetworks();
        var preview = PlcWriteProtocol.Preview(body, TwoNetworks(), "MAIN");
        Assert.False(preview.Changed);
        Assert.Null(preview.Diff);
        Assert.Equal(new PlcChangeCounts("networks", 0, 0, 0), preview.Counts);
    }

    [Fact]
    public void An_xml_change_the_view_does_not_show_is_flagged()
    {
        // The operand's type is stored but not drawn: the code changes, the view does not.
        var before = TwoNetworks();
        var after = TwoNetworks(secondType: "WORD");
        Assert.NotEqual(PlcWriteProtocol.Hash(before), PlcWriteProtocol.Hash(after));

        var preview = PlcWriteProtocol.Preview(before, after, "MAIN");
        Assert.True(preview.Changed);
        Assert.True(preview.XmlChangedOutsideView);
        Assert.NotNull(preview.ChangedOutsideView);
        Assert.Contains(preview.ChangedOutsideView, n => n.Contains("Id 5"));
        Assert.Equal(1, preview.Counts.Changed);
    }

    [Fact]
    public void Text_gets_a_line_diff()
    {
        var preview = PlcWriteProtocol.Preview("a := 1;\r\nb := 2;\r\n", "a := 1;\r\nb := 3;\r\nc := 4;\r\n", "MAIN");
        Assert.True(preview.Changed);
        Assert.Equal("lines", preview.Counts.Unit);
        Assert.Equal(2, preview.Counts.Added);
        Assert.Equal(1, preview.Counts.Removed);
        Assert.Contains("+b := 3;", preview.Diff);
        Assert.Contains("-b := 2;", preview.Diff);
        Assert.False(preview.XmlChangedOutsideView);
    }

    [Fact]
    public void Audit_details_are_one_json_object()
    {
        var json = PlcWriteProtocol.AuditDetails(false, "aa", "bb", @"C:\backup\x", "verified", "write");
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("write", doc.RootElement.GetProperty("Operation").GetString());
        Assert.False(doc.RootElement.GetProperty("DryRun").GetBoolean());
        Assert.Equal("aa", doc.RootElement.GetProperty("Sha256Before").GetString());
        Assert.Equal("bb", doc.RootElement.GetProperty("Sha256After").GetString());
        Assert.Equal(@"C:\backup\x", doc.RootElement.GetProperty("BackupPath").GetString());
        Assert.Equal("verified", doc.RootElement.GetProperty("Verification").GetString());
    }

    // ---- backups ----

    private static PlcBackupRequest Request(string operation = "write", string? nativeFile = null, bool fileOwner = true)
    {
        var b = new NwlBuilder();
        var body = NwlBuilder.Body("Fbd", [AndNetwork(b, "bA", "bB", "bOut1", "4L")]);
        return new PlcBackupRequest(operation, "TIPC^Plc1^Plc1 Project^POUs^FB_Unit", "TIPC^Plc1^Plc1 Project^POUs", "Plc1", "POU", "FBD", "{guid-1}",
            HadUnsavedChanges: true, UnsavedDocuments: ["FB_Unit.TcPOU"],
            Parts: [
                new PlcBackupPartText("TIPC^Plc1^Plc1 Project^POUs^FB_Unit", "POU", "{guid-1}", "FUNCTION_BLOCK FB_Unit\r\nVAR\r\nEND_VAR\r\n", body),
                new PlcBackupPartText("TIPC^Plc1^Plc1 Project^POUs^FB_Unit^ActStart", "Action", "{guid-2}", null, "bOut1 := TRUE;"),
                new PlcBackupPartText("TIPC^Plc1^Plc1 Project^POUs^FB_Unit^Value^Get", "PropertyGet", "{guid-3}", "VAR\r\nEND_VAR\r\n", "Value := 1;"),
            ],
            Aspect: "implementation", Sha256Before: PlcWriteProtocol.Hash(body), NativeFile: nativeFile, FileOwner: fileOwner);
    }

    [Fact]
    public void A_backup_holds_every_part_and_a_manifest()
    {
        var native = Path.Combine(_root, "source", "FB_Unit.TcPOU");
        Directory.CreateDirectory(Path.GetDirectoryName(native)!);
        File.WriteAllText(native, "<TcPlcObject />");

        var store = new PlcBackupStore(Path.Combine(_root, "backups"));
        var request = Request(nativeFile: native);
        var folder = store.Create(request, new DateTime(2026, 5, 1, 10, 0, 0));

        Assert.StartsWith(store.Root, folder);
        Assert.Contains("Plc1", Path.GetFileName(folder));
        Assert.Contains("FB_Unit", Path.GetFileName(folder));

        var manifest = PlcBackupStore.ReadManifest(folder);
        Assert.Equal(PlcBackupStore.FormatName, manifest.Format);
        Assert.Equal("write", manifest.Operation);
        Assert.Equal("{guid-1}", manifest.Guid);
        Assert.True(manifest.HadUnsavedChanges);
        Assert.Equal(["TIPC^Plc1^Plc1 Project^POUs^FB_Unit^ActStart", "TIPC^Plc1^Plc1 Project^POUs^FB_Unit^Value^Get"], manifest.Children);
        Assert.Equal(3, manifest.Parts.Count);
        Assert.Equal("", manifest.Parts[0].RelativePath);
        Assert.Equal("FBD", manifest.Parts[0].Language);
        Assert.EndsWith(".implementation.xml", manifest.Parts[0].ImplementationFile);
        Assert.Equal("ST", manifest.Parts[1].Language);
        Assert.Null(manifest.Parts[1].DeclarationFile);
        Assert.Equal("Value^Get", manifest.Parts[2].RelativePath);
        Assert.Equal(PlcWriteProtocol.Hash("Value := 1;"), manifest.Parts[2].ImplementationHash);
        Assert.NotNull(manifest.NativeFile);
        Assert.Equal(PlcBackupStore.FileHash(native), manifest.NativeFile.Sha256);
        Assert.True(File.Exists(Path.Combine(folder, manifest.NativeFile.File)));
        Assert.Null(manifest.Outcome);

        store.Complete(folder, "after", "verified");
        manifest = PlcBackupStore.ReadManifest(folder);
        Assert.Equal("verified", manifest.Outcome);
        Assert.Equal("after", manifest.Sha256After);

        var backup = store.Load(Path.GetFileName(folder));
        Assert.Equal(request.Parts[0].Implementation, backup.TextOf(backup.Manifest.Parts[0]).Implementation);
        Assert.Equal(request.Parts[0].Declaration, backup.TextOf(backup.Manifest.Parts[0]).Declaration);
    }

    [Fact]
    public void A_backup_part_changed_afterwards_is_not_loaded()
    {
        var store = new PlcBackupStore(_root);
        var folder = store.Create(Request());
        var manifest = PlcBackupStore.ReadManifest(folder);
        File.WriteAllText(Path.Combine(folder, manifest.Parts[1].ImplementationFile!), "bOut1 := FALSE;");
        Assert.Throws<InvalidDataException>(() => store.Load(folder));
    }

    [Fact]
    public void Only_backup_folders_under_the_root_resolve()
    {
        var store = new PlcBackupStore(Path.Combine(_root, "backups"));
        var folder = store.Create(Request());
        Assert.Equal(folder, store.Resolve(folder));
        Assert.Equal(folder, store.Resolve(Path.GetFileName(folder)));
        Assert.Throws<ArgumentException>(() => store.Resolve(_root));
        Assert.Throws<ArgumentException>(() => store.Resolve(Path.Combine(folder, "parts")));
        Assert.Throws<ArgumentException>(() => store.Resolve(@"..\elsewhere"));
        Assert.Throws<ArgumentException>(() => store.Resolve(""));
        Directory.CreateDirectory(Path.Combine(store.Root, "no-manifest"));
        Assert.Throws<ArgumentException>(() => store.Resolve("no-manifest"));
    }

    [Fact]
    public void Pruning_removes_old_backups_and_keeps_a_bounded_count()
    {
        var store = new PlcBackupStore(_root, maxAgeDays: 10, maxCount: 3);
        var now = new DateTime(2026, 6, 1, 12, 0, 0);
        var old = store.Create(Request(), now.AddDays(-11));
        var recent = Enumerable.Range(0, 4).Select(i => store.Create(Request(), now.AddHours(-i))).ToList();
        var foreign = Path.Combine(_root, "not-a-backup");
        Directory.CreateDirectory(foreign);

        var removed = store.Prune(now, keep: recent[3]);

        Assert.Contains(old, removed);
        Assert.False(Directory.Exists(old));
        // The newest three stay; the fourth is beyond the count but was asked to be kept.
        Assert.All(recent, r => Assert.True(Directory.Exists(r)));
        Assert.True(Directory.Exists(foreign));

        removed = store.Prune(now);
        Assert.Equal([recent[3]], removed);
        Assert.True(Directory.Exists(foreign));
    }

    [Fact]
    public void Notes_and_the_plcopen_export_are_added_to_the_manifest()
    {
        var store = new PlcBackupStore(_root);
        var folder = store.Create(Request("delete"));
        File.WriteAllText(Path.Combine(folder, "export.xml"), "<project />");
        store.AddPlcOpenExport(folder, "export.xml");
        store.AddNotes(folder, ["one", "two"]);
        var manifest = PlcBackupStore.ReadManifest(folder);
        Assert.Equal("export.xml", manifest.PlcOpenExport!.File);
        Assert.Equal(["one", "two"], manifest.Notes);
    }

    // ---- restore planning ----

    private PlcBackupManifest Manifest(bool fileOwner = true, bool native = true)
    {
        string? nativeFile = null;
        if (native)
        {
            nativeFile = Path.Combine(_root, "src", "FB_Unit.TcPOU");
            Directory.CreateDirectory(Path.GetDirectoryName(nativeFile)!);
            File.WriteAllText(nativeFile, "<TcPlcObject />");
        }
        var store = new PlcBackupStore(Path.Combine(_root, "plans"));
        return PlcBackupStore.ReadManifest(store.Create(Request(nativeFile: nativeFile, fileOwner: fileOwner)));
    }

    private static List<PlcPartState> Current(PlcBackupManifest manifest, Func<PlcBackupPart, PlcPartState>? change = null)
        => manifest.Parts.Select(p => change?.Invoke(p) ?? new PlcPartState(p.TreePath, true, p.DeclarationHash, p.ImplementationHash, p.Language)).ToList();

    [Fact]
    public void An_unchanged_object_needs_no_write()
    {
        var manifest = Manifest();
        var plan = PlcRestorePlanner.Plan(manifest, Current(manifest), nativeImportProven: true);
        Assert.Equal("bodies", plan.Route);
        Assert.All(plan.Steps, s => Assert.Equal("Unchanged", s.Action));
        Assert.Equal(5, plan.Steps.Count);
    }

    [Fact]
    public void A_changed_part_is_written_and_a_missing_child_is_reported()
    {
        var manifest = Manifest();
        var current = Current(manifest, p => p.RelativePath switch
        {
            "" => new PlcPartState(p.TreePath, true, p.DeclarationHash, "different", "FBD"),
            "ActStart" => new PlcPartState(p.TreePath, false, null, null, null),
            _ => null!,
        });
        var plan = PlcRestorePlanner.Plan(manifest, current, nativeImportProven: true);
        Assert.Equal("bodies", plan.Route);
        Assert.Contains(plan.Steps, s => s.TreePath == manifest.Parts[0].TreePath && s.Aspect == "implementation" && s.Action == "Write");
        Assert.Contains(plan.Steps, s => s.TreePath == manifest.Parts[0].TreePath && s.Aspect == "declaration" && s.Action == "Unchanged");
        Assert.Contains(plan.Steps, s => s.TreePath == manifest.Parts[1].TreePath && s.Action == "Missing");
    }

    [Fact]
    public void A_body_in_another_language_is_not_replaced()
    {
        var manifest = Manifest();
        var current = Current(manifest, p => p.RelativePath == "" ? new PlcPartState(p.TreePath, true, p.DeclarationHash, "different", "ST") : null!);
        var plan = PlcRestorePlanner.Plan(manifest, current, nativeImportProven: true);
        Assert.Contains(plan.Steps, s => s.Aspect == "implementation" && s.TreePath == manifest.Parts[0].TreePath && s.Action == "Refused");

        // FBD and LD share one storage format, so that switch is allowed.
        current = Current(manifest, p => p.RelativePath == "" ? new PlcPartState(p.TreePath, true, p.DeclarationHash, "different", "LD") : null!);
        plan = PlcRestorePlanner.Plan(manifest, current, nativeImportProven: true);
        Assert.Contains(plan.Steps, s => s.Aspect == "implementation" && s.TreePath == manifest.Parts[0].TreePath && s.Action == "Write");
    }

    [Fact]
    public void A_deleted_file_owner_is_imported_only_when_the_route_is_proven()
    {
        var manifest = Manifest();
        var gone = manifest.Parts.Select(p => new PlcPartState(p.TreePath, false, null, null, null)).ToList();

        var plan = PlcRestorePlanner.Plan(manifest, gone, nativeImportProven: true);
        Assert.Equal("native-import", plan.Route);
        Assert.Equal("object", plan.Steps[0].Aspect);
        Assert.Equal("Write", plan.Steps[0].Action);

        plan = PlcRestorePlanner.Plan(manifest, gone, nativeImportProven: false);
        Assert.Equal("refused", plan.Route);
        Assert.NotNull(plan.Refusal);
        Assert.All(plan.Steps, s => Assert.Equal("Refused", s.Action));
    }

    [Fact]
    public void A_deleted_member_or_an_owner_without_its_file_is_refused()
    {
        var member = Manifest(fileOwner: false);
        var gone = member.Parts.Select(p => new PlcPartState(p.TreePath, false, null, null, null)).ToList();
        var plan = PlcRestorePlanner.Plan(member, gone, nativeImportProven: true);
        Assert.Equal("refused", plan.Route);
        Assert.Contains("member", plan.Refusal);

        var noFile = Manifest(native: false);
        plan = PlcRestorePlanner.Plan(noFile, gone, nativeImportProven: true);
        Assert.Equal("refused", plan.Route);
        Assert.Contains("no native file", plan.Refusal);
    }

    // ---- lock and waits ----

    [Fact]
    public void The_write_lock_is_held_per_solution()
    {
        var solution = Path.Combine(_root, "Lock" + Guid.NewGuid().ToString("N") + ".sln");
        Assert.Equal(PlcWriteLock.MutexName(solution), PlcWriteLock.MutexName(solution.ToLowerInvariant()));
        Assert.NotEqual(PlcWriteLock.MutexName(solution), PlcWriteLock.MutexName(solution + "x"));

        using var held = PlcWriteLock.TryAcquire(solution, TimeSpan.FromSeconds(1), out var abandoned);
        Assert.NotNull(held);
        Assert.False(abandoned);

        IDisposable? other = null;
        IDisposable? otherSolution = null;
        var thread = new Thread(() =>
        {
            other = PlcWriteLock.TryAcquire(solution, TimeSpan.FromMilliseconds(200), out _);
            otherSolution = PlcWriteLock.TryAcquire(solution + "x", TimeSpan.FromMilliseconds(200), out _);
            otherSolution?.Dispose();
        });
        thread.Start();
        thread.Join();
        Assert.Null(other);
        Assert.NotNull(otherSolution);
    }

    [Fact]
    public void A_write_lock_this_process_may_not_open_refuses_and_never_falls_back_to_another_name()
    {
        var solution = Path.Combine(_root, "Denied" + Guid.NewGuid().ToString("N") + ".sln");
        var opened = new List<string>();
        var original = PlcWriteLock.OpenMutex;
        PlcWriteLock.OpenMutex = name =>
        {
            opened.Add(name);
            throw new UnauthorizedAccessException("Access to the path is denied.");
        };
        try
        {
            var held = PlcWriteLock.TryAcquire(solution, TimeSpan.FromMilliseconds(100), out _, out var refusal);
            Assert.Null(held);
            Assert.Contains("other rights", refusal);
            Assert.Equal([PlcWriteLock.MutexName(solution)], opened);
        }
        finally
        {
            PlcWriteLock.OpenMutex = original;
        }
    }

    // ---- backups of removed objects ----

    [Fact]
    public void A_delete_backup_survives_any_number_of_later_write_backups()
    {
        var store = new PlcBackupStore(Path.Combine(_root, "retention"), maxAgeDays: 30, maxCount: 20);
        var t0 = new DateTime(2026, 6, 1, 8, 0, 0);
        var deleted = store.Create(Request("delete"), t0);
        string last = deleted;
        for (var i = 1; i <= 25; i++)
        {
            last = store.Create(Request("write"), t0.AddSeconds(i));
            store.Prune(t0.AddSeconds(i), keep: last);
        }
        Assert.True(Directory.Exists(deleted));
        // The write backups are still bounded.
        Assert.Equal(20, Directory.GetDirectories(store.Root).Count(d => PlcBackupStore.ReadManifest(d).Operation == "write"));

        // A delete backup goes by age, like every other.
        Assert.Contains(deleted, store.Prune(t0.AddDays(31)));
    }

    [Fact]
    public void A_backup_the_project_uses_is_never_pruned()
    {
        var store = new PlcBackupStore(Path.Combine(_root, "kept"), maxAgeDays: 1, maxCount: 1);
        var t0 = new DateTime(2026, 6, 1, 8, 0, 0);
        var used = store.Create(Request("delete"), t0);
        store.Keep(used, "The project uses a file in it.");
        store.Create(Request("delete"), t0.AddHours(1));
        store.Create(Request("delete"), t0.AddHours(2));
        var removed = store.Prune(t0.AddDays(10));
        Assert.DoesNotContain(used, removed);
        Assert.True(Directory.Exists(used));
        Assert.Equal("The project uses a file in it.", PlcBackupStore.ReadManifest(used).KeepReason);
    }

    [Fact]
    public void A_folder_backup_copies_the_native_files_of_its_objects_and_is_refused_as_a_restore()
    {
        var a = Path.Combine(_root, "srcA", "FB_A.TcPOU");
        var b = Path.Combine(_root, "srcB", "FB_A.TcPOU"); // the same file name in another folder
        foreach (var file in new[] { a, b })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "<TcPlcObject />" + file.Length);
        }
        var store = new PlcBackupStore(Path.Combine(_root, "folders"));
        var request = new PlcBackupRequest("delete", "TIPC^Plc1^Plc1 Project^POUs^Old", "TIPC^Plc1^Plc1 Project^POUs", "Plc1", "Folder", null, null,
            HadUnsavedChanges: false, UnsavedDocuments: null,
            Parts: [new PlcBackupPartText("TIPC^Plc1^Plc1 Project^POUs^Old", "Folder", null, null, null)],
            FileOwner: false, ChildNativeFiles: [a, b, a]);
        var folder = store.Create(request);
        var manifest = PlcBackupStore.ReadManifest(folder);
        Assert.Equal(2, manifest.ChildNativeFiles!.Count);
        Assert.All(manifest.ChildNativeFiles, f => Assert.True(File.Exists(Path.Combine(folder, f.File))));

        var gone = manifest.Parts.Select(p => new PlcPartState(p.TreePath, false, null, null, null)).ToList();
        var plan = PlcRestorePlanner.Plan(manifest, gone, nativeImportProven: true);
        Assert.Equal("refused", plan.Route);
        Assert.Contains("folder", plan.Refusal);
        Assert.Contains("native-children", plan.Refusal);

        Assert.False(PlcRestorePlanner.CanRecreate(hasNativeFile: false, fileOwner: false, hasParent: true, nativeImportProven: true));
        Assert.False(PlcRestorePlanner.CanRecreate(hasNativeFile: true, fileOwner: false, hasParent: true, nativeImportProven: true));
        Assert.True(PlcRestorePlanner.CanRecreate(hasNativeFile: true, fileOwner: true, hasParent: true, nativeImportProven: true));
    }

    [Fact]
    public void A_replaced_object_is_deleted_for_its_restore_only_when_the_backup_can_bring_it_back()
    {
        var native = Path.Combine(_root, "replace", "FB_Unit.TcPOU");
        Directory.CreateDirectory(Path.GetDirectoryName(native)!);
        File.WriteAllText(native, "<TcPlcObject />");
        var store = new PlcBackupStore(Path.Combine(_root, "replace-backups"));
        var good = store.Load(store.Create(Request("import-replace", nativeFile: native)));
        Assert.Null(XaeShellSession.ReplacedRestoreRefusal(good));

        var changedFolder = store.Create(Request("import-replace", nativeFile: native), DateTime.Now.AddSeconds(1));
        var changed = store.Load(changedFolder);
        File.AppendAllText(Path.Combine(changedFolder, changed.Manifest.NativeFile!.File), " ");
        Assert.Contains("changed after the backup", XaeShellSession.ReplacedRestoreRefusal(changed));

        var member = store.Load(store.Create(Request("import-replace", nativeFile: native, fileOwner: false), DateTime.Now.AddSeconds(2)));
        Assert.NotNull(XaeShellSession.ReplacedRestoreRefusal(member));
    }

    // ---- the rollback of edit_plc_object ----

    [Fact]
    public void A_rollback_touches_only_parts_the_edit_wrote_and_only_while_they_hold_what_it_wrote()
    {
        // A write refused before its setter ran (a conflict) is not rolled back.
        Assert.False(PlcEditTransaction.WriteTouched(applied: false, mayHaveApplied: false, blocked: false));
        Assert.True(PlcEditTransaction.WriteTouched(applied: true, mayHaveApplied: false, blocked: false));
        Assert.True(PlcEditTransaction.WriteTouched(applied: false, mayHaveApplied: true, blocked: false));

        var written = PlcWriteProtocol.Hash("x := 2;");
        var userChange = PlcWriteProtocol.Hash("x := 3;");
        Assert.True(PlcEditTransaction.MayRollBack(written, written));
        Assert.False(PlcEditTransaction.MayRollBack(userChange, written));
        Assert.False(PlcEditTransaction.MayRollBack(null, written));
        Assert.False(PlcEditTransaction.MayRollBack(written, null));
    }

    [Fact]
    public void Waiting_for_a_project_stops_at_the_bound()
    {
        var slept = TimeSpan.Zero;
        var calls = 0;
        var found = XaeShellSession.WaitFor<string>(() => ++calls == 3 ? "ready" : null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1), t => slept += t);
        Assert.Equal("ready", found);
        Assert.Equal(TimeSpan.FromSeconds(2), slept);

        slept = TimeSpan.Zero;
        var never = XaeShellSession.WaitFor<string>(() => null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1), t => slept += t);
        Assert.Null(never);
        Assert.Equal(TimeSpan.FromSeconds(3), slept);
    }
}
