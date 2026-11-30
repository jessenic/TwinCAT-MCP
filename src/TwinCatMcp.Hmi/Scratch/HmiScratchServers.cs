using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using TwinCatMcp.Hmi.Project;

namespace TwinCatMcp.Hmi.Scratch;

/// <summary>The standalone scratch server is not licensed on this machine (HTTP 460 License Expired).</summary>
/// <param name="Endpoint">The loopback endpoint the stopped server listened on.</param>
/// <param name="ProcessId">The PID of the server this MCP started and stopped.</param>
public sealed class HmiScratchLicenseException(string message, string? endpoint = null, int? processId = null) : InvalidOperationException(message)
{
    /// <summary>The loopback endpoint the stopped server listened on.</summary>
    public string? Endpoint { get; } = endpoint;

    /// <summary>The PID of the server this MCP started and stopped.</summary>
    public int? ProcessId { get; } = processId;
}

/// <summary>A scratch server this MCP started.</summary>
/// <param name="InJob">
/// The server runs in this MCP's kill-on-close job, so it ends with the MCP even after a crash. False when Windows
/// refused the job (for example inside a job that forbids nesting): then it ends only with stop_hmi_scratch_server
/// or the MCP's orderly shutdown.
/// </param>
public sealed record HmiScratchServerInfo(string Id, int ProcessId, string Endpoint, int Port, int ForceAuthPort, DateTime StartedUtc, bool Listening, bool InJob = true);

/// <summary>
/// The engineering servers this MCP starts for scratch copies. Each server runs in a Windows job object that kills
/// it (and any process it starts) when the job closes, so the servers end with a stop, with the MCP's shutdown
/// (<see cref="DisposeAsync"/>) and with the MCP process itself if it crashes. Only processes started here are ever
/// stopped: a stop names its server by the PID this class recorded, never by name or command line. Standard input,
/// output and error are redirected (the MCP speaks over its own stdio) and the output is kept in a small ring
/// buffer for diagnostics.
/// </summary>
public sealed class HmiScratchServers : IAsyncDisposable
{
    private sealed class Running(string id, Process process, SafeFileHandle? job, HmiScratchServerCommand command, DateTime startedUtc)
    {
        public string Id { get; } = id;
        public Process Process { get; } = process;
        public SafeFileHandle? Job { get; } = job;
        public HmiScratchServerCommand Command { get; } = command;
        public DateTime StartedUtc { get; } = startedUtc;
        public ConcurrentQueue<string> Output { get; } = new();
    }

    private readonly ConcurrentDictionary<string, Running> _running = new(StringComparer.OrdinalIgnoreCase);

    public HmiScratchServers(HmiScratchStore? store = null) => Store = store ?? new HmiScratchStore();

    public HmiScratchStore Store { get; }

    /// <summary>True when this MCP runs a server for the id.</summary>
    public bool IsRunning(string id) => _running.TryGetValue(id, out var r) && !r.Process.HasExited;

    public int? ProcessIdOf(string id) => _running.TryGetValue(id, out var r) && !r.Process.HasExited ? r.Process.Id : null;

    /// <summary>
    /// Starts TcHmiSrv for the copy on free loopback ports and waits until GET / answers. Refuses when any
    /// engineering server already serves the copy's folder.
    /// </summary>
    public async Task<HmiScratchServerInfo> StartAsync(HmiScratchManifest manifest, TimeSpan timeout, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Scratch servers need Windows (TcHmiSrv.exe).");
        if (IsRunning(manifest.Id))
            throw new InvalidOperationException($"Scratch '{manifest.Id}' already has a server (process {ProcessIdOf(manifest.Id)}).");
        var served = HmiEngineeringServerLocator.Find(manifest.ProjectDirectory).Where(s => s.Listening || s.ParentAlive).ToList();
        if (served.Count > 0)
            throw new InvalidOperationException($"'{manifest.ProjectDirectory}' is already served by TcHmiSrv process {string.Join(", ", served.Select(s => s.ProcessId))}; a second server on the same storage folder is refused.");

        var package = HmiScratchServerCommands.ServerPackageDirectory(manifest.ProjectDirectory);
        var workingDirectory = Path.Combine(manifest.CopyRoot, ".engineering_servers", Path.GetFileName(manifest.ProjectDirectory));
        Directory.CreateDirectory(workingDirectory);
        var taken = new List<int>();
        var port = HmiScratchServerCommands.FreePort(taken);
        taken.Add(port);
        var authPort = HmiScratchServerCommands.FreePort(taken);
        var command = HmiScratchServerCommands.Build(package, manifest.ProjectDirectory, workingDirectory, port, authPort);
        if (!File.Exists(command.Executable))
            throw new InvalidOperationException($"TcHmiSrv.exe is missing from the copied server package ({command.Executable}).");

        var info = new ProcessStartInfo(command.Executable, command.Arguments)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var job = CreateKillOnCloseJob();
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        if (!process.Start())
            throw new InvalidOperationException("TcHmiSrv.exe did not start.");
        var started = DateTime.UtcNow;
        if (job is not null && !AssignProcessToJobObject(job, process.Handle))
        {
            job.Dispose();
            job = null;
        }
        // Record the PID at once, not only once the server answers: if this MCP dies during the wait, a later
        // stop_hmi_scratch_server can still find and end exactly this process.
        Store.Save(manifest with { ServerProcessId = process.Id, ServerStartedUtc = started, OwnerProcessId = Environment.ProcessId });
        var running = new Running(manifest.Id, process, job, command, started);
        process.OutputDataReceived += (_, e) => Keep(running, e.Data);
        process.ErrorDataReceived += (_, e) => Keep(running, e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.StandardInput.Close();
        _running[manifest.Id] = running;

        var status = await WaitListeningAsync(running, timeout, ct);
        if (status == LicenseExpiredStatus)
        {
            var stoppedPid = process.Id; // read before the stop disposes the Process
            await StopAsync(manifest.Id, CancellationToken.None);
            throw new HmiScratchLicenseException(
                "The scratch server started but answers every request with HTTP 460 (License Expired): a TcHmiSrv that no XAE started runs as a " +
                "runtime server and needs a TF2000 server license (or an active trial) on this machine; the engineering server XAE starts is licensed " +
                "through the IDE. It was stopped.", command.Endpoint, stoppedPid);
        }
        var listening = status is not null;
        if (!listening)
        {
            var exited = process.HasExited ? $"exited with code {process.ExitCode}" : $"did not answer on {command.Endpoint} within {timeout.TotalSeconds:0} s";
            var tail = string.Join(" | ", running.Output.TakeLast(8));
            await StopAsync(manifest.Id, CancellationToken.None);
            throw new InvalidOperationException($"The scratch server {exited}; it was stopped.{(tail.Length > 0 ? " Last output: " + tail : "")}");
        }
        Store.Save(manifest with
        {
            ServerProcessId = process.Id,
            ServerStartedUtc = started,
            Endpoint = command.Endpoint,
            Port = port,
            ForceAuthPort = authPort,
            OwnerProcessId = Environment.ProcessId,
        });
        return new HmiScratchServerInfo(manifest.Id, process.Id, command.Endpoint, port, authPort, started, true, InJob: job is not null);
    }

    /// <summary>Recent server output lines (secret-looking lines left out).</summary>
    public IReadOnlyList<string> OutputOf(string id) => _running.TryGetValue(id, out var r) ? r.Output.ToList() : [];

    /// <summary>
    /// Stops the server this MCP started for the id: closes its job (which ends the server and anything it started),
    /// else kills the recorded process by PID, then waits for it to exit. Returns the PIDs that were running (empty
    /// when no server of this MCP runs for the id).
    /// </summary>
    public async Task<IReadOnlyList<int>> StopAsync(string id, CancellationToken ct)
    {
        if (!_running.TryRemove(id, out var running))
            return [];
        var pids = new List<int>();
        try
        {
            if (!running.Process.HasExited)
                pids.Add(running.Process.Id);
        }
        catch (InvalidOperationException) { }
        if (running.Job is { IsInvalid: false } job)
        {
            TerminateJobObject(job, 1);
            job.Dispose();
        }
        try
        {
            if (!running.Process.HasExited)
                running.Process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(15));
        try { await running.Process.WaitForExitAsync(wait.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        running.Process.Dispose();
        return pids;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _running.Keys.ToList())
        {
            try { await StopAsync(id, CancellationToken.None); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException) { }
        }
    }

    private static void Keep(Running running, string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        if (HmiServerConfigReader.SecretMarkers.Any(m => line.Contains(m, StringComparison.OrdinalIgnoreCase)))
            return;
        running.Output.Enqueue(line.Length > 300 ? line[..300] : line);
        while (running.Output.Count > 50)
            running.Output.TryDequeue(out _);
    }

    /// <summary>The HTTP status TcHmiSrv answers with when it has no license to serve (verified: every request, "License Expired").</summary>
    public const int LicenseExpiredStatus = 460;

    /// <summary>The status of GET / once the server answers, or null when it exited or did not answer in time.</summary>
    private static async Task<int?> WaitListeningAsync(Running running, TimeSpan timeout, CancellationToken ct)
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(3) };
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (running.Process.HasExited)
                return null;
            try
            {
                using var response = await http.GetAsync(running.Command.Endpoint + "/", HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)response.StatusCode < 500)
                    return (int)response.StatusCode;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { }
            await Task.Delay(500, ct);
        }
        return null;
    }

    // --- job object ---------------------------------------------------------------------------------------------

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformationStruct
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobObjectExtendedLimitInformationStruct info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    private static SafeFileHandle? CreateKillOnCloseJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid)
            return null;
        var info = new JobObjectExtendedLimitInformationStruct
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = JobObjectLimitKillOnJobClose },
        };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf<JobObjectExtendedLimitInformationStruct>()))
        {
            job.Dispose();
            return null;
        }
        return job;
    }
}
