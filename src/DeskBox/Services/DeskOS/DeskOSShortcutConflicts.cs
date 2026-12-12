using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// Shortcut clashes the hotkey recorder warns about: DeskOS's own fixed shortcuts (taken, so
/// they can't be picked) and common shortcuts in other apps (allowed, with a warning, because
/// DeskOS takes them from those apps while it runs).
/// </summary>
internal static class DeskOSShortcutConflicts
{
    private const HotkeyModifierKeys None = HotkeyModifierKeys.None;
    private const HotkeyModifierKeys Alt = HotkeyModifierKeys.Alt;
    private const HotkeyModifierKeys Ctrl = HotkeyModifierKeys.Control;
    private const HotkeyModifierKeys Shift = HotkeyModifierKeys.Shift;
    private const HotkeyModifierKeys Win = HotkeyModifierKeys.Windows;

    /// <summary>DeskOS's fixed shortcuts and the string key naming what each does.</summary>
    public static readonly IReadOnlyList<(GlobalHotkeyGesture Gesture, string UseKey)> DeskOSShortcuts =
    [
        (new(Win, 0xC0), "DeskOS.Conflict.Board"),            // Win+`
        (new(Alt, 0x41), "DeskOS.Conflict.Drawer"),           // Alt+A
        (new(Alt, 0xBC), "DeskOS.Conflict.Settings"),         // Alt+,
        (new(Alt, 0x42), "DeskOS.Conflict.StatusBar"),        // Alt+B
        (new(Alt | Shift, 0x53), "DeskOS.Conflict.Spaces"),   // Alt+Shift+S
        (new(Alt, 0x4C), "DeskOS.Conflict.Loops"),            // Alt+L
    ];

    /// <summary>Common shortcuts in everyday apps, and the string key naming the app and what it does.</summary>
    public static readonly IReadOnlyList<(GlobalHotkeyGesture Gesture, string UseKey)> AppShortcuts =
    [
        (new(Alt, 0x44), "DeskOS.Conflict.App.AltD"),          // Alt+D: address bar
        (new(Alt, 0x53), "DeskOS.Conflict.App.AltS"),          // Alt+S: Outlook send
        (new(None, 0x76), "DeskOS.Conflict.App.F7"),           // F7: caret browsing, spelling
        (new(None, 0x70), "DeskOS.Conflict.App.F1"),           // F1: help
        (new(None, 0x74), "DeskOS.Conflict.App.F5"),           // F5: refresh, debug
        (new(None, 0x7A), "DeskOS.Conflict.App.F11"),          // F11: full screen
        (new(None, 0x7B), "DeskOS.Conflict.App.F12"),          // F12: developer tools
        (new(Ctrl, 0xBC), "DeskOS.Conflict.App.CtrlComma"),    // Ctrl+,: VS Code settings
        (new(Ctrl, 0xC0), "DeskOS.Conflict.App.CtrlBacktick"), // Ctrl+`: VS Code terminal
        (new(Ctrl, 0x50), "DeskOS.Conflict.App.CtrlP"),        // Ctrl+P: quick open, print
        (new(Ctrl | Shift, 0x50), "DeskOS.Conflict.App.CtrlShiftP"),
        (new(Ctrl | Shift, 0x46), "DeskOS.Conflict.App.CtrlShiftF"),
        (new(Ctrl, 0x20), "DeskOS.Conflict.App.CtrlSpace"),    // Ctrl+Space: suggestions
        (new(Ctrl, 0x4B), "DeskOS.Conflict.App.CtrlK"),        // Ctrl+K: search, VS Code chords
        (new(Ctrl, 0x4C), "DeskOS.Conflict.App.CtrlL"),        // Ctrl+L: address bar
        (new(Ctrl, 0x54), "DeskOS.Conflict.App.CtrlT"),        // Ctrl+T: new tab
        (new(Ctrl, 0x57), "DeskOS.Conflict.App.CtrlW"),        // Ctrl+W: close tab
        (new(Ctrl, 0x4E), "DeskOS.Conflict.App.CtrlN"),        // Ctrl+N: new window
        (new(Ctrl | Shift, 0x54), "DeskOS.Conflict.App.CtrlShiftT"),
        (new(Ctrl | Shift, 0x4E), "DeskOS.Conflict.App.CtrlShiftN"),
    ];

    /// <summary>The string key for the DeskOS feature that already uses this shortcut, or null.</summary>
    public static string? DeskOSUse(GlobalHotkeyActivation activation) => Find(activation, DeskOSShortcuts);

    /// <summary>The string key for the everyday app shortcut this would take over, or null.</summary>
    public static string? AppUse(GlobalHotkeyActivation activation) => Find(activation, AppShortcuts);

    private static string? Find(GlobalHotkeyActivation activation, IReadOnlyList<(GlobalHotkeyGesture Gesture, string UseKey)> table)
    {
        if (activation.Kind != HotkeyActivationKind.Chord)
        {
            return null;
        }

        foreach ((GlobalHotkeyGesture gesture, string useKey) in table)
        {
            if (gesture == activation.Gesture)
            {
                return useKey;
            }
        }

        return null;
    }
}
