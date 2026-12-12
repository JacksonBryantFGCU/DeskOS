using System.Diagnostics;
using DeskBox.Platform;
using DeskBox.Services;
using DeskBox.Views;

namespace DeskBox;

/// <summary>
/// DeskOS Spaces: open a project's apps, dev servers and board in one go, and save the windows
/// that are open now as a Space. The Space format lives in DeskOSSpace; window finding and
/// moving in DeskOSWindowArranger.
/// </summary>
public partial class App
{
    private static readonly TimeSpan DeskOSSpaceWindowWait = TimeSpan.FromSeconds(25);
    private int _deskOSSpaceBusy;

    private async Task OpenDeskOSSpaceAsync(string path)
    {
        if (Interlocked.Exchange(ref _deskOSSpaceBusy, 1) == 1)
        {
            return;
        }

        try
        {
            DeskOSSpace.Space space = DeskOSSpace.FromJson(await File.ReadAllTextAsync(path), Path.GetFileNameWithoutExtension(path));
            if (space.Folder is { Length: > 0 } spaceFolder)
            {
                // The status bar follows the Space you just opened.
                _deskOSLastSpaceFolder = spaceFolder;
                _deskOSBarState.ProjectFolder = spaceFolder;
                _deskOSBarState.ProjectName = Path.GetFileName(spaceFolder.TrimEnd('\\', '/'));
            }
            Log($"[DeskOS.Spaces] Opening '{space.Name}' apps={space.Apps.Count} commands={space.Commands.Count} board={(space.Board is null ? "-" : space.Board.Widgets.Count.ToString())}");
            DeskOSCommandRunner.Notify?.Invoke(DeskOSFormat(LocalizationService.T("DeskOS.Space.Opening"), space.Name), true);

            string? hiddenNote = null;
            if (space.Board is { } board && WidgetManager is { } manager)
            {
                WidgetManager.DeskOSSpaceBoardResult boardResult =
                    await manager.ApplyDeskOSSpaceBoardAsync(board.Widgets, board.Layout, board.HideOthers);
                if (boardResult.Hidden.Count > 0)
                {
                    // Say what went away, and how to keep it, so hidden widgets never look lost.
                    string names = string.Join(", ", boardResult.Hidden.Take(4)) +
                                   (boardResult.Hidden.Count > 4 ? $" +{boardResult.Hidden.Count - 4}" : string.Empty);
                    hiddenNote = DeskOSFormat(LocalizationService.T("DeskOS.Space.HidWidgets"), boardResult.Hidden.Count, names);
                }
            }

            (int placed, int total) = await Task.Run(() => OpenDeskOSSpaceWindowsAsync(space));
            string message = total == 0
                ? DeskOSFormat(LocalizationService.T("DeskOS.Space.OpenedNoApps"), space.Name)
                : DeskOSFormat(LocalizationService.T("DeskOS.Space.Opened"), space.Name, placed, total);
            if (hiddenNote is not null)
            {
                message += "\n" + hiddenNote;
            }

            DeskOSCommandRunner.Notify?.Invoke(message, placed == total);
        }
        catch (Exception ex)
        {
            Log($"[DeskOS.Spaces] Open failed: {ex}");
            DeskOSCommandRunner.Notify?.Invoke(DeskOSFormat(LocalizationService.T("DeskOS.Cmd.Failed"), ex.Message), false);
        }
        finally
        {
            Volatile.Write(ref _deskOSSpaceBusy, 0);
        }
    }

    private static async Task<(int Placed, int Total)> OpenDeskOSSpaceWindowsAsync(DeskOSSpace.Space space)
    {
        string? folder = space.Folder is { Length: > 0 } f && Directory.Exists(f) ? f : null;
        IReadOnlyList<DeskOSSpace.App> apps = space.Apps;

        // A terminal app in a Space with commands is the new window the commands open, when the
        // Space runs its dev servers in a terminal ("servers": "terminal"). Otherwise DeskOS runs
        // them in the background and the terminal is reopened like any other app.
        int commandTerminal = -1;
        if (space.Commands.Count > 0 && space.ServersInTerminal)
        {
            for (int i = 0; i < apps.Count; i++)
            {
                if (DeskOSSpace.IsTerminal(apps[i].Process))
                {
                    commandTerminal = i;
                    break;
                }
            }
        }

        List<DeskOSWindowArranger.AppWindow> before = DeskOSWindowArranger.ListAppWindows(includeMinimized: true);
        var reusable = apps.Select((app, i) => i == commandTerminal ? app with { Process = "\0" } : app).ToList();
        Dictionary<int, IntPtr> assigned = DeskOSSpace.MatchWindows(reusable, ToInfo(before), folder);

        if (space.Commands.Count > 0)
        {
            string root = folder ?? DeskOSCommandProvider.ProjectsRoot;
            var commands = space.Commands
                .Select(c => (Folder: string.IsNullOrWhiteSpace(c.Dir) ? root : Path.IsPathRooted(c.Dir) ? c.Dir : Path.Combine(root, c.Dir), c.Run))
                .ToList();
            if (space.ServersInTerminal)
            {
                DeskOSCommandRunner.StartTerminalCommands(commands);
            }
            else
            {
                DeskOSCommandRunner.StartDevServers(root, space.Commands);
            }
        }

        var launched = new HashSet<int>();
        for (int i = 0; i < apps.Count; i++)
        {
            if (assigned.ContainsKey(i))
            {
                continue;
            }

            if (i == commandTerminal)
            {
                launched.Add(i);
                continue;
            }

            if (DeskOSSpace.LaunchFor(apps[i], folder) is { } launch &&
                DeskOSCommandRunner.StartProgram(launch.File, launch.Args, folder))
            {
                launched.Add(i);
            }
        }

        // Wait for the launched apps' windows to appear.
        var existing = before.Select(w => w.Handle).ToHashSet();
        var stopwatch = Stopwatch.StartNew();
        while (launched.Any(i => !assigned.ContainsKey(i)) && stopwatch.Elapsed < DeskOSSpaceWindowWait)
        {
            await Task.Delay(600);
            List<DeskOSWindowArranger.AppWindow> now = DeskOSWindowArranger.ListAppWindows(includeMinimized: true);
            var taken = assigned.Values.ToHashSet();
            var candidates = ToInfo(now.Where(w => !taken.Contains(w.Handle)).ToList());
            var pendingIndexes = launched.Where(i => !assigned.ContainsKey(i)).ToList();
            var pendingApps = pendingIndexes.Select(i => apps[i]).ToList();
            foreach ((int local, IntPtr handle) in DeskOSSpace.MatchWindows(pendingApps, candidates, folder))
            {
                int index = pendingIndexes[local];
                // A launched app without a title hint must get a new window, not one that was already open.
                bool hinted = !string.IsNullOrWhiteSpace(apps[index].TitleContains) || (DeskOSSpace.IsVsCode(apps[index].Process) && folder is not null);
                if (hinted || !existing.Contains(handle))
                {
                    assigned[index] = handle;
                }
            }
        }

        int placed = 0;
        foreach ((int index, IntPtr handle) in assigned)
        {
            if (PlaceDeskOSSpaceWindow(apps[index], handle))
            {
                placed++;
            }
        }

        // Apps that just started often resize themselves once while loading; place them again.
        if (launched.Any(assigned.ContainsKey))
        {
            await Task.Delay(1500);
            foreach (int index in launched.Where(assigned.ContainsKey))
            {
                PlaceDeskOSSpaceWindow(apps[index], assigned[index]);
            }
        }

        Log($"[DeskOS.Spaces] '{space.Name}' placed {placed} of {apps.Count} (launched {launched.Count})");
        return (placed, apps.Count);
    }

    private static bool PlaceDeskOSSpaceWindow(DeskOSSpace.App app, IntPtr handle)
    {
        if (!DeskOSWindowArranger.IsWindowAlive(handle))
        {
            return false;
        }

        DeskOSWindowArranger.Rect work = app.Monitor is { Width: > 0, Height: > 0 } m
            ? DeskOSWindowArranger.WorkAreaNear(new DeskOSWindowArranger.Rect(m.X, m.Y, m.Width, m.Height))
            : DeskOSWindowArranger.PrimaryWorkArea();
        DeskOSSpace.Box box = DeskOSSpace.FromZone(app.Zone, new DeskOSSpace.Box(work.X, work.Y, work.Width, work.Height));
        return DeskOSWindowArranger.Place(
            handle,
            new DeskOSWindowArranger.Rect(box.X, box.Y, box.Width, box.Height),
            maximize: app.Maximized);
    }

    private static List<DeskOSSpace.WindowInfo> ToInfo(IEnumerable<DeskOSWindowArranger.AppWindow> windows) =>
        windows.Select(w => new DeskOSSpace.WindowInfo(w.Handle, w.Process, w.Title)).ToList();

    /// <summary>
    /// Saves the windows that are open now (not minimized), and the board, as a Space. A picker
    /// lists them first so you can leave out a stray window or the widgets.
    /// </summary>
    private async Task SaveDeskOSSpaceAsync(string name)
    {
        try
        {
            // Let the search popup close so it isn't in the way of anything.
            await Task.Delay(250);
            List<string> widgets = [];
            string? layout = null;
            if (WidgetManager is { } manager)
            {
                widgets = await RunOnUiDispatcherAsync(() => manager.CaptureDeskOSSpaceBoard(out layout));
            }

            List<(DeskOSWindowArranger.AppWindow Window, string AppName)> windows = await Task.Run(() =>
                DeskOSWindowArranger.ListAppWindows(includeMinimized: false)
                    .Select(window => (window, FriendlyAppName(window)))
                    .ToList());

            var items = windows.Select(w => new DeskOSSpacePickerWindow.Item(w.AppName, w.Window.Title)).ToList();
            DeskOSWindowArranger.Rect work = DeskOSWindowArranger.PrimaryWorkArea();
            Task<DeskOSSpacePickerWindow.Choice?> pick = await RunOnUiDispatcherAsync(() => DeskOSSpacePickerWindow.PickAsync(
                LocalizationService,
                ThemeService?.EffectiveTheme ?? Microsoft.UI.Xaml.ElementTheme.Dark,
                name,
                items,
                widgets.Count,
                new global::Windows.Graphics.RectInt32(work.X, work.Y, work.Width, work.Height),
                Win32Helper.GetDpiScaleForPoint(work.X + (work.Width / 2), work.Y + (work.Height / 2))));
            DeskOSSpacePickerWindow.Choice? choice = await pick;
            if (choice is null)
            {
                Log($"[DeskOS.Spaces] Save '{name}' cancelled");
                return;
            }

            var chosen = choice.Windows.Select(i => windows[i]).ToList();
            List<string> keptWidgets = choice.IncludeWidgets ? widgets : [];
            DeskOSSpace.Space space = await Task.Run(() => CaptureDeskOSSpace(name, chosen, keptWidgets, layout));
            string path = DeskOSCommandProvider.SpacePath(name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, DeskOSSpace.ToJson(space));
            DeskOSCommandProvider.Shared.Invalidate();
            Log($"[DeskOS.Spaces] Saved '{name}' to {path}: {DeskOSSpace.Describe(space)}");
            DeskOSCommandRunner.Notify?.Invoke(
                DeskOSFormat(LocalizationService.T("DeskOS.Space.Saved"), space.Name, space.Apps.Count, keptWidgets.Count),
                true);
        }
        catch (Exception ex)
        {
            Log($"[DeskOS.Spaces] Save failed: {ex}");
            DeskOSCommandRunner.Notify?.Invoke(DeskOSFormat(LocalizationService.T("DeskOS.Cmd.Failed"), ex.Message), false);
        }
    }

    private static DeskOSSpace.Space CaptureDeskOSSpace(
        string name,
        List<(DeskOSWindowArranger.AppWindow Window, string AppName)> windows,
        List<string> widgets,
        string? layout)
    {
        var projects = DeskOSCommandProvider.Shared.GetSources().Projects.Select(p => (p.Name, p.Path)).ToList();
        string? folder = DeskOSSpace.GuessFolder(name, windows.Select(w => w.Window.Title), projects);

        var apps = new List<DeskOSSpace.App>();
        // Bottom of the z-order first, so the window you were using ends up placed last.
        foreach ((DeskOSWindowArranger.AppWindow window, string appName) in Enumerable.Reverse(windows))
        {
            var work = new DeskOSSpace.Box(window.MonitorWorkArea.X, window.MonitorWorkArea.Y, window.MonitorWorkArea.Width, window.MonitorWorkArea.Height);
            DeskOSSpace.Zone zone = window.Maximized
                ? new DeskOSSpace.Zone(0, 0, 1, 1)
                : DeskOSSpace.ToZone(new DeskOSSpace.Box(window.Frame.X, window.Frame.Y, window.Frame.Width, window.Frame.Height), work);
            string? aumid = DeskOSSpace.IsStoreAppPath(window.ExePath)
                ? DeskOSWindowArranger.GetAppUserModelId(window.ProcessId)
                : null;
            apps.Add(new DeskOSSpace.App(
                appName,
                window.Process,
                window.ExePath,
                Launch: null,
                Args: null,
                TitleContains: null,
                zone,
                work,
                window.Maximized,
                aumid));
        }

        List<DeskOSSpace.Command> commands = folder is null
            ? []
            : DeskOSSpace.DetectCommands(File.Exists, ReadSmallFile, folder);
        return new DeskOSSpace.Space(
            name,
            folder,
            apps,
            commands,
            widgets.Count > 0 ? new DeskOSSpace.Board(widgets, layout) : null);
    }

    private static string? ReadSmallFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length < 512 * 1024 ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string FriendlyAppName(DeskOSWindowArranger.AppWindow window)
    {
        try
        {
            string? description = FileVersionInfo.GetVersionInfo(window.ExePath).FileDescription;
            if (!string.IsNullOrWhiteSpace(description))
            {
                return description.Trim();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }

        return window.Process;
    }

    private void OpenDeskOSSpaceFile(string path)
    {
        try
        {
            using Process? _ = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            // No app is set to open .json files: fall back to Notepad.
            Log($"[DeskOS.Spaces] Opening {path} failed ({ex.Message}); using Notepad");
            using Process? _ = Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true });
        }
    }

    private Task<T> RunOnUiDispatcherAsync<T>(Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!UiDispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    tcs.SetResult(action());
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            }))
        {
            tcs.SetException(new InvalidOperationException("UI thread unavailable"));
        }

        return tcs.Task;
    }

    private static string DeskOSFormat(string format, params object[] args)
    {
        try
        {
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, format, args);
        }
        catch (FormatException)
        {
            return format;
        }
    }
}
