using CodexSwitcher.Core.Accounts.Contracts;
using CodexSwitcher.Core.Accounts.Services;
using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Infra.Security;
using Credential.VaultKit;

namespace CodexSwitcher.Infra.Accounts.Storage;

/// <summary>Maps profile operations to opaque encrypted credential files.</summary>
public sealed class VaultService : IVaultService
{
    private readonly EncryptedSecretStore _store;

    public VaultService(
        ISecretProtector protector,
        IFileSystem fs,
        string vaultDir,
        IProfileOperationCoordinator? coordinator = null)
    {
        _store = new EncryptedSecretStore(vaultDir, protector, SwitchboardSecretStorage.For(fs));
        Coordinator = coordinator ?? new ProfileOperationCoordinator();
    }

    public IProfileOperationCoordinator Coordinator { get; }

    public string BlobPath(Guid profileId) => _store.PathFor(new SecretReference(profileId));

    public bool Exists(Guid profileId) => _store.Exists(new SecretReference(profileId));

    public string SaveBlob(Guid profileId, byte[] authJson) => _store.Save(new SecretReference(profileId), authJson);

    public (bool Success, string? CurrentFingerprint) SaveBlobIfUnchanged(
        Guid profileId, string expectedOriginalFingerprint, byte[] newAuthJson)
    {
        using (Coordinator.Lock(profileId))
            return _store.SaveIfUnchanged(new SecretReference(profileId), expectedOriginalFingerprint, newAuthJson);
    }

    public async Task<(bool Success, string? CurrentFingerprint)> SaveBlobIfUnchangedAsync(
        Guid profileId,
        string expectedOriginalFingerprint,
        byte[] newAuthJson,
        CancellationToken cancellationToken = default)
    {
        using (await Coordinator.LockAsync(profileId, cancellationToken).ConfigureAwait(false))
            return _store.SaveIfUnchanged(new SecretReference(profileId), expectedOriginalFingerprint, newAuthJson);
    }

    public byte[] LoadBlob(Guid profileId) => _store.Read(new SecretReference(profileId));

    public void DeleteBlob(Guid profileId) => _store.Delete(new SecretReference(profileId));

    public IReadOnlyList<Guid> EnumerateBlobs() => _store.Enumerate().Select(reference => reference.Id).ToArray();

    public void SaveEncryptedFile(string path, byte[] plaintext) => _store.SaveFile(path, plaintext);

    public byte[] LoadEncryptedFile(string path) => _store.ReadFile(path);
}
