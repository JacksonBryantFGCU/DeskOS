using System;
using System.Diagnostics;
using Microsoft.Win32;

namespace DeskBox.Services;

/// <summary>
/// Sends claude.ai links to the Claude desktop app when it is open, so a loop's chat
/// opens in the app you're already using instead of a new browser tab.
/// </summary>
public static class DeskOSClaudeLinks
{
    private static readonly object Gate = new();
    private static DateTime _checkedAt = DateTime.MinValue;
    private static bool _running;

    /// <summary>"https://claude.ai/chat/x" → "claude://claude.ai/chat/x"; null for any other link.</summary>
    public static string? ToDesktopUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        string host = uri.Host.ToLowerInvariant();
        if (host != "claude.ai" && host != "www.claude.ai")
        {
            return null;
        }

        return "claude://claude.ai" + uri.PathAndQuery + uri.Fragment;
    }

    /// <summary>The link to actually open: the desktop form when the app is running, else the link as given.</summary>
    public static string Route(string url, bool desktopRunning)
    {
        if (!desktopRunning)
        {
            return url;
        }

        return ToDesktopUrl(url) ?? url;
    }

    public static string Route(string url) => Route(url, IsDesktopAppRunning());

    /// <summary>
    /// True when the claude:// protocol is registered and the Claude desktop app is running.
    /// Cached for a few seconds so a resume that opens several links checks once.
    /// </summary>
    public static bool IsDesktopAppRunning()
    {
        lock (Gate)
        {
            if (DateTime.UtcNow - _checkedAt < TimeSpan.FromSeconds(5))
            {
                return _running;
            }

            string? appPath = RegisteredAppPath();
            _running = appPath is not null && IsAppProcessRunning(appPath);
            _checkedAt = DateTime.UtcNow;
            return _running;
        }
    }

    /// <summary>The exe the claude:// protocol launches (the Claude desktop app).</summary>
    private static string? RegisteredAppPath()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\claude\shell\open\command")
                ?? Registry.ClassesRoot.OpenSubKey(@"claude\shell\open\command");
            return key?.GetValue(null) is string command ? ExePathFromCommand(command) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Pulls the exe path out of a registry open command such as "C:\x\claude.exe" -- "%1".</summary>
    public static string? ExePathFromCommand(string command)
    {
        string trimmed = command.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (trimmed[0] == '"')
        {
            int end = trimmed.IndexOf('"', 1);
            return end > 1 ? trimmed[1..end] : null;
        }

        int space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed[..space] : trimmed;
    }

    /// <summary>
    /// The desktop app is running if a claude.exe from its install folder is alive (even hidden in the tray).
    /// If the path can't be read, a claude.exe with a window counts; Claude Code's windowless CLI doesn't.
    /// </summary>
    private static bool IsAppProcessRunning(string appPath)
    {
        Process[] processes = Process.GetProcessesByName("claude");
        try
        {
            foreach (Process process in processes)
            {
                try
                {
                    string? path = null;
                    try
                    {
                        path = process.MainModule?.FileName;
                    }
                    catch
                    {
                        // Packaged apps can refuse this; fall back to the window check.
                    }

                    if (path is not null
                        ? string.Equals(path, appPath, StringComparison.OrdinalIgnoreCase)
                        : process.MainWindowHandle != IntPtr.Zero)
                    {
                        return true;
                    }
                }
                catch
                {
                    // Exited or not ours to inspect; keep looking.
                }
            }

            return false;
        }
        finally
        {
            foreach (Process process in processes)
            {
                process.Dispose();
            }
        }
    }
}
