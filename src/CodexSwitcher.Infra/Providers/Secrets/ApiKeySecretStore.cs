using CodexSwitcher.Core.Accounts.Contracts;
using CodexSwitcher.Core.Accounts.Services;
using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Infra.Security;
using Credential.VaultKit;

namespace CodexSwitcher.Infra.Providers.Secrets;

/// <summary>Maps managed API provider IDs onto the application's existing key format.</summary>
public sealed class ApiKeySecretStore : IApiKeySecretStore
{
    private static readonly SecretTextFormat Format =
        new("api-key", "apiKey", allowUnboundLegacyReferences: true);

    private readonly EncryptedSecretStore _files;
    private readonly SecretTextStore _store;
    private readonly IProfileOperationCoordinator _coordinator;

    public ApiKeySecretStore(
        ISecretProtector protector,
        IFileSystem fs,
        string apiKeysDir,
        IProfileOperationCoordinator? coordinator = null,
        string? legacyKeysDir = null)
    {
        ArgumentNullException.ThrowIfNull(apiKeysDir);
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(apiKeysDir));
        legacyKeysDir ??= string.Equals(Path.GetFileName(directory), "api-keys", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(Path.GetDirectoryName(directory)!, "keys")
            : null;
        _files = new EncryptedSecretStore(directory, protector, SwitchboardSecretStorage.For(fs), legacyKeysDir);
        _store = new SecretTextStore(_files, Format);
        _coordinator = coordinator ?? new ProfileOperationCoordinator();
    }

    public string KeyPath(Guid profileId) => _files.PathFor(new SecretReference(profileId));

    public bool HasApiKey(Guid profileId) => _store.Exists(new SecretReference(profileId));

    public void SaveApiKey(Guid profileId, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("API key cannot be empty or whitespace.", nameof(apiKey));

        using (_coordinator.Lock(profileId))
            _store.Save(new SecretReference(profileId), apiKey.Trim(), DateTimeOffset.UtcNow);
    }

    public string? GetApiKey(Guid profileId) => TryRead(profileId)?.Value;

    public string? GetApiKeyRevision(Guid profileId) => TryRead(profileId)?.Revision;

    private SecretTextSnapshot? TryRead(Guid profileId)
    {
        using var guard = _coordinator.Lock(profileId);
        try
        {
            return ReadForBroker(new SecretReference(profileId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecretDecryptionException or SecretTextException)
        {
            return null;
        }
    }

    internal SecretTextSnapshot? ReadForBroker(SecretReference reference) => _store.Read(reference);

    public bool DeleteApiKey(Guid profileId)
    {
        using var guard = _coordinator.Lock(profileId);
        try
        {
            return _store.Delete(new SecretReference(profileId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void CloneApiKey(Guid sourceProfileId, Guid targetProfileId)
    {
        using var guard = _coordinator.LockTwoAsync(sourceProfileId, targetProfileId).GetAwaiter().GetResult();
        try
        {
            _files.CopyCiphertext(new SecretReference(sourceProfileId), new SecretReference(targetProfileId));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidOperationException("Cannot clone a missing API key.");
        }
    }
}
