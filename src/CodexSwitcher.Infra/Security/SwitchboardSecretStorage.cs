using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Infra.Common.Storage;
using Credential.VaultKit;

namespace CodexSwitcher.Infra.Security;

/// <summary>Preserves injected file system behavior at the application storage boundary.</summary>
internal sealed class SwitchboardSecretStorage(IFileSystem fileSystem) : ISecretStorage
{
    public static ISecretStorage For(IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        return fileSystem is PhysicalFileSystem ? new FileSecretStorage() : new SwitchboardSecretStorage(fileSystem);
    }

    public bool Exists(string path) => fileSystem.FileExists(path);
    public byte[] Read(string path) => fileSystem.ReadAllBytes(path);
    public void Move(string source, string destination) => fileSystem.Move(source, destination, overwrite: false);
    public void Delete(string path) => fileSystem.Delete(path);

    public void WriteAtomic(string path, byte[] protectedBytes)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            fileSystem.CreateDirectory(directory);
        fileSystem.WriteAllBytesAtomic(path, protectedBytes);
    }

    public IEnumerable<string> Enumerate(string directory, string pattern) => fileSystem.EnumerateFiles(directory, pattern);
}
