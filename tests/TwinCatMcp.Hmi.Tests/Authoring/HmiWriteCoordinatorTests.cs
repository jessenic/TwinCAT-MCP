using System.Text;
using TwinCatMcp.Hmi.Authoring;

namespace TwinCatMcp.Hmi.Tests.Authoring;

/// <summary>The page write protocol: hash checks, the designer-save race, atomic writes, refusals.</summary>
public sealed class HmiWriteCoordinatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TwinCatMcp.Hmi.Tests", "Write", Guid.NewGuid().ToString("N"));
    private readonly List<(string Operation, string Subject)> _audit = [];

    public HmiWriteCoordinatorTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Pages"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    /// <summary>An editor host that plays the XAE designer.</summary>
    private sealed class FakeDesigner : IHmiEditorHost
    {
        public bool Open { get; set; }

        /// <summary>Unsaved designer text: written to disk when the tab is closed, as XAE saves a dirty tab.</summary>
        public string? Unsaved { get; set; }

        public List<string> Calls { get; } = [];

        public Task<HmiTabState?> CloseIfOpenAsync(string fullPath, CancellationToken ct)
        {
            Calls.Add("close");
            if (!Open)
                return Task.FromResult<HmiTabState?>(null);
            Open = false;
            var dirty = Unsaved is not null;
            if (dirty)
                File.WriteAllText(fullPath, Unsaved, new UTF8Encoding(false));
            Unsaved = null;
            return Task.FromResult<HmiTabState?>(new HmiTabState(dirty, dirty ? "Saved and closed." : "Closed."));
        }

        public Task ReopenAsync(string fullPath, CancellationToken ct)
        {
            Calls.Add("reopen");
            Open = true;
            return Task.CompletedTask;
        }
    }

    private HmiWriteCoordinator Coordinator(IHmiEditorHost host)
        => new(new Dictionary<HmiWriteMode, IHmiEditorHost> { [HmiWriteMode.Ide] = host }, (op, subject) => _audit.Add((op, subject)));

    private HmiWriteTarget Target(HmiWriteMode mode = HmiWriteMode.Ide, int? pid = null) => new("HMI", _root, mode, pid);

    private HmiProjectPath Write(string url, byte[] bytes)
    {
        var path = HmiPathPolicy.Resolve(_root, url);
        File.WriteAllBytes(path.FullPath, bytes);
        return path;
    }

    private static HmiTransform Upper(string text) => new(text.Replace("Start", "Run", StringComparison.Ordinal), []);

    private const string PageText = "<div id=\"Motors\" data-tchmi-type=\"TcHmi.Controls.System.TcHmiContent\">\r\n\r\n<div id=\"b\" data-tchmi-type=\"X\" data-tchmi-text=\"Start\">\r\n\r\n</div>\r\n\r\n</div>";

    [Fact]
    public async Task Writes_through_a_closed_tab_keeping_bom_and_newlines_then_reopens_and_audits()
    {
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(PageText)).ToArray();
        var path = Write("Pages/Motors.content", bytes);
        var designer = new FakeDesigner { Open = true };
        var hash = HmiFileText.Hash(bytes);

        var result = await Coordinator(designer).WriteFileAsync(Target(), path, hash, Upper, new HmiWriteOptions(DryRun: false), default);

        Assert.True(result.Applied);
        var written = File.ReadAllBytes(path.FullPath);
        Assert.Equal(Encoding.UTF8.GetPreamble(), written[..3]);
        Assert.Equal(PageText.Replace("Start", "Run", StringComparison.Ordinal), Encoding.UTF8.GetString(written[3..]));
        Assert.Equal(HmiFileText.Hash(written), result.File!.Sha256After);
        Assert.Equal(hash, result.File.Sha256Before);
        Assert.Contains("-<div id=\"b\" data-tchmi-type=\"X\" data-tchmi-text=\"Start\">", result.File.Diff);
        Assert.Equal(["close", "reopen"], designer.Calls);
        Assert.Equal([("EditSource", "hmi:Pages/Motors.content")], _audit);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path.FullPath)!, "*.tmp"));
    }

    [Fact]
    public async Task Expected_hash_mismatch_is_a_conflict_and_nothing_is_touched()
    {
        var path = Write("Pages/Motors.content", Encoding.UTF8.GetBytes(PageText));
        var designer = new FakeDesigner { Open = true };
        var result = await Coordinator(designer).WriteFileAsync(Target(), path, new string('0', 64), Upper, new HmiWriteOptions(false), default);
        Assert.True(result.Conflict);
        Assert.False(result.Applied);
        Assert.Equal(HmiFileText.Hash(Encoding.UTF8.GetBytes(PageText)), result.CurrentHash);
        Assert.Equal(PageText, File.ReadAllText(path.FullPath));
        Assert.Empty(designer.Calls);
        Assert.Empty(_audit);
    }

    [Fact]
    public async Task Designer_edit_saved_while_closing_the_tab_is_a_conflict_and_the_designer_text_survives()
    {
        var path = Write("Pages/Motors.content", Encoding.UTF8.GetBytes(PageText));
        var designerText = PageText.Replace("data-tchmi-text=\"Start\"", "data-tchmi-text=\"Typed in the designer\"", StringComparison.Ordinal);
        var designer = new FakeDesigner { Open = true, Unsaved = designerText };
        var transforms = 0;

        var result = await Coordinator(designer).WriteFileAsync(Target(), path, HmiFileText.Hash(Encoding.UTF8.GetBytes(PageText)),
            t => { transforms++; return Upper(t); }, new HmiWriteOptions(false), default);

        Assert.True(result.Conflict);
        Assert.False(result.Applied);
        Assert.Equal(1, transforms); // planned on the old text only, never applied to the designer's
        Assert.Equal(designerText, File.ReadAllText(path.FullPath));
        Assert.Equal(HmiFileText.Hash(Encoding.UTF8.GetBytes(designerText)), result.CurrentHash);
        Assert.Equal(["close", "reopen"], designer.Calls); // the user gets the tab back
        Assert.Empty(_audit);
    }

    [Fact]
    public async Task Designer_save_is_a_conflict_even_without_an_expected_hash()
    {
        var path = Write("Pages/Motors.content", Encoding.UTF8.GetBytes(PageText));
        var designer = new FakeDesigner { Open = true, Unsaved = PageText + " " };
        var result = await Coordinator(designer).WriteFileAsync(Target(), path, null, Upper, new HmiWriteOptions(false), default);
        Assert.True(result.Conflict);
        Assert.Equal(PageText + " ", File.ReadAllText(path.FullPath));
    }

    [Fact]
    public async Task Dry_run_returns_the_diff_without_closing_or_writing()
    {
        var path = Write("Pages/Motors.content", Encoding.UTF8.GetBytes(PageText));
        var designer = new FakeDesigner { Open = true };
        var result = await Coordinator(designer).WriteFileAsync(Target(), path, null, Upper, new HmiWriteOptions(DryRun: true), default);
        Assert.False(result.Applied);
        Assert.True(result.DryRun);
        Assert.Contains("+<div id=\"b\" data-tchmi-type=\"X\" data-tchmi-text=\"Run\">", result.File!.Diff);
        Assert.Equal(PageText, File.ReadAllText(path.FullPath));
        Assert.Empty(designer.Calls);
    }

    [Fact]
    public async Task A_failing_transform_writes_nothing_and_leaves_the_tab_alone()
    {
        var path = Write("Pages/Motors.content", Encoding.UTF8.GetBytes(PageText));
        var designer = new FakeDesigner { Open = true };
        await Assert.ThrowsAsync<HmiEditException>(() => Coordinator(designer).WriteFileAsync(Target(), path, null,
            _ => throw new HmiEditException("bad op"), new HmiWriteOptions(false), default));
        Assert.Equal(PageText, File.ReadAllText(path.FullPath));
        Assert.Empty(designer.Calls); // refused before the designer tab is touched
    }

    [Fact]
    public async Task Other_modes_are_refused_with_what_to_do()
    {
        var path = Write("Pages/Motors.content", Encoding.UTF8.GetBytes(PageText));
        var coordinator = Coordinator(new FakeDesigner());
        var elsewhere = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.WriteFileAsync(Target(HmiWriteMode.IdeElsewhere, 4242), path, null, Upper, new HmiWriteOptions(false), default));
        Assert.Contains("4242", elsewhere.Message);
        Assert.Contains("attach_xae_shell", elsewhere.Message);
        var files = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.WriteFileAsync(Target(HmiWriteMode.Files), path, null, Upper, new HmiWriteOptions(false), default));
        Assert.Contains("ideMode:'files'", files.Message);
        Assert.Equal(PageText, File.ReadAllText(path.FullPath));

        // Pluggable: a host registered for Files makes Files writable.
        var withFiles = new HmiWriteCoordinator(new Dictionary<HmiWriteMode, IHmiEditorHost> { [HmiWriteMode.Files] = new FakeDesigner() }, (_, _) => { });
        Assert.Null(withFiles.Refusal(Target(HmiWriteMode.Files)));
    }

    [Theory]
    [InlineData("Server/TcHmiSrv/TcHmiSrv.Config.default.json", false)]
    [InlineData("Server", false)]
    [InlineData("engineering.html", false)]
    [InlineData("liveview_1.html", false)]
    [InlineData("bin/Pages/Motors.content", false)]
    [InlineData("obj/x.js", false)]
    [InlineData("Packages/Beckhoff.TwinCAT.HMI.Framework/x.js", false)]
    [InlineData("packages.config", false)]
    [InlineData("tchmipublish.config.json", false)]
    [InlineData("Properties/tchmi.framework.Schema.json", false)]
    [InlineData("backup_2024/Pages/Motors.content", false)]
    [InlineData("Properties/tchmiconfig.json", true)]
    [InlineData("tsconfig.json", true)]
    [InlineData("tsconfig.tpl.json", true)]
    [InlineData("HMI.hmiproj", true)]
    [InlineData("Properties/tchmi.project.Schema.json", true)]
    public void Never_written_paths_are_refused(string url, bool ideOnly)
    {
        Assert.NotNull(HmiPathPolicy.WriteRefusal(url, ideMode: true));
        Assert.Equal(ideOnly, HmiPathPolicy.WriteRefusal(url, ideMode: false) is null);
    }

    [Theory]
    [InlineData("Pages/Motors.content")]
    [InlineData("Controls/Motor.usercontrol")]
    [InlineData("Themes/Base/Style.css")]
    [InlineData("Scripts/Format.ts")]
    [InlineData("Controls/Motor.usercontrol.json")]
    [InlineData("Desktop.view")]
    public void Authored_files_may_be_written(string url) => Assert.Null(HmiPathPolicy.WriteRefusal(url, ideMode: true));

    [Theory]
    [InlineData("../Other/Page.content")]
    [InlineData("Pages/../../x.content")]
    [InlineData("Pages/./x.content")]
    [InlineData("Pages//x.content")]
    [InlineData("C:\\Windows\\x.content")]
    [InlineData("\\\\server\\share\\x.content")]
    [InlineData("/Pages/x.content")]
    [InlineData("Pages/x.content:stream")]
    [InlineData("Pages/x?.content")]
    [InlineData("Pages /x.content")]
    [InlineData("")]
    public void Path_traversal_and_odd_paths_are_rejected(string path)
        => Assert.Throws<ArgumentException>(() => HmiPathPolicy.Resolve(_root, path));

    [Fact]
    public void Paths_normalise_to_forward_slash_urls_inside_the_project()
    {
        var path = HmiPathPolicy.Resolve(_root, "Pages\\Sub\\Motors.content");
        Assert.Equal("Pages/Sub/Motors.content", path.Url);
        Assert.Equal("Pages\\Sub\\Motors.content", path.Include);
        Assert.StartsWith(_root, path.FullPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HmiFileClass.Page, path.Class);
        Assert.Equal(HmiFileClass.DependentJson, HmiPathPolicy.Resolve(_root, "Controls/Motor.usercontrol.json").Class);
    }

    [Fact]
    public async Task Never_written_paths_are_refused_by_the_coordinator_too()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Properties"));
        var path = Write("Properties/tchmiconfig.json", Encoding.UTF8.GetBytes("{}"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Coordinator(new FakeDesigner()).WriteFileAsync(Target(), path, null, t => new HmiTransform(t + " ", []), new HmiWriteOptions(false), default));
        Assert.Equal("{}", File.ReadAllText(path.FullPath));
    }

    [Fact]
    public void Unified_diff_reports_only_changed_lines_with_context()
    {
        var before = string.Join("\r\n", Enumerable.Range(1, 20).Select(i => $"line {i}")) + "\r\n";
        var after = before.Replace("line 10\r\n", "line ten\r\n", StringComparison.Ordinal);
        var diff = HmiUnifiedDiff.Create(before, after, "x.content");
        Assert.Equal(2, HmiUnifiedDiff.ChangedLines(diff));
        Assert.Contains("@@ -7,7 +7,7 @@", diff);
        Assert.Equal("", HmiUnifiedDiff.Create(before, before, "x"));
    }
}
