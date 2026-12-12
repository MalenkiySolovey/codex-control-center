using Codex.RuntimeKit.Configuration;
using Credential.VaultKit;

namespace CodexSwitcher.Infra.Codex.Runtime;

/// <summary>A create-only publication for a prepared offline copy, on the destination volume.</summary>
/// <remarks>
/// The caller owns the launch/transfer lease and validates the full workspace before Publish.
/// This class cannot infer that a stopped source or a new destination is owned by CCC.
/// </remarks>
internal sealed class CodexWorkspaceCopyPublication
{
    internal const string WorkspaceDirectoryName = "workspace";
    private readonly string _destination;
    private bool _prepared;

    private CodexWorkspaceCopyPublication(string destination, string batchDirectory)
    {
        _destination = destination;
        BatchDirectory = batchDirectory;
    }

    private string BatchDirectory { get; }

    internal static CodexWorkspaceCopyPublication Begin(string destination)
    {
        CodexProfileFiles.ValidateLocalPath(destination);
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        var parent = Path.GetDirectoryName(destination);
        if (parent is null || !Directory.Exists(parent))
            throw new DirectoryNotFoundException("The workspace destination parent must already exist.");
        RequireVacant(destination);

        // A sibling batch keeps staging on the destination volume and out of profile discovery.
        var batch = Path.Combine(parent, $".workspace-copy-{Guid.NewGuid():N}");
        CodexProfileFiles.ValidateLocalPath(batch);
        WindowsSecretDirectory.RestrictToCurrentUser(batch);
        return new(destination, batch);
    }

    internal void Prepare(Action<string, string> stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        if (_prepared || Directory.EnumerateFileSystemEntries(BatchDirectory).Any())
            throw new InvalidOperationException("Workspace preparation requires an unused staging batch.");
        stage(BatchDirectory, _destination);
        _prepared = true;
    }

    internal void Publish(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_prepared) throw new InvalidOperationException("Workspace preparation did not complete.");
        var prepared = Path.Combine(BatchDirectory, WorkspaceDirectoryName);
        CodexProfileFiles.ValidateLocalPath(prepared);
        CodexProfileFiles.ValidateLocalPath(_destination);
        RequireVacant(_destination);
        if (!Directory.Exists(prepared) || Directory.EnumerateFileSystemEntries(BatchDirectory)
            .Any(path => !string.Equals(path, prepared, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Only a prepared workspace may be published; staging still contains other data.");

        WindowsSecretDirectory.RestrictToCurrentUser(prepared);
        cancellationToken.ThrowIfCancellationRequested();
        // No overwrite and no copy fallback. A competing creator at the target wins safely.
        Directory.Move(prepared, _destination);
        _prepared = false;
        // The move is the commit point. Do not report cancellation or an empty-batch cleanup failure after it.
        try { Directory.Delete(BatchDirectory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void RequireVacant(string destination)
    {
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("The intended workspace destination is already occupied.");
    }
}
