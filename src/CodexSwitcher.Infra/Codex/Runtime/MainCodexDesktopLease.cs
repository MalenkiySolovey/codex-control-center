using Codex.RuntimeKit.Configuration;

namespace CodexSwitcher.Infra.Codex.Runtime;

internal sealed class MainCodexDesktopLease : IDisposable
{
    private FileStream? _handle;

    private MainCodexDesktopLease(FileStream handle) => _handle = handle;

    internal static MainCodexDesktopLease Acquire(string localAppData)
    {
        if (!Path.IsPathFullyQualified(localAppData))
        {
            throw new InvalidOperationException("Could not resolve local application data for main Codex ownership.");
        }

        // The native profile is shared across CCC settings roots. Keep the lease outside
        // all of them and leave the empty file in place so its identity cannot be split by cleanup.
        var directory = Path.Combine(localAppData, "CodexControlCenter", "locks");
        var path = Path.Combine(directory, "main-codex-desktop.lock");
        CodexProfileFiles.ValidateLocalPath(path);
        Directory.CreateDirectory(directory);
        CodexProfileFiles.ValidateLocalPath(path);
        try
        {
            return new MainCodexDesktopLease(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException exception) when ((exception.HResult & 0xFFFF) is 32 or 33)
        {
            throw new InvalidOperationException("Another Control Center session already owns the managed main Codex window or is starting it.", exception);
        }
    }

    // Called under the stopped session's CompletionGate; reuses the locking handle.
    internal static MainCodexDesktopLease ReclaimStoppedSession(FileStream handle) => new(handle);

    internal FileStream TransferToSession() => Interlocked.Exchange(ref _handle, null)
        ?? throw new InvalidOperationException("Main Codex Desktop ownership has already been transferred or released.");

    public void Dispose() => Interlocked.Exchange(ref _handle, null)?.Dispose();
}
