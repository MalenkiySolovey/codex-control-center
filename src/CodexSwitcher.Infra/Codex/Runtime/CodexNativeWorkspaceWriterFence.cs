using Codex.RuntimeKit.Configuration;
using Codex.RuntimeKit.Lifecycle;

namespace CodexSwitcher.Infra.Codex.Runtime;

/// <summary>Checks the qualified native rollout writer namespace without creating or changing lock files.</summary>
/// <remarks>This is an additional fence for a verified stopped source, not proof of process ownership or idleness.</remarks>
internal static class CodexNativeWorkspaceWriterFence
{
    internal const string CoordinationFileName = ".coordination.lock";

    internal static FileStream Acquire(CodexManagedWorkspace source)
    {
        var directory = source.NativeWriterLocksDirectory;
        var path = Path.Combine(directory, CoordinationFileName);
        CodexProfileFiles.ValidateLocalPath(path);
        if (!File.Exists(path))
            throw new InvalidDataException("The source does not have a qualified native writer coordination file.");

        // Native writers open the coordination file before opening a per-thread lock.
        var coordination = OpenExclusive(path);
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (string.Equals(entry, path, StringComparison.OrdinalIgnoreCase)) continue;
                CodexProfileFiles.ValidateLocalPath(entry);
                if (!Path.GetExtension(entry).Equals(".lock", StringComparison.OrdinalIgnoreCase) ||
                    !Guid.TryParseExact(Path.GetFileNameWithoutExtension(entry), "D", out _) || !File.Exists(entry))
                    throw new InvalidDataException("The source has an unqualified native writer lock entry.");

                using var idle = OpenExclusive(entry);
            }

            return coordination;
        }
        catch
        {
            coordination.Dispose();
            throw;
        }
    }

    private static FileStream OpenExclusive(string path)
    {
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); }
        catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33)
        {
            throw new InvalidOperationException("A native workspace writer still holds a source lock.", error);
        }
    }
}
