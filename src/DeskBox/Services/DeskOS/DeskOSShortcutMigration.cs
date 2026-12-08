using DeskBox.Models;

namespace DeskBox.Services;

/// <summary>
/// DeskOS 2.1 shortcut layout, applied once per install: the command bar moves from
/// Alt+D to double-tap Ctrl, and show/hide all widgets moves from F7 to Alt+W.
/// Only shortcuts still on the old defaults change; anything the user picked stays.
/// </summary>
internal static class DeskOSShortcutMigration
{
    /// <summary>Bump when the DeskOS shortcut layout changes again.</summary>
    public const string Version = "2.1";

    private const int VirtualKeyD = 0x44;
    private const int VirtualKeyW = 0x57;
    private const int VirtualKeyF7 = 0x76;

    /// <summary>What changed, for the log and the one-time toast.</summary>
    public readonly record struct Result(bool SearchMoved, bool WidgetsMoved)
    {
        public bool Changed => SearchMoved || WidgetsMoved;
    }

    public static Result Apply(AppSettings settings)
    {
        bool searchMoved = false;
        bool widgetsMoved = false;

        bool globalIsDoubleControl = settings.Core.GlobalHotkeyEnabled &&
                                     settings.Core.GlobalHotkeyActivationKind == HotkeyActivationKind.DoubleControl;
        bool clipboardIsDoubleControl = settings.Clipboard.ClipboardHotkeyEnabled &&
                                        settings.Clipboard.ClipboardHotkeyActivationKind == HotkeyActivationKind.DoubleControl;

        if (settings.Search.SearchHotkeyActivationKind == HotkeyActivationKind.Chord &&
            settings.Search.SearchHotkeyModifiers == (int)HotkeyModifierKeys.Alt &&
            settings.Search.SearchHotkeyKey == VirtualKeyD &&
            !globalIsDoubleControl &&
            !clipboardIsDoubleControl)
        {
            settings.Search.SearchHotkeyActivationKind = HotkeyActivationKind.DoubleControl;
            settings.Search.SearchHotkeyModifiers = (int)HotkeyModifierKeys.Control;
            settings.Search.SearchHotkeyKey = 0;
            searchMoved = true;
        }

        bool altWTaken =
            (settings.Search.SearchHotkeyActivationKind == HotkeyActivationKind.Chord &&
             settings.Search.SearchHotkeyModifiers == (int)HotkeyModifierKeys.Alt &&
             settings.Search.SearchHotkeyKey == VirtualKeyW) ||
            (settings.Clipboard.ClipboardHotkeyActivationKind == HotkeyActivationKind.Chord &&
             settings.Clipboard.ClipboardHotkeyModifiers == (int)HotkeyModifierKeys.Alt &&
             settings.Clipboard.ClipboardHotkeyKey == VirtualKeyW);
        if (settings.Core.GlobalHotkeyActivationKind == HotkeyActivationKind.Chord &&
            settings.Core.GlobalHotkeyModifiers == (int)HotkeyModifierKeys.None &&
            settings.Core.GlobalHotkeyKey == VirtualKeyF7 &&
            !altWTaken)
        {
            settings.Core.GlobalHotkeyModifiers = (int)HotkeyModifierKeys.Alt;
            settings.Core.GlobalHotkeyKey = VirtualKeyW;
            widgetsMoved = true;
        }

        return new Result(searchMoved, widgetsMoved);
    }
}
