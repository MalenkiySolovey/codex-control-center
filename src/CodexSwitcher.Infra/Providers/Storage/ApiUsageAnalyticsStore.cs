using System.Text.Json;
using CodexSwitcher.Core.Common.Storage;
using Llm.ProviderKit.Inspection;

namespace CodexSwitcher.Infra.Providers.Storage;

/// <summary>Persists sanitized API observations inside Control Center's data root.</summary>
public sealed partial class ApiUsageAnalyticsStore(IFileSystem fileSystem, string root)
{
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal ApiUsageHistoryState? ReadHistory(Guid profileId)
    {
        lock (_gate) return Read<ApiUsageHistoryState>(HistoryPath(profileId));
    }

    internal Guid? SetHistoryAccess(Guid profileId, ApiUsageHistoryAccess access)
    {
        lock (_gate)
        {
            var path = HistoryPath(profileId);
            var previous = Read<ApiUsageHistoryState>(path);
            Write(path, new ApiUsageHistoryState(Guid.NewGuid(), access));
            return previous?.Access.CredentialId;
        }
    }

    internal void UpdateHistory(Guid profileId, Guid generation, ProviderUsageHistory result)
    {
        lock (_gate)
        {
            var path = HistoryPath(profileId);
            if (Read<ApiUsageHistoryState>(path) is not { } current || current.Generation != generation) return;
            var usable = result.Availability is ProviderMetricAvailability.Live or ProviderMetricAvailability.Partial;
            var keepVerified = result.Availability != ProviderMetricAvailability.Live &&
                current.History?.Availability == ProviderMetricAvailability.Live && current.History.Period == result.Period;
            Write(path, current with
            {
                History = usable && !keepVerified ? result : current.History,
                LastAttemptAt = result.ObservedAt,
                LastIssue = result.Issue,
            });
        }
    }

    internal Guid? ClearHistory(Guid profileId, bool disconnect)
    {
        lock (_gate)
        {
            var path = HistoryPath(profileId);
            if (Read<ApiUsageHistoryState>(path) is not { } current) return null;
            if (disconnect)
            {
                fileSystem.Delete(path);
                return current.Access.CredentialId;
            }

            Write(path, new ApiUsageHistoryState(Guid.NewGuid(), current.Access));
            return null;
        }
    }

    private string HistoryPath(Guid profileId) => Path.Combine(root, $"{profileId:N}.history.v1.json");

    private T? Read<T>(string path) where T : class
    {
        if (!fileSystem.FileExists(path)) return null;
        var bytes = fileSystem.ReadAllBytes(path);
        return JsonSerializer.Deserialize<T>(bytes, JsonOptions) ?? throw new InvalidDataException("Invalid API usage storage.");
    }

    private void Write<T>(string path, T state)
    {
        fileSystem.CreateDirectory(root);
        fileSystem.WriteAllBytesAtomic(path, JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions));
    }
}

internal sealed record ApiUsageHistoryAccess(Guid CredentialId, string CredentialRevision, string ProfileScope,
    string Origin, long UserId);

internal sealed record ApiUsageHistoryState(Guid Generation, ApiUsageHistoryAccess Access,
    ProviderUsageHistory? History = null, DateTimeOffset? LastAttemptAt = null,
    ProviderUsageHistoryIssue LastIssue = ProviderUsageHistoryIssue.None);
