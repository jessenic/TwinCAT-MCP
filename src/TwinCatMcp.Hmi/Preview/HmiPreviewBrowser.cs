using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TwinCatMcp.Hmi.Preview;

/// <summary>
/// A pooled headless Edge (or Chrome) for HMI previews. Made to live as a singleton in the MCP server: the browser
/// starts on the first preview, keeps one warm page per (server origin, viewport) so a repeated screenshot costs a
/// navigation rather than a browser start, closes pages unused for <see cref="HmiPreviewBrowserOptions.PageIdleTimeout"/>
/// and closes the browser with its last page.
/// </summary>
/// <remarks>
/// <para>The browser runs with its own profile under <c>%LOCALAPPDATA%\TwinCatMcp\hmi-edge\&lt;pid&gt;-&lt;n&gt;</c>, never
/// the user's, with <c>--remote-debugging-port=0</c> (the port it picks is read from DevToolsActivePort, so no
/// fixed port can collide or be guessed) and a dead proxy for every non-loopback host as a second line behind the
/// per-page Fetch rule (it also covers WebSockets and workers, which Fetch does not see).</para>
/// <para>Only processes this instance started are ever stopped: the browser's own process tree, a Windows job that
/// kills the tree if the server itself dies, and as a last resort processes whose command line names this
/// instance's profile folder.</para>
/// <para>Thread-safe: concurrent tool calls get different pages or wait for the same one; a page is driven by one
/// lease at a time.</para>
/// </remarks>
public sealed class HmiPreviewBrowser : IAsyncDisposable
{
    private static int s_instanceCounter;

    private readonly HmiPreviewBrowserOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<PageKey, PageEntry> _pages = [];
    private readonly Timer _sweepTimer;
    private readonly int _instanceNumber = Interlocked.Increment(ref s_instanceCounter);
    private BrowserInstance? _browser;
    private int _launchCount;
    private int _sweeping;
    private volatile bool _disposed;

    private readonly record struct PageKey(string Origin, PreviewViewport Viewport);

    private sealed class PageEntry(HmiPreviewPage page)
    {
        public HmiPreviewPage Page { get; } = page;
        public SemaphoreSlim Lock { get; } = new(1, 1);
        public int Users;
        public long LastUsedTicks = Environment.TickCount64;
    }

    private sealed record BrowserInstance(
        Process Process,
        CdpConnection Connection,
        string UserDataDir,
        SafeFileHandle? Job,
        string ExecutablePath,
        TimeSpan StartTime);

    public HmiPreviewBrowser(HmiPreviewBrowserOptions? options = null)
    {
        _options = options ?? new HmiPreviewBrowserOptions();
        _sweepTimer = new Timer(_ => _ = SweepAsync(), null, _options.SweepInterval, _options.SweepInterval);
    }

    /// <summary>True while a browser process is running.</summary>
    public bool IsRunning => _browser is { } b && !b.Connection.IsClosed && !HasExited(b.Process);

    /// <summary>Number of pooled pages.</summary>
    public int PageCount
    {
        get
        {
            lock (_pages)
                return _pages.Count;
        }
    }

    /// <summary>Process id of the running browser, or null.</summary>
    public int? BrowserProcessId => _browser?.Process.Id;

    /// <summary>Profile folder of the running browser, or null.</summary>
    public string? UserDataDir => _browser?.UserDataDir;

    /// <summary>The executable of the running browser, or null.</summary>
    public string? ExecutablePath => _browser?.ExecutablePath;

    /// <summary>How long the last cold start took (process start until DevTools connected).</summary>
    public TimeSpan? LastLaunchDuration => _browser?.StartTime;

    /// <summary>True when the running browser is in a kill-on-close job (it dies with this process).</summary>
    internal bool HasKillOnCloseJob => _browser?.Job is { IsInvalid: false };

    /// <summary>The DevTools connection of the running browser (tests and diagnostics).</summary>
    internal CdpConnection? Connection => _browser?.Connection;

    /// <summary>
    /// The browser to use: <paramref name="configuredPath"/> when given (null if it does not exist), else Edge in
    /// Program Files (x86) or Program Files, else Chrome. Null when none is installed.
    /// </summary>
    public static string? LocateBrowser(string? configuredPath = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
            return File.Exists(configuredPath) ? Path.GetFullPath(configuredPath) : null;

        var candidates = new List<string>();
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                 })
        {
            if (!string.IsNullOrEmpty(root))
                candidates.Add(Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe"));
        }
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                 })
        {
            if (!string.IsNullOrEmpty(root))
                candidates.Add(Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe"));
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Leases the warm page for <paramref name="url"/>'s origin and <paramref name="viewport"/>, starting the
    /// browser or opening the page when needed. The lease is exclusive: another call for the same page waits until
    /// this one is disposed. On each lease the page's init scripts are cleared and its viewport restored, so one
    /// tool call never inherits another's guard or size.
    /// </summary>
    public async Task<HmiPreviewLease> AcquirePageAsync(string url, PreviewViewport viewport, CancellationToken cancellationToken = default)
    {
        var origin = PreviewNetworkPolicy.GetPageOrigin(url);
        viewport.Validate();
        var key = new PageKey(origin, viewport);

        for (var attempt = 0; ; attempt++)
        {
            var entry = await GetOrCreateEntryAsync(key, cancellationToken).ConfigureAwait(false);
            try
            {
                await entry.Lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                Interlocked.Decrement(ref entry.Users);
                throw;
            }

            try
            {
                await entry.Page.PrepareForLeaseAsync(viewport, cancellationToken).ConfigureAwait(false);
                return new HmiPreviewLease(this, entry, entry.Page);
            }
            catch (Exception ex) when (attempt == 0 && ex is CdpException or TimeoutException && !cancellationToken.IsCancellationRequested)
            {
                // The page (or the whole browser) died between calls; drop it and try once more from scratch.
                entry.Page.MarkBroken(ex.Message);
                Release(entry);
            }
            catch
            {
                Release(entry);
                throw;
            }
        }
    }

    private async Task<PageEntry> GetOrCreateEntryAsync(PageKey key, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var browser = await EnsureBrowserAsync(cancellationToken).ConfigureAwait(false);

            PageEntry? entry;
            lock (_pages)
                _pages.TryGetValue(key, out entry);
            if (entry is not null && entry.Page.IsBroken && Volatile.Read(ref entry.Users) == 0)
            {
                await RemovePageAsync(key, entry).ConfigureAwait(false);
                entry = null;
            }
            if (entry is null)
            {
                await EvictForRoomAsync().ConfigureAwait(false);
                var page = await HmiPreviewPage.CreateAsync(browser.Connection, key.Origin, key.Viewport, _options, cancellationToken).ConfigureAwait(false);
                entry = new PageEntry(page);
                lock (_pages)
                    _pages[key] = entry;
            }
            Interlocked.Increment(ref entry.Users);
            return entry;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal void Release(object entryObject)
    {
        var entry = (PageEntry)entryObject;
        Volatile.Write(ref entry.LastUsedTicks, Environment.TickCount64);
        entry.Lock.Release();
        Interlocked.Decrement(ref entry.Users);
    }

    /// <summary>
    /// Closes pages idle longer than the timeout (and broken ones), then the browser when no page is left. Runs on
    /// the sweep timer; internal so tests can run it at once.
    /// </summary>
    internal async Task SweepAsync()
    {
        if (_disposed || Interlocked.Exchange(ref _sweeping, 1) == 1)
            return;
        try
        {
            if (!await _gate.WaitAsync(0).ConfigureAwait(false))
                return; // A launch or lease is in progress; try on the next tick.
            try
            {
                if (_disposed)
                    return;
                var now = Environment.TickCount64;
                List<KeyValuePair<PageKey, PageEntry>> expired;
                lock (_pages)
                {
                    expired = _pages.Where(p => Volatile.Read(ref p.Value.Users) == 0
                                                && (p.Value.Page.IsBroken
                                                    || now - Volatile.Read(ref p.Value.LastUsedTicks) >= _options.PageIdleTimeout.TotalMilliseconds))
                        .ToList();
                }
                foreach (var (key, entry) in expired)
                    await RemovePageAsync(key, entry).ConfigureAwait(false);

                bool empty;
                lock (_pages)
                    empty = _pages.Count == 0;
                if (empty && _browser is not null)
                    await ShutdownBrowserAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch
        {
            // A sweep must never take the server down; the next tick tries again.
        }
        finally
        {
            Volatile.Write(ref _sweeping, 0);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await _sweepTimer.DisposeAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await ShutdownBrowserAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---- browser lifecycle (callers hold _gate) ----

    private async Task<BrowserInstance> EnsureBrowserAsync(CancellationToken cancellationToken)
    {
        if (_browser is { } running && !running.Connection.IsClosed && !HasExited(running.Process))
            return running;
        if (_browser is not null)
            await ShutdownBrowserAsync().ConfigureAwait(false);
        _browser = await LaunchAsync(cancellationToken).ConfigureAwait(false);
        return _browser;
    }

    private async Task<BrowserInstance> LaunchAsync(CancellationToken cancellationToken)
    {
        var executable = LocateBrowser(_options.BrowserPath) ?? throw new PreviewBrowserNotFoundException(
            _options.BrowserPath is { } configured
                ? $"The configured preview browser '{configured}' does not exist."
                : "No Microsoft Edge or Google Chrome was found for HMI previews (looked in Program Files and Program Files (x86)).");

        var root = _options.ResolveUserDataRoot();
        Directory.CreateDirectory(root);
        DeleteStaleProfiles(root);
        var userDataDir = Path.Combine(root, string.Create(CultureInfo.InvariantCulture,
            $"{Environment.ProcessId}-{_instanceNumber}-{Interlocked.Increment(ref _launchCount)}"));
        TryDeleteDirectory(userDataDir);
        Directory.CreateDirectory(userDataDir);
        WriteProfilePreferences(userDataDir);

        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            // The MCP server talks JSON-RPC on stdout; the browser's own output must never reach it.
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var argument in BuildArguments(userDataDir))
            startInfo.ArgumentList.Add(argument);

        var stopwatch = Stopwatch.StartNew();
        var stderr = new BoundedLog(20);
        var process = new Process { StartInfo = startInfo };
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, e) => stderr.Add(e.Data);
        process.Start();
        var job = TryCreateKillOnCloseJob(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        CdpConnection? connection = null;
        try
        {
            var endpoint = await WaitForDevToolsEndpointAsync(process, userDataDir, stderr, cancellationToken).ConfigureAwait(false);
            connection = await CdpConnection.ConnectAsync(endpoint, _options.LaunchTimeout, cancellationToken).ConfigureAwait(false);
            connection.SubscribeAnySession("Target.detachedFromTarget", e => MarkPage(e, "the target detached"));
            connection.Subscribe("Target.targetDestroyed", null, e => MarkPage(e, "the target was closed"));
            connection.Subscribe("Target.targetCrashed", null, e => MarkPage(e, "the page crashed"));
            // targetDestroyed and targetCrashed are only sent with discovery on.
            await connection.SendAsync("Target.setDiscoverTargets", new { discover = true }, timeout: TimeSpan.FromSeconds(10), cancellationToken: cancellationToken).ConfigureAwait(false);
            // A page (or a link the framework follows) can start a download; the preview never writes files for it.
            await connection.SendAsync("Browser.setDownloadBehavior", new { behavior = "deny" }, timeout: TimeSpan.FromSeconds(10), cancellationToken: cancellationToken).ConfigureAwait(false);
            return new BrowserInstance(process, connection, userDataDir, job, executable, stopwatch.Elapsed);
        }
        catch
        {
            if (connection is not null)
                await connection.DisposeAsync().ConfigureAwait(false);
            await KillAsync(process, job, userDataDir, executable).ConfigureAwait(false);
            throw;
        }
    }

    private static IEnumerable<string> BuildArguments(string userDataDir) =>
    [
        "--headless=new",
        "--remote-debugging-port=0",
        "--remote-debugging-address=127.0.0.1",
        $"--user-data-dir={userDataDir}",
        "--no-first-run",
        "--no-default-browser-check",
        "--disable-extensions",
        "--disable-sync",
        "--disable-background-networking",
        "--disable-component-update",
        "--disable-default-apps",
        "--disable-domain-reliability",
        "--disable-client-side-phishing-detection",
        "--disable-features=Translate,OptimizationHints,MediaRouter,EdgeCollections,msEdgeShopping,msImplicitSignin,AutofillServerCommunication",
        "--metrics-recording-only",
        "--no-pings",
        "--mute-audio",
        "--hide-scrollbars",
        // Every host but loopback goes to a proxy that is not there. Chrome always bypasses proxies for
        // localhost, 127.0.0.1 and ::1, so loopback works; anything else (including WebSockets and worker
        // requests, which CDP Fetch on the page does not see) fails before it leaves the machine.
        "--proxy-server=http://127.0.0.1:9",
        // WebRTC is limited to the proxy by the profile preferences (see WriteProfilePreferences).
        "about:blank",
    ];

    /// <summary>
    /// Seeds the fresh profile's preferences. WebRTC sends UDP (STUN and peer traffic) past both CDP Fetch and the
    /// proxy; "disable_non_proxied_udp" lets it use only the proxy, which leaves it nowhere to go. The command-line
    /// switch for this is ignored by Edge, the profile preference is not.
    /// </summary>
    private static void WriteProfilePreferences(string userDataDir)
    {
        var defaultProfile = Path.Combine(userDataDir, "Default");
        Directory.CreateDirectory(defaultProfile);
        File.WriteAllText(Path.Combine(defaultProfile, "Preferences"), """
            {"webrtc":{"ip_handling_policy":"disable_non_proxied_udp","multiple_routes_enabled":false,"nonproxied_udp_enabled":false}}
            """);
    }

    private async Task<Uri> WaitForDevToolsEndpointAsync(Process process, string userDataDir, BoundedLog stderr, CancellationToken cancellationToken)
    {
        var portFile = Path.Combine(userDataDir, "DevToolsActivePort");
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < _options.LaunchTimeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (HasExited(process))
                throw new InvalidOperationException(
                    $"The preview browser exited during start (code {SafeExitCode(process)}). {stderr}".TrimEnd());
            try
            {
                if (File.Exists(portFile))
                {
                    var lines = await File.ReadAllLinesAsync(portFile, cancellationToken).ConfigureAwait(false);
                    if (lines.Length >= 2 && int.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                        && port > 0 && lines[1].StartsWith("/devtools/browser/", StringComparison.Ordinal))
                    {
                        return new Uri(string.Create(CultureInfo.InvariantCulture, $"ws://127.0.0.1:{port}{lines[1].Trim()}"));
                    }
                }
            }
            catch (IOException)
            {
                // Written while we read; try again.
            }
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"The preview browser did not open its DevTools port within {_options.LaunchTimeout.TotalSeconds:0} s. {stderr}".TrimEnd());
    }

    private void MarkPage(CdpEvent e, string reason)
    {
        var targetId = e.Params.ValueKind == System.Text.Json.JsonValueKind.Object && e.Params.TryGetProperty("targetId", out var t) ? t.GetString() : null;
        var sessionId = e.Params.ValueKind == System.Text.Json.JsonValueKind.Object && e.Params.TryGetProperty("sessionId", out var s) ? s.GetString() : null;
        lock (_pages)
        {
            foreach (var entry in _pages.Values)
            {
                if ((targetId is not null && entry.Page.TargetId == targetId) || (sessionId is not null && entry.Page.SessionId == sessionId))
                    entry.Page.MarkBroken(reason);
            }
        }
    }

    private async Task EvictForRoomAsync()
    {
        while (true)
        {
            KeyValuePair<PageKey, PageEntry> oldest;
            lock (_pages)
            {
                if (_pages.Count < Math.Max(1, _options.MaxPages))
                    return;
                oldest = _pages.Where(p => Volatile.Read(ref p.Value.Users) == 0)
                    .OrderBy(p => Volatile.Read(ref p.Value.LastUsedTicks))
                    .FirstOrDefault();
            }
            if (oldest.Value is null)
                return; // Every page is in use; go over the cap rather than wait.
            await RemovePageAsync(oldest.Key, oldest.Value).ConfigureAwait(false);
        }
    }

    private async Task RemovePageAsync(PageKey key, PageEntry entry)
    {
        lock (_pages)
        {
            if (_pages.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                _pages.Remove(key);
        }
        await entry.Page.CloseAsync().ConfigureAwait(false);
    }

    private async Task ShutdownBrowserAsync()
    {
        var browser = _browser;
        _browser = null;
        PageEntry[] entries;
        lock (_pages)
        {
            entries = _pages.Values.ToArray();
            _pages.Clear();
        }
        foreach (var entry in entries)
            entry.Page.MarkBroken("the preview browser was closed");
        if (browser is null)
            return;

        if (!browser.Connection.IsClosed)
        {
            try
            {
                await browser.Connection.SendAsync("Browser.close", timeout: TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // The kill below covers a browser that does not close itself.
            }
        }
        await browser.Connection.DisposeAsync().ConfigureAwait(false);
        await KillAsync(browser.Process, browser.Job, browser.UserDataDir, browser.ExecutablePath).ConfigureAwait(false);
    }

    private static async Task KillAsync(Process process, SafeFileHandle? job, string userDataDir, string executable)
    {
        try
        {
            if (!HasExited(process))
            {
                using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
            if (!HasExited(process))
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }

        // Closing the job ends anything of this tree that is still in it (children of a parent that already exited).
        job?.Dispose();
        KillProcessesUsingProfile(userDataDir, Path.GetFileName(executable));
        process.Dispose();

        for (var i = 0; i < 20 && Directory.Exists(userDataDir); i++)
        {
            if (TryDeleteDirectory(userDataDir))
                break;
            await Task.Delay(100).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Last resort: stop browser processes whose command line names this instance's profile folder. The folder is
    /// unique to this instance, so this can only ever hit processes it started.
    /// </summary>
    private static void KillProcessesUsingProfile(string userDataDir, string executableName)
    {
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            var marker = "--user-data-dir=" + userDataDir;
            // The configured browser may not be called msedge.exe or chrome.exe; its children carry its own name.
            var name = executableName.Replace("\\", "", StringComparison.Ordinal).Replace("'", "", StringComparison.Ordinal);
            using var searcher = new ManagementObjectSearcher(
                $"SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'msedge.exe' OR Name = 'chrome.exe' OR Name = '{name}'");
            using var collection = searcher.Get();
            foreach (var item in collection.Cast<ManagementObject>())
            {
                using (item)
                {
                    if (item["CommandLine"] is not string commandLine
                        || !commandLine.Contains(marker, StringComparison.OrdinalIgnoreCase))
                        continue;
                    // Guard against a sibling folder whose name starts with ours (…\1-2-1 vs …\1-2-10).
                    var end = commandLine.IndexOf(marker, StringComparison.OrdinalIgnoreCase) + marker.Length;
                    if (end < commandLine.Length && commandLine[end] is not (' ' or '"'))
                        continue;
                    try
                    {
                        using var straggler = Process.GetProcessById(Convert.ToInt32(item["ProcessId"], CultureInfo.InvariantCulture));
                        straggler.Kill(entireProcessTree: true);
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Removes profile folders left by server processes that no longer run (a crash skips cleanup). Only folders
    /// named exactly like ours (<c>&lt;pid&gt;-&lt;instance&gt;-&lt;launch&gt;</c>) are touched, so a
    /// <see cref="HmiPreviewBrowserOptions.UserDataRoot"/> pointed at a shared folder cannot lose anything else.
    /// </summary>
    private static void DeleteStaleProfiles(string root)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(dir);
                var parts = name.Split('-');
                if (parts.Length != 3
                    || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                    || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                    || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    continue;
                // A reparse point (junction) could lead out of the root; a recursive delete must never follow one.
                if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                if (pid == Environment.ProcessId || IsProcessRunning(pid))
                    continue;
                TryDeleteDirectory(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsProcessRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception)
        {
            return true; // Cannot tell (access denied): leave its folder alone.
        }
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static string SafeExitCode(Process process)
    {
        try
        {
            return process.ExitCode.ToString(CultureInfo.InvariantCulture);
        }
        catch (InvalidOperationException)
        {
            return "?";
        }
    }

    private sealed class BoundedLog(int capacity)
    {
        private readonly Queue<string> _lines = new();

        public void Add(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;
            lock (_lines)
            {
                _lines.Enqueue(line);
                while (_lines.Count > capacity)
                    _lines.Dequeue();
            }
        }

        public override string ToString()
        {
            lock (_lines)
                return _lines.Count == 0 ? "" : "Browser output: " + string.Join(" | ", _lines);
        }
    }

    // ---- Windows job object: the browser tree dies with this process even if Dispose never runs ----

    private static SafeFileHandle? TryCreateKillOnCloseJob(Process process)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid)
        {
            job.Dispose();
            return null;
        }
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JobObjectLimitKillOnJobClose },
        };
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, (uint)size)
            || !AssignProcessToJobObject(job, process.Handle))
        {
            job.Dispose();
            return null;
        }
        return job;
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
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
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr securityAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
}

/// <summary>
/// Exclusive use of a pooled <see cref="HmiPreviewPage"/>. Dispose it to hand the page back warm; until then other
/// callers for the same origin and viewport wait.
/// </summary>
public sealed class HmiPreviewLease : IAsyncDisposable
{
    private readonly HmiPreviewBrowser _owner;
    private readonly object _entry;
    private int _released;

    internal HmiPreviewLease(HmiPreviewBrowser owner, object entry, HmiPreviewPage page)
    {
        _owner = owner;
        _entry = entry;
        Page = page;
    }

    public HmiPreviewPage Page { get; }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
            _owner.Release(_entry);
        return ValueTask.CompletedTask;
    }
}
