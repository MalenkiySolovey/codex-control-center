using CodexSwitcher.Infra.Codex.Runtime;
using CodexSwitcher.Infra.Common.Storage;

namespace CodexSwitcher.Core.Tests;

public sealed class CodexLaunchManifestTests
{
    [Fact]
    public async Task WindowsReaderCanDelayAnAtomicLaunchManifestReplacement()
    {
        if (!OperatingSystem.IsWindows()) return;

        var directory = Directory.CreateTempSubdirectory("ccc-launch-manifest-");
        var path = Path.Combine(directory.FullName, CodexLaunchService.ManifestFileName);
        const string initial = """{"processId":0}""";
        const string updated = """{"processId":73}""";
        var files = new PhysicalFileSystem();
        try
        {
            files.WriteAllTextAtomic(path, initial);
            using var supervisorReader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var attempts = 0;

            await CodexLaunchService.WriteLaunchManifestWithContentionRetryAsync(() =>
            {
                attempts++;
                try { files.WriteAllTextAtomic(path, updated); }
                catch (UnauthorizedAccessException error) when (attempts == 1 && error.HResult == unchecked((int)0x80070005))
                {
                    Assert.Equal(initial, files.ReadAllText(path));
                    supervisorReader.Dispose();
                    throw;
                }
            }, CancellationToken.None);

            Assert.Equal(2, attempts);
            Assert.Equal(updated, files.ReadAllText(path));
            Assert.Empty(directory.EnumerateFiles(CodexLaunchService.ManifestFileName + ".tmp-*"));
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    [Fact]
    public async Task PersistentDenialIsPropagatedAfterABoundedNumberOfAttempts()
    {
        var attempts = 0;
        var denied = new UnauthorizedAccessException("The fixture remains inaccessible.");

        var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            CodexLaunchService.WriteLaunchManifestWithContentionRetryAsync(() =>
            {
                attempts++;
                throw denied;
            }, CancellationToken.None));

        Assert.Same(denied, error);
        Assert.Equal(OperatingSystem.IsWindows() ? 5 : 1, attempts);
    }

    [Fact]
    public async Task UnrelatedIoFailureIsNeverRetried()
    {
        var attempts = 0;
        var diskFull = new IOException("The fixture disk is full.", unchecked((int)0x80070070));

        var error = await Assert.ThrowsAsync<IOException>(() =>
            CodexLaunchService.WriteLaunchManifestWithContentionRetryAsync(() =>
            {
                attempts++;
                throw diskFull;
            }, CancellationToken.None));

        Assert.Same(diskFull, error);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task CancellationDuringContentionPreventsAnotherWrite()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var cancellation = new CancellationTokenSource();
        var attempts = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CodexLaunchService.WriteLaunchManifestWithContentionRetryAsync(() =>
            {
                attempts++;
                cancellation.Cancel();
                throw new IOException("The fixture reader is still active.", unchecked((int)0x80070020));
            }, cancellation.Token));

        Assert.Equal(1, attempts);
    }
}
