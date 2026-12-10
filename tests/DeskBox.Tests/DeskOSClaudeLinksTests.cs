using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>claude.ai links open in the Claude desktop app when it's running.</summary>
public sealed class DeskOSClaudeLinksTests
{
    [Theory]
    [InlineData("https://claude.ai/chat/abc", "claude://claude.ai/chat/abc")]
    [InlineData("https://claude.ai/code/artifact/x?tab=1", "claude://claude.ai/code/artifact/x?tab=1")]
    [InlineData("https://www.claude.ai/project/p", "claude://claude.ai/project/p")]
    public void ClaudeLinksBecomeDesktopLinks(string web, string desktop) =>
        Assert.Equal(desktop, DeskOSClaudeLinks.ToDesktopUrl(web));

    [Theory]
    [InlineData("https://github.com/x/y")]
    [InlineData("https://notclaude.ai/chat/abc")]
    [InlineData("C:\\Users\\jackb\\Documents\\ace-ai")]
    public void OtherLinksAreLeftAlone(string target) =>
        Assert.Null(DeskOSClaudeLinks.ToDesktopUrl(target));

    [Fact]
    public void BrowserIsUsedWhenTheAppIsClosed() =>
        Assert.Equal("https://claude.ai/chat/abc", DeskOSClaudeLinks.Route("https://claude.ai/chat/abc", desktopRunning: false));

    [Fact]
    public void AppIsUsedWhenItIsOpen() =>
        Assert.Equal("claude://claude.ai/chat/abc", DeskOSClaudeLinks.Route("https://claude.ai/chat/abc", desktopRunning: true));

    [Theory]
    [InlineData("\"C:\\Program Files\\WindowsApps\\Claude_1\\app\\claude.exe\" -- \"%1\"", "C:\\Program Files\\WindowsApps\\Claude_1\\app\\claude.exe")]
    [InlineData("C:\\x\\claude.exe %1", "C:\\x\\claude.exe")]
    [InlineData("", null)]
    public void ReadsTheAppPathFromTheProtocolCommand(string command, string? expected) =>
        Assert.Equal(expected, DeskOSClaudeLinks.ExePathFromCommand(command));
}
