using CodexSwitcher.Core.Common.Errors;
using CodexSwitcher.Core.Common.Storage;
using CodexSwitcher.Core.Providers.Contracts;
using CodexSwitcher.Core.Providers.Models;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexSwitcher.Infra.Providers.Storage;

/// <summary>
/// Persists API provider metadata to api-providers.json with atomic writes, rolling backups,
/// anti-truncation invariants, and corrupt-index recovery fail-safe.
/// Plaintext secrets are strictly excluded from this store.
/// </summary>
public sealed class ApiProviderStore : IApiProviderStore, IApiProviderProfileChanges
{
    private const int MaxRollingBackups = 10;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IFileSystem _fs;
    private readonly string _filePath;
    private readonly IApiKeySecretStore? _secretStore;
    private readonly object _sync = new();
    private string? _lastSavedJson;
    private int? _lastKnownCount;

    public event Action? ProfilesChanged;

    public ApiProviderStore(IFileSystem fs, string filePath, IApiKeySecretStore? secretStore = null)
    {
        _fs = fs ?? throw new ArgumentNullException(nameof(fs));
        _filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        _secretStore = secretStore;
    }

    private string GetBackupsDir()
    {
        var parentDir = Path.GetDirectoryName(_filePath);
        return string.IsNullOrEmpty(parentDir)
            ? Path.Combine("backups", "api-providers")
            : Path.Combine(parentDir, "backups", "api-providers");
    }

    public IReadOnlyList<ApiProviderProfile> GetAll()
    {
        lock (_sync)
        {
            var profiles = LoadInternal();
            if (NormalizeModelSelections(profiles))
            {
                SaveInternal(profiles, ApiProviderSaveIntent.NormalUpdate);
            }

            if (_secretStore is not null)
            {
                foreach (var profile in profiles)
                {
                    var secretOwnerId = profile.EndpointId ?? profile.Id;
                    if (profile.Status != ApiProviderProfileStatus.Archived && !_secretStore.HasApiKey(secretOwnerId))
                    {
                        profile.Status = ApiProviderProfileStatus.CredentialMissing;
                    }
                }
            }
            return profiles.OrderBy(p => p.SortOrder).ThenBy(p => p.DisplayName).ToList();
        }
    }

    /// <summary>
    /// Reads provider metadata without model normalization, credential checks, recovery, or writes.
    /// Intended for read-only inspection surfaces such as the companion CLI.
    /// </summary>
    public IReadOnlyList<ApiProviderProfile> ReadAllReadOnly()
    {
        lock (_sync)
        {
            if (!_fs.FileExists(_filePath))
            {
                return [];
            }

            var json = _fs.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<ApiProviderProfile>>(json, JsonOptions)
                ?? throw new InvalidDataException("The API provider store did not contain a valid provider list.");
        }
    }

    public ApiProviderProfile? GetById(Guid id)
    {
        lock (_sync)
        {
            return GetAll().FirstOrDefault(p => p.Id == id);
        }
    }

    public ApiProviderProfile? GetByStableCodexProviderId(string stableId)
    {
        if (string.IsNullOrWhiteSpace(stableId)) return null;
        lock (_sync)
        {
            return GetAll().FirstOrDefault(p => string.Equals(p.StableCodexProviderId, stableId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void Save(ApiProviderProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        lock (_sync)
        {
            var list = LoadInternal();
            var index = list.FindIndex(p => p.Id == profile.Id);
            if (index >= 0)
            {
                profile.MultiplexerEnabled = list[index].MultiplexerEnabled;
                list[index] = profile;
            }
            else
            {
                list.Add(profile);
            }
            SaveInternal(list, ApiProviderSaveIntent.NormalUpdate);
        }
        NotifyProfilesChanged();
    }

    public bool TryUpdateBillingSnapshot(ApiProviderProfile expectedProfile, ProviderBillingSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(expectedProfile);
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_sync)
        {
            var profiles = LoadInternal();
            var current = profiles.FirstOrDefault(profile => profile.Id == expectedProfile.Id);
            if (current is null || !HasSameInspectionIdentity(current, expectedProfile) || !HasSnapshotIdentity(snapshot, expectedProfile))
            {
                return false;
            }

            current.LastBillingSnapshot = snapshot;
            SaveInternal(profiles, ApiProviderSaveIntent.NormalUpdate);
            return true;
        }
    }

    public bool TryUpdateModelInventory(ApiProviderProfile expected, ApiProviderProfile updated)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(updated);
        lock (_sync)
        {
            var profiles = LoadInternal();
            var current = profiles.FirstOrDefault(profile => profile.Id == expected.Id);
            if (current is null || current.Id != updated.Id || current.Status != expected.Status ||
                current.GetModelObservationScope(null) != expected.GetModelObservationScope(null) ||
                !EqualsInventory(current, expected) ||
                !string.Equals(current.GetEffectiveSelectedModel(), expected.GetEffectiveSelectedModel(), StringComparison.Ordinal))
            {
                return false;
            }

            current.ModelInventory = updated.ModelInventory;
            current.DiscoveredModels = updated.DiscoveredModels;
            current.SelectedModel = updated.SelectedModel;
            SaveInternal(profiles, ApiProviderSaveIntent.NormalUpdate);
            return true;
        }
    }

    private static bool EqualsInventory(ApiProviderProfile left, ApiProviderProfile right) =>
        JsonSerializer.Serialize(left.ModelInventory) == JsonSerializer.Serialize(right.ModelInventory) &&
        JsonSerializer.Serialize(left.ModelOverrides) == JsonSerializer.Serialize(right.ModelOverrides);

    public void SaveAll(IEnumerable<ApiProviderProfile> profiles, ApiProviderSaveIntent intent = ApiProviderSaveIntent.NormalUpdate)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        lock (_sync)
        {
            var stored = LoadInternal().ToDictionary(profile => profile.Id);
            var updated = profiles.ToList();
            foreach (var profile in updated)
                if (stored.TryGetValue(profile.Id, out var existing)) profile.MultiplexerEnabled = existing.MultiplexerEnabled;
            SaveInternal(updated, intent);
        }
        NotifyProfilesChanged();
    }

    public bool Delete(Guid id)
    {
        lock (_sync)
        {
            var list = LoadInternal();
            var removed = list.RemoveAll(p => p.Id == id) > 0;
            if (!removed) return false;
            SaveInternal(list, ApiProviderSaveIntent.ExplicitDelete);
        }
        NotifyProfilesChanged();
        return true;
    }

    private static bool HasSameInspectionIdentity(ApiProviderProfile current, ApiProviderProfile expected) =>
        current.Id == expected.Id &&
        current.CreatedAt == expected.CreatedAt &&
        current.MultiplexerEnabled == expected.MultiplexerEnabled &&
        (current.Status == ApiProviderProfileStatus.Archived) == (expected.Status == ApiProviderProfileStatus.Archived) &&
        string.Equals(current.StableCodexProviderId, expected.StableCodexProviderId, StringComparison.Ordinal) &&
        current.EndpointId == expected.EndpointId &&
        string.Equals(current.CatalogProviderId, expected.CatalogProviderId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(current.BaseUrl, expected.BaseUrl, StringComparison.Ordinal) &&
        string.Equals(current.SelectedRouteId, expected.SelectedRouteId, StringComparison.OrdinalIgnoreCase);

    private static bool HasSnapshotIdentity(ProviderBillingSnapshot snapshot, ApiProviderProfile expected) =>
        snapshot.ProfileId == expected.Id && snapshot.CredentialOwnerId == (expected.EndpointId ?? expected.Id) &&
        string.Equals(snapshot.ProviderId, expected.CatalogProviderId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(snapshot.BaseUrl, expected.BaseUrl, StringComparison.Ordinal) &&
        string.Equals(snapshot.RouteId, expected.SelectedRouteId, StringComparison.OrdinalIgnoreCase);

    public bool SetStatus(Guid id, ApiProviderProfileStatus status)
    {
        lock (_sync)
        {
            var list = LoadInternal();
            var profile = list.FirstOrDefault(p => p.Id == id);
            if (profile is null) return false;
            profile.Status = status;
            SaveInternal(list, ApiProviderSaveIntent.NormalUpdate);
        }
        NotifyProfilesChanged();
        return true;
    }

    public bool SetMultiplexerEnabled(Guid id, bool enabled)
    {
        lock (_sync)
        {
            var profiles = LoadInternal();
            if (profiles.Find(profile => profile.Id == id) is not { } profile) return false;
            if (profile.MultiplexerEnabled == enabled) return true;
            profile.MultiplexerEnabled = enabled;
            SaveInternal(profiles, ApiProviderSaveIntent.NormalUpdate);
        }
        NotifyProfilesChanged();
        return true;
    }

    private void NotifyProfilesChanged()
    {
        try { ProfilesChanged?.Invoke(); }
        catch { }
    }

    private List<ApiProviderProfile> LoadInternal()
    {
        if (!_fs.FileExists(_filePath))
        {
            _lastKnownCount = 0;
            _lastSavedJson = null;
            return [];
        }

        string json;
        try
        {
            json = _fs.ReadAllText(_filePath);
        }
        catch (Exception ex)
        {
            return AttemptBackupRecoveryOrThrow("Falha ao ler api-providers.json do disco.", ex);
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            _lastKnownCount = 0;
            _lastSavedJson = null;
            return [];
        }

        try
        {
            var list = JsonSerializer.Deserialize<List<ApiProviderProfile>>(json, JsonOptions);
            if (list == null)
            {
                return AttemptBackupRecoveryOrThrow("Desserialização de api-providers.json retornou nulo.", null);
            }

            _lastSavedJson = json;
            _lastKnownCount = list.Count;
            return list;
        }
        catch (JsonException ex)
        {
            return AttemptBackupRecoveryOrThrow("JSON malformado em api-providers.json.", ex);
        }
    }

    private void SaveInternal(List<ApiProviderProfile> profiles, ApiProviderSaveIntent intent)
    {
        NormalizeModelSelections(profiles);

        // 1. Verificação de unicidade de IDs
        var uniqueIds = new HashSet<Guid>();
        foreach (var p in profiles)
        {
            if (!uniqueIds.Add(p.Id))
            {
                throw new InvalidOperationException($"ID de provedor API duplicado '{p.Id}' detectado na coleção a ser gravada.");
            }
        }

        // 2. Determina contagem existente no disco
        var existingCount = GetCurrentProfileCountUnderLock();

        // 3. Invariante anti-truncamento: NormalUpdate NUNCA pode reduzir o número de perfis
        if (intent == ApiProviderSaveIntent.NormalUpdate && profiles.Count < existingCount)
        {
            throw new ApiProviderTruncationException(existingCount, profiles.Count);
        }

        var json = JsonSerializer.Serialize(profiles, JsonOptions);
        if (string.Equals(_lastSavedJson, json, StringComparison.Ordinal))
        {
            return;
        }

        // 4. Backup rotativo antes de modificar o arquivo se já existia conteúdo válido
        if (existingCount > 0 && _fs.FileExists(_filePath))
        {
            CreateBackupUnderLock();
        }

        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir) && !_fs.DirectoryExists(dir))
        {
            _fs.CreateDirectory(dir);
        }

        _fs.WriteAllTextAtomic(_filePath, json);
        _lastSavedJson = json;
        _lastKnownCount = profiles.Count;

        // 5. Rotação / expurgo de backups antigos
        PruneBackupsUnderLock();
    }

    private static bool NormalizeModelSelections(IEnumerable<ApiProviderProfile> profiles)
    {
        var changed = false;
        foreach (var profile in profiles)
        {
            // Do not short-circuit: every profile must migrate its legacy
            // projection before the full collection is persisted or returned.
            changed |= profile.NormalizeSelectedModel();
        }

        return changed;
    }

    private int GetCurrentProfileCountUnderLock()
    {
        if (_lastKnownCount.HasValue)
        {
            return _lastKnownCount.Value;
        }

        if (!_fs.FileExists(_filePath))
        {
            _lastKnownCount = 0;
            return 0;
        }

        try
        {
            var existingJson = _fs.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(existingJson))
            {
                _lastKnownCount = 0;
                return 0;
            }

            var existingList = JsonSerializer.Deserialize<List<ApiProviderProfile>>(existingJson, JsonOptions);
            var count = existingList?.Count ?? 0;
            _lastKnownCount = count;
            return count;
        }
        catch
        {
            return _lastKnownCount ?? 0;
        }
    }

    private void CreateBackupUnderLock()
    {
        try
        {
            var backupsDir = GetBackupsDir();
            _fs.CreateDirectory(backupsDir);

            var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture);
            var backupPath = Path.Combine(backupsDir, $"api-providers.{timestamp}.json");
            var currentJson = _fs.ReadAllText(_filePath);
            _fs.WriteAllTextAtomic(backupPath, currentJson);
        }
        catch
        {
            // Falha na criação do backup não deve impedir a escrita principal se esta for válida
        }
    }

    private void PruneBackupsUnderLock()
    {
        try
        {
            var backupsDir = GetBackupsDir();
            if (!_fs.DirectoryExists(backupsDir))
                return;

            var files = _fs.EnumerateFiles(backupsDir, "api-providers.*.json")
                .OrderByDescending(f => f)
                .ToList();

            if (files.Count > MaxRollingBackups)
            {
                for (int i = MaxRollingBackups; i < files.Count; i++)
                {
                    try { _fs.Delete(files[i]); } catch { }
                }
            }
        }
        catch { }
    }

    private List<ApiProviderProfile> AttemptBackupRecoveryOrThrow(string reason, Exception? inner)
    {
        var backupsDir = GetBackupsDir();
        if (_fs.DirectoryExists(backupsDir))
        {
            var backupFiles = _fs.EnumerateFiles(backupsDir, "api-providers.*.json")
                .OrderByDescending(f => f)
                .ToList();

            foreach (var backupFile in backupFiles)
            {
                try
                {
                    var backupJson = _fs.ReadAllText(backupFile);
                    if (!string.IsNullOrWhiteSpace(backupJson))
                    {
                        var list = JsonSerializer.Deserialize<List<ApiProviderProfile>>(backupJson, JsonOptions);
                        if (list is not null && list.Count > 0)
                        {
                            // Recuperado com sucesso de um backup anterior válido! Restaura atomicamente
                            _fs.WriteAllTextAtomic(_filePath, backupJson);
                            _lastSavedJson = backupJson;
                            _lastKnownCount = list.Count;
                            return list;
                        }
                    }
                }
                catch
                {
                    // Tenta o próximo backup mais antigo
                }
            }
        }

        throw new CorruptApiProviderIndexException(
            $"{reason} Nenhum backup rotativo válido encontrado em '{backupsDir}'. Operação abortada para evitar conversão silenciosa em estado vazio.",
            inner);
    }
}
