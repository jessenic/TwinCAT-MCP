using System.Runtime.InteropServices;
using System.Text;
using TwinCatMcp.Hmi.Authoring;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Tests.Authoring;

/// <summary>
/// Edge cases of the write protocol: other spellings of the project folder, files that are not valid UTF-8, mixed
/// line endings, cancellation after the write, refused edits and the designer tabs of dependent files.
/// </summary>
public sealed class HmiWriteProtocolEdgeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Hmi.Tests", "Protocol", "LongProjectFolderName_" + Guid.NewGuid().ToString("N"));
    private string? _junction;

    public HmiWriteProtocolEdgeTests() => Directory.CreateDirectory(Path.Combine(_root, "Pages"));

    public void Dispose()
    {
        try { if (_junction is not null) Directory.Delete(_junction); } catch (IOException) { }
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathName(string longPath, StringBuilder shortPath, uint bufferLength);

    private static string ShortName(string path)
    {
        var buffer = new StringBuilder(1024);
        var length = GetShortPathName(path, buffer, (uint)buffer.Capacity);
        return length == 0 ? path : buffer.ToString(0, (int)length);
    }

    /// <summary>The project folder reached through a directory junction, or null where junctions cannot be made.</summary>
    private string? Junction()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        _junction = _root + "_alias";
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{_junction}\" \"{_root}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        p.WaitForExit();
        return Directory.Exists(_junction) ? _junction : null;
    }

    /// <summary>A designer: records calls; a dirty tab writes its unsaved text when it is closed.</summary>
    private sealed class Designer(Func<CancellationToken, Task>? reopen = null) : IHmiEditorHost
    {
        public HashSet<string> Open { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Unsaved { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Calls { get; } = [];

        public Task<HmiTabState?> CloseIfOpenAsync(string fullPath, CancellationToken ct)
        {
            Calls.Add("close " + Path.GetFileName(fullPath));
            if (!Open.Remove(fullPath))
                return Task.FromResult<HmiTabState?>(null);
            var dirty = Unsaved.Remove(fullPath, out var text);
            if (dirty)
                File.WriteAllText(fullPath, text, new UTF8Encoding(false));
            return Task.FromResult<HmiTabState?>(new HmiTabState(dirty, "closed"));
        }

        public async Task ReopenAsync(string fullPath, CancellationToken ct)
        {
            Calls.Add("reopen " + Path.GetFileName(fullPath));
            if (reopen is not null)
                await reopen(ct);
            Open.Add(fullPath);
        }
    }

    private static HmiWriteCoordinator Coordinator(IHmiEditorHost host)
        => new(new Dictionary<HmiWriteMode, IHmiEditorHost> { [HmiWriteMode.Ide] = host }, (_, _) => { });

    private HmiWriteTarget Target => new("HMI", _root, HmiWriteMode.Ide);

    private const string PageText = "<div id=\"Motors\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\r\n\r\n</div>";

    [Fact]
    public async Task One_lock_serves_every_spelling_of_the_project_folder()
    {
        if (Junction() is not { } alias)
            return;
        Assert.True(HmiPathIdentity.Same(_root, alias));

        using var first = await HmiWriteCoordinator.LockAsync(_root, default);
        var second = HmiWriteCoordinator.LockAsync(alias, default);
        Assert.NotSame(second, await Task.WhenAny(second, Task.Delay(500)));
        first.Dispose();
        (await second).Dispose();
    }

    [Fact]
    public void Never_written_folders_are_refused_under_their_short_names()
    {
        if (!OperatingSystem.IsWindows())
            return;
        foreach (var folder in new[] { "node_modules", ".engineering_servers", "Server_1.10_backup" })
        {
            Directory.CreateDirectory(Path.Combine(_root, folder));
            var alias = Path.GetFileName(ShortName(Path.Combine(_root, folder)));
            if (alias == folder)
                continue; // 8.3 names are disabled on this volume
            var error = Assert.Throws<ArgumentException>(() => HmiPathPolicy.Resolve(_root, alias + "/x.js"));
            Assert.Contains(folder, error.Message);
        }
        // A new name with '~' that does not exist is taken literally.
        Assert.Equal("Scripts/NEW~1.js", HmiPathPolicy.Resolve(_root, "Scripts/NEW~1.js").Url);
    }

    [Fact]
    public async Task A_page_that_is_not_valid_utf8_is_not_written_and_the_designer_is_not_touched()
    {
        var path = HmiPathPolicy.Resolve(_root, "Pages/Motors.content");
        var original = Encoding.UTF8.GetBytes("<div id=\"Motors\" data-tchmi-text=\"Démarrer ").Concat(new byte[] { 0x96 }).Concat(Encoding.UTF8.GetBytes("\"></div>")).ToArray();
        File.WriteAllBytes(path.FullPath, original);
        var designer = new Designer();
        designer.Open.Add(path.FullPath);

        var error = await Assert.ThrowsAsync<HmiEditException>(() => Coordinator(designer).WriteFileAsync(Target, path, null,
            text => new HmiTransform(text.Replace("<div id=\"Motors\"", "<div id=\"Motors\" data-tchmi-tooltip=\"5 € / é\"", StringComparison.Ordinal), []),
            new HmiWriteOptions(false), default));

        Assert.Contains("not valid UTF-8", error.Message);
        Assert.Equal(original, File.ReadAllBytes(path.FullPath));
        Assert.Empty(designer.Calls);
    }

    [Fact]
    public void Text_a_file_encoding_cannot_hold_is_refused()
    {
        var utf16 = HmiFileText.FromBytes([0xFF, 0xFE, (byte)'a', 0]);
        Assert.Throws<HmiEditException>(() => utf16.Encode("a\ud800")); // a lone surrogate
        Assert.Equal([0xFF, 0xFE, (byte)'b', 0], utf16.Encode("b"));
    }

    [Fact]
    public async Task A_write_that_happened_is_reported_even_when_the_reopen_is_cancelled()
    {
        var path = HmiPathPolicy.Resolve(_root, "Pages/Motors.content");
        File.WriteAllText(path.FullPath, "<div id=\"Motors\" data-tchmi-text=\"Start\"></div>", new UTF8Encoding(false));
        using var cts = new CancellationTokenSource();
        // The client cancels while XAE reopens the tab (the IDE watch throws on a cancelled token).
        var designer = new Designer(ct => { cts.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });
        designer.Open.Add(path.FullPath);

        var result = await Coordinator(designer).WriteFileAsync(Target, path, null,
            text => new HmiTransform(text.Replace("Start", "Run"), []), new HmiWriteOptions(false), cts.Token);

        Assert.Contains("Run", File.ReadAllText(path.FullPath));
        Assert.True(result.Applied);
        Assert.NotNull(result.File?.Sha256After);
        Assert.Equal(["close Motors.content", "reopen Motors.content"], designer.Calls);
    }

    [Fact]
    public async Task Cancelled_before_the_write_reopens_the_tab_and_writes_nothing()
    {
        var path = HmiPathPolicy.Resolve(_root, "Pages/Motors.content");
        File.WriteAllText(path.FullPath, PageText, new UTF8Encoding(false));
        using var cts = new CancellationTokenSource();
        var designer = new Designer();
        designer.Open.Add(path.FullPath);
        var coordinator = new HmiWriteCoordinator(new Dictionary<HmiWriteMode, IHmiEditorHost> { [HmiWriteMode.Ide] = new CancellingHost(designer, cts) }, (_, _) => { });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.WriteFileAsync(Target, path, null,
            text => new HmiTransform(text.Replace("Motors\"", "Motors\" data-tchmi-left=\"5\"", StringComparison.Ordinal), []),
            new HmiWriteOptions(false), cts.Token));

        Assert.Equal(PageText, File.ReadAllText(path.FullPath));
        Assert.Equal(["close Motors.content", "reopen Motors.content"], designer.Calls);
    }

    /// <summary>Cancels the caller's token while the tab is being closed.</summary>
    private sealed class CancellingHost(Designer inner, CancellationTokenSource cts) : IHmiEditorHost
    {
        public async Task<HmiTabState?> CloseIfOpenAsync(string fullPath, CancellationToken ct)
        {
            var state = await inner.CloseIfOpenAsync(fullPath, ct);
            cts.Cancel();
            return state;
        }

        public Task ReopenAsync(string fullPath, CancellationToken ct) => inner.ReopenAsync(fullPath, ct);
    }

    [Fact]
    public async Task Invalid_ops_do_not_touch_a_clean_designer_tab()
    {
        var path = HmiPathPolicy.Resolve(_root, "Pages/Motors.content");
        File.WriteAllText(path.FullPath, PageText, new UTF8Encoding(false));
        var designer = new Designer();
        designer.Open.Add(path.FullPath);

        await Assert.ThrowsAsync<HmiEditException>(() => Coordinator(designer).WriteFileAsync(Target, path, null,
            _ => throw new HmiEditException("set: no control 'Nope' on the page."), new HmiWriteOptions(DryRun: false), default));

        Assert.Empty(designer.Calls);
    }

    [Fact]
    public async Task Invalid_ops_do_not_save_the_users_unsaved_designer_edits()
    {
        var path = HmiPathPolicy.Resolve(_root, "Pages/Motors.content");
        File.WriteAllText(path.FullPath, PageText, new UTF8Encoding(false));
        var designer = new Designer();
        designer.Open.Add(path.FullPath);
        designer.Unsaved[path.FullPath] = PageText.Replace("Motors\"", "Motors\" data-tchmi-left=\"5\"", StringComparison.Ordinal);

        await Assert.ThrowsAsync<HmiEditException>(() => Coordinator(designer).WriteFileAsync(Target, path, null,
            _ => throw new HmiEditException("set: no control 'Nope' on the page."), new HmiWriteOptions(DryRun: false), default));

        Assert.Equal(PageText, File.ReadAllText(path.FullPath));
        Assert.Contains(path.FullPath, designer.Unsaved.Keys);
    }

    [Fact]
    public async Task A_user_controls_json_is_written_only_after_its_owner_designer_is_saved_and_closed()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Controls"));
        var owner = Path.Combine(_root, "Controls", "Motor.usercontrol");
        File.WriteAllText(owner, "<div id=\"Motor\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiUserControl\"></div>", new UTF8Encoding(false));
        var json = HmiPathPolicy.Resolve(_root, "Controls/Motor.usercontrol.json");
        Assert.Equal(HmiFileClass.DependentJson, json.Class);
        const string parameters = "{\r\n  \"parameters\": []\r\n}";
        File.WriteAllText(json.FullPath, parameters, new UTF8Encoding(false));

        // The owner's designer has unsaved parameter changes: saving it rewrites the json, which is a conflict.
        var designer = new Designer();
        designer.Open.Add(owner);
        var designerSaves = "{\r\n  \"parameters\": [ { \"name\": \"Speed\" } ]\r\n}";
        var coordinator = new HmiWriteCoordinator(new Dictionary<HmiWriteMode, IHmiEditorHost> { [HmiWriteMode.Ide] = new OwnerSavesJson(designer, owner, json.FullPath, designerSaves) }, (_, _) => { });

        var result = await coordinator.WriteFileAsync(Target, json, null, text => new HmiTransform(text.Replace("[]", "[ { \"name\": \"Mode\" } ]", StringComparison.Ordinal), []),
            new HmiWriteOptions(false), default);

        Assert.True(result.Conflict);
        Assert.Equal(designerSaves, File.ReadAllText(json.FullPath));
        Assert.Equal(["close Motor.usercontrol", "close Motor.usercontrol.json", "reopen Motor.usercontrol"], designer.Calls);
    }

    /// <summary>Closing the user control's designer saves its parameters into the .usercontrol.json.</summary>
    private sealed class OwnerSavesJson(Designer inner, string owner, string json, string saved) : IHmiEditorHost
    {
        public async Task<HmiTabState?> CloseIfOpenAsync(string fullPath, CancellationToken ct)
        {
            var state = await inner.CloseIfOpenAsync(fullPath, ct);
            if (state is not null && string.Equals(fullPath, owner, StringComparison.OrdinalIgnoreCase))
                File.WriteAllText(json, saved, new UTF8Encoding(false));
            return state;
        }

        public Task ReopenAsync(string fullPath, CancellationToken ct) => inner.ReopenAsync(fullPath, ct);
    }

    [Fact]
    public void The_line_break_is_the_files_majority_and_a_mixed_file_is_reported()
    {
        const string mostlyLf = "const a = 1;\nconst b = 2;\nconst c = 3; // pasted\r\nconst d = 4;\n";
        Assert.Equal("\n", HmiFileText.NewLineOf(mostlyLf));
        Assert.True(HmiFileText.HasMixedNewLines(mostlyLf));
        Assert.Equal("\r\n", HmiFileText.NewLineOf("a\r\nb\r\nc\n"));
        Assert.Equal("\r\n", HmiFileText.NewLineOf("no line break"));
        Assert.False(HmiFileText.HasMixedNewLines("a\r\nb\r\n"));
    }
}
