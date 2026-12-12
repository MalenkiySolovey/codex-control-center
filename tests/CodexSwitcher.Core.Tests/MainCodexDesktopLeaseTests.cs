using System.Diagnostics;
using CodexSwitcher.Infra.Codex.Runtime;

namespace CodexSwitcher.Core.Tests;

public sealed class MainCodexDesktopLeaseTests
{
    [Fact]
    public void ExclusivityContinuesUntilTheSessionReleasesOwnership()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = Directory.CreateTempSubdirectory("ccc-primary-lease-");
        try
        {
            var pending = MainCodexDesktopLease.Acquire(fixture.FullName);
            using var sessionOwnership = pending.TransferToSession();
            pending.Dispose();

            var conflict = Assert.Throws<InvalidOperationException>(() => MainCodexDesktopLease.Acquire(fixture.FullName));
            Assert.Contains("already owns", conflict.Message, StringComparison.Ordinal);
            Assert.IsType<IOException>(conflict.InnerException);

            sessionOwnership.Dispose();
            using var nextLaunch = MainCodexDesktopLease.Acquire(fixture.FullName);
        }
        finally
        {
            fixture.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SeparateProcessCannotAcquireThePendingLeaseButCanAcquireAfterRollback()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = Directory.CreateTempSubdirectory("ccc-primary-lease-");
        try
        {
            string path;
            using (var pending = MainCodexDesktopLease.Acquire(fixture.FullName))
            {
                path = Assert.Single(fixture.EnumerateFiles("*.lock", SearchOption.AllDirectories)).FullName;
                Assert.Equal(32, await ProbeExclusiveOpenInAnotherProcessAsync(path));
            }
            Assert.Equal(0, await ProbeExclusiveOpenInAnotherProcessAsync(path));
        }
        finally
        {
            fixture.Delete(recursive: true);
        }
    }

    [Fact]
    public void ActivationRecheckBlocksANativeLockCreatedAfterInitialPreflight()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fixture = Directory.CreateTempSubdirectory("ccc-primary-native-");
        try
        {
            CodexLaunchService.EnsureMainDesktopProfileAvailable(fixture.FullName);
            var path = Path.Combine(fixture.FullName, "lockfile");
            using (File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                var conflict = Assert.Throws<InvalidOperationException>(
                    () => CodexLaunchService.EnsureMainDesktopProfileAvailable(fixture.FullName));
                Assert.Contains("Close the regular Codex window", conflict.Message, StringComparison.Ordinal);
            }

            // A remaining lockfile without a holder is not itself evidence of a running Desktop.
            CodexLaunchService.EnsureMainDesktopProfileAvailable(fixture.FullName);
            Assert.True(File.Exists(path));
        }
        finally
        {
            fixture.Delete(recursive: true);
        }
    }

    private static async Task<int> ProbeExclusiveOpenInAnotherProcessAsync(string path)
    {
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            CreateNoWindow = true,
            UseShellExecute = false,
            ArgumentList =
            {
                "-NoProfile", "-NonInteractive", "-Command",
                "try { $f = [IO.File]::Open($env:CCC_LEASE_TEST_FILE, 'Open', 'ReadWrite', 'None'); $f.Dispose(); exit 0 } " +
                "catch { exit ($_.Exception.GetBaseException().HResult -band 65535) }",
            },
        };
        start.Environment["CCC_LEASE_TEST_FILE"] = path;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the lease probe.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
            throw;
        }
        return process.ExitCode;
    }
}
