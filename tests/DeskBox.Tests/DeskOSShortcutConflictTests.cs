using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>DeskOS 2.5.1: the hotkey recorder's conflict warnings.</summary>
public sealed class DeskOSShortcutConflictTests
{
    private static GlobalHotkeyActivation Chord(HotkeyModifierKeys modifiers, int key) =>
        GlobalHotkeyActivation.FromChord(new GlobalHotkeyGesture(modifiers, key));

    [Fact]
    public void DeskOSShortcuts_AreTaken()
    {
        Assert.Equal("DeskOS.Conflict.Drawer", DeskOSShortcutConflicts.DeskOSUse(Chord(HotkeyModifierKeys.Alt, 0x41)));
        Assert.Equal("DeskOS.Conflict.Spaces", DeskOSShortcutConflicts.DeskOSUse(Chord(HotkeyModifierKeys.Alt | HotkeyModifierKeys.Shift, 0x53)));
        Assert.Equal("DeskOS.Conflict.Board", DeskOSShortcutConflicts.DeskOSUse(Chord(HotkeyModifierKeys.Windows, 0xC0)));
        Assert.Null(DeskOSShortcutConflicts.DeskOSUse(Chord(HotkeyModifierKeys.Alt, 0x53)));
    }

    [Fact]
    public void AppShortcuts_AreWarnedAbout()
    {
        Assert.Equal("DeskOS.Conflict.App.AltS", DeskOSShortcutConflicts.AppUse(Chord(HotkeyModifierKeys.Alt, 0x53)));
        Assert.Equal("DeskOS.Conflict.App.AltD", DeskOSShortcutConflicts.AppUse(Chord(HotkeyModifierKeys.Alt, 0x44)));
        Assert.Equal("DeskOS.Conflict.App.F7", DeskOSShortcutConflicts.AppUse(Chord(HotkeyModifierKeys.None, 0x76)));
        Assert.Null(DeskOSShortcutConflicts.AppUse(Chord(HotkeyModifierKeys.Alt, 0x57)));
        Assert.Null(DeskOSShortcutConflicts.AppUse(new GlobalHotkeyActivation(HotkeyActivationKind.DoubleControl, new GlobalHotkeyGesture(HotkeyModifierKeys.Control, 0))));
    }

    [Fact]
    public void TablesDoNotOverlap_AndEveryKeyIsTranslated()
    {
        Assert.Empty(DeskOSShortcutConflicts.DeskOSShortcuts.Select(s => s.Gesture).Intersect(DeskOSShortcutConflicts.AppShortcuts.Select(s => s.Gesture)));
        string english = File.ReadAllText(TestPaths.FromRepository("src/DeskBox/Strings/en-US.json"));
        foreach ((_, string key) in DeskOSShortcutConflicts.DeskOSShortcuts.Concat(DeskOSShortcutConflicts.AppShortcuts))
        {
            Assert.Contains("\"" + key + "\"", english, StringComparison.Ordinal);
        }
    }
}
