using Codex.RuntimeKit.Desktop.Discovery;
using CodexSwitcher.Infra.Codex.Runtime;

namespace CodexSwitcher.Core.Tests;

public sealed class CodexNativeDesktopActivationTests
{
    [Fact]
    public void UsesRegisteredIdentityAndKeepsTheLeaseUntilActivationReturns()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new TestSupport.TempDir();
        using (var ownership = MainCodexDesktopLease.Acquire(fixture.Root))
        {
            int activations = 0;
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var executable = Codex.RuntimeKit.Lifecycle.CodexProcessLifecycle.TryGetExecutablePath(process);
            Assert.False(string.IsNullOrWhiteSpace(executable));
            var installation = Installation(executable!);
            CodexNativeDesktopActivation.Activate(installation, registeredId =>
            {
                activations++;
                Assert.Equal(installation.ApplicationUserModelId, registeredId);
                Assert.Throws<InvalidOperationException>(() => MainCodexDesktopLease.Acquire(fixture.Root));
                return Environment.ProcessId;
            }, (candidate, expected) => candidate.Id == Environment.ProcessId && expected == installation);
            Assert.Equal(1, activations);
        }
        using var next = MainCodexDesktopLease.Acquire(fixture.Root);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(int.MaxValue)]
    public void RefusesUnobservableActivationAndDoesNotRetry(int pid)
    {
        var calls = 0;
        var error = Assert.Throws<NativeCodexActivationUnverifiedException>(() => CodexNativeDesktopActivation.Activate(
            Installation(Environment.ProcessPath!), _ => { calls++; return pid; }));
        Assert.Contains("matching desktop process was not verified", error.Message);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ARealPidWithTheWrongExecutableDoesNotProveActivation()
    {
        var error = Assert.Throws<NativeCodexActivationUnverifiedException>(() => CodexNativeDesktopActivation.Activate(
            Installation(@"C:\Fixture\App\ChatGPT.exe"), _ => Environment.ProcessId));
        Assert.Contains("matching desktop process was not verified", error.Message);
    }

    [Fact]
    public void AnExactExecutablePathWithoutTheRegisteredPackageDoesNotProveActivation()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var executable = Codex.RuntimeKit.Lifecycle.CodexProcessLifecycle.TryGetExecutablePath(process);
        Assert.False(string.IsNullOrWhiteSpace(executable));
        var error = Assert.Throws<NativeCodexActivationUnverifiedException>(() => CodexNativeDesktopActivation.Activate(
            Installation(executable!), _ => process.Id));
        Assert.Contains("matching desktop process was not verified", error.Message);
    }

    [Fact]
    public void RegisteredActivationRejectsAnUnregisteredFixtureWithoutAProcessFallback()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = Installation(@"C:\Fixture\App\ChatGPT.exe") with
        {
            ApplicationUserModelId = $"CCC.Test{Guid.NewGuid():N}_0000000000000!App",
        };
        var error = Assert.Throws<InvalidOperationException>(() => CodexNativeDesktopActivation.Activate(fixture));
        Assert.Contains("activation", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static CodexDesktopInstallation Installation(string executable) => new(
        "Fixture.Codex", "Fixture.Codex_Test", "Fixture.Codex_Test!App", @"C:\Fixture", executable,
        new Version(26, 1209, 2770, 0));
}
