using CodexSwitcher.Core.Common.Enums;
using CodexSwitcher.Core.Routing.Models;
using CodexSwitcher.Core.Routing.Services;
using CodexSwitcher.Core.Tests.TestSupport;
using Xunit;

namespace CodexSwitcher.Core.Tests;

public sealed class PrimaryCodexProcessSelectorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Capture_RefusesAutomaticRestartWithoutOwnershipAndIdleEvidence(bool hasStartTime)
    {
        var window = Process(101, hasMainWindow: true, responding: true);
        if (!hasStartTime) window = window with { StartTimeUtc = null };
        var processes = new FakeProcessManager { Running = [window], PrimaryRestartVerified = false };

        Assert.Throws<InvalidOperationException>(() => PrimaryCodexProcessSelector.Capture(processes));
        Assert.False(processes.CloseCalled);
    }

    [Fact]
    public void Capture_SelectsOnlyOneVerifiedResponsiveStoreWindow()
    {
        var primary = Process(101, hasMainWindow: true, responding: true);
        var renderer = Process(102, hasMainWindow: false, responding: false);
        var processes = new FakeProcessManager { Running = [primary, renderer] };

        var selected = PrimaryCodexProcessSelector.Capture(processes);

        Assert.Single(selected);
        Assert.Equal(101, selected[0].Pid);
        Assert.Equal(2, processes.FindRunningCalls);
    }

    [Fact]
    public void Capture_RejectsMoreThanOneResponsiveStoreWindow()
    {
        var processes = new FakeProcessManager
        {
            Running =
            [
                Process(101, hasMainWindow: true, responding: true),
                Process(102, hasMainWindow: true, responding: true),
            ]
        };

        var error = Assert.Throws<InvalidOperationException>(() => PrimaryCodexProcessSelector.Capture(processes));

        Assert.Contains("exactly one responsive Store window", error.Message);
    }

    [Fact]
    public void Capture_RejectsConcurrentCliProcess()
    {
        var processes = new FakeProcessManager
        {
            Running =
            [
                Process(101, hasMainWindow: true, responding: true),
                new CodexProcessInfo(201, "codex", @"C:\npm\codex.exe", null, CodexProcessKind.Cli)
                {
                    StartTimeUtc = DateTimeOffset.UtcNow,
                },
            ]
        };

        var error = Assert.Throws<InvalidOperationException>(() => PrimaryCodexProcessSelector.Capture(processes));

        Assert.Contains("Codex CLI process", error.Message);
    }

    private static CodexProcessInfo Process(int pid, bool hasMainWindow, bool responding) =>
        new(pid, "ChatGPT", @"C:\WindowsApps\OpenAI.Codex_26.1209.2770.0_x64__2p2nqsd0c76g0\app\ChatGPT.exe", null, CodexProcessKind.DesktopApp)
        {
            StartTimeUtc = DateTimeOffset.UtcNow,
            HasMainWindow = hasMainWindow,
            IsResponding = responding,
        };
}
