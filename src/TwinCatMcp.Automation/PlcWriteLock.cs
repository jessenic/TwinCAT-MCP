using System.Security.Cryptography;
using System.Text;

namespace TwinCatMcp.Automation;

/// <summary>
/// One named mutex per solution path, so two server processes cannot interleave PLC writes, deletes or restores on
/// the same solution (plan section 2, step 2). The mutex is owned by the thread that takes it: take and release it
/// on the same thread (the IDE's STA thread). The same thread may take it again; each take is released once.
/// </summary>
public static class PlcWriteLock
{
    /// <summary>How long a write waits for another process before it is refused.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The mutex name for a solution: the same for every spelling of the path that Path.GetFullPath makes equal.</summary>
    public static string MutexName(string solutionPath, bool global = true)
    {
        var normalized = Path.GetFullPath(solutionPath).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..32];
        return (global ? @"Global\" : @"Local\") + "TwinCatMcp.PlcWrite." + hash;
    }

    /// <summary>
    /// Takes the solution's mutex. Null when another process holds it for longer than <paramref name="timeout"/>.
    /// A mutex left by a process that ended is taken (its write may be incomplete; <paramref name="abandoned"/> says so).
    /// </summary>
    public static IDisposable? TryAcquire(string solutionPath, TimeSpan timeout, out bool abandoned)
        => TryAcquire(solutionPath, timeout, out abandoned, out _);

    /// <summary>Opens the named mutex; replaced in tests to simulate a mutex this process may not open.</summary>
    internal static Func<string, Mutex> OpenMutex { get; set; } = name => new Mutex(initiallyOwned: false, name);

    /// <summary>
    /// Takes the solution's mutex, as above. Null with <paramref name="refusal"/> set when the mutex exists but this
    /// process may not open it: another server created it with other rights (for example one run as administrator).
    /// The lock is never taken under another name then, because the two servers would not exclude each other.
    /// </summary>
    public static IDisposable? TryAcquire(string solutionPath, TimeSpan timeout, out bool abandoned, out string? refusal)
    {
        abandoned = false;
        refusal = null;
        Mutex mutex;
        try { mutex = OpenMutex(MutexName(solutionPath, global: true)); }
        catch (UnauthorizedAccessException)
        {
            refusal = "Another TwinCAT MCP server process with other rights (for example one run as administrator) holds the write lock of this solution, " +
                      "and this process may not open it. Run the servers with the same rights, or close the other one. Nothing was written.";
            return null;
        }

        try
        {
            if (!mutex.WaitOne(timeout))
            {
                mutex.Dispose();
                return null;
            }
        }
        catch (AbandonedMutexException)
        {
            abandoned = true;
        }
        return new Held(mutex);
    }

    private sealed class Held(Mutex mutex) : IDisposable
    {
        private Mutex? _mutex = mutex;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _mutex, null) is not { } held)
                return;
            try { held.ReleaseMutex(); }
            catch (ApplicationException) { /* released on another thread or already released */ }
            held.Dispose();
        }
    }
}
