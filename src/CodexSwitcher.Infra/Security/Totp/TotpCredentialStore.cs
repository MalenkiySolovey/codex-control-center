using CodexSwitcher.Core.Accounts.Contracts;
using CodexSwitcher.Core.Accounts.Services;
using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Core.Security.Totp;
using Credential.VaultKit;
using TotpGenerator = CodexSwitcher.Core.Security.Totp.Totp;

namespace CodexSwitcher.Infra.Security.Totp;

/// <summary>Maps profile 2FA into its separate encrypted credential directory.</summary>
public sealed class TotpCredentialStore : ITotpCredentialStore
{
    private static readonly SecretTextFormat Format = new("profile-totp", "provisioning");
    private readonly EncryptedSecretStore _files;
    private readonly SecretTextStore _store;
    private readonly IProfileOperationCoordinator _coordinator;

    public TotpCredentialStore(
        ISecretProtector protector,
        IFileSystem fs,
        string totpDir,
        IProfileOperationCoordinator? coordinator = null)
    {
        _files = new EncryptedSecretStore(totpDir, protector, SwitchboardSecretStorage.For(fs));
        _store = new SecretTextStore(_files, Format);
        _coordinator = coordinator ?? new ProfileOperationCoordinator();
    }

    public string CredentialPath(Guid profileId) => _files.PathFor(new SecretReference(profileId));

    public bool HasCredential(Guid profileId) => _store.Exists(new SecretReference(profileId));

    public void Save(Guid profileId, string provisioning) =>
        Save(profileId, provisioning, DateTimeOffset.UtcNow);

    public void Save(Guid profileId, string provisioning, DateTimeOffset createdAt)
    {
        if (string.IsNullOrWhiteSpace(provisioning))
            throw new ArgumentException("A chave do 2FA não pode ser vazia.", nameof(provisioning));
        if (!TotpGenerator.TryValidate(provisioning, out var error))
            throw new ArgumentException(error, nameof(provisioning));

        using (_coordinator.Lock(profileId))
            _store.Save(new SecretReference(profileId), provisioning.Trim(), createdAt);
    }

    public bool TryComputeCode(Guid profileId, DateTimeOffset now, out TotpCode code, out string? errorMessage)
    {
        code = default;
        using var guard = _coordinator.Lock(profileId);
        SecretTextSnapshot? snapshot;
        try
        {
            snapshot = _store.Read(new SecretReference(profileId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errorMessage = "Falha ao ler a credencial 2FA do disco.";
            return false;
        }
        catch (SecretDecryptionException)
        {
            errorMessage = "A chave de 2FA não pôde ser decifrada neste dispositivo.";
            return false;
        }
        catch (SecretTextException)
        {
            errorMessage = "Registro de credencial 2FA inválido ou corrompido.";
            return false;
        }
        if (snapshot is null)
        {
            errorMessage = "2FA não configurado para esta conta.";
            return false;
        }
        if (!TotpGenerator.TryParse(snapshot.Value, out var secret, out errorMessage))
            return false;

        using (secret)
            code = secret.Compute(now);
        return true;
    }

    public bool Delete(Guid profileId)
    {
        using (_coordinator.Lock(profileId))
            return _store.Delete(new SecretReference(profileId));
    }
}
