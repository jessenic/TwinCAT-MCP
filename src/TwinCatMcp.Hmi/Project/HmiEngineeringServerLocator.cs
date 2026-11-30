using System.Globalization;
using System.Management;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace TwinCatMcp.Hmi.Project;

/// <summary>
/// A TcHmiSrv.exe serving a project folder. <see cref="Endpoint"/> is from the live command line, because the IDE
/// moves the port when the configured one is busy. <see cref="Stale"/> marks a leftover process: its parent is gone
/// or it does not listen on its endpoint (a systray TcHmiSrv in %TEMP% keeps the arguments of a server whose XAE
/// has exited). <see cref="ProbeTitle"/> is set only by <see cref="HmiEngineeringServerLocator.FindAsync"/> with a
/// probe: the &lt;title&gt; of GET / ("TcHmiSrv" for a real server).
/// </summary>
public sealed record HmiEngineeringServer(
    int ProcessId,
    string? ExecutablePath,
    string StorageDir,
    string? Endpoint,
    string? ForceAuthEndpoint,
    int? Port,
    int? ParentProcessId,
    bool ParentAlive,
    string? ParentName,
    bool ParentIsXae,
    bool Listening,
    bool Stale,
    bool? ProbeOk = null,
    string? ProbeTitle = null);

/// <summary>
/// Finds the HMI engineering servers (TcHmiSrv.exe) started for a project folder, from the process list
/// (Win32_Process command lines), the parent process and the TCP listener table. Read-only: it never starts, stops
/// or logs in to a server. Windows only; elsewhere it finds nothing.
/// </summary>
public static class HmiEngineeringServerLocator
{
    private const string ServerProcess = "TcHmiSrv.exe";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Servers whose --storageDir is <paramref name="projectDirectory"/>, live ones first.</summary>
    public static IReadOnlyList<HmiEngineeringServer> Find(string projectDirectory)
    {
        if (!OperatingSystem.IsWindows())
            return [];
        var target = NormalizeDirectory(projectDirectory);
        (uint, ulong)? targetId = HmiPathIdentity.TryGetFileId(target, out var id) ? id : null;
        var listeners = ListeningPorts();
        var result = new List<HmiEngineeringServer>();
        foreach (var process in ServerProcesses())
        {
            var arguments = ParseArguments(process.CommandLine);
            if (!arguments.TryGetValue("storageDir", out var storageDir) || string.IsNullOrWhiteSpace(storageDir))
                continue;
            if (!Path.IsPathRooted(storageDir))
                continue; // relative to an unknown working directory; the IDE always passes a full path
            if (!IsSameDirectory(storageDir, target, targetId))
                continue;

            arguments.TryGetValue("endpoint", out var endpoint);
            arguments.TryGetValue("forceAuthEndpoint", out var forceAuth);
            var port = PortOf(endpoint);
            var parent = process.ParentProcessId is { } ppid ? ParentOf(ppid, process.CreationDate) : null;
            var listening = port is { } p && listeners.Contains((process.ProcessId, p));
            var parentAlive = parent is not null;
            result.Add(new HmiEngineeringServer(
                process.ProcessId,
                process.ExecutablePath,
                storageDir,
                endpoint,
                forceAuth,
                port,
                process.ParentProcessId,
                parentAlive,
                parent?.Name,
                parent?.Name?.StartsWith("TcXaeShell", StringComparison.OrdinalIgnoreCase) == true,
                listening,
                Stale: !parentAlive || !listening));
        }
        return result
            .OrderBy(s => s.Stale)
            .ThenByDescending(s => s.ParentIsXae)
            .ThenBy(s => s.ProcessId)
            .ToList();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, IReadOnlyList<HmiEngineeringServer> Servers)> Recent
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// <see cref="Find"/>, reused for up to <paramref name="maxAge"/> while every live server it found is still
    /// listening on its port with its parent running. The process query behind <see cref="Find"/> takes over a
    /// second, and every HMI tool call resolves its server. A server's port only moves when a new server starts
    /// (a new process, which ends the reuse); a second server for the same folder shows up after
    /// <paramref name="maxAge"/> at the latest. An empty result is never reused.
    /// </summary>
    public static IReadOnlyList<HmiEngineeringServer> FindRecent(string projectDirectory, TimeSpan maxAge)
    {
        var key = NormalizeDirectory(projectDirectory);
        if (Recent.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.At < maxAge && StillLive(cached.Servers))
            return cached.Servers;
        var servers = Find(projectDirectory);
        if (servers.Any(s => !s.Stale))
            Recent[key] = (DateTime.UtcNow, servers);
        else
            Recent.TryRemove(key, out _);
        return servers;
    }

    private static bool StillLive(IReadOnlyList<HmiEngineeringServer> servers)
    {
        var live = servers.Where(s => !s.Stale).ToList();
        if (live.Count == 0)
            return false;
        var listeners = ListeningPorts();
        return live.All(s => s.Port is { } port && listeners.Contains((s.ProcessId, port))
            && s.ParentProcessId is { } parent && IsRunning(parent));
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary><see cref="Find"/>, then optionally GET / on each live endpoint (2 s timeout, loopback only).</summary>
    public static async Task<IReadOnlyList<HmiEngineeringServer>> FindAsync(string projectDirectory, bool probe, CancellationToken cancellationToken = default)
    {
        var servers = Find(projectDirectory);
        if (!probe)
            return servers;
        var result = new List<HmiEngineeringServer>();
        foreach (var server in servers)
            result.Add(server.Stale ? server : await ProbeAsync(server, cancellationToken).ConfigureAwait(false));
        return result;
    }

    /// <summary>
    /// GET / on the endpoint. The engineering endpoint needs no login and answers with a page titled "TcHmiSrv";
    /// anything else on the port (or no answer within 2 s) is reported as not OK. Only loopback hosts are contacted.
    /// </summary>
    public static async Task<HmiEngineeringServer> ProbeAsync(HmiEngineeringServer server, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(server.Endpoint, UriKind.Absolute, out var uri) || !uri.IsLoopback)
            return server with { ProbeOk = false };
        try
        {
            // No proxy: a loopback probe through a corporate proxy would ask the proxy about its own 127.0.0.1.
            using var handler = new HttpClientHandler { UseProxy = false };
            using var http = new HttpClient(handler) { Timeout = ProbeTimeout };
            using var response = await http.GetAsync(new Uri(uri, "/"), cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var title = TitleOf(body);
            return server with
            {
                ProbeOk = response.IsSuccessStatusCode && title?.Contains("TcHmiSrv", StringComparison.OrdinalIgnoreCase) == true,
                ProbeTitle = title,
            };
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return server with { ProbeOk = false };
        }
    }

    /// <summary>
    /// The port of an endpoint. A server bound to all interfaces is configured as "https://*:1010" or "http://+:3000",
    /// which is not a valid URI; without the fallback such a live server would never count as listening.
    /// </summary>
    internal static int? PortOf(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            return null;
        if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
            return uri.Port;
        var match = System.Text.RegularExpressions.Regex.Match(endpoint, @":(\d{1,5})/?$");
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535
            ? port
            : null;
    }

    private static string? TitleOf(string html)
    {
        var start = html.IndexOf("<title>", StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return null;
        start += "<title>".Length;
        var end = html.IndexOf("</title>", start, StringComparison.OrdinalIgnoreCase);
        return end < 0 ? null : WebUtility.HtmlDecode(html[start..end].Trim());
    }

    /// <summary>
    /// Splits a Windows command line into "--name=value" / "--name value" pairs. TcHmiSrv gets its arguments as
    /// --storageDir="C:\Projects\ExampleHmi\HMI" (quotes in the middle of a token), so quotes only group, they never
    /// start a new token.
    /// </summary>
    internal static Dictionary<string, string> ParseArguments(string? commandLine)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(commandLine))
            return result;
        var tokens = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var any = false;
        foreach (var c in commandLine)
        {
            if (c == '"') { quoted = !quoted; any = true; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any) tokens.Add(current.ToString());
                current.Clear();
                any = false;
                continue;
            }
            current.Append(c);
            any = true;
        }
        if (any) tokens.Add(current.ToString());

        for (var i = 1; i < tokens.Count; i++) // tokens[0] is the executable
        {
            var token = tokens[i];
            if (!token.StartsWith("--", StringComparison.Ordinal))
                continue;
            var equals = token.IndexOf('=');
            if (equals > 2)
                result[token[2..equals]] = token[(equals + 1)..];
            else if (i + 1 < tokens.Count && !tokens[i + 1].StartsWith("--", StringComparison.Ordinal))
                result[token[2..]] = tokens[++i];
            else
                result[token[2..]] = "";
        }
        return result;
    }

    /// <summary>
    /// The canonical folder spelling (<see cref="HmiPathIdentity.Normalize"/>): full, no trailing separator, 8.3 short
    /// names expanded (the IDE may pass C:\Users\EXAMPL~1\... while the caller has C:\Users\ExampleUser\...) and
    /// junctions, symlinks and subst drives resolved to the final path.
    /// </summary>
    internal static string NormalizeDirectory(string path) => HmiPathIdentity.Normalize(path);

    /// <summary>
    /// True when a server's --storageDir is the project folder. The canonical spellings are compared first; when they
    /// differ, the file identity decides, so a project reached through \\localhost\c$\... or a mapped network drive
    /// still finds the IDE's server. Without this an open project looked closed (Mode=Files) and an agent would have
    /// edited files under the IDE.
    /// </summary>
    internal static bool IsSameDirectory(string storageDir, string normalizedTarget, (uint, ulong)? targetId)
    {
        if (string.Equals(NormalizeDirectory(storageDir), normalizedTarget, StringComparison.OrdinalIgnoreCase))
            return true;
        return targetId is { } expected && HmiPathIdentity.TryGetFileId(storageDir, out var id) && id == expected;
    }

    private sealed record ProcessInfo(int ProcessId, int? ParentProcessId, string? CommandLine, string? ExecutablePath, DateTime? CreationDate);

    private sealed record ParentInfo(string? Name);

    [SupportedOSPlatform("windows")]
    private static List<ProcessInfo> ServerProcesses()
    {
        var result = new List<ProcessInfo>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT ProcessId, ParentProcessId, CommandLine, ExecutablePath, CreationDate FROM Win32_Process WHERE Name = '{ServerProcess}'");
            using var collection = searcher.Get();
            foreach (var item in collection.Cast<ManagementObject>())
            {
                using (item)
                {
                    result.Add(new ProcessInfo(
                        Convert.ToInt32(item["ProcessId"], CultureInfo.InvariantCulture),
                        item["ParentProcessId"] is { } ppid ? Convert.ToInt32(ppid, CultureInfo.InvariantCulture) : null,
                        item["CommandLine"] as string,
                        item["ExecutablePath"] as string,
                        CreationDate(item["CreationDate"])));
                }
            }
        }
        catch (Exception e) when (e is ManagementException or COMException or UnauthorizedAccessException) { }
        return result;
    }

    /// <summary>
    /// The parent process, if it still exists. Windows reuses process ids, so a "parent" started after the child is a
    /// different process and counts as gone.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static ParentInfo? ParentOf(int parentId, DateTime? childCreated)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT Name, CreationDate FROM Win32_Process WHERE ProcessId = {parentId.ToString(CultureInfo.InvariantCulture)}");
            using var collection = searcher.Get();
            foreach (var item in collection.Cast<ManagementObject>())
            {
                using (item)
                {
                    var created = CreationDate(item["CreationDate"]);
                    if (created is not null && childCreated is not null && created > childCreated)
                        return null;
                    return new ParentInfo(item["Name"] as string);
                }
            }
        }
        catch (Exception e) when (e is ManagementException or COMException or UnauthorizedAccessException) { }
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static DateTime? CreationDate(object? value)
    {
        if (value is not string text)
            return null;
        try { return ManagementDateTimeConverter.ToDateTime(text).ToUniversalTime(); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    // ---- TCP listener table (iphlpapi GetExtendedTcpTable) ----

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int addressFamily, int tableClass, uint reserved);

    /// <summary>(owning PID, local port) of every listening TCP socket, IPv4 and IPv6.</summary>
    internal static HashSet<(int Pid, int Port)> ListeningPorts()
    {
        var result = new HashSet<(int, int)>();
        if (!OperatingSystem.IsWindows())
            return result;
        // MIB_TCPROW_OWNER_PID: state, localAddr, localPort, remoteAddr, remotePort, pid (6 x DWORD).
        // MIB_TCP6ROW_OWNER_PID: localAddr[16], localScopeId, localPort, remoteAddr[16], remoteScopeId, remotePort, state, pid.
        ReadTable(AfInet, rowSize: 24, portOffset: 8, pidOffset: 20, result);
        ReadTable(AfInet6, rowSize: 56, portOffset: 20, pidOffset: 52, result);
        return result;
    }

    private static void ReadTable(int family, int rowSize, int portOffset, int pidOffset, HashSet<(int, int)> result)
    {
        var size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TcpTableOwnerPidListener, 0);
        for (var attempt = 0; attempt < 3 && size > 0; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = GetExtendedTcpTable(buffer, ref size, false, family, TcpTableOwnerPidListener, 0);
                if (status == 122) // ERROR_INSUFFICIENT_BUFFER: the table grew, retry with the new size
                    continue;
                if (status != 0)
                    return;
                var count = Marshal.ReadInt32(buffer);
                for (var i = 0; i < count; i++)
                {
                    var row = buffer + 4 + i * rowSize;
                    var rawPort = (uint)Marshal.ReadInt32(row + portOffset);
                    var port = (int)(((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF)); // network byte order, low 16 bits
                    var pid = Marshal.ReadInt32(row + pidOffset);
                    result.Add((pid, port));
                }
                return;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }
}
