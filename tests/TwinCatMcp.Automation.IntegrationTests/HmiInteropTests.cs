using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TwinCatMcp.Automation;
using TwinCatMcp.Automation.Hmi;
using TwinCatMcp.Automation.Hmi.Interop;
using Xunit;
using Xunit.Abstractions;

namespace TwinCatMcp.Automation.IntegrationTests;

public sealed class TcHmiTypeLibraryFactAttribute : FactAttribute
{
    public static readonly string TypeLibrary = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Beckhoff\TwinCAT\Functions\TE2000-HMI-Engineering\bin\TcHmiAutomation.tlb");

    public TcHmiTypeLibraryFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(TypeLibrary))
            Skip = "TwinCAT HMI Engineering (TE2000) is not installed.";
    }
}

/// <summary>
/// The generated declarations bind by DISPID: a DISPID that drifted after a TE2000 update would silently call
/// another member (DISPIDs repeat across interfaces). Every declared member must exist under the same name and
/// DISPID in the installed type library; regenerate with scripts/gen-hmi-interop.ps1 when this fails.
/// </summary>
public class HmiInteropTests
{
    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void LoadTypeLibEx(string file, int regKind, out ITypeLib typeLibrary);

    [TcHmiTypeLibraryFact]
    public void DeclaredDispIdsMatchTheInstalledTypeLibrary()
    {
        LoadTypeLibEx(TcHmiTypeLibraryFactAttribute.TypeLibrary, 2 /* REGKIND_NONE */, out var library);
        var interfaces = typeof(ITcHmiAutomation).Assembly.GetTypes()
            .Where(t => t.IsInterface && t.Namespace == typeof(ITcHmiAutomation).Namespace && t.IsImport)
            .ToList();
        Assert.NotEmpty(interfaces);

        var mismatches = new List<string>();
        foreach (var type in interfaces)
        {
            var guid = type.GUID;
            library.GetTypeInfoOfGuid(ref guid, out var info);
            var members = MembersOf(info);
            foreach (var member in type.GetMembers().Where(m => m is MethodInfo { IsSpecialName: false } or PropertyInfo))
            {
                var dispId = member.GetCustomAttribute<DispIdAttribute>()?.Value;
                if (!members.TryGetValue(member.Name, out var expected) || expected != dispId)
                    mismatches.Add($"{type.Name}.{member.Name}: declared 0x{dispId:X8}, type library {(members.TryGetValue(member.Name, out var e) ? $"0x{e:X8}" : "missing")}");
            }
        }
        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }

    [Fact]
    public void GuardFindsNoDialogsForAProcessWithoutThem()
    {
        Assert.Empty(HmiIdeGuard.FindModalDialogs(Environment.ProcessId));
        Assert.Empty(HmiIdeGuard.FindModalDialogs(0));
    }

    private static Dictionary<string, int> MembersOf(System.Runtime.InteropServices.ComTypes.ITypeInfo info)
    {
        info.GetTypeAttr(out var attrPointer);
        var attr = Marshal.PtrToStructure<TYPEATTR>(attrPointer);
        info.ReleaseTypeAttr(attrPointer);
        var members = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < attr.cFuncs; i++)
        {
            info.GetFuncDesc(i, out var funcPointer);
            var func = Marshal.PtrToStructure<FUNCDESC>(funcPointer);
            var names = new string[1];
            info.GetNames(func.memid, names, 1, out _);
            members.TryAdd(names[0], func.memid);
            info.ReleaseFuncDesc(funcPointer);
        }
        return members;
    }
}

public sealed class HmiE2eFactAttribute : FactAttribute
{
    public HmiE2eFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("TWINCAT_E2E") != "1")
            Skip = "Set TWINCAT_E2E=1 and TWINCAT_E2E_HMI=<path to a scratch copy of a solution with a TwinCAT HMI project> to run TwinCAT HMI integration tests.";
        else if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TWINCAT_E2E_HMI")))
            Skip = "TWINCAT_E2E_HMI is not set: point it at a scratch copy of a solution with a TwinCAT HMI project (the test adds and deletes a page).";
    }
}

/// <summary>
/// Drives TE2000's automation object in a fresh XAE: the behaviour TwinCAT HMI tools build on, as verified in the
/// Phase 0 spike (docs/HMI.md). Runs against a scratch copy because it adds and deletes a page.
/// </summary>
public sealed class HmiAutomationE2eTests(ITestOutputHelper output) : IAsyncLifetime
{
    private readonly StaThreadDispatcher _dispatcher = new();
    private XaeShellSession? _session;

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
    }

    [HmiE2eFact]
    public async Task AddDeleteAndResyncThroughTheAutomationObject()
    {
        var session = _session!;
        var solution = Environment.GetEnvironmentVariable("TWINCAT_E2E_HMI")!;
        await session.OpenProjectAsync(solution, CancellationToken.None);

        var projects = await session.ListHmiProjectsAsync(CancellationToken.None);
        var project = Assert.Single(projects);
        output.WriteLine($"{project.Name} at {project.ProjectDirectory}, ready {project.IsReady}, startup {project.StartupView}");
        Assert.True(project.IsReady);

        var page = "Pages/McpE2e" + Guid.NewGuid().ToString("N")[..6];
        var file = Path.Combine(project.ProjectDirectory, page.Replace('/', '\\') + ".content");
        var config = Path.Combine(project.ProjectDirectory, @"Properties\tchmiconfig.json");
        Assert.False(File.Exists(file));  // never add over an existing file: TE2000 then shows an overwrite prompt

        await session.WithHmiAsync(automation =>
        {
            var hmi = XaeShellSession.FindHmiProject(automation, project.Name);
            var added = hmi.AddContent(page);
            Assert.Equal(page + ".content", ((ITcHmiItem)added).PathName);
            // Inherited members only work through the per-interface declarations.
            Assert.NotNull(((ITcHmiItem)hmi).LookupChild(page + ".content"));
            Assert.Equal("", ((ITcHmiError)hmi).LastError);
            return 0;
        }, CancellationToken.None);
        Assert.True(File.Exists(file));
        Assert.Contains(page + ".content", File.ReadAllText(config));

        await session.WithHmiAsync(automation =>
        {
            var hmi = XaeShellSession.FindHmiProject(automation, project.Name);
            Assert.True(((ITcHmiItem)hmi).DeleteChild(page + ".content"));
            // DeleteChild leaves the tchmiconfig entry; re-applying the startup view makes the IDE resync it.
            hmi.ChangeStartupView((string)hmi.GetConfigValue(ConfigFields.StartupView));
            return 0;
        }, CancellationToken.None);
        Assert.False(File.Exists(file));
        Assert.DoesNotContain(page + ".content", File.ReadAllText(config));

        await session.SaveAllAsync("e2e", CancellationToken.None);
        await session.CloseProjectAsync(CancellationToken.None);
    }
}

/// <summary>Recovery from a stuck XAE only ever ends a process this server launched.</summary>
public sealed class XaeTerminateTests
{
    [Fact]
    public async Task TerminateRefusesWhenThisServerLaunchedNothing()
    {
        using var dispatcher = new StaThreadDispatcher();
        await using var session = new XaeShellSession(dispatcher, Options.Create(new AutomationOptions()), NullLogger<XaeShellSession>.Instance);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.TerminateOwnedXaeAsync(CancellationToken.None));
        Assert.Contains("nothing to terminate", error.Message);
    }

    [Fact]
    public async Task StatusDoesNotBlockWithoutAPendingOpen()
    {
        using var dispatcher = new StaThreadDispatcher();
        await using var session = new XaeShellSession(dispatcher, Options.Create(new AutomationOptions()), NullLogger<XaeShellSession>.Instance);
        var status = await session.GetProjectStatusAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(status.Open);
    }
}
