using Codex.RuntimeKit.Lifecycle;

namespace CodexSwitcher.Infra.Codex.Runtime;

/// <summary>Reserves both homes for a create-only copy. Hold through validation and publication.</summary>
internal sealed class CodexStoppedWorkspaceCopyLease(string sourceHome, string destinationHome,
    CodexLaunchHomeLease sourceLease, CodexLaunchHomeLease destinationLease) : IDisposable
{
    private readonly object _gate = new();
    private bool _disposed;
    internal string SourceHome { get; } = sourceHome;
    internal string DestinationHome { get; } = destinationHome;

    /// <summary>Prepares the qualified native portion; does not validate Desktop metadata or publish.</summary>
    internal string StageNativeProjection(string privateBatchDirectory, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var workspace = new CodexManagedWorkspace(SourceHome);
            return CodexNativeWorkspaceProjection.Prepare(workspace, workspace.SqliteHome, privateBatchDirectory,
                DestinationHome, cancellationToken);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { destinationLease.Dispose(); }
            finally { sourceLease.Dispose(); }
        }
    }
}
