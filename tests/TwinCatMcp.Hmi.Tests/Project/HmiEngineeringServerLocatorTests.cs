using System.Runtime.InteropServices;
using System.Text;
using TwinCatMcp.Hmi.Project;
using Xunit.Abstractions;

namespace TwinCatMcp.Hmi.Tests.Project;

public class HmiEngineeringServerLocatorTests(ITestOutputHelper output)
{
    [Fact]
    public void ParsesTheIdeCommandLine()
    {
        const string commandLine = "\"C:\\Projects\\ExampleHmi\\Packages\\Beckhoff.TwinCAT.HMI.Server.Engineering.22.0.7983\\runtimes\\win-x64\\native\\TcHmiSrv.exe\"  "
            + "--endpoint=\"http://127.0.0.1:3003\" --forceAuthEndpoint=\"http://127.0.0.1:13003\"  --requireAuth=1 --silent=true --creator=true  "
            + "--storage=TcHmiTextStorage --storageDir=\"C:\\Projects\\My Project\\HMI\" --storageName=Server --systray";

        var arguments = HmiEngineeringServerLocator.ParseArguments(commandLine);

        Assert.Equal("http://127.0.0.1:3003", arguments["endpoint"]);
        Assert.Equal("http://127.0.0.1:13003", arguments["forceAuthEndpoint"]);
        Assert.Equal(@"C:\Projects\My Project\HMI", arguments["storageDir"]);
        Assert.Equal("Server", arguments["storageName"]);
        Assert.Equal("", arguments["systray"]);
    }

    [Fact]
    public void ParsesSpaceSeparatedValues()
    {
        var arguments = HmiEngineeringServerLocator.ParseArguments("TcHmiSrv.exe --storageDir \"C:\\a b\\HMI\" --endpoint http://127.0.0.1:3004");

        Assert.Equal(@"C:\a b\HMI", arguments["storageDir"]);
        Assert.Equal("http://127.0.0.1:3004", arguments["endpoint"]);
        Assert.Empty(HmiEngineeringServerLocator.ParseArguments(null));
    }

    [Fact]
    public void NormalizesShortNamesAndTrailingSeparators()
    {
        var directory = Path.Combine(Path.GetTempPath(), "hmi-project-tests", "A Rather Long Directory Name " + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        try
        {
            var expected = HmiEngineeringServerLocator.NormalizeDirectory(directory);
            Assert.Equal(expected, HmiEngineeringServerLocator.NormalizeDirectory(directory + Path.DirectorySeparatorChar));

            if (!OperatingSystem.IsWindows())
                return;
            var buffer = new StringBuilder(1024);
            var length = GetShortPathName(directory, buffer, buffer.Capacity);
            var shortPath = buffer.ToString();
            if (length == 0 || !shortPath.Contains('~'))
                return; // 8.3 names are disabled on this volume
            Assert.Equal(expected, HmiEngineeringServerLocator.NormalizeDirectory(shortPath), ignoreCase: true);
        }
        finally
        {
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void ListsListeningPorts()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            Assert.Contains((Environment.ProcessId, port), HmiEngineeringServerLocator.ListeningPorts());
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void FindsNothingForAFolderNoServerUses()
    {
        using var mini = new MiniProject();
        Assert.Empty(HmiEngineeringServerLocator.Find(mini.HmiDirectory));
    }

    /// <summary>
    /// Reports what runs for the corpus project on this machine. With its XAE open the IDE's server must come first, live and
    /// listening; a leftover systray TcHmiSrv with the same arguments must be flagged stale.
    /// </summary>
    [HmiCorpusFact]
    public async Task RealProjectServers()
    {
        var servers = await HmiEngineeringServerLocator.FindAsync(HmiCorpus.Project14, probe: true);
        foreach (var s in servers)
            output.WriteLine($"PID {s.ProcessId} endpoint={s.Endpoint} parent={s.ParentProcessId} ({s.ParentName ?? "gone"}) xae={s.ParentIsXae} listening={s.Listening} stale={s.Stale} probe={s.ProbeOk} title={s.ProbeTitle}");

        if (servers.Count == 0)
            return; // no XAE has the corpus project open
        Assert.Equal(servers.OrderBy(s => s.Stale).ToList(), servers);
        var live = servers.Where(s => !s.Stale).ToList();
        Assert.All(live, s => Assert.True(s.Listening && s.ParentAlive));
        Assert.All(live, s => Assert.True(s.ProbeOk));
        Assert.All(servers.Where(s => !s.ParentAlive || !s.Listening), s => Assert.True(s.Stale));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetShortPathName(string longPath, StringBuilder shortPath, int bufferLength);
}
