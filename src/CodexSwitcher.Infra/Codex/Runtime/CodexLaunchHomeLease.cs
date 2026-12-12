using Codex.RuntimeKit.Configuration;
using Credential.VaultKit;

namespace CodexSwitcher.Infra.Codex.Runtime;

/// <summary>Excludes participating CCC launch, recovery and transfer operations on one profile home.</summary>
internal sealed class CodexLaunchHomeLease : IDisposable
{
    private FileStream? _handle;

    private CodexLaunchHomeLease(FileStream handle) => _handle = handle;

    internal void InvalidateStopReceipt() => CodexStoppedWorkspaceReceipt.Invalidate(Handle);

    internal bool HasStopReceipt(string home) => CodexStoppedWorkspaceReceipt.Matches(Handle, home);

    private FileStream Handle => _handle ?? throw new ObjectDisposedException(nameof(CodexLaunchHomeLease));

    internal static CodexLaunchHomeLease Acquire(string settingsRoot, Guid profileId) =>
        TryAcquire(settingsRoot, profileId) ?? throw new InvalidOperationException(
            "Another Control Center operation owns this launch profile. Stop the profile or wait for the operation to finish.");

    internal static CodexLaunchHomeLease? TryAcquire(string settingsRoot, Guid profileId)
    {
        if (profileId == Guid.Empty) throw new ArgumentException("A stable launch profile ID is required.", nameof(profileId));

        // Use the profile ID, not the current home name: legacy and canonical homes use the same lease.
        var path = Path.Combine(settingsRoot, "runtime-private", "launch-home-leases", $"{profileId:N}.lock");
        CodexProfileFiles.ValidateLocalPath(path);
        WindowsSecretDirectory.RestrictToCurrentUser(Path.GetDirectoryName(path)!);
        CodexProfileFiles.ValidateLocalPath(path);
        try
        {
            return new CodexLaunchHomeLease(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException exception) when ((exception.HResult & 0xFFFF) is 32 or 33)
        {
            return null;
        }
    }

    // Leave the path in place when releasing it so that all owners contend on the same file.
    internal FileStream TransferToSession() => Interlocked.Exchange(ref _handle, null)
        ?? throw new InvalidOperationException("Launch profile ownership has already been transferred or released.");

    public void Dispose() => Interlocked.Exchange(ref _handle, null)?.Dispose();
}
