using System.Net;
using System.Net.Sockets;
using TwinCatMcp.Hmi.Catalog;

namespace TwinCatMcp.Hmi.Scratch;

/// <summary>How a scratch engineering server is started.</summary>
public sealed record HmiScratchServerCommand(string Executable, string Arguments, string WorkingDirectory, int Port, int ForceAuthPort)
{
    public string Endpoint => $"http://127.0.0.1:{Port}";
}

/// <summary>
/// The command line TE2000 uses for a project's engineering server (read from a server an XAE started, see
/// docs/HMI.md): the package's <c>runtimes\win-x64\native\TcHmiSrv.exe</c> with
/// <c>--endpoint="http://127.0.0.1:&lt;port&gt;" --forceAuthEndpoint="http://127.0.0.1:&lt;authPort&gt;" --requireAuth=1
/// --silent=true --creator=true --storage=TcHmiTextStorage --storageDir="&lt;project&gt;" --storageName=Server
/// --extensionDir="all=&lt;native folder&gt;"</c>, working directory <c>&lt;solution&gt;\.engineering_servers\&lt;Project&gt;</c>.
/// Scratch servers bind to 127.0.0.1 only, on free ports other than the IDE defaults.
/// </summary>
public static class HmiScratchServerCommands
{
    /// <summary>Ports a scratch server never uses: the engineering server defaults an XAE takes first.</summary>
    public static readonly IReadOnlySet<int> ReservedPorts = new HashSet<int> { 3000, 3003, 3004, 13000, 13003, 13004 };

    public static string NativeFolder(string serverPackageDirectory)
        => Path.Combine(serverPackageDirectory, "runtimes", Environment.Is64BitOperatingSystem ? "win-x64" : "win-x86", "native");

    public static HmiScratchServerCommand Build(string serverPackageDirectory, string projectDirectory, string workingDirectory, int port, int forceAuthPort)
    {
        if (ReservedPorts.Contains(port) || ReservedPorts.Contains(forceAuthPort) || port == forceAuthPort)
            throw new ArgumentException("A scratch server never uses the IDE's engineering ports or one port twice.");
        var native = NativeFolder(serverPackageDirectory);
        var arguments =
            $"--endpoint=\"http://127.0.0.1:{port}\" --forceAuthEndpoint=\"http://127.0.0.1:{forceAuthPort}\"  --requireAuth=1 --silent=true --creator=true  " +
            $"--storage=TcHmiTextStorage --storageDir=\"{Path.TrimEndingDirectorySeparator(projectDirectory)}\" --storageName=Server " +
            $"--extensionDir=\"all={Path.TrimEndingDirectorySeparator(native)}\"";
        return new HmiScratchServerCommand(Path.Combine(native, "TcHmiSrv.exe"), arguments, workingDirectory, port, forceAuthPort);
    }

    /// <summary>The copy's engineering server package folder, from its packages.config.</summary>
    /// <exception cref="InvalidOperationException">The package is not restored in the copy.</exception>
    public static string ServerPackageDirectory(string projectDirectory)
    {
        var packages = HmiPackages.Read(projectDirectory);
        return packages.Find(HmiPackages.ServerEngineeringId) is { Restored: true, Directory: { } directory }
            ? directory
            : throw new InvalidOperationException($"{HmiPackages.ServerEngineeringId} is not restored for '{projectDirectory}'.");
    }

    /// <summary>A free loopback TCP port that is not reserved and not in <paramref name="taken"/>.</summary>
    public static int FreePort(ICollection<int> taken)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            if (!ReservedPorts.Contains(port) && !taken.Contains(port))
                return port;
        }
        throw new InvalidOperationException("No free loopback port was found.");
    }
}
