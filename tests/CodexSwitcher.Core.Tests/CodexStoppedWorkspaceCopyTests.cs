using Codex.RuntimeKit.Lifecycle;
using CodexSwitcher.App.Composition;
using Microsoft.Extensions.DependencyInjection;

namespace CodexSwitcher.Core.Tests;

public sealed class CodexStoppedWorkspaceCopyTests
{
    [Fact]
    public void DestinationPickerExcludesUsedHomesSharedProfilesAndDifferentApiRoutes()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root, temp.Combine("codex"), temp.Combine("legacy"));
        using var services = new ServiceCollection().AddSwitchboardServices(paths).BuildServiceProvider();
        var service = services.GetRequiredService<ICodexLaunchService>();
        var source = CreateProfile();
        var destination = CreateProfile();
        Assert.False(service.CanReceiveWorkspaceCopy(source, destination));
        destination.CredentialProfileId = source.CredentialProfileId;
        Assert.True(service.CanReceiveWorkspaceCopy(source, destination));
        Assert.False(service.CanReceiveWorkspaceCopy(source, source));
        destination.UseManagedWorkspace = true;
        Assert.False(service.CanReceiveWorkspaceCopy(source, destination));
        destination.UseManagedWorkspace = false;
        Directory.CreateDirectory(Path.Combine(paths.LaunchHomesDir, $"{destination.Id:N}"));
        Assert.False(service.CanReceiveWorkspaceCopy(source, destination));
    }

    [Fact]
    public void CopyReservationKeepsBothProfilesLockedUntilDisposed()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root, temp.Combine("codex"), temp.Combine("legacy"));
        var source = CreateProfile();
        var destination = CreateProfile();
        var sourceHome = Path.Combine(paths.LaunchHomesDir, $"{source.Id:N}");
        var destinationHome = Path.Combine(paths.LaunchHomesDir, $"{destination.Id:N}");
        var batch = Directory.CreateDirectory(temp.Combine("private-batch")).FullName;
        Directory.CreateDirectory(Path.Combine(sourceHome, "user-data"));
        SeedReceipt(paths, source, sourceHome);
        using var services = new ServiceCollection().AddSwitchboardServices(paths).BuildServiceProvider();
        var launches = Assert.IsType<CodexLaunchService>(services.GetRequiredService<ICodexLaunchService>());

        var reservation = launches.ReserveWorkspaceCopy(source, destination);
        using (reservation)
        {
            Assert.Equal(sourceHome, reservation.SourceHome);
            Assert.Equal(destinationHome, reservation.DestinationHome);
            Assert.Null(CodexLaunchHomeLease.TryAcquire(paths.Root, source.Id));
            Assert.Null(CodexLaunchHomeLease.TryAcquire(paths.Root, destination.Id));
            var failure = Assert.Throws<InvalidDataException>(() => reservation.StageNativeProjection(batch));
            Assert.Contains("native writer coordination", failure.Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(batch));
            Assert.False(Directory.Exists(destinationHome));
        }

        Assert.Throws<ObjectDisposedException>(() => reservation.StageNativeProjection(batch));
        using var sourceLease = CodexLaunchHomeLease.Acquire(paths.Root, source.Id);
        using var destinationLease = CodexLaunchHomeLease.Acquire(paths.Root, destination.Id);
        Assert.True(sourceLease.HasStopReceipt(sourceHome));
    }

    [Theory]
    [InlineData("missing-stop")]
    [InlineData("mismatched-home")]
    [InlineData("blocked-recovery")]
    [InlineData("source-in-use")]
    [InlineData("destination-exists")]
    public void CopyReservationRefusesAnUnverifiedSourceOrOccupiedTarget(string reason)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var paths = new AppPaths(temp.Root, temp.Combine("codex"), temp.Combine("legacy"));
        var source = CreateProfile();
        var destination = CreateProfile();
        var sourceHome = Path.Combine(paths.LaunchHomesDir, $"{source.Id:N}");
        var destinationHome = Path.Combine(paths.LaunchHomesDir, $"{destination.Id:N}");
        Directory.CreateDirectory(Path.Combine(sourceHome, "user-data"));
        using var services = new ServiceCollection().AddSwitchboardServices(paths).BuildServiceProvider();
        var launches = Assert.IsType<CodexLaunchService>(services.GetRequiredService<ICodexLaunchService>());

        if (reason != "missing-stop") SeedReceipt(paths, source, reason == "mismatched-home" ? destinationHome : sourceHome);
        if (reason == "blocked-recovery") File.WriteAllText(Path.Combine(sourceHome, CodexLaunchService.ManifestFileName), "{}");
        if (reason == "destination-exists") Directory.CreateDirectory(destinationHome);
        using (var active = reason == "source-in-use" ? CodexLaunchHomeLease.Acquire(paths.Root, source.Id) : null)
        {
            Assert.Throws<InvalidOperationException>(() => launches.ReserveWorkspaceCopy(source, destination));
        }

        using var sourceLease = CodexLaunchHomeLease.Acquire(paths.Root, source.Id);
        using var destinationLease = CodexLaunchHomeLease.Acquire(paths.Root, destination.Id);
        Assert.Equal(reason == "destination-exists", Directory.Exists(destinationHome));
    }

    private static CodexLaunchProfile CreateProfile() => new()
    {
        Name = "Synthetic Desktop profile",
        CredentialProfileId = Guid.NewGuid(),
        TargetKind = CodexLaunchTargetKind.ApiProvider,
        RuntimeKind = CodexLaunchRuntimeKind.Desktop,
    };

    private static void SeedReceipt(AppPaths paths, CodexLaunchProfile profile, string home)
    {
        using var lease = CodexLaunchHomeLease.Acquire(paths.Root, profile.Id);
        using var handle = lease.TransferToSession();
        CodexStoppedWorkspaceReceipt.Record(handle, Guid.NewGuid(), home);
    }
}
