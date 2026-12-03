using System.Runtime.InteropServices;
using System.Text;

namespace TwinCatMcp.Automation.Hmi;

/// <summary>A modal window an XAE Shell shows, read without touching it.</summary>
public sealed record HmiIdeDialog(string Title, string Text, IReadOnlyList<string> Buttons)
{
    public override string ToString() => $"'{Title}': {Text}" + (Buttons.Count > 0 ? $" [{string.Join(" | ", Buttons)}]" : "");
}

/// <summary>
/// Finds modal dialogs of an XAE Shell process. TE2000's automation calls can raise modal prompts that SuppressUI
/// does not silence (e.g. "A file with the same name … already exists. Do you want to overwrite it?" when adding an
/// item over an existing file, or "The file has unsaved changes inside this editor and has been changed externally"
/// when a dirty tab's file changes on disk). While one is open the IDE's STA thread is blocked, so every COM call
/// waits. The guard only reports them: answering is the user's decision. Closing such a dialog programmatically is
/// not a safe "cancel": a WM_CLOSE on the overwrite prompt was observed to overwrite the existing page.
/// </summary>
public static class HmiIdeGuard
{
    /// <summary>
    /// Visible windows of the process that are owned by a disabled window: that is what a modal dialog looks like,
    /// for Win32 dialogs (#32770) and WPF windows (HwndWrapper) alike.
    /// </summary>
    /// <param name="includeOwnerless">Also report visible dialog windows (#32770) that have no owner. With the IDE hidden,
    /// XAE's message box for a native import name conflict has no owner and was missed otherwise (measured on 4026).</param>
    public static IReadOnlyList<HmiIdeDialog> FindModalDialogs(int processId, bool includeOwnerless = false)
    {
        if (!OperatingSystem.IsWindows() || processId <= 0)
            return [];
        var found = new List<HmiIdeDialog>();
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var pid);
            if (pid != processId || !IsWindowVisible(window))
                return true;
            var owner = GetWindow(window, GwOwner);
            var ownerless = includeOwnerless && owner == 0 && ClassOf(window) == "#32770";
            if (!ownerless && (owner == 0 || IsWindowEnabled(owner)))
                return true;
            var texts = new List<string>();
            var buttons = new List<string>();
            EnumChildWindows(window, (child, _) =>
            {
                var text = TextOf(child).Replace("&", "", StringComparison.Ordinal).Trim();
                if (text.Length == 0)
                    return true;
                if (ClassOf(child) == "Button") buttons.Add(text);
                else texts.Add(text);
                return true;
            }, 0);
            found.Add(new HmiIdeDialog(TextOf(window), string.Join(" ", texts.Distinct()), buttons));
            return true;
        }, 0);
        return found;
    }

    private const uint GwOwner = 4;

    private static string TextOf(nint window)
    {
        var buffer = new StringBuilder(1024);
        GetWindowText(window, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    private static string ClassOf(nint window)
    {
        var buffer = new StringBuilder(256);
        GetClassName(window, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    private delegate bool EnumWindowsProc(nint window, nint parameter);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumWindowsProc callback, nint parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder text, int length);
}

/// <summary>An HMI automation call is waiting on a modal dialog in XAE.</summary>
public sealed class HmiIdeBlockedException(int processId, IReadOnlyList<HmiIdeDialog> dialogs)
    : InvalidOperationException(
        $"XAE (process {processId}) is showing a dialog and the TwinCAT HMI call is waiting for it: " +
        string.Join("; ", dialogs) + ". Answer it in XAE (the MCP server never answers IDE dialogs), then retry.")
{
    public int ProcessId { get; } = processId;
    public IReadOnlyList<HmiIdeDialog> Dialogs { get; } = dialogs;
}
