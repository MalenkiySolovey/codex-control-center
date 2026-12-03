using Codex.RuntimeKit.AppServer.Usage;
using Llm.ProviderKit.Inspection;

namespace CodexSwitcher.Infra.Providers.Storage;

public sealed partial class ApiUsageAnalyticsStore
{
    private const int LocalRecordLimit = 4096;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(31);
    private IReadOnlyDictionary<Guid, ApiUsageCollectionState> _collections = new Dictionary<Guid, ApiUsageCollectionState>();
    private bool _collectionsLoaded;
    private string CollectionPath => Path.Combine(root, "local-collection.v1.json");

    internal void LoadLocalCollectionSettings()
    {
        lock (_gate)
        {
            if (_collectionsLoaded) return;
            Volatile.Write(ref _collections, Read<Dictionary<Guid, ApiUsageCollectionState>>(CollectionPath) ?? []);
            _collectionsLoaded = true;
        }
    }

    internal bool IsCollecting(CodexApiTokenObservation observation) =>
        Volatile.Read(ref _collections).TryGetValue(observation.ProfileId, out var collection) &&
        collection.Enabled && observation.ObservedAt >= collection.ActiveSince;

    public ApiUsageCollectionState? ReadCollection(Guid profileId)
    {
        LoadLocalCollectionSettings();
        return Volatile.Read(ref _collections).GetValueOrDefault(profileId);
    }

    public void SetLocalCollection(Guid profileId, bool enabled)
    {
        lock (_gate)
        {
            var previous = ReadCollection(profileId);
            if (previous?.Enabled == enabled || (previous is null && !enabled)) return;
            var now = DateTimeOffset.UtcNow;
            SaveCollection(profileId, new ApiUsageCollectionState(enabled, previous?.StartedAt ?? now, now));
        }
    }

    public void ClearLocalHistory(Guid profileId)
    {
        lock (_gate)
        {
            var collection = ReadCollection(profileId);
            if (collection is not null)
            {
                var now = DateTimeOffset.UtcNow;
                SaveCollection(profileId, new ApiUsageCollectionState(collection.Enabled, now, now));
            }

            fileSystem.Delete(LocalPath(profileId));
        }
    }

    internal void ForgetLocalProfile(Guid profileId)
    {
        lock (_gate)
        {
            if (ReadCollection(profileId) is not null)
            {
                var next = new Dictionary<Guid, ApiUsageCollectionState>(_collections);
                next.Remove(profileId);
                Write(CollectionPath, next);
                Volatile.Write(ref _collections, next);
            }
            fileSystem.Delete(LocalPath(profileId));
        }
    }

    public IReadOnlyList<ApiLocalUsageRecord> ReadLocalHistory(Guid profileId, ProviderUsagePeriod period, Guid? logicalThreadId = null)
    {
        ArgumentNullException.ThrowIfNull(period);
        lock (_gate)
        {
            var earliest = DateTimeOffset.UtcNow - Retention;
            if (ReadCollection(profileId)?.StartedAt is { } started && started > earliest) earliest = started;
            var records = ReadLocalRecords(profileId);
            return records.Where(record => record.ObservedAt >= earliest && period.Contains(record.ObservedAt) &&
                    (logicalThreadId is null || record.LogicalThreadId == logicalThreadId))
                .OrderBy(record => record.ObservedAt).ThenBy(record => record.NativeThreadId).ToArray();
        }
    }

    internal void RecordLocalUsage(CodexApiTokenObservation sample)
    {
        lock (_gate)
        {
            if (!IsCollecting(sample)) return;

            var cutoff = DateTimeOffset.UtcNow - Retention;
            if (sample.ObservedAt < cutoff) return;
            var records = ReadLocalRecords(sample.ProfileId).Where(record => record.ObservedAt >= cutoff).ToList();
            var checkpoint = records.LastOrDefault(record => record.NativeThreadId == sample.NativeThreadId &&
                record.CredentialReference == sample.CredentialReference && record.CredentialRevision == sample.CredentialRevision &&
                record.ProfileRevision == sample.ProfileRevision);
            if (!TryMeasure(sample, checkpoint, records, out var measured)) return;

            records.Add(new ApiLocalUsageRecord(sample.CredentialReference, sample.CredentialRevision, sample.ProfileRevision,
                sample.LogicalThreadId, sample.NativeThreadId, sample.TurnId, sample.ExecutionId, sample.WorkerId,
                sample.ObservedAt, measured, sample.Total));
            // The increment and the cumulative checkpoint are committed together.
            Write(LocalPath(sample.ProfileId), records.OrderBy(record => record.ObservedAt).TakeLast(LocalRecordLimit).ToArray());
        }
    }

    private static bool TryMeasure(CodexApiTokenObservation sample, ApiLocalUsageRecord? checkpoint,
        List<ApiLocalUsageRecord> records, out CodexApiTokenCounts measured)
    {
        measured = sample.Last;
        if (sample.Last.IsEmpty) return false;
        if (checkpoint is null) return true;
        if (sample.ObservedAt < checkpoint.ObservedAt || sample.Total == checkpoint.Cumulative ||
            sample.LogicalThreadId != checkpoint.LogicalThreadId) return false;

        var sameTurn = sample.TurnId == checkpoint.TurnId;
        if (!sameTurn && records.Exists(record => record.NativeThreadId == sample.NativeThreadId && record.TurnId == sample.TurnId))
            return false;

        if (!sample.Total.TrySubtract(checkpoint.Cumulative, out var difference))
        {
            // A lower snapshot inside the same turn can be reordered or replayed. A verified new turn
            // can start from zero, or resume on a new worker from a smaller persisted total.
            return !sameTurn && (sample.Total == sample.Last || sample.WorkerId != checkpoint.WorkerId);
        }

        if (!difference.TrySubtract(sample.Last, out _)) return false;
        if (sameTurn && sample.ExecutionId == checkpoint.ExecutionId && sample.WorkerId == checkpoint.WorkerId)
            measured = difference;
        return !measured.IsEmpty;
    }

    private ApiLocalUsageRecord[] ReadLocalRecords(Guid profileId) => Read<ApiLocalUsageRecord[]>(LocalPath(profileId)) ?? [];

    private string LocalPath(Guid profileId) => Path.Combine(root, $"{profileId:N}.local.v1.json");

    private void SaveCollection(Guid profileId, ApiUsageCollectionState collection)
    {
        var next = new Dictionary<Guid, ApiUsageCollectionState>(_collections) { [profileId] = collection };
        Write(CollectionPath, next);
        Volatile.Write(ref _collections, next);
    }
}

public sealed record ApiUsageCollectionState(bool Enabled, DateTimeOffset StartedAt, DateTimeOffset ActiveSince);

public sealed record ApiLocalUsageRecord(Guid CredentialReference, string CredentialRevision, string ProfileRevision,
    Guid LogicalThreadId, Guid NativeThreadId, string TurnId, Guid ExecutionId, Guid WorkerId,
    DateTimeOffset ObservedAt, CodexApiTokenCounts Measured, CodexApiTokenCounts Cumulative);
